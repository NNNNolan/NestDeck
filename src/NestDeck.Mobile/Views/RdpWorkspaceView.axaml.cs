using System.ComponentModel;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Platform;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using NestDeck.Mobile.ViewModels;
using NestDeck.Rdp;

namespace NestDeck.Mobile.Views;

public partial class RdpWorkspaceView : UserControl
{
    private readonly Dictionary<int, TouchContact> _touchContacts = [];
    private readonly MatrixTransform _frameTransform = new(Matrix.Identity);
    private readonly DispatcherTimer _resizeTimer = new()
    {
        Interval = TimeSpan.FromMilliseconds(180),
    };
    private readonly DispatcherTimer _longPressTimer = new()
    {
        Interval = TimeSpan.FromMilliseconds(550),
    };
    private readonly DispatcherTimer _islandHideTimer = new()
    {
        Interval = TimeSpan.FromSeconds(3.5),
    };
    private TopLevel? _topLevel;
    private RdpWorkspaceViewModel? _viewModel;
    private RdpSession? _session;
    private WriteableBitmap? _bitmap;
    private IPointer? _capturedPointer;
    private int _renderPending;
    private int _renderScheduled;
    private bool _isAttached;
    private bool _isPressed;
    private bool _pressedRight;
    private bool _longPressTriggered;
    private bool _moved;
    private Point _pressPoint;
    private double _lastInputX;
    private double _lastInputY;
    private double _pointerX = 0.5;
    private double _pointerY = 0.5;
    private bool _hasInputPoint;
    private bool _isMultiTouchActive;
    private bool _isZoomPanCandidate;
    private bool _isZoomPanning;
    private double _zoomScale = 1.0;
    private double _panX;
    private double _panY;
    private double _panStartX;
    private double _panStartY;
    private int _pinchFirstId = -1;
    private int _pinchSecondId = -1;
    private double _pinchStartDistance;
    private double _pinchStartScale = 1.0;
    private double _pinchDesktopX = 0.5;
    private double _pinchDesktopY = 0.5;

    private readonly record struct TouchContact(IPointer Pointer, Point Position);

    public RdpWorkspaceView()
    {
        InitializeComponent();
        FrameImage.RenderTransform = _frameTransform;
        _resizeTimer.Tick += OnResizeTimerTick;
        _longPressTimer.Tick += OnLongPressTimerTick;
        _islandHideTimer.Tick += OnIslandHideTimerTick;
        Viewport.SizeChanged += OnViewportSizeChanged;
        SizeChanged += OnSizeChanged;
        DataContextChanged += OnDataContextChanged;
        KeyboardInput.AddHandler(KeyDownEvent, OnKeyboardInputKeyDown, RoutingStrategies.Tunnel);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _isAttached = true;
        _topLevel = TopLevel.GetTopLevel(this);
        if (_topLevel?.InsetsManager is { } insets)
        {
            insets.SafeAreaChanged += OnSafeAreaChanged;
        }

        Bind(DataContext as RdpWorkspaceViewModel);
        UpdateIslandMargin();
        ResetIslandHideTimer();
        Dispatcher.UIThread.Post(ScheduleResize, DispatcherPriority.Loaded);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _isAttached = false;
        if (_topLevel?.InsetsManager is { } insets)
        {
            insets.SafeAreaChanged -= OnSafeAreaChanged;
        }

        _topLevel = null;
        _resizeTimer.Stop();
        _longPressTimer.Stop();
        _islandHideTimer.Stop();
        if (_viewModel?.IsKeyboardOpen == true)
        {
            MainView.HideSoftInput();
        }

        ClearTouchContacts(releaseCapture: true);
        ReleasePressedButton();
        Unbind();
        base.OnDetachedFromVisualTree(e);
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_isAttached)
        {
            Bind(DataContext as RdpWorkspaceViewModel);
        }
    }

    private void Bind(RdpWorkspaceViewModel? viewModel)
    {
        if (ReferenceEquals(_viewModel, viewModel))
        {
            return;
        }

        Unbind();
        _viewModel = viewModel;
        if (_viewModel is null)
        {
            return;
        }

        _viewModel.SessionAttached += OnSessionAttached;
        _viewModel.FrameUpdated += OnFrameUpdated;
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        if (_viewModel.Session is { } session)
        {
            BindSession(session);
        }

        ApplyZoom(_viewModel.ZoomScale, focus: null, syncViewModel: false);
        ResetIslandHideTimer();
    }

    private void Unbind()
    {
        if (_viewModel is not null)
        {
            _viewModel.SessionAttached -= OnSessionAttached;
            _viewModel.FrameUpdated -= OnFrameUpdated;
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _viewModel = null;
        }

        _session = null;
        ClearTouchContacts(releaseCapture: true);
        _zoomScale = 1.0;
        _panX = 0;
        _panY = 0;
        UpdateFrameTransform();
        ClearFrameBitmap();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(RdpWorkspaceViewModel.IsKeyboardOpen) &&
            _viewModel?.IsKeyboardOpen == false)
        {
            MainView.HideSoftInput();
        }

        if (e.PropertyName is
            nameof(RdpWorkspaceViewModel.IsIslandExpanded) or
            nameof(RdpWorkspaceViewModel.IsKeyboardOpen) or
            nameof(RdpWorkspaceViewModel.IsComboMenuOpen) or
            nameof(RdpWorkspaceViewModel.IsZoomMenuOpen) or
            nameof(RdpWorkspaceViewModel.IsKeyRowOpen))
        {
            ResetIslandHideTimer();
        }

        if (e.PropertyName == nameof(RdpWorkspaceViewModel.ZoomScale) &&
            _viewModel is { } zoomViewModel &&
            Math.Abs(zoomViewModel.ZoomScale - _zoomScale) >= 0.005)
        {
            ApplyZoom(zoomViewModel.ZoomScale, focus: null, syncViewModel: false);
        }

        if (e.PropertyName == nameof(RdpWorkspaceViewModel.IsConnected) &&
            _viewModel?.IsConnected == true)
        {
            ScheduleResize();
            ResetIslandHideTimer();
        }
    }

    private void OnSafeAreaChanged(object? sender, SafeAreaChangedArgs e) =>
        UpdateIslandMargin();

    private void UpdateIslandMargin()
    {
        var padding = _topLevel?.InsetsManager?.SafeAreaPadding ?? default;
        var top = Math.Max(8d, padding.Top + 4d);
        var left = Math.Max(12d, padding.Left + 8d);
        var right = Math.Max(12d, padding.Right + 8d);
        IslandOverlay.Margin = new Thickness(left, top, right, 0);
    }

    private void ResetIslandHideTimer()
    {
        _islandHideTimer.Stop();
        if (!_isAttached ||
            _viewModel is not { IsIslandExpanded: true } viewModel ||
            viewModel.IsKeyboardOpen)
        {
            return;
        }

        _islandHideTimer.Start();
    }

    private void OnIslandHideTimerTick(object? sender, EventArgs e)
    {
        _islandHideTimer.Stop();
        if (_viewModel is { IsIslandExpanded: true, IsKeyboardOpen: false } viewModel)
        {
            viewModel.CollapseIsland();
        }
    }

    private void OnSessionAttached(RdpSession session)
    {
        BindSession(session);
    }

    private void BindSession(RdpSession session)
    {
        if (ReferenceEquals(_session, session))
        {
            return;
        }

        _session = session;
        ClearFrameBitmap();
        RequestRender();
        ScheduleResize();
    }

    private void OnFrameUpdated(RdpFrameInfo frame)
    {
        RequestRender();
    }

    private void RequestRender()
    {
        Interlocked.Exchange(ref _renderPending, 1);
        if (Interlocked.Exchange(ref _renderScheduled, 1) != 0)
        {
            return;
        }

        Dispatcher.UIThread.Post(RenderLoop, DispatcherPriority.Background);
    }

    private void RenderLoop()
    {
        var needsFollowUp = false;
        try
        {
            if (_isAttached && Interlocked.Exchange(ref _renderPending, 0) != 0)
            {
                needsFollowUp = RenderLatestFrame();
            }
        }
        finally
        {
            if (needsFollowUp)
            {
                Interlocked.Exchange(ref _renderPending, 1);
            }

            Interlocked.Exchange(ref _renderScheduled, 0);
            if (_isAttached && Volatile.Read(ref _renderPending) != 0)
            {
                RequestRender();
            }
        }
    }

    private unsafe bool RenderLatestFrame()
    {
        var session = _session;
        if (session is null || session.LatestFrame is not { } frame)
        {
            return false;
        }

        if (frame.Width <= 0 ||
            frame.Height <= 0 ||
            frame.Stride < (long)frame.Width * 4 ||
            (long)frame.Stride * frame.Height > Array.MaxLength)
        {
            return false;
        }

        var pixelSize = new PixelSize(frame.Width, frame.Height);
        if (_bitmap is null || _bitmap.PixelSize != pixelSize)
        {
            FrameImage.Source = null;
            _bitmap?.Dispose();
            _bitmap = new WriteableBitmap(
                pixelSize,
                new Vector(96, 96),
                PixelFormat.Bgra8888,
                AlphaFormat.Opaque);
        }

        RdpFrameReadResult result;
        using (var target = _bitmap.Lock())
        {
            var pixels = new Span<byte>(
                target.Address.ToPointer(),
                checked(target.RowBytes * frame.Height));
            result = session.CopyFrame(pixels, target.RowBytes, region: null, expectedFrame: null);
        }

        if (result.Frame is { } actual &&
            (actual.Width != frame.Width || actual.Height != frame.Height))
        {
            return true;
        }

        if (result.Status == RdpOperationStatus.Ok)
        {
            if (!ReferenceEquals(FrameImage.Source, _bitmap))
            {
                FrameImage.Source = _bitmap;
            }

            FrameImage.InvalidateVisual();
        }
        else if (result.Status == RdpOperationStatus.BufferTooSmall)
        {
            return true;
        }

        return false;
    }

    private void ClearFrameBitmap()
    {
        FrameImage.Source = null;
        _bitmap?.Dispose();
        _bitmap = null;
    }

    private void OnViewportSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        ClampZoomPan();
        UpdateFrameTransform();
        ScheduleResize();
    }

    private void OnSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        UpdateIslandMargin();
        ScheduleResize();
    }

    private void ScheduleResize()
    {
        if (!_isAttached || _session is null)
        {
            return;
        }

        _resizeTimer.Stop();
        _resizeTimer.Start();
    }

    private async void OnResizeTimerTick(object? sender, EventArgs e)
    {
        _resizeTimer.Stop();
        if (!_isAttached ||
            _viewModel is null ||
            _session is null ||
            Viewport.Bounds.Width <= 0 ||
            Viewport.Bounds.Height <= 0 ||
            TopLevel.GetTopLevel(this) is not { } topLevel)
        {
            return;
        }

        await _viewModel.UpdateLayoutAsync(
            Viewport.Bounds.Width,
            Viewport.Bounds.Height,
            topLevel.RenderScaling);
    }

    private void OnBackClick(object? sender, RoutedEventArgs e)
    {
        MainView.HideSoftInput();
        _viewModel?.RequestBack();
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e)
    {
        MainView.HideSoftInput();
        _viewModel?.RequestClose();
    }

    private void OnExpandIslandClick(object? sender, RoutedEventArgs e)
    {
        _viewModel?.ExpandIsland();
        ResetIslandHideTimer();
    }

    private void OnQuickKeyboardClick(object? sender, RoutedEventArgs e)
    {
        if (_viewModel is not { } viewModel)
        {
            return;
        }

        _islandHideTimer.Stop();
        viewModel.OpenKeyboard();
        MainView.FocusTextInput(KeyboardInput);
    }

    private void OnCollapseIslandClick(object? sender, RoutedEventArgs e)
    {
        _islandHideTimer.Stop();
        _viewModel?.CollapseIsland();
    }

    private void OnIslandActivity(object? sender, PointerPressedEventArgs e) =>
        ResetIslandHideTimer();

    private async void OnToggleOrientationClick(object? sender, RoutedEventArgs e)
    {
        ResetIslandHideTimer();
        if (_viewModel is { } viewModel)
        {
            await viewModel.ToggleOrientationAsync();
        }
    }

    private void OnToggleModeClick(object? sender, RoutedEventArgs e)
    {
        _viewModel?.ToggleMode();
        ResetIslandHideTimer();
    }

    private void OnToggleZoomMenuClick(object? sender, RoutedEventArgs e)
    {
        _viewModel?.ToggleZoomMenu();
        ResetIslandHideTimer();
    }

    private void OnZoomPresetClick(object? sender, RoutedEventArgs e)
    {
        if (_viewModel is { } viewModel &&
            sender is Control { Tag: string raw } &&
            double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var scale))
        {
            ApplyZoom(scale, focus: null, syncViewModel: true);
            viewModel.IsZoomMenuOpen = false;
            ResetIslandHideTimer();
        }
    }

    private void OnToggleKeyRowClick(object? sender, RoutedEventArgs e)
    {
        _viewModel?.ToggleKeyRow();
        ResetIslandHideTimer();
    }

    private void OnKeyClick(object? sender, RoutedEventArgs e)
    {
        if (_viewModel is { } viewModel && sender is Control { Tag: string key })
        {
            viewModel.SendKey(key);
            ResetIslandHideTimer();
        }
    }

    private void OnToggleKeyboardClick(object? sender, RoutedEventArgs e)
    {
        if (_viewModel is not { } viewModel)
        {
            return;
        }

        viewModel.ToggleKeyboard();
        if (viewModel.IsKeyboardOpen)
        {
            _islandHideTimer.Stop();
            MainView.FocusTextInput(KeyboardInput);
        }
        else
        {
            ResetIslandHideTimer();
        }
    }

    private void OnCloseKeyboardClick(object? sender, RoutedEventArgs e)
    {
        if (_viewModel is { IsKeyboardOpen: true } viewModel)
        {
            viewModel.ToggleKeyboard();
            ResetIslandHideTimer();
        }
    }

    private async void OnKeyboardSendClick(object? sender, RoutedEventArgs e)
    {
        if (_viewModel is { } viewModel)
        {
            await viewModel.SendKeyboardTextAsync();
            if (viewModel.IsKeyboardOpen)
            {
                MainView.FocusTextInput(KeyboardInput);
            }

            ResetIslandHideTimer();
        }
    }

    private async void OnKeyboardInputKeyDown(object? sender, KeyEventArgs e)
    {
        if (_viewModel is not { } viewModel)
        {
            return;
        }

        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            if (!string.IsNullOrEmpty(viewModel.KeyboardText))
            {
                await viewModel.SendKeyboardTextAsync();
            }
            else
            {
                viewModel.SendKey("ENTER");
            }

            ResetIslandHideTimer();
            return;
        }

        if (e.Key == Key.Back && string.IsNullOrEmpty(KeyboardInput.Text))
        {
            e.Handled = true;
            viewModel.SendKey("BACKSPACE");
            ResetIslandHideTimer();
            return;
        }

        if (e.Key == Key.Tab)
        {
            e.Handled = true;
            viewModel.SendKey("TAB");
            ResetIslandHideTimer();
            return;
        }

        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            viewModel.SendKey("ESC");
            ResetIslandHideTimer();
        }
    }

    protected override async void OnTextInput(TextInputEventArgs e)
    {
        base.OnTextInput(e);
        if (e.Handled ||
            string.IsNullOrEmpty(e.Text) ||
            _viewModel is not { } viewModel ||
            (e.Source is Visual source && IsFromKeyboardInput(source)))
        {
            return;
        }

        e.Handled = true;
        await viewModel.SendUnicodeAsync(e.Text);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled ||
            _viewModel is not { } viewModel ||
            (e.Source is Visual source && IsFromKeyboardInput(source)))
        {
            return;
        }

        var mapped = e.Key switch
        {
            Key.Enter => "ENTER",
            Key.Back => "BACKSPACE",
            Key.Delete => "DELETE",
            Key.Tab => "TAB",
            Key.Escape => "ESC",
            Key.Up => "UP",
            Key.Down => "DOWN",
            Key.Left => "LEFT",
            Key.Right => "RIGHT",
            _ => null,
        };
        if (mapped is not null)
        {
            e.Handled = true;
            viewModel.SendKey(mapped);
        }
    }

    private void OnComboMenuClick(object? sender, RoutedEventArgs e)
    {
        _viewModel?.ToggleComboMenu();
        ResetIslandHideTimer();
    }

    private void OnComboClick(object? sender, RoutedEventArgs e)
    {
        if (_viewModel is { } viewModel &&
            sender is Control { DataContext: string option })
        {
            var index = -1;
            for (var cursor = 0; cursor < viewModel.ComboOptions.Count; cursor++)
            {
                if (string.Equals(viewModel.ComboOptions[cursor], option, StringComparison.Ordinal))
                {
                    index = cursor;
                    break;
                }
            }

            if (index >= 0)
            {
                viewModel.SendCombo(index);
                ResetIslandHideTimer();
            }
        }
    }

    private async void OnClipboardClick(object? sender, RoutedEventArgs e)
    {
        ResetIslandHideTimer();
        if (_viewModel is { } viewModel)
        {
            await viewModel.PasteClipboardAsync();
        }
    }

    private void OnViewportPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_viewModel is { IsIslandExpanded: true, IsKeyboardOpen: false } expandedViewModel)
        {
            _islandHideTimer.Stop();
            expandedViewModel.CollapseIsland();
        }

        if (e.Pointer.Type == PointerType.Touch)
        {
            var touchPoint = e.GetPosition(Viewport);
            _touchContacts[e.Pointer.Id] = new TouchContact(e.Pointer, touchPoint);
            e.Pointer.Capture(Viewport);
            if (_touchContacts.Count >= 2)
            {
                BeginPinchGesture();
                e.Handled = true;
                return;
            }

            if (_isMultiTouchActive)
            {
                e.Handled = true;
                return;
            }
        }

        if (!TryUpdatePointer(e, sendMove: false, out var normalizedX, out var normalizedY))
        {
            return;
        }

        if (_viewModel?.IsKeyboardOpen != true)
        {
            Focus();
        }

        _isPressed = true;
        _longPressTriggered = false;
        _moved = false;
        _pressPoint = e.GetPosition(Viewport);
        _capturedPointer = e.Pointer;
        e.Pointer.Capture(Viewport);
        var properties = e.GetCurrentPoint(Viewport).Properties;
        _pressedRight = properties.PointerUpdateKind == PointerUpdateKind.RightButtonPressed;
        _isZoomPanning = false;
        _isZoomPanCandidate = !_pressedRight &&
                              _zoomScale > 1.001 &&
                              _viewModel?.IsMouseMode == false;
        if (_isZoomPanCandidate)
        {
            _panStartX = _panX;
            _panStartY = _panY;
            e.Handled = true;
            _longPressTimer.Stop();
            _longPressTimer.Start();
            return;
        }

        _viewModel?.SendMouseNormalized(normalizedX, normalizedY, _pressedRight, down: true);
        e.Handled = true;

        if (!_pressedRight)
        {
            _longPressTimer.Stop();
            _longPressTimer.Start();
        }
    }

    private void OnViewportPointerMoved(object? sender, PointerEventArgs e)
    {
        if (e.Pointer.Type == PointerType.Touch)
        {
            if (_touchContacts.ContainsKey(e.Pointer.Id))
            {
                _touchContacts[e.Pointer.Id] = new TouchContact(e.Pointer, e.GetPosition(Viewport));
            }

            if (_isMultiTouchActive)
            {
                UpdatePinchGesture();
                e.Handled = true;
                return;
            }
        }

        if (_isPressed && _isZoomPanCandidate && ReferenceEquals(_capturedPointer, e.Pointer))
        {
            var position = e.GetPosition(Viewport);
            var dx = position.X - _pressPoint.X;
            var dy = position.Y - _pressPoint.Y;
            if (!_isZoomPanning && dx * dx + dy * dy > 36)
            {
                _isZoomPanning = true;
                _moved = true;
                _longPressTimer.Stop();
            }

            if (_isZoomPanning)
            {
                var (nextPanX, nextPanY) = PanZoomViewport(
                    _panStartX,
                    _panStartY,
                    dx,
                    dy,
                    Viewport.Bounds.Width,
                    Viewport.Bounds.Height,
                    _zoomScale);
                _panX = nextPanX;
                _panY = nextPanY;
                UpdateFrameTransform();
            }

            e.Handled = true;
            return;
        }

        if (!TryUpdatePointer(e, sendMove: false, out var normalizedX, out var normalizedY))
        {
            return;
        }

        if (_isPressed && !_moved)
        {
            var position = e.GetPosition(Viewport);
            var dx = position.X - _pressPoint.X;
            var dy = position.Y - _pressPoint.Y;
            if (dx * dx + dy * dy > 36)
            {
                _moved = true;
                _longPressTimer.Stop();
            }
        }

        if (_viewModel?.IsMouseMode == true && _zoomScale > 1.001)
        {
            var (nextPanX, nextPanY) = FollowZoomCursor(
                _panX,
                _panY,
                normalizedX,
                normalizedY,
                Viewport.Bounds.Width,
                Viewport.Bounds.Height,
                _zoomScale);
            if (Math.Abs(nextPanX - _panX) > 0.01 || Math.Abs(nextPanY - _panY) > 0.01)
            {
                _panX = nextPanX;
                _panY = nextPanY;
                UpdateFrameTransform();
            }
        }

        _viewModel?.SendMouseMoveNormalized(normalizedX, normalizedY);
        e.Handled = true;
    }

    private void OnViewportPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (e.Pointer.Type == PointerType.Touch)
        {
            _touchContacts.Remove(e.Pointer.Id);
            if (_isMultiTouchActive)
            {
                e.Pointer.Capture(null);
                if (_touchContacts.Count >= 2)
                {
                    BeginPinchGesture();
                }
                else if (_touchContacts.Count == 0)
                {
                    EndPinchGesture();
                }

                e.Handled = true;
                return;
            }
        }

        _longPressTimer.Stop();
        if (!_isPressed)
        {
            return;
        }

        var longPressTriggered = _longPressTriggered;
        var rightButton = _pressedRight;
        var zoomPanCandidate = _isZoomPanCandidate;
        var zoomPanning = _isZoomPanning;
        _isPressed = false;
        _pressedRight = false;
        _longPressTriggered = false;
        _isZoomPanCandidate = false;
        _isZoomPanning = false;
        _capturedPointer = null;
        e.Pointer.Capture(null);

        if (zoomPanCandidate)
        {
            if (!zoomPanning &&
                !longPressTriggered &&
                TryUpdatePointer(e, sendMove: false, out var tapX, out var tapY))
            {
                _viewModel?.SendMouseNormalized(tapX, tapY, rightButton: false, down: true);
                _viewModel?.SendMouseNormalized(tapX, tapY, rightButton: false, down: false);
            }

            e.Handled = true;
            return;
        }

        if (!longPressTriggered &&
            TryUpdatePointer(e, sendMove: false, out var normalizedX, out var normalizedY))
        {
            _viewModel?.SendMouseNormalized(normalizedX, normalizedY, rightButton, down: false);
        }

        e.Handled = true;
    }

    private void OnViewportPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (_touchContacts.Remove(e.Pointer.Id) && _isMultiTouchActive)
        {
            if (_touchContacts.Count >= 2)
            {
                BeginPinchGesture();
            }
            else if (_touchContacts.Count == 0)
            {
                EndPinchGesture();
            }

            return;
        }

        if (ReferenceEquals(_capturedPointer, e.Pointer))
        {
            _capturedPointer = null;
            ReleasePressedButton();
        }
    }

    private void ReleasePressedButton()
    {
        _longPressTimer.Stop();
        if (!_isPressed)
        {
            return;
        }

        var zoomPanCandidate = _isZoomPanCandidate;
        _isPressed = false;
        var rightButton = _pressedRight;
        _pressedRight = false;
        _longPressTriggered = false;
        _isZoomPanCandidate = false;
        _isZoomPanning = false;
        if (zoomPanCandidate)
        {
            return;
        }

        _viewModel?.SendMouseNormalized(_pointerX, _pointerY, rightButton, down: false);
    }

    private void OnLongPressTimerTick(object? sender, EventArgs e)
    {
        _longPressTimer.Stop();
        if (!_isPressed || _moved || _longPressTriggered || _pressedRight)
        {
            return;
        }

        _longPressTriggered = true;
        if (_viewModel is not { } viewModel)
        {
            return;
        }

        if (!_isZoomPanCandidate)
        {
            viewModel.SendMouseNormalized(_pointerX, _pointerY, rightButton: false, down: false);
        }

        viewModel.SendMouseNormalized(_pointerX, _pointerY, rightButton: true, down: true);
        viewModel.SendMouseNormalized(_pointerX, _pointerY, rightButton: true, down: false);
        viewModel.PerformHaptic();
    }

    private void OnViewportPointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (e.Delta.Y == 0)
        {
            return;
        }

        if (e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            var factor = e.Delta.Y > 0 ? 1.15 : 1.0 / 1.15;
            ApplyZoom(_zoomScale * factor, e.GetPosition(Viewport), syncViewModel: true);
            e.Handled = true;
            return;
        }

        _viewModel?.SendScroll(e.Delta.Y > 0);
        e.Handled = true;
    }

    private bool TryUpdatePointer(
        PointerEventArgs e,
        bool sendMove,
        out double normalizedX,
        out double normalizedY)
    {
        normalizedX = 0;
        normalizedY = 0;
        var viewModel = _viewModel;
        var width = Viewport.Bounds.Width;
        var height = Viewport.Bounds.Height;
        if (viewModel is null || width <= 0 || height <= 0)
        {
            return false;
        }

        var point = e.GetPosition(Viewport);
        var rawX = Math.Clamp(point.X / width, 0d, 1d);
        var rawY = Math.Clamp(point.Y / height, 0d, 1d);
        var mappedX = Math.Clamp((point.X - _panX) / (width * _zoomScale), 0d, 1d);
        var mappedY = Math.Clamp((point.Y - _panY) / (height * _zoomScale), 0d, 1d);
        if (viewModel.ModeIndex == 1 && _hasInputPoint)
        {
            var deltaX = (rawX - _lastInputX) * 1.6 / _zoomScale;
            var deltaY = (rawY - _lastInputY) * 1.6 / _zoomScale;
            _pointerX = Math.Clamp(_pointerX + deltaX, 0d, 1d);
            _pointerY = Math.Clamp(_pointerY + deltaY, 0d, 1d);
        }
        else
        {
            _pointerX = mappedX;
            _pointerY = mappedY;
        }

        _lastInputX = rawX;
        _lastInputY = rawY;
        _hasInputPoint = true;
        normalizedX = _pointerX;
        normalizedY = _pointerY;
        if (sendMove)
        {
            viewModel.SendMouseMoveNormalized(normalizedX, normalizedY);
        }

        return true;
    }

    private void BeginPinchGesture()
    {
        if (!_isMultiTouchActive)
        {
            _isMultiTouchActive = true;
            _hasInputPoint = false;
            _capturedPointer = null;
            ReleasePressedButton();
        }

        if (!TryGetPinchPair(out var firstId, out var first, out var secondId, out var second))
        {
            return;
        }

        _pinchFirstId = firstId;
        _pinchSecondId = secondId;
        _pinchStartDistance = GetDistance(first, second);
        _pinchStartScale = _zoomScale;
        var center = new Point((first.X + second.X) * 0.5, (first.Y + second.Y) * 0.5);
        var width = Viewport.Bounds.Width;
        var height = Viewport.Bounds.Height;
        _pinchDesktopX = width > 0
            ? Math.Clamp((center.X - _panX) / (width * _zoomScale), 0d, 1d)
            : 0.5;
        _pinchDesktopY = height > 0
            ? Math.Clamp((center.Y - _panY) / (height * _zoomScale), 0d, 1d)
            : 0.5;
    }

    private void UpdatePinchGesture()
    {
        if (!_touchContacts.TryGetValue(_pinchFirstId, out var firstContact) ||
            !_touchContacts.TryGetValue(_pinchSecondId, out var secondContact))
        {
            if (_touchContacts.Count >= 2)
            {
                BeginPinchGesture();
            }

            return;
        }

        var width = Viewport.Bounds.Width;
        var height = Viewport.Bounds.Height;
        if (width <= 0 || height <= 0)
        {
            return;
        }

        var center = new Point(
            (firstContact.Position.X + secondContact.Position.X) * 0.5,
            (firstContact.Position.Y + secondContact.Position.Y) * 0.5);
        var distance = GetDistance(firstContact.Position, secondContact.Position);
        var targetScale = _pinchStartDistance >= 8
            ? _pinchStartScale * (distance / _pinchStartDistance)
            : _pinchStartScale;
        _zoomScale = Math.Clamp(
            targetScale,
            RdpWorkspaceViewModel.MinimumZoomScale,
            RdpWorkspaceViewModel.MaximumZoomScale);
        _panX = center.X - _pinchDesktopX * width * _zoomScale;
        _panY = center.Y - _pinchDesktopY * height * _zoomScale;
        ClampZoomPan();
        UpdateFrameTransform();
        _viewModel?.SetZoomScale(_zoomScale);
    }

    private void EndPinchGesture()
    {
        _isMultiTouchActive = false;
        _pinchFirstId = -1;
        _pinchSecondId = -1;
        _pinchStartDistance = 0;
        _hasInputPoint = false;
    }

    private void ClearTouchContacts(bool releaseCapture)
    {
        if (releaseCapture)
        {
            foreach (var contact in _touchContacts.Values)
            {
                contact.Pointer.Capture(null);
            }
        }

        _touchContacts.Clear();
        EndPinchGesture();
    }

    private bool TryGetPinchPair(
        out int firstId,
        out Point first,
        out int secondId,
        out Point second)
    {
        firstId = -1;
        secondId = -1;
        first = default;
        second = default;
        var index = 0;
        foreach (var (id, contact) in _touchContacts)
        {
            if (index == 0)
            {
                firstId = id;
                first = contact.Position;
            }
            else
            {
                secondId = id;
                second = contact.Position;
                return true;
            }

            index++;
        }

        return false;
    }

    private void ApplyZoom(double scale, Point? focus, bool syncViewModel)
    {
        if (!double.IsFinite(scale))
        {
            return;
        }

        var targetScale = Math.Clamp(
            scale,
            RdpWorkspaceViewModel.MinimumZoomScale,
            RdpWorkspaceViewModel.MaximumZoomScale);
        var width = Viewport.Bounds.Width;
        var height = Viewport.Bounds.Height;
        if (width > 0 && height > 0)
        {
            var anchor = focus ?? new Point(width * 0.5, height * 0.5);
            var desktopX = Math.Clamp((anchor.X - _panX) / (width * _zoomScale), 0d, 1d);
            var desktopY = Math.Clamp((anchor.Y - _panY) / (height * _zoomScale), 0d, 1d);
            _zoomScale = targetScale;
            _panX = anchor.X - desktopX * width * _zoomScale;
            _panY = anchor.Y - desktopY * height * _zoomScale;
            ClampZoomPan();
        }
        else
        {
            _zoomScale = targetScale;
            _panX = 0;
            _panY = 0;
        }

        UpdateFrameTransform();
        if (syncViewModel)
        {
            _viewModel?.SetZoomScale(_zoomScale);
        }
    }

    private void ClampZoomPan()
    {
        (_panX, _panY) = ClampZoomPan(
            _panX,
            _panY,
            Viewport.Bounds.Width,
            Viewport.Bounds.Height,
            _zoomScale);
    }

    internal static (double PanX, double PanY) PanZoomViewport(
        double startPanX,
        double startPanY,
        double deltaX,
        double deltaY,
        double viewportWidth,
        double viewportHeight,
        double zoomScale) =>
        ClampZoomPan(
            startPanX + deltaX,
            startPanY + deltaY,
            viewportWidth,
            viewportHeight,
            zoomScale);

    internal static (double PanX, double PanY) FollowZoomCursor(
        double panX,
        double panY,
        double normalizedX,
        double normalizedY,
        double viewportWidth,
        double viewportHeight,
        double zoomScale)
    {
        if (zoomScale <= 1.001 || viewportWidth <= 0 || viewportHeight <= 0)
        {
            return (0d, 0d);
        }

        var marginX = viewportWidth * 0.1;
        var marginY = viewportHeight * 0.1;
        var screenX = normalizedX * viewportWidth * zoomScale + panX;
        var screenY = normalizedY * viewportHeight * zoomScale + panY;
        if (screenX < marginX)
        {
            panX += marginX - screenX;
        }
        else if (screenX > viewportWidth - marginX)
        {
            panX -= screenX - (viewportWidth - marginX);
        }

        if (screenY < marginY)
        {
            panY += marginY - screenY;
        }
        else if (screenY > viewportHeight - marginY)
        {
            panY -= screenY - (viewportHeight - marginY);
        }

        return ClampZoomPan(panX, panY, viewportWidth, viewportHeight, zoomScale);
    }

    internal static (double PanX, double PanY) ClampZoomPan(
        double panX,
        double panY,
        double viewportWidth,
        double viewportHeight,
        double zoomScale)
    {
        if (zoomScale <= 1.001 || viewportWidth <= 0 || viewportHeight <= 0)
        {
            return (0d, 0d);
        }

        var minX = viewportWidth - viewportWidth * zoomScale;
        var minY = viewportHeight - viewportHeight * zoomScale;
        return (Math.Clamp(panX, minX, 0d), Math.Clamp(panY, minY, 0d));
    }

    private void UpdateFrameTransform()
    {
        _frameTransform.Matrix = new Matrix(_zoomScale, 0, 0, _zoomScale, _panX, _panY);
    }

    private static double GetDistance(Point a, Point b)
    {
        var dx = b.X - a.X;
        var dy = b.Y - a.Y;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    private bool IsFromKeyboardInput(Visual source)
    {
        for (Visual? current = source; current is not null; current = current.GetVisualParent())
        {
            if (ReferenceEquals(current, KeyboardInput))
            {
                return true;
            }
        }

        return false;
    }
}
