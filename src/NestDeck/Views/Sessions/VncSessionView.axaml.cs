using System.ComponentModel;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using NestDeck.Models.Sessions;
using NestDeck.ViewModels.Sessions;
using NestDeck.Protocols.Vnc;

namespace NestDeck.Views.Sessions;

public partial class VncSessionView : UserControl
{
    private readonly Dictionary<PhysicalKey, (uint Keysym, uint ScanCode)>
        _pressedKeys = [];
    private readonly List<Visual> _visibilityAncestors = [];
    private VncSessionTabViewModel? _session;
    private VncSessionTabViewModel? _subscribedSession;
    private Window? _window;
    private Task<bool> _clipboardTransfer = Task.FromResult(true);
    private int _presentationVersion;
    private WriteableBitmap? _bitmap;
    private Bitmap? _cursorBitmap;
    private Cursor? _remoteCursor;
    private byte[]? _cursorPixels;
    private int _cursorWidth;
    private int _cursorHeight;
    private int _cursorHotspotX;
    private int _cursorHotspotY;
    private IPointer? _capturedPointer;
    private VncButtons _buttons;
    private bool _attached;
    private bool _presentationVisible;
    private bool _needsFullFrame = true;
    private int _frameWidth;
    private int _frameHeight;

    public VncSessionView()
    {
        InitializeComponent();
        AttachedToVisualTree += OnAttachedToVisualTree;
        DetachedFromVisualTree += OnDetachedFromVisualTree;
        DataContextChanged += OnDataContextChanged;
        InputSurface.PointerPressed += OnPointerPressed;
        InputSurface.PointerMoved += OnPointerMoved;
        InputSurface.PointerReleased += OnPointerReleased;
        InputSurface.PointerCaptureLost += OnPointerCaptureLost;
        InputSurface.PointerWheelChanged += OnPointerWheelChanged;
        InputSurface.KeyDown += OnKeyDown;
        InputSurface.KeyUp += OnKeyUp;
        InputSurface.TextInput += OnTextInput;
        InputSurface.GotFocus += OnInputSurfaceGotFocus;
        InputSurface.LostFocus += OnInputSurfaceLostFocus;
    }

    internal bool HasFrameBitmap => _bitmap is not null;

    private void ReleasePresentation()
    {
        ReleasePressedInput();
        ReleaseFrameVisuals();
        ReleaseCursor();
        _presentationVersion++;
        _clipboardTransfer = Task.FromResult(true);
        _presentationVisible = false;
        _session?.SetPresentationVisible(false);
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        ReleasePresentation();
        DetachSession();
        _session = DataContext as VncSessionTabViewModel;
        AttachSession();
        UpdatePresentation();
        QueueFocus();
    }

    private void OnAttachedToVisualTree(
        object? sender,
        VisualTreeAttachmentEventArgs e)
    {
        _attached = true;
        _window = TopLevel.GetTopLevel(this) as Window;
        if (_window is not null)
        {
            _window.Activated += OnWindowActivated;
            _window.Deactivated += OnWindowDeactivated;
        }

        SubscribeVisibilityChanges();
        AttachSession();
        UpdatePresentation();
        QueueFocus();
    }

    private void OnDetachedFromVisualTree(
        object? sender,
        VisualTreeAttachmentEventArgs e)
    {
        _attached = false;
        if (_window is not null)
        {
            _window.Activated -= OnWindowActivated;
            _window.Deactivated -= OnWindowDeactivated;
            _window = null;
        }

        ReleasePresentation();
        DetachSession();
        UnsubscribeVisibilityChanges();
    }

    private void AttachSession()
    {
        if (!_attached ||
            _session is null ||
            ReferenceEquals(_subscribedSession, _session))
        {
            return;
        }

        _subscribedSession = _session;
        _session.FrameReady += OnFrameReady;
        _session.PointerUpdated += OnPointerUpdated;
        _session.ClipboardTextReceived += OnClipboardTextReceived;
        _session.ClipboardRequested += PublishLocalClipboardAsync;
        _session.PropertyChanged += OnSessionPropertyChanged;
    }

    private void DetachSession()
    {
        if (_subscribedSession is null)
        {
            return;
        }

        _subscribedSession.FrameReady -= OnFrameReady;
        _subscribedSession.PointerUpdated -= OnPointerUpdated;
        _subscribedSession.ClipboardTextReceived -= OnClipboardTextReceived;
        _subscribedSession.ClipboardRequested -= PublishLocalClipboardAsync;
        _subscribedSession.PropertyChanged -= OnSessionPropertyChanged;
        _subscribedSession = null;
    }

    private void SubscribeVisibilityChanges()
    {
        if (_visibilityAncestors.Count > 0)
        {
            return;
        }

        PropertyChanged += OnVisibilityPropertyChanged;
        foreach (var ancestor in this.GetVisualAncestors())
        {
            ancestor.PropertyChanged += OnVisibilityPropertyChanged;
            _visibilityAncestors.Add(ancestor);
        }
    }

    private void UnsubscribeVisibilityChanges()
    {
        PropertyChanged -= OnVisibilityPropertyChanged;
        foreach (var ancestor in _visibilityAncestors)
        {
            ancestor.PropertyChanged -= OnVisibilityPropertyChanged;
        }

        _visibilityAncestors.Clear();
    }

    private void OnVisibilityPropertyChanged(
        object? sender,
        AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == Visual.IsVisibleProperty ||
            e.Property == Window.WindowStateProperty)
        {
            UpdatePresentation();
        }
    }

    private void OnSessionPropertyChanged(
        object? sender,
        PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(VncSessionTabViewModel.IsConnected) or
            nameof(VncSessionTabViewModel.IsSelected))
        {
            UpdatePresentation();
            QueueFocus();
        }
    }

    private void UpdatePresentation()
    {
        var visible = _attached &&
                      _session is { CanSendInput: true } &&
                      IsEffectivelyVisible &&
                      _window?.WindowState != WindowState.Minimized;
        if (_presentationVisible == visible)
        {
            return;
        }

        if (!visible)
        {
            ReleasePresentation();
            return;
        }

        _presentationVisible = true;
        _needsFullFrame = true;
        _session?.SetPresentationVisible(true);
        if (InputSurface.IsFocused && _window?.IsActive == true)
        {
            _ = PublishLocalClipboardAsync();
        }
    }

    private void OnFrameReady(bool full)
    {
        RenderFrame(full || _needsFullFrame);
    }

    private unsafe void RenderFrame(bool full)
    {
        if (!_presentationVisible ||
            _session is not { IsConnected: true } session)
        {
            return;
        }

        try
        {
            if (_bitmap is null)
            {
                if (session.CopyFrame(Span<byte>.Empty, 0, 0, 0, full: false) is not { } size)
                {
                    return;
                }

                RecreateBitmap(size.Width, size.Height);
                full = true;
            }

            for (var attempt = 0; attempt < 2; attempt++)
            {
                VncFrameCopy? result;
                using (var target = _bitmap!.Lock())
                {
                    var pixels = new Span<byte>(
                        target.Address.ToPointer(),
                        checked(target.RowBytes * _frameHeight));
                    result = session.CopyFrame(
                        pixels,
                        target.RowBytes,
                        _frameWidth,
                        _frameHeight,
                        full);
                }

                if (result is not { } copy)
                {
                    return;
                }

                if (copy.SizeChanged)
                {
                    RecreateBitmap(copy.Width, copy.Height);
                    full = true;
                    continue;
                }

                FrameImage.Source = _bitmap;
                FrameImage.InvalidateVisual();
                _needsFullFrame = false;
                return;
            }
        }
        catch (Exception exception) when (ReferenceEquals(session, _session))
        {
            _session.ReportPresentationFailure(exception);
        }
    }

    private void RecreateBitmap(int width, int height)
    {
        if (width is <= 0 or > 16384 || height is <= 0 or > 16384)
        {
            throw new InvalidDataException("Invalid VNC desktop dimensions.");
        }

        FrameImage.Source = null;
        _bitmap?.Dispose();
        _frameWidth = width;
        _frameHeight = height;
        _bitmap = new WriteableBitmap(
            new PixelSize(width, height),
            new Vector(96, 96),
            PixelFormat.Bgra8888,
            AlphaFormat.Opaque);
        _needsFullFrame = true;
    }

    private void ReleaseFrameVisuals()
    {
        FrameImage.Source = null;
        _bitmap?.Dispose();
        _bitmap = null;
        _frameWidth = 0;
        _frameHeight = 0;
        _needsFullFrame = true;
    }

    private unsafe void OnPointerUpdated(VncPointer pointer)
    {
        if (!_presentationVisible ||
            pointer.IsHidden ||
            pointer.Width is <= 0 or > 256 ||
            pointer.Height is <= 0 or > 256 ||
            pointer.Bgra.Length < pointer.Width * pointer.Height * 4)
        {
            ReleaseCursor();
            return;
        }

        try
        {
            var pixelLength = pointer.Width * pointer.Height * 4;
            var hotspotX = Math.Clamp(pointer.HotspotX, 0, pointer.Width - 1);
            var hotspotY = Math.Clamp(pointer.HotspotY, 0, pointer.Height - 1);
            if (_remoteCursor is not null &&
                _cursorPixels is { } currentPixels &&
                _cursorWidth == pointer.Width &&
                _cursorHeight == pointer.Height &&
                _cursorHotspotX == hotspotX &&
                _cursorHotspotY == hotspotY &&
                currentPixels.AsSpan().SequenceEqual(pointer.Bgra.AsSpan(0, pixelLength)))
            {
                return;
            }

            var bitmap = new WriteableBitmap(
                new PixelSize(pointer.Width, pointer.Height),
                new Vector(96, 96),
                PixelFormat.Bgra8888,
                AlphaFormat.Unpremul);
            using (var target = bitmap.Lock())
            {
                var sourceStride = pointer.Width * 4;
                var rowBytes = Math.Min(sourceStride, target.RowBytes);
                for (var row = 0; row < pointer.Height; row++)
                {
                    Marshal.Copy(
                        pointer.Bgra,
                        row * sourceStride,
                        target.Address + row * target.RowBytes,
                        rowBytes);
                }
            }

            var cursor = new Cursor(
                bitmap,
                new PixelPoint(hotspotX, hotspotY));
            var previousCursor = _remoteCursor;
            var previousBitmap = _cursorBitmap;
            _remoteCursor = cursor;
            _cursorBitmap = bitmap;
            _cursorPixels = pointer.Bgra.AsSpan(0, pixelLength).ToArray();
            _cursorWidth = pointer.Width;
            _cursorHeight = pointer.Height;
            _cursorHotspotX = hotspotX;
            _cursorHotspotY = hotspotY;
            InputSurface.Cursor = cursor;
            previousCursor?.Dispose();
            previousBitmap?.Dispose();
        }
        catch (Exception exception)
        {
            ReleaseCursor();
            _session?.ReportPresentationFailure(exception);
        }
    }

    private void ReleaseCursor()
    {
        InputSurface.Cursor = null;
        _remoteCursor?.Dispose();
        _remoteCursor = null;
        _cursorBitmap?.Dispose();
        _cursorBitmap = null;
        _cursorPixels = null;
        _cursorWidth = 0;
        _cursorHeight = 0;
        _cursorHotspotX = 0;
        _cursorHotspotY = 0;
    }

    private void QueueFocus()
    {
        var session = _session;
        if (session is null)
        {
            return;
        }

        Dispatcher.UIThread.Post(
            () =>
            {
                if (_attached &&
                    _presentationVisible &&
                    ReferenceEquals(session, _session) &&
                    session.CanSendInput &&
                    InputSurface.IsEffectivelyVisible &&
                    !InputSurface.IsFocused)
                {
                    InputSurface.Focus();
                }
            },
            DispatcherPriority.Input);
    }

    private void OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_session is not { CanSendInput: true } session ||
            _frameWidth <= 0 ||
            _frameHeight <= 0)
        {
            return;
        }

        var point = e.GetCurrentPoint(InputSurface);
        if (!TryMapPointer(point.Position, clampOutside: false, out var x, out var y))
        {
            return;
        }

        InputSurface.Focus();
        UpdateButtons(point.Properties);
        if (!ReferenceEquals(_capturedPointer, e.Pointer))
        {
            e.Pointer.Capture(InputSurface);
            _capturedPointer = e.Pointer;
        }

        session.SendPointer(_buttons, x, y);
        e.Handled = true;
    }

    private void OnPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_session is not { CanSendInput: true } session)
        {
            return;
        }

        var point = e.GetCurrentPoint(InputSurface);
        UpdateButtons(point.Properties);
        if (TryMapPointer(
                point.Position,
                clampOutside: ReferenceEquals(_capturedPointer, e.Pointer),
                out var x,
                out var y))
        {
            session.SendPointer(_buttons, x, y);
        }
    }

    private void OnPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!ReferenceEquals(_capturedPointer, e.Pointer))
        {
            return;
        }

        var point = e.GetCurrentPoint(InputSurface);
        UpdateButtons(point.Properties);
        if (_session is { CanSendInput: true } session &&
            TryMapPointer(point.Position, clampOutside: true, out var x, out var y))
        {
            session.SendPointer(_buttons, x, y);
        }

        if (_buttons == VncButtons.None)
        {
            _capturedPointer = null;
            e.Pointer.Capture(null);
        }

        e.Handled = true;
    }

    private void OnPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (ReferenceEquals(_capturedPointer, e.Pointer))
        {
            _capturedPointer = null;
            ReleasePointer();
        }
    }

    private void ReleasePointer()
    {
        if (_buttons != VncButtons.None)
        {
            _buttons = VncButtons.None;
            _session?.ReleasePointer();
        }

        var pointer = _capturedPointer;
        _capturedPointer = null;
        pointer?.Capture(null);
    }

    private void OnPointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (_session is not { CanSendInput: true } session ||
            !TryMapPointer(e.GetPosition(InputSurface), clampOutside: false, out var x, out var y))
        {
            return;
        }

        SendWheelDelta(session, e.Delta.Y, vertical: true, x, y);
        SendWheelDelta(session, e.Delta.X, vertical: false, x, y);
        e.Handled = true;
    }

    private void SendWheelDelta(
        VncSessionTabViewModel session,
        double delta,
        bool vertical,
        int x,
        int y)
    {
        if (delta == 0)
        {
            return;
        }

        var button = vertical
            ? delta > 0 ? VncButtons.WheelUp : VncButtons.WheelDown
            : delta > 0 ? VncButtons.WheelLeft : VncButtons.WheelRight;
        var count = (int)Math.Clamp(Math.Round(Math.Abs(delta)), 1, 10);
        for (var index = 0; index < count; index++)
        {
            session.SendWheel(button, x, y, _buttons);
        }
    }

    private void UpdateButtons(PointerPointProperties properties)
    {
        switch (properties.PointerUpdateKind)
        {
            case PointerUpdateKind.LeftButtonPressed:
                _buttons |= VncButtons.Left;
                break;
            case PointerUpdateKind.LeftButtonReleased:
                _buttons &= ~VncButtons.Left;
                break;
            case PointerUpdateKind.MiddleButtonPressed:
                _buttons |= VncButtons.Middle;
                break;
            case PointerUpdateKind.MiddleButtonReleased:
                _buttons &= ~VncButtons.Middle;
                break;
            case PointerUpdateKind.RightButtonPressed:
                _buttons |= VncButtons.Right;
                break;
            case PointerUpdateKind.RightButtonReleased:
                _buttons &= ~VncButtons.Right;
                break;
            default:
                if (!properties.IsLeftButtonPressed)
                {
                    _buttons &= ~VncButtons.Left;
                }

                if (!properties.IsMiddleButtonPressed)
                {
                    _buttons &= ~VncButtons.Middle;
                }

                if (!properties.IsRightButtonPressed)
                {
                    _buttons &= ~VncButtons.Right;
                }

                break;
        }
    }

    private bool TryMapPointer(
        Point point,
        bool clampOutside,
        out int x,
        out int y) =>
        VncInputMapping.TryMapPointer(
            point,
            InputSurface.Bounds.Size,
            _frameWidth,
            _frameHeight,
            clampOutside,
            out x,
            out y);

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (_session is not { CanSendInput: true } session ||
            e.Key is Key.None or Key.ImeProcessed or Key.DeadCharProcessed)
        {
            return;
        }

        var platform = VncInputMapping.CurrentPlatform;
        var shortcut = VncInputMapping.IsShortcut(
            e.KeyModifiers,
            e.KeySymbol,
            platform);
        if (!shortcut && VncInputMapping.IsTextKey(e.Key, e.KeySymbol))
        {
            return;
        }

        var (keysym, scanCode) = VncInputMapping.MapPhysicalKey(e.PhysicalKey);
        if (keysym == 0)
        {
            return;
        }

        e.Handled = true;
        _pressedKeys[e.PhysicalKey] = (keysym, scanCode);
        var paste = e.PhysicalKey == PhysicalKey.V && e.KeyModifiers.HasFlag(KeyModifiers.Control) ||
                    e.PhysicalKey == PhysicalKey.Insert && e.KeyModifiers == KeyModifiers.Shift;
        session.SendKey(keysym, scanCode, down: true, paste: paste);
    }

    private void OnKeyUp(object? sender, KeyEventArgs e)
    {
        var handled = false;
        if (_session is { CanSendInput: true } session &&
            _pressedKeys.Remove(e.PhysicalKey, out var key))
        {
            handled = true;
            session.SendKey(key.Keysym, key.ScanCode, down: false);
        }

        if (VncInputMapping.CurrentPlatform ==
                VncInputMapping.KeyboardPlatform.MacOS &&
            e.PhysicalKey is PhysicalKey.MetaLeft or PhysicalKey.MetaRight &&
            _session is { CanSendInput: true } metaSession)
        {
            foreach (var pair in _pressedKeys
                         .Where(static item =>
                             !VncInputMapping.IsModifier(item.Value.Keysym))
                         .ToArray())
            {
                _pressedKeys.Remove(pair.Key);
                metaSession.SendKey(
                    pair.Value.Keysym,
                    pair.Value.ScanCode,
                    down: false);
                handled = true;
            }
        }

        if (handled)
        {
            e.Handled = true;
        }
    }

    private void OnTextInput(object? sender, TextInputEventArgs e)
    {
        if (_session is not { CanSendInput: true } session ||
            string.IsNullOrEmpty(e.Text) ||
            e.Text.IndexOfAny(['\r', '\n', '\t', '\b', '\u007f']) >= 0)
        {
            return;
        }

        var held = _pressedKeys.Values
            .Where(static key => VncInputMapping.IsCharacterModifier(key.Keysym))
            .ToArray();
        foreach (var key in held)
        {
            session.SendKey(key.Keysym, key.ScanCode, down: false);
        }

        session.SendText(e.Text);
        foreach (var key in held)
        {
            session.SendKey(key.Keysym, key.ScanCode, down: true);
        }

        e.Handled = true;
    }

    private void OnWindowActivated(object? sender, EventArgs e)
    {
        if (InputSurface.IsFocused && _clipboardTransfer.IsCompleted)
        {
            _ = PublishLocalClipboardAsync();
        }
    }

    private void OnWindowDeactivated(object? sender, EventArgs e) => ReleasePressedInput();

    private void OnInputSurfaceGotFocus(object? sender, RoutedEventArgs e)
    {
        if (_window?.IsActive == true && _clipboardTransfer.IsCompleted)
        {
            _ = PublishLocalClipboardAsync();
        }
    }

    private void OnInputSurfaceLostFocus(object? sender, RoutedEventArgs e) =>
        ReleasePressedInput();

    private void ReleasePressedInput()
    {
        if (_session is { IsConnected: true } session &&
            _pressedKeys.Count > 0)
        {
            foreach (var key in _pressedKeys.Values)
            {
                session.SendKey(key.Keysym, key.ScanCode, down: false);
            }
        }

        _pressedKeys.Clear();
        ReleasePointer();
    }

    private Task<bool> PublishLocalClipboardAsync() => QueueClipboardExchange(remoteText: null);

    private void OnClipboardTextReceived(string text) => _ = QueueClipboardExchange(text);

    private Task<bool> QueueClipboardExchange(string? remoteText)
    {
        if (!_presentationVisible ||
            _session is not { IsTextClipboardEnabled: true, CanSendInput: true } session)
        {
            return Task.FromResult(false);
        }

        _clipboardTransfer = ExchangeClipboardAsync(
            _clipboardTransfer, session, _presentationVersion, remoteText);
        return _clipboardTransfer;
    }

    private async Task<bool> ExchangeClipboardAsync(
        Task previous,
        VncSessionTabViewModel session,
        int version,
        string? remoteText)
    {
        try
        {
            await previous;
            if (version != _presentationVersion || !session.CanSendInput)
            {
                return false;
            }

            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard is null)
            {
                session.ReportClipboardFailure();
                return false;
            }

            if (remoteText is not null)
            {
                await clipboard.SetTextAsync(remoteText);
                return true;
            }

            string? text;
            using (var data = await clipboard.TryGetDataAsync())
            {
                text = data is null ? null : await data.TryGetTextAsync();
            }

            if (version != _presentationVersion || !session.CanSendInput)
            {
                return false;
            }

            return string.IsNullOrEmpty(text) || await session.SendLocalClipboardAsync(text);
        }
        catch (Exception)
        {
            if (version == _presentationVersion)
            {
                session.ReportClipboardFailure();
            }

            return false;
        }
    }

    private void OnSendCtrlAltDeleteClick(object? sender, RoutedEventArgs e)
    {
        _session?.SendCtrlAltDelete();
        QueueFocus();
    }
}
