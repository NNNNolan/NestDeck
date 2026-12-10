using Remote.Rdp;
using Remote.Rdp.Native;

namespace Remote.Rdp.Tests.Fakes;

internal sealed class FakeRdpNativeBridge : IRdpNativeBridge
{
    public RdpNativeBridgeInfo Info { get; set; } = ValidInfo();

    public Exception? PreflightException { get; set; }

    public Exception? CreateException { get; set; }

    public int PreflightCalls { get; private set; }

    public int CreateCalls { get; private set; }

    public int DisposeCalls { get; private set; }

    public List<string> Calls { get; } = [];

    public RdpNativeCreateRequest? LastRequest { get; private set; }

    public RdpNativeCallbacks? LastCallbacks { get; private set; }

    public FakeRdpNativeSession? Session { get; private set; }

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
        CreateCalls++;
        Calls.Add("create");
        LastRequest = request;
        LastCallbacks = callbacks;
        if (CreateException is not null)
        {
            throw CreateException;
        }

        Session = new FakeRdpNativeSession(callbacks);
        return Session;
    }

    public void Dispose()
    {
        DisposeCalls++;
        Calls.Add("dispose");
    }

    internal static RdpNativeBridgeInfo ValidInfo()
    {
        return new RdpNativeBridgeInfo(1, 0x6F, 3, 34, 1, 3, 34, 1, "3.34.1", "3.34.1");
    }
}

internal sealed class FakeRdpNativeSession : IRdpNativeSession
{
    public FakeRdpNativeSession(RdpNativeCallbacks callbacks)
    {
        Callbacks = callbacks;
    }

    public RdpNativeCallbacks Callbacks { get; }

    public RdpNativeStatus StartStatus { get; set; } = RdpNativeStatus.Ok;

    public RdpNativeStatus CancelStatus { get; set; } = RdpNativeStatus.Ok;

    public RdpNativeStatus CopyFrameStatus { get; set; } = RdpNativeStatus.Ok;

    public RdpNativeStatus QueueInputStatus { get; set; } = RdpNativeStatus.Ok;

    public RdpNativeStatus ClipboardGenerationStatus { get; set; } = RdpNativeStatus.Ok;

    public RdpNativeStatus ClipboardPublishTextStatus { get; set; } = RdpNativeStatus.Ok;

    public RdpNativeStatus ClipboardPublishFilesStatus { get; set; } = RdpNativeStatus.Ok;

    public RdpNativeStatus ClipboardRequestRemoteFileStatus { get; set; } =
        RdpNativeStatus.Ok;

    public RdpNativeStatus ClipboardRespondLocalFileStatus { get; set; } =
        RdpNativeStatus.Ok;

    public RdpNativeStatus ClipboardCancelFileContentsStatus { get; set; } =
        RdpNativeStatus.Ok;

    public RdpNativeStatus FreeStatus { get; set; } = RdpNativeStatus.Ok;

    public Exception? StartException { get; set; }

    public Exception? CancelException { get; set; }

    public Exception? CopyFrameException { get; set; }

    public Exception? QueueInputException { get; set; }

    public Exception? ClipboardPublishTextException { get; set; }

    public Exception? ClipboardPublishFilesException { get; set; }

    public Exception? FreeException { get; set; }

    public int StartCalls { get; private set; }

    public int CancelCalls { get; private set; }

    public int CopyFrameCalls { get; private set; }

    public int QueueInputCalls { get; private set; }

    public int ClipboardGetGenerationCalls { get; private set; }

    public int ClipboardPublishTextCalls { get; private set; }

    public int ClipboardPublishFilesCalls { get; private set; }

    public int ClipboardRequestRemoteFileCalls { get; private set; }

    public int ClipboardRespondLocalFileCalls { get; private set; }

    public int ClipboardCancelFileContentsCalls { get; private set; }

    public int FreeCalls { get; private set; }

    public int? FreeThreadId { get; private set; }

    public bool FreeWasInsideCallback { get; private set; }

    public int FreeCallsAtCopyExit { get; private set; }

    public int FreeCallsAtCancelExit { get; private set; }

    public int? CallbackThreadId { get; private set; }

    public bool CallbacksReleased { get; private set; }

    public RdpNativeRect? LastCopyRegion { get; private set; }

    public int LastCopyStride { get; private set; }

    public byte[]? LastCopiedBytes { get; private set; }

    public RdpNativeInputEvent? LastInput { get; private set; }

    public ulong ClipboardGeneration { get; set; } = 1;

    public ulong ClipboardPublicationRevision { get; set; } = 1;

    public byte[]? LastPublishedClipboardText { get; private set; }

    public IReadOnlyList<RdpNativeClipboardPublishFile>? LastPublishedClipboardFiles
    {
        get;
        private set;
    }

    public RdpNativeClipboardLocalFileRequest? LastRemoteFileRequest { get; private set; }

    public List<RdpNativeClipboardLocalFileRequest> RemoteFileRequests { get; } = [];

    public RdpNativeClipboardLocalFileResponse? LastLocalFileResponse { get; private set; }

    public RdpNativeClipboardCancelRequest? LastCancelFileContentsRequest { get; private set; }

    public RdpCancelReason? LastCancelReason { get; private set; }

    public ManualResetEventSlim? CopyEntered { get; set; }

    public ManualResetEventSlim? CopyGate { get; set; }

    public ManualResetEventSlim? CancelEntered { get; set; }

    public ManualResetEventSlim? CancelGate { get; set; }

    public Action? DuringCopy { get; set; }

    public Action<ulong>? DuringClipboardPublishText { get; set; }

    public Action<ulong>? DuringClipboardPublishFiles { get; set; }

    public Action? BeforeFree { get; set; }

    public Action<RdpNativeClipboardLocalFileRequest>? OnLocalFileRequest { get; set; }

    public Action<RdpNativeClipboardLocalFileResponse>? OnLocalFileResponse { get; set; }

    public Func<
        RdpNativeClipboardLocalFileRequest,
        IReadOnlyList<RdpNativeClipboardRemoteFileChunk>>? RemoteFileResponder { get; set; }

    public RdpNativeStatus Start()
    {
        StartCalls++;
        if (StartException is not null)
        {
            throw StartException;
        }

        return StartStatus;
    }

    public RdpNativeStatus Cancel(RdpCancelReason reason)
    {
        CancelCalls++;
        LastCancelReason = reason;
        CancelEntered?.Set();
        CancelGate?.Wait();
        FreeCallsAtCancelExit = FreeCalls;
        if (CancelException is not null)
        {
            throw CancelException;
        }

        return CancelStatus;
    }

    public RdpNativeStatus CopyFrame(
        RdpNativeRect region,
        Span<byte> destination,
        int destinationStride)
    {
        CopyFrameCalls++;
        LastCopyRegion = region;
        LastCopyStride = destinationStride;
        CopyEntered?.Set();
        CopyGate?.Wait();
        FreeCallsAtCopyExit = FreeCalls;
        if (CopyFrameException is not null)
        {
            throw CopyFrameException;
        }

        if (CopyFrameStatus != RdpNativeStatus.Ok)
        {
            return CopyFrameStatus;
        }

        destination.Fill(0xA5);
        LastCopiedBytes = destination.ToArray();
        DuringCopy?.Invoke();
        return RdpNativeStatus.Ok;
    }

    public RdpNativeStatus QueueInput(RdpNativeInputEvent input)
    {
        QueueInputCalls++;
        LastInput = input;
        if (QueueInputException is not null)
        {
            throw QueueInputException;
        }

        return QueueInputStatus;
    }

    public RdpNativeStatus ClipboardGetGeneration(out ulong generation)
    {
        ClipboardGetGenerationCalls++;
        generation = ClipboardGeneration;
        return ClipboardGenerationStatus;
    }

    public RdpNativeStatus ClipboardPublishText(
        ReadOnlySpan<byte> text,
        out ulong revision)
    {
        ClipboardPublishTextCalls++;
        LastPublishedClipboardText = text.ToArray();
        if (ClipboardPublishTextException is not null)
        {
            throw ClipboardPublishTextException;
        }

        revision = ClipboardPublishTextStatus == RdpNativeStatus.Ok
            ? ClipboardPublicationRevision
            : 0;
        if (revision != 0)
        {
            DuringClipboardPublishText?.Invoke(revision);
        }

        return ClipboardPublishTextStatus;
    }

    public RdpNativeStatus ClipboardPublishFiles(
        IReadOnlyList<RdpNativeClipboardPublishFile> files,
        out ulong revision)
    {
        ClipboardPublishFilesCalls++;
        LastPublishedClipboardFiles = files.ToArray();
        if (ClipboardPublishFilesException is not null)
        {
            throw ClipboardPublishFilesException;
        }

        revision = ClipboardPublishFilesStatus == RdpNativeStatus.Ok
            ? ClipboardPublicationRevision
            : 0;
        if (revision != 0)
        {
            DuringClipboardPublishFiles?.Invoke(revision);
        }

        return ClipboardPublishFilesStatus;
    }

    public RdpNativeStatus ClipboardRequestRemoteFile(
        RdpNativeClipboardLocalFileRequest request)
    {
        ClipboardRequestRemoteFileCalls++;
        LastRemoteFileRequest = request;
        RemoteFileRequests.Add(request);
        if (ClipboardRequestRemoteFileStatus == RdpNativeStatus.Ok &&
            RemoteFileResponder is not null)
        {
            foreach (var chunk in RemoteFileResponder(request))
            {
                EmitClipboardRemoteFileContents(chunk);
            }
        }

        return ClipboardRequestRemoteFileStatus;
    }

    public RdpNativeStatus ClipboardRespondLocalFile(
        RdpNativeClipboardLocalFileResponse response)
    {
        ClipboardRespondLocalFileCalls++;
        LastLocalFileResponse = response;
        OnLocalFileResponse?.Invoke(response);
        return ClipboardRespondLocalFileStatus;
    }

    public RdpNativeStatus ClipboardCancelFileContents(
        RdpNativeClipboardCancelRequest request)
    {
        ClipboardCancelFileContentsCalls++;
        LastCancelFileContentsRequest = request;
        return ClipboardCancelFileContentsStatus;
    }

    public RdpNativeStatus Free()
    {
        BeforeFree?.Invoke();
        FreeCalls++;
        FreeThreadId = Environment.CurrentManagedThreadId;
        FreeWasInsideCallback = RdpCallbackContext.IsActive;
        if (FreeException is not null)
        {
            throw FreeException;
        }

        if (FreeStatus == RdpNativeStatus.Ok)
        {
            CallbacksReleased = true;
        }

        return FreeStatus;
    }

    public void EmitConnected()
    {
        EmitStatus(
            (uint)RdpNativeConnectionState.Connected,
            (uint)RdpCancelReason.None,
            status: 0,
            detail: null);
    }

    public void EmitStatus(
        uint state,
        uint cancelReason,
        int status,
        string? detail,
        uint freeRdpError = 0,
        string? errorName = null,
        string? errorCategory = null,
        uint logonErrorInfo = 0,
        uint logonErrorType = 0)
    {
        CallbackThreadId = Environment.CurrentManagedThreadId;
        Callbacks.Status(
            new RdpNativeStatusEvent(
                state,
                cancelReason,
                freeRdpError,
                status,
                logonErrorInfo,
                logonErrorType,
                errorName,
                errorCategory,
                detail));
    }

    public void EmitFrame(
        uint width = 4,
        uint height = 3,
        uint stride = 16,
        ulong generation = 1,
        ulong serial = 1,
        uint format = 1,
        uint dirtyX = 0,
        uint dirtyY = 0,
        uint dirtyWidth = 4,
        uint dirtyHeight = 3)
    {
        CallbackThreadId = Environment.CurrentManagedThreadId;
        Callbacks.Frame(
            new RdpNativeFrameInfo(
                width,
                height,
                stride,
                format,
                dirtyX,
                dirtyY,
                dirtyWidth,
                dirtyHeight,
                generation,
                serial));
    }

    public RdpNativeCertificateDecision EmitCertificate(
        byte[]? pem = null,
        string host = "desktop.example.com",
        ushort port = 3389,
        uint kind = 1,
        uint flags = 0x80,
        ulong requestId = 42)
    {
        CallbackThreadId = Environment.CurrentManagedThreadId;
        return Callbacks.Certificate(
            new RdpNativeCertificateRequest(
                kind,
                flags,
                port,
                requestId,
                host,
                pem ?? "-----BEGIN CERTIFICATE-----\nMIIB\n-----END CERTIFICATE-----\n"u8.ToArray()));
    }

    public void EmitClipboardState(RdpNativeClipboardState state)
    {
        CallbackThreadId = Environment.CurrentManagedThreadId;
        Callbacks.Clipboard!.State(state);
    }

    public void EmitClipboardPublication(ulong revision, int status)
    {
        CallbackThreadId = Environment.CurrentManagedThreadId;
        Callbacks.Clipboard!.Publication(
            new RdpNativeClipboardPublication(revision, status));
    }

    public void EmitClipboardText(
        string text,
        ulong generation = 0,
        int status = (int)RdpNativeStatus.Ok)
    {
        CallbackThreadId = Environment.CurrentManagedThreadId;
        Callbacks.Clipboard!.Text(
            new RdpNativeClipboardText(
                generation == 0 ? ClipboardGeneration : generation,
                text,
                status));
    }

    public void EmitClipboardFiles(
        IReadOnlyList<RdpNativeClipboardFile> files,
        ulong generation = 0,
        int status = (int)RdpNativeStatus.Ok)
    {
        CallbackThreadId = Environment.CurrentManagedThreadId;
        Callbacks.Clipboard!.Files(
            new RdpNativeClipboardFileList(
                generation == 0 ? ClipboardGeneration : generation,
                files,
                status));
    }

    public void EmitClipboardLocalFileRequest(
        RdpNativeClipboardLocalFileRequest request)
    {
        CallbackThreadId = Environment.CurrentManagedThreadId;
        try
        {
            OnLocalFileRequest?.Invoke(request);
        }
        finally
        {
            Callbacks.Clipboard!.LocalFileRequest(request);
        }
    }

    public void EmitClipboardRemoteFileContents(
        RdpNativeClipboardRemoteFileChunk chunk)
    {
        CallbackThreadId = Environment.CurrentManagedThreadId;
        Callbacks.Clipboard!.RemoteFileContents(chunk);
    }
}
