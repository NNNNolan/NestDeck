using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Remote.UI.Resources;
using Remote.UI.ViewModels.Sessions;
using TKCode.Terminal.Avalonia;
using TKCode.Terminal.Core;
using Arc = TKCode.Arc;

namespace Remote.UI.Views.Sessions;

public partial class TerminalPaneView : UserControl
{
    private TerminalPaneViewModel? _pane;
    private bool _attached;
    private bool _subscribed;
    private bool _readingClipboard;
    private long _inputRevision;
    private readonly HashSet<TerminalKey> _localKeys = [];
    private ViewportPoint? _selectionStart;
    private IPointer? _selectionPointer;
    private bool _selectionMoved;
    private bool _contextMenuWithShift;

    public TerminalPaneView()
    {
        InitializeComponent();
        AttachedToVisualTree += OnAttachedToVisualTree;
        DetachedFromVisualTree += OnDetachedFromVisualTree;
        DataContextChanged += OnDataContextChanged;
        Terminal.KeyPressed += OnKeyPressed;
        Terminal.TextEntered += OnTextEntered;
        Terminal.PointerChanged += OnPointerChanged;
        Terminal.AddHandler(
            PointerPressedEvent,
            OnTerminalSelectionPressed,
            RoutingStrategies.Tunnel);
        Terminal.AddHandler(
            PointerMovedEvent,
            OnTerminalSelectionMoved,
            RoutingStrategies.Tunnel,
            handledEventsToo: true);
        Terminal.AddHandler(
            PointerReleasedEvent,
            OnTerminalSelectionReleased,
            RoutingStrategies.Tunnel,
            handledEventsToo: true);
        Terminal.AddHandler(
            PointerCaptureLostEvent,
            OnTerminalSelectionCaptureLost,
            RoutingStrategies.Tunnel);
        Terminal.GotFocus += OnTerminalGotFocus;
        Terminal.LostFocus += OnTerminalLostFocus;
        Terminal.SizeChanged += (_, _) => QueueFit();
        Terminal.PropertyChanged += OnTerminalPropertyChanged;
        Terminal.Layers.Add(new TerminalSelectionLayer());
        AttachTerminalMenu();
    }

    private void AttachTerminalMenu()
    {
        var copy = new Arc.MenuEntry();
        var paste = new Arc.MenuEntry();
        var menu = new Arc.MenuSurface { FocusReturnTarget = Terminal };
        menu.Items.Add(copy);
        menu.Items.Add(paste);
        menu.Opened += (_, _) =>
        {
            copy.Header = Strings.Get("SshTerminalCopy");
            copy.IsEnabled = !string.IsNullOrEmpty(_pane?.GetSelectedText());
            paste.Header = Strings.Get("SshTerminalPaste");
            paste.IsEnabled = _pane is { CanSendInput: true };
        };
        copy.Click += async (_, _) =>
        {
            if (_pane is { } pane)
            {
                await CopySelectionAsync(pane);
            }
        };
        paste.Click += (_, _) =>
        {
            if (_pane is { } pane)
            {
                menu.Close(false);
                BeginPaste(pane);
            }
        };
        Terminal.AddHandler(
            ContextRequestedEvent,
            OnTerminalContextRequested,
            RoutingStrategies.Tunnel);
        Arc.ContextMenu.SetMenu(Terminal, menu);
    }

    private void OnTerminalContextRequested(object? sender, ContextRequestedEventArgs args)
    {
        var showMenu = _contextMenuWithShift;
        _contextMenuWithShift = false;
        if (_pane is not { CanSendInput: true } pane ||
            !args.TryGetPosition(Terminal, out _))
        {
            return;
        }

        if (pane.IsMouseTracking)
        {
            args.Handled = true;
        }
        else if (showMenu)
        {
            return;
        }
        else
        {
            args.Handled = true;
            if (string.IsNullOrEmpty(pane.GetSelectedText()))
            {
                BeginPaste(pane);
            }
            else
            {
                _ = CopySelectionAsync(pane);
            }
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        _pane?.ScrollViewport(ViewportScroll.Bottom);
        base.OnPointerPressed(e);
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        UnsubscribePane();
        _inputRevision++;
        ResetTerminalSelection(releaseCapture: true);
        _localKeys.Clear();
        _pane = DataContext as TerminalPaneViewModel;
        if (_pane is not null)
        {
            SubscribePane();
            QueueFit();
            QueueFocus();
        }
    }

    private void OnPanePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(TerminalPaneViewModel.IsSelected) or
            nameof(TerminalPaneViewModel.IsConnected))
        {
            if (_pane is not { CanSendInput: true })
            {
                _inputRevision++;
                _localKeys.Clear();
            }

            QueueFocus();
        }
    }

    private void OnAttachedToVisualTree(object? sender, VisualTreeAttachmentEventArgs e)
    {
        _attached = true;
        SubscribePane();
        QueueFit();
        QueueFocus();
    }

    private void OnDetachedFromVisualTree(object? sender, VisualTreeAttachmentEventArgs e)
    {
        _attached = false;
        _inputRevision++;
        ResetTerminalSelection(releaseCapture: true);
        _localKeys.Clear();
        UnsubscribePane();
    }

    private void SubscribePane()
    {
        if (!_attached || _subscribed || _pane is null)
        {
            return;
        }

        _pane.PropertyChanged += OnPanePropertyChanged;
        _subscribed = true;
    }

    private void UnsubscribePane()
    {
        if (!_subscribed || _pane is null)
        {
            return;
        }

        _pane.PropertyChanged -= OnPanePropertyChanged;
        _subscribed = false;
    }

    private void OnTerminalPropertyChanged(
        object? sender,
        AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == TerminalView.FontFamilyProperty ||
            e.Property == TerminalView.FontSizeProperty)
        {
            QueueFit();
        }
    }

    private void QueueFit() =>
        Dispatcher.UIThread.Post(Fit, DispatcherPriority.Loaded);

    private void QueueFocus()
    {
        var pane = _pane;
        if (pane is null)
        {
            return;
        }

        Dispatcher.UIThread.Post(
            () => FocusTerminal(pane),
            DispatcherPriority.Input);
    }

    private void FocusTerminal(TerminalPaneViewModel pane)
    {
        if (!_attached ||
            !ReferenceEquals(pane, _pane) ||
            !ReferenceEquals(pane, DataContext) ||
            !pane.IsSelected ||
            !pane.IsConnected ||
            !Terminal.IsEffectivelyVisible ||
            Terminal.IsFocused)
        {
            return;
        }

        Terminal.Focus();
    }

    private void Fit()
    {
        if (!_attached ||
            _pane is null ||
            Terminal.Bounds.Width <= 32 ||
            Terminal.Bounds.Height <= 32)
        {
            return;
        }

        _pane.Resize(Terminal.GridSizeFor(Terminal.Bounds.Size));
    }

    private void OnKeyPressed(object? sender, TerminalKeyEventArgs e)
    {
        if (_pane is not { CanSendInput: true } pane || e.Handled)
        {
            return;
        }

        var input = e.Input;
        if (input.Action == KeyAction.Release && _localKeys.Remove(input.Key))
        {
            e.Handled = true;
            return;
        }

        if (!string.IsNullOrEmpty(Terminal.Preedit))
        {
            return;
        }

        var modifiers = GetShortcutModifiers(input);
        if (input.Action != KeyAction.Release &&
            (input.Key == TerminalKey.C &&
                (modifiers == (KeyMods.Ctrl | KeyMods.Shift) ||
                 OperatingSystem.IsMacOS() && modifiers == KeyMods.Super ||
                 modifiers == KeyMods.Ctrl &&
                 !string.IsNullOrEmpty(pane.GetSelectedText())) ||
             input.Key == TerminalKey.Insert && modifiers == KeyMods.Ctrl))
        {
            _localKeys.Add(input.Key);
            e.Handled = true;
            _ = CopySelectionAsync(pane);
            return;
        }

        if (IsPasteKey(input))
        {
            e.Handled = true;
            if (input.Action == KeyAction.Press)
            {
                _localKeys.Add(input.Key);
                BeginPaste(pane);
            }

            return;
        }

        if (input.Action == KeyAction.Press && pane.IsViewingHistory)
        {
            pane.ScrollViewport(ViewportScroll.Bottom);
        }

        var data = pane.EncodeKey(in input);
        if (data.Length == 0)
        {
            return;
        }

        e.Handled = true;
        _ = pane.WriteAsync(data, CancellationToken.None);
    }

    private void OnTextEntered(object? sender, string text)
    {
        if (_pane is { CanSendInput: true } pane && text.Length > 0)
        {
            if (pane.IsViewingHistory)
            {
                pane.ScrollViewport(ViewportScroll.Bottom);
            }

            _inputRevision++;
            pane.WriteText(text);
        }
    }

    private static bool IsPasteKey(KeyInput input)
    {
        var modifiers = GetShortcutModifiers(input);
        return input.Key == TerminalKey.V &&
               (modifiers == KeyMods.Ctrl ||
                modifiers == (KeyMods.Ctrl | KeyMods.Shift) ||
                OperatingSystem.IsMacOS() && modifiers == KeyMods.Super) ||
               input.Key == TerminalKey.Insert && modifiers == KeyMods.Shift;
    }

    private static KeyMods GetShortcutModifiers(KeyInput input) =>
        input.Mods & (KeyMods.Ctrl | KeyMods.Shift | KeyMods.Alt | KeyMods.Super);

    private async Task CopySelectionAsync(TerminalPaneViewModel pane)
    {
        try
        {
            if (pane.GetSelectedText() is { Length: > 0 } text &&
                TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
            {
                await clipboard.SetTextAsync(text);
            }
        }
        catch (Exception exception)
        {
            System.Diagnostics.Trace.TraceError(
                "Terminal copy failed: {0}",
                exception);
        }
    }

    private void BeginPaste(TerminalPaneViewModel pane)
    {
        if (_readingClipboard ||
            !pane.CanSendInput ||
            !string.IsNullOrEmpty(Terminal.Preedit))
        {
            return;
        }

        Terminal.Focus();
        _ = PasteAsync(pane, ++_inputRevision);
    }

    private async Task PasteAsync(TerminalPaneViewModel pane, long revision)
    {
        _readingClipboard = true;
        try
        {
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            using var data = clipboard is null ? null : await clipboard.TryGetDataAsync();
            var text = data is null ? null : await data.TryGetTextAsync();
            if (!IsInputCurrent(pane, revision) || string.IsNullOrEmpty(text))
            {
                return;
            }

            var outcome = pane.EncodePaste(text, out var encoded);
            if (outcome == PasteOutcome.RequiresConfirmation)
            {
                var input = new Arc.Textarea
                {
                    Text = text,
                    Label = Strings.Get("SshTerminalPasteBehavior"),
                    FrameHeight = 160,
                    IsResizable = false
                };
                var result = await Arc.Dialog.ShowAsync(
                    this,
                    Strings.Get("SshTerminalPastePreview"),
                    input,
                    Strings.Get("SshTerminalPasteBehavior"),
                    new Arc.DialogAction(
                        Strings.Get("Cancel"),
                        false,
                        Arc.ButtonVariant.Secondary),
                    new Arc.DialogAction(
                        Strings.Get("SshTerminalPasteSend"),
                        true,
                        Arc.ButtonVariant.Primary));
                if (result is not true || !IsInputCurrent(pane, revision))
                {
                    return;
                }

                outcome = pane.EncodePaste(
                    input.Text ?? string.Empty,
                    out encoded,
                    confirmed: true);
            }

            if (outcome != PasteOutcome.Written)
            {
                return;
            }

            await pane.WriteAsync(encoded, CancellationToken.None);
        }
        catch (Exception exception)
        {
            System.Diagnostics.Trace.TraceError(
                "Terminal paste failed: {0}",
                exception);
        }
        finally
        {
            _readingClipboard = false;
        }
    }

    private bool IsInputCurrent(TerminalPaneViewModel pane, long revision) =>
        _attached &&
        Terminal.IsFocused &&
        ReferenceEquals(pane, _pane) &&
        pane.CanSendInput &&
        revision == _inputRevision;

    private void OnPointerChanged(object? sender, TerminalPointerEventArgs e)
    {
        if (_pane is not { CanSendInput: true } pane || e.Handled)
        {
            return;
        }

        if (_selectionStart.HasValue && e.Kind != TerminalPointerKind.Wheel)
        {
            return;
        }

        var mouse = e.Mouse;
        if (e.Kind == TerminalPointerKind.Wheel &&
            e.WheelDelta != 0 &&
            pane.IsMouseTracking)
        {
            mouse = mouse with
            {
                Action = MouseAction.Press,
                Button = e.WheelDelta > 0
                    ? TKCode.Terminal.Core.MouseButton.WheelUp
                    : TKCode.Terminal.Core.MouseButton.WheelDown
            };
        }

        var geometry = e.Geometry;
        var data = pane.EncodeMouse(
            in mouse,
            in geometry,
            e.Mouse.Button != TKCode.Terminal.Core.MouseButton.None);
        if (data.Length == 0 &&
            e.Kind == TerminalPointerKind.Wheel &&
            e.WheelDelta != 0 &&
            pane.IsAlternateScreenActive &&
            !pane.IsMouseTracking)
        {
            var key = e.WheelDelta > 0
                ? TerminalKey.ArrowUp
                : TerminalKey.ArrowDown;
            var arrow = pane.EncodeKey(
                new KeyInput(key, KeyAction.Press, KeyMods.None));
            var count = (int)Math.Clamp(
                Math.Round(Math.Abs(e.WheelDelta) * 3),
                1,
                30);
            data = Enumerable.Repeat(arrow, count)
                .SelectMany(bytes => bytes)
                .ToArray();
        }

        if (data.Length == 0)
        {
            if (e.Kind == TerminalPointerKind.Wheel &&
                !pane.IsAlternateScreenActive &&
                e.WheelDelta != 0)
            {
                pane.ScrollViewport(ViewportScroll.Lines(
                    -(long)Math.CopySign(
                        Math.Max(1, Math.Round(Math.Abs(e.WheelDelta) * 3)),
                        e.WheelDelta)));
                e.Handled = true;
            }

            return;
        }

        e.Handled = true;
        _inputRevision++;
        _ = pane.WriteAsync(data, CancellationToken.None);
    }

    private void OnTerminalSelectionPressed(
        object? sender,
        PointerPressedEventArgs e)
    {
        if (e.Handled || _pane is null)
        {
            return;
        }

        if (e.GetCurrentPoint(Terminal).Properties.IsRightButtonPressed)
        {
            _contextMenuWithShift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
            return;
        }

        _contextMenuWithShift = false;
        if (_pane is not { CanSendInput: true } pane ||
            !e.GetCurrentPoint(Terminal).Properties.IsLeftButtonPressed ||
            pane.IsMouseTracking && !e.KeyModifiers.HasFlag(KeyModifiers.Shift) ||
            Terminal.CellAt(e.GetPosition(Terminal)) is not { } start)
        {
            return;
        }

        ResetTerminalSelection(releaseCapture: true);
        _selectionStart = start;
        _selectionPointer = e.Pointer;
        e.Pointer.Capture(Terminal);
        pane.ClearSelection();
        _inputRevision++;
    }

    private void OnTerminalSelectionMoved(object? sender, PointerEventArgs e)
    {
        if (_pane is not { } pane ||
            _selectionStart is not { } start ||
            !ReferenceEquals(e.Pointer, _selectionPointer))
        {
            return;
        }

        e.Handled = true;
        if (!e.GetCurrentPoint(Terminal).Properties.IsLeftButtonPressed ||
            TerminalCellAt(e.GetPosition(Terminal)) is not { } end)
        {
            return;
        }

        if (start != end)
        {
            _selectionMoved = true;
            pane.SelectText(start, end);
        }
    }

    private void OnTerminalSelectionReleased(
        object? sender,
        PointerReleasedEventArgs e)
    {
        if (_selectionStart is not { } start ||
            !ReferenceEquals(e.Pointer, _selectionPointer))
        {
            return;
        }

        var pane = _pane;
        var end = TerminalCellAt(e.GetPosition(Terminal));
        var selectionChanged =
            _selectionMoved ||
            end is { } cell && start != cell;
        ResetTerminalSelection(releaseCapture: true);
        if (selectionChanged && pane is not null && end is { } selected)
        {
            pane.SelectText(start, selected);
        }

        e.Handled = true;
    }

    private void OnTerminalSelectionCaptureLost(
        object? sender,
        PointerCaptureLostEventArgs e)
    {
        if (ReferenceEquals(e.Pointer, _selectionPointer))
        {
            ResetTerminalSelection(releaseCapture: false);
        }
    }

    private void ResetTerminalSelection(bool releaseCapture)
    {
        var pointer = _selectionPointer;
        _selectionPointer = null;
        _selectionStart = null;
        _selectionMoved = false;
        if (releaseCapture)
        {
            pointer?.Capture(null);
        }
    }

    private ViewportPoint? TerminalCellAt(Point position)
    {
        if (Terminal.CellAt(position) is { } cell)
        {
            return cell;
        }

        if (Terminal.Snapshot is not { Rows.Length: > 0, Columns: > 0 } frame ||
            Terminal.Metrics is not { } metrics)
        {
            return null;
        }

        var scaling = metrics.Scaling;
        var padding = Math.Round(Terminal.Padding * scaling);
        var column = (int)Math.Floor(
            (position.X * scaling - padding) / metrics.CellWidth);
        var row = (int)Math.Floor(
            (position.Y * scaling - padding) / metrics.CellHeight);
        return new ViewportPoint(
            Math.Clamp(column, 0, frame.Columns - 1),
            Math.Clamp(row, 0, frame.Rows.Length - 1));
    }

    private void OnTerminalGotFocus(object? sender, FocusChangedEventArgs e)
    {
        if (_pane is not { } pane)
        {
            return;
        }

        var data = pane.EncodeFocus(focused: true);
        if (data.Length > 0)
        {
            _ = pane.WriteAsync(data, CancellationToken.None);
        }
    }

    private void OnTerminalLostFocus(object? sender, RoutedEventArgs e)
    {
        if (_pane is not { } pane)
        {
            return;
        }

        _inputRevision++;
        ResetTerminalSelection(releaseCapture: true);
        _localKeys.Clear();
        var data = pane.EncodeFocus(focused: false);
        if (data.Length > 0)
        {
            _ = pane.WriteAsync(data, CancellationToken.None);
        }
    }
}
