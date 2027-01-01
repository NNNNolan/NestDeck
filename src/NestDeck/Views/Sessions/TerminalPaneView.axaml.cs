using System.ComponentModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using NestDeck.Core.Connections;
using NestDeck.Resources;
using NestDeck.Ssh.Completion;
using NestDeck.ViewModels.Sessions;
using TKCode.Terminal.Avalonia;
using TKCode.Terminal.Core;
using Arc = TKCode.Arc;

namespace NestDeck.Views.Sessions;

public partial class TerminalPaneView : UserControl
{
    private TerminalPaneViewModel? _pane;
    private bool _attached;
    private bool _subscribed;
    private bool _readingClipboard;
    private long _inputRevision;
    private readonly HashSet<TerminalKey> _localKeys = [];
    private IReadOnlyList<PosixCompletionCandidate> _completions = [];
    private readonly Stack<(
        IReadOnlyList<PosixCompletionCandidate> Candidates,
        int Selected,
        string? Label)> _completionParents = [];
    private int _selectedCompletion = -1;
    private long _shownCompletionRevision;
    private ViewportPoint? _selectionStart;
    private ulong _selectionRowId;
    private ViewportPoint _lastSelectionCell;
    private IPointer? _selectionPointer;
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
        Terminal.SizeChanged += OnTerminalSizeChanged;
        Terminal.PropertyChanged += OnTerminalPropertyChanged;
        Terminal.Layers.Add(new TerminalSelectionLayer());
        AttachTerminalMenu();
    }

    internal TerminalView TerminalControl => Terminal;

    internal void SetAccessibleName(string name) =>
        AutomationProperties.SetName(Terminal, name);

    internal PtySize CurrentPtySize()
    {
        if (Terminal.Bounds.Width <= 32 || Terminal.Bounds.Height <= 32)
        {
            return new PtySize();
        }

        var size = Terminal.GridSizeFor(Terminal.Bounds.Size);
        return new PtySize(
            (uint)Math.Clamp(size.Columns, 1, 1000),
            (uint)Math.Clamp(size.Rows, 1, 1000),
            (uint)Math.Max(0, size.Columns * size.CellWidth),
            (uint)Math.Max(0, size.Rows * size.CellHeight));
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
        if (_pane is not { } pane || !args.TryGetPosition(Terminal, out _))
        {
            return;
        }

        if (pane.CanSendInput && pane.IsMouseTracking)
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
                if (pane.CanSendInput)
                {
                    BeginPaste(pane);
                }
            }
            else
            {
                _ = CopySelectionAsync(pane);
            }
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        UnsubscribePane();
        _inputRevision++;
        HideCompletions();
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
                HideCompletions();
            }

            QueueFocus();
        }

        if (e.PropertyName == nameof(TerminalPaneViewModel.Snapshot) &&
            _pane is { } pane)
        {
            if (!CanShowCompletions(pane) ||
                pane.CompletionRevision != _shownCompletionRevision)
            {
                HideCompletions();
            }
            else if (CompletionPanel.IsVisible)
            {
                PositionCompletionPanel();
            }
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
        HideCompletions();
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
        if (e.Property == TerminalView.SnapshotProperty &&
            CompletionPanel.IsVisible)
        {
            PositionCompletionPanel();
        }

        if (e.Property == TerminalView.FontFamilyProperty ||
            e.Property == TerminalView.FontSizeProperty)
        {
            QueueFit();
        }
    }

    private void OnTerminalSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        QueueFit();
        if (CompletionPanel.IsVisible)
        {
            Dispatcher.UIThread.Post(PositionCompletionPanel, DispatcherPriority.Loaded);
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
        if (_pane is not { } pane || e.Handled)
        {
            return;
        }

        var input = e.Input;
        if (input.Action == KeyAction.Release && _localKeys.Remove(input.Key))
        {
            e.Handled = true;
            return;
        }

        if (_localKeys.Contains(input.Key) &&
            input.Key is TerminalKey.Enter or TerminalKey.NumpadEnter or TerminalKey.Tab)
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
                if (pane.CanSendInput)
                {
                    BeginPaste(pane);
                }
            }

            return;
        }

        if (!pane.CanSendInput)
        {
            return;
        }

        if (input.Action != KeyAction.Release &&
            TryHandleCompletionKey(pane, input))
        {
            _localKeys.Add(input.Key);
            e.Handled = true;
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
        if (input.Action != KeyAction.Release)
        {
            _inputRevision++;
            if (pane.CommandCompletionEnabled)
            {
                pane.TrackCompletionKey(in input);
                if (input.Key == TerminalKey.Backspace)
                {
                    ShowCompletions(pane);
                }
                else
                {
                    HideCompletions();
                }
            }
        }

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
            if (pane.CommandCompletionEnabled)
            {
                pane.TrackCompletionText(text);
                ShowCompletions(pane);
            }

            pane.WriteText(text);
        }
    }

    private bool TryHandleCompletionKey(TerminalPaneViewModel pane, KeyInput input)
    {
        if (!pane.CommandCompletionEnabled || !CanShowCompletions(pane))
        {
            HideCompletions();
            return false;
        }

        var modifiers = GetShortcutModifiers(input);
        if (input.Key == TerminalKey.Space && modifiers == KeyMods.Ctrl)
        {
            ShowCompletions(pane, explicitlyRequested: true);
            return true;
        }

        if (modifiers != KeyMods.None || _completions.Count == 0)
        {
            return false;
        }

        if (pane.CompletionRevision != _shownCompletionRevision)
        {
            HideCompletions();
            return false;
        }

        switch (input.Key)
        {
            case TerminalKey.ArrowDown:
            case TerminalKey.ArrowUp:
                var step = input.Key == TerminalKey.ArrowDown ? 1 : -1;
                _selectedCompletion = _selectedCompletion < 0 && step < 0
                    ? _completions.Count - 1
                    : (_selectedCompletion + step + _completions.Count) % _completions.Count;
                UpdateCompletionSelection();
                return true;
            case TerminalKey.ArrowRight when _selectedCompletion >= 0:
                var children = pane.GetCompletionChildren(
                    _completions[_selectedCompletion],
                    out var label);
                if (children.Count == 0)
                {
                    return false;
                }

                _completionParents.Push((
                    _completions,
                    _selectedCompletion,
                    CompletionBranchLabel.Text));
                ShowCompletionLevel(pane, children, 0, label);
                return true;
            case TerminalKey.ArrowLeft:
                return ReturnCompletionLevel(pane);
            case TerminalKey.Enter or TerminalKey.NumpadEnter when _selectedCompletion >= 0:
            case TerminalKey.Tab:
                AcceptCompletion(pane, _completions[Math.Max(0, _selectedCompletion)]);
                return true;
            case TerminalKey.Escape:
                HideCompletions();
                return true;
            default:
                return false;
        }
    }

    private void OnCompletionBackClick(object? sender, RoutedEventArgs args)
    {
        if (_pane is { } pane &&
            CanShowCompletions(pane) &&
            pane.CompletionRevision == _shownCompletionRevision)
        {
            ReturnCompletionLevel(pane);
        }
    }

    private bool ReturnCompletionLevel(TerminalPaneViewModel pane)
    {
        if (!_completionParents.TryPop(out var parent))
        {
            return false;
        }

        ShowCompletionLevel(
            pane,
            parent.Candidates,
            parent.Selected,
            parent.Label);
        return true;
    }

    private void ShowCompletionLevel(
        TerminalPaneViewModel pane,
        IReadOnlyList<PosixCompletionCandidate> candidates,
        int selected,
        string? label)
    {
        ClearCompletionPopup(keepParents: true);
        CompletionBranchLabel.Text = label;
        CompletionBackButton.IsVisible = _completionParents.Count != 0;
        _selectedCompletion = selected;
        AddCompletions(pane, candidates);
    }

    private bool CanShowCompletions(TerminalPaneViewModel pane) =>
        pane.CommandCompletionEnabled &&
        _attached &&
        Terminal.IsFocused &&
        string.IsNullOrEmpty(Terminal.Preedit) &&
        ReferenceEquals(pane, _pane) &&
        pane.CanCompleteInput &&
        Terminal.Snapshot is { } frame &&
        frame.Cursor.Column >= 0 &&
        frame.Cursor.Column < frame.Columns &&
        frame.Cursor.Row >= 0 &&
        frame.Cursor.Row < frame.Rows.Length;

    private void ShowCompletions(
        TerminalPaneViewModel pane,
        bool explicitlyRequested = false)
    {
        ClearCompletionPopup();
        if (!CanShowCompletions(pane))
        {
            return;
        }

        _shownCompletionRevision = pane.CompletionRevision;
        AddCompletions(pane, pane.GetCompletions());
    }

    private void AddCompletions(
        TerminalPaneViewModel pane,
        IReadOnlyList<PosixCompletionCandidate> candidates)
    {
        var added = candidates
            .Where(candidate => !_completions.Any(existing =>
                existing.InsertText == candidate.InsertText))
            .DistinctBy(candidate => candidate.InsertText)
            .Take(_completionParents.Count == 0 ? 8 - _completions.Count : int.MaxValue)
            .ToArray();
        _completions = [.. _completions, .. added];
        var revision = _inputRevision;
        foreach (var completion in added)
        {
            var row = new Arc.Button
            {
                Variant = Arc.ButtonVariant.Ghost,
                Focusable = false,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
            };
            row.Classes.Add("completion-row");
            var description = new TextBlock
            {
                Text = completion.BuiltInChineseDescription ?? completion.Description,
                FontSize = 10,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
            };
            description.Bind(
                TextBlock.ForegroundProperty,
                new DynamicResourceExtension("Subdued"));
            var content = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"),
                ColumnSpacing = 8,
            };
            var labels = new StackPanel { Spacing = 1 };
            var label = new TextBlock
            {
                Text = completion.DisplayText,
                FontSize = 10,
                FontWeight = FontWeight.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
            };
            label.Bind(
                TextBlock.FontFamilyProperty,
                new DynamicResourceExtension("TerminalFontFamily"));
            label.Bind(
                TextBlock.ForegroundProperty,
                new DynamicResourceExtension("Ink"));
            labels.Children.Add(label);
            labels.Children.Add(description);
            content.Children.Add(labels);

            var key = new TextBlock { FontWeight = FontWeight.SemiBold };
            key.Classes.Add("accept");
            var accept = new Border
            {
                Child = key,
                VerticalAlignment = VerticalAlignment.Center,
            };
            accept.Classes.Add("completion-key");
            Grid.SetColumn(accept, 1);
            content.Children.Add(accept);
            if (pane.GetCompletionChildren(completion, out _).Count != 0)
            {
                var arrow = new Arc.ArcGlyph
                {
                    Data = Arc.ArcIcons.ArrowRight,
                    Size = 12,
                    Opacity = 0.52,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                Grid.SetColumn(arrow, 2);
                content.Children.Add(arrow);
            }

            row.Content = content;
            AutomationProperties.SetName(
                row,
                $"{completion.DisplayText} {completion.Description}");
            row.Click += (_, _) =>
            {
                if (revision == _inputRevision)
                {
                    AcceptCompletion(pane, completion);
                }
            };
            CompletionRows.Children.Add(row);
        }

        CompletionBranchLabel.Text ??= Strings.Get("SshSuggestTitle");
        CompletionPanel.IsVisible = _completions.Count > 0;
        if (CompletionPanel.IsVisible)
        {
            UpdateCompletionSelection();
        }
    }

    private void AcceptCompletion(
        TerminalPaneViewModel pane,
        PosixCompletionCandidate completion)
    {
        if (!CanShowCompletions(pane) ||
            pane.CompletionRevision != _shownCompletionRevision ||
            !_completions.Contains(completion) ||
            completion.InsertText.Any(char.IsControl))
        {
            HideCompletions();
            return;
        }

        _inputRevision++;
        pane.TrackCompletionText(completion.InsertText);
        HideCompletions();
        pane.WriteText(completion.InsertText);
    }

    private void UpdateCompletionSelection()
    {
        if (_completions.Count == 0)
        {
            return;
        }

        for (var index = 0; index < CompletionRows.Children.Count; index++)
        {
            var row = (Arc.Button)CompletionRows.Children[index];
            row.Classes.Set("active", index == Math.Max(0, _selectedCompletion));
            row.Classes.Set("preview", _selectedCompletion < 0 && index == 0);
        }

        CompletionRows.Children[Math.Max(0, _selectedCompletion)].BringIntoView();
        PositionCompletionPanel();
    }

    private void PositionCompletionPanel()
    {
        if (!CompletionPanel.IsVisible ||
            Terminal.Snapshot is not { } frame ||
            frame.Cursor.Column < 0 ||
            frame.Cursor.Column >= frame.Columns ||
            frame.Cursor.Row < 0 ||
            frame.Cursor.Row >= frame.Rows.Length)
        {
            return;
        }

        var cursor = Terminal.CursorRectangle;
        var viewport = Terminal.Bounds;
        if (cursor.Width <= 0 ||
            cursor.Height <= 0 ||
            viewport.Width <= 0 ||
            viewport.Height <= 0)
        {
            return;
        }

        const double gap = 8;
        var edge = Terminal.Padding;
        var availableWidth = Math.Max(0, viewport.Width - edge * 2);
        var availableBelow = Math.Max(0, viewport.Height - cursor.Bottom - gap - edge);
        var availableAbove = Math.Max(0, cursor.Top - gap - edge);
        CompletionPanel.Width = Math.Min(540, availableWidth);
        CompletionKeys.IsVisible = CompletionPanel.Width >= 260;
        CompletionPanel.MaxHeight = Math.Min(240, Math.Max(availableBelow, availableAbove));
        var rowWidth = Math.Max(0, CompletionPanel.Width - 2);
        foreach (var row in CompletionRows.Children.OfType<Arc.Button>())
        {
            row.Width = rowWidth;
            if (row.Content is Control content)
            {
                content.Width = Math.Max(
                    0,
                    rowWidth - row.Padding.Left - row.Padding.Right - row.BorderThickness.Left);
            }
        }

        CompletionPanel.Measure(Size.Infinity);
        var height = CompletionPanel.DesiredSize.Height - CompletionPanel.Margin.Top;
        var top = availableBelow >= height
            ? cursor.Bottom + gap
            : cursor.Top - gap - height;
        CompletionPanel.Margin = new Thickness(edge, Math.Max(edge, top), 0, 0);
    }

    private void HideCompletions() => ClearCompletionPopup();

    private void ClearCompletionPopup(bool keepParents = false)
    {
        if (!keepParents)
        {
            _completionParents.Clear();
        }

        CompletionBackButton.IsVisible = false;
        CompletionBranchLabel.Text = null;
        CompletionScrollViewer.Offset = default;
        _selectedCompletion = -1;
        _completions = [];
        CompletionPanel.IsVisible = false;
        CompletionRows.Children.Clear();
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
        HideCompletions();
        if (pane.IsViewingHistory)
        {
            pane.ScrollViewport(ViewportScroll.Bottom);
        }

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

            pane.InvalidateCompletionDraft();
            HideCompletions();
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
        if (_pane is not { } pane || e.Handled)
        {
            return;
        }

        if (_selectionStart.HasValue && e.Kind != TerminalPointerKind.Wheel)
        {
            return;
        }

        if (!pane.CanSendInput)
        {
            if (e.Kind == TerminalPointerKind.Wheel &&
                e.WheelDelta != 0 &&
                !pane.IsAlternateScreenActive)
            {
                HideCompletions();
                pane.ScrollViewport(ViewportScroll.Lines(
                    -(long)Math.CopySign(
                        Math.Max(1, Math.Round(Math.Abs(e.WheelDelta) * 3)),
                        e.WheelDelta)));
                UpdateTerminalSelection(
                    Terminal.CellBounds(
                        _lastSelectionCell.Column,
                        _lastSelectionCell.Row,
                        1).Center,
                    pane,
                    force: true);
                e.Handled = true;
            }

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
                HideCompletions();
                pane.ScrollViewport(ViewportScroll.Lines(
                    -(long)Math.CopySign(
                        Math.Max(1, Math.Round(Math.Abs(e.WheelDelta) * 3)),
                        e.WheelDelta)));
                UpdateTerminalSelection(
                    Terminal.CellBounds(
                        _lastSelectionCell.Column,
                        _lastSelectionCell.Row,
                        1).Center,
                    pane,
                    force: true);
                e.Handled = true;
            }

            return;
        }

        e.Handled = true;
        _inputRevision++;
        pane.InvalidateCompletionDraft();
        HideCompletions();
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
        if (_pane is not { } pane ||
            !e.GetCurrentPoint(Terminal).Properties.IsLeftButtonPressed ||
            pane.CanSendInput && pane.IsMouseTracking &&
                !e.KeyModifiers.HasFlag(KeyModifiers.Shift) ||
            Terminal.CellAt(e.GetPosition(Terminal)) is not { } start ||
            Terminal.Snapshot is not { } frame ||
            (uint)start.Row >= (uint)frame.Rows.Length)
        {
            return;
        }

        Terminal.Focus();
        HideCompletions();
        ResetTerminalSelection(releaseCapture: true);
        _selectionStart = start;
        _selectionRowId = frame.Rows[start.Row].RowId;
        _lastSelectionCell = start;
        _selectionPointer = e.Pointer;
        e.Pointer.Capture(Terminal);
        if (e.ClickCount == 2)
        {
            pane.SelectWord(start);
        }
        else
        {
            pane.ClearSelection();
        }

        _inputRevision++;
    }

    private void OnTerminalSelectionMoved(object? sender, PointerEventArgs e)
    {
        if (_pane is not { } pane ||
            !_selectionStart.HasValue ||
            !ReferenceEquals(e.Pointer, _selectionPointer))
        {
            return;
        }

        e.Handled = true;
        if (e.GetCurrentPoint(Terminal).Properties.IsLeftButtonPressed)
        {
            UpdateTerminalSelection(e.GetPosition(Terminal), pane);
        }
    }

    private void OnTerminalSelectionReleased(
        object? sender,
        PointerReleasedEventArgs e)
    {
        if (!_selectionStart.HasValue ||
            !ReferenceEquals(e.Pointer, _selectionPointer))
        {
            return;
        }

        if (_pane is { } pane)
        {
            UpdateTerminalSelection(e.GetPosition(Terminal), pane);
        }

        ResetTerminalSelection(releaseCapture: true);
        e.Handled = true;
    }

    private void UpdateTerminalSelection(
        Point position,
        TerminalPaneViewModel pane,
        bool force = false)
    {
        if (_selectionStart is not { } start ||
            TerminalCellAt(position) is not { } end ||
            !force && end == _lastSelectionCell ||
            Terminal.Snapshot is not { } frame)
        {
            return;
        }

        _lastSelectionCell = end;
        if ((uint)start.Row >= (uint)frame.Rows.Length ||
            frame.Rows[start.Row].RowId != _selectionRowId)
        {
            var row = Array.FindIndex(
                frame.Rows,
                item => item.RowId == _selectionRowId);
            if (row < 0)
            {
                return;
            }

            start = start with { Row = row };
            _selectionStart = start;
        }

        pane.SelectText(start, end);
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
        _lastSelectionCell = default;
        _selectionRowId = 0;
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
        HideCompletions();
        ResetTerminalSelection(releaseCapture: true);
        _localKeys.Clear();
        var data = pane.EncodeFocus(focused: false);
        if (data.Length > 0)
        {
            _ = pane.WriteAsync(data, CancellationToken.None);
        }
    }
}
