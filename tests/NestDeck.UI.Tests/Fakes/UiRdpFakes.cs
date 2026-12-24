using NestDeck.Core.Hosts;
using NestDeck.Rdp;
using NestDeck.Services.Sessions;
using NestDeck.Models.Sessions;

namespace NestDeck.UI.Tests;

internal sealed class UiRdpConnectionFactory : IRdpSessionConnectionFactory
{
    private readonly Queue<RdpCreateStep> _steps = [];
    private readonly object _gate = new();

    public int CreateCount { get; private set; }

    public HostProfile? LastHost { get; private set; }

    public IRdpConnectionInteraction? LastInteraction { get; private set; }

    public RdpCertificateVerifier? LastCertificateVerifier { get; private set; }

    public void EnqueueConnection(FakeRdpSessionConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        Enqueue((_, _, _, _) =>
            Task.FromResult<IRdpSessionConnection>(connection));
    }

    public void EnqueueFailure(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        Enqueue((_, _, _, _) =>
            Task.FromException<IRdpSessionConnection>(exception));
    }

    public void Enqueue(RdpCreateStep step)
    {
        ArgumentNullException.ThrowIfNull(step);
        lock (_gate)
        {
            _steps.Enqueue(step);
        }
    }

    public Task<IRdpSessionConnection> CreateAsync(
        HostProfile host,
        Guid sessionId,
        IRdpConnectionInteraction interaction,
        RdpCertificateVerifier certificateVerifier,
        CancellationToken cancellationToken)
    {
        RdpCreateStep step;
        lock (_gate)
        {
            if (!_steps.TryDequeue(out step!))
            {
                throw new InvalidOperationException(
                    "No RDP connection step was configured.");
            }

            CreateCount++;
            LastHost = host;
            LastInteraction = interaction;
            LastCertificateVerifier = certificateVerifier;
        }

        return step(host, interaction, certificateVerifier, cancellationToken);
    }
}

internal delegate Task<IRdpSessionConnection> RdpCreateStep(
    HostProfile host,
    IRdpConnectionInteraction interaction,
    RdpCertificateVerifier certificateVerifier,
    CancellationToken cancellationToken);

internal delegate RdpFrameReadResult RdpCopyFrameHandler(
    Span<byte> destination,
    int destinationStride,
    RdpFrameInfo? expectedFrame);

internal sealed class FakeRdpSessionConnection : IRdpSessionConnection
{
    private readonly object _gate = new();
    private byte[]? _frameBytes;
    private readonly List<(int Width, int Height, int ScalePercent)> _resizeRequests = [];
    private int _activeDisposeCount;
    private int _disposeFailuresRemaining;
    private int _disposed;
    private int _maxConcurrentDisposeCount;
    private int _cancelClipboardPublicationCount;
    private int _queueInputCalls;
    private RdpClipboardState _clipboardState = RdpClipboardState.Ready;
    private ulong _clipboardGeneration;

    public RdpSessionState State { get; private set; } = RdpSessionState.Created;

    public RdpFrameInfo? LatestFrame { get; private set; }

    public bool EmitConnectedOnStart { get; set; } = true;

    public int StartCount { get; private set; }

    public (int Width, int Height, int ScalePercent)? ViewportAtStart { get; private set; }

    public IReadOnlyList<(int Width, int Height, int ScalePercent)> ResizeRequests
    {
        get
        {
            lock (_gate)
            {
                return _resizeRequests.ToArray();
            }
        }
    }

    public Func<int, int, int, CancellationToken, Task>? ResizeHandler { get; set; }

    public List<bool> DisplayUpdateRequests { get; } = [];

    public Func<bool, CancellationToken, Task>? DisplayUpdateHandler { get; set; }

    public int CancelCount { get; private set; }

    public int DisposeCount { get; private set; }

    public RdpClipboardState ClipboardState
    {
        get => _clipboardState;
        set
        {
            if (_clipboardState == value)
            {
                return;
            }

            _clipboardState = value;
            ClipboardStateChanged?.Invoke(value);
        }
    }

    public ulong ClipboardGeneration
    {
        get => Volatile.Read(ref _clipboardGeneration);
        set => Volatile.Write(ref _clipboardGeneration, value);
    }

    public RdpClipboardFileList? ClipboardFiles { get; set; }

    public int CancelClipboardPublicationCount =>
        Volatile.Read(ref _cancelClipboardPublicationCount);

    public List<string> PublishedClipboardTexts { get; } = [];

    public List<IReadOnlyList<string>> PublishedClipboardFileBatches
    {
        get;
    } = [];

    public Func<string, CancellationToken, Task<RdpClipboardPublicationResult>>?
        PublishClipboardTextHandler { get; set; }

    public Func<
        IReadOnlyList<string>,
        CancellationToken,
        Task<RdpClipboardPublicationResult>>?
        PublishClipboardFilesHandler { get; set; }

    public Func<
        RdpClipboardFileList,
        string,
        CancellationToken,
        Task<RdpClipboardSaveResult>>?
        SaveClipboardFilesHandler { get; set; }

    public List<FakeRdpClipboardSaveCall> SaveClipboardCalls { get; } = [];

    public int MaxConcurrentDisposeCount =>
        Volatile.Read(ref _maxConcurrentDisposeCount);

    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public Exception? CancelException { get; set; }

    public Task? DisposeDelay { get; set; }

    public int DisposeFailuresRemaining
    {
        get => Volatile.Read(ref _disposeFailuresRemaining);
        set => Volatile.Write(ref _disposeFailuresRemaining, value);
    }

    public int CopyCount { get; private set; }

    public RdpCancelReason? LastCancelReason { get; private set; }

    public int LastDestinationStride { get; private set; }

    public RdpFrameInfo? LastExpectedFrame { get; private set; }

    public RdpCopyFrameHandler? CopyFrameHandler { get; set; }

    public RdpOperationStatus QueueInputStatus { get; set; } =
        RdpOperationStatus.Ok;

    public int QueueInputCalls => Volatile.Read(ref _queueInputCalls);

    public List<RdpInputEvent> InputEvents { get; } = [];

    public event Action<RdpSessionStatus>? StatusChanged;

    public event Action<RdpFrameInfo>? FrameUpdated;

    public event Action<RdpSessionFault>? Faulted;

    public event Action<RdpClipboardState>? ClipboardStateChanged;

    public event Action<RdpClipboardText>? ClipboardTextReceived;

    public event Action<RdpClipboardFileList>? ClipboardFilesReceived;

    public void Start()
    {
        lock (_gate)
        {
            ViewportAtStart = _resizeRequests.Count > 0 ? _resizeRequests[^1] : null;
        }

        StartCount++;
        if (State == RdpSessionState.Created)
        {
            State = RdpSessionState.Connecting;
        }

        if (EmitConnectedOnStart)
        {
            EmitStatus(new RdpSessionStatus
            {
                State = RdpSessionState.Connected,
            });
        }
    }

    public Task RequestResizeAsync(
        int width,
        int height,
        int scalePercent,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            _resizeRequests.Add((width, height, scalePercent));
        }

        return ResizeHandler?.Invoke(width, height, scalePercent, cancellationToken)
            ?? Task.CompletedTask;
    }

    public Task SetDisplayUpdatesAsync(
        bool visible,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        DisplayUpdateRequests.Add(visible);
        return DisplayUpdateHandler?.Invoke(visible, cancellationToken)
            ?? Task.CompletedTask;
    }

    public void Cancel(RdpCancelReason reason)
    {
        CancelCount++;
        LastCancelReason = reason;
        if (CancelException is { } exception)
        {
            throw exception;
        }

        if (State is RdpSessionState.Connecting or RdpSessionState.Connected)
        {
            EmitStatus(new RdpSessionStatus
            {
                State = RdpSessionState.Cancelled,
                CancelReason = reason,
            });
        }
    }

    public RdpOperationStatus QueueInput(RdpInputEvent input)
    {
        Interlocked.Increment(ref _queueInputCalls);
        var status = QueueInputStatus;

        if (status == RdpOperationStatus.Ok)
        {
            InputEvents.Add(input);
        }

        return status;
    }

    public Task<RdpClipboardPublicationResult>
        PublishClipboardTextAsync(
            string text,
            CancellationToken cancellationToken)
    {
        PublishedClipboardTexts.Add(text);
        return PublishClipboardTextHandler is { } handler
            ? handler(text, cancellationToken)
            : Task.FromResult(new RdpClipboardPublicationResult(
                1,
                RdpClipboardStatus.Ok));
    }

    public Task<RdpClipboardPublicationResult>
        PublishClipboardFilesAsync(
            IReadOnlyList<string> localPaths,
            CancellationToken cancellationToken)
    {
        PublishedClipboardFileBatches.Add(localPaths.ToArray());
        return PublishClipboardFilesHandler is { } handler
            ? handler(localPaths, cancellationToken)
            : Task.FromResult(new RdpClipboardPublicationResult(
                1,
                RdpClipboardStatus.Ok));
    }

    public void CancelClipboardPublication()
    {
        Interlocked.Increment(ref _cancelClipboardPublicationCount);
    }

    public Task<RdpClipboardSaveResult> SaveClipboardFilesAsync(
        RdpClipboardFileList files,
        string destinationDirectory,
        RdpClipboardSaveOptions? options = null,
        IProgress<RdpClipboardSaveProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        SaveClipboardCalls.Add(new FakeRdpClipboardSaveCall(
            files,
            destinationDirectory,
            options));
        return SaveClipboardFilesHandler is { } handler
            ? handler(files, destinationDirectory, cancellationToken)
            : Task.FromResult(new RdpClipboardSaveResult(
                files.Generation,
                RdpClipboardSaveState.Completed,
                RdpClipboardSaveFailure.None,
                files.Files.Select(file => new RdpClipboardSaveItemResult(
                    file.ListIndex,
                    file.RelativePath,
                    file.IsDirectory,
                    file.Size,
                    RdpClipboardSaveItemState.Saved,
                    RdpClipboardSaveFailure.None,
                    Path.Combine(
                        destinationDirectory,
                        file.RelativePath)))
                    .ToArray()));
    }

    public RdpFrameReadResult CopyFrame(
        Span<byte> destination,
        int destinationStride,
        RdpPixelRect? region = null,
        RdpFrameInfo? expectedFrame = null)
    {
        CopyCount++;
        LastDestinationStride = destinationStride;
        LastExpectedFrame = expectedFrame;
        if (CopyFrameHandler is { } handler)
        {
            return handler(destination, destinationStride, expectedFrame);
        }

        var frame = LatestFrame;
        if (frame is null)
        {
            return new RdpFrameReadResult(
                RdpOperationStatus.NotConnected,
                null);
        }

        if (expectedFrame is { } expected &&
            (expected.Generation != frame.Value.Generation ||
             expected.Serial != frame.Value.Serial))
        {
            return new RdpFrameReadResult(
                RdpOperationStatus.StaleFrame,
                frame);
        }

        byte[] frameBytes;
        lock (_gate)
        {
            if (_frameBytes is null)
            {
                return new RdpFrameReadResult(
                    RdpOperationStatus.InvalidState,
                    frame);
            }

            frameBytes = _frameBytes;
        }

        var rowBytes = frame.Value.Width * 4;
        if (destinationStride < rowBytes ||
            destination.Length <
            (long)(frame.Value.Height - 1) * destinationStride + rowBytes)
        {
            return new RdpFrameReadResult(
                RdpOperationStatus.BufferTooSmall,
                frame);
        }

        for (var row = 0; row < frame.Value.Height; row++)
        {
            frameBytes
                .AsSpan(row * frame.Value.Stride, rowBytes)
                .CopyTo(destination.Slice(
                    row * destinationStride,
                    rowBytes));
        }

        return new RdpFrameReadResult(RdpOperationStatus.Ok, frame);
    }

    public void EmitConnected() =>
        EmitStatus(new RdpSessionStatus
        {
            State = RdpSessionState.Connected,
        });

    public void EmitDisconnected(string? errorName = null) =>
        EmitStatus(new RdpSessionStatus
        {
            State = RdpSessionState.Disconnected,
            ErrorName = errorName,
        });

    public void EmitFailed(
        Exception? failure = null,
        string? errorName = null) =>
        EmitStatus(new RdpSessionStatus
        {
            State = RdpSessionState.Failed,
            ErrorName = errorName,
            Failure = failure,
        });

    public void EmitStatus(RdpSessionStatus status)
    {
        ArgumentNullException.ThrowIfNull(status);
        State = status.State;
        StatusChanged?.Invoke(status);
    }

    public void EmitFrame(
        RdpFrameInfo frame,
        byte[]? frameBytes = null)
    {
        LatestFrame = frame;
        lock (_gate)
        {
            _frameBytes = frameBytes;
        }

        FrameUpdated?.Invoke(frame);
    }

    public void EmitFault(Exception exception, string context = "test", bool isClipboard = false)
    {
        ArgumentNullException.ThrowIfNull(exception);
        Faulted?.Invoke(new RdpSessionFault(exception, context) { IsClipboard = isClipboard });
    }

    public void EmitClipboardText(
        string text,
        ulong generation)
    {
        ClipboardFiles = null;
        ClipboardGeneration = generation;
        ClipboardTextReceived?.Invoke(new RdpClipboardText(
            generation,
            text));
    }

    public void EmitClipboardFiles(RdpClipboardFileList files)
    {
        ClipboardFiles = files;
        ClipboardGeneration = files.Generation;
        ClipboardFilesReceived?.Invoke(files);
    }

    public async ValueTask DisposeAsync()
    {
        DisposeCount++;
        lock (_gate)
        {
            var active = ++_activeDisposeCount;
            if (active > _maxConcurrentDisposeCount)
            {
                _maxConcurrentDisposeCount = active;
            }
        }

        try
        {
            if (DisposeDelay is { } delay)
            {
                await delay.ConfigureAwait(false);
            }

            while (true)
            {
                var remaining = Volatile.Read(ref _disposeFailuresRemaining);
                if (remaining <= 0)
                {
                    break;
                }

                if (Interlocked.CompareExchange(
                        ref _disposeFailuresRemaining,
                        remaining - 1,
                        remaining) == remaining)
                {
                    throw new InvalidOperationException(
                        "The fake RDP connection could not be released.");
                }
            }

            Interlocked.Exchange(ref _disposed, 1);
        }
        finally
        {
            lock (_gate)
            {
                _activeDisposeCount--;
            }
        }
    }
}

internal sealed record FakeRdpClipboardSaveCall(
    RdpClipboardFileList Files,
    string DestinationDirectory,
    RdpClipboardSaveOptions? Options);
