using System.Buffers.Binary;

namespace NestDeck.Rdp;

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
            lock (_clipboardGate)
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
            RaiseClipboardFault(exception, "clipboard save");
            return result;
        }
        finally
        {
            lock (_clipboardGate)
            {
                if (ReferenceEquals(_clipboardSave, operation))
                {
                    _clipboardSave = null;
                }
            }

            operation.Complete(result!);
        }
    }

    private void CancelClipboardSaveLocked(RdpClipboardSaveFailure failure)
    {
        _clipboardSave?.Cancel(failure);
    }

    private sealed class RdpClipboardSaveOperation
    {
        private readonly RdpSession _owner;
        private readonly RdpClipboardFile[] _files;
        private readonly string _destinationDirectory;
        private readonly RdpClipboardConflictPolicy _conflictPolicy;
        private readonly TimeSpan _requestTimeout;
        private readonly IProgress<RdpClipboardSaveProgress>? _progress;
        private readonly CancellationTokenSource _cancellation;
        private readonly object _gate = new();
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
                    RdpClipboardLimits.MaxTotalBytes - _knownTotalBytes)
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
                    if (result.State is
                        RdpClipboardSaveItemState.Saved or
                        RdpClipboardSaveItemState.Skipped)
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
                _owner.RaiseClipboardFault(exception, "clipboard save");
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
            }

            _cancellation.Dispose();
            _completion.TrySetResult(result);
        }

        private RdpClipboardSaveItemResult SaveDirectory(
            RdpClipboardFile file)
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
                return Failed(file, 0, RdpClipboardSaveFailure.Io, null);
            }
        }

        private async Task<RdpClipboardSaveItemResult> SaveFileAsync(
            RdpClipboardFile file)
        {
            string? temporaryPath = null;
            var size = file.IsSizeKnown ? file.Size : 0UL;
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

                EnsureDirectoryPath(GetParentRelativePath(file.RelativePath));
                if (!file.IsSizeKnown)
                {
                    size = await RequestSizeAsync(file).ConfigureAwait(false);
                }

                if (size >= RdpClipboardLimits.MaxFileBytes)
                {
                    return Failed(
                        file,
                        size,
                        RdpClipboardSaveFailure.FileTooLarge,
                        null);
                }

                await using (var stream = CreateTemporaryFile(
                                 _destinationDirectory,
                                 out temporaryPath))
                {
                    var offset = 0UL;
                    while (offset < size)
                    {
                        CancellationToken.ThrowIfCancellationRequested();
                        var length = (uint)Math.Min(
                            (ulong)RdpClipboardLimits.MaxRangeBytes,
                            size - offset);
                        var data = await RequestAsync(
                                file,
                                2,
                                offset,
                                length)
                            .ConfigureAwait(false);
                        if (data.Length == 0 ||
                            (ulong)data.Length > size - offset)
                        {
                            throw new ClipboardSaveItemException(
                                RdpClipboardSaveFailure.RemoteRejected,
                                "The remote clipboard returned an invalid file range.");
                        }

                        await stream
                            .WriteAsync(data, CancellationToken)
                            .ConfigureAwait(false);
                        offset += (ulong)data.Length;
                        Interlocked.Add(ref _bytesSaved, (ulong)data.Length);
                        ReportProgress(file.RelativePath);
                    }

                    await stream.FlushAsync(CancellationToken).ConfigureAwait(false);
                }

                var destination = PublishTemporaryFile(
                    target.RelativePath,
                    temporaryPath);
                temporaryPath = null;
                if (destination.Skip)
                {
                    return new RdpClipboardSaveItemResult(
                        file.ListIndex,
                        file.RelativePath,
                        false,
                        size,
                        RdpClipboardSaveItemState.Skipped,
                        RdpClipboardSaveFailure.None,
                        destination.FullPath);
                }

                return new RdpClipboardSaveItemResult(
                    file.ListIndex,
                    file.RelativePath,
                    false,
                    size,
                    RdpClipboardSaveItemState.Saved,
                    RdpClipboardSaveFailure.None,
                    destination.FullPath);
            }
            catch (OperationCanceledException) when (CancellationToken.IsCancellationRequested)
            {
                return Failed(
                    file,
                    size,
                    RdpClipboardSaveFailure.Canceled,
                    null,
                    RdpClipboardSaveItemState.Canceled);
            }
            catch (ClipboardSaveItemException exception)
            {
                return Failed(file, size, exception.Failure, null);
            }
            catch (TimeoutException)
            {
                return Failed(file, size, RdpClipboardSaveFailure.Timeout, null);
            }
            catch (IOException exception)
            {
                return Failed(
                    file,
                    size,
                    exception is RemoteClipboardIOException
                        ? RdpClipboardSaveFailure.RemoteRejected
                        : RdpClipboardSaveFailure.Io,
                    null);
            }
            catch (UnauthorizedAccessException)
            {
                return Failed(file, size, RdpClipboardSaveFailure.Io, null);
            }
            finally
            {
                DeleteTemporaryFile(temporaryPath);
            }
        }

        private async Task<ulong> RequestSizeAsync(RdpClipboardFile file)
        {
            var data = await RequestAsync(file, 1, 0, 0).ConfigureAwait(false);
            if (data.Length != 8)
            {
                throw new ClipboardSaveItemException(
                    RdpClipboardSaveFailure.FormatUnavailable,
                    "The remote clipboard returned an invalid file size.");
            }

            var size = BinaryPrimitives.ReadUInt64LittleEndian(data);
            if (size >= RdpClipboardLimits.MaxFileBytes)
            {
                throw new ClipboardSaveItemException(
                    RdpClipboardSaveFailure.FileTooLarge,
                    "The remote clipboard file exceeds the supported size.");
            }

            return size;
        }

        private async Task<byte[]> RequestAsync(
            RdpClipboardFile file,
            uint flags,
            ulong offset,
            uint length)
        {
            try
            {
                return await _owner
                    .RequestClipboardFileAsync(
                        Generation,
                        file.ListIndex,
                        flags,
                        offset,
                        length,
                        _requestTimeout,
                        CancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!CancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException(
                    "The remote clipboard did not answer the file request.");
            }
            catch (InvalidOperationException exception)
            {
                throw new ClipboardSaveItemException(
                    RdpClipboardSaveFailure.StaleGeneration,
                    exception.Message);
            }
            catch (IOException exception)
            {
                throw new RemoteClipboardIOException(
                    "The remote clipboard rejected the file request.",
                    exception);
            }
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
                _owner.RaiseClipboardFault(exception, "clipboard save cleanup");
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

            var anyIncomplete = items.Any(static item =>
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
                        Volatile.Read(ref _bytesSaved),
                        _unknownSizes == 0 ? _knownTotalBytes : null,
                        relativePath));
            }
            catch (Exception exception)
            {
                _owner.RaiseClipboardFault(exception, "clipboard save progress");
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

        private static bool IsFatal(RdpClipboardSaveFailure failure) =>
            failure is
                RdpClipboardSaveFailure.Unavailable or
                RdpClipboardSaveFailure.StaleGeneration or
                RdpClipboardSaveFailure.FileTooLarge or
                RdpClipboardSaveFailure.Busy or
                RdpClipboardSaveFailure.Canceled or
                RdpClipboardSaveFailure.NativeFailure;

        private static int RelativeDepth(string path) =>
            path.Count(static character => character == '\\');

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
    }

    private sealed class ClipboardSaveItemException(
        RdpClipboardSaveFailure failure,
        string message) : IOException(message)
    {
        internal RdpClipboardSaveFailure Failure { get; } = failure;
    }

    private sealed class RemoteClipboardIOException(
        string message,
        Exception inner) : IOException(message, inner);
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
            list.Files.Count > RdpClipboardLimits.MaxFileCount)
        {
            throw new ArgumentException(
                "The clipboard file list has an unsupported item count.",
                nameof(list));
        }

        var files = new RdpClipboardFile[list.Files.Count];
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var total = 0UL;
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
                     ? file.Size >= RdpClipboardLimits.MaxFileBytes
                     : file.Size != 0)))
            {
                throw new ArgumentException(
                    "The clipboard file list contains an invalid entry.",
                    nameof(list));
            }

            if (!file.IsDirectory && file.IsSizeKnown)
            {
                total = checked(total + file.Size);
                if (total > RdpClipboardLimits.MaxTotalBytes)
                {
                    throw new ArgumentException(
                        "The clipboard file list exceeds the supported total size.",
                        nameof(list));
                }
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
