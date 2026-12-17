using System.ComponentModel;
using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Remote.Ssh.Completion;
using Remote.UI.Resources;
using Remote.UI.ViewModels.Sessions;
using Remote.UI.ViewModels.Workspace;
using TKCode.Terminal.Avalonia;
using TKCode.Terminal.Core;
using Arc = TKCode.Arc;

namespace Remote.UI.Views.Sessions;

public partial class SshTerminalPaneView : UserControl
{
    private SshTerminalPaneViewModel? _pane;
    private bool _attached;
    private bool _subscribed;
    private bool _readingClipboard;
    private long _inputRevision;
    private readonly HashSet<TerminalKey> _localKeys = [];
    private IReadOnlyList<PosixCompletionCandidate> _completions = [];
    private readonly Stack<(IReadOnlyList<PosixCompletionCandidate> Candidates, int Selected, string? Label)> _completionParents = [];
    private readonly Dictionary<Control, TextBlock> _completionDescriptions = [];
    private int _selectedCompletion = -1;
    private CancellationTokenSource? _pathCompletion;
    private long _shownCompletionRevision;
    private ViewportPoint? _selectionStart;
    private IPointer? _selectionPointer;
    private bool _selectionMoved;
    private bool _contextMenuWithShift;

    public SshTerminalPaneView()
    {
        InitializeComponent();
        var glassBlurKey = Arc.DesignTokens.GlassPaneTokens.Key(
            Arc.DesignTokens.GlassPaneTokenKind.BlurRadius);
        Resources[glassBlurKey] = 16d;
        InlineTaskPopover.Resources[glassBlurKey] = 16d;
        AttachedToVisualTree += OnAttachedToVisualTree;
        DetachedFromVisualTree += OnDetachedFromVisualTree;
        DataContextChanged += OnDataContextChanged;
        Terminal.KeyPressed += OnKeyPressed;
        Terminal.TextEntered += OnTextEntered;
        Terminal.PointerChanged += OnPointerChanged;
        Terminal.AddHandler(PointerPressedEvent, OnTerminalSelectionPressed, RoutingStrategies.Tunnel);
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
        Terminal.PointerExited += (_, _) => CancelInlineCompletion();
        Terminal.GotFocus += OnTerminalGotFocus;
        Terminal.LostFocus += OnTerminalLostFocus;
        Terminal.SizeChanged += OnTerminalSizeChanged;
        Terminal.PropertyChanged += OnTerminalPropertyChanged;
        Terminal.Layers.Add(new TerminalGlass(Terminal));
        Terminal.Layers.Add(new TerminalSelectionLayer());
        Terminal.Layers.Add(new InlineCompletionLayer(this));
        InlineTaskPopover.Closed += (_, args) =>
        {
            if (args.Reason != Arc.Primitives.DismissReason.PressOutside)
            {
                QueueInlineTaskCloseFocus();
            }
        };
        AttachTerminalMenu();
    }

    private void AttachTerminalMenu()
    {
        var copy = new Arc.MenuEntry();
        var paste = new Arc.MenuEntry();
        var item = new Arc.MenuEntry();
        var menu = new Arc.MenuSurface { FocusReturnTarget = Terminal };
        menu.Items.Add(copy);
        menu.Items.Add(paste);
        menu.Items.Add(item);
        menu.Opened += (_, _) =>
        {
            copy.Header = Strings.Get("SshTerminalCopy");
            copy.IsEnabled = !string.IsNullOrEmpty(_pane?.GetSelectedText());
            paste.Header = Strings.Get("SshTerminalPaste");
            paste.IsEnabled = _pane is { IsConnected: true };
            item.Header = Strings.Get("SshTranslateSelection");
            item.IsEnabled = _pane is { IsConnected: true } pane &&
                             !string.IsNullOrWhiteSpace(pane.GetSelectedText());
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
        item.Click += async (_, _) =>
        {
            if (_pane is { } pane && TopLevel.GetTopLevel(this)?.DataContext is WorkspaceViewModel workspace)
            {
                await workspace.TranslateTerminalSelectionAsync(pane);
            }
        };
        Terminal.AddHandler(ContextRequestedEvent, OnTerminalContextRequested, RoutingStrategies.Tunnel);
        Arc.ContextMenu.SetMenu(Terminal, menu);
    }

    private void OnTerminalContextRequested(object? sender, ContextRequestedEventArgs args)
    {
        var showMenu = _contextMenuWithShift;
        _contextMenuWithShift = false;
        if (_pane is not { IsConnected: true } pane || !args.TryGetPosition(Terminal, out _))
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
        CancelInlineCompletion();
        _pane?.ActivateCommand.Execute(null);
        if (IsPaneHeaderPress(e.Source))
        {
            QueueFocus();
        }

        base.OnPointerPressed(e);
    }

    private bool IsPaneHeaderPress(object? source)
    {
        var current = source as Visual;
        while (current is not null)
        {
            if (ReferenceEquals(current, PaneHeader))
            {
                return true;
            }

            if (current is Button)
            {
                return false;
            }

            current = current.GetVisualParent();
        }

        return false;
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        UnsubscribePane();
        InvalidateInlineTask();
        _inputRevision++;
        HideCompletions();
        ResetTerminalSelection(releaseCapture: true);
        _localKeys.Clear();
        _pane = DataContext as SshTerminalPaneViewModel;
        if (_pane is not null)
        {
            SubscribePane();
            QueueFit();
            QueueFocus();
        }
    }

    private void OnPanePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SshTerminalPaneViewModel.IsActive) or
            nameof(SshTerminalPaneViewModel.IsConnected))
        {
            if (_pane is not { IsActive: true, IsConnected: true })
            {
                _inputRevision++;
                HideCompletions();
                InvalidateInlineTask();
            }

            QueueFocus();
        }

        if (e.PropertyName == nameof(SshTerminalPaneViewModel.Snapshot))
        {
            if (_pane is not { } pane)
            {
                InvalidateInlineTask();
                return;
            }

            if (!CanShowCompletions(pane) ||
                pane.CompletionRevision != _shownCompletionRevision)
            {
                HideCompletions();
            }
            else if (CompletionPanel.IsVisible)
            {
                PositionCompletionPanel();
            }

            RefreshInlineCompletion();
            ObserveInlineTaskTerminalState(pane);
        }
    }

    private void OnAttachedToVisualTree(object? sender, VisualTreeAttachmentEventArgs e)
    {
        _attached = true;
        SubscribeTranslationSettings();
        SubscribeInlineCompletionSettings();
        SubscribeInlineTaskSettings();
        SubscribePane();
        QueueFit();
        QueueFocus();
        RefreshInlineTaskSurface();
    }

    private void OnDetachedFromVisualTree(object? sender, VisualTreeAttachmentEventArgs e)
    {
        _attached = false;
        _inputRevision++;
        HideCompletions();
        ResetTerminalSelection(releaseCapture: true);
        _localKeys.Clear();
        UnsubscribePane();
        UnsubscribeTranslationSettings();
        UnsubscribeInlineCompletionSettings();
        UnsubscribeInlineTaskSettings();
    }

    private void SubscribePane()
    {
        if (!_attached ||
            _subscribed ||
            _pane is null)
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

    private void OnTerminalSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        QueueFit();
        if (CompletionPanel.IsVisible)
        {
            Dispatcher.UIThread.Post(PositionCompletionPanel, DispatcherPriority.Loaded);
        }

        PositionInlineTaskButton();
    }

    private void OnTerminalPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == TerminalView.SnapshotProperty)
        {
            PositionInlineTaskActions();
        }

        if (e.Property == TerminalView.FontFamilyProperty ||
            e.Property == TerminalView.FontSizeProperty)
        {
            QueueFit();
        }
    }

    private void QueueFit()
    {
        Dispatcher.UIThread.Post(Fit, DispatcherPriority.Loaded);
    }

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

    private void QueueInlineTaskCloseFocus()
    {
        var pane = _pane;
        if (pane is null)
        {
            return;
        }

        Dispatcher.UIThread.Post(
            () =>
            {
                var focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
                if (focused is null || ReferenceEquals(focused, InlineTaskButton))
                {
                    FocusTerminal(pane);
                }
            },
            DispatcherPriority.Input);
    }

    private void FocusTerminal(SshTerminalPaneViewModel pane)
    {
        if (!_attached ||
            !ReferenceEquals(pane, _pane) ||
            !ReferenceEquals(pane, DataContext) ||
            !pane.IsActive ||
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

        if (!string.IsNullOrEmpty(Terminal.Preedit))
        {
            return;
        }

        var modifiers = GetShortcutModifiers(input);
        if (input.Action != KeyAction.Release &&
            (input.Key == TerminalKey.C && (modifiers == (KeyMods.Ctrl | KeyMods.Shift) ||
                OperatingSystem.IsMacOS() && modifiers == KeyMods.Super ||
                modifiers == KeyMods.Ctrl && !string.IsNullOrEmpty(pane.GetSelectedText())) ||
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

        if (input.Action != KeyAction.Release &&
            (TryHandleInlineTaskKey(pane, input) ||
             TryHandleCompletionKey(pane, input) ||
             TryHandleInlineCompletionKey(pane, input)))
        {
            _localKeys.Add(input.Key);
            e.Handled = true;
            return;
        }

        var data = pane.EncodeKey(in input);
        if (data.Length == 0)
        {
            return;
        }

        e.Handled = true;
        if (input.Action != KeyAction.Release)
        {
            CancelInlineCompletion();
            _inputRevision++;
            pane.TrackCompletionKey(in input);
            if (input.Key == TerminalKey.Backspace)
            {
                ShowCompletions(pane);
            }
            else if (!pane.CanCompleteInput)
            {
                HideCompletions();
            }
        }

        _ = pane.Session.SendKeyInputAsync(pane, data);
    }

    private void OnTextEntered(object? sender, string text)
    {
        if (_pane is { } pane && text.Length > 0)
        {
            if (pane.IsViewingHistory)
            {
                pane.ScrollViewport(ViewportScroll.Bottom);
            }

            if (_inlineTaskState is not (InlineTaskUiState.Idle or InlineTaskUiState.Stopped or
                InlineTaskUiState.Completed or InlineTaskUiState.Failed))
            {
                InvalidateInlineTask();
            }

            CancelInlineCompletion();
            _inputRevision++;
            pane.TrackCompletionText(text);
            ShowCompletions(pane);
            _ = pane.Session.SendTextInputAsync(pane, text);
        }
    }

    private bool TryHandleCompletionKey(SshTerminalPaneViewModel pane, KeyInput input)
    {
        if (!CanShowCompletions(pane))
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
                var children = pane.GetCompletionChildren(_completions[_selectedCompletion], out var label);
                if (children.Count == 0)
                {
                    return false;
                }

                _completionParents.Push((_completions, _selectedCompletion, CompletionBranchLabel.Text));
                ShowCompletionLevel(pane, children, 0, label);
                return true;
            case TerminalKey.ArrowLeft:
                return ReturnCompletionLevel(pane);
            case TerminalKey.Tab when _selectedCompletion >= 0:
                AcceptCompletion(pane, _completions[_selectedCompletion]);
                return true;
            case TerminalKey.Escape:
                pane.DismissPrediction();
                HideCompletions();
                return true;
            default:
                return false;
        }
    }

    private void OnCompletionBackClick(object? sender, RoutedEventArgs args)
    {
        if (_pane is { } pane && CanShowCompletions(pane) && pane.CompletionRevision == _shownCompletionRevision)
        {
            ReturnCompletionLevel(pane);
        }
    }

    private bool ReturnCompletionLevel(SshTerminalPaneViewModel pane)
    {
        if (!_completionParents.TryPop(out var parent))
        {
            return false;
        }

        ShowCompletionLevel(pane, parent.Candidates, parent.Selected, parent.Label);
        return true;
    }

    private void ShowCompletionLevel(SshTerminalPaneViewModel pane,
        IReadOnlyList<PosixCompletionCandidate> candidates, int selected, string? label)
    {
        ClearCompletionPopup(keepParents: true);
        CompletionBranchLabel.Text = label;
        CompletionBackButton.IsVisible = _completionParents.Count != 0;
        AddCompletions(pane, candidates);
        _selectedCompletion = selected;
        UpdateCompletionSelection();
    }

    private bool CanShowCompletions(SshTerminalPaneViewModel pane) =>
        _attached && !IsInlineTaskInProgress(_inlineTaskState) &&
        Terminal.IsFocused && string.IsNullOrEmpty(Terminal.Preedit) &&
        ReferenceEquals(pane, _pane) && pane.CanCompleteInput &&
        Terminal.Snapshot is { } frame &&
        frame.Cursor.Column >= 0 && frame.Cursor.Column < frame.Columns &&
        frame.Cursor.Row >= 0 && frame.Cursor.Row < frame.Rows.Length;

    private void PositionCompletionPanel()
    {
        if (!CompletionPanel.IsVisible || Terminal.Snapshot is not { } frame ||
            frame.Cursor.Column < 0 || frame.Cursor.Column >= frame.Columns ||
            frame.Cursor.Row < 0 || frame.Cursor.Row >= frame.Rows.Length)
        {
            return;
        }

        var cursor = Terminal.CursorRectangle;
        var viewport = Terminal.Bounds;
        if (cursor.Width <= 0 || cursor.Height <= 0 || viewport.Width <= 0 || viewport.Height <= 0)
        {
            return;
        }

        const double gap = 4;
        const double edge = 8;
        var availableWidth = Math.Max(0, viewport.Width - edge * 2);
        var availableBelow = Math.Max(0, viewport.Height - cursor.Bottom - gap - edge);
        var availableAbove = Math.Max(0, cursor.Top - gap - edge);
        CompletionPanel.MaxWidth = Math.Min(360, availableWidth);
        CompletionPanel.MaxHeight = Math.Min(240, Math.Max(availableBelow, availableAbove));
        var rowWidth = Math.Max(
            0,
            CompletionPanel.MaxWidth -
            CompletionPanel.Padding.Left -
            CompletionPanel.Padding.Right);
        foreach (var row in CompletionRows.Children.OfType<Arc.Button>())
        {
            row.Width = rowWidth;
            if (row.Content is Control content)
            {
                content.Width = Math.Max(
                    0,
                    rowWidth - row.Padding.Left - row.Padding.Right);
            }
        }

        CompletionPanel.Measure(new Size(CompletionPanel.MaxWidth, CompletionPanel.MaxHeight));
        var size = CompletionPanel.DesiredSize;
        if (size.Width <= 0 || size.Height <= 0)
        {
            return;
        }

        var maxX = Math.Max(edge, viewport.Width - edge - size.Width);
        var maxY = Math.Max(edge, viewport.Height - edge - size.Height);
        var x = Math.Clamp(cursor.Right + gap, edge, maxX);
        var y = availableBelow >= size.Height ? cursor.Bottom + gap : cursor.Top - gap - size.Height;
        CompletionPanel.Margin = new Thickness(x, Math.Clamp(y, edge, maxY), 0, 0);
    }

    private void ShowCompletions(SshTerminalPaneViewModel pane, bool explicitlyRequested = false)
    {
        ClearCompletionPopup();
        if (!CanShowCompletions(pane))
        {
            CancelInlineCompletion();
            return;
        }

        _shownCompletionRevision = pane.CompletionRevision;
        AddCompletions(pane, pane.GetCompletions());
        var request = new CancellationTokenSource();
        _pathCompletion = request;
        _ = CompletePathsAsync(pane, explicitlyRequested, request);
    }

    private async Task CompletePathsAsync(
        SshTerminalPaneViewModel pane, bool explicitlyRequested, CancellationTokenSource request)
    {
        var revision = _inputRevision;
        var generation = pane.CurrentHandleGeneration;
        try
        {
            var paths = await pane.GetPathCompletionsAsync(explicitlyRequested, request.Token);
            if (ReferenceEquals(_pathCompletion, request) &&
                IsInputCurrent(pane, generation, revision) && CanShowCompletions(pane) &&
                pane.CompletionRevision == _shownCompletionRevision)
            {
                AddCompletions(pane, paths);
            }
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            if (ReferenceEquals(_pathCompletion, request) && IsInputCurrent(pane, generation, revision))
            {
                pane.Session.ReportPaneFailure(pane, exception);
            }
        }
        finally
        {
            if (ReferenceEquals(_pathCompletion, request))
            {
                _pathCompletion = null;
            }

            request.Dispose();
        }
    }

    private void AddCompletions(SshTerminalPaneViewModel pane, IReadOnlyList<PosixCompletionCandidate> candidates)
    {
        var added = candidates.Where(candidate => !_completions.Any(existing =>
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
                MinHeight = 37,
                Padding = new Thickness(8, 0),
            };
            row.Classes.Add("completion-row");
            var description = new TextBlock
            {
                Text = GetInlineDescription(completion),
                FontSize = (double)(Application.Current?.Resources["UiFontSize11"] ?? 11d),
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
            };
            description.Bind(
                TextBlock.ForegroundProperty,
                new DynamicResourceExtension("TerminalMuted"));
            var content = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
                ColumnSpacing = 8,
            };
            content.Children.Add(new Arc.ArcGlyph
            {
                Data = Arc.ArcIcons.Terminal,
                Size = 14,
                Opacity = 0.72,
                VerticalAlignment = VerticalAlignment.Center,
            });
            var labels = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("Auto,*"),
                ColumnSpacing = 10,
            };
            var label = new TextBlock
            {
                Text = completion.DisplayText,
                FontWeight = FontWeight.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
            };
            label.Bind(
                TextBlock.FontFamilyProperty,
                new DynamicResourceExtension("TerminalFontFamily"));
            label.Bind(
                TextBlock.ForegroundProperty,
                new DynamicResourceExtension("TerminalInk"));
            labels.Children.Add(label);
            Grid.SetColumn(description, 1);
            labels.Children.Add(description);
            Grid.SetColumn(labels, 1);
            content.Children.Add(labels);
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
                $"{completion.DisplayText} {GetInlineDescription(completion)}");
            _completionDescriptions[row] = description;

            row.Click += (_, _) =>
            {
                if (revision == _inputRevision)
                {
                    AcceptCompletion(pane, completion);
                }
            };
            CompletionRows.Children.Add(row);
        }

        CompletionCount.Text = _completions.Count.ToString(
            CultureInfo.InvariantCulture);
        CompletionPanel.IsVisible = _completions.Count > 0;
        if (CompletionPanel.IsVisible)
        {
            PositionCompletionPanel();
        }
    }

    private void AcceptCompletion(SshTerminalPaneViewModel pane, PosixCompletionCandidate completion)
    {
        if (!CanShowCompletions(pane) || pane.CompletionRevision != _shownCompletionRevision ||
            !_completions.Contains(completion) ||
            completion.InsertText.Any(char.IsControl))
        {
            HideCompletions();
            return;
        }

        _inputRevision++;
        pane.TrackCompletionText(completion.InsertText);
        HideCompletions();
        _ = pane.Session.SendTextInputAsync(pane, completion.InsertText);
    }

    private void UpdateCompletionSelection()
    {
        for (var index = 0; index < CompletionRows.Children.Count; index++)
        {
            var row = (Arc.Button)CompletionRows.Children[index];
            row.Classes.Set("active", index == _selectedCompletion);
        }

        CompletionRows.Children[_selectedCompletion].BringIntoView();
        PositionCompletionPanel();
    }

    private void HideCompletions()
    {
        CancelInlineCompletion();
        ClearCompletionPopup();
    }

    private void ClearCompletionPopup(bool keepParents = false)
    {
        if (!keepParents)
        {
            _completionParents.Clear();
        }

        CompletionBackButton.IsVisible = false;
        CompletionBranchLabel.Text = null;
        CompletionCount.Text = null;
        CompletionScrollViewer.Offset = default;
        CancelCompletionTranslations();
        var request = _pathCompletion;
        _pathCompletion = null;
        request?.Cancel();
        _selectedCompletion = -1;
        _completions = [];
        _completionDescriptions.Clear();
        CompletionPanel.IsVisible = false;
        CompletionRows.Children.Clear();
    }

    private static string GetInlineDescription(PosixCompletionCandidate candidate) =>
        candidate.BuiltInChineseDescription ?? candidate.Description;

    private static bool IsPasteKey(KeyInput input)
    {
        var modifiers = GetShortcutModifiers(input);
        return (input.Key == TerminalKey.V && (modifiers == KeyMods.Ctrl ||
                modifiers == (KeyMods.Ctrl | KeyMods.Shift) || OperatingSystem.IsMacOS() && modifiers == KeyMods.Super)) ||
               (input.Key == TerminalKey.Insert && modifiers == KeyMods.Shift);
    }

    private static KeyMods GetShortcutModifiers(KeyInput input) =>
        input.Mods & (KeyMods.Ctrl | KeyMods.Shift | KeyMods.Alt | KeyMods.Super);

    private async Task CopySelectionAsync(SshTerminalPaneViewModel pane)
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
            pane.Session.ReportPaneFailure(pane, exception);
        }
    }

    private void BeginPaste(SshTerminalPaneViewModel pane)
    {
        if (_readingClipboard || !pane.IsConnected || !string.IsNullOrEmpty(Terminal.Preedit))
        {
            return;
        }

        Terminal.Focus();
        CancelInlineCompletion();
        if (IsInlineTaskInProgress(_inlineTaskState))
        {
            InvalidateInlineTask();
        }

        _ = PasteAsync(pane, ++_inputRevision);
    }

    private async Task PasteAsync(SshTerminalPaneViewModel pane, long revision)
    {
        var generation = pane.CurrentHandleGeneration;
        var epoch = pane.Session.InputEpoch;
        if (pane.IsViewingHistory)
        {
            pane.ScrollViewport(ViewportScroll.Bottom);
        }

        _readingClipboard = true;
        try
        {
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            using var data = clipboard is null ? null : await clipboard.TryGetDataAsync();
            var text = data is null ? null : await data.TryGetTextAsync();
            if (!IsInputCurrent(pane, generation, revision) || string.IsNullOrEmpty(text))
            {
                return;
            }

            var outcome = pane.EncodePaste(text, out var encoded);
            if (outcome == PasteOutcome.RequiresConfirmation)
            {
                var context = pane.GetPasteContext();
                var input = new Arc.Textarea
                {
                    Text = text,
                    Label = pane.Endpoint,
                    FrameHeight = 160,
                    IsResizable = false,
                };
                var result = await Arc.Dialog.ShowAsync(this, Strings.Get("SshTerminalPastePreview"), input,
                    Strings.Get("SshTerminalPasteBehavior"),
                    new Arc.DialogAction(Strings.Get("Cancel"), false, Arc.ButtonVariant.Secondary),
                    new Arc.DialogAction(Strings.Get("SshTerminalPasteSend"), true, Arc.ButtonVariant.Primary));
                if (result is not true || !_attached || !ReferenceEquals(pane, _pane) ||
                    generation != pane.CurrentHandleGeneration || !pane.Session.IsInputAllowed(epoch))
                {
                    return;
                }

                QueueFocus();
                if (context is null || context != pane.GetPasteContext())
                {
                    pane.Session.Notice = Strings.Get("SshTerminalPasteStale");
                    return;
                }

                outcome = pane.EncodePaste(input.Text ?? string.Empty, out encoded, confirmed: true);
            }

            if (outcome != PasteOutcome.Written)
            {
                pane.Session.Notice = Strings.Get("SshTerminalPasteUnsafe", Strings.Culture);
                return;
            }

            pane.InvalidateCompletionDraft();
            HideCompletions();
            await pane.Session.SendKeyInputAsync(pane, encoded);
        }
        catch (Exception exception)
        {
            if (_attached && ReferenceEquals(pane, _pane) && generation == pane.CurrentHandleGeneration &&
                pane.Session.IsInputAllowed(epoch))
            {
                pane.Session.ReportPaneFailure(pane, exception);
            }
        }
        finally
        {
            _readingClipboard = false;
        }
    }

    private bool IsInputCurrent(SshTerminalPaneViewModel pane, long? generation, long revision) =>
        _attached && Terminal.IsFocused && ReferenceEquals(pane, _pane) &&
        pane.IsActive && pane.IsConnected && pane.Session.IsSelected &&
        generation == pane.CurrentHandleGeneration && revision == _inputRevision;

    private void OnPointerChanged(object? sender, TerminalPointerEventArgs e)
    {
        if (_pane is null || e.Handled)
        {
            return;
        }

        if (_selectionStart.HasValue && e.Kind != TerminalPointerKind.Wheel)
        {
            return;
        }

        var mouse = e.Mouse;
        if (e.Kind == TerminalPointerKind.Wheel && e.WheelDelta != 0 && _pane.IsMouseTracking)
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
        var data = _pane.EncodeMouse(
            in mouse,
            in geometry,
            e.Mouse.Button != TKCode.Terminal.Core.MouseButton.None);
        if (data.Length == 0 && e.Kind == TerminalPointerKind.Wheel && e.WheelDelta != 0 &&
            _pane.IsAlternateScreenActive && !_pane.IsMouseTracking)
        {
            var key = e.WheelDelta > 0 ? TerminalKey.ArrowUp : TerminalKey.ArrowDown;
            var arrow = _pane.EncodeKey(new KeyInput(key, KeyAction.Press, KeyMods.None));
            var count = (int)Math.Clamp(Math.Round(Math.Abs(e.WheelDelta) * 3), 1, 30);
            data = Enumerable.Repeat(arrow, count).SelectMany(bytes => bytes).ToArray();
        }
        if (data.Length == 0)
        {
            if (e.Kind == TerminalPointerKind.Wheel && !_pane.IsAlternateScreenActive && e.WheelDelta != 0)
            {
                _pane.ScrollViewport(ViewportScroll.Lines(-(long)Math.CopySign(
                    Math.Max(1, Math.Round(Math.Abs(e.WheelDelta) * 3)), e.WheelDelta)));
                HideCompletions();
                e.Handled = true;
                return;
            }

            return;
        }

        e.Handled = true;
        if (IsInlineTaskInProgress(_inlineTaskState))
        {
            InvalidateInlineTask();
        }

        _inputRevision++;
        _pane.InvalidateCompletionDraft();
        HideCompletions();
        _ = _pane.Session.SendMouseInputAsync(_pane, data);
    }

    private void OnTerminalSelectionPressed(object? sender, PointerPressedEventArgs e)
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
        if (_pane is not { } pane || !e.GetCurrentPoint(Terminal).Properties.IsLeftButtonPressed ||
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
        HideCompletions();
        if (IsInlineTaskInProgress(_inlineTaskState))
        {
            InvalidateInlineTask();
        }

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

    private void OnTerminalSelectionReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_selectionStart is not { } start ||
            !ReferenceEquals(e.Pointer, _selectionPointer))
        {
            return;
        }

        var pane = _pane;
        var end = TerminalCellAt(e.GetPosition(Terminal));
        var selectionChanged = _selectionMoved || end is { } cell && start != cell;
        ResetTerminalSelection(releaseCapture: true);
        if (selectionChanged && pane is not null && end is { } selected)
        {
            pane.SelectText(start, selected);
        }

        e.Handled = true;
    }

    private void OnTerminalSelectionCaptureLost(object? sender, PointerCaptureLostEventArgs e)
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
        var column = (int)Math.Floor((position.X * scaling - padding) / metrics.CellWidth);
        var row = (int)Math.Floor((position.Y * scaling - padding) / metrics.CellHeight);
        return new ViewportPoint(
            Math.Clamp(column, 0, frame.Columns - 1),
            Math.Clamp(row, 0, frame.Rows.Length - 1));
    }

    private void OnTerminalGotFocus(object? sender, FocusChangedEventArgs e)
    {
        if (_pane is null)
        {
            return;
        }

        _pane.ActivateCommand.Execute(null);
        _ = _pane.Session.SendFocusAsync(_pane, focused: true);
    }

    private void OnTerminalLostFocus(object? sender, RoutedEventArgs e)
    {
        if (_pane is not null)
        {
            _inputRevision++;
            HideCompletions();
            ResetTerminalSelection(releaseCapture: true);
            _localKeys.Clear();
            _ = _pane.Session.SendFocusAsync(_pane, focused: false);
        }
    }

    internal sealed class TerminalGlass(TerminalView terminal) : ITerminalRenderLayer
    {
        public TerminalLayerPlacement Placement => TerminalLayerPlacement.BelowText;
        private static readonly RenderTargetBitmap Pixel = CreatePixel();

        private static RenderTargetBitmap CreatePixel()
        {
            var pixel = new RenderTargetBitmap(new PixelSize(1, 1));
            using var draw = pixel.CreateDrawingContext();
            draw.FillRectangle(Brushes.White, new Rect(0, 0, 1, 1));
            return pixel;
        }

        public void Render(DrawingContext draw, TerminalRenderContext context)
        {
            using (draw.PushRenderOptions(new RenderOptions { BitmapBlendingMode = BitmapBlendingMode.DestinationOut }))
            {
                ClearDefault(draw, context);
            }
        }

        private void ClearDefault(DrawingContext draw, TerminalRenderContext context)
        {
            var bounds = new Rect(terminal.Bounds.Size);
            var rows = context.Frame.Rows;
            var columns = context.Frame.Columns;
            if (rows.Length == 0 || columns == 0)
            {
                Clear(draw, bounds, 0, 0, bounds.Width, bounds.Height);
                return;
            }

            var grid = context.CellBounds(0, 0, columns);
            var lastRow = context.CellBounds(0, rows.Length - 1, columns);
            Clear(draw, bounds, 0, 0, bounds.Width, grid.Top);
            Clear(draw, bounds, 0, lastRow.Bottom, bounds.Width, bounds.Height);
            Clear(draw, bounds, 0, grid.Top, grid.Left, lastRow.Bottom);
            Clear(draw, bounds, grid.Right, grid.Top, bounds.Width, lastRow.Bottom);

            var fullRowStart = -1;
            for (var row = 0; row < rows.Length; row++)
            {
                var cells = rows[row].Cells;
                if (HasOnlyDefaultBackground(rows[row], cells))
                {
                    if (fullRowStart < 0)
                    {
                        fullRowStart = row;
                    }
                    continue;
                }

                if (fullRowStart >= 0)
                {
                    ClearRows(draw, bounds, context, fullRowStart, row - 1, columns);
                    fullRowStart = -1;
                }

                var start = -1;
                for (var column = 0; column < cells.Length; column++)
                {
                    var isDefault = IsDefaultBackground(rows[row], cells[column]);
                    if (isDefault && start < 0)
                    {
                        start = column;
                    }
                    else if (!isDefault && start >= 0)
                    {
                        var boundsOfRun = context.CellBounds(start, row, column - start);
                        Clear(draw, bounds, boundsOfRun.Left, boundsOfRun.Top, boundsOfRun.Right, boundsOfRun.Bottom);
                        start = -1;
                    }
                }

                if (start >= 0)
                {
                    var boundsOfRun = context.CellBounds(start, row, cells.Length - start);
                    Clear(draw, bounds, boundsOfRun.Left, boundsOfRun.Top, boundsOfRun.Right, boundsOfRun.Bottom);
                }
            }

            if (fullRowStart >= 0)
            {
                ClearRows(draw, bounds, context, fullRowStart, rows.Length - 1, columns);
            }
        }

        private static bool HasOnlyDefaultBackground(RowSnapshot row, ulong[] cells)
        {
            foreach (var cell in cells)
            {
                if (!IsDefaultBackground(row, cell))
                {
                    return false;
                }
            }

            return true;
        }

        private static bool IsDefaultBackground(RowSnapshot row, ulong cell)
        {
            var style = row.Styles[TCell.StyleIndex(cell)];
            return !style.Flags.HasFlag(StyleFlags.Inverse) && style.Background.IsDefault;
        }

        private static void ClearRows(
            DrawingContext draw,
            Rect bounds,
            TerminalRenderContext context,
            int firstRow,
            int lastRow,
            int columns)
        {
            var top = context.CellBounds(0, firstRow, columns);
            var bottom = context.CellBounds(0, lastRow, columns);
            Clear(draw, bounds, top.Left, top.Top, bottom.Right, bottom.Bottom);
        }

        private static void Clear(
            DrawingContext draw,
            Rect bounds,
            double left,
            double top,
            double right,
            double bottom)
        {
            left = Math.Clamp(left, 0, bounds.Width);
            top = Math.Clamp(top, 0, bounds.Height);
            right = Math.Clamp(right, 0, bounds.Width);
            bottom = Math.Clamp(bottom, 0, bounds.Height);
            if (right <= left || bottom <= top)
            {
                return;
            }

            draw.DrawImage(Pixel, new Rect(left, top, right - left, bottom - top));
        }
    }
}
