using System.Globalization;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using NestDeck.Core.Hosts;
using NestDeck.Mobile.Platform;
using NestDeck.Mobile.Services;
using NestDeck.Rdp;

namespace NestDeck.Mobile.ViewModels;

public sealed partial class RdpWorkspaceViewModel : ObservableObject, IAsyncDisposable
{
    public const double MinimumZoomScale = 1.0;
    public const double MaximumZoomScale = 3.0;

    private readonly MobileRdpSession _runtime;
    private readonly IMobilePlatform _platform;
    private readonly MobilePreferencesService _preferences;
    private int _disposed;
    private RdpSession? _attachedSession;

    public RdpWorkspaceViewModel(
        MobileRdpSession runtime,
        IMobilePlatform platform,
        MobilePreferencesService preferences)
    {
        _runtime = runtime;
        _platform = platform;
        _preferences = preferences;
        _statusText = runtime.StatusText;
        _detailText = runtime.DetailText;
        runtime.Changed += OnRuntimeChanged;
    }

    public HostProfile Host => _runtime.Host;

    public string HostName => Host.Name;

    public string ProtocolLabel => "RDP";

    public string Endpoint => HostProfileRules.FormatEndpoint(Host);

    public RdpSession? Session => _runtime.Session;

    public IReadOnlyList<string> ComboOptions { get; } =
    [
        "Ctrl + Alt + Del",
        "Ctrl + Esc",
        "Alt + Tab",
        "Windows + L",
    ];

    public event Action<RdpSession>? SessionAttached;

    public event Action<RdpFrameInfo>? FrameUpdated;

    public Action? CloseRequested { get; set; }

    public Action? BackRequested { get; set; }

    [ObservableProperty]
    private string _statusText;

    [ObservableProperty]
    private string _detailText;

    [ObservableProperty]
    private string _resolutionText = string.Empty;

    [ObservableProperty]
    private string _errorText = string.Empty;

    partial void OnErrorTextChanged(string value)
    {
        OnPropertyChanged(nameof(HasError));
    }

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private int _modeIndex;

    partial void OnModeIndexChanged(int value)
    {
        OnPropertyChanged(nameof(IsMouseMode));
        OnPropertyChanged(nameof(ModeLabel));
    }

    [ObservableProperty]
    private bool _isIslandExpanded = true;

    [ObservableProperty]
    private bool _isComboMenuOpen;

    [ObservableProperty]
    private bool _isZoomMenuOpen;

    [ObservableProperty]
    private double _zoomScale = 1.0;

    partial void OnZoomScaleChanged(double value)
    {
        OnPropertyChanged(nameof(ZoomLabel));
        OnPropertyChanged(nameof(IsZoom10));
        OnPropertyChanged(nameof(IsZoom15));
        OnPropertyChanged(nameof(IsZoom20));
        OnPropertyChanged(nameof(IsZoom25));
        OnPropertyChanged(nameof(IsZoom30));
    }

    [ObservableProperty]
    private bool _isKeyRowOpen;

    [ObservableProperty]
    private bool _isKeyboardOpen;

    [ObservableProperty]
    private string _keyboardText = string.Empty;

    [ObservableProperty]
    private bool _isPortrait;

    [ObservableProperty]
    private string _armedModifier = string.Empty;

    partial void OnArmedModifierChanged(string value)
    {
        OnPropertyChanged(nameof(IsCtrlArmed));
        OnPropertyChanged(nameof(IsAltArmed));
        OnPropertyChanged(nameof(IsWinArmed));
        OnPropertyChanged(nameof(HasArmedModifier));
    }

    public bool HasError => !string.IsNullOrWhiteSpace(ErrorText);

    public bool IsCtrlArmed => ArmedModifier == "CTRL";

    public bool IsAltArmed => ArmedModifier == "ALT";

    public bool IsWinArmed => ArmedModifier == "WIN";

    public bool HasArmedModifier => ArmedModifier.Length != 0;

    public bool IsMouseMode => ModeIndex == 1;

    public string ModeLabel => IsMouseMode ? "鼠标" : "触控";

    public string ZoomLabel => ZoomScale.ToString("0.0", CultureInfo.InvariantCulture) + "x";

    public bool IsZoom10 => Math.Abs(ZoomScale - 1.0) < 0.05;

    public bool IsZoom15 => Math.Abs(ZoomScale - 1.5) < 0.05;

    public bool IsZoom20 => Math.Abs(ZoomScale - 2.0) < 0.05;

    public bool IsZoom25 => Math.Abs(ZoomScale - 2.5) < 0.05;

    public bool IsZoom30 => Math.Abs(ZoomScale - 3.0) < 0.05;

    public bool IsConnected => _runtime.Session?.State == RdpSessionState.Connected;

    public async Task ConnectAsync(string? quickPassword)
    {
        ErrorText = string.Empty;
        IsBusy = true;
        IsIslandExpanded = true;
        try
        {
            await _runtime.ConnectAsync(quickPassword, CancellationToken.None).ConfigureAwait(false);
            await Dispatcher.UIThread.InvokeAsync(async () =>
            {
                AttachSession();
                RefreshState();
                IsPortrait = _runtime.Viewport.Width < _runtime.Viewport.Height;
                if (_preferences.Current.KeepAwake)
                {
                    await _platform.SetKeepAwakeAsync(true);
                }
            });
        }
        catch (Exception exception)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                ErrorText = exception.Message;
                IsBusy = false;
                RefreshState();
            });
        }
    }

    public async Task EnterAsync()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        try
        {
            var viewport = RdpViewportPlanner.GetLandscape(_platform.GetDisplayPixels());
            _runtime.SetDesiredOrientation(MobileOrientation.Landscape);
            await _platform
                .SetOrientationAsync(MobileOrientation.Landscape, CancellationToken.None)
                .ConfigureAwait(true);
            await _runtime
                .RequestResizeAsync(viewport.Width, viewport.Height, CancellationToken.None)
                .ConfigureAwait(true);
            IsPortrait = false;
            IsIslandExpanded = true;
            UpdateResolution(viewport);
            if (_preferences.Current.KeepAwake)
            {
                await _platform.SetKeepAwakeAsync(true).ConfigureAwait(true);
            }
        }
        catch (Exception exception)
        {
            ErrorText = exception.Message;
        }
    }

    public async Task OnHiddenAsync()
    {
        if (Volatile.Read(ref _disposed) == 0)
        {
            await _platform
                .SetOrientationAsync(MobileOrientation.Portrait, CancellationToken.None)
                .ConfigureAwait(false);
        }

        if (_preferences.Current.KeepAwake)
        {
            await _platform.SetKeepAwakeAsync(false).ConfigureAwait(false);
        }
    }

    public async Task ToggleOrientationAsync()
    {
        try
        {
            await _runtime.RotateAsync(CancellationToken.None).ConfigureAwait(true);
            IsPortrait = _runtime.Viewport.Width < _runtime.Viewport.Height;
            UpdateResolution(_runtime.Viewport);
        }
        catch (Exception exception)
        {
            ErrorText = exception.Message;
        }
    }

    public async Task UpdateLayoutAsync(
        double width,
        double height,
        double renderScaling)
    {
        if (Volatile.Read(ref _disposed) != 0 ||
            _runtime.Session is null ||
            !double.IsFinite(width) ||
            !double.IsFinite(height) ||
            !double.IsFinite(renderScaling) ||
            width <= 0 ||
            height <= 0 ||
            renderScaling <= 0)
        {
            return;
        }

        var viewport = RdpViewportPlanner.Fit(new MobileViewport(
            (int)Math.Round(width * renderScaling),
            (int)Math.Round(height * renderScaling)));
        if (!MobileRdpSession.MatchesOrientation(viewport, _runtime.DesiredOrientation))
        {
            return;
        }

        IsPortrait = viewport.Width < viewport.Height;
        if (viewport == _runtime.Viewport)
        {
            return;
        }

        try
        {
            await _runtime
                .RequestResizeAsync(viewport.Width, viewport.Height, CancellationToken.None)
                .ConfigureAwait(true);
            UpdateResolution(viewport);
        }
        catch (Exception exception)
        {
            ErrorText = exception.Message;
        }
    }

    public void SetMode(int index)
    {
        ModeIndex = index;
    }

    public void ToggleMode()
    {
        ModeIndex = ModeIndex == 0 ? 1 : 0;
    }

    public void ExpandIsland()
    {
        IsIslandExpanded = true;
    }

    public void CollapseIsland()
    {
        IsComboMenuOpen = false;
        IsZoomMenuOpen = false;
        IsKeyRowOpen = false;
        IsKeyboardOpen = false;
        IsIslandExpanded = false;
    }

    public void ToggleComboMenu()
    {
        var next = !IsComboMenuOpen;
        IsComboMenuOpen = next;
        if (next)
        {
            IsIslandExpanded = true;
            IsZoomMenuOpen = false;
            IsKeyRowOpen = false;
            IsKeyboardOpen = false;
        }
    }

    public void CloseComboMenu()
    {
        IsComboMenuOpen = false;
    }

    public void ToggleZoomMenu()
    {
        var next = !IsZoomMenuOpen;
        IsZoomMenuOpen = next;
        if (next)
        {
            IsIslandExpanded = true;
            IsComboMenuOpen = false;
            IsKeyRowOpen = false;
            IsKeyboardOpen = false;
        }
    }

    public void SetZoomScale(double scale)
    {
        if (!double.IsFinite(scale))
        {
            return;
        }

        var clamped = Math.Round(Math.Clamp(scale, MinimumZoomScale, MaximumZoomScale), 2);
        if (Math.Abs(clamped - ZoomScale) >= 0.005)
        {
            ZoomScale = clamped;
        }
    }

    public void ToggleKeyRow()
    {
        var next = !IsKeyRowOpen;
        IsKeyRowOpen = next;
        if (next)
        {
            IsIslandExpanded = true;
            IsComboMenuOpen = false;
            IsZoomMenuOpen = false;
            IsKeyboardOpen = false;
        }
    }

    public void ToggleKeyboard()
    {
        var next = !IsKeyboardOpen;
        IsKeyboardOpen = next;
        if (next)
        {
            IsIslandExpanded = true;
            IsComboMenuOpen = false;
            IsZoomMenuOpen = false;
            IsKeyRowOpen = false;
        }
    }

    public void OpenKeyboard()
    {
        IsIslandExpanded = true;
        IsComboMenuOpen = false;
        IsZoomMenuOpen = false;
        IsKeyRowOpen = false;
        IsKeyboardOpen = true;
    }

    public async Task SendKeyboardTextAsync()
    {
        var text = KeyboardText;
        KeyboardText = string.Empty;
        ArmedModifier = string.Empty;
        await SendUnicodeAsync(text);
    }

    public Task SendUnicodeAsync(string text)
    {
        var sanitized = MobileInputSanitizer.StripNulls(text);
        if (sanitized.Length == 0 || Volatile.Read(ref _disposed) != 0)
        {
            return Task.CompletedTask;
        }

        foreach (var character in sanitized)
        {
            _runtime.QueueInput(RdpInputEvent.Unicode(character, RdpKeyboardFlags.Down));
            _runtime.QueueInput(RdpInputEvent.Unicode(character, RdpKeyboardFlags.Release));
        }

        return Task.CompletedTask;
    }

    public void SendKey(string key)
    {
        if (key is "CTRL" or "ALT" or "WIN")
        {
            ArmedModifier = ArmedModifier == key ? string.Empty : key;
            return;
        }

        if (!TryMapKey(key, out var scanCode, out var extended))
        {
            return;
        }

        var modifier = ArmedModifier;
        ArmedModifier = string.Empty;
        if (modifier.Length != 0 &&
            TryMapModifier(modifier, out var modifierScanCode, out var modifierExtended))
        {
            SendChord(
                (modifierScanCode, modifierExtended),
                (scanCode, extended));
            return;
        }

        var extra = extended ? RdpKeyboardFlags.Extended : RdpKeyboardFlags.None;
        _runtime.QueueInput(RdpInputEvent.Keyboard(
            scanCode,
            RdpKeyboardFlags.Down | extra));
        _runtime.QueueInput(RdpInputEvent.Keyboard(
            scanCode,
            RdpKeyboardFlags.Release | extra));
    }

    private static bool TryMapKey(
        string key,
        out int scanCode,
        out bool extended)
    {
        (scanCode, extended) = key switch
        {
            "ESC" => (0x01, false),
            "TAB" => (0x0F, false),
            "ENTER" => (0x1C, false),
            "BACKSPACE" => (0x0E, false),
            "DELETE" => (0x53, true),
            "UP" => (0x48, true),
            "DOWN" => (0x50, true),
            "LEFT" => (0x4B, true),
            "RIGHT" => (0x4D, true),
            _ => (-1, false),
        };
        return scanCode >= 0;
    }

    private static bool TryMapModifier(
        string modifier,
        out int scanCode,
        out bool extended)
    {
        (scanCode, extended) = modifier switch
        {
            "CTRL" => (0x1D, false),
            "ALT" => (0x38, false),
            "WIN" => (0x5B, true),
            _ => (-1, false),
        };
        return scanCode >= 0;
    }

    public void SendCombo(int index)
    {
        IsComboMenuOpen = false;
        switch (index)
        {
            case 0:
                SendChord(
                    (0x1D, false),
                    (0x38, false),
                    (0x53, true));
                break;
            case 1:
                SendChord(
                    (0x1D, false),
                    (0x01, false));
                break;
            case 2:
                SendChord(
                    (0x38, false),
                    (0x0F, false));
                break;
            case 3:
                SendChord(
                    (0x5B, true),
                    (0x26, false));
                break;
        }
    }

    public void SendMouseNormalized(
        double normalizedX,
        double normalizedY,
        bool rightButton,
        bool down)
    {
        if (Volatile.Read(ref _disposed) != 0 ||
            _runtime.Session?.LatestFrame is not { } frame)
        {
            return;
        }

        var x = Math.Clamp((int)Math.Round(normalizedX * (frame.Width - 1)), 0, frame.Width - 1);
        var y = Math.Clamp((int)Math.Round(normalizedY * (frame.Height - 1)), 0, frame.Height - 1);
        var flags = (rightButton ? RdpMouseFlags.Button2 : RdpMouseFlags.Button1) |
                    (down ? RdpMouseFlags.Down : RdpMouseFlags.None);
        _runtime.QueueInput(RdpInputEvent.Mouse(x, y, flags));
    }

    public void SendMouseMoveNormalized(double normalizedX, double normalizedY)
    {
        if (Volatile.Read(ref _disposed) != 0 ||
            _runtime.Session?.LatestFrame is not { } frame)
        {
            return;
        }

        var x = Math.Clamp((int)Math.Round(normalizedX * (frame.Width - 1)), 0, frame.Width - 1);
        var y = Math.Clamp((int)Math.Round(normalizedY * (frame.Height - 1)), 0, frame.Height - 1);
        _runtime.QueueInput(RdpInputEvent.Mouse(x, y, RdpMouseFlags.Move));
    }

    public void SendScroll(bool up)
    {
        if (Volatile.Read(ref _disposed) != 0 ||
            _runtime.Session?.LatestFrame is not { } frame)
        {
            return;
        }

        var flags = RdpMouseFlags.Wheel | (RdpMouseFlags)120;
        if (!up)
        {
            flags |= RdpMouseFlags.WheelNegative;
        }

        _runtime.QueueInput(RdpInputEvent.Mouse(
            frame.Width / 2,
            frame.Height / 2,
            flags));
    }

    public void RequestClose()
    {
        CloseRequested?.Invoke();
    }

    public void RequestBack()
    {
        BackRequested?.Invoke();
    }

    public async Task PasteClipboardAsync()
    {
        try
        {
            var text = await _platform.GetClipboardTextAsync().ConfigureAwait(true);
            if (!string.IsNullOrEmpty(text))
            {
                await SendUnicodeAsync(text).ConfigureAwait(true);
            }
        }
        catch (Exception exception)
        {
            ErrorText = exception.Message;
        }
    }

    public void PerformHaptic()
    {
        if (_preferences.Current.Haptics)
        {
            _platform.PerformHaptic();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _runtime.Changed -= OnRuntimeChanged;
        if (_attachedSession is { } session)
        {
            session.FrameUpdated -= OnFrame;
        }

        await _runtime.DisposeAsync().ConfigureAwait(false);
        await _platform.SetKeepAwakeAsync(false).ConfigureAwait(false);
    }

    private void AttachSession()
    {
        if (_attachedSession is not null || _runtime.Session is not { } session)
        {
            return;
        }

        _attachedSession = session;
        session.FrameUpdated += OnFrame;
        SessionAttached?.Invoke(session);
    }

    private void OnFrame(RdpFrameInfo frame)
    {
        FrameUpdated?.Invoke(frame);
    }

    private void OnRuntimeChanged()
    {
        Dispatcher.UIThread.Post(() =>
        {
            AttachSession();
            RefreshState();
        });
    }

    private void RefreshState()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        StatusText = _runtime.StatusText;
        DetailText = _runtime.DetailText;
        if (!string.IsNullOrEmpty(_runtime.ErrorText))
        {
            ErrorText = _runtime.ErrorText;
            IsIslandExpanded = true;
        }
        else if (_runtime.Session?.State == RdpSessionState.Connected)
        {
            ErrorText = string.Empty;
        }

        if (_runtime.Session is { } session)
        {
            IsBusy = session.State is RdpSessionState.Created or RdpSessionState.Connecting;
        }

        UpdateResolution(_runtime.Viewport);
        OnPropertyChanged(nameof(IsConnected));
    }

    private void UpdateResolution(MobileViewport viewport)
    {
        ResolutionText = $"{viewport.Width} × {viewport.Height}";
    }

    private void SendChord(params (int ScanCode, bool Extended)[] keys)
    {
        foreach (var (scanCode, extended) in keys)
        {
            var extra = extended ? RdpKeyboardFlags.Extended : RdpKeyboardFlags.None;
            _runtime.QueueInput(RdpInputEvent.Keyboard(
                scanCode,
                RdpKeyboardFlags.Down | extra));
        }

        for (var index = keys.Length - 1; index >= 0; index--)
        {
            var (scanCode, extended) = keys[index];
            var extra = extended ? RdpKeyboardFlags.Extended : RdpKeyboardFlags.None;
            _runtime.QueueInput(RdpInputEvent.Keyboard(
                scanCode,
                RdpKeyboardFlags.Release | extra));
        }
    }
}
