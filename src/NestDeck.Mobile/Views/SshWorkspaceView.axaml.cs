using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using NestDeck.Mobile.ViewModels;
using TKCode.Arc;
using TKCode.Terminal.Avalonia;
using TKCode.Terminal.Core;

namespace NestDeck.Mobile.Views;

public partial class SshWorkspaceView : UserControl
{
    private const double TouchSlop = 10;
    private readonly DispatcherTimer _longPressTimer = new()
    {
        Interval = TimeSpan.FromMilliseconds(450),
    };
    private readonly DispatcherTimer _resizeTimer = new()
    {
        Interval = TimeSpan.FromMilliseconds(140),
    };
    private IPointer? _touchPointer;
    private int _touchPointerId = -1;
    private Point _touchStart;
    private ViewportPoint _touchAnchor;
    private ViewportPoint _selectionEnd;
    private double _scrollAnchorY;
    private double _scrollRemainder;
    private bool _touchMoved;
    private bool _touchSelecting;
    private bool _hasTerminalSize;
    private int _lastColumns;
    private int _lastRows;

    public SshWorkspaceView()
    {
        InitializeComponent();
        _longPressTimer.Tick += OnLongPressTimerTick;
        _resizeTimer.Tick += OnResizeTimerTick;
        AttachedToVisualTree += (_, _) => ScheduleTerminalSizeUpdate(immediate: true);
        DetachedFromVisualTree += (_, _) =>
        {
            _resizeTimer.Stop();
            ResetTouch(releaseCapture: true);
        };
        DataContextChanged += (_, _) =>
        {
            ResetTouch(releaseCapture: true);
            _hasTerminalSize = false;
            ScheduleTerminalSizeUpdate(immediate: true);
        };
        DraftInput.AddHandler(KeyDownEvent, OnCommandDraftKeyDown, RoutingStrategies.Tunnel);
        Terminal.Layers.Add(new TerminalSelectionLayer());
        Terminal.Layers.Add(new CompletionLayer(this));
        Terminal.AddHandler(PointerPressedEvent, OnTerminalTouchPressed, RoutingStrategies.Tunnel);
        Terminal.AddHandler(
            PointerMovedEvent,
            OnTerminalTouchMoved,
            RoutingStrategies.Bubble,
            handledEventsToo: true);
        Terminal.AddHandler(
            PointerReleasedEvent,
            OnTerminalTouchReleased,
            RoutingStrategies.Bubble,
            handledEventsToo: true);
        Terminal.AddHandler(PointerCaptureLostEvent, OnTerminalTouchCaptureLost, handledEventsToo: true);
        CompletionBar.PropertyChanged += (_, e) =>
        {
            if (e.Property == IsVisibleProperty)
            {
                Terminal.InvalidateVisual();
            }
        };
    }

    private SshWorkspaceViewModel? ViewModel => DataContext as SshWorkspaceViewModel;

    private sealed class CompletionLayer(SshWorkspaceView owner) : ITerminalRenderLayer
    {
        public TerminalLayerPlacement Placement => TerminalLayerPlacement.AboveText;

        public void Render(Avalonia.Media.DrawingContext draw, TerminalRenderContext context)
        {
            if (owner.ViewModel?.InlineSuffix is not { Length: > 0 } suffix ||
                owner.Terminal.Snapshot is not { } frame ||
                frame.Cursor.Column + suffix.Length >= frame.Columns ||
                !owner.TryFindResource("Muted", out var resource) || resource is not Avalonia.Media.IBrush brush)
            {
                return;
            }

            var cells = context.CellBounds(frame.Cursor.Column + 1, frame.Cursor.Row, suffix.Length);
            var text = new Avalonia.Media.FormattedText(suffix, System.Globalization.CultureInfo.InvariantCulture,
                Avalonia.Media.FlowDirection.LeftToRight, new Avalonia.Media.Typeface(owner.Terminal.FontFamily),
                owner.Terminal.FontSize, brush);
            draw.DrawText(text, new Point(cells.X, cells.Y + (cells.Height - text.Height) / 2));
        }
    }

    private void OnBackClick(object? sender, RoutedEventArgs e)
    {
        MainView.HideSoftInput();
        ViewModel?.RequestBack();
    }

    private void OnCloseSessionClick(object? sender, RoutedEventArgs e)
    {
        MainView.HideSoftInput();
        ViewModel?.RequestClose();
    }

    private void OnOpenAiClick(object? sender, RoutedEventArgs e)
    {
        MainView.HideSoftInput();
        ViewModel?.RequestOpenAi();
    }

    private void OnSurfaceSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (sender is SegmentedControl control &&
            control.SelectedIndex >= 0 &&
            ViewModel is { } viewModel &&
            control.SelectedIndex != viewModel.SurfaceIndex)
        {
            _ = viewModel.SwitchSurfaceAsync(control.SelectedIndex);
        }
    }

    private async void OnTerminalTextEntered(object? sender, string text)
    {
        if (ViewModel is { } viewModel)
        {
            await viewModel.SendTextAsync(text);
        }
    }

    private async void OnTerminalKeyPressed(object? sender, TerminalKeyEventArgs e)
    {
        if (ViewModel is not { } viewModel)
        {
            return;
        }

        e.Handled = true;
        if (e.Input.Action == KeyAction.Press && e.Input.Key == TerminalKey.Tab && viewModel.HasCompletion)
        {
            await viewModel.ApplyCompletionAsync();
            return;
        }

        if (e.Input.Action == KeyAction.Press && e.Input.Key == TerminalKey.Escape && viewModel.HasCompletion)
        {
            viewModel.DismissCompletion();
            return;
        }

        await viewModel.SendKeyInputAsync(e.Input);
    }

    private void OnTerminalPointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (e.Delta.Y != 0)
        {
            ViewModel?.ScrollTerminal(e.Delta.Y > 0);
            e.Handled = true;
        }
    }

    private void OnTerminalSizeChanged(object? sender, SizeChangedEventArgs e) => ScheduleTerminalSizeUpdate();

    private void OnTerminalTouchPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Pointer.Type != PointerType.Touch || ViewModel is null)
        {
            return;
        }

        if (_touchPointer is not null)
        {
            e.Handled = true;
            return;
        }

        var position = e.GetPosition(Terminal);
        if (TerminalCellAt(position) is not { } cell)
        {
            return;
        }

        // Defer focus until a tap is confirmed so a long press can select without opening the keyboard.
        e.Handled = true;
        _touchPointer = e.Pointer;
        _touchPointerId = e.Pointer.Id;
        _touchStart = position;
        _touchAnchor = cell;
        _selectionEnd = cell;
        _touchMoved = false;
        _touchSelecting = false;
        _scrollRemainder = 0;
        _longPressTimer.Stop();
        _longPressTimer.Start();
        e.Pointer.Capture(Terminal);
    }

    private void OnTerminalTouchMoved(object? sender, PointerEventArgs e)
    {
        if (e.Pointer.Type != PointerType.Touch || e.Pointer.Id != _touchPointerId)
        {
            return;
        }

        var position = e.GetPosition(Terminal);
        if (_touchSelecting)
        {
            if (TerminalCellAt(position) is { } cell && cell != _selectionEnd)
            {
                _selectionEnd = cell;
                ViewModel?.SelectRange(_touchAnchor, cell);
            }

            e.Handled = true;
            return;
        }

        if (!_touchMoved)
        {
            var dx = position.X - _touchStart.X;
            var dy = position.Y - _touchStart.Y;
            if (dx * dx + dy * dy < TouchSlop * TouchSlop)
            {
                return;
            }

            _touchMoved = true;
            _longPressTimer.Stop();
            _scrollAnchorY = _touchStart.Y;
            _scrollRemainder = 0;
        }

        var cellHeight = Terminal.CellBounds(0, 0).Height;
        if (cellHeight <= 0)
        {
            return;
        }

        var delta = _scrollAnchorY - position.Y + _scrollRemainder;
        var lines = (int)(delta / cellHeight);
        if (lines == 0)
        {
            return;
        }

        _scrollRemainder = delta - lines * cellHeight;
        _scrollAnchorY = position.Y;
        ViewModel?.ScrollTerminalLines(lines);
        e.Handled = true;
    }

    private void OnTerminalTouchReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (e.Pointer.Type != PointerType.Touch || e.Pointer.Id != _touchPointerId)
        {
            return;
        }

        var position = e.GetPosition(Terminal);
        if (_touchSelecting)
        {
            if (TerminalCellAt(position) is { } cell && cell != _selectionEnd)
            {
                _selectionEnd = cell;
                ViewModel?.SelectRange(_touchAnchor, cell);
            }

            ResetTouch(releaseCapture: true);
            e.Handled = true;
            return;
        }

        var moved = _touchMoved;
        ResetTouch(releaseCapture: true);
        if (!moved)
        {
            if (ViewModel is { HasTerminalSelection: true } viewModel)
            {
                viewModel.ClearSelection();
            }

            MainView.FocusTextInput(Terminal);
        }

        e.Handled = true;
    }

    private void OnTerminalTouchCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (e.Pointer.Id == _touchPointerId)
        {
            ResetTouch(releaseCapture: false);
        }
    }

    private void OnLongPressTimerTick(object? sender, EventArgs e)
    {
        _longPressTimer.Stop();
        if (_touchPointer is null || _touchMoved || _touchSelecting || ViewModel is not { } viewModel)
        {
            return;
        }

        _touchSelecting = true;
        _selectionEnd = _touchAnchor;
        viewModel.SelectWordAt(_touchAnchor);
        viewModel.PerformHaptic();
    }

    private void ResetTouch(bool releaseCapture)
    {
        _longPressTimer.Stop();
        var pointer = _touchPointer;
        _touchPointer = null;
        _touchPointerId = -1;
        _touchMoved = false;
        _touchSelecting = false;
        _scrollRemainder = 0;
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

        if (Terminal.Snapshot is not { Rows.Length: > 0, Columns: > 0 } frame)
        {
            return null;
        }

        var metrics = Terminal.Metrics;
        var scaling = metrics.Scaling;
        var padding = Math.Round(Terminal.Padding * scaling);
        var column = (int)Math.Floor((position.X * scaling - padding) / metrics.CellWidth);
        var row = (int)Math.Floor((position.Y * scaling - padding) / metrics.CellHeight);
        return new ViewportPoint(
            Math.Clamp(column, 0, frame.Columns - 1),
            Math.Clamp(row, 0, frame.Rows.Length - 1));
    }

    private void ScheduleTerminalSizeUpdate(bool immediate = false)
    {
        if (!_hasTerminalSize || immediate)
        {
            _resizeTimer.Stop();
            Dispatcher.UIThread.Post(UpdateTerminalSize, DispatcherPriority.Loaded);
            return;
        }

        _resizeTimer.Stop();
        _resizeTimer.Start();
    }

    private void OnResizeTimerTick(object? sender, EventArgs e)
    {
        _resizeTimer.Stop();
        UpdateTerminalSize();
    }

    private void UpdateTerminalSize()
    {
        if (ViewModel is not { } viewModel)
        {
            return;
        }

        var bounds = Terminal.Bounds;
        if (bounds.Width <= 0 || bounds.Height <= 0)
        {
            return;
        }

        var size = Terminal.GridSizeFor(bounds.Size);
        if (_hasTerminalSize && size.Columns == _lastColumns && size.Rows == _lastRows)
        {
            return;
        }

        _lastColumns = size.Columns;
        _lastRows = size.Rows;
        _hasTerminalSize = true;
        viewModel.ResizeTerminal(size.Columns, size.Rows);
    }

    private async void OnCopySelectionClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } viewModel)
        {
            await viewModel.CopySelectionAsync();
        }
    }

    private async void OnPasteSelectionClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } viewModel)
        {
            await viewModel.PasteClipboardAsync();
        }
    }

    private void OnClearSelectionClick(object? sender, RoutedEventArgs e) => ViewModel?.ClearSelection();

    private async void OnApplyCompletionClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } viewModel)
        {
            await viewModel.ApplyCompletionAsync((sender as Control)?.Tag as string);
        }
    }

    private async void OnSendCommandDraftClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } viewModel)
        {
            await viewModel.SendCommandDraftAsync();
        }
    }

    private async void OnCommandDraftKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is Key.Tab or Key.Escape && ViewModel is { HasCompletion: true } completionViewModel)
        {
            e.Handled = true;
            await completionViewModel.SendKeyAsync(e.Key == Key.Tab ? "TAB" : "ESC");
            return;
        }

        if (e.Key == Key.Enter && ViewModel is { } viewModel)
        {
            e.Handled = true;
            await viewModel.SendCommandDraftAsync();
        }
    }

    private async void OnKeyClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } viewModel && sender is Control { Tag: string key })
        {
            await viewModel.SendKeyAsync(key);
        }
    }

    private async void OnFileItemClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } viewModel &&
            sender is Control { DataContext: FileListItem item })
        {
            await viewModel.OpenFileAsync(item);
        }
    }

    private async void OnFileUpClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } viewModel)
        {
            await viewModel.GoUpAsync();
        }
    }

    private async void OnFileRefreshClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } viewModel)
        {
            await viewModel.RefreshFilesAsync();
        }
    }

    private async void OnCreateFolderClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } viewModel)
        {
            await viewModel.CreateFolderAsync();
        }
    }

    private async void OnUploadClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is not { } viewModel || TopLevel.GetTopLevel(this) is not { } topLevel)
        {
            return;
        }

        try
        {
            var files = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "选择上传文件",
                AllowMultiple = false,
            });
            if (files.Count == 0)
            {
                return;
            }

            await using var source = await files[0].OpenReadAsync();
            await viewModel.UploadAsync(source, files[0].Name);
        }
        catch (Exception exception)
        {
            viewModel.FileErrorText = exception.Message;
        }
    }

    private async void OnDownloadClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is not { } viewModel ||
            viewModel.SelectedFile is not { } item ||
            TopLevel.GetTopLevel(this) is not { } topLevel)
        {
            return;
        }

        try
        {
            var file = await topLevel.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "保存文件",
                SuggestedFileName = item.Name,
            });
            if (file is null)
            {
                return;
            }

            await using var destination = await file.OpenWriteAsync();
            await viewModel.DownloadAsync(item, destination);
        }
        catch (Exception exception)
        {
            viewModel.FileErrorText = exception.Message;
        }
    }

    private async void OnDeleteFileClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } viewModel)
        {
            await viewModel.DeleteSelectedAsync();
        }
    }

    private async void OnToggleTransferListClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } viewModel)
        {
            await viewModel.ToggleTransferListAsync();
        }
    }

    private void OnTransferScrimPressed(object? sender, PointerPressedEventArgs e) => ViewModel?.CloseTransferList();
    private void OnCloseTransferListClick(object? sender, RoutedEventArgs e) => ViewModel?.CloseTransferList();
}
