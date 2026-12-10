using Remote.Rdp.Native;

namespace Remote.Rdp;

public sealed partial class RdpSession
{
    public Task<RdpClipboardSaveResult> SaveClipboardFilesAsync(
        RdpClipboardFileList files,
        string destinationDirectory,
        RdpClipboardSaveOptions? options = null,
        IProgress<RdpClipboardSaveProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationDirectory);
        options ??= new RdpClipboardSaveOptions();
        if (!Enum.IsDefined(options.ConflictPolicy))
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                options.ConflictPolicy,
                "The clipboard conflict policy is not supported.");
        }

        if (options.RequestTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                options.RequestTimeout,
                "The clipboard request timeout must be positive.");
        }

        var snapshot = RdpClipboardSaveSnapshot.Create(files);
        var destination = Path.TrimEndingDirectorySeparator(
            Path.GetFullPath(destinationDirectory));
        if (!Directory.Exists(destination))
        {
            throw new DirectoryNotFoundException(
                "The clipboard save destination directory does not exist.");
        }

        RdpClipboardSaveOperation operation;
        lock (_gate)
        {
            var failure = GetClipboardSaveStartFailureLocked(
                files.Generation,
                snapshot.Files);
            if (failure is { } value)
            {
                return Task.FromResult(
                    new RdpClipboardSaveResult(
                        files.Generation,
                        RdpClipboardSaveState.Failed,
                        value,
                        []));
            }

            operation = new RdpClipboardSaveOperation(
                this,
                snapshot.Files,
                files.Generation,
                destination,
                options.ConflictPolicy,
                options.RequestTimeout,
                progress,
                cancellationToken);
            _clipboardSave = operation;
        }

        return RunClipboardSaveAsync(operation);
    }

    private RdpClipboardSaveFailure? GetClipboardSaveStartFailureLocked(
        ulong generation,
        RdpClipboardFile[] files)
    {
        if (_closing || _disposed || _cancelRequested || _terminal is not null)
        {
            return RdpClipboardSaveFailure.Unavailable;
        }

        if (_clipboardState != RdpClipboardState.Ready)
        {
            return RdpClipboardSaveFailure.Unavailable;
        }

        if (_clipboardSave is not null)
        {
            return RdpClipboardSaveFailure.Busy;
        }

        if (generation == 0 ||
            generation != _clipboardGeneration ||
            _clipboardFiles is not { } current ||
            !RdpClipboardSaveSnapshot.Matches(files, current.Files))
        {
            return RdpClipboardSaveFailure.StaleGeneration;
        }

        return null;
    }

    private async Task<RdpClipboardSaveResult> RunClipboardSaveAsync(
        RdpClipboardSaveOperation operation)
    {
        RdpClipboardSaveResult? result = null;
        try
        {
            result = await operation.ExecuteAsync().ConfigureAwait(false);
            return result;
        }
        catch (Exception exception)
        {
            result = operation.CreateUnexpectedFailure();
            RaiseFault(exception, "clipboard save");
            return result;
        }
        finally
        {
            CancelClipboardSaveNativeRequests(operation);
            lock (_gate)
            {
                if (ReferenceEquals(_clipboardSave, operation))
                {
                    _clipboardSave = null;
                }
            }

            operation.Complete(result!);
        }
    }

    private void CancelClipboardSaveNativeRequests(
        RdpClipboardSaveOperation operation)
    {
        IRdpNativeSession native;
        lock (_gate)
        {
            if (_disposed ||
                _closing ||
                _cancelRequested ||
                _terminal is not null ||
                _clipboardState != RdpClipboardState.Ready ||
                _clipboardGeneration != operation.Generation ||
                !ReferenceEquals(_clipboardSave, operation))
            {
                return;
            }

            native = EnterNativeCallLocked();
        }

        try
        {
            _ = native.ClipboardCancelFileContents(
                new RdpNativeClipboardCancelRequest(
                    RdpNativeConstants.ClipboardCancelAll,
                    operation.Generation,
                    0));
        }
        catch (Exception exception) when (!operation.IsCompleted)
        {
            RaiseFault(exception, "clipboard save cancellation");
        }
        finally
        {
            ExitNativeCall();
        }
    }

    private RdpNativeStatus RequestClipboardRemoteFile(
        RdpClipboardSaveOperation operation,
        RdpNativeClipboardLocalFileRequest request)
    {
        IRdpNativeSession native;
        lock (_gate)
        {
            if (_closing ||
                _disposed ||
                _cancelRequested ||
                _terminal is not null ||
                _clipboardState != RdpClipboardState.Ready ||
                !ReferenceEquals(_clipboardSave, operation))
            {
                return RdpNativeStatus.ClipboardUnavailable;
            }

            if (_clipboardGeneration != request.Generation)
            {
                return RdpNativeStatus.StaleClipboardGeneration;
            }

            native = EnterNativeCallLocked();
        }

        try
        {
            return native.ClipboardRequestRemoteFile(request);
        }
        finally
        {
            ExitNativeCall();
        }
    }

    private void CancelClipboardRemoteFileContents(
        ulong generation,
        uint streamId)
    {
        IRdpNativeSession native;
        lock (_gate)
        {
            if (_disposed ||
                _closing ||
                _cancelRequested ||
                _terminal is not null ||
                _clipboardState != RdpClipboardState.Ready ||
                _clipboardGeneration != generation)
            {
                return;
            }

            native = EnterNativeCallLocked();
        }

        try
        {
            _ = native.ClipboardCancelFileContents(
                new RdpNativeClipboardCancelRequest(0, generation, streamId));
        }
        catch (Exception exception)
        {
            RaiseFault(exception, "clipboard save request cancellation");
        }
        finally
        {
            ExitNativeCall();
        }
    }

    private sealed class RdpClipboardSaveOperation
    {
        private static long s_nextStreamId;

        private readonly RdpSession _owner;
        private readonly RdpClipboardFile[] _files;
        private readonly string _destinationDirectory;
        private readonly RdpClipboardConflictPolicy _conflictPolicy;
        private readonly TimeSpan _requestTimeout;
        private readonly IProgress<RdpClipboardSaveProgress>? _progress;
        private readonly CancellationTokenSource _cancellation;
        private readonly object _gate = new();
        private readonly Dictionary<
            uint,
            TaskCompletionSource<RdpNativeClipboardRemoteFileChunk>> _pending = [];
        private readonly TaskCompletionSource<RdpClipboardSaveResult> _completion =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private RdpClipboardSaveFailure _stopFailure;
        private ulong _bytesSaved;
        private ulong _knownTotalBytes;
        private int _unknownSizes;
        private int _completedItems;
        private bool _completed;

        internal RdpClipboardSaveOperation(
            RdpSession owner,
            RdpClipboardFile[] files,
            ulong generation,
            string destinationDirectory,
            RdpClipboardConflictPolicy conflictPolicy,
            TimeSpan requestTimeout,
            IProgress<RdpClipboardSaveProgress>? progress,
            CancellationToken cancellationToken)
        {
            _owner = owner;
            _files = files;
            Generation = generation;
            _destinationDirectory = destinationDirectory;
            _conflictPolicy = conflictPolicy;
            _requestTimeout = requestTimeout;
            _progress = progress;
            _cancellation = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken);
            foreach (var file in files)
            {
                if (file.IsDirectory)
                {
                    continue;
                }

                if (!file.IsSizeKnown)
                {
                    _unknownSizes++;
                    continue;
                }

                if (file.Size >
                    RdpNativeConstants.MaxClipboardTotalBytes -
                    _knownTotalBytes)
                {
                    _stopFailure = RdpClipboardSaveFailure.FileTooLarge;
                    break;
                }

                _knownTotalBytes += file.Size;
            }
        }

        internal ulong Generation { get; }

        internal Task<RdpClipboardSaveResult> Completion => _completion.Task;

        internal bool IsCompleted
        {
            get
            {
                lock (_gate)
                {
                    return _completed;
                }
            }
        }

        private CancellationToken CancellationToken => _cancellation.Token;

        internal void AcceptChunk(RdpNativeClipboardRemoteFileChunk chunk)
        {
            TaskCompletionSource<RdpNativeClipboardRemoteFileChunk>? completion;
            lock (_gate)
            {
                if (_completed ||
                    _stopFailure != RdpClipboardSaveFailure.None ||
                    chunk.Generation != Generation ||
                    !_pending.TryGetValue(chunk.StreamId, out completion))
                {
                    return;
                }
            }

            completion.TrySetResult(chunk);
        }

        internal void Cancel(RdpClipboardSaveFailure failure)
        {
            var cancel = false;
            lock (_gate)
            {
                if (_completed ||
                    _stopFailure != RdpClipboardSaveFailure.None)
                {
                    return;
                }

                _stopFailure = failure;
                cancel = true;
            }

            if (cancel)
            {
                try
                {
                    _cancellation.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }

        internal async Task<RdpClipboardSaveResult> ExecuteAsync()
        {
            var results = new RdpClipboardSaveItemResult?[_files.Length];
            if (StopFailure != RdpClipboardSaveFailure.None)
            {
                return BuildResult(results);
            }

            try
            {
                ReportProgress(null);
                var order = Enumerable.Range(0, _files.Length)
                    .OrderBy(index => RelativeDepth(_files[index].RelativePath))
                    .ThenBy(index => index)
                    .ToArray();
                foreach (var index in order)
                {
                    if (CancellationToken.IsCancellationRequested ||
                        StopFailure != RdpClipboardSaveFailure.None)
                    {
                        break;
                    }

                    var file = _files[index];
                    var result = file.IsDirectory
                        ? SaveDirectory(file)
                        : await SaveFileAsync(file).ConfigureAwait(false);
                    results[index] = result;
                    if (result.State == RdpClipboardSaveItemState.Saved)
                    {
                        Interlocked.Increment(ref _completedItems);
                    }
                    else if (result.State == RdpClipboardSaveItemState.Skipped)
                    {
                        Interlocked.Increment(ref _completedItems);
                    }

                    if (result.State == RdpClipboardSaveItemState.Failed &&
                        IsFatal(result.Failure))
                    {
                        SetStopFailure(result.Failure);
                        break;
                    }

                    ReportProgress(file.RelativePath);
                }
            }
            catch (OperationCanceledException) when (CancellationToken.IsCancellationRequested)
            {
            }
            catch (Exception exception)
            {
                SetStopFailure(RdpClipboardSaveFailure.NativeFailure);
                _owner.RaiseFault(exception, "clipboard save");
            }

            return BuildResult(results);
        }

        internal RdpClipboardSaveResult CreateUnexpectedFailure()
        {
            SetStopFailure(RdpClipboardSaveFailure.NativeFailure);
            return BuildResult([]);
        }

        internal void Complete(RdpClipboardSaveResult result)
        {
            lock (_gate)
            {
                if (_completed)
                {
                    return;
                }

                _completed = true;
                _pending.Clear();
            }

            _cancellation.Dispose();
            _completion.TrySetResult(result);
        }

        private RdpClipboardSaveItemResult SaveDirectory(RdpClipboardFile file)
        {
            try
            {
                CancellationToken.ThrowIfCancellationRequested();
                EnsureDirectoryPath(file.RelativePath);
                return new RdpClipboardSaveItemResult(
                    file.ListIndex,
                    file.RelativePath,
                    true,
                    0,
                    RdpClipboardSaveItemState.Saved,
                    RdpClipboardSaveFailure.None,
                    GetFullPath(file.RelativePath));
            }
            catch (ClipboardSaveItemException exception)
            {
                return Failed(file, 0, exception.Failure, null);
            }
            catch (Exception exception) when (
                exception is IOException or
                UnauthorizedAccessException or
                NotSupportedException)
            {
                return Failed(
                    file,
                    0,
                    RdpClipboardSaveFailure.Io,
                    null);
            }
        }

        private async Task<RdpClipboardSaveItemResult> SaveFileAsync(
            RdpClipboardFile file)
        {
            string? temporaryPath = null;
            var size = file.IsSizeKnown ? file.Size : 0UL;
            string? destinationPath = null;
            try
            {
                var target = ResolveTarget(file.RelativePath);
                if (target.Skip)
                {
                    return new RdpClipboardSaveItemResult(
                        file.ListIndex,
                        file.RelativePath,
                        false,
                        size,
                        RdpClipboardSaveItemState.Skipped,
                        RdpClipboardSaveFailure.None,
                        target.FullPath);
                }

                destinationPath = target.FullPath;
                var parentRelativePath = GetParentRelativePath(file.RelativePath);
                EnsureDirectoryPath(parentRelativePath);

                if (!file.IsSizeKnown)
                {
                    var sizeOutcome = await RequestAsync(
                            file,
                            RdpNativeClipboardContentsKind.Size,
                            0,
                            0)
                        .ConfigureAwait(false);
                    if (sizeOutcome.Failure != RdpClipboardSaveFailure.None)
                    {
                        return Failed(
                            file,
                            size,
                            sizeOutcome.Failure,
                            destinationPath,
                            sizeOutcome.Failure == RdpClipboardSaveFailure.Canceled
                                ? RdpClipboardSaveItemState.Canceled
                                : RdpClipboardSaveItemState.Failed);
                    }

                    var sizeChunk = sizeOutcome.Chunk!.Value;
                    if (sizeChunk.ListIndex != file.ListIndex ||
                        sizeChunk.Offset != 0)
                    {
                        return Failed(
                            file,
                            size,
                            RdpClipboardSaveFailure.FormatUnavailable,
                            destinationPath);
                    }

                    size = sizeChunk.FileSize;
                    ResolveKnownSize(size);
                    if (size >
                        RdpNativeConstants.MaxClipboardTotalBytes -
                        _knownTotalBytes)
                    {
                        return Failed(
                            file,
                            size,
                            RdpClipboardSaveFailure.FileTooLarge,
                            destinationPath);
                    }

                    _unknownSizes--;
                    _knownTotalBytes += size;
                }
                else
                {
                    ResolveKnownSize(size);
                }

                var parentFullPath = GetFullPath(parentRelativePath);
                await using (var stream = CreateTemporaryFile(
                                 parentFullPath,
                                 out temporaryPath))
                {
                    var offset = 0UL;
                    while (offset < size)
                    {
                        CancellationToken.ThrowIfCancellationRequested();
                        var length = (uint)Math.Min(
                            (ulong)RdpNativeConstants.MaxClipboardRangeBytes,
                            size - offset);
                        var rangeOutcome = await RequestAsync(
                                file,
                                RdpNativeClipboardContentsKind.Range,
                                offset,
                                length)
                            .ConfigureAwait(false);
                        if (rangeOutcome.Failure != RdpClipboardSaveFailure.None)
                        {
                            return Failed(
                                file,
                                size,
                                rangeOutcome.Failure,
                                destinationPath,
                                rangeOutcome.Failure == RdpClipboardSaveFailure.Canceled
                                    ? RdpClipboardSaveItemState.Canceled
                                    : RdpClipboardSaveItemState.Failed);
                        }

                        var chunk = rangeOutcome.Chunk!.Value;
                        if (chunk.ListIndex != file.ListIndex ||
                            chunk.Offset != offset ||
                            chunk.FileSize != size ||
                            chunk.Data.IsEmpty ||
                            (ulong)chunk.Data.Length > size - offset)
                        {
                            return Failed(
                                file,
                                size,
                                RdpClipboardSaveFailure.FormatUnavailable,
                                destinationPath);
                        }

                        await stream.WriteAsync(chunk.Data, CancellationToken)
                            .ConfigureAwait(false);
                        offset += (ulong)chunk.Data.Length;
                        _bytesSaved += (ulong)chunk.Data.Length;
                        ReportProgress(file.RelativePath);
                    }

                    await stream.FlushAsync(CancellationToken).ConfigureAwait(false);
                    if (stream.Length != checked((long)size))
                    {
                        return Failed(
                            file,
                            size,
                            RdpClipboardSaveFailure.FormatUnavailable,
                            destinationPath);
                    }
                }

                CancellationToken.ThrowIfCancellationRequested();
                var published = PublishTemporaryFile(
                    file.RelativePath,
                    temporaryPath);
                temporaryPath = null;
                if (published.Skip)
                {
                    return new RdpClipboardSaveItemResult(
                        file.ListIndex,
                        file.RelativePath,
                        false,
                        size,
                        RdpClipboardSaveItemState.Skipped,
                        RdpClipboardSaveFailure.None,
                        published.FullPath);
                }

                destinationPath = published.FullPath;
                return new RdpClipboardSaveItemResult(
                    file.ListIndex,
                    file.RelativePath,
                    false,
                    size,
                    RdpClipboardSaveItemState.Saved,
                    RdpClipboardSaveFailure.None,
                    destinationPath);
            }
            catch (OperationCanceledException) when (CancellationToken.IsCancellationRequested)
            {
                var failure = StopFailure;
                if (failure == RdpClipboardSaveFailure.None)
                {
                    failure = RdpClipboardSaveFailure.Canceled;
                }

                return Failed(
                    file,
                    size,
                    failure,
                    destinationPath,
                    failure == RdpClipboardSaveFailure.Canceled
                        ? RdpClipboardSaveItemState.Canceled
                        : RdpClipboardSaveItemState.Failed);
            }
            catch (ClipboardSaveItemException exception)
            {
                return Failed(
                    file,
                    size,
                    exception.Failure,
                    destinationPath);
            }
            catch (Exception exception) when (
                exception is IOException or
                UnauthorizedAccessException or
                NotSupportedException)
            {
                return Failed(
                    file,
                    size,
                    RdpClipboardSaveFailure.Io,
                    destinationPath);
            }
            finally
            {
                DeleteTemporaryFile(temporaryPath);
            }
        }

        private async Task<ClipboardRemoteChunkOutcome> RequestAsync(
            RdpClipboardFile file,
            RdpNativeClipboardContentsKind kind,
            ulong offset,
            uint length)
        {
            if (CancellationToken.IsCancellationRequested)
            {
                return new ClipboardRemoteChunkOutcome(
                    CurrentStopFailure(),
                    null);
            }

            var streamId = unchecked((uint)Interlocked.Increment(ref s_nextStreamId));
            if (streamId == 0)
            {
                streamId = unchecked((uint)Interlocked.Increment(ref s_nextStreamId));
            }

            var completion =
                new TaskCompletionSource<RdpNativeClipboardRemoteFileChunk>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
            var timedOut = false;
            lock (_gate)
            {
                if (_completed ||
                    _stopFailure != RdpClipboardSaveFailure.None)
                {
                    return new ClipboardRemoteChunkOutcome(
                        CurrentStopFailure(),
                        null);
                }

                _pending.Add(streamId, completion);
            }

            try
            {
                var status = _owner.RequestClipboardRemoteFile(
                    this,
                    new RdpNativeClipboardLocalFileRequest(
                        kind,
                        streamId,
                        file.ListIndex,
                        Generation,
                        offset,
                        length));
                var failure = MapRequestFailure(status);
                if (failure != RdpClipboardSaveFailure.None)
                {
                    return new ClipboardRemoteChunkOutcome(failure, null);
                }

                RdpNativeClipboardRemoteFileChunk chunk;
                try
                {
                    chunk = await completion.Task
                        .WaitAsync(_requestTimeout, CancellationToken)
                        .ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    timedOut = true;
                    return new ClipboardRemoteChunkOutcome(
                        RdpClipboardSaveFailure.Timeout,
                        null);
                }
                catch (OperationCanceledException) when (
                    CancellationToken.IsCancellationRequested)
                {
                    return new ClipboardRemoteChunkOutcome(
                        CurrentStopFailure(),
                        null);
                }

                failure = MapRequestFailure(chunk.Status);
                return new ClipboardRemoteChunkOutcome(failure, chunk);
            }
            catch (Exception exception) when (
                exception is ObjectDisposedException or
                InvalidOperationException)
            {
                return new ClipboardRemoteChunkOutcome(
                    RdpClipboardSaveFailure.NativeFailure,
                    null);
            }
            finally
            {
                lock (_gate)
                {
                    _pending.Remove(streamId);
                }

                if (timedOut)
                {
                    _owner.CancelClipboardRemoteFileContents(Generation, streamId);
                }
            }
        }

        private ClipboardTarget PublishTemporaryFile(
            string relativePath,
            string temporaryPath)
        {
            for (var attempt = 0; attempt < 8; attempt++)
            {
                var target = ResolveTarget(relativePath);
                if (target.Skip)
                {
                    DeleteTemporaryFile(temporaryPath);
                    return target;
                }

                try
                {
                    File.Move(
                        temporaryPath,
                        target.FullPath,
                        _conflictPolicy == RdpClipboardConflictPolicy.Replace);
                    return target;
                }
                catch (IOException) when (
                    attempt < 7 &&
                    (File.Exists(target.FullPath) ||
                     Directory.Exists(target.FullPath)))
                {
                }
                catch (IOException) when (
                    File.Exists(target.FullPath) ||
                    Directory.Exists(target.FullPath))
                {
                    throw new ClipboardSaveItemException(
                        RdpClipboardSaveFailure.Conflict,
                        "The clipboard destination file could not be published.");
                }
            }

            throw new ClipboardSaveItemException(
                RdpClipboardSaveFailure.Conflict,
                "The clipboard destination file could not be published.");
        }

        private ClipboardTarget ResolveTarget(string relativePath)
        {
            for (var attempt = 0; attempt < 1024; attempt++)
            {
                var candidate = attempt == 0
                    ? relativePath
                    : CreateRenamedPath(relativePath, attempt);
                var fullPath = GetFullPath(candidate);
                if (!File.Exists(fullPath) && !Directory.Exists(fullPath))
                {
                    return new ClipboardTarget(candidate, fullPath, false);
                }

                var attributes = File.GetAttributes(fullPath);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                {
                    throw new ClipboardSaveItemException(
                        RdpClipboardSaveFailure.InvalidPath,
                        "The clipboard destination is a reparse point.");
                }

                switch (_conflictPolicy)
                {
                    case RdpClipboardConflictPolicy.Skip:
                        return new ClipboardTarget(candidate, fullPath, true);
                    case RdpClipboardConflictPolicy.Replace
                        when (attributes & FileAttributes.Directory) == 0:
                        return new ClipboardTarget(candidate, fullPath, false);
                    case RdpClipboardConflictPolicy.Rename:
                        break;
                    default:
                        throw new ClipboardSaveItemException(
                            RdpClipboardSaveFailure.Conflict,
                            "The clipboard destination already exists.");
                }
            }

            throw new ClipboardSaveItemException(
                RdpClipboardSaveFailure.Conflict,
                "A unique clipboard destination name could not be created.");
        }

        private void EnsureDirectoryPath(string relativePath)
        {
            var current = _destinationDirectory;
            if (string.IsNullOrEmpty(relativePath))
            {
                return;
            }

            foreach (var component in relativePath.Split('\\'))
            {
                current = Path.Combine(current, component);
                if (File.Exists(current))
                {
                    throw new ClipboardSaveItemException(
                        RdpClipboardSaveFailure.Conflict,
                        "A clipboard directory conflicts with an existing file.");
                }

                if (Directory.Exists(current))
                {
                    if ((File.GetAttributes(current) &
                         FileAttributes.ReparsePoint) != 0)
                    {
                        throw new ClipboardSaveItemException(
                            RdpClipboardSaveFailure.InvalidPath,
                            "A clipboard destination directory is a reparse point.");
                    }

                    continue;
                }

                Directory.CreateDirectory(current);
            }
        }

        private string GetFullPath(string relativePath)
        {
            var current = _destinationDirectory;
            if (!string.IsNullOrEmpty(relativePath))
            {
                foreach (var component in relativePath.Split('\\'))
                {
                    current = Path.Combine(current, component);
                }
            }

            var fullPath = Path.GetFullPath(current);
            var comparison = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            var rootPrefix = Path.EndsInDirectorySeparator(_destinationDirectory)
                ? _destinationDirectory
                : _destinationDirectory + Path.DirectorySeparatorChar;
            if (!string.Equals(fullPath, _destinationDirectory, comparison) &&
                !fullPath.StartsWith(rootPrefix, comparison))
            {
                throw new ClipboardSaveItemException(
                    RdpClipboardSaveFailure.InvalidPath,
                    "The clipboard destination escapes the selected directory.");
            }

            return fullPath;
        }

        private static FileStream CreateTemporaryFile(
            string parentDirectory,
            out string path)
        {
            for (var attempt = 0; attempt < 8; attempt++)
            {
                var candidate = Path.Combine(
                    parentDirectory,
                    $".remote-clipboard-{Guid.NewGuid():N}.tmp");
                try
                {
                    var stream = new FileStream(
                        candidate,
                        FileMode.CreateNew,
                        FileAccess.Write,
                        FileShare.None,
                        64 * 1024,
                        FileOptions.Asynchronous | FileOptions.SequentialScan);
                    path = candidate;
                    return stream;
                }
                catch (IOException) when (File.Exists(candidate))
                {
                }
            }

            throw new IOException("A clipboard staging file could not be created.");
        }

        private void DeleteTemporaryFile(string? path)
        {
            if (path is null)
            {
                return;
            }

            try
            {
                File.Delete(path);
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException)
            {
                _owner.RaiseFault(exception, "clipboard save cleanup");
            }
        }

        private void ResolveKnownSize(ulong size)
        {
            if (size >= RdpNativeConstants.MaxClipboardFileBytes)
            {
                throw new ClipboardSaveItemException(
                    RdpClipboardSaveFailure.FileTooLarge,
                    "The remote clipboard file exceeds the supported size.");
            }
        }

        private RdpClipboardSaveItemResult Failed(
            RdpClipboardFile file,
            ulong size,
            RdpClipboardSaveFailure failure,
            string? destinationPath,
            RdpClipboardSaveItemState state = RdpClipboardSaveItemState.Failed) =>
            new(
                file.ListIndex,
                file.RelativePath,
                file.IsDirectory,
                size,
                state,
                failure,
                destinationPath);

        private RdpClipboardSaveResult BuildResult(
            RdpClipboardSaveItemResult?[] completed)
        {
            var items = new RdpClipboardSaveItemResult[_files.Length];
            var firstFailure = StopFailure;
            var savedCount = 0;
            for (var index = 0; index < _files.Length; index++)
            {
                var file = _files[index];
                var item = completed[index];
                if (item is null)
                {
                    var failure = StopFailure;
                    if (failure == RdpClipboardSaveFailure.None)
                    {
                        failure = CancellationToken.IsCancellationRequested
                            ? RdpClipboardSaveFailure.Canceled
                            : RdpClipboardSaveFailure.NativeFailure;
                    }

                    item = Failed(
                        file,
                        file.IsSizeKnown ? file.Size : 0,
                        failure,
                        null,
                        failure == RdpClipboardSaveFailure.Canceled
                            ? RdpClipboardSaveItemState.Canceled
                            : RdpClipboardSaveItemState.Failed);
                }

                items[index] = item;
                if (item.State == RdpClipboardSaveItemState.Saved)
                {
                    savedCount++;
                }
                else if (firstFailure == RdpClipboardSaveFailure.None &&
                         item.Failure != RdpClipboardSaveFailure.None)
                {
                    firstFailure = item.Failure;
                }
            }

            var anyIncomplete = items.Any(item =>
                item.State is RdpClipboardSaveItemState.Failed or
                    RdpClipboardSaveItemState.Canceled);
            var state = firstFailure switch
            {
                RdpClipboardSaveFailure.Canceled => RdpClipboardSaveState.Canceled,
                RdpClipboardSaveFailure.None => RdpClipboardSaveState.Completed,
                _ when savedCount > 0 && anyIncomplete => RdpClipboardSaveState.Partial,
                _ when savedCount > 0 => RdpClipboardSaveState.Completed,
                _ => RdpClipboardSaveState.Failed
            };
            return new RdpClipboardSaveResult(Generation, state, firstFailure, items);
        }

        private void ReportProgress(string? relativePath)
        {
            if (_progress is null)
            {
                return;
            }

            try
            {
                _progress.Report(
                    new RdpClipboardSaveProgress(
                        Volatile.Read(ref _completedItems),
                        _files.Length,
                        _bytesSaved,
                        _unknownSizes == 0 ? _knownTotalBytes : null,
                        relativePath));
            }
            catch (Exception exception)
            {
                _owner.RaiseFault(exception, "clipboard save progress");
            }
        }

        private void SetStopFailure(RdpClipboardSaveFailure failure)
        {
            lock (_gate)
            {
                if (_stopFailure == RdpClipboardSaveFailure.None)
                {
                    _stopFailure = failure;
                }
            }
        }

        private RdpClipboardSaveFailure StopFailure
        {
            get
            {
                lock (_gate)
                {
                    return _stopFailure;
                }
            }
        }

        private RdpClipboardSaveFailure CurrentStopFailure() =>
            StopFailure != RdpClipboardSaveFailure.None
                ? StopFailure
                : CancellationToken.IsCancellationRequested
                    ? RdpClipboardSaveFailure.Canceled
                    : RdpClipboardSaveFailure.NativeFailure;

        private static bool IsFatal(RdpClipboardSaveFailure failure) =>
            failure is
                RdpClipboardSaveFailure.Unavailable or
                RdpClipboardSaveFailure.StaleGeneration or
                RdpClipboardSaveFailure.RequestLimit or
                RdpClipboardSaveFailure.FileTooLarge or
                RdpClipboardSaveFailure.Busy or
                RdpClipboardSaveFailure.Canceled or
                RdpClipboardSaveFailure.NativeFailure;

        private static RdpClipboardSaveFailure MapRequestFailure(
            RdpNativeStatus status) =>
            status switch
            {
                RdpNativeStatus.Ok => RdpClipboardSaveFailure.None,
                RdpNativeStatus.Cancelled => RdpClipboardSaveFailure.Canceled,
                RdpNativeStatus.NotConnected or
                    RdpNativeStatus.ClipboardUnavailable =>
                    RdpClipboardSaveFailure.Unavailable,
                RdpNativeStatus.QueueFull or
                    RdpNativeStatus.ClipboardRequestLimit =>
                    RdpClipboardSaveFailure.RequestLimit,
                RdpNativeStatus.ClipboardFormatUnavailable =>
                    RdpClipboardSaveFailure.FormatUnavailable,
                RdpNativeStatus.ClipboardRemoteRejected =>
                    RdpClipboardSaveFailure.RemoteRejected,
                RdpNativeStatus.StaleClipboardGeneration =>
                    RdpClipboardSaveFailure.StaleGeneration,
                RdpNativeStatus.ClipboardFileTooLarge =>
                    RdpClipboardSaveFailure.FileTooLarge,
                _ => RdpClipboardSaveFailure.NativeFailure
            };

        private static RdpClipboardSaveFailure MapRequestFailure(int status) =>
            Enum.IsDefined(typeof(RdpNativeStatus), status)
                ? MapRequestFailure((RdpNativeStatus)status)
                : RdpClipboardSaveFailure.NativeFailure;

        private static int RelativeDepth(string path) =>
            path.Count(character => character == '\\');

        private static string GetParentRelativePath(string relativePath)
        {
            var separator = relativePath.LastIndexOf('\\');
            return separator < 0 ? string.Empty : relativePath[..separator];
        }

        private static string CreateRenamedPath(string relativePath, int attempt)
        {
            var separator = relativePath.LastIndexOf('\\');
            var parent = separator < 0 ? string.Empty : relativePath[..(separator + 1)];
            var leaf = separator < 0 ? relativePath : relativePath[(separator + 1)..];
            var extension = Path.GetExtension(leaf);
            var stem = extension.Length == 0
                ? leaf
                : leaf[..^extension.Length];
            var suffix = $" ({attempt})";
            var maximumStemLength = 255 - extension.Length - suffix.Length;
            if (maximumStemLength <= 0)
            {
                throw new ClipboardSaveItemException(
                    RdpClipboardSaveFailure.Conflict,
                    "A unique clipboard destination name could not be created.");
            }

            if (stem.Length > maximumStemLength)
            {
                stem = stem[..maximumStemLength];
            }

            var candidate = $"{parent}{stem}{suffix}{extension}";
            if (!RdpClipboardPathRules.TryNormalizeRelative(candidate, out var normalized))
            {
                throw new ClipboardSaveItemException(
                    RdpClipboardSaveFailure.Conflict,
                    "A unique clipboard destination name could not be created.");
            }

            return normalized;
        }

        private readonly record struct ClipboardTarget(
            string RelativePath,
            string FullPath,
            bool Skip);

        private readonly record struct ClipboardRemoteChunkOutcome(
            RdpClipboardSaveFailure Failure,
            RdpNativeClipboardRemoteFileChunk? Chunk);
    }

    private sealed class ClipboardSaveItemException(
        RdpClipboardSaveFailure failure,
        string message) : IOException(message)
    {
        internal RdpClipboardSaveFailure Failure { get; } = failure;
    }
}

internal sealed class RdpClipboardSaveSnapshot
{
    private RdpClipboardSaveSnapshot(RdpClipboardFile[] files)
    {
        Files = files;
    }

    internal RdpClipboardFile[] Files { get; }

    internal static RdpClipboardSaveSnapshot Create(RdpClipboardFileList list)
    {
        ArgumentNullException.ThrowIfNull(list.Files);
        if (list.Generation == 0)
        {
            throw new ArgumentException(
                "The clipboard file-list generation is missing.",
                nameof(list));
        }

        if (list.Files.Count == 0 ||
            list.Files.Count > RdpNativeConstants.MaxClipboardFileCount)
        {
            throw new ArgumentException(
                "The clipboard file list has an unsupported item count.",
                nameof(list));
        }

        var files = new RdpClipboardFile[list.Files.Count];
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < files.Length; index++)
        {
            var file = list.Files[index];
            if (file is null ||
                file.ListIndex != (uint)index ||
                !RdpClipboardPathRules.TryNormalizeRelative(
                    file.RelativePath,
                    out var normalized) ||
                !string.Equals(file.RelativePath, normalized, StringComparison.Ordinal) ||
                !paths.Add(file.RelativePath) ||
                (file.IsDirectory && file.Size != 0) ||
                (!file.IsDirectory &&
                 (file.IsSizeKnown
                     ? file.Size >= RdpNativeConstants.MaxClipboardFileBytes
                     : file.Size != 0)))
            {
                throw new ArgumentException(
                    "The clipboard file list contains an invalid entry.",
                    nameof(list));
            }

            files[index] = file;
        }

        return new RdpClipboardSaveSnapshot(files);
    }

    internal static bool Matches(
        IReadOnlyList<RdpClipboardFile> left,
        IReadOnlyList<RdpClipboardFile> right)
    {
        if (left.Count != right.Count)
        {
            return false;
        }

        for (var index = 0; index < left.Count; index++)
        {
            if (left[index] != right[index])
            {
                return false;
            }
        }

        return true;
    }
}
