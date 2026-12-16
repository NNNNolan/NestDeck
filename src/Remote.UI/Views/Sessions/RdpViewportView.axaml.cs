using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using Remote.Rdp;
using Remote.UI.Models.Sessions;
using Remote.UI.Models.Settings;
using Remote.UI.ViewModels.Sessions;

namespace Remote.UI.Views.Sessions;

public partial class RdpViewportView : UserControl
{
    private readonly Dictionary<PhysicalKey, long> _pressedKeys = [];
    private readonly Dictionary<MouseButton, long> _pressedButtons = [];
    private readonly List<Visual> _visibilitySources = [];
    private RdpSessionTabViewModel? _session;
    private WriteableBitmap? _bitmap;
    private IPointer? _capturedPointer;
    private Window? _hostWindow;
    private Point _lastPointerPosition;
    private bool _hasLastPointerPosition;
    private bool _isAttached;
    private bool _keyboardCaptureActive;
    private bool _pasteShortcutDown;
    private bool _secureAttentionChordActive;
    private bool _autotypeEscapeDown;
    private Task _remoteClipboardWriteTask = Task.CompletedTask;

    public RdpViewportView()
    {
        InitializeComponent();
        AddHandler(
            KeyDownEvent,
            OnKeyDown,
            RoutingStrategies.Tunnel);
        AddHandler(
            KeyUpEvent,
            OnKeyUp,
            RoutingStrategies.Tunnel);
        AddHandler(
            PointerMovedEvent,
            OnPointerMoved,
            RoutingStrategies.Tunnel);
        AddHandler(
            PointerPressedEvent,
            OnPointerPressed,
            RoutingStrategies.Tunnel);
        AddHandler(
            PointerReleasedEvent,
            OnPointerReleased,
            RoutingStrategies.Tunnel);
        AddHandler(
            PointerWheelChangedEvent,
            OnPointerWheelChanged,
            RoutingStrategies.Tunnel);
        AddHandler(
            PointerCaptureLostEvent,
            OnPointerCaptureLost,
            RoutingStrategies.Tunnel);
        DataContextChanged += OnDataContextChanged;
        GotFocus += OnGotFocus;
        LostFocus += OnLostFocus;
        LayoutUpdated += (_, _) => UpdateViewportSize();
    }

    internal event EventHandler? KeyboardCaptureContextChanged;

    internal bool IsKeyboardCaptureActive => _keyboardCaptureActive;

    protected override void OnAttachedToVisualTree(
        VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _isAttached = true;
        _hostWindow = TopLevel.GetTopLevel(this) as Window;
        if (_hostWindow is not null)
        {
            _hostWindow.Activated += OnHostWindowActivated;
            _hostWindow.Deactivated += OnHostWindowDeactivated;
            _hostWindow.PropertyChanged += OnHostWindowPropertyChanged;
            _hostWindow.ScalingChanged += OnHostWindowScalingChanged;
        }

        SubscribeVisualVisibilityChanges();
        BindSession(DataContext as RdpSessionTabViewModel);
        UpdatePresentationContext();
        RaiseKeyboardCaptureContextChanged();
    }

    protected override void OnDetachedFromVisualTree(
        VisualTreeAttachmentEventArgs e)
    {
        _isAttached = false;
        UnsubscribeVisualVisibilityChanges();
        UpdatePresentationContext();
        UnbindSession();
        if (_hostWindow is not null)
        {
            _hostWindow.Activated -= OnHostWindowActivated;
            _hostWindow.Deactivated -= OnHostWindowDeactivated;
            _hostWindow.PropertyChanged -= OnHostWindowPropertyChanged;
            _hostWindow.ScalingChanged -= OnHostWindowScalingChanged;
            _hostWindow = null;
        }

        _keyboardCaptureActive = false;
        RaiseKeyboardCaptureContextChanged();
        base.OnDetachedFromVisualTree(e);
    }

    private void OnDataContextChanged(
        object? sender,
        EventArgs e)
    {
        if (_isAttached)
        {
            BindSession(DataContext as RdpSessionTabViewModel);
        }
    }

    private void BindSession(RdpSessionTabViewModel? session)
    {
        if (ReferenceEquals(_session, session))
        {
            return;
        }

        UnbindSession();
        _session = session;
        if (_session is null)
        {
            RaiseKeyboardCaptureContextChanged();
            return;
        }

        _session.FrameAvailable += OnFrameAvailable;
        _session.FrameCleared += OnFrameCleared;
        _session.PropertyChanged += OnSessionPropertyChanged;
        _session.RemoteClipboardTextReceived += OnRemoteClipboardTextReceived;
        RestoreCachedFrame();
        _session.RequestFrameRedraw();
        UpdatePresentationContext();
        RaiseKeyboardCaptureContextChanged();
    }

    private void UnbindSession()
    {
        var session = _session;
        session?.SetPresentationContext(false, false);
        CancelClipboardPaste();
        _pasteShortcutDown = false;
        ReleaseHeldInput();
        _keyboardCaptureActive = false;
        if (session is not null)
        {
            session.FrameAvailable -= OnFrameAvailable;
            session.FrameCleared -= OnFrameCleared;
            session.PropertyChanged -= OnSessionPropertyChanged;
            session.RemoteClipboardTextReceived -= OnRemoteClipboardTextReceived;
            _session = null;
        }

        if (session is not null &&
            _bitmap is { } bitmap &&
            session.TryRetainCachedFrameBitmap(bitmap))
        {
            FrameImage.Source = null;
            _bitmap = null;
        }

        ClearFrame();
        RaiseKeyboardCaptureContextChanged();
    }

    private void OnSessionPropertyChanged(
        object? sender,
        PropertyChangedEventArgs e)
    {
        if (e.PropertyName is
                nameof(RdpSessionTabViewModel.IsSelected) or
                nameof(RdpSessionTabViewModel.State))
        {
            UpdatePresentationContext();
        }

        if (e.PropertyName is
                nameof(RdpSessionTabViewModel.IsKeyboardCaptureEnabled) or
                nameof(RdpSessionTabViewModel.CanSendInput) or
                nameof(RdpSessionTabViewModel.IsSelected) or
                nameof(RdpSessionTabViewModel.State) or
                nameof(RdpSessionTabViewModel.HasRemoteFrame))
        {
            RaiseKeyboardCaptureContextChanged();
        }

        if (e.PropertyName is
                (nameof(RdpSessionTabViewModel.CanSendInput) or
                 nameof(RdpSessionTabViewModel.State) or
                 nameof(RdpSessionTabViewModel.HasRemoteFrame) or
                 nameof(RdpSessionTabViewModel.IsSelected)) &&
            _session?.CanSendInput != true)
        {
            CancelClipboardPaste();
        }
    }

    private void OnGotFocus(
        object? sender,
        RoutedEventArgs e)
    {
        RaiseKeyboardCaptureContextChanged();
    }

    private void OnLostFocus(
        object? sender,
        RoutedEventArgs e)
    {
        CancelClipboardPaste();
        ReleaseHeldInput();
        RaiseKeyboardCaptureContextChanged();
    }

    private void OnHostWindowActivated(
        object? sender,
        EventArgs e)
    {
        UpdatePresentationContext();
        RaiseKeyboardCaptureContextChanged();
    }

    private void OnHostWindowDeactivated(
        object? sender,
        EventArgs e)
    {
        CancelClipboardPaste();
        ReleaseHeldInput();
        UpdatePresentationContext();
        RaiseKeyboardCaptureContextChanged();
    }

    private void OnHostWindowPropertyChanged(
        object? sender,
        AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == Window.WindowStateProperty ||
            e.Property == Visual.IsVisibleProperty)
        {
            UpdatePresentationContext();
        }
    }

    private void OnHostWindowScalingChanged(object? sender, EventArgs e) =>
        UpdateViewportSize();

    protected override void OnPropertyChanged(
        AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == Visual.VisualParentProperty)
        {
            if (_isAttached)
            {
                SubscribeVisualVisibilityChanges();
            }

            UpdatePresentationContext();
        }
    }

    private void SubscribeVisualVisibilityChanges()
    {
        UnsubscribeVisualVisibilityChanges();
        _visibilitySources.Add(this);
        _visibilitySources.AddRange(this.GetVisualAncestors());
        foreach (var source in _visibilitySources)
        {
            source.PropertyChanged += OnVisibilitySourcePropertyChanged;
        }
    }

    private void UnsubscribeVisualVisibilityChanges()
    {
        foreach (var source in _visibilitySources)
        {
            source.PropertyChanged -= OnVisibilitySourcePropertyChanged;
        }

        _visibilitySources.Clear();
    }

    private void OnVisibilitySourcePropertyChanged(
        object? sender,
        AvaloniaPropertyChangedEventArgs change)
    {
        if (change.Property == Visual.IsVisibleProperty)
        {
            UpdatePresentationContext();
        }
    }

    private void OnFrameAvailable(
        object? sender,
        EventArgs e)
    {
        RenderLatestFrame();
    }

    private void OnFrameCleared(
        object? sender,
        EventArgs e)
    {
        CancelClipboardPaste();
        ReleaseHeldInput();
        ClearFrame();
        RaiseKeyboardCaptureContextChanged();
    }

    private void OnRemoteClipboardTextReceived(RdpClipboardText text)
    {
        var session = _session;
        if (session is null || !IsRemoteClipboardContextCurrent(session))
        {
            return;
        }

        _remoteClipboardWriteTask = WriteRemoteClipboardTextAsync(
            _remoteClipboardWriteTask,
            session,
            text);
    }

    private async Task WriteRemoteClipboardTextAsync(
        Task previousWrite,
        RdpSessionTabViewModel session,
        RdpClipboardText text)
    {
        try
        {
            await previousWrite.ConfigureAwait(true);
            if (!IsRemoteClipboardContextCurrent(session))
            {
                return;
            }

            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard is null)
            {
                session.ShowClipboardPasteStatus("RdpCopyFailed");
                return;
            }

            await clipboard.SetTextAsync(text.Text).ConfigureAwait(true);
        }
        catch (Exception)
        {
            if (IsRemoteClipboardContextCurrent(session))
            {
                session.ShowClipboardPasteStatus("RdpCopyFailed");
            }
        }
    }

    private bool IsRemoteClipboardContextCurrent(
        RdpSessionTabViewModel session)
    {
        return _isAttached &&
               ReferenceEquals(_session, session) &&
               ReferenceEquals(DataContext, session) &&
               IsEffectivelyVisible &&
               session.IsSelected &&
               session.IsConnected;
    }

    internal bool HasFrameBitmap => _bitmap is not null;

    private void RestoreCachedFrame()
    {
        var session = _session;
        if (session?.TakeCachedFrameBitmap() is not { } cachedFrame)
        {
            return;
        }

        if (!session.IsConnected || !session.HasRemoteFrame)
        {
            cachedFrame.Dispose();
            return;
        }

        _bitmap = cachedFrame;
        FrameImage.Source = cachedFrame;
    }

    private void ClearBitmap()
    {
        FrameImage.Source = null;
        _bitmap?.Dispose();
        _bitmap = null;
    }

    private void RenderLatestFrame()
    {
        var session = _session;
        if (session is null || session.LatestFrame is not { } frame)
        {
            return;
        }

        if (frame.Width <= 0 || frame.Height <= 0 ||
            frame.Stride < (long)frame.Width * 4 ||
            (long)frame.Stride * frame.Height > Array.MaxLength)
        {
            session.ReportFrameReadFailure();
            return;
        }

        var result = CopyToBitmap(session, in frame);
        if (result.Status == RdpOperationStatus.Ok &&
            result.Frame is { } copiedFrame)
        {
            FrameImage.Source = _bitmap;
            FrameImage.InvalidateVisual();
            session.MarkFramePresented(copiedFrame);
            return;
        }

        if (result.Status != RdpOperationStatus.StaleFrame &&
            result.Status != RdpOperationStatus.NotConnected)
        {
            session.ReportFrameReadFailure();
        }
    }

    private unsafe RdpFrameReadResult CopyToBitmap(
        RdpSessionTabViewModel session,
        in RdpFrameInfo frame)
    {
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

        // The span is valid only while the bitmap is locked.
        using var target = _bitmap.Lock();
        var pixels = new Span<byte>(target.Address.ToPointer(), checked(target.RowBytes * frame.Height));
        return session.CopyFrame(pixels, target.RowBytes, frame);
    }

    private void ClearFrame()
    {
        CancelClipboardPaste();
        ClearInputState();
        ClearBitmap();
    }

    private void OnKeyDown(
        object? sender,
        KeyEventArgs e)
    {
        if (e.Handled || _keyboardCaptureActive)
        {
            return;
        }

        var session = _session;
        if (session is null)
        {
            return;
        }

        if (_pasteShortcutDown && IsPasteKey(e))
        {
            e.Handled = true;
            return;
        }

        if (IsPasteShortcut(e))
        {
            _pasteShortcutDown = true;
            e.Handled = true;
            _ = StartClipboardPasteAsync(session);
            return;
        }

        if (e.PhysicalKey == PhysicalKey.Escape &&
            TryHandleAutotypeEscape(session, isUp: false))
        {
            e.Handled = true;
            return;
        }

        if (e.PhysicalKey == PhysicalKey.End &&
            _secureAttentionChordActive)
        {
            e.Handled = true;
            return;
        }

        if (e.PhysicalKey == PhysicalKey.End &&
            IsSecureAttentionChord())
        {
            if (TrySendSecureAttentionDelete())
            {
                _secureAttentionChordActive = true;
                e.Handled = true;
            }

            return;
        }

        if (!RdpInputMapping.TryMapKeyboard(
                e.PhysicalKey,
                release: false,
                out var input))
        {
            return;
        }

        var held = session.QueueHeldInput(input);
        if (held.Status != RdpOperationStatus.Ok)
        {
            return;
        }

        e.Handled = true;
        _pressedKeys[e.PhysicalKey] = held.Generation;
    }

    private void OnKeyUp(
        object? sender,
        KeyEventArgs e)
    {
        if (e.Handled || _keyboardCaptureActive)
        {
            return;
        }

        if (_pasteShortcutDown && IsPasteKey(e))
        {
            _pasteShortcutDown = false;
            e.Handled = true;
            return;
        }

        var session = _session;
        if (session is null)
        {
            return;
        }

        if (e.PhysicalKey == PhysicalKey.Escape &&
            TryHandleAutotypeEscape(session, isUp: true))
        {
            e.Handled = true;
            return;
        }

        if (e.PhysicalKey == PhysicalKey.End &&
            _secureAttentionChordActive)
        {
            _secureAttentionChordActive = false;
            e.Handled = true;
            return;
        }

        if (!_pressedKeys.TryGetValue(
                e.PhysicalKey,
                out var generation) ||
            !RdpInputMapping.TryMapKeyboard(
                e.PhysicalKey,
                release: true,
                out var input))
        {
            return;
        }

        session.QueueInputRelease(input, generation);
        _pressedKeys.Remove(e.PhysicalKey);
        e.Handled = true;
    }

    internal bool HandleCapturedKey(
        uint virtualKey,
        ushort scanCode,
        bool extended,
        bool isUp)
    {
        if (!_keyboardCaptureActive)
        {
            return false;
        }

        var session = _session;
        var hookFlags =
            (extended ? 0x01u : 0u) |
            (isUp ? 0x80u : 0u);
        if (session is null)
        {
            return false;
        }

        if (virtualKey == 0x1B && TryHandleAutotypeEscape(session, isUp))
        {
            return true;
        }

        if (virtualKey == 0x56)
        {
            if (_pasteShortcutDown)
            {
                if (isUp)
                {
                    _pasteShortcutDown = false;
                }

                return true;
            }

            if (!isUp && IsCapturedPasteShortcut())
            {
                _pasteShortcutDown = true;
                _ = StartClipboardPasteAsync(session);
                return true;
            }
        }

        if (virtualKey == 0x23)
        {
            if (isUp)
            {
                if (_secureAttentionChordActive)
                {
                    _secureAttentionChordActive = false;
                    return true;
                }
            }
            else if (_secureAttentionChordActive)
            {
                return true;
            }
            else if (IsSecureAttentionChord() &&
                     TrySendSecureAttentionDelete())
            {
                _secureAttentionChordActive = true;
                return true;
            }
        }

        if (!RdpInputMapping.TryMapHookKeyboard(
                virtualKey,
                scanCode,
                hookFlags,
                out var key,
                out var input))
        {
            return false;
        }

        if (isUp)
        {
            if (!_pressedKeys.TryGetValue(key, out var generation))
            {
                return false;
            }

            session.QueueInputRelease(input, generation);
            _pressedKeys.Remove(key);
            return true;
        }

        var held = session.QueueHeldInput(input);
        if (held.Status != RdpOperationStatus.Ok)
        {
            return false;
        }

        _pressedKeys[key] = held.Generation;
        return true;
    }

    private bool TryHandleAutotypeEscape(RdpSessionTabViewModel session, bool isUp)
    {
        if (_autotypeEscapeDown)
        {
            _autotypeEscapeDown = !isUp;
            return true;
        }

        _autotypeEscapeDown = !isUp && session.TryStopRdpAutotype();
        return _autotypeEscapeDown;
    }

    internal bool IsLauncherShortcutPressed(
        uint virtualKey,
        LauncherShortcut? shortcut)
    {
        if (shortcut is not { } activeShortcut)
        {
            return false;
        }

        var modifiers = LauncherShortcutModifiers.None;
        if (HasPressedKey(PhysicalKey.ControlLeft) ||
            HasPressedKey(PhysicalKey.ControlRight))
        {
            modifiers |= LauncherShortcutModifiers.Control;
        }

        if (HasPressedKey(PhysicalKey.AltLeft) ||
            HasPressedKey(PhysicalKey.AltRight))
        {
            modifiers |= LauncherShortcutModifiers.Alt;
        }

        if (HasPressedKey(PhysicalKey.ShiftLeft) ||
            HasPressedKey(PhysicalKey.ShiftRight))
        {
            modifiers |= LauncherShortcutModifiers.Shift;
        }

        if (HasPressedKey(PhysicalKey.MetaLeft) ||
            HasPressedKey(PhysicalKey.MetaRight))
        {
            modifiers |= LauncherShortcutModifiers.Windows;
        }

        return activeShortcut.MatchesVirtualKey(virtualKey, modifiers);
    }

    internal void SetKeyboardCaptureActive(bool active)
    {
        if (_keyboardCaptureActive == active)
        {
            return;
        }

        if (active)
        {
            ReleaseHeldKeys();
        }

        _keyboardCaptureActive = active;
    }

    private void UpdatePresentationContext()
    {
        var visible = _isAttached && IsEffectivelyVisible;
        _session?.SetPresentationContext(
            visible,
            _hostWindow is
            {
                IsActive: true,
                WindowState: not WindowState.Minimized,
            });
        if (_hostWindow is { } hostWindow &&
            (hostWindow.WindowState == WindowState.Minimized ||
             !hostWindow.IsVisible))
        {
            ClearBitmap();
        }

        UpdateViewportSize();
    }

    private void UpdateViewportSize()
    {
        if (!_isAttached || !IsEffectivelyVisible || _session?.IsSelected != true ||
            _hostWindow?.WindowState == WindowState.Minimized ||
            TopLevel.GetTopLevel(this) is not { } topLevel)
        {
            return;
        }

        if (CalculateViewportSize(Bounds.Size, topLevel.RenderScaling) is { } viewport)
        {
            _session.SetViewportSize(viewport.Width, viewport.Height, viewport.ScalePercent);
        }
    }

    internal static (int Width, int Height, int ScalePercent)? CalculateViewportSize(
        Size availableSize,
        double renderScaling)
    {
        if (!double.IsFinite(availableSize.Width) || !double.IsFinite(availableSize.Height) ||
            !double.IsFinite(renderScaling) || availableSize.Width <= 0 ||
            availableSize.Height <= 0 || renderScaling <= 0)
        {
            return null;
        }

        var width = (int)Math.Clamp(Math.Round(availableSize.Width * renderScaling), 200, 8192) & ~1;
        var height = (int)Math.Clamp(Math.Round(availableSize.Height * renderScaling), 200, 8192);
        var pixelCount = (long)width * height;
        if (pixelCount > RdpConnectionPlan.MaximumDesktopPixels)
        {
            var scale = Math.Sqrt(RdpConnectionPlan.MaximumDesktopPixels / (double)pixelCount);
            width = Math.Max(200, (int)Math.Floor(width * scale)) & ~1;
            height = Math.Max(200, (int)Math.Floor(height * scale));
            while ((long)width * height > RdpConnectionPlan.MaximumDesktopPixels)
            {
                if (width >= height)
                {
                    width -= 2;
                }
                else
                {
                    height--;
                }
            }
        }
        var scalePercent = (int)Math.Clamp(Math.Round(renderScaling * 100), 100, 500);
        return (width, height, scalePercent);
    }

    internal Task StartClipboardPasteAsync(
        RdpSessionTabViewModel session)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (!ReferenceEquals(_session, session))
        {
            return Task.CompletedTask;
        }

        session.CancelRdpTransientClipboardActions();
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is null)
        {
            session.ShowClipboardPasteStatus("RdpPasteUnavailable");
            return Task.CompletedTask;
        }

        return session.StartClipboardPasteAsync(
            cancellationToken => ReadClipboardContentAsync(
                clipboard,
                cancellationToken),
            IsClipboardPasteContextCurrent,
            IsPasteModifierHeld);
    }

    internal void CancelClipboardPaste()
    {
        _autotypeEscapeDown = false;
        _session?.CancelClipboardPaste();
    }

    internal Task StartClipboardCopyAsync(
        RdpSessionTabViewModel session,
        long generation)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (!ReferenceEquals(_session, session))
        {
            return Task.CompletedTask;
        }

        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is null)
        {
            session.ShowClipboardPasteStatus("RdpCopyUnavailable");
            return Task.CompletedTask;
        }

        return session.StartRdpClipboardCopyAsync(
            generation,
            text => clipboard.SetTextAsync(text),
            IsClipboardPasteContextCurrent,
            IsPasteModifierHeld);
    }

    internal bool IsInputContextCurrent(RdpSessionTabViewModel session)
    {
        return ReferenceEquals(_session, session) &&
               IsClipboardPasteContextCurrent();
    }

    internal static async Task<RdpClipboardPasteContent?>
        ReadClipboardContentAsync(
            IClipboard clipboard,
            CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(clipboard);
        cancellationToken.ThrowIfCancellationRequested();
        using var data = await clipboard.TryGetDataAsync();
        cancellationToken.ThrowIfCancellationRequested();
        if (data is null)
        {
            return null;
        }

        var files = await data.TryGetFilesAsync();
        cancellationToken.ThrowIfCancellationRequested();
        if (files is { Length: > 0 })
        {
            var paths = new List<string>(files.Length);
            foreach (var file in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var path = file.TryGetLocalPath();
                if (string.IsNullOrWhiteSpace(path) ||
                    !Path.IsPathFullyQualified(path))
                {
                    return new RdpClipboardPasteContent(
                        null,
                        null,
                        HasFiles: true);
                }

                paths.Add(path);
            }

            return new RdpClipboardPasteContent(
                paths,
                null,
                HasFiles: true);
        }

        var text = await data.TryGetTextAsync();
        cancellationToken.ThrowIfCancellationRequested();
        return text is null
            ? null
            : new RdpClipboardPasteContent(
                null,
                text,
                HasFiles: false);
    }

    private bool IsClipboardPasteContextCurrent()
    {
        var session = _session;
        return _isAttached &&
               session is not null &&
               ReferenceEquals(DataContext, session) &&
               IsEffectivelyVisible &&
               IsFocused &&
               _hostWindow is
               {
                   IsActive: true,
                   WindowState: not WindowState.Minimized,
               };
    }

    private bool IsPasteModifierHeld()
    {
        return HasPressedKey(PhysicalKey.ControlLeft) ||
               HasPressedKey(PhysicalKey.ControlRight);
    }

    private bool IsPasteShortcut(KeyEventArgs e)
    {
        if (!IsPasteKey(e))
        {
            return false;
        }

        var control =
            e.KeyModifiers.HasFlag(KeyModifiers.Control) ||
            HasPressedKey(PhysicalKey.ControlLeft) ||
            HasPressedKey(PhysicalKey.ControlRight);
        var alt =
            e.KeyModifiers.HasFlag(KeyModifiers.Alt) ||
            HasPressedKey(PhysicalKey.AltLeft) ||
            HasPressedKey(PhysicalKey.AltRight);
        var shift =
            e.KeyModifiers.HasFlag(KeyModifiers.Shift) ||
            HasPressedKey(PhysicalKey.ShiftLeft) ||
            HasPressedKey(PhysicalKey.ShiftRight);
        var meta =
            e.KeyModifiers.HasFlag(KeyModifiers.Meta) ||
            HasPressedKey(PhysicalKey.MetaLeft) ||
            HasPressedKey(PhysicalKey.MetaRight);
        return control && !alt && !shift && !meta;
    }

    private static bool IsPasteKey(KeyEventArgs e)
    {
        return e.PhysicalKey == PhysicalKey.V ||
               e.Key == Key.V;
    }

    private bool IsCapturedPasteShortcut()
    {
        var control =
            HasPressedKey(PhysicalKey.ControlLeft) ||
            HasPressedKey(PhysicalKey.ControlRight);
        var alt =
            HasPressedKey(PhysicalKey.AltLeft) ||
            HasPressedKey(PhysicalKey.AltRight);
        var shift =
            HasPressedKey(PhysicalKey.ShiftLeft) ||
            HasPressedKey(PhysicalKey.ShiftRight);
        var meta =
            HasPressedKey(PhysicalKey.MetaLeft) ||
            HasPressedKey(PhysicalKey.MetaRight);
        return control && !alt && !shift && !meta;
    }

    internal void ReleaseKeyboardCaptureInput()
    {
        ReleaseHeldKeys();
    }

    private bool TrySendSecureAttentionDelete()
    {
        var session = _session;
        if (session is null ||
            !RdpInputMapping.TryMapKeyboard(
                PhysicalKey.Delete,
                release: false,
                out var down) ||
            !RdpInputMapping.TryMapKeyboard(
                PhysicalKey.Delete,
                release: true,
                out var up))
        {
            return false;
        }

        var held = session.QueueHeldInput(down);
        if (held.Status != RdpOperationStatus.Ok)
        {
            return false;
        }

        session.QueueInputRelease(up, held.Generation);
        return true;
    }

    private bool IsSecureAttentionChord()
    {
        var hasControl =
            HasPressedKey(PhysicalKey.ControlLeft) ||
            HasPressedKey(PhysicalKey.ControlRight);
        var hasAlt =
            HasPressedKey(PhysicalKey.AltLeft) ||
            HasPressedKey(PhysicalKey.AltRight);
        return hasControl && hasAlt;
    }

    private bool HasPressedKey(PhysicalKey key)
    {
        return _pressedKeys.ContainsKey(key);
    }

    private void OnPointerMoved(
        object? sender,
        PointerEventArgs e)
    {
        var session = _session;
        if (session?.CanSendInput != true ||
            !TryMapPointer(e, out var x, out var y))
        {
            return;
        }

        if (session.QueueInput(RdpInputEvent.Mouse(
                x,
                y,
                RdpMouseFlags.Move)) != RdpOperationStatus.Ok)
        {
            return;
        }

        RememberPointerPosition(x, y);
        e.Handled = true;
    }

    private void OnPointerPressed(
        object? sender,
        PointerPressedEventArgs e)
    {
        Focus();
        var session = _session;
        if (session?.CanSendInput != true ||
            !TryMapPointer(e, out var x, out var y))
        {
            return;
        }

        var properties = e
            .GetCurrentPoint(FrameImage)
            .Properties;
        var updateKind = properties.PointerUpdateKind;
        if (!TryMapPressedButton(
                updateKind,
                out var button,
                out var buttonFlag))
        {
            return;
        }

        var held = session.QueueHeldInput(RdpInputEvent.Mouse(
            x,
            y,
            RdpMouseFlags.Down | buttonFlag));
        if (held.Status != RdpOperationStatus.Ok)
        {
            return;
        }

        RememberPointerPosition(x, y);
        _pressedButtons[button] = held.Generation;
        _capturedPointer = e.Pointer;
        e.Pointer.Capture(this);
        e.Handled = true;
    }

    private void OnPointerReleased(
        object? sender,
        PointerReleasedEventArgs e)
    {
        var session = _session;
        if (session is null)
        {
            return;
        }

        var properties = e
            .GetCurrentPoint(FrameImage)
            .Properties;
        var updateKind = properties.PointerUpdateKind;
        if (!TryMapReleasedButton(
                updateKind,
                out var releasedButton,
                out var buttonFlag) ||
            !_pressedButtons.TryGetValue(
                releasedButton,
                out var generation))
        {
            return;
        }

        if (!TryMapPointer(e, out var x, out var y))
        {
            if (!_hasLastPointerPosition)
            {
                return;
            }

            x = (int)_lastPointerPosition.X;
            y = (int)_lastPointerPosition.Y;
        }

        session.QueueInputRelease(
            RdpInputEvent.Mouse(x, y, buttonFlag),
            generation);
        RememberPointerPosition(x, y);
        _pressedButtons.Remove(releasedButton);
        e.Handled = true;

        var hasOtherButton =
            properties.IsLeftButtonPressed ||
            properties.IsRightButtonPressed ||
            properties.IsMiddleButtonPressed;
        if (!hasOtherButton &&
            ReferenceEquals(_capturedPointer, e.Pointer))
        {
            _capturedPointer = null;
            e.Pointer.Capture(null);
        }
    }

    private void OnPointerWheelChanged(
        object? sender,
        PointerWheelEventArgs e)
    {
        var session = _session;
        if (session?.CanSendInput != true ||
            !TryMapPointer(e, out var x, out var y))
        {
            return;
        }

        var sent = false;
        var vertical = RdpInputMapping.BuildWheelFlags(
            horizontal: false,
            e.Delta.Y);
        if (vertical != RdpMouseFlags.None)
        {
            sent = session.QueueInput(
                RdpInputEvent.Mouse(x, y, vertical)) ==
                RdpOperationStatus.Ok;
        }

        var horizontal = RdpInputMapping.BuildWheelFlags(
            horizontal: true,
            e.Delta.X);
        if (horizontal != RdpMouseFlags.None)
        {
            sent |= session.QueueInput(
                RdpInputEvent.Mouse(x, y, horizontal)) ==
                RdpOperationStatus.Ok;
        }

        if (sent)
        {
            RememberPointerPosition(x, y);
            e.Handled = true;
        }
    }

    private bool TryMapPointer(
        PointerEventArgs e,
        out int x,
        out int y)
    {
        x = 0;
        y = 0;
        if (_session?.LatestFrame is not { } frame)
        {
            return false;
        }

        return RdpInputMapping.TryMapPointer(
            e.GetPosition(FrameImage),
            FrameImage.Bounds.Size,
            frame.Width,
            frame.Height,
            out x,
            out y);
    }

    private void RememberPointerPosition(
        int x,
        int y)
    {
        _lastPointerPosition = new Point(x, y);
        _hasLastPointerPosition = true;
    }

    private void ReleaseHeldInput()
    {
        var buttons = _pressedButtons.ToArray();
        var hasPointerPosition = _hasLastPointerPosition;
        var x = (int)_lastPointerPosition.X;
        var y = (int)_lastPointerPosition.Y;
        ReleaseHeldKeys();
        ClearPointerState();

        var session = _session;
        if (!hasPointerPosition || session is null)
        {
            return;
        }

        foreach (var (button, generation) in buttons)
        {
            var flags = button switch
            {
                MouseButton.Left => RdpMouseFlags.Button1,
                MouseButton.Right => RdpMouseFlags.Button2,
                MouseButton.Middle => RdpMouseFlags.Button3,
                _ => RdpMouseFlags.None,
            };
            if (flags != RdpMouseFlags.None)
            {
                session.QueueInputRelease(
                    RdpInputEvent.Mouse(x, y, flags),
                    generation);
            }
        }
    }

    private void ReleaseHeldKeys()
    {
        var session = _session;
        var keys = _pressedKeys.ToArray();
        _pressedKeys.Clear();
        _secureAttentionChordActive = false;
        if (session is null)
        {
            return;
        }

        foreach (var (key, generation) in keys)
        {
            if (RdpInputMapping.TryMapKeyboard(
                key,
                release: true,
                out var input))
            {
                session.QueueInputRelease(input, generation);
            }
        }
    }

    private void ClearPointerState()
    {
        _pressedButtons.Clear();
        _hasLastPointerPosition = false;
        var pointer = _capturedPointer;
        _capturedPointer = null;
        pointer?.Capture(null);
    }

    private void ClearInputState()
    {
        _pressedKeys.Clear();
        _secureAttentionChordActive = false;
        ClearPointerState();
    }

    private void OnPointerCaptureLost(
        object? sender,
        PointerCaptureLostEventArgs e)
    {
        if (ReferenceEquals(_capturedPointer, e.Pointer))
        {
            _capturedPointer = null;
        }

        ReleaseHeldInput();
    }

    private void RaiseKeyboardCaptureContextChanged()
    {
        KeyboardCaptureContextChanged?.Invoke(this, EventArgs.Empty);
    }

    private static bool TryMapPressedButton(
        PointerUpdateKind updateKind,
        out MouseButton button,
        out RdpMouseFlags flag)
    {
        (button, flag) = updateKind switch
        {
            PointerUpdateKind.LeftButtonPressed =>
                (MouseButton.Left, RdpMouseFlags.Button1),
            PointerUpdateKind.RightButtonPressed =>
                (MouseButton.Right, RdpMouseFlags.Button2),
            PointerUpdateKind.MiddleButtonPressed =>
                (MouseButton.Middle, RdpMouseFlags.Button3),
            _ => (MouseButton.None, RdpMouseFlags.None),
        };
        return flag != RdpMouseFlags.None;
    }

    private static bool TryMapReleasedButton(
        PointerUpdateKind updateKind,
        out MouseButton button,
        out RdpMouseFlags flag)
    {
        (button, flag) = updateKind switch
        {
            PointerUpdateKind.LeftButtonReleased =>
                (MouseButton.Left, RdpMouseFlags.Button1),
            PointerUpdateKind.RightButtonReleased =>
                (MouseButton.Right, RdpMouseFlags.Button2),
            PointerUpdateKind.MiddleButtonReleased =>
                (MouseButton.Middle, RdpMouseFlags.Button3),
            _ => (MouseButton.None, RdpMouseFlags.None),
        };
        return flag != RdpMouseFlags.None;
    }
}
