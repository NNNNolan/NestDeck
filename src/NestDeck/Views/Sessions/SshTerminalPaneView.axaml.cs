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
using NestDeck.Ssh.Completion;
using NestDeck.Resources;
using NestDeck.ViewModels.Sessions;
using NestDeck.ViewModels.Workspace;
using TKCode.Terminal.Avalonia;
using TKCode.Terminal.Core;
using Arc = TKCode.Arc;

namespace NestDeck.Views.Sessions;

public partial class SshTerminalPaneView : UserControl
{
    private SshTerminalPaneViewModel? _pane;
    private bool _attached;
    private bool _readingClipboard;
    private long _inputRevision;
    private readonly HashSet<TerminalKey> _localKeys = [];
    private IReadOnlyList<PosixCompletionCandidate> _completions = [];
    private readonly Stack<(IReadOnlyList<PosixCompletionCandidate> Candidates, int Selected, string? Label)> _completionParents = [];
    private readonly Dictionary<Control, TextBlock> _completionDescriptions = [];
    private int _selectedCompletion = -1;
    private CancellationTokenSource? _pathCompletion;
    private bool _tabPending;
    private long _shownCompletionRevision;
    private ViewportPoint _selectionStart;
    private ulong _selectionRowId;
    private ViewportPoint _lastSelectionCell;
    private IPointer? _selectionPointer;
    private bool _contextMenuWithShift;

    public SshTerminalPaneView()
    {
        InitializeComponent();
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
        HistoryScroll.AddHandler(PointerPressedEvent, (_, _) =>
        {
            _pane?.ActivateCommand.Execute(null);
            QueueFocus();
        }, RoutingStrategies.Tunnel);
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
        SubscribePane();
    }

    private void OnPanePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SshTerminalPaneViewModel.IsDisposed))
        {
            UnsubscribePane();
            return;
        }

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

            SyncHistoryScroll();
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
        RefreshInlineTaskSurface();
    }

    private void OnDetachedFromVisualTree(object? sender, VisualTreeAttachmentEventArgs e)
    {
        _attached = false;
        UnsubscribePane();
        UnsubscribeTranslationSettings();
        UnsubscribeInlineCompletionSettings();
        UnsubscribeInlineTaskSettings();
    }

    private void SubscribePane()
    {
        if (!_attached || _pane is not null ||
            DataContext is not SshTerminalPaneViewModel { IsDisposed: false } pane)
        {
            return;
        }

        _pane = pane;
        _pane.PropertyChanged += OnPanePropertyChanged;
        SyncHistoryScroll();
        QueueFit();
        QueueFocus();
    }

    private void UnsubscribePane()
    {
        if (_pane is null)
        {
            return;
        }

        _pane.PropertyChanged -= OnPanePropertyChanged;
        _pane = null;
        HistoryScroll.IsVisible = false;
        _inputRevision++;
        InvalidateInlineTask();
        HideCompletions();
        ResetTerminalSelection(releaseCapture: true);
        _localKeys.Clear();
    }

    private void SyncHistoryScroll()
    {
        if (_pane?.Snapshot is not { Scrollbar: var bar } || bar.Length <= 0 ||
            bar.Total <= bar.Length || _pane.IsAlternateScreenActive)
        {
            HistoryScroll.IsVisible = false;
            return;
        }

        // The terminal renders only the visible rows. Give Arc the corresponding full history height.
        HistoryScroll.IsVisible = true;
        HistoryExtent.Height = HistoryScroll.Viewport.Height * bar.Total / bar.Length;
        var travel = HistoryScroll.Extent.Height - HistoryScroll.Viewport.Height;
        HistoryScroll.Offset = new Vector(0, travel * bar.Offset / (bar.Total - bar.Length));
    }

    private void OnHistoryScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (!HistoryScroll.IsVisible || _pane?.Snapshot is not { Scrollbar: var bar })
        {
            return;
        }

        if (e.ExtentDelta.Y != 0 || e.ViewportDelta.Y != 0)
        {
            SyncHistoryScroll();
            return;
        }

        var travel = HistoryScroll.Extent.Height - HistoryScroll.Viewport.Height;
        if (travel <= 0)
        {
            return;
        }

        var row = (long)Math.Round(HistoryScroll.Offset.Y / travel * (bar.Total - bar.Length));
        if (row != bar.Offset)
        {
            _pane.ScrollViewport(ViewportScroll.ToRow(row));
        }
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

        if (input.Action != KeyAction.Press && _localKeys.Contains(input.Key) &&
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

        if (input.Action == KeyAction.Press && pane.IsViewingHistory)
        {
            pane.ScrollViewport(ViewportScroll.Bottom);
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

        var pendingPathKey = _pathCompletion is not null && input.Key is TerminalKey.Tab or TerminalKey.Escape;
        if (modifiers != KeyMods.None || (_completions.Count == 0 && !pendingPathKey))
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
            case TerminalKey.Tab when _completions.Count == 0:
                _tabPending = true;
                return true;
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
            case TerminalKey.Enter or TerminalKey.NumpadEnter when _selectedCompletion >= 0:
            case TerminalKey.Tab:
                AcceptCompletion(pane, _completions[Math.Max(0, _selectedCompletion)]);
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
        _selectedCompletion = selected;
        AddCompletions(pane, candidates);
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
        var top = availableBelow >= height ? cursor.Bottom + gap : cursor.Top - gap - height;
        CompletionPanel.Margin = new Thickness(edge, Math.Max(edge, top), 0, 0);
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
                if (_tabPending && paths.Count == 1)
                {
                    AcceptCompletion(pane, paths[0]);
                }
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
            };
            row.Classes.Add("completion-row");
            var description = new TextBlock
            {
                Text = GetInlineDescription(completion),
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
            var accept = new Border { Child = key, VerticalAlignment = VerticalAlignment.Center };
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

        CompletionBranchLabel.Text ??= Strings.Get("SshSuggestTitle");
        CompletionPanel.IsVisible = _completions.Count > 0;
        if (CompletionPanel.IsVisible)
        {
            UpdateCompletionSelection();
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
        pane.TrackCompletionText(completion.InsertText, isPath: completion.Kind == PosixCompletionKind.Path);
        HideCompletions();
        _ = pane.Session.SendTextInputAsync(pane, completion.InsertText);
        if (completion.Kind == PosixCompletionKind.Path && completion.InsertText.EndsWith('/'))
        {
            ShowCompletions(pane, explicitlyRequested: true);
        }
    }

    private void UpdateCompletionSelection()
    {
        for (var index = 0; index < CompletionRows.Children.Count; index++)
        {
            var row = (Arc.Button)CompletionRows.Children[index];
            row.Classes.Set("active", index == Math.Max(0, _selectedCompletion));
            row.Classes.Set("preview", _selectedCompletion < 0 && index == 0);
        }

        CompletionRows.Children[Math.Max(0, _selectedCompletion)].BringIntoView();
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
        CompletionScrollViewer.Offset = default;
        CancelCompletionTranslations();
        var request = _pathCompletion;
        _pathCompletion = null;
        _tabPending = false;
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
                var selection = pane.SelectionRevision;
                await clipboard.SetTextAsync(text);
                if (ReferenceEquals(_pane, pane) && pane.SelectionRevision == selection)
                {
                    pane.ClearSelection();
                }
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

        if (_selectionPointer is not null && e.Kind != TerminalPointerKind.Wheel)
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
            Terminal.CellAt(e.GetPosition(Terminal)) is not { } start ||
            Terminal.Snapshot is not { } frame || (uint)start.Row >= (uint)frame.Rows.Length)
        {
            return;
        }

        Terminal.Focus();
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

        HideCompletions();
        _inputRevision++;
    }

    private void OnTerminalSelectionMoved(object? sender, PointerEventArgs e)
    {
        if (!ReferenceEquals(e.Pointer, _selectionPointer))
        {
            return;
        }

        e.Handled = true;
        if (e.GetCurrentPoint(Terminal).Properties.IsLeftButtonPressed)
        {
            UpdateTerminalSelection(e.GetPosition(Terminal));
        }
    }

    private void UpdateTerminalSelection(Point position)
    {
        // A wheel event can move the viewport under a stationary pointer before release.
        if (_pane is not { } pane || TerminalCellAt(position) is not { } end ||
            end == _lastSelectionCell || Terminal.Snapshot is not { } frame)
        {
            return;
        }

        _lastSelectionCell = end;
        if ((uint)_selectionStart.Row >= (uint)frame.Rows.Length || frame.Rows[_selectionStart.Row].RowId != _selectionRowId)
        {
            // Keep the native selection if the anchor has scrolled out of view.
            var row = 0;
            while (row < frame.Rows.Length && frame.Rows[row].RowId != _selectionRowId)
            {
                row++;
            }
            if (row == frame.Rows.Length)
            {
                return;
            }
            _selectionStart = _selectionStart with { Row = row };
        }
        pane.SelectText(_selectionStart, end);
    }

    private void OnTerminalSelectionReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!ReferenceEquals(e.Pointer, _selectionPointer))
        {
            return;
        }

        UpdateTerminalSelection(e.GetPosition(Terminal));
        ResetTerminalSelection(releaseCapture: true);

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
}
