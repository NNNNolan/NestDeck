using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using NestDeck.Core.Connections;
using NestDeck.Core.Security;
using NestDeck.Protocols.Rdp;

namespace NestDeck.Rdp;

/// <summary>
/// Owns one managed RDP session and adapts it to the application contract.
/// </summary>
public sealed partial class RdpSession : IAsyncDisposable
{
    private static readonly TimeSpan DefaultCertificateVerificationTimeout =
        TimeSpan.FromSeconds(60);

    private readonly object _gate = new();
    private readonly RdpConnectionPlan _plan;
    private readonly IRdpManagedSessionFactory _managedFactory;
    private readonly byte[] _loginSecret;
    private readonly byte[]? _gatewaySecret;
    private readonly TimeSpan _certificateVerificationTimeout;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Channel<RdpInputEvent> _inputQueue;
    private readonly SemaphoreSlim _frameSignal = new(0);
    private readonly TaskCompletionSource<RdpSessionStatus> _completion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private IRdpSession? _managed;
    private (int Width, int Height, int ScalePercent)? _viewport;
    private bool _displayUpdatesVisible = true;
    private RdpCertificateVerifier? _certificateVerifier;
    private CancellationTokenSource? _pendingCertificateCancellation;
    private CancellationTokenSource? _connectCancellation;
    private CancellationTokenSource? _inputCancellation;
    private Task? _startTask;
    private Task? _inputWorker;
    private Task? _frameWorker;
    private Task? _disposeTask;
    private Action<string>? _managedAbort;
    private RdpFrameInfo? _latestFrame;
    private byte[]? _frameBuffer;
    private int _frameWidth;
    private int _frameHeight;
    private ulong _frameGeneration;
    private ulong _frameSerial;
    private RdpSessionStatus? _terminal;
    private RdpSessionState _state = RdpSessionState.Created;
    private RdpCancelReason _cancelReason;
    private int _framePending;
    private int _frameWorkerRunning;
    private Func<bool>? _supportsFileClipboard;
    private bool _started;
    private bool _cancelRequested;
    private bool _closing;
    private bool _disposed;
    private AggregateException? _faultNotificationFailures;

    /// <summary>
    /// Creates an unstarted managed RDP session.
    /// </summary>
    public RdpSession(
        RdpConnectionPlan plan,
        SecretMaterial loginSecret,
        SecretMaterial? gatewaySecret = null)
        : this(
            plan,
            loginSecret,
            gatewaySecret,
            RdpManagedSessionFactory.Instance)
    {
    }

    internal RdpSession(
        RdpConnectionPlan plan,
        SecretMaterial loginSecret,
        SecretMaterial? gatewaySecret,
        IRdpManagedSessionFactory managedFactory,
        TimeSpan? certificateVerificationTimeout = null)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(loginSecret);
        ArgumentNullException.ThrowIfNull(managedFactory);

        var certificateTimeout =
            certificateVerificationTimeout ?? DefaultCertificateVerificationTimeout;
        if (certificateTimeout <= TimeSpan.Zero ||
            certificateTimeout > DefaultCertificateVerificationTimeout)
        {
            throw new ArgumentOutOfRangeException(
                nameof(certificateVerificationTimeout),
                certificateTimeout,
                "The certificate verification timeout must be positive and no greater than 60 seconds.");
        }

        if (plan.Gateway is null && gatewaySecret is not null)
        {
            throw new ArgumentException(
                "A gateway credential cannot be supplied for a direct connection.",
                nameof(gatewaySecret));
        }

        if (plan.Gateway is not null && gatewaySecret is null)
        {
            throw new ArgumentException(
                "The required gateway needs an independent credential.",
                nameof(gatewaySecret));
        }

        _plan = plan;
        _managedFactory = managedFactory;
        _certificateVerificationTimeout = certificateTimeout;
        _loginSecret = loginSecret.CopyBytes();
        try
        {
            RdpTextRules.ValidateSecret(_loginSecret, nameof(loginSecret));
            if (gatewaySecret is not null)
            {
                _gatewaySecret = gatewaySecret.CopyBytes();
                RdpTextRules.ValidateSecret(_gatewaySecret, nameof(gatewaySecret));
                if (_gatewaySecret.Length == 0)
                {
                    throw new ArgumentException(
                        "The required gateway credential cannot be empty.",
                        nameof(gatewaySecret));
                }
            }
        }
        catch
        {
            CryptographicOperations.ZeroMemory(_loginSecret);
            if (_gatewaySecret is not null)
            {
                CryptographicOperations.ZeroMemory(_gatewaySecret);
            }

            throw;
        }

        _inputQueue = Channel.CreateBounded<RdpInputEvent>(
            new BoundedChannelOptions(1024)
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleReader = true,
                SingleWriter = false,
                AllowSynchronousContinuations = false
            });
    }

    /// <summary>
    /// Gets the secret-free connection plan.
    /// </summary>
    public RdpConnectionPlan Plan => _plan;

    /// <summary>
    /// Gets or sets the certificate verifier. It can only change before the session starts.
    /// </summary>
    public RdpCertificateVerifier? CertificateVerifier
    {
        get
        {
            lock (_gate)
            {
                return _certificateVerifier;
            }
        }
        set
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_closing || _disposed, this);
                if (_started)
                {
                    throw new InvalidOperationException(
                        "The RDP certificate verifier cannot change after the session starts.");
                }

                _certificateVerifier = value;
            }
        }
    }

    public RdpSessionState State
    {
        get
        {
            lock (_gate)
            {
                return _state;
            }
        }
    }

    public RdpFrameInfo? LatestFrame
    {
        get
        {
            lock (_gate)
            {
                return _latestFrame;
            }
        }
    }

    internal bool HasFrameBuffer
    {
        get
        {
            lock (_gate)
            {
                return _frameBuffer is not null;
            }
        }
    }

    public async Task SetDisplayUpdatesAsync(
        bool visible,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        IRdpSession? managed;
        lock (_gate)
        {
            if (_closing || _disposed || _terminal is not null)
            {
                return;
            }

            if (_displayUpdatesVisible == visible)
            {
                return;
            }

            _displayUpdatesVisible = visible;
            managed = _managed;
            if (!visible)
            {
                ClearFrameLocked();
            }
        }

        if (managed is not null)
        {
            await managed.SetDisplayUpdatesAsync(visible, cancellationToken)
                .ConfigureAwait(false);
        }

        if (visible)
        {
            RequestFrame();
        }
    }

    public bool IsDisposed
    {
        get
        {
            lock (_gate)
            {
                return _disposed;
            }
        }
    }

    public Task<RdpSessionStatus> Completion => _completion.Task;

    public event Action<RdpSessionStatus>? StatusChanged;

    internal event Action<RdpCertificateDecision>? CertificateDecisionMade;

    public event Action<RdpFrameInfo>? FrameUpdated;

    public event Action<RdpSessionFault>? Faulted;

    public AggregateException? FaultNotificationFailures
    {
        get
        {
            lock (_gate)
            {
                return _faultNotificationFailures;
            }
        }
    }

    /// <summary>
    /// Stores the initial viewport or requests a resize of the connected desktop.
    /// </summary>
    public Task RequestResizeAsync(
        int width,
        int height,
        int scalePercent,
        CancellationToken cancellationToken = default)
    {
        RdpPlanRules.ValidateDesktopSize(width, height);
        if (scalePercent is < 100 or > 500)
        {
            throw new ArgumentOutOfRangeException(nameof(scalePercent));
        }

        cancellationToken.ThrowIfCancellationRequested();
        IRdpSession? managed;
        lock (_gate)
        {
            ThrowIfClosingLocked();
            if (_terminal is not null)
            {
                throw new InvalidOperationException("The session already reached a terminal state.");
            }

            _viewport = (width, height, scalePercent);
            managed = _state == RdpSessionState.Connected ? _managed : null;
        }

        // Before connection, the request supplies the next client-options snapshot.
        return managed is null
            ? Task.CompletedTask
            : managed.RequestResizeAsync(width, height, scalePercent, cancellationToken);
    }

    /// <summary>
    /// Starts the managed connection exactly once and returns before the connection completes.
    /// Progress is reported through <see cref="StatusChanged"/> and <see cref="Completion"/>.
    /// </summary>
    public void Start()
    {
        lock (_gate)
        {
            ThrowIfClosingLocked();
            if (_terminal is not null)
            {
                throw new InvalidOperationException("The session already reached a terminal state.");
            }

            if (_started)
            {
                throw new InvalidOperationException("The session has already been started.");
            }

            _started = true;
            _state = RdpSessionState.Connecting;
            var cancellation =
                CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            _connectCancellation = cancellation;
            _startTask = Task.Run(() => RunStartAsync(cancellation.Token));
        }

        PublishStatus(new RdpSessionStatus
        {
            State = RdpSessionState.Connecting
        });
    }

    /// <summary>
    /// Requests cancellation with an explicit reason.
    /// </summary>
    public void Cancel(RdpCancelReason reason)
    {
        if (reason is not RdpCancelReason.User and
            not RdpCancelReason.Timeout and
            not RdpCancelReason.Shutdown)
        {
            throw new ArgumentOutOfRangeException(nameof(reason), reason, "A cancel reason is required.");
        }

        CancellationTokenSource? certificate;
        CancellationTokenSource? connect;
        CancellationTokenSource? input;
        Action<string>? abort;
        lock (_gate)
        {
            ThrowIfClosingLocked();
            if (!_started)
            {
                throw new InvalidOperationException("The session has not been started.");
            }

            if (_terminal is not null)
            {
                if (_terminal.State == RdpSessionState.Cancelled)
                {
                    return;
                }

                throw new InvalidOperationException("The session already reached a terminal state.");
            }

            if (_cancelRequested)
            {
                return;
            }

            _cancelRequested = true;
            _cancelReason = reason;
            _state = RdpSessionState.Disconnecting;
            certificate = _pendingCertificateCancellation;
            connect = _connectCancellation;
            input = _inputCancellation;
            abort = _managedAbort;
            CancelClipboardLocked(RdpClipboardStatus.Cancelled);
        }

        certificate?.Cancel();
        connect?.Cancel();
        input?.Cancel();
        if (abort is not null)
        {
            try
            {
                abort("The RDP session was cancelled.");
            }
            catch (Exception exception) when (exception is not ObjectDisposedException)
            {
                RaiseFault(exception, "cancel");
            }
        }

        CompleteTerminal(RdpSessionState.Cancelled, reason);
    }

    /// <summary>
    /// Queues one validated input event for ordered delivery by the managed engine.
    /// </summary>
    public RdpOperationStatus QueueInput(RdpInputEvent input)
    {
        lock (_gate)
        {
            var status = GetInputStatusLocked(input);
            if (status is not null)
            {
                return status.Value;
            }
        }

        return _inputQueue.Writer.TryWrite(input)
            ? RdpOperationStatus.Ok
            : RdpOperationStatus.QueueFull;
    }

    /// <summary>
    /// Copies a current frame region into caller-owned BGRA32 storage.
    /// </summary>
    public RdpFrameReadResult CopyFrame(
        Span<byte> destination,
        int destinationStride,
        RdpPixelRect? region = null,
        RdpFrameInfo? expectedFrame = null)
    {
        lock (_gate)
        {
            var state = GetCopyStatusLocked(expectedFrame);
            if (state is not null)
            {
                return new RdpFrameReadResult(state.Value, null);
            }

            var current = _latestFrame!.Value;
            var copyRegion = region ??
                new RdpPixelRect(0, 0, current.Width, current.Height);
            if (!IsRegionInFrame(copyRegion, current))
            {
                return new RdpFrameReadResult(RdpOperationStatus.InvalidArgument, current);
            }

            if (!HasSufficientBuffer(destination.Length, destinationStride, copyRegion))
            {
                return new RdpFrameReadResult(RdpOperationStatus.BufferTooSmall, current);
            }

            var source = _frameBuffer;
            if (source is null || source.Length != current.Stride * current.Height)
            {
                return new RdpFrameReadResult(RdpOperationStatus.NotConnected, current);
            }

            var rowBytes = checked(copyRegion.Width * 4);
            for (var row = 0; row < copyRegion.Height; row++)
            {
                var sourceOffset =
                    checked((copyRegion.Y + row) * current.Stride + copyRegion.X * 4);
                var destinationOffset = checked(row * destinationStride);
                source.AsSpan(sourceOffset, rowBytes)
                    .CopyTo(destination.Slice(destinationOffset, rowBytes));
            }

            return new RdpFrameReadResult(RdpOperationStatus.Ok, current);
        }
    }

    /// <summary>
    /// Stops managed work, releases the engine, and completes with one terminal status.
    /// </summary>
    public ValueTask DisposeAsync()
    {
        Task task;
        lock (_gate)
        {
            if (_disposeTask is null ||
                (!_disposed && _disposeTask.IsCompleted))
            {
                _closing = true;
                _disposeTask = Task.Run(DisposeCoreAsync);
            }

            task = _disposeTask;
        }

        return new ValueTask(task);
    }

    private async Task ConnectAsync(CancellationToken cancellationToken)
    {
        try
        {
            var loginPassword = Encoding.UTF8.GetString(_loginSecret);
            var gatewayPassword = _gatewaySecret is null
                ? null
                : Encoding.UTF8.GetString(_gatewaySecret);
            byte[]? targetPin = null;
            byte[]? gatewayPin = null;
            var approvedPurposes = new HashSet<RdpCertificatePurpose>();
            var drives = ResolveDrives(_plan.DriveSharing);

            try
            {
                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var options = CreateClientOptions(
                        drives,
                        loginPassword,
                        gatewayPassword,
                        targetPin,
                        gatewayPin);
                    RdpManagedConnection connected;
                    try
                    {
                        connected = await _managedFactory
                            .ConnectAsync(options, cancellationToken)
                            .ConfigureAwait(false);
                    }
                    catch (RdpCertificateRejectedException exception)
                    {
                        var purpose = exception.IsGateway
                            ? RdpCertificatePurpose.Gateway
                            : RdpCertificatePurpose.Desktop;
                        if (!approvedPurposes.Add(purpose))
                        {
                            TryRaiseCertificateDecision(RdpCertificateDecision.Reject);
                            throw new RdpBridgeException(
                                RdpBridgeFailureKind.Callback,
                                purpose == RdpCertificatePurpose.Gateway
                                    ? "The RD Gateway certificate was rejected again after its one approved retry."
                                    : "The RDP desktop certificate was rejected again after its one approved retry.",
                                innerException: exception);
                        }

                        var pin = await ApproveCertificateAsync(
                                exception,
                                purpose,
                                cancellationToken)
                            .ConfigureAwait(false);
                        if (purpose == RdpCertificatePurpose.Gateway)
                        {
                            gatewayPin = pin;
                        }
                        else
                        {
                            targetPin = pin;
                        }

                        continue;
                    }

                    await AttachManagedSessionAsync(connected).ConfigureAwait(false);
                    return;
                }
            }
            finally
            {
                ClearSecrets();
                if (targetPin is not null)
                {
                    CryptographicOperations.ZeroMemory(targetPin);
                }

                if (gatewayPin is not null)
                {
                    CryptographicOperations.ZeroMemory(gatewayPin);
                }
            }
        }
        catch
        {
            ClearSecrets();
            throw;
        }
    }

    private async Task RunStartAsync(CancellationToken cancellationToken)
    {
        try
        {
            await ConnectAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (
            _cancelRequested ||
            _lifetime.IsCancellationRequested ||
            cancellationToken.IsCancellationRequested)
        {
            CompleteTerminal(
                RdpSessionState.Cancelled,
                _cancelRequested
                    ? _cancelReason
                    : RdpCancelReason.Shutdown);
        }
        catch (Exception exception)
        {
            Fail(NormalizeStartFailure(exception), "start");
        }
    }

    internal static DriveMapping[] ResolveDrives(RdpDriveSharing? sharing)
    {
        if (sharing is null)
        {
            return [];
        }

        if (OperatingSystem.IsWindows() && sharing.AllWindowsDrives)
        {
            return DriveInfo.GetDrives()
                .Where(drive => drive.IsReady)
                .Select(drive => new DriveMapping(drive.Name[..1], drive.RootDirectory.FullName))
                .ToArray();
        }

        var mappings = new List<DriveMapping>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var folder in sharing.Folders.Distinct(StringComparer.Ordinal))
        {
            if (!Path.IsPathFullyQualified(folder) || !Directory.Exists(folder))
            {
                throw new HostConnectionException(
                    HostConnectionError.Configuration, "An RDP shared folder is unavailable.");
            }

            var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
            // RDPDR device names are limited to eight ASCII characters.
            var name = new string(Path.GetFileName(path)
                .Where(c => char.IsAsciiLetterOrDigit(c) || c == '_').Take(8).ToArray());
            if (name.Length == 0 || !names.Add(name))
            {
                var index = mappings.Count + 1;
                do
                {
                    name = $"Dir{index++}";
                }
                while (!names.Add(name));
            }

            mappings.Add(new DriveMapping(name, path));
        }

        return mappings.ToArray();
    }

    private RdpClientOptions CreateClientOptions(
        IReadOnlyList<DriveMapping> drives,
        string loginPassword,
        string? gatewayPassword,
        byte[]? targetPin,
        byte[]? gatewayPin)
    {
        (int Width, int Height, int ScalePercent)? viewport;
        lock (_gate)
        {
            viewport = _viewport;
        }

        RdpGatewayOptions? gateway = null;
        if (_plan.Gateway is { } planGateway)
        {
            gateway = new RdpGatewayOptions
            {
                Host = planGateway.Host,
                Port = planGateway.Port,
                UseRdpCredentials = false,
                Username = planGateway.Username,
                Password = gatewayPassword ??
                    throw new InvalidOperationException("The gateway credential is unavailable."),
                Domain = planGateway.Domain,
                CertificatePin = gatewayPin?.ToArray()
            };
        }

        return new RdpClientOptions
        {
            Transport = RdpTransportMode.Tcp,
            Host = _plan.Host,
            Port = _plan.Port,
            Username = _plan.Username,
            Password = loginPassword,
            Domain = _plan.Domain,
            Width = viewport?.Width ?? _plan.DesktopWidth,
            Height = viewport?.Height ?? _plan.DesktopHeight,
            DesktopScaleFactor = viewport?.ScalePercent ?? 100,
            ColorDepth = 32,
            CertificateHost = _plan.Host,
            CertificatePin = targetPin?.ToArray(),
            Clipboard = true,
            Drives = drives,
            Gateway = gateway,
            DynamicResolution = true
        };
    }

    private async Task<byte[]> ApproveCertificateAsync(
        RdpCertificateRejectedException rejection,
        RdpCertificatePurpose purpose,
        CancellationToken connectionToken)
    {
        var gateway = purpose == RdpCertificatePurpose.Gateway;
        var host = gateway ? _plan.Gateway!.Host : _plan.Host;
        var port = gateway ? _plan.Gateway!.Port : _plan.Port;
        var header = RdpCertificateInspection.ValidateEndpoint(
            purpose,
            host,
            port,
            _plan);
        var evidence = RdpCertificateInspection.Inspect(rejection.Pem, header.Host);
        var flags = RdpCertificateFlags.Pem |
            (gateway ? RdpCertificateFlags.Gateway | RdpCertificateFlags.Http : 0);
        if (rejection.PinMismatch)
        {
            flags |= RdpCertificateFlags.Changed | RdpCertificateFlags.Mismatch;
        }

        var request = new RdpCertificateRequest(
            rejection.PinMismatch
                ? RdpCertificateKind.Changed
                : RdpCertificateKind.Unknown,
            flags,
            purpose,
            header.Host,
            header.Port,
            evidence,
            previousFingerprint: null);

        RdpCertificateVerifier verifier;
        lock (_gate)
        {
            if (_cancelRequested || _closing || _disposed || _terminal is not null)
            {
                throw new OperationCanceledException(connectionToken);
            }

            verifier = _certificateVerifier ??
                throw new RdpBridgeException(
                    RdpBridgeFailureKind.Callback,
                    "The RDP server certificate requires an explicit verifier.");
        }

        using var verification =
            CancellationTokenSource.CreateLinkedTokenSource(connectionToken);
        lock (_gate)
        {
            if (_cancelRequested || _closing || _disposed || _terminal is not null)
            {
                throw new OperationCanceledException(connectionToken);
            }

            _pendingCertificateCancellation = verification;
        }

        RdpCertificateDecision decision;
        try
        {
            var operation = verifier(request, verification.Token) ??
                throw new RdpBridgeException(
                    RdpBridgeFailureKind.Callback,
                    "The RDP certificate verifier returned no task.");
            decision = await operation
                .WaitAsync(_certificateVerificationTimeout, verification.Token)
                .ConfigureAwait(false);
        }
        catch (TimeoutException exception)
        {
            throw new RdpBridgeException(
                RdpBridgeFailureKind.Callback,
                "The RDP certificate verification timed out.",
                innerException: exception);
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_pendingCertificateCancellation, verification))
                {
                    _pendingCertificateCancellation = null;
                }
            }
        }

        if (decision == RdpCertificateDecision.AcceptOnce)
        {
            var pin = RdpCertificateInspection.GetLeafSha256Pin(rejection.Pem);
            TryRaiseCertificateDecision(decision);
            return pin;
        }

        TryRaiseCertificateDecision(RdpCertificateDecision.Reject);
        if (decision == RdpCertificateDecision.Reject)
        {
            throw new RdpBridgeException(
                RdpBridgeFailureKind.Callback,
                "The RDP server certificate was rejected.");
        }

        throw new RdpBridgeException(
            RdpBridgeFailureKind.Callback,
            "AcceptAndRemember must be persisted by the application trust service before the connection is accepted.");
    }

    private async Task AttachManagedSessionAsync(RdpManagedConnection connected)
    {
        var managed = connected.Session;
        var rejected = false;
        lock (_gate)
        {
            if (_cancelRequested || _closing || _disposed || _terminal is not null)
            {
                rejected = true;
            }
            else
            {
                _managed = managed;
                _managedAbort = connected.Abort;
                _supportsFileClipboard = connected.SupportsFileClipboard;
                _inputCancellation = new CancellationTokenSource();
            }
        }

        if (rejected)
        {
            await managed.DisposeAsync().ConfigureAwait(false);
            throw new OperationCanceledException();
        }

        managed.FrameAvailable += OnFrameAvailable;
        managed.Disconnected += OnManagedDisconnected;
        if (!managed.IsConnected)
        {
            managed.FrameAvailable -= OnFrameAvailable;
            managed.Disconnected -= OnManagedDisconnected;

            var alreadyTerminated = false;
            CancellationTokenSource? failedInputCancellation = null;
            lock (_gate)
            {
                alreadyTerminated =
                    _cancelRequested ||
                    _closing ||
                    _disposed ||
                    _terminal is not null;
                if (ReferenceEquals(_managed, managed))
                {
                    _managed = null;
                    _managedAbort = null;
                    _supportsFileClipboard = null;
                    failedInputCancellation = _inputCancellation;
                    _inputCancellation = null;
                }
            }

            failedInputCancellation?.Dispose();
            await managed.DisposeAsync().ConfigureAwait(false);
            if (alreadyTerminated)
            {
                return;
            }

            Fail(
                new HostConnectionException(
                    HostConnectionError.Network,
                    "The managed RDP session disconnected before it was attached."),
                "start");
            return;
        }

        lock (_gate)
        {
            if (_cancelRequested || _closing || _disposed || _terminal is not null)
            {
                rejected = true;
            }
            else
            {
                _state = RdpSessionState.Connected;
            }
        }

        if (rejected)
        {
            managed.FrameAvailable -= OnFrameAvailable;
            managed.Disconnected -= OnManagedDisconnected;
            return;
        }

        bool displayUpdatesVisible;
        lock (_gate)
        {
            displayUpdatesVisible = _displayUpdatesVisible;
        }

        if (!displayUpdatesVisible)
        {
            await managed.SetDisplayUpdatesAsync(false, _lifetime.Token)
                .ConfigureAwait(false);
        }

        AttachClipboard(managed);
        var inputCancellation = _inputCancellation ??
            throw new InvalidOperationException("The RDP input worker was not initialized.");
        _inputWorker = Task.Run(
            () => RunInputWorkerAsync(managed, inputCancellation.Token));
        RequestFrame();
        PublishStatus(new RdpSessionStatus
        {
            State = RdpSessionState.Connected
        });
    }

    private void OnFrameAvailable()
    {
        lock (_gate)
        {
            if (!_displayUpdatesVisible)
            {
                return;
            }
        }

        RequestFrame();
    }

    private void RequestFrame()
    {
        lock (_gate)
        {
            if (_closing || _disposed || _terminal is not null ||
                _managed is null || !_displayUpdatesVisible)
            {
                return;
            }
        }

        if (Interlocked.Exchange(ref _framePending, 1) == 0)
        {
            _frameSignal.Release();
        }

        StartFrameWorker();
    }

    private void StartFrameWorker()
    {
        if (Interlocked.CompareExchange(ref _frameWorkerRunning, 1, 0) != 0)
        {
            return;
        }

        _frameWorker = Task.Run(RunFrameWorkerAsync);
    }

    private async Task RunFrameWorkerAsync()
    {
        try
        {
            while (!_lifetime.IsCancellationRequested)
            {
                await _frameSignal.WaitAsync(_lifetime.Token).ConfigureAwait(false);
                do
                {
                    Interlocked.Exchange(ref _framePending, 0);
                    if (!ProcessFrame())
                    {
                        return;
                    }
                }
                while (Volatile.Read(ref _framePending) != 0 &&
                       !_lifetime.IsCancellationRequested);
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            FailManaged(exception, "frame callback");
        }
        finally
        {
            Volatile.Write(ref _frameWorkerRunning, 0);
            if (Volatile.Read(ref _framePending) != 0 &&
                !_lifetime.IsCancellationRequested)
            {
                RequestFrame();
            }
        }
    }

    private bool ProcessFrame()
    {
        RdpFrameInfo frame;
        var retry = false;
        lock (_gate)
        {
            if (_closing || _disposed || _terminal is not null ||
                !_displayUpdatesVisible)
            {
                return false;
            }

            var managed = _managed ??
                throw new InvalidOperationException("The managed RDP session is unavailable.");
            var probe = managed.CopyFrame([], 0, 0, 0);
            var width = probe.Width;
            var height = probe.Height;
            ValidateFrameSize(width, height);

            var full = _frameBuffer is null ||
                _frameWidth != width ||
                _frameHeight != height;
            var buffer = full
                ? new byte[checked(width * height * 4)]
                : _frameBuffer;
            var copy = managed.CopyFrame(
                buffer,
                checked(width * 4),
                width,
                height,
                full);
            if (copy.SizeChanged)
            {
                retry = true;
                frame = default;
            }
            else
            {
                if (full)
                {
                    _frameBuffer = buffer;
                    _frameWidth = width;
                    _frameHeight = height;
                    _frameGeneration++;
                }

                _frameSerial++;
                RdpPixelRect? dirty = null;
                if (!full && !copy.Changed.IsEmpty)
                {
                    dirty = new RdpPixelRect(
                        copy.Changed.X,
                        copy.Changed.Y,
                        copy.Changed.Width,
                        copy.Changed.Height);
                }

                frame = new RdpFrameInfo(
                    width,
                    height,
                    checked(width * 4),
                    _frameGeneration,
                    _frameSerial,
                    dirty);
                _latestFrame = frame;
            }
        }

        if (retry)
        {
            RequestFrame();
            return true;
        }

        var failure = DispatchFrame(FrameUpdated, frame);
        if (failure is not null)
        {
            RaiseFault(failure, "frame subscriber");
        }

        return true;
    }

    private async Task RunInputWorkerAsync(
        IRdpSession managed,
        CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var input in _inputQueue.Reader
                               .ReadAllAsync(cancellationToken)
                               .ConfigureAwait(false))
            {
                try
                {
                    await DeliverInputAsync(managed, input, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception exception)
                {
                    FailManaged(exception, "input");
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private async Task DeliverInputAsync(
        IRdpSession managed,
        RdpInputEvent input,
        CancellationToken cancellationToken)
    {
        switch (input.Type)
        {
            case RdpInputType.Keyboard:
            {
                var flags = (RdpKeyboardFlags)input.Flags;
                var code = (uint)input.Code;
                if (flags.HasFlag(RdpKeyboardFlags.Extended))
                {
                    code |= 0x100;
                }

                if (flags.HasFlag(RdpKeyboardFlags.Extended1))
                {
                    code |= 0x200;
                }

                var down = !flags.HasFlag(RdpKeyboardFlags.Release);
                await managed.KeyAsync(code, down, cancellationToken).ConfigureAwait(false);
                return;
            }
            case RdpInputType.Unicode:
            {
                var down = !((RdpKeyboardFlags)input.Flags)
                    .HasFlag(RdpKeyboardFlags.Release);
                await managed.UnicodeKeyAsync(
                        (ushort)input.Code,
                        down,
                        cancellationToken)
                    .ConfigureAwait(false);
                return;
            }
            case RdpInputType.Mouse:
                await managed.MouseAsync(
                        input.Flags,
                        (uint)input.X,
                        (uint)input.Y,
                        cancellationToken)
                    .ConfigureAwait(false);
                return;
            case RdpInputType.ExtendedMouse:
                await managed.ExtendedMouseAsync(
                        input.Flags,
                        (uint)input.X,
                        (uint)input.Y,
                        cancellationToken)
                    .ConfigureAwait(false);
                return;
            case RdpInputType.FocusIn:
            case RdpInputType.Synchronize:
                await managed.SynchronizeAsync(
                        input.Flags,
                        cancellationToken)
                    .ConfigureAwait(false);
                return;
            default:
                throw new NotSupportedException(
                    $"Managed RDP input does not support {input.Type}.");
        }
    }

    private void OnManagedDisconnected(Exception? cause)
    {
        lock (_gate)
        {
            if (_closing || _disposed || _terminal is not null)
            {
                return;
            }
        }

        _inputCancellation?.Cancel();
        _ = ObserveClipboardStopAsync();
        if (_cancelRequested)
        {
            CompleteTerminal(RdpSessionState.Cancelled, _cancelReason);
            return;
        }

        // MS-RDPBCGR DISCONNECTED_BY_USER and LOGOFF_BY_USER are normal session endings.
        if (cause is RdpDisconnectException { ErrorInfo: 0x0B or 0x0C })
        {
            CompleteTerminal(RdpSessionState.Disconnected, RdpCancelReason.User);
            return;
        }

        var state = cause is null or RdpDisconnectException
            ? RdpSessionState.Disconnected
            : RdpSessionState.Failed;
        CompleteTerminal(state, RdpCancelReason.None, cause);
    }

    private async Task ObserveClipboardStopAsync()
    {
        try
        {
            await StopClipboardAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            RaiseClipboardFault(exception, "clipboard shutdown");
        }
    }

    private async Task DisposeCoreAsync()
    {
        List<Exception>? failures = null;
        CancellationTokenSource? certificate;
        CancellationTokenSource? connect;
        CancellationTokenSource? input;
        Task? startTask;
        IRdpSession? managed;
        lock (_gate)
        {
            certificate = _pendingCertificateCancellation;
            connect = _connectCancellation;
            input = _inputCancellation;
            startTask = _startTask;
            CancelClipboardLocked(RdpClipboardStatus.Cancelled);
        }

        certificate?.Cancel();
        connect?.Cancel();
        input?.Cancel();
        _lifetime.Cancel();
        _inputQueue.Writer.TryComplete();
        _frameSignal.Release();

        if (startTask is not null)
        {
            try
            {
                await startTask.ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                RecordFailure(ref failures, exception);
            }
        }

        try
        {
            await StopClipboardAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            RecordFailure(ref failures, exception);
        }

        if (_frameWorker is { } frameWorker)
        {
            try
            {
                await frameWorker.ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                RecordFailure(ref failures, exception);
            }
        }

        if (_inputWorker is { } inputWorker)
        {
            try
            {
                await inputWorker.ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                RecordFailure(ref failures, exception);
            }
        }

        // Startup can release a rejected session itself. Take ownership only after it finishes.
        lock (_gate)
        {
            managed = _managed;
            _managed = null;
            _managedAbort = null;
            _supportsFileClipboard = null;
        }

        if (managed is not null)
        {
            try
            {
                managed.FrameAvailable -= OnFrameAvailable;
                managed.Disconnected -= OnManagedDisconnected;
                await managed.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                RecordFailure(ref failures, exception);
            }
        }

        RdpSessionStatus? terminal = null;
        lock (_gate)
        {
            _disposed = true;
            if (_terminal is null)
            {
                terminal = new RdpSessionStatus
                {
                    State = RdpSessionState.Cancelled,
                    CancelReason = _cancelReason == RdpCancelReason.None
                        ? RdpCancelReason.Shutdown
                        : _cancelReason
                };
                _terminal = terminal;
                _state = terminal.State;
                _completion.TrySetResult(terminal);
            }

            ClearFrameLocked();
        }

        ClearSecrets();
        certificate?.Dispose();
        connect?.Dispose();
        input?.Dispose();
        _lifetime.Dispose();

        if (terminal is not null)
        {
            var failure = DispatchStatus(terminal);
            if (failure is not null)
            {
                RaiseFault(failure, "status callback");
            }
        }

        ThrowCleanupFailures(failures);
    }

    private RdpOperationStatus? GetInputStatusLocked(RdpInputEvent input)
    {
        if (_closing || _disposed)
        {
            return RdpOperationStatus.Disposed;
        }

        if (_cancelRequested)
        {
            return RdpOperationStatus.Cancelled;
        }

        if (!_started)
        {
            return RdpOperationStatus.NotStarted;
        }

        if (_terminal is not null)
        {
            return _terminal.State == RdpSessionState.Cancelled
                ? RdpOperationStatus.Cancelled
                : RdpOperationStatus.NotConnected;
        }

        if (_state != RdpSessionState.Connected)
        {
            return RdpOperationStatus.NotConnected;
        }

        if (!Enum.IsDefined(input.Type))
        {
            return RdpOperationStatus.InvalidArgument;
        }

        if (input.Type is not RdpInputType.Mouse)
        {
            return null;
        }

        if (_latestFrame is not { } frame)
        {
            return RdpOperationStatus.NotConnected;
        }

        return input.X < frame.Width && input.Y < frame.Height
            ? null
            : RdpOperationStatus.InvalidArgument;
    }

    private RdpOperationStatus? GetCopyStatusLocked(RdpFrameInfo? expectedFrame)
    {
        if (_closing || _disposed)
        {
            return RdpOperationStatus.Disposed;
        }

        if (_cancelRequested)
        {
            return RdpOperationStatus.Cancelled;
        }

        if (!_started)
        {
            return RdpOperationStatus.NotStarted;
        }

        if (_terminal is not null || _latestFrame is null)
        {
            return _terminal?.State == RdpSessionState.Cancelled
                ? RdpOperationStatus.Cancelled
                : RdpOperationStatus.NotConnected;
        }

        if (expectedFrame is { } expected &&
            (expected.Generation != _latestFrame.Value.Generation ||
             expected.Serial != _latestFrame.Value.Serial))
        {
            return RdpOperationStatus.StaleFrame;
        }

        return null;
    }

    private void ClearFrameLocked()
    {
        if (_frameBuffer is not null)
        {
            CryptographicOperations.ZeroMemory(_frameBuffer);
            _frameBuffer = null;
        }

        _latestFrame = null;
    }

    private void CompleteTerminal(
        RdpSessionState state,
        RdpCancelReason reason,
        Exception? failure = null)
    {
        RdpSessionStatus? terminal = null;
        lock (_gate)
        {
            if (_terminal is null)
            {
                terminal = new RdpSessionStatus
                {
                    State = state,
                    CancelReason = reason,
                    Failure = failure,
                    ErrorName = MapErrorName(failure),
                    ErrorCategory = MapErrorCategory(failure),
                    Detail = failure?.Message
                };
                _terminal = terminal;
                _state = state;
                ClearFrameLocked();
                _completion.TrySetResult(terminal);
            }
        }

        if (terminal is not null)
        {
            var statusFailure = DispatchStatus(terminal);
            if (statusFailure is not null)
            {
                RaiseFault(statusFailure, "status callback");
            }
        }
    }

    private void Fail(Exception exception, string context)
    {
        if (exception is OperationCanceledException &&
            (_cancelRequested || _lifetime.IsCancellationRequested))
        {
            CompleteTerminal(
                RdpSessionState.Cancelled,
                _cancelRequested ? _cancelReason : RdpCancelReason.Shutdown);
            return;
        }

        CompleteTerminal(
            RdpSessionState.Failed,
            RdpCancelReason.None,
            exception);
        RaiseFault(exception, context);
    }

    private void FailManaged(Exception exception, string context)
    {
        Fail(exception, context);
        Action<string>? abort;
        lock (_gate)
        {
            abort = _managedAbort;
        }

        if (abort is null)
        {
            return;
        }

        try
        {
            abort(exception.Message);
        }
        catch (Exception abortFailure) when (abortFailure is not ObjectDisposedException)
        {
            RaiseFault(abortFailure, "managed abort");
        }
    }

    private void PublishStatus(RdpSessionStatus status)
    {
        lock (_gate)
        {
            if (_closing || _disposed || _terminal is not null)
            {
                return;
            }

            if (_state != status.State)
            {
                return;
            }
        }

        var failure = DispatchStatus(status);
        if (failure is not null)
        {
            RaiseFault(failure, "status callback");
        }
    }

    private Exception? DispatchStatus(RdpSessionStatus status)
    {
        Exception? failure = null;
        var handlers = StatusChanged;
        if (handlers is null)
        {
            return null;
        }

        foreach (var handler in Delegate.EnumerateInvocationList<Action<RdpSessionStatus>>(handlers))
        {
            try
            {
                handler(status);
            }
            catch (Exception exception)
            {
                failure ??= exception;
            }
        }

        return failure;
    }

    internal static Exception? DispatchFrame(
        Action<RdpFrameInfo>? handlers,
        RdpFrameInfo frame)
    {
        Exception? failure = null;
        if (handlers is null)
        {
            return null;
        }

        foreach (var handler in Delegate.EnumerateInvocationList<Action<RdpFrameInfo>>(handlers))
        {
            try
            {
                handler(frame);
            }
            catch (Exception exception)
            {
                failure ??= exception;
            }
        }

        return failure;
    }

    private void RaiseFault(Exception exception, string context, bool isClipboard = false)
    {
        var handlers = Faulted;
        if (handlers is null)
        {
            return;
        }

        var fault = new RdpSessionFault(exception, context) { IsClipboard = isClipboard };
        List<Exception>? notificationFailures = null;
        foreach (var handler in Delegate.EnumerateInvocationList<Action<RdpSessionFault>>(handlers))
        {
            try
            {
                handler(fault);
            }
            catch (Exception notificationFailure)
            {
                (notificationFailures ??= []).Add(notificationFailure);
            }
        }

        if (notificationFailures is null)
        {
            return;
        }

        lock (_gate)
        {
            var failures = _faultNotificationFailures is null
                ? new List<Exception>()
                : new List<Exception>(_faultNotificationFailures.InnerExceptions);
            failures.AddRange(notificationFailures);
            _faultNotificationFailures = new AggregateException(failures);
        }
    }

    private void TryRaiseCertificateDecision(RdpCertificateDecision decision)
    {
        try
        {
            CertificateDecisionMade?.Invoke(decision);
        }
        catch (Exception)
        {
            Trace.TraceError("EventLog.RdpCertificateCaptureFailure");
        }
    }

    private void ClearSecrets()
    {
        CryptographicOperations.ZeroMemory(_loginSecret);
        if (_gatewaySecret is not null)
        {
            CryptographicOperations.ZeroMemory(_gatewaySecret);
        }
    }

    private static Exception NormalizeStartFailure(Exception exception)
    {
        return exception switch
        {
            RdpBridgeException or HostConnectionException or OperationCanceledException =>
                exception,
            RdpAuthenticationException authentication =>
                new HostConnectionException(
                    HostConnectionError.Authentication,
                    authentication.Message,
                    authentication),
            RdpNlaRefusedException nla =>
                new HostConnectionException(
                    nla.ServerRequiresNla
                        ? HostConnectionError.Protocol
                        : HostConnectionError.Authentication,
                    nla.Message,
                    nla),
            RdpConnectionException connection =>
                new HostConnectionException(
                    MapConnectStage(connection.Stage),
                    connection.Message,
                    connection),
            RdpProtocolException or RdpNlaUnavailableException or
                RdpServerRedirectionException =>
                new HostConnectionException(
                    HostConnectionError.Protocol,
                    exception.Message,
                    exception),
            RdpConnectionLostException =>
                new HostConnectionException(
                    HostConnectionError.Network,
                    exception.Message,
                    exception),
            TimeoutException =>
                new HostConnectionException(
                    HostConnectionError.Timeout,
                    exception.Message,
                    exception),
            IOException =>
                new HostConnectionException(
                    HostConnectionError.Network,
                    exception.Message,
                    exception),
            ArgumentException =>
                new HostConnectionException(
                    HostConnectionError.Configuration,
                    exception.Message,
                    exception),
            _ => new RdpBridgeException(
                RdpBridgeFailureKind.Start,
                "The managed RDP session could not be started.",
                innerException: exception)
        };
    }

    private static HostConnectionError MapConnectStage(RdpConnectStage stage) => stage switch
    {
        RdpConnectStage.Tcp => HostConnectionError.Network,
        RdpConnectStage.Nla => HostConnectionError.Authentication,
        _ => HostConnectionError.Protocol
    };

    private static string? MapErrorName(Exception? failure)
    {
        var source = failure is HostConnectionException
            {
                InnerException: { } inner
            }
            ? inner
            : failure;
        return source switch
        {
            RdpAuthenticationException => nameof(RdpAuthenticationException),
            RdpNlaRefusedException => nameof(RdpNlaRefusedException),
            RdpConnectionException connection =>
                $"{nameof(RdpConnectionException)}.{connection.Stage}",
            RdpProtocolException => nameof(RdpProtocolException),
            RdpNlaUnavailableException => nameof(RdpNlaUnavailableException),
            RdpServerRedirectionException => nameof(RdpServerRedirectionException),
            RdpConnectionLostException => nameof(RdpConnectionLostException),
            TimeoutException => nameof(TimeoutException),
            HostConnectionException host => host.Error.ToString(),
            null => null,
            _ => source.GetType().Name
        };
    }

    private static string? MapErrorCategory(Exception? failure) => failure switch
    {
        HostConnectionException host => host.Error.ToString(),
        RdpAuthenticationException or RdpNlaRefusedException =>
            HostConnectionError.Authentication.ToString(),
        RdpConnectionException connection =>
            MapConnectStage(connection.Stage).ToString(),
        RdpProtocolException or RdpNlaUnavailableException or
            RdpServerRedirectionException =>
            HostConnectionError.Protocol.ToString(),
        RdpConnectionLostException or IOException =>
            HostConnectionError.Network.ToString(),
        TimeoutException => HostConnectionError.Timeout.ToString(),
        ArgumentException => HostConnectionError.Configuration.ToString(),
        _ => null
    };

    private static void ValidateFrameSize(int width, int height)
    {
        if (width is < 1 or > 8192 ||
            height is < 1 or > 8192 ||
            (long)width * height * 4 > int.MaxValue)
        {
            throw new RdpBridgeException(
                RdpBridgeFailureKind.Callback,
                "The managed RDP frame size is invalid.");
        }
    }

    private static bool HasSufficientBuffer(int length, int stride, RdpPixelRect region)
    {
        var rowBytes = (ulong)region.Width * 4;
        if (stride <= 0 || (ulong)stride < rowBytes)
        {
            return false;
        }

        var required = ((ulong)region.Height - 1) * (ulong)stride + rowBytes;
        return required <= (ulong)length;
    }

    private static bool IsRegionInFrame(RdpPixelRect region, RdpFrameInfo frame)
    {
        return region.IsValid &&
            (ulong)region.X + (ulong)region.Width <= (ulong)frame.Width &&
            (ulong)region.Y + (ulong)region.Height <= (ulong)frame.Height;
    }

    private void ThrowIfClosingLocked()
    {
        ObjectDisposedException.ThrowIf(_closing || _disposed, this);
    }

    private static void RecordFailure(
        ref List<Exception>? failures,
        Exception exception)
    {
        (failures ??= []).Add(exception);
    }

    private static void ThrowCleanupFailures(List<Exception>? failures)
    {
        if (failures is null)
        {
            return;
        }

        if (failures.Count == 1)
        {
            ExceptionDispatchInfo.Capture(failures[0]).Throw();
        }

        throw new AggregateException(failures);
    }
}
