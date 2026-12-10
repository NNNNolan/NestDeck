using Remote.Core.Security;
using Remote.Rdp;
using Remote.Rdp.Native;

namespace Remote.Services.Tests.Fakes;

internal sealed class FakeRdpNativeBridge : IRdpNativeBridge
{
    private int _activeCreateCalls;
    private int _maxConcurrentCreateCalls;

    public RdpNativeBridgeInfo Info { get; set; } = new(
        AbiVersion: 1,
        Capabilities: 0x6F,
        FreeRdpMajor: 3,
        FreeRdpMinor: 34,
        FreeRdpRevision: 1,
        WinPrMajor: 3,
        WinPrMinor: 34,
        WinPrRevision: 1,
        FreeRdpVersion: "3.34.1",
        WinPrVersion: "3.34.1");

    public Exception? PreflightException { get; set; }

    public Exception? CreateException { get; set; }

    public Action? AfterCreate { get; set; }

    public Func<RdpNativeCallbacks, FakeRdpNativeSession>? SessionFactory { get; set; }

    public int PreflightCalls { get; private set; }

    public int CreateCalls { get; private set; }

    public int MaxConcurrentCreateCalls => Volatile.Read(ref _maxConcurrentCreateCalls);

    public int DisposeCalls { get; private set; }

    public List<string> Calls { get; } = [];

    public RdpNativeCreateRequest? LastRequest { get; private set; }

    public byte[]? CredentialAtCreate { get; private set; }

    public byte[]? GatewayCredentialAtCreate { get; private set; }

    public FakeRdpNativeSession? Session { get; private set; }

    public List<FakeRdpNativeSession> Sessions { get; } = [];

    public RdpNativeBridgeInfo Preflight()
    {
        PreflightCalls++;
        Calls.Add("preflight");
        if (PreflightException is not null)
        {
            throw PreflightException;
        }

        return Info;
    }

    public IRdpNativeSession Create(
        RdpNativeCreateRequest request,
        RdpNativeCallbacks callbacks)
    {
        var active = Interlocked.Increment(ref _activeCreateCalls);
        try
        {
            RecordMaxConcurrentCreateCalls(active);
            CreateCalls++;
            Calls.Add("create");
            LastRequest = request;
            CredentialAtCreate = request.Credential.ToArray();
            GatewayCredentialAtCreate = request.Gateway?.Credential.ToArray();
            if (CreateException is not null)
            {
                throw CreateException;
            }

            Session = SessionFactory?.Invoke(callbacks) ??
                new FakeRdpNativeSession(callbacks);
            Sessions.Add(Session);
            AfterCreate?.Invoke();
            return Session;
        }
        finally
        {
            Interlocked.Decrement(ref _activeCreateCalls);
        }
    }

    public void Dispose()
    {
        DisposeCalls++;
        Calls.Add("dispose");
    }

    private void RecordMaxConcurrentCreateCalls(int active)
    {
        var current = Volatile.Read(ref _maxConcurrentCreateCalls);
        while (active > current)
        {
            var observed = Interlocked.CompareExchange(
                ref _maxConcurrentCreateCalls,
                active,
                current);
            if (observed == current)
            {
                return;
            }

            current = observed;
        }
    }
}

internal sealed class FakeRdpNativeSession : IRdpNativeSession
{
    public FakeRdpNativeSession(RdpNativeCallbacks callbacks)
    {
        Callbacks = callbacks;
    }

    public RdpNativeCallbacks Callbacks { get; }

    public RdpSession ManagedSession =>
        Callbacks.Status.Target as RdpSession ??
        throw new InvalidOperationException(
            "The native callback does not target an RDP session.");

    public RdpNativeStatus StartStatus { get; set; } = RdpNativeStatus.Ok;

    public RdpNativeStatus CancelStatus { get; set; } = RdpNativeStatus.Ok;

    public RdpNativeStatus CopyFrameStatus { get; set; } = RdpNativeStatus.Ok;

    public RdpNativeStatus QueueInputStatus { get; set; } = RdpNativeStatus.Ok;

    public RdpNativeStatus FreeStatus { get; set; } = RdpNativeStatus.Ok;

    public Exception? FreeException { get; set; }

    public Action? BeforeFree { get; set; }

    public int StartCalls { get; private set; }

    public int CancelCalls { get; private set; }

    public int CopyFrameCalls { get; private set; }

    public int QueueInputCalls { get; private set; }

    private int _freeCalls;

    public int FreeCalls => Volatile.Read(ref _freeCalls);

    public RdpNativeStatus Start()
    {
        StartCalls++;
        return StartStatus;
    }

    public RdpNativeStatus Cancel(RdpCancelReason reason)
    {
        CancelCalls++;
        return CancelStatus;
    }

    public RdpNativeStatus CopyFrame(
        RdpNativeRect region,
        Span<byte> destination,
        int destinationStride)
    {
        CopyFrameCalls++;
        return CopyFrameStatus;
    }

    public RdpNativeStatus QueueInput(RdpNativeInputEvent input)
    {
        QueueInputCalls++;
        return QueueInputStatus;
    }

    public RdpNativeStatus ClipboardGetGeneration(out ulong generation)
    {
        generation = 0;
        return RdpNativeStatus.Ok;
    }

    public RdpNativeStatus ClipboardPublishText(
        ReadOnlySpan<byte> text,
        out ulong revision)
    {
        revision = 0;
        return RdpNativeStatus.ClipboardUnavailable;
    }

    public RdpNativeStatus ClipboardPublishFiles(
        IReadOnlyList<RdpNativeClipboardPublishFile> files,
        out ulong revision)
    {
        revision = 0;
        return RdpNativeStatus.ClipboardUnavailable;
    }

    public RdpNativeStatus ClipboardRequestRemoteFile(
        RdpNativeClipboardLocalFileRequest request) =>
        RdpNativeStatus.ClipboardUnavailable;

    public RdpNativeStatus ClipboardRespondLocalFile(
        RdpNativeClipboardLocalFileResponse response) =>
        RdpNativeStatus.ClipboardUnavailable;

    public RdpNativeStatus ClipboardCancelFileContents(
        RdpNativeClipboardCancelRequest request) =>
        RdpNativeStatus.ClipboardUnavailable;

    public RdpNativeStatus Free()
    {
        Interlocked.Increment(ref _freeCalls);
        BeforeFree?.Invoke();
        if (FreeException is not null)
        {
            throw FreeException;
        }

        return FreeStatus;
    }
}

internal sealed class RecordingSecretStore : ISecretStore
{
    public Func<SecretReference, CancellationToken, ValueTask<SecretMaterial?>> Handler
    {
        get;
        set;
    } = static (_, _) => ValueTask.FromResult<SecretMaterial?>(null);

    public int ResolveCalls { get; private set; }

    public List<SecretReference> ResolveReferences { get; } = [];

    public ValueTask<SecretMaterial?> ResolveAsync(
        SecretReference reference,
        CancellationToken cancellationToken)
    {
        ResolveCalls++;
        ResolveReferences.Add(reference);
        return Handler(reference, cancellationToken);
    }

    public ValueTask<bool> ExistsAsync(
        SecretReference reference,
        CancellationToken cancellationToken) =>
        ValueTask.FromResult(false);

    public ValueTask SaveAsync(
        SecretReference reference,
        SecretMaterial value,
        CancellationToken cancellationToken) =>
        ValueTask.CompletedTask;

    public ValueTask DeleteAsync(
        SecretReference reference,
        CancellationToken cancellationToken) =>
        ValueTask.CompletedTask;
}
