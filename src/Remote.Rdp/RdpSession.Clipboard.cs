using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using Remote.Rdp.Native;

namespace Remote.Rdp;

public sealed partial class RdpSession
{
    private RdpClipboardState _clipboardState = RdpClipboardState.Unavailable;
    private ulong _clipboardGeneration;
    private RdpClipboardFileList? _clipboardFiles;
    private ClipboardPublicationWaiter? _clipboardPublication;
    private RdpLocalClipboardFileSet? _clipboardLocalFiles;
    private RdpClipboardSaveOperation? _clipboardSave;
    private Channel<RdpNativeClipboardLocalFileRequest>? _clipboardRequests;
    private CancellationTokenSource? _clipboardWorkerCancellation;
    private Task? _clipboardWorker;

    public RdpClipboardState ClipboardState
    {
        get
        {
            lock (_gate)
            {
                return _clipboardState;
            }
        }
    }

    public ulong ClipboardGeneration
    {
        get
        {
            lock (_gate)
            {
                return _clipboardGeneration;
            }
        }
    }

    public RdpClipboardFileList? ClipboardFiles
    {
        get
        {
            lock (_gate)
            {
                return _clipboardFiles;
            }
        }
    }

    public event Action<RdpClipboardState>? ClipboardStateChanged;

    public event Action<RdpClipboardText>? ClipboardTextReceived;

    public event Action<RdpClipboardFileList>? ClipboardFilesReceived;

    public async Task<RdpClipboardPublicationResult> PublishClipboardTextAsync(
        string text,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(text);
        cancellationToken.ThrowIfCancellationRequested();
        var bytes = EncodeClipboardText(text);
        ClipboardPublicationWaiter? waiter = null;
        try
        {
            IRdpNativeSession native;
            lock (_gate)
            {
                var status = GetClipboardPublicationStatusLocked();
                if (status is not null)
                {
                    return new RdpClipboardPublicationResult(0, status.Value);
                }

                CancelLocalClipboardFilesLocked();
                waiter = new ClipboardPublicationWaiter(null);
                _clipboardPublication = waiter;
                native = EnterNativeCallLocked();
            }

            RdpNativeStatus nativeStatus;
            ulong revision = 0;
            try
            {
                nativeStatus = native.ClipboardPublishText(bytes, out revision);
            }
            finally
            {
                ExitNativeCall();
            }

            BindClipboardPublication(waiter, revision, nativeStatus);
            return await waiter.Completion.Task
                .WaitAsync(cancellationToken)
                .ConfigureAwait(false);
        }
        catch
        {
            AbandonClipboardPublication(waiter);
            throw;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    public async Task<RdpClipboardPublicationResult> PublishClipboardFilesAsync(
        IReadOnlyList<string> localPaths,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(localPaths);
        cancellationToken.ThrowIfCancellationRequested();
        var fileSet = await RdpLocalClipboardFileSet
            .CreateAsync(localPaths, cancellationToken)
            .ConfigureAwait(false);
        ClipboardPublicationWaiter? waiter = null;
        try
        {
            IRdpNativeSession native;
            lock (_gate)
            {
                var status = GetClipboardPublicationStatusLocked();
                if (status is not null)
                {
                    fileSet.Cancel();
                    return new RdpClipboardPublicationResult(0, status.Value);
                }

                EnsureClipboardWorkerLocked();
                CancelLocalClipboardFilesLocked();
                _clipboardLocalFiles = fileSet;
                waiter = new ClipboardPublicationWaiter(fileSet);
                _clipboardPublication = waiter;
                native = EnterNativeCallLocked();
            }

            RdpNativeStatus nativeStatus;
            ulong revision = 0;
            try
            {
                nativeStatus = native.ClipboardPublishFiles(fileSet.NativeFiles, out revision);
            }
            finally
            {
                ExitNativeCall();
            }

            BindClipboardPublication(waiter, revision, nativeStatus);
            return await waiter.Completion.Task
                .WaitAsync(cancellationToken)
                .ConfigureAwait(false);
        }
        catch
        {
            AbandonClipboardPublication(waiter);
            fileSet.Cancel();
            throw;
        }
    }

    public void CancelClipboardPublication()
    {
        ClipboardPublicationWaiter? waiter;
        lock (_gate)
        {
            if (_closing || _disposed || _cancelRequested || _terminal is not null)
            {
                return;
            }

            waiter = _clipboardPublication;
            _clipboardPublication = null;
            CancelLocalClipboardFilesLocked();
        }

        waiter?.FileSet?.Cancel();
        waiter?.Completion.TrySetResult(
            new RdpClipboardPublicationResult(
                waiter.Revision,
                RdpClipboardStatus.Cancelled));
    }

    private static byte[] EncodeClipboardText(string text)
    {
        byte[] bytes;
        try
        {
            bytes = new UTF8Encoding(false, true).GetBytes(text);
        }
        catch (EncoderFallbackException exception)
        {
            throw new ArgumentException(
                "Clipboard text must be valid UTF-16.",
                nameof(text),
                exception);
        }

        if (bytes.Length == 0 ||
            bytes.Length > RdpNativeConstants.MaxClipboardTextBytes ||
            text.Contains('\0', StringComparison.Ordinal))
        {
            CryptographicOperations.ZeroMemory(bytes);
            throw new ArgumentException(
                "Clipboard text is empty, contains NUL, or exceeds the supported size.",
                nameof(text));
        }

        return bytes;
    }

    private RdpClipboardStatus? GetClipboardPublicationStatusLocked()
    {
        if (_closing || _disposed || _cancelRequested || _terminal is not null)
        {
            return RdpClipboardStatus.Unavailable;
        }

        if (_clipboardState != RdpClipboardState.Ready)
        {
            return RdpClipboardStatus.Unavailable;
        }

        return _clipboardPublication is not null
            ? RdpClipboardStatus.Busy
            : null;
    }

    private void BindClipboardPublication(
        ClipboardPublicationWaiter waiter,
        ulong revision,
        RdpNativeStatus nativeStatus)
    {
        if (nativeStatus == RdpNativeStatus.Ok && revision == 0)
        {
            nativeStatus = RdpNativeStatus.InvalidArgument;
        }

        if (nativeStatus != RdpNativeStatus.Ok)
        {
            lock (_gate)
            {
                if (ReferenceEquals(_clipboardPublication, waiter))
                {
                    _clipboardPublication = null;
                    CancelLocalClipboardFilesLocked();
                }
            }

            waiter.FileSet?.Cancel();
            waiter.Completion.TrySetResult(
                new RdpClipboardPublicationResult(
                    revision,
                    MapClipboardStatus(nativeStatus)));
            return;
        }

        lock (_gate)
        {
            if (!ReferenceEquals(_clipboardPublication, waiter))
            {
                waiter.FileSet?.Cancel();
                return;
            }

            waiter.Revision = revision;
            if (waiter.FileSet is not null &&
                ReferenceEquals(_clipboardLocalFiles, waiter.FileSet))
            {
                waiter.FileSet.Bind(revision);
            }

            foreach (var early in waiter.EarlyPublications)
            {
                if (early.Revision == revision)
                {
                    CompleteClipboardPublicationLocked(waiter, early.Status);
                    break;
                }
            }
        }
    }

    private void CompleteClipboardPublicationLocked(
        ClipboardPublicationWaiter waiter,
        int nativeStatus)
    {
        if (!ReferenceEquals(_clipboardPublication, waiter))
        {
            return;
        }

        _clipboardPublication = null;
        var status = MapClipboardStatus(nativeStatus);
        if (status != RdpClipboardStatus.Ok &&
            waiter.FileSet is not null &&
            ReferenceEquals(_clipboardLocalFiles, waiter.FileSet))
        {
            CancelLocalClipboardFilesLocked();
        }

        waiter.Completion.TrySetResult(
            new RdpClipboardPublicationResult(waiter.Revision, status));
    }

    private void AbandonClipboardPublication(ClipboardPublicationWaiter? waiter)
    {
        if (waiter is null)
        {
            return;
        }

        lock (_gate)
        {
            if (ReferenceEquals(_clipboardPublication, waiter))
            {
                _clipboardPublication = null;
                CancelLocalClipboardFilesLocked();
            }
        }

        waiter.FileSet?.Cancel();
    }

    private void HandleClipboardPublication(RdpNativeClipboardPublication value)
    {
        using var scope = RdpCallbackContext.Enter();
        try
        {
            lock (_gate)
            {
                if (_closing ||
                    _disposed ||
                    _cancelRequested ||
                    _terminal is not null ||
                    _clipboardPublication is not { } waiter)
                {
                    return;
                }

                if (waiter.Revision == 0)
                {
                    waiter.EarlyPublications.Add(value);
                    return;
                }

                if (value.Revision == waiter.Revision)
                {
                    CompleteClipboardPublicationLocked(waiter, value.Status);
                }
            }
        }
        catch (Exception exception)
        {
            RecordCallbackFailure(exception, "clipboard publication callback", true);
        }
    }

    private void HandleClipboardState(RdpNativeClipboardState value)
    {
        using var scope = RdpCallbackContext.Enter();
        try
        {
            var state = value switch
            {
                RdpNativeClipboardState.Unavailable => RdpClipboardState.Unavailable,
                RdpNativeClipboardState.Ready => RdpClipboardState.Ready,
                RdpNativeClipboardState.Disconnected => RdpClipboardState.Disconnected,
                _ => throw new RdpBridgeException(
                    RdpBridgeFailureKind.Callback,
                    "The native RDP clipboard state is not supported.")
            };
            var changed = false;
            lock (_gate)
            {
                if (_closing ||
                    _disposed ||
                    _cancelRequested ||
                    _terminal is not null)
                {
                    return;
                }

                if (_clipboardState != state)
                {
                    _clipboardState = state;
                    changed = true;
                }

                if (state != RdpClipboardState.Ready)
                {
                    InvalidateClipboardLocked(RdpClipboardStatus.Unavailable, state);
                }
            }

            if (changed)
            {
                var failure = DispatchClipboardState(state);
                if (failure is not null)
                {
                    RaiseClipboardCallbackFault(failure, "clipboard state callback");
                }
            }
        }
        catch (Exception exception)
        {
            RecordCallbackFailure(exception, "clipboard state callback", true);
        }
    }

    private void HandleClipboardText(RdpNativeClipboardText value)
    {
        using var scope = RdpCallbackContext.Enter();
        try
        {
            RdpClipboardText text;
            lock (_gate)
            {
                if (!ObserveClipboardGenerationLocked(value.Generation) ||
                    value.Status != (int)RdpNativeStatus.Ok)
                {
                    return;
                }

                text = new RdpClipboardText(value.Generation, value.Text);
            }

            var failure = DispatchClipboardText(text);
            if (failure is not null)
            {
                RaiseClipboardCallbackFault(failure, "clipboard text callback");
            }
        }
        catch (Exception exception)
        {
            RecordCallbackFailure(exception, "clipboard text callback", true);
        }
    }

    private void HandleClipboardFiles(RdpNativeClipboardFileList value)
    {
        using var scope = RdpCallbackContext.Enter();
        try
        {
            lock (_gate)
            {
                if (!ObserveClipboardGenerationLocked(value.Generation))
                {
                    return;
                }

                if (value.Status != (int)RdpNativeStatus.Ok)
                {
                    _clipboardFiles = null;
                    return;
                }
            }

            var files = new RdpClipboardFile[value.Files.Count];
            for (var index = 0; index < files.Length; index++)
            {
                var file = value.Files[index];
                if (!RdpClipboardPathRules.TryNormalizeRelative(
                        file.Name,
                        out var relativePath))
                {
                    throw new RdpBridgeException(
                        RdpBridgeFailureKind.Callback,
                        "The native RDP clipboard file path is invalid.");
                }

                files[index] = new RdpClipboardFile(
                    file.ListIndex,
                    relativePath,
                    (file.Flags & RdpNativeConstants.ClipboardFileDirectory) != 0,
                    (file.Flags & RdpNativeConstants.ClipboardFileSizeKnown) != 0,
                    file.FileSize);
            }

            RdpClipboardFileList list;
            lock (_gate)
            {
                if (_closing ||
                    _disposed ||
                    _cancelRequested ||
                    _terminal is not null ||
                    _clipboardState != RdpClipboardState.Ready ||
                    value.Generation != _clipboardGeneration)
                {
                    return;
                }

                list = new RdpClipboardFileList(value.Generation, files);
                _clipboardFiles = list;
            }

            var failure = DispatchClipboardFiles(list);
            if (failure is not null)
            {
                RaiseClipboardCallbackFault(failure, "clipboard file callback");
            }
        }
        catch (Exception exception)
        {
            RecordCallbackFailure(exception, "clipboard file callback", true);
        }
    }

    private bool ObserveClipboardGenerationLocked(ulong generation)
    {
        if (_closing ||
            _disposed ||
            _cancelRequested ||
            _terminal is not null ||
            _clipboardState != RdpClipboardState.Ready ||
            generation == 0 ||
            generation < _clipboardGeneration)
        {
            return false;
        }

        if (generation > _clipboardGeneration)
        {
            _clipboardGeneration = generation;
            _clipboardFiles = null;
            CancelClipboardSaveLocked(RdpClipboardSaveFailure.StaleGeneration);
        }

        return true;
    }

    private void HandleClipboardLocalFileRequest(
        RdpNativeClipboardLocalFileRequest request)
    {
        using var scope = RdpCallbackContext.Enter();
        try
        {
            ChannelWriter<RdpNativeClipboardLocalFileRequest> writer;
            lock (_gate)
            {
                if (_closing ||
                    _disposed ||
                    _cancelRequested ||
                    _terminal is not null ||
                    _clipboardState != RdpClipboardState.Ready)
                {
                    return;
                }

                EnsureClipboardWorkerLocked();
                writer = _clipboardRequests!.Writer;
            }

            if (!writer.TryWrite(request))
            {
                throw new RdpBridgeException(
                    RdpBridgeFailureKind.Callback,
                    "The managed RDP clipboard request queue is closed.");
            }
        }
        catch (Exception exception)
        {
            RecordCallbackFailure(exception, "clipboard file request callback", true);
        }
    }

    private void HandleClipboardRemoteFileContents(
        RdpNativeClipboardRemoteFileChunk chunk)
    {
        using var scope = RdpCallbackContext.Enter();
        try
        {
            RdpClipboardSaveOperation? save;
            lock (_gate)
            {
                if (_closing ||
                    _disposed ||
                    _cancelRequested ||
                    _terminal is not null ||
                    _clipboardState != RdpClipboardState.Ready ||
                    _clipboardSave is null ||
                    chunk.Generation != _clipboardGeneration)
                {
                    return;
                }

                save = _clipboardSave;
            }

            save.AcceptChunk(chunk);
        }
        catch (Exception exception)
        {
            RecordCallbackFailure(exception, "clipboard remote file callback", true);
        }
    }

    private void InvalidateClipboardLocked(
        RdpClipboardStatus status,
        RdpClipboardState state = RdpClipboardState.Disconnected)
    {
        _clipboardState = state;
        _clipboardGeneration = 0;
        _clipboardFiles = null;
        CancelLocalClipboardFilesLocked();
        CancelClipboardSaveLocked(
            status == RdpClipboardStatus.Cancelled
                ? RdpClipboardSaveFailure.Canceled
                : RdpClipboardSaveFailure.Unavailable);
        if (_clipboardPublication is { } waiter)
        {
            _clipboardPublication = null;
            waiter.Completion.TrySetResult(
                new RdpClipboardPublicationResult(waiter.Revision, status));
        }
    }

    private void CancelLocalClipboardFilesLocked()
    {
        var fileSet = _clipboardLocalFiles;
        _clipboardLocalFiles = null;
        fileSet?.Cancel();
    }

    private void CancelClipboardSaveLocked(RdpClipboardSaveFailure failure)
    {
        var save = _clipboardSave;
        save?.Cancel(failure);
    }

    private void EnsureClipboardWorkerLocked()
    {
        if (_clipboardRequests is not null)
        {
            return;
        }

        var channel = Channel.CreateUnbounded<RdpNativeClipboardLocalFileRequest>(
            new UnboundedChannelOptions
            {
                AllowSynchronousContinuations = false,
                SingleReader = true,
                SingleWriter = false
            });
        var cancellation = new CancellationTokenSource();
        _clipboardRequests = channel;
        _clipboardWorkerCancellation = cancellation;
        _clipboardWorker = Task.Run(
            () => RunClipboardWorkerAsync(channel.Reader, cancellation.Token));
    }

    private async Task StopClipboardWorkerAsync()
    {
        Channel<RdpNativeClipboardLocalFileRequest>? channel;
        CancellationTokenSource? cancellation;
        Task? worker;
        RdpClipboardSaveOperation? save;
        lock (_gate)
        {
            save = _clipboardSave;
            InvalidateClipboardLocked(RdpClipboardStatus.Cancelled);
            channel = _clipboardRequests;
            cancellation = _clipboardWorkerCancellation;
            worker = _clipboardWorker;
            _clipboardRequests = null;
            _clipboardWorkerCancellation = null;
            _clipboardWorker = null;
        }

        cancellation?.Cancel();
        channel?.Writer.TryComplete();
        if (worker is not null)
        {
            await worker.ConfigureAwait(false);
        }

        if (save is not null)
        {
            await save.Completion.ConfigureAwait(false);
        }

        cancellation?.Dispose();
    }

    private async Task RunClipboardWorkerAsync(
        ChannelReader<RdpNativeClipboardLocalFileRequest> reader,
        CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var request in reader
                               .ReadAllAsync(cancellationToken)
                               .ConfigureAwait(false))
            {
                try
                {
                    await ProcessClipboardFileRequestAsync(request, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception exception)
                {
                    RaiseFault(exception, "clipboard file worker");
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private async Task ProcessClipboardFileRequestAsync(
        RdpNativeClipboardLocalFileRequest request,
        CancellationToken sessionCancellation)
    {
        RdpLocalClipboardFileSet? fileSet;
        lock (_gate)
        {
            if (_closing ||
                _disposed ||
                _cancelRequested ||
                _terminal is not null ||
                _clipboardState != RdpClipboardState.Ready)
            {
                return;
            }

            fileSet = _clipboardLocalFiles;
        }

        if (fileSet is null)
        {
            await RespondClipboardLocalFileFailureAsync(
                    request,
                    RdpClipboardStatus.StaleGeneration,
                    sessionCancellation)
                .ConfigureAwait(false);
            return;
        }

        try
        {
            await fileSet.Binding.Task.WaitAsync(sessionCancellation).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (
            sessionCancellation.IsCancellationRequested ||
            fileSet.Cancellation.IsCancellationRequested)
        {
            if (!sessionCancellation.IsCancellationRequested)
            {
                await RespondClipboardLocalFileFailureAsync(
                        request,
                        RdpClipboardStatus.StaleGeneration,
                        CancellationToken.None)
                    .ConfigureAwait(false);
            }

            return;
        }
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(
            sessionCancellation,
            fileSet.Cancellation.Token);
        var cancellationToken = cancellation.Token;
        if (request.Generation != fileSet.Revision ||
            !fileSet.TryGetEntry(request.ListIndex, out var entry))
        {
            await RespondClipboardLocalFileFailureAsync(
                    request,
                    RdpClipboardStatus.StaleGeneration,
                    sessionCancellation)
                .ConfigureAwait(false);
            return;
        }

        try
        {
            if (!entry.MatchesCurrentMetadata())
            {
                await RespondClipboardLocalFileFailureAsync(
                        request,
                        RdpClipboardStatus.FormatUnavailable,
                        sessionCancellation)
                    .ConfigureAwait(false);
                return;
            }

            if (request.Kind == RdpNativeClipboardContentsKind.Size)
            {
                var responded = await RespondClipboardLocalFileAsync(
                        fileSet,
                        request,
                        entry.Size,
                        ReadOnlyMemory<byte>.Empty,
                        cancellationToken)
                    .ConfigureAwait(false);
                if (!responded && !sessionCancellation.IsCancellationRequested)
                {
                    await RespondClipboardLocalFileFailureAsync(
                            request,
                            RdpClipboardStatus.StaleGeneration,
                            CancellationToken.None)
                        .ConfigureAwait(false);
                }

                return;
            }

            if (entry.IsDirectory ||
                request.Offset > entry.Size ||
                request.Length > entry.Size - request.Offset)
            {
                await RespondClipboardLocalFileFailureAsync(
                        request,
                        RdpClipboardStatus.FormatUnavailable,
                        sessionCancellation)
                    .ConfigureAwait(false);
                return;
            }

            var data = new byte[request.Length];
            var read = 0;
            await using (var stream = new FileStream(
                             entry.FullPath,
                             FileMode.Open,
                             FileAccess.Read,
                             FileShare.Read,
                             64 * 1024,
                             FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                while (read < data.Length)
                {
                    var count = await RandomAccess.ReadAsync(
                            stream.SafeFileHandle,
                            data.AsMemory(read),
                            checked((long)request.Offset + read),
                            cancellationToken)
                        .ConfigureAwait(false);
                    if (count == 0)
                    {
                        throw new EndOfStreamException(
                            "The local clipboard file ended before the requested range.");
                    }

                    read += count;
                }
            }

            if (!entry.MatchesCurrentMetadata())
            {
                await RespondClipboardLocalFileFailureAsync(
                        request,
                        RdpClipboardStatus.StaleGeneration,
                        sessionCancellation)
                    .ConfigureAwait(false);
                return;
            }

            var rangeResponded = await RespondClipboardLocalFileAsync(
                    fileSet,
                    request,
                    entry.Size,
                    data,
                    cancellationToken)
                .ConfigureAwait(false);
            if (!rangeResponded && !sessionCancellation.IsCancellationRequested)
            {
                await RespondClipboardLocalFileFailureAsync(
                        request,
                        RdpClipboardStatus.StaleGeneration,
                        CancellationToken.None)
                    .ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (!sessionCancellation.IsCancellationRequested)
            {
                await RespondClipboardLocalFileFailureAsync(
                        request,
                        RdpClipboardStatus.StaleGeneration,
                        CancellationToken.None)
                    .ConfigureAwait(false);
            }

            return;
        }
        catch
        {
            await RespondClipboardLocalFileFailureAsync(
                    request,
                    RdpClipboardStatus.FormatUnavailable,
                    sessionCancellation)
                .ConfigureAwait(false);
        }
    }

    private Task RespondClipboardLocalFileFailureAsync(
        RdpNativeClipboardLocalFileRequest request,
        RdpClipboardStatus status,
        CancellationToken cancellationToken) =>
        RespondClipboardLocalFileAsync(
            null,
            request,
            0,
            ReadOnlyMemory<byte>.Empty,
            cancellationToken,
            status);

    private Task<bool> RespondClipboardLocalFileAsync(
        RdpLocalClipboardFileSet? fileSet,
        RdpNativeClipboardLocalFileRequest request,
        ulong fileSize,
        ReadOnlyMemory<byte> data,
        CancellationToken cancellationToken,
        RdpClipboardStatus status = RdpClipboardStatus.Ok)
    {
        IRdpNativeSession native;
        lock (_gate)
        {
            if (cancellationToken.IsCancellationRequested ||
                _closing ||
                _disposed ||
                _cancelRequested ||
                _terminal is not null ||
                _clipboardState != RdpClipboardState.Ready ||
                (status == RdpClipboardStatus.Ok &&
                 (fileSet is null ||
                  !ReferenceEquals(_clipboardLocalFiles, fileSet) ||
                  fileSet.Revision != request.Generation)))
            {
                return Task.FromResult(false);
            }

            native = EnterNativeCallLocked();
        }

        RdpNativeStatus nativeStatus;
        try
        {
            nativeStatus = native.ClipboardRespondLocalFile(
                new RdpNativeClipboardLocalFileResponse(
                    request.Generation,
                    request.StreamId,
                    status == RdpClipboardStatus.Ok
                        ? RdpNativeStatus.Ok
                        : RdpNativeStatus.ClipboardFormatUnavailable,
                    fileSize,
                    data));
        }
        finally
        {
            ExitNativeCall();
        }

        if (nativeStatus is not RdpNativeStatus.Ok and
            not RdpNativeStatus.InvalidArgument and
            not RdpNativeStatus.StaleClipboardGeneration and
            not RdpNativeStatus.InvalidState)
        {
            RaiseFault(
                new RdpBridgeException(
                    RdpBridgeFailureKind.Callback,
                    "The native RDP clipboard file response could not be delivered.",
                    (int)nativeStatus),
                "clipboard file response");
        }

        return Task.FromResult(true);
    }

    private Exception? DispatchClipboardState(RdpClipboardState state)
    {
        Exception? failure = null;
        var handlers = ClipboardStateChanged;
        if (handlers is null)
        {
            return null;
        }

        foreach (Action<RdpClipboardState> handler in handlers.GetInvocationList())
        {
            try
            {
                handler(state);
            }
            catch (Exception exception)
            {
                failure ??= exception;
            }
        }

        return failure;
    }

    private Exception? DispatchClipboardText(RdpClipboardText text)
    {
        Exception? failure = null;
        var handlers = ClipboardTextReceived;
        if (handlers is null)
        {
            return null;
        }

        foreach (Action<RdpClipboardText> handler in handlers.GetInvocationList())
        {
            try
            {
                handler(text);
            }
            catch (Exception exception)
            {
                failure ??= exception;
            }
        }

        return failure;
    }

    private Exception? DispatchClipboardFiles(RdpClipboardFileList files)
    {
        Exception? failure = null;
        var handlers = ClipboardFilesReceived;
        if (handlers is null)
        {
            return null;
        }

        foreach (Action<RdpClipboardFileList> handler in handlers.GetInvocationList())
        {
            try
            {
                handler(files);
            }
            catch (Exception exception)
            {
                failure ??= exception;
            }
        }

        return failure;
    }

    private void RaiseClipboardCallbackFault(Exception exception, string context)
    {
        RaiseFault(
            exception is RdpBridgeException
            {
                Kind: RdpBridgeFailureKind.Callback
            }
                ? exception
                : new RdpBridgeException(
                    RdpBridgeFailureKind.Callback,
                    "A managed RDP clipboard observer failed.",
                    innerException: exception),
            context);
    }

    private static RdpClipboardStatus MapClipboardStatus(RdpNativeStatus status) =>
        status switch
        {
            RdpNativeStatus.Ok => RdpClipboardStatus.Ok,
            RdpNativeStatus.Cancelled => RdpClipboardStatus.Cancelled,
            RdpNativeStatus.QueueFull => RdpClipboardStatus.Busy,
            RdpNativeStatus.ClipboardUnavailable => RdpClipboardStatus.Unavailable,
            RdpNativeStatus.ClipboardFormatUnavailable =>
                RdpClipboardStatus.FormatUnavailable,
            RdpNativeStatus.ClipboardRemoteRejected =>
                RdpClipboardStatus.RemoteRejected,
            RdpNativeStatus.StaleClipboardGeneration =>
                RdpClipboardStatus.StaleGeneration,
            RdpNativeStatus.ClipboardFileTooLarge =>
                RdpClipboardStatus.FileTooLarge,
            RdpNativeStatus.ClipboardRequestLimit =>
                RdpClipboardStatus.RequestLimit,
            _ => RdpClipboardStatus.NativeFailure
        };

    private static RdpClipboardStatus MapClipboardStatus(int status) =>
        Enum.IsDefined(typeof(RdpNativeStatus), status)
            ? MapClipboardStatus((RdpNativeStatus)status)
            : RdpClipboardStatus.NativeFailure;

    private sealed class ClipboardPublicationWaiter(
        RdpLocalClipboardFileSet? fileSet)
    {
        internal RdpLocalClipboardFileSet? FileSet { get; } = fileSet;

        internal TaskCompletionSource<RdpClipboardPublicationResult> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal ulong Revision { get; set; }

        internal List<RdpNativeClipboardPublication> EarlyPublications { get; } = [];
    }
}

internal sealed class RdpLocalClipboardFileSet
{
    private RdpLocalClipboardFileSet(
        RdpLocalClipboardEntry[] entries,
        RdpNativeClipboardPublishFile[] nativeFiles)
    {
        Entries = entries;
        NativeFiles = nativeFiles;
    }

    internal ulong Revision { get; private set; }

    internal RdpLocalClipboardEntry[] Entries { get; }

    internal RdpNativeClipboardPublishFile[] NativeFiles { get; }

    internal TaskCompletionSource Binding { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal CancellationTokenSource Cancellation { get; } = new();

    internal static async ValueTask<RdpLocalClipboardFileSet> CreateAsync(
        IReadOnlyList<string> localPaths,
        CancellationToken cancellationToken)
    {
        return await Task.Run(
            () => Create(localPaths, cancellationToken),
            cancellationToken).ConfigureAwait(false);
    }

    internal static RdpLocalClipboardFileSet Create(
        IReadOnlyList<string> localPaths,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(localPaths);
        if (localPaths.Count == 0)
        {
            throw new ArgumentException(
                "At least one local clipboard path is required.",
                nameof(localPaths));
        }

        cancellationToken.ThrowIfCancellationRequested();
        var entries = new List<RdpLocalClipboardEntry>();
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var localPath in localPaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ValidateSelectedPath(localPath);
            var fullPath = Path.GetFullPath(localPath);
            ValidateSelectedFullPath(fullPath);
            AddSelectedPath(fullPath, entries, paths, cancellationToken);
        }

        cancellationToken.ThrowIfCancellationRequested();
        entries.Sort((left, right) =>
            StringComparer.OrdinalIgnoreCase.Compare(
                left.RelativePath,
                right.RelativePath));
        var totalBytes = 0UL;
        foreach (var entry in entries)
        {
            if (entry.IsDirectory)
            {
                continue;
            }

            if (entry.Size >
                RdpNativeConstants.MaxClipboardTotalBytes - totalBytes)
            {
                throw new IOException(
                    "The local clipboard selection exceeds the supported total size.");
            }

            totalBytes += entry.Size;
        }

        var normalized = new RdpLocalClipboardEntry[entries.Count];
        var files = new RdpNativeClipboardPublishFile[entries.Count];
        for (var index = 0; index < entries.Count; index++)
        {
            var entry = entries[index] with { ListIndex = (uint)index };
            normalized[index] = entry;
            files[index] = new RdpNativeClipboardPublishFile(
                entry.IsDirectory
                    ? RdpNativeConstants.ClipboardFileDirectory
                    : RdpNativeConstants.ClipboardFileSizeKnown,
                entry.Size,
                entry.RelativePath);
        }

        return new RdpLocalClipboardFileSet(normalized, files);
    }

    internal void Bind(ulong revision)
    {
        Revision = revision;
        Binding.TrySetResult();
    }

    internal void Cancel()
    {
        Cancellation.Cancel();
        Binding.TrySetCanceled(Cancellation.Token);
    }

    internal bool TryGetEntry(uint listIndex, out RdpLocalClipboardEntry entry)
    {
        if (listIndex >= Entries.Length)
        {
            entry = default;
            return false;
        }

        entry = Entries[listIndex];
        return true;
    }

    private static void AddSelectedPath(
        string fullPath,
        List<RdpLocalClipboardEntry> entries,
        HashSet<string> paths,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(fullPath));
        if (string.IsNullOrEmpty(name))
        {
            throw new ArgumentException(
                "A root directory cannot be published as a clipboard item.",
                nameof(fullPath));
        }

        var attributes = File.GetAttributes(fullPath);
        if ((attributes & FileAttributes.ReparsePoint) != 0)
        {
            throw new IOException("Reparse points cannot be published to the clipboard.");
        }

        if ((attributes & FileAttributes.Directory) == 0)
        {
            AddFile(fullPath, name, entries, paths);
            return;
        }

        AddDirectory(fullPath, name, entries, paths);
        foreach (var child in EnumerateSortedEntries(fullPath, cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            AddChildPath(
                child,
                name,
                entries,
                paths,
                cancellationToken);
        }
    }

    private static void AddChildPath(
        string childFullPath,
        string parentRelativePath,
        List<RdpLocalClipboardEntry> entries,
        HashSet<string> paths,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var name = Path.GetFileName(childFullPath);
        var relativePath = $"{parentRelativePath}\\{name}";
        var attributes = File.GetAttributes(childFullPath);
        if ((attributes & FileAttributes.ReparsePoint) != 0)
        {
            return;
        }

        if ((attributes & FileAttributes.Directory) != 0)
        {
            AddDirectory(childFullPath, relativePath, entries, paths);
            foreach (var child in EnumerateSortedEntries(
                         childFullPath,
                         cancellationToken))
            {
                cancellationToken.ThrowIfCancellationRequested();
                AddChildPath(
                    child,
                    relativePath,
                    entries,
                    paths,
                    cancellationToken);
            }

            return;
        }

        AddFile(childFullPath, relativePath, entries, paths);
    }

    private static List<string> EnumerateSortedEntries(
        string fullPath,
        CancellationToken cancellationToken)
    {
        var children = new List<string>();
        foreach (var child in Directory.EnumerateFileSystemEntries(fullPath))
        {
            cancellationToken.ThrowIfCancellationRequested();
            children.Add(child);
        }

        children.Sort(StringComparer.OrdinalIgnoreCase);
        return children;
    }

    private static void AddDirectory(
        string fullPath,
        string relativePath,
        List<RdpLocalClipboardEntry> entries,
        HashSet<string> paths)
    {
        AddEntry(
            new RdpLocalClipboardEntry(
                0,
                NormalizeRelativePath(relativePath),
                fullPath,
                true,
                0,
                default,
                default),
            entries,
            paths);
    }

    private static void AddFile(
        string fullPath,
        string relativePath,
        List<RdpLocalClipboardEntry> entries,
        HashSet<string> paths)
    {
        var file = new FileInfo(fullPath);
        if (file.Length >= (long)RdpNativeConstants.MaxClipboardFileBytes)
        {
            throw new IOException(
                "A local clipboard file is at or above the supported size limit.");
        }

        AddEntry(
            new RdpLocalClipboardEntry(
                0,
                NormalizeRelativePath(relativePath),
                fullPath,
                false,
                (ulong)file.Length,
                file.CreationTimeUtc,
                file.LastWriteTimeUtc),
            entries,
            paths);
    }

    private static void AddEntry(
        RdpLocalClipboardEntry entry,
        List<RdpLocalClipboardEntry> entries,
        HashSet<string> paths)
    {
        if (entries.Count >= RdpNativeConstants.MaxClipboardFileCount)
        {
            throw new IOException(
                "The local clipboard selection exceeds the supported item count.");
        }

        if (!paths.Add(entry.RelativePath))
        {
            throw new IOException(
                "The local clipboard selection contains duplicate relative paths.");
        }

        entries.Add(entry);
    }

    private static string NormalizeRelativePath(string value)
    {
        if (!RdpClipboardPathRules.TryNormalizeRelative(value, out var normalized))
        {
            throw new IOException(
                "A local clipboard path cannot be represented safely.");
        }

        return normalized;
    }

    private static void ValidateSelectedPath(string localPath)
    {
        if (string.IsNullOrWhiteSpace(localPath))
        {
            throw new ArgumentException(
                "A local clipboard path cannot be empty.",
                nameof(localPath));
        }

        foreach (var character in localPath)
        {
            if (char.IsControl(character))
            {
                throw new IOException(
                    "A local clipboard path cannot contain control characters.");
            }
        }

        if (!Path.IsPathFullyQualified(localPath))
        {
            throw new IOException(
                "A local clipboard path must be absolute.");
        }
    }

    private static void ValidateSelectedFullPath(string fullPath)
    {
        if (fullPath.StartsWith(@"\\?\", StringComparison.Ordinal) ||
            fullPath.StartsWith(@"\\.\", StringComparison.Ordinal))
        {
            throw new IOException(
                "Device paths cannot be published to the clipboard.");
        }

        if (OperatingSystem.IsWindows())
        {
            var rootLength = Path.GetPathRoot(fullPath)?.Length ?? 0;
            if (rootLength == 0 ||
                fullPath.IndexOf(':', rootLength) >= 0)
            {
                throw new IOException(
                    "Alternate data streams cannot be published to the clipboard.");
            }
        }

        if (Path.GetDirectoryName(
                Path.TrimEndingDirectorySeparator(fullPath)) is null)
        {
            throw new ArgumentException(
                "A root directory cannot be published as a clipboard item.",
                nameof(fullPath));
        }
    }
}

internal readonly record struct RdpLocalClipboardEntry(
    uint ListIndex,
    string RelativePath,
    string FullPath,
    bool IsDirectory,
    ulong Size,
    DateTime CreationTimeUtc,
    DateTime LastWriteTimeUtc)
{
    internal bool MatchesCurrentMetadata()
    {
        if (IsDirectory)
        {
            return Directory.Exists(FullPath) &&
                (File.GetAttributes(FullPath) & FileAttributes.ReparsePoint) == 0;
        }

        var file = new FileInfo(FullPath);
        return file.Exists &&
            (file.Attributes & FileAttributes.ReparsePoint) == 0 &&
            file.Length >= 0 &&
            (ulong)file.Length == Size &&
            file.CreationTimeUtc == CreationTimeUtc &&
            file.LastWriteTimeUtc == LastWriteTimeUtc;
    }
}

internal static class RdpClipboardPathRules
{
    private static readonly HashSet<string> ReservedNames =
        new(StringComparer.OrdinalIgnoreCase)
        {
            "CON",
            "PRN",
            "AUX",
            "NUL",
            "CONIN$",
            "CONOUT$",
            "CLOCK$"
        };

    internal static bool TryNormalizeRelative(string value, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrEmpty(value) ||
            value.Length >= RdpNativeConstants.MaxClipboardNameChars ||
            value[0] is '\\' or '/' ||
            Path.IsPathRooted(value))
        {
            return false;
        }

        var parts = value.Split(['\\', '/'], StringSplitOptions.None);
        if (parts.Length == 0)
        {
            return false;
        }

        for (var index = 0; index < parts.Length; index++)
        {
            var part = parts[index];
            if (!IsValidComponent(part))
            {
                return false;
            }
        }

        normalized = string.Join('\\', parts);
        return true;
    }

    private static bool IsValidComponent(string value)
    {
        if (value.Length == 0 ||
            value.Length > 255 ||
            value is "." or ".." ||
            value[^1] is ' ' or '.')
        {
            return false;
        }

        var deviceStem = DeviceStem(value);
        if (ReservedNames.Contains(deviceStem) ||
            IsReservedPortName(deviceStem))
        {
            return false;
        }

        foreach (var character in value)
        {
            if (character < 0x20 || character is ':' or '*' or '?' or '"' or '<' or '>' or '|')
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsReservedPortName(string value)
    {
        if (value.Length != 4 ||
            !(value.StartsWith("COM", StringComparison.OrdinalIgnoreCase) ||
              value.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        return value[3] is
            >= '1' and <= '9' or
            '¹' or
            '²' or
            '³';
    }

    private static string DeviceStem(string value)
    {
        var separator = value.IndexOf('.');
        var stem = separator < 0 ? value : value[..separator];
        return stem.TrimEnd(' ', '.');
    }
}
