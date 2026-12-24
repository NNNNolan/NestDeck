using NestDeck.Core.Hosts;
using NestDeck.Mobile.Platform;
using NestDeck.Rdp;
using NestDeck.Services.Sessions;

namespace NestDeck.Mobile.Services;

public static class RdpViewportPlanner
{
    public const int MinimumWidth = 200;
    public const int MinimumHeight = 200;
    public const int MaximumWidth = 1920;
    public const int MaximumHeight = 1080;

    public static MobileViewport Fit(MobileViewport pixels)
    {
        var width = pixels.Width;
        var height = pixels.Height;
        if (width <= 0 || height <= 0)
        {
            width = 1280;
            height = 720;
        }

        var scale = Math.Min(
            1d,
            Math.Min((double)MaximumWidth / width, (double)MaximumHeight / height));
        width = Math.Clamp((int)Math.Round(width * scale), MinimumWidth, MaximumWidth);
        height = Math.Clamp((int)Math.Round(height * scale), MinimumHeight, MaximumHeight);
        return new MobileViewport(MakeEven(width), MakeEven(height));
    }

    public static MobileViewport GetLandscape(MobileViewport screen)
    {
        var fitted = Fit(new MobileViewport(
            Math.Max(screen.Width, screen.Height),
            Math.Min(screen.Width, screen.Height)));
        return new MobileViewport(
            Math.Max(fitted.Width, 320),
            Math.Max(fitted.Height, 240));
    }

    public static MobileViewport GetPortrait(MobileViewport screen)
    {
        var landscape = GetLandscape(screen);
        return new MobileViewport(landscape.Height, landscape.Width);
    }

    private static int MakeEven(int value) => Math.Max(MinimumWidth, value & ~1);
}

public static class RdpSessionStarter
{
    public static async ValueTask<T> StartOrderedAsync<T>(
        Func<CancellationToken, ValueTask> requestLandscape,
        Func<CancellationToken, ValueTask<T>> createSession,
        Func<T, MobileViewport, CancellationToken, Task> configureSession,
        Action<T> startSession,
        MobileViewport landscapeViewport,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(requestLandscape);
        ArgumentNullException.ThrowIfNull(createSession);
        ArgumentNullException.ThrowIfNull(configureSession);
        ArgumentNullException.ThrowIfNull(startSession);
        if (landscapeViewport.Width <= landscapeViewport.Height)
        {
            throw new ArgumentException(
                "The initial RDP viewport must be landscape.",
                nameof(landscapeViewport));
        }

        await requestLandscape(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var session = await createSession(cancellationToken).ConfigureAwait(false);
        await configureSession(session, landscapeViewport, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        startSession(session);
        return session;
    }
}

public sealed class MobileRdpLauncher
{
    private readonly RdpSessionFactory _factory;
    private readonly RdpCertificateTrustService _certificateTrust;
    private readonly IMobilePlatform _platform;

    public MobileRdpLauncher(
        RdpSessionFactory factory,
        RdpCertificateTrustService certificateTrust,
        IMobilePlatform platform)
    {
        _factory = factory;
        _certificateTrust = certificateTrust;
        _platform = platform;
    }

    public async ValueTask<RdpSession> ConnectAsync(
        HostProfile host,
        string? quickPassword,
        Action<RdpSession>? attachSession,
        CancellationToken cancellationToken)
    {
        var viewport = RdpViewportPlanner.GetLandscape(_platform.GetDisplayPixels());
        var interaction = new MobileConnectionInteraction(quickPassword);
        RdpSession? created = null;
        try
        {
            return await RdpSessionStarter.StartOrderedAsync(
                    token => _platform.SetOrientationAsync(MobileOrientation.Landscape, token),
                    async token =>
                    {
                        created = await _factory
                            .CreateSessionAsync(host, interaction, token)
                            .ConfigureAwait(false);
                        created.CertificateVerifier = _certificateTrust.CreateVerifier(
                            MobileConnectionInteraction.ApproveCertificateAsync,
                            token);
                        attachSession?.Invoke(created);
                        return created;
                    },
                    (session, size, token) =>
                        session.RequestResizeAsync(size.Width, size.Height, 100, token),
                    static session => session.Start(),
                    viewport,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch
        {
            if (created is not null)
            {
                await created.DisposeAsync().ConfigureAwait(false);
            }

            await _platform
                .SetOrientationAsync(MobileOrientation.Portrait, CancellationToken.None)
                .ConfigureAwait(false);
            throw;
        }
    }
}

public sealed class MobileRdpSession : IMobileSessionRuntime
{
    private readonly MobileRdpLauncher _launcher;
    private readonly IMobilePlatform _platform;
    private RdpSession? _session;
    private MobileOrientation _desiredOrientation = MobileOrientation.Landscape;
    private string _statusText = "等待连接";
    private string _detailText = "RDP";
    private string _errorText = string.Empty;
    private MobileViewport _viewport;
    private int _disposed;

    public MobileRdpSession(
        HostProfile host,
        MobileRdpLauncher launcher,
        IMobilePlatform platform)
    {
        Host = host;
        _launcher = launcher;
        _platform = platform;
        _viewport = RdpViewportPlanner.GetLandscape(platform.GetDisplayPixels());
    }

    public HostProfile Host { get; }

    public string ProtocolLabel => "RDP";

    public string StatusText => Volatile.Read(ref _statusText);

    public string DetailText => Volatile.Read(ref _detailText);

    public string ErrorText => Volatile.Read(ref _errorText);

    public MobileViewport Viewport => _viewport;

    public MobileOrientation DesiredOrientation => _desiredOrientation;

    public RdpSession? Session => _session;

    public event Action? Changed;

    public async Task ConnectAsync(
        string? quickPassword,
        CancellationToken cancellationToken)
    {
        _desiredOrientation = MobileOrientation.Landscape;
        Volatile.Write(ref _errorText, string.Empty);
        SetStatus("正在连接", "横屏");
        try
        {
            var session = await _launcher
                .ConnectAsync(Host, quickPassword, AttachSession, cancellationToken)
                .ConfigureAwait(false);
            _session = session;
        }
        catch (Exception exception)
        {
            var message = FormatError(exception);
            Volatile.Write(ref _errorText, message);
            SetStatus("连接失败", message);
            throw;
        }
    }

    private void AttachSession(RdpSession session)
    {
        _session = session;
        session.StatusChanged += OnSessionStatusChanged;
        session.Faulted += OnSessionFaulted;
    }

    private void OnSessionStatusChanged(RdpSessionStatus status)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (status.State == RdpSessionState.Connected)
        {
            Volatile.Write(ref _errorText, string.Empty);
            SetStatus("已连接", $"{_viewport.Width} × {_viewport.Height}");
            _ = SyncConnectedViewportAsync();
            return;
        }

        if (status.State is RdpSessionState.Failed or RdpSessionState.Disconnected)
        {
            var error = FormatStatusError(status);
            Volatile.Write(ref _errorText, error);
            SetStatus(
                status.State == RdpSessionState.Disconnected ? "已断开" : "连接失败",
                error);
            return;
        }

        if (status.State == RdpSessionState.Cancelled)
        {
            SetStatus("已取消", status.Detail ?? "RDP");
            return;
        }

        SetStatus(
            status.State == RdpSessionState.Connecting ? "正在连接" : "处理中",
            status.Detail ?? "RDP");
    }

    private void OnSessionFaulted(RdpSessionFault fault)
    {
        if (Volatile.Read(ref _disposed) != 0 || fault.IsClipboard)
        {
            return;
        }

        var error = FormatError(fault.Exception);
        Volatile.Write(ref _errorText, error);
        SetStatus("连接失败", error);
    }

    private async Task SyncConnectedViewportAsync()
    {
        var session = _session;
        var viewport = _viewport;
        if (Volatile.Read(ref _disposed) != 0 ||
            session is not { State: RdpSessionState.Connected })
        {
            return;
        }

        if (session.LatestFrame is { } frame &&
            frame.Width == viewport.Width &&
            frame.Height == viewport.Height)
        {
            return;
        }

        try
        {
            await session
                .RequestResizeAsync(viewport.Width, viewport.Height, 100, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            if (Volatile.Read(ref _disposed) == 0 && session.State == RdpSessionState.Connected)
            {
                var error = FormatError(exception);
                Volatile.Write(ref _errorText, error);
                SetStatus("窗口调整失败", error);
            }
        }
    }

    private static string FormatStatusError(RdpSessionStatus status)
    {
        if (status.Failure is { } failure)
        {
            return FormatError(failure);
        }

        if (!string.IsNullOrWhiteSpace(status.Detail))
        {
            return status.Detail;
        }

        return status.State == RdpSessionState.Disconnected ? "远程桌面已断开" : "远程桌面连接失败";
    }

    private static string FormatError(Exception exception)
    {
        return exception switch
        {
            RdpBridgeException { Message: var message } when message.Contains("certificate was rejected", StringComparison.OrdinalIgnoreCase) =>
                "证书已拒绝",
            NestDeck.Core.Connections.HostConnectionException { Error: NestDeck.Core.Connections.HostConnectionError.Authentication } =>
                "身份验证失败",
            NestDeck.Core.Connections.HostConnectionException { Error: NestDeck.Core.Connections.HostConnectionError.Timeout } =>
                "连接超时",
            OperationCanceledException =>
                "连接已取消",
            _ => string.IsNullOrWhiteSpace(exception.Message) ? "远程桌面连接失败" : exception.Message,
        };
    }

    public RdpOperationStatus QueueInput(RdpInputEvent input)
    {
        return Volatile.Read(ref _disposed) == 0 && _session is { } session
            ? session.QueueInput(input)
            : RdpOperationStatus.Disposed;
    }

    public Task RequestResizeAsync(
        int width,
        int height,
        CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _disposed) != 0 ||
            _session is not { State: RdpSessionState.Created or RdpSessionState.Connecting or RdpSessionState.Connected } session)
        {
            return Task.CompletedTask;
        }

        var candidate = new MobileViewport(
            Math.Max(RdpViewportPlanner.MinimumWidth, width & ~1),
            Math.Max(RdpViewportPlanner.MinimumHeight, height & ~1));
        if (!MatchesOrientation(candidate, _desiredOrientation) ||
            candidate == _viewport)
        {
            return Task.CompletedTask;
        }

        _viewport = candidate;
        return session.RequestResizeAsync(_viewport.Width, _viewport.Height, 100, cancellationToken);
    }

    public async Task RotateAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _disposed) != 0 ||
            _session is not { State: RdpSessionState.Created or RdpSessionState.Connecting or RdpSessionState.Connected } session)
        {
            return;
        }

        var next = _viewport.Width >= _viewport.Height
            ? RdpViewportPlanner.GetPortrait(_platform.GetDisplayPixels())
            : RdpViewportPlanner.GetLandscape(_platform.GetDisplayPixels());
        var orientation = next.Width >= next.Height
            ? MobileOrientation.Landscape
            : MobileOrientation.Portrait;
        _desiredOrientation = orientation;
        await _platform
            .SetOrientationAsync(orientation, cancellationToken)
            .ConfigureAwait(false);
        _viewport = next;
        await session
            .RequestResizeAsync(next.Width, next.Height, 100, cancellationToken)
            .ConfigureAwait(false);
        Changed?.Invoke();
    }

    public void SetDesiredOrientation(MobileOrientation orientation)
    {
        if (orientation is MobileOrientation.Landscape or MobileOrientation.Portrait)
        {
            _desiredOrientation = orientation;
        }
    }

    internal static bool MatchesOrientation(
        MobileViewport viewport,
        MobileOrientation orientation) =>
        orientation switch
        {
            MobileOrientation.Landscape => viewport.Width >= viewport.Height,
            MobileOrientation.Portrait => viewport.Width <= viewport.Height,
            _ => true,
        };

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        var session = Interlocked.Exchange(ref _session, null);
        if (session is not null)
        {
            session.StatusChanged -= OnSessionStatusChanged;
            session.Faulted -= OnSessionFaulted;
            await session.DisposeAsync().ConfigureAwait(false);
        }

        await _platform
            .SetOrientationAsync(MobileOrientation.Portrait, CancellationToken.None)
            .ConfigureAwait(false);
        Changed?.Invoke();
    }

    private void SetStatus(string status, string detail)
    {
        Volatile.Write(ref _statusText, status);
        Volatile.Write(ref _detailText, detail);
        Changed?.Invoke();
    }
}
