using System.Diagnostics;
using System.Security.Cryptography;
using Remote.Core.Security;
using Remote.Rdp.Native;

namespace Remote.Rdp;

/// <summary>
/// Owns one native RDP session and all managed callback and library lifetimes.
/// </summary>
public sealed partial class RdpSession : IAsyncDisposable
{
    private static readonly TimeSpan DefaultCertificateVerificationTimeout =
        TimeSpan.FromSeconds(60);

    private readonly object _gate = new();
    private readonly RdpConnectionPlan _plan;
    private readonly IRdpNativeBridge _bridge;
    private readonly IRdpNativeSession _native;
    private readonly bool _ownsBridge;
    private readonly TimeSpan _certificateVerificationTimeout;
    private readonly TaskCompletionSource<RdpSessionStatus> _completion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _nativeCallsDrained =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private RdpFrameInfo? _latestFrame;
    private RdpSessionStatus? _terminal;
    private Task? _disposeTask;
    private RdpCertificateVerifier? _certificateVerifier;
    private CertificateWaiter? _pendingCertificate;
    private RdpSessionState _state = RdpSessionState.Created;
    private RdpCancelReason _cancelReason;
    private bool _started;
    private bool _nativeStartCompleted;
    private bool _cancelRequested;
    private bool _closing;
    private bool _disposed;
    private int _inFlightNativeCalls;
    private AggregateException? _faultNotificationFailures;

    /// <summary>
    /// Creates a session and performs native loading, preflight, and secret transfer synchronously.
    /// </summary>
    public RdpSession(
        RdpConnectionPlan plan,
        SecretMaterial loginSecret,
        SecretMaterial? gatewaySecret = null,
        string? nativeLibraryPath = null)
        : this(
            plan,
            loginSecret,
            gatewaySecret,
            nativeLibraryPath,
            static path => NativeRdpBridge.Load(path),
            preflightBridge: true,
            ownsBridge: true)
    {
    }

    internal RdpSession(
        RdpConnectionPlan plan,
        SecretMaterial loginSecret,
        SecretMaterial? gatewaySecret,
        string? nativeLibraryPath,
        Func<string?, IRdpNativeBridge> bridgeFactory)
        : this(
            plan,
            loginSecret,
            gatewaySecret,
            nativeLibraryPath,
            bridgeFactory,
            preflightBridge: true,
            ownsBridge: true)
    {
    }

    internal RdpSession(
        RdpConnectionPlan plan,
        SecretMaterial loginSecret,
        SecretMaterial? gatewaySecret,
        string? nativeLibraryPath,
        Func<string?, IRdpNativeBridge> bridgeFactory,
        bool preflightBridge,
        bool ownsBridge,
        TimeSpan? certificateVerificationTimeout = null)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(loginSecret);
        ArgumentNullException.ThrowIfNull(bridgeFactory);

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
        _ownsBridge = ownsBridge;
        _certificateVerificationTimeout = certificateTimeout;
        var bridge = bridgeFactory(nativeLibraryPath);
        try
        {
            if (preflightBridge)
            {
                bridge.Preflight();
            }

            byte[]? loginBytes = null;
            byte[]? gatewayBytes = null;
            IRdpNativeSession? native = null;
            try
            {
                loginBytes = loginSecret.CopyBytes();
                RdpTextRules.ValidateSecret(loginBytes, nameof(loginSecret));

                if (gatewaySecret is not null)
                {
                    gatewayBytes = gatewaySecret.CopyBytes();
                    RdpTextRules.ValidateSecret(gatewayBytes, nameof(gatewaySecret));
                    if (gatewayBytes.Length == 0)
                    {
                        throw new ArgumentException(
                            "The required gateway credential cannot be empty.",
                            nameof(gatewaySecret));
                    }
                }

                var gateway = plan.Gateway is null
                    ? null
                    : new RdpNativeGateway(
                        plan.Gateway.Host,
                        (ushort)plan.Gateway.Port,
                        plan.Gateway.Username,
                        plan.Gateway.Domain,
                        new ReadOnlyMemory<byte>(gatewayBytes));
                var request = new RdpNativeCreateRequest(
                    plan.Host,
                    (ushort)plan.Port,
                    plan.Username,
                    plan.Domain,
                    new ReadOnlyMemory<byte>(loginBytes),
                    (uint)plan.DesktopWidth,
                    (uint)plan.DesktopHeight,
                    gateway);
                var callbacks = new RdpNativeCallbacks(
                    HandleStatus,
                    HandleFrame,
                    HandleCertificate,
                    HandleCallbackFault)
                {
                    Clipboard = new RdpNativeClipboardCallbacks(
                        HandleClipboardState,
                        HandleClipboardPublication,
                        HandleClipboardText,
                        HandleClipboardFiles,
                        HandleClipboardLocalFileRequest,
                        HandleClipboardRemoteFileContents,
                        HandleCallbackFault)
                };
                native = bridge.Create(request, callbacks);
            }
            finally
            {
                if (loginBytes is not null)
                {
                    CryptographicOperations.ZeroMemory(loginBytes);
                }

                if (gatewayBytes is not null)
                {
                    CryptographicOperations.ZeroMemory(gatewayBytes);
                }
            }

            _bridge = bridge;
            _native = native;
        }
        catch
        {
            if (_ownsBridge)
            {
                bridge.Dispose();
            }

            throw;
        }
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

    /// <summary>
    /// Gets the current session state.
    /// </summary>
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

    /// <summary>
    /// Gets the latest copied frame metadata.
    /// </summary>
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

    /// <summary>
    /// Gets whether a successful native free completed.
    /// </summary>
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

    /// <summary>
    /// Completes once with the first terminal native status or a managed failure.
    /// </summary>
    public Task<RdpSessionStatus> Completion => _completion.Task;

    /// <summary>
    /// Raised for connected and terminal native status notifications.
    /// </summary>
    public event Action<RdpSessionStatus>? StatusChanged;

    internal event Action<RdpCertificateDecision>? CertificateDecisionMade;

    /// <summary>
    /// Raised after a newer frame metadata snapshot is copied.
    /// </summary>
    public event Action<RdpFrameInfo>? FrameUpdated;

    /// <summary>
    /// Raised when managed callback or native callback plumbing fails.
    /// </summary>
    public event Action<RdpSessionFault>? Faulted;

    /// <summary>
    /// Gets exceptions thrown by <see cref="Faulted"/> subscribers.
    /// </summary>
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
    /// Starts the native session exactly once.
    /// </summary>
    public void Start()
    {
        IRdpNativeSession native;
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
            native = EnterNativeCallLocked();
        }

        try
        {
            var status = native.Start();
            if (status != RdpNativeStatus.Ok)
            {
                throw new RdpBridgeException(
                    RdpBridgeFailureKind.Start,
                    "The native RDP session could not be started.",
                    (int)status);
            }
        }
        catch (RdpBridgeException exception) when (
            exception.Kind == RdpBridgeFailureKind.Start)
        {
            Fail(exception, "start");
            throw;
        }
        catch (Exception exception)
        {
            var failure = new RdpBridgeException(
                RdpBridgeFailureKind.Start,
                "The native RDP session could not be started.",
                innerException: exception);
            Fail(failure, "start");
            throw failure;
        }
        finally
        {
            lock (_gate)
            {
                _nativeStartCompleted = true;
            }

            ExitNativeCall();
        }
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

        IRdpNativeSession native;
        CertificateWaiter? pending;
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

            if (!_nativeStartCompleted && !RdpCallbackContext.IsActive)
            {
                throw new InvalidOperationException("The native start call is still pending.");
            }

            if (_cancelRequested)
            {
                return;
            }

            _cancelRequested = true;
            _cancelReason = reason;
            _state = RdpSessionState.Disconnecting;
            InvalidateClipboardLocked(RdpClipboardStatus.Cancelled);
            pending = _pendingCertificate;
            native = EnterNativeCallLocked();
        }

        CancelCertificateWaiter(pending, "certificate cancellation");
        try
        {
            var status = native.Cancel(reason);
            if (status != RdpNativeStatus.Ok)
            {
                throw new RdpBridgeException(
                    RdpBridgeFailureKind.Cancel,
                    "The native RDP session could not be cancelled.",
                    (int)status);
            }
        }
        catch (RdpBridgeException exception) when (
            exception.Kind == RdpBridgeFailureKind.Cancel)
        {
            RaiseFault(exception, "cancel");
            throw;
        }
        catch (Exception exception)
        {
            var failure = new RdpBridgeException(
                RdpBridgeFailureKind.Cancel,
                "The native RDP session could not be cancelled.",
                innerException: exception);
            RaiseFault(failure, "cancel");
            throw failure;
        }
        finally
        {
            ExitNativeCall();
        }
    }

    /// <summary>
    /// Queues one validated input event. The native bridge performs the final frame-bound check.
    /// </summary>
    public RdpOperationStatus QueueInput(RdpInputEvent input)
    {
        IRdpNativeSession native;
        lock (_gate)
        {
            var state = GetInputStatusLocked(input);
            if (state is not null)
            {
                return state.Value;
            }

            native = EnterNativeCallLocked();
        }

        try
        {
            return native.QueueInput(
                    new RdpNativeInputEvent(
                        input.Type,
                        input.Flags,
                        input.Code,
                        input.X,
                        input.Y))
                .ToOperationStatus();
        }
        catch (Exception exception)
        {
            Fail(exception, "input");
            return RdpOperationStatus.NativeFailure;
        }
        finally
        {
            ExitNativeCall();
        }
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
        IRdpNativeSession native;
        RdpFrameInfo current;
        RdpPixelRect copyRegion;
        lock (_gate)
        {
            var state = GetCopyStatusLocked(expectedFrame);
            if (state is not null)
            {
                return new RdpFrameReadResult(state.Value, null);
            }

            current = _latestFrame!.Value;
            copyRegion = region ?? new RdpPixelRect(0, 0, current.Width, current.Height);
            var regionInFrame = IsRegionInFrame(copyRegion, current);
            if (!regionInFrame ||
                !HasSufficientBuffer(destination.Length, destinationStride, copyRegion))
            {
                return new RdpFrameReadResult(
                    regionInFrame
                        ? RdpOperationStatus.BufferTooSmall
                        : RdpOperationStatus.InvalidArgument,
                    current);
            }

            native = EnterNativeCallLocked();
        }

        try
        {
            var status = native.CopyFrame(
                new RdpNativeRect(copyRegion.X, copyRegion.Y, copyRegion.Width, copyRegion.Height),
                destination,
                destinationStride);
            var after = GetLatestFrame();
            if (after is null ||
                after.Value.Generation != current.Generation ||
                after.Value.Serial != current.Serial)
            {
                return new RdpFrameReadResult(RdpOperationStatus.StaleFrame, after);
            }

            return status == RdpNativeStatus.Ok
                ? new RdpFrameReadResult(RdpOperationStatus.Ok, current)
                : new RdpFrameReadResult(status.ToOperationStatus(), current);
        }
        catch (Exception exception)
        {
            Fail(exception, "frame copy");
            return new RdpFrameReadResult(RdpOperationStatus.NativeFailure, null);
        }
        finally
        {
            ExitNativeCall();
        }
    }

    /// <summary>
    /// Stops new native work, waits for in-flight managed calls, and frees once off the callback thread.
    /// </summary>
    public ValueTask DisposeAsync()
    {
        if (RdpCallbackContext.IsActive)
        {
            throw new InvalidOperationException(
                "The RDP session cannot be freed from a native callback.");
        }

        Task task;
        CertificateWaiter? pending = null;
        lock (_gate)
        {
            if (_disposeTask is null ||
                (!_disposed && _disposeTask.IsCompleted))
            {
                _closing = true;
                pending = _pendingCertificate;
                if (_inFlightNativeCalls == 0)
                {
                    _nativeCallsDrained.TrySetResult();
                }

                _disposeTask = Task.Run(() => DisposeCoreAsync(pending));
            }

            task = _disposeTask;
        }

        return new ValueTask(task);
    }

    private async Task DisposeCoreAsync(CertificateWaiter? pending)
    {
        await StopClipboardWorkerAsync().ConfigureAwait(false);
        CancelCertificateWaiter(pending, "certificate shutdown");
        await _nativeCallsDrained.Task.ConfigureAwait(false);

        RdpNativeStatus status;
        try
        {
            status = _native.Free();
        }
        catch (Exception exception)
        {
            throw new RdpBridgeException(
                RdpBridgeFailureKind.Free,
                "The native RDP session could not be freed.",
                innerException: exception);
        }

        if (status != RdpNativeStatus.Ok)
        {
            throw new RdpBridgeException(
                RdpBridgeFailureKind.Free,
                "The native RDP session could not be freed.",
                (int)status);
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
        }

        if (terminal is not null)
        {
            var statusFailure = DispatchStatus(terminal);
            if (statusFailure is not null)
            {
                RaiseFault(statusFailure, "status callback");
            }
        }

        if (_ownsBridge)
        {
            _bridge.Dispose();
        }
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

        if (input.Type is not RdpInputType.Mouse and not RdpInputType.ExtendedMouse)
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

    private void HandleStatus(RdpNativeStatusEvent value)
    {
        using var scope = RdpCallbackContext.Enter();
        try
        {
            var status = MapStatus(value);
            RdpSessionStatus? publish = null;
            CertificateWaiter? pending = null;
            var terminal = status.State is
                RdpSessionState.Disconnected or
                RdpSessionState.Failed or
                RdpSessionState.Cancelled;
            lock (_gate)
            {
                if (status.State == RdpSessionState.Connected)
                {
                    if (_cancelRequested ||
                        _closing ||
                        _terminal is not null ||
                        _state == RdpSessionState.Connected)
                    {
                        return;
                    }

                    _state = RdpSessionState.Connected;
                    publish = status;
                }
                else if (terminal && _terminal is null)
                {
                    _terminal = status;
                    _state = status.State;
                    InvalidateClipboardLocked(
                        status.State == RdpSessionState.Cancelled
                            ? RdpClipboardStatus.Cancelled
                            : RdpClipboardStatus.Unavailable);
                    pending = _pendingCertificate;
                    _completion.TrySetResult(status);
                    publish = status;
                }
            }

            CancelCertificateWaiter(pending, "certificate terminal");
            if (publish is null)
            {
                return;
            }

            var exception = DispatchStatus(publish);
            if (exception is not null)
            {
                RecordCallbackFailure(exception, "status callback", !terminal);
            }
        }
        catch (Exception exception)
        {
            RecordCallbackFailure(exception, "status callback", true);
        }
    }

    private void HandleFrame(RdpNativeFrameInfo value)
    {
        using var scope = RdpCallbackContext.Enter();
        try
        {
            if (value.Format != RdpNativeConstants.PixelFormatBgra32)
            {
                throw new RdpBridgeException(
                    RdpBridgeFailureKind.Callback,
                    "The native RDP frame format is not BGRA32.");
            }

            var frame = MapFrame(value);
            lock (_gate)
            {
                if (_cancelRequested || _closing || _terminal is not null)
                {
                    return;
                }

                if (_latestFrame is { } previous)
                {
                    if (frame.Generation < previous.Generation ||
                        (frame.Generation == previous.Generation &&
                         frame.Serial <= previous.Serial))
                    {
                        return;
                    }
                }

                _latestFrame = frame;
            }

            var exception = DispatchFrame(frame);
            if (exception is not null)
            {
                RecordCallbackFailure(exception, "frame callback", true);
            }
        }
        catch (Exception exception)
        {
            RecordCallbackFailure(exception, "frame callback", true);
        }
    }

    private RdpNativeCertificateDecision HandleCertificate(RdpNativeCertificateRequest value)
    {
        using var scope = RdpCallbackContext.Enter();
        try
        {
            lock (_gate)
            {
                if (IsCertificateInactiveLocked())
                {
                    return RdpNativeCertificateDecision.Deny;
                }
            }

            if (RdpCertificateInspection.ValidateRequest(value, _plan) is not
                { } header)
            {
                return RdpNativeCertificateDecision.Deny;
            }

            RdpCertificateVerifier verifier;
            lock (_gate)
            {
                if (IsCertificateInactiveLocked())
                {
                    return RdpNativeCertificateDecision.Deny;
                }

                if (_certificateVerifier is null)
                {
                    return RdpNativeCertificateDecision.Deny;
                }

                verifier = _certificateVerifier!;
            }

            var evidence = RdpCertificateInspection.Inspect(value.Pem, header.Host);
            var request = new RdpCertificateRequest(
                header.SourceKind,
                header.Flags,
                header.Purpose,
                header.Host,
                header.Port,
                evidence);

            CertificateWaiter waiter;
            lock (_gate)
            {
                if (IsCertificateInactiveLocked())
                {
                    return RdpNativeCertificateDecision.Deny;
                }

                if (_pendingCertificate is not null)
                {
                    throw new RdpBridgeException(
                        RdpBridgeFailureKind.Callback,
                        "Only one RDP certificate request can be pending for a session.");
                }

                waiter = new CertificateWaiter();
                _pendingCertificate = waiter;
            }

            try
            {
                var decision = VerifyCertificate(request, verifier, waiter);
                if (!TryCompleteCertificate(waiter))
                {
                    return RdpNativeCertificateDecision.Deny;
                }

                var nativeDecision = decision switch
                {
                    RdpCertificateDecision.Reject => RdpNativeCertificateDecision.Deny,
                    RdpCertificateDecision.AcceptOnce => RdpNativeCertificateDecision.AcceptOnce,
                    _ => throw new RdpBridgeException(
                        RdpBridgeFailureKind.Callback,
                        "The handled RDP certificate decision is not supported.")
                };
                try
                {
                    CertificateDecisionMade?.Invoke(decision);
                }
                catch (Exception)
                {
                    Trace.TraceError("EventLog.RdpCertificateCaptureFailure");
                }

                return nativeDecision;
            }
            finally
            {
                ReleaseCertificate(waiter);
            }
        }
        catch (Exception exception)
        {
            var failure = exception is RdpBridgeException
                {
                    Kind: RdpBridgeFailureKind.Callback
                }
                ? exception
                : new RdpBridgeException(
                    RdpBridgeFailureKind.Callback,
                    "The RDP certificate verifier failed.",
                    innerException: exception);
            RecordCallbackFailure(failure, "certificate callback", true);
            return RdpNativeCertificateDecision.Deny;
        }
    }

    private void HandleCallbackFault(Exception exception)
    {
        RecordCallbackFailure(exception, "native callback", true);
    }

    private void RecordCallbackFailure(Exception exception, string context, bool cancel)
    {
        RdpSessionStatus? terminal = null;
        IRdpNativeSession? cancelNative = null;
        CertificateWaiter? pending;
        lock (_gate)
        {
            if (_terminal is null && !_closing)
            {
                terminal = new RdpSessionStatus
                {
                    State = RdpSessionState.Failed,
                    Failure = exception,
                    Detail = context
                };
                _terminal = terminal;
                _state = terminal.State;
                InvalidateClipboardLocked(RdpClipboardStatus.Unavailable);
                _completion.TrySetResult(terminal);
            }

            if (cancel &&
                terminal is not null &&
                !_closing &&
                !_cancelRequested &&
                _started)
            {
                _cancelRequested = true;
                _cancelReason = RdpCancelReason.Shutdown;
                cancelNative = EnterNativeCallLocked();
            }

            pending = _pendingCertificate;
        }

        CancelCertificateWaiter(pending, "certificate callback failure");
        try
        {
            RaiseFault(exception, context);
            if (terminal is not null)
            {
                var statusFailure = DispatchStatus(terminal);
                if (statusFailure is not null)
                {
                    RaiseFault(statusFailure, "status callback");
                }
            }

            if (cancelNative is not null)
            {
                try
                {
                    var status = cancelNative.Cancel(RdpCancelReason.Shutdown);
                    if (status != RdpNativeStatus.Ok)
                    {
                        throw new RdpBridgeException(
                            RdpBridgeFailureKind.Cancel,
                            "The native RDP session could not be cancelled.",
                            (int)status);
                    }
                }
                catch (RdpBridgeException cancelFailure) when (
                    cancelFailure.Kind == RdpBridgeFailureKind.Cancel)
                {
                    RaiseFault(cancelFailure, "callback cancellation");
                }
                catch (Exception cancelFailure)
                {
                    RaiseFault(
                        new RdpBridgeException(
                            RdpBridgeFailureKind.Cancel,
                            "The native RDP session could not be cancelled.",
                            innerException: cancelFailure),
                        "callback cancellation");
                }
            }
        }
        finally
        {
            if (cancelNative is not null)
            {
                ExitNativeCall();
            }
        }
    }

    private void Fail(Exception exception, string context)
    {
        RdpSessionStatus? terminal = null;
        CertificateWaiter? pending;
        lock (_gate)
        {
            if (_terminal is null)
            {
                terminal = new RdpSessionStatus
                {
                    State = RdpSessionState.Failed,
                    Failure = exception,
                    Detail = context
                };
                _terminal = terminal;
                _state = terminal.State;
                InvalidateClipboardLocked(RdpClipboardStatus.Unavailable);
                _completion.TrySetResult(terminal);
            }

            pending = _pendingCertificate;
        }

        CancelCertificateWaiter(pending, "certificate failure");
        RaiseFault(exception, context);
        if (terminal is not null)
        {
            var statusFailure = DispatchStatus(terminal);
            if (statusFailure is not null)
            {
                RaiseFault(statusFailure, "status callback");
            }
        }
    }

    private static RdpSessionStatus MapStatus(RdpNativeStatusEvent value)
    {
        var state = value.State switch
        {
            (uint)RdpNativeConnectionState.Connected => RdpSessionState.Connected,
            (uint)RdpNativeConnectionState.Disconnected => RdpSessionState.Disconnected,
            (uint)RdpNativeConnectionState.Failed => RdpSessionState.Failed,
            (uint)RdpNativeConnectionState.Cancelled => RdpSessionState.Cancelled,
            _ => throw new RdpBridgeException(
                RdpBridgeFailureKind.Callback,
                $"Native RDP connection state {value.State} is not supported.")
        };
        var reason = value.CancelReason switch
        {
            (uint)RdpCancelReason.None => RdpCancelReason.None,
            (uint)RdpCancelReason.User => RdpCancelReason.User,
            (uint)RdpCancelReason.Timeout => RdpCancelReason.Timeout,
            (uint)RdpCancelReason.Shutdown => RdpCancelReason.Shutdown,
            _ => throw new RdpBridgeException(
                RdpBridgeFailureKind.Callback,
                $"Native RDP cancel reason {value.CancelReason} is not supported.")
        };

        return new RdpSessionStatus
        {
            State = state,
            CancelReason = reason,
            NativeStatus = value.Status,
            FreeRdpError = value.FreeRdpError,
            LogonErrorInfo = value.LogonErrorInfo,
            LogonErrorType = value.LogonErrorType,
            ErrorName = value.ErrorName,
            ErrorCategory = value.ErrorCategory,
            Detail = value.Detail
        };
    }

    private static RdpFrameInfo MapFrame(RdpNativeFrameInfo value)
    {
        if (value.Width is 0 or > RdpNativeConstants.MaxDimension ||
            value.Height is 0 or > RdpNativeConstants.MaxDimension ||
            value.Stride > int.MaxValue ||
            (ulong)value.Width * 4 > value.Stride ||
            (ulong)value.Stride * value.Height > RdpNativeConstants.MaxFrameBytes)
        {
            throw new RdpBridgeException(
                RdpBridgeFailureKind.Callback,
                "The native RDP frame metrics are invalid.");
        }

        RdpPixelRect? dirty = null;
        if (value.DirtyWidth > 0 || value.DirtyHeight > 0)
        {
            if (value.DirtyWidth == 0 ||
                value.DirtyHeight == 0 ||
                (ulong)value.DirtyX + (ulong)value.DirtyWidth > value.Width ||
                (ulong)value.DirtyY + (ulong)value.DirtyHeight > value.Height)
            {
                throw new RdpBridgeException(
                    RdpBridgeFailureKind.Callback,
                    "The native RDP dirty rectangle is invalid.");
            }

            dirty = new RdpPixelRect(
                (int)value.DirtyX,
                (int)value.DirtyY,
                (int)value.DirtyWidth,
                (int)value.DirtyHeight);
        }

        return new RdpFrameInfo(
            (int)value.Width,
            (int)value.Height,
            (int)value.Stride,
            value.Generation,
            value.Serial,
            dirty);
    }

    private Exception? DispatchStatus(RdpSessionStatus status)
    {
        Exception? failure = null;
        var handlers = StatusChanged;
        if (handlers is null)
        {
            return null;
        }

        foreach (Action<RdpSessionStatus> handler in handlers.GetInvocationList())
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

    private Exception? DispatchFrame(RdpFrameInfo frame)
    {
        Exception? failure = null;
        var handlers = FrameUpdated;
        if (handlers is null)
        {
            return null;
        }

        foreach (Action<RdpFrameInfo> handler in handlers.GetInvocationList())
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

    private RdpCertificateDecision VerifyCertificate(
        RdpCertificateRequest request,
        RdpCertificateVerifier verifier,
        CertificateWaiter waiter)
    {
        try
        {
            if (waiter.IsCancellationRequested)
            {
                return RdpCertificateDecision.Reject;
            }

            var operation = Task.Factory.StartNew(
                    () => InvokeCertificateVerifierAsync(
                        verifier,
                        request,
                        waiter.Token),
                    CancellationToken.None,
                    TaskCreationOptions.LongRunning |
                    TaskCreationOptions.DenyChildAttach,
                    TaskScheduler.Default)
                .Unwrap();
            var timeout = Task.Delay(_certificateVerificationTimeout);
            var completed = Task.WhenAny(
                    operation,
                    waiter.Cancellation,
                    timeout)
                .GetAwaiter()
                .GetResult();

            if (ReferenceEquals(completed, waiter.Cancellation))
            {
                ObserveLateCertificateVerification(operation, waiter);
                return RdpCertificateDecision.Reject;
            }

            if (ReferenceEquals(completed, timeout))
            {
                CancelCertificateWaiter(waiter, "certificate timeout");
                ObserveLateCertificateVerification(operation, waiter);
                throw new RdpBridgeException(
                    RdpBridgeFailureKind.Callback,
                    "The RDP certificate verification timed out.");
            }

            try
            {
                return operation.GetAwaiter().GetResult();
            }
            catch (OperationCanceledException) when (waiter.IsCancellationRequested)
            {
                return RdpCertificateDecision.Reject;
            }
        }
        finally
        {
            waiter.Dispose();
        }
    }

    private static async Task<RdpCertificateDecision> InvokeCertificateVerifierAsync(
        RdpCertificateVerifier verifier,
        RdpCertificateRequest request,
        CancellationToken cancellationToken)
    {
        var operation = verifier(request, cancellationToken) ??
            throw new RdpBridgeException(
                RdpBridgeFailureKind.Callback,
                "The RDP certificate verifier returned no task.");
        return await operation.ConfigureAwait(false);
    }

    private void ObserveLateCertificateVerification(
        Task<RdpCertificateDecision> operation,
        CertificateWaiter waiter)
    {
        _ = ObserveLateCertificateVerificationAsync(operation, waiter);
    }

    private async Task ObserveLateCertificateVerificationAsync(
        Task<RdpCertificateDecision> operation,
        CertificateWaiter waiter)
    {
        try
        {
            var decision = await operation.ConfigureAwait(false);
            if (decision is not RdpCertificateDecision.Reject and
                not RdpCertificateDecision.AcceptOnce)
            {
                RaiseFault(
                    new RdpBridgeException(
                        RdpBridgeFailureKind.Callback,
                        "The late RDP certificate decision is not supported."),
                    "late certificate verification");
            }
        }
        catch (OperationCanceledException) when (waiter.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            RaiseFault(exception, "late certificate verification");
        }
        finally
        {
            waiter.Dispose();
        }
    }

    private bool TryCompleteCertificate(CertificateWaiter waiter)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_pendingCertificate, waiter))
            {
                return false;
            }

            _pendingCertificate = null;
            return !IsCertificateInactiveLocked();
        }
    }

    private void ReleaseCertificate(CertificateWaiter waiter)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_pendingCertificate, waiter))
            {
                _pendingCertificate = null;
            }
        }
    }

    private bool IsCertificateInactiveLocked()
    {
        return !_started ||
            _cancelRequested ||
            _closing ||
            _disposed ||
            _terminal is not null;
    }

    private void CancelCertificateWaiter(CertificateWaiter? waiter, string context)
    {
        if (waiter is null)
        {
            return;
        }

        var failure = waiter.Cancel();
        if (failure is not null)
        {
            RaiseFault(
                new RdpBridgeException(
                    RdpBridgeFailureKind.Callback,
                    "The RDP certificate wait could not be cancelled.",
                    innerException: failure),
                context);
            return;
        }

        if (waiter.TryBeginCancellationObservation())
        {
            _ = ObserveCertificateCancellationAsync(waiter, context);
        }
    }

    private async Task ObserveCertificateCancellationAsync(
        CertificateWaiter waiter,
        string context)
    {
        var failure = await waiter.CancellationCompleted.ConfigureAwait(false);
        if (failure is not null)
        {
            RaiseFault(
                new RdpBridgeException(
                    RdpBridgeFailureKind.Callback,
                    "The RDP certificate cancellation callback failed.",
                    innerException: failure),
                context);
        }
    }

    private void RaiseFault(Exception exception, string context)
    {
        var handlers = Faulted;
        if (handlers is null)
        {
            return;
        }

        var fault = new RdpSessionFault(exception, context);
        List<Exception>? notificationFailures = null;
        foreach (Action<RdpSessionFault> handler in handlers.GetInvocationList())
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

    private RdpFrameInfo? GetLatestFrame()
    {
        lock (_gate)
        {
            return _latestFrame;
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

    private sealed class CertificateWaiter : IDisposable
    {
        private readonly CancellationTokenSource _cancellation = new();
        private readonly TaskCompletionSource _cancelled =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<Exception?> _cancellationCompleted =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly object _lifetimeGate = new();
        private bool _cancelCompleted;
        private bool _cancelStarted;
        private bool _cancellationDisposed;
        private bool _disposeRequested;
        private int _observationStarted;

        internal CertificateWaiter()
        {
            Token = _cancellation.Token;
        }

        internal CancellationToken Token { get; }

        internal Task Cancellation => _cancelled.Task;

        internal Task<Exception?> CancellationCompleted =>
            _cancellationCompleted.Task;

        internal bool IsCancellationRequested => _cancelled.Task.IsCompleted;

        internal Exception? Cancel()
        {
            lock (_lifetimeGate)
            {
                if (_cancelStarted)
                {
                    _cancelled.TrySetResult();
                    return null;
                }

                _cancelStarted = true;
            }

            _cancelled.TrySetResult();
            try
            {
                ThreadPool.UnsafeQueueUserWorkItem(
                    static state => ((CertificateWaiter)state!).CancelCore(),
                    this,
                    preferLocal: false);
                return null;
            }
            catch (Exception exception)
            {
                CompleteCancellation(exception);
                return exception;
            }
        }

        internal bool TryBeginCancellationObservation()
        {
            return Interlocked.Exchange(ref _observationStarted, 1) == 0;
        }

        public void Dispose()
        {
            var disposeNow = false;
            lock (_lifetimeGate)
            {
                if (_disposeRequested)
                {
                    return;
                }

                _disposeRequested = true;
                disposeNow = _cancelCompleted || !_cancelStarted;
                if (disposeNow)
                {
                    _cancellationDisposed = true;
                }
            }

            if (disposeNow)
            {
                _cancellation.Dispose();
            }
        }

        private void CancelCore()
        {
            Exception? failure = null;
            try
            {
                _cancellation.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
            catch (Exception exception)
            {
                failure = exception;
            }

            CompleteCancellation(failure);
        }

        private void CompleteCancellation(Exception? failure)
        {
            var disposeNow = false;
            lock (_lifetimeGate)
            {
                _cancelCompleted = true;
                disposeNow = _disposeRequested && !_cancellationDisposed;
                if (disposeNow)
                {
                    _cancellationDisposed = true;
                }
            }

            _cancellationCompleted.TrySetResult(failure);
            if (disposeNow)
            {
                _cancellation.Dispose();
            }
        }
    }

    private IRdpNativeSession EnterNativeCallLocked()
    {
        _inFlightNativeCalls++;
        return _native;
    }

    private void ExitNativeCall()
    {
        lock (_gate)
        {
            _inFlightNativeCalls--;
            if (_closing && _inFlightNativeCalls == 0)
            {
                _nativeCallsDrained.TrySetResult();
            }
        }
    }

    private void ThrowIfClosingLocked()
    {
        ObjectDisposedException.ThrowIf(_closing || _disposed, this);
    }
}
