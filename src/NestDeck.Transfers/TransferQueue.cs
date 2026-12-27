using System.Diagnostics;
using System.Globalization;
using System.Threading.Channels;
using NestDeck.Core.Connections;
using NestDeck.Core.Files;
using NestDeck.Core.Hosts;

namespace NestDeck.Transfers;

public sealed partial class TransferQueue : ITransferQueue, IRemoteBatchTransferQueue, IPausableTransferQueue, IRecoverableTransferQueue
{
    private const int MaxRenameAttempts = 100;
    private readonly FileCopier _copier;
    private readonly OpenTransferStorageAsync _openRemote;
    private readonly IFileStorage _localStorage;
    private readonly Func<IFileStorage, bool> _supportsLocalFileAccess;
    private readonly Channel<Guid> _work;
    private readonly Task _pump;
    private readonly object _gate = new();
    private readonly List<TransferTask> _tasks = [];
    private readonly Dictionary<Guid, TransferTask> _tasksById = [];
    private TaskCompletionSource? _idle;
    private int _unfinishedCount;
    private int _disposed;

    public TransferQueue(
        FileCopier copier,
        OpenTransferStorageAsync openSource,
        IFileStorage destinationStorage,
        Func<IFileStorage, bool> supportsLocalFileAccess,
        string? journalDirectory = null,
        Func<Guid, CancellationToken, Task<HostProfile?>>? getHost = null)
    {
        _copier = copier ?? throw new ArgumentNullException(nameof(copier));
        _openRemote = openSource ?? throw new ArgumentNullException(nameof(openSource));
        _localStorage = destinationStorage ??
            throw new ArgumentNullException(nameof(destinationStorage));
        _supportsLocalFileAccess = supportsLocalFileAccess ??
            throw new ArgumentNullException(nameof(supportsLocalFileAccess));
        _journalDirectory = journalDirectory;
        _getHost = getHost;
        _work = Channel.CreateUnbounded<Guid>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false,
            AllowSynchronousContinuations = false,
        });
        _pump = PumpAsync();
    }

    public bool CanDownload => _supportsLocalFileAccess(_localStorage);

    public bool CanUpload => _supportsLocalFileAccess(_localStorage);

    public event EventHandler<TransferTaskChangedEventArgs>? TaskChanged;

    public TransferTaskSnapshot? GetTask(Guid id)
    {
        lock (_gate)
        {
            return _tasksById.GetValueOrDefault(id)?.Snapshot();
        }
    }

    public IReadOnlyList<TransferTaskSnapshot> GetTasks()
    {
        lock (_gate)
        {
            return _tasks.Select(static task => task.Snapshot()).ToArray();
        }
    }

    public TransferTaskSnapshot EnqueueDownload(TransferDownloadRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Host);
        ArgumentNullException.ThrowIfNull(request.Interaction);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.SourcePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.DestinationDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.DestinationFileName);
        ArgumentOutOfRangeException.ThrowIfNegative(request.SourceSize);
        if (request.Host.Protocol != ConnectionProtocol.Ssh)
        {
            throw new ArgumentException("Download hosts must use SSH.", nameof(request));
        }

        if (request.ConflictPolicy is not
            (TransferConflictPolicy.Fail or
             TransferConflictPolicy.Rename or
             TransferConflictPolicy.Skip))
        {
            throw new ArgumentOutOfRangeException(nameof(request));
        }

        TransferPathPolicy.ValidateSourcePath(request.SourcePath, FilePathStyle.Posix);
        TransferPathPolicy.ValidateDestinationDirectory(
            request.DestinationDirectory,
            _localStorage.PathStyle);
        TransferPathPolicy.ValidateFileName(
            request.DestinationFileName,
            _localStorage.PathStyle);
        if (!CanDownload)
        {
            throw new RemoteFileException(
                RemoteFileError.Unsupported,
                "Local transfer publishing is not available on this platform.");
        }

        var host = request.Host with
        {
            Tags = request.Host.Tags?.ToArray() ?? [],
        };
        var destinationPath = FilePathRules.Combine(
            request.DestinationDirectory,
            request.DestinationFileName,
            _localStorage.PathStyle);
        var task = new TransferTask(
            Guid.NewGuid(),
            host,
            request.Interaction,
            destinationHost: null,
            destinationInteraction: null,
            request.SourcePath,
            request.SourceSize,
            request.DestinationDirectory,
            request.DestinationFileName,
            request.ConflictPolicy,
            destinationPath,
            request.SourceLastWriteTimeUtc,
            destinationPathStyle: _localStorage.PathStyle);

        TransferTaskSnapshot snapshot;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            _tasks.Add(task);
            _tasksById.Add(task.Id, task);
            if (!_work.Writer.TryWrite(task.Id))
            {
                _tasks.Remove(task);
                _tasksById.Remove(task.Id);
                throw new InvalidOperationException("The transfer queue stopped accepting work.");
            }

            SetFinishedLocked(task, false);
            snapshot = task.Snapshot();
        }

        Notify(snapshot, TransferChangeKind.Added);
        return snapshot;
    }

    public IReadOnlyList<TransferTaskSnapshot> EnqueueUploadBatch(
        TransferUploadBatchRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Host);
        ArgumentNullException.ThrowIfNull(request.Interaction);
        ArgumentNullException.ThrowIfNull(request.Entries);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.DestinationDirectory);
        if (request.Host.Protocol != ConnectionProtocol.Ssh)
        {
            throw new ArgumentException("Upload hosts must use SSH.", nameof(request));
        }

        if (!CanUpload)
        {
            throw new RemoteFileException(
                RemoteFileError.Unsupported,
                "Local upload sources are not available on this platform.");
        }

        var entries = new TransferBatchEntry[request.Entries.Count];
        for (var index = 0; index < request.Entries.Count; index++)
        {
            var entry = request.Entries[index];
            ArgumentNullException.ThrowIfNull(entry);
            entries[index] = new TransferBatchEntry(
                entry.SourcePath,
                entry.RelativePath,
                entry.Kind,
                entry.Size,
                entry.LastWriteTimeUtc);
        }

        return EnqueueBatch(
            sourceHost: null,
            sourceInteraction: null,
            destinationHost: CloneHost(request.Host),
            destinationInteraction: request.Interaction,
            sourceDirectory: null,
            request.DestinationDirectory,
            entries,
            request.ConflictPolicy,
            TransferDirection.Upload,
            _localStorage.PathStyle,
            FilePathStyle.Posix);
    }

    public IReadOnlyList<TransferTaskSnapshot> EnqueueRemoteDownloadBatch(
        TransferRemoteDownloadBatchRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Host);
        ArgumentNullException.ThrowIfNull(request.Interaction);
        ArgumentNullException.ThrowIfNull(request.Entries);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.SourceDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.DestinationDirectory);
        if (request.Host.Protocol != ConnectionProtocol.Ssh)
        {
            throw new ArgumentException(
                "Remote download hosts must use SSH.",
                nameof(request));
        }

        if (!CanDownload)
        {
            throw new RemoteFileException(
                RemoteFileError.Unsupported,
                "Local transfer publishing is not available on this platform.");
        }

        return EnqueueBatch(
            CloneHost(request.Host),
            request.Interaction,
            destinationHost: null,
            destinationInteraction: null,
            request.SourceDirectory,
            request.DestinationDirectory,
            request.Entries,
            request.ConflictPolicy,
            TransferDirection.Download,
            FilePathStyle.Posix,
            _localStorage.PathStyle);
    }

    public IReadOnlyList<TransferTaskSnapshot> EnqueueRemoteCopyBatch(
        TransferRemoteCopyBatchRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.SourceHost);
        ArgumentNullException.ThrowIfNull(request.DestinationHost);
        ArgumentNullException.ThrowIfNull(request.SourceInteraction);
        ArgumentNullException.ThrowIfNull(request.DestinationInteraction);
        ArgumentNullException.ThrowIfNull(request.Entries);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.SourceDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.DestinationDirectory);
        if (request.SourceHost.Protocol != ConnectionProtocol.Ssh ||
            request.DestinationHost.Protocol != ConnectionProtocol.Ssh)
        {
            throw new ArgumentException(
                "Remote copy hosts must use SSH.",
                nameof(request));
        }

        var sourceHost = CloneHost(request.SourceHost);
        var destinationHost = CloneHost(request.DestinationHost);
        ValidateRemoteCopyRoots(
            sourceHost,
            destinationHost,
            request.SourceDirectory,
            request.DestinationDirectory,
            request.Entries);

        return EnqueueBatch(
            sourceHost,
            request.SourceInteraction,
            destinationHost,
            request.DestinationInteraction,
            request.SourceDirectory,
            request.DestinationDirectory,
            request.Entries,
            request.ConflictPolicy,
            TransferDirection.RemoteCopy,
            FilePathStyle.Posix,
            FilePathStyle.Posix);
    }

    private IReadOnlyList<TransferTaskSnapshot> EnqueueBatch(
        HostProfile? sourceHost,
        ISshConnectionInteraction? sourceInteraction,
        HostProfile? destinationHost,
        ISshConnectionInteraction? destinationInteraction,
        string? sourceDirectory,
        string destinationDirectory,
        IReadOnlyList<TransferBatchEntry> entries,
        TransferConflictPolicy conflictPolicy,
        TransferDirection direction,
        FilePathStyle sourcePathStyle,
        FilePathStyle destinationPathStyle)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationDirectory);
        if (entries.Count == 0)
        {
            throw new ArgumentException(
                "A transfer batch must contain at least one entry.",
                nameof(entries));
        }

        if (entries.Count > TransferBatchLimits.MaxEntries)
        {
            throw new TransferBatchLimitException(
                TransferBatchLimit.Entries,
                TransferBatchLimits.MaxEntries);
        }

        if (conflictPolicy is not
            (TransferConflictPolicy.Fail or
             TransferConflictPolicy.Rename or
             TransferConflictPolicy.Skip))
        {
            throw new ArgumentOutOfRangeException(nameof(conflictPolicy));
        }

        TransferPathPolicy.ValidateDestinationDirectory(
            destinationDirectory,
            destinationPathStyle);
        if (sourceDirectory is not null)
        {
            TransferPathPolicy.ValidateDestinationDirectory(
                sourceDirectory,
                FilePathStyle.Posix);
        }

        var tasks = new List<TransferTask>(entries.Count);
        Guid? uploadBatchId = direction == TransferDirection.Upload ? Guid.NewGuid() : null;
        var tasksByRelativePath = new Dictionary<string, TransferTask>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            ArgumentNullException.ThrowIfNull(entry);
            TransferPathPolicy.ValidateSourcePath(entry.SourcePath, sourcePathStyle);
            var segments = TransferUploadPathPolicy.ParseRelativePath(entry.RelativePath);
            if (segments.Length - 1 > TransferBatchLimits.MaxDepth)
            {
                throw new TransferBatchLimitException(
                    TransferBatchLimit.Depth,
                    TransferBatchLimits.MaxDepth);
            }

            if (sourceDirectory is not null)
            {
                var expectedSourcePath = TransferUploadPathPolicy.ResolveDestinationPath(
                    sourceDirectory,
                    segments);
                if (!string.Equals(
                        entry.SourcePath,
                        expectedSourcePath,
                        StringComparison.Ordinal))
                {
                    throw new ArgumentException(
                        "A remote batch entry must stay under its captured source directory.",
                        nameof(entries));
                }
            }

            if (entry.Kind is not (TransferEntryKind.File or TransferEntryKind.Directory))
            {
                throw new ArgumentOutOfRangeException(
                    nameof(entries),
                    "The transfer entry kind is invalid.");
            }

            if (entry.Kind == TransferEntryKind.File)
            {
                ArgumentOutOfRangeException.ThrowIfNegative(entry.Size);
                if (entry.LastWriteTimeUtc is null)
                {
                    throw new ArgumentException(
                        "File batch entries require a source modification time.",
                        nameof(entries));
                }
            }

            foreach (var segment in segments)
            {
                TransferPathPolicy.ValidateFileName(segment, destinationPathStyle);
            }

            var destinationPath = ResolveBatchDestinationPath(
                destinationDirectory,
                segments,
                destinationPathStyle);
            TransferTask? parent = null;
            var parentPath = TransferUploadPathPolicy.GetParentPath(segments);
            if (parentPath.Length > 0)
            {
                if (!tasksByRelativePath.TryGetValue(parentPath, out parent) ||
                    parent is null ||
                    parent.EntryKind != TransferEntryKind.Directory)
                {
                    throw new ArgumentException(
                        $"Batch parent '{parentPath}' must precede its children and be a directory.",
                        nameof(entries));
                }
            }

            var task = new TransferTask(
                Guid.NewGuid(),
                sourceHost,
                sourceInteraction,
                destinationHost,
                destinationInteraction,
                entry.SourcePath,
                entry.Kind == TransferEntryKind.File ? entry.Size : 0,
                FilePathRules.GetDirectoryName(destinationPath, destinationPathStyle),
                FilePathRules.GetFileName(destinationPath, destinationPathStyle),
                conflictPolicy,
                destinationPath,
                entry.LastWriteTimeUtc,
                direction,
                entry.Kind,
                destinationPathStyle)
            {
                Parent = parent,
                UploadBatchId = uploadBatchId,
            };
            if (!tasksByRelativePath.TryAdd(entry.RelativePath, task))
            {
                throw new ArgumentException(
                    $"The transfer batch contains duplicate path '{entry.RelativePath}'.",
                    nameof(entries));
            }

            tasks.Add(task);
        }

        TransferTaskSnapshot[] snapshots;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            foreach (var task in tasks)
            {
                _tasks.Add(task);
                _tasksById.Add(task.Id, task);
            }

            foreach (var task in tasks)
            {
                if (_work.Writer.TryWrite(task.Id))
                {
                    continue;
                }

                foreach (var added in tasks)
                {
                    _tasks.Remove(added);
                    _tasksById.Remove(added.Id);
                }

                throw new InvalidOperationException("The transfer queue stopped accepting work.");
            }

            snapshots = new TransferTaskSnapshot[tasks.Count];
            for (var i = 0; i < tasks.Count; i++)
            {
                var task = tasks[i];
                SetFinishedLocked(task, false);
                snapshots[i] = task.Snapshot();
            }
        }

        foreach (var snapshot in snapshots)
        {
            Notify(snapshot, TransferChangeKind.Added);
        }

        return snapshots;
    }

    private static HostProfile CloneHost(HostProfile host) =>
        host with
        {
            Tags = host.Tags?.ToArray() ?? [],
        };

    private static string ResolveBatchDestinationPath(
        string destinationDirectory,
        IReadOnlyList<string> segments,
        FilePathStyle pathStyle)
    {
        var path = destinationDirectory;
        foreach (var segment in segments)
        {
            path = FilePathRules.Combine(path, segment, pathStyle);
        }

        return path;
    }

    private static void ValidateRemoteCopyRoots(
        HostProfile sourceHost,
        HostProfile destinationHost,
        string sourceDirectory,
        string destinationDirectory,
        IReadOnlyList<TransferBatchEntry> entries)
    {
        TransferPathPolicy.ValidateDestinationDirectory(
            sourceDirectory,
            FilePathStyle.Posix);
        TransferPathPolicy.ValidateDestinationDirectory(
            destinationDirectory,
            FilePathStyle.Posix);
        if (!IsSameEndpoint(sourceHost, destinationHost))
        {
            return;
        }

        foreach (var entry in entries)
        {
            ArgumentNullException.ThrowIfNull(entry);
            if (entry.Kind != TransferEntryKind.Directory)
            {
                continue;
            }

            var segments = TransferUploadPathPolicy.ParseRelativePath(entry.RelativePath);
            var destinationPath = ResolveBatchDestinationPath(
                destinationDirectory,
                segments,
                FilePathStyle.Posix);
            if (IsSamePathOrDescendant(destinationPath, entry.SourcePath))
            {
                throw new ArgumentException(
                    "A same-endpoint directory copy cannot target itself or a descendant.",
                    nameof(entries));
            }
        }
    }

    private static bool IsSameEndpoint(
        HostProfile source,
        HostProfile destination) =>
        (source.Id != Guid.Empty &&
         destination.Id != Guid.Empty &&
         source.Id == destination.Id) ||
        (string.Equals(source.Address, destination.Address, StringComparison.OrdinalIgnoreCase) &&
         source.Port == destination.Port &&
         string.Equals(source.Username, destination.Username, StringComparison.Ordinal));

    private static bool IsSamePathOrDescendant(string path, string directory) =>
        string.Equals(path, directory, StringComparison.Ordinal) ||
        path.StartsWith(directory + "/", StringComparison.Ordinal);

    public bool Cancel(Guid transferId)
    {
        TransferTask? task;
        CancellationTokenSource? cancellation = null;
        var canceled = new List<(TransferTaskSnapshot Snapshot, CancellationTokenSource Cancellation)>();
        TaskCompletionSource? idle = null;
        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) != 0 || !_tasksById.TryGetValue(transferId, out task) ||
                IsTerminal(task.State) && (task.State != TransferState.Failed || task.Checkpoint is not { Publishing: false }))
            {
                return false;
            }

            cancellation = task.Cancellation;
            if (task.State is TransferState.Paused or TransferState.Failed)
            {
                if (!task.IsFinished)
                {
                    return false;
                }

                return QueuePausedCancellation(task);
            }

            task.PauseRequested = false;
            if (task.State == TransferState.Queued)
            {
                if (task.Checkpoint is not null)
                {
                    if (task.Checkpoint is { Publishing: true })
                    {
                        return false;
                    }

                    return RecordCancellation(task);
                }

                task.State = TransferState.Canceled;
                SetFinishedLocked(task, true);
                DeleteJournal(task);
                canceled.Add((task.Snapshot(), task.Cancellation));
            }

            if (task.Checkpoint is { Publishing: false } && !RecordCancellation(task))
            {
                return false;
            }

            foreach (var descendant in _tasks)
            {
                if (!IsTerminal(descendant.State) &&
                    IsBatchDescendant(descendant, task))
                {
                    descendant.State = TransferState.Canceled;
                    SetFinishedLocked(descendant, true);
                    DeleteJournal(descendant);
                    canceled.Add((descendant.Snapshot(), descendant.Cancellation));
                }
            }

            idle = CompleteIdleLocked();
        }

        CancelSource(cancellation, transferId);
        foreach (var item in canceled)
        {
            if (!ReferenceEquals(item.Cancellation, cancellation))
            {
                CancelSource(item.Cancellation, transferId);
            }

            Notify(item.Snapshot, TransferChangeKind.Updated);
        }

        CompleteIdle(idle);
        return true;
    }

    public bool ResolveConflict(Guid transferId, TransferConflictPolicy policy)
    {
        if (policy is not (TransferConflictPolicy.Rename or TransferConflictPolicy.Skip))
        {
            throw new ArgumentOutOfRangeException(
                nameof(policy),
                "Conflict resolution must preserve both files or skip the existing target.");
        }

        List<TransferTaskSnapshot> snapshots;
        TaskCompletionSource? idle = null;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (!_tasksById.TryGetValue(transferId, out var task) ||
                !task.IsFinished ||
                task.State != TransferState.Failed ||
                task.FailureReason != TransferFailureReason.Conflict)
            {
                return false;
            }

            var previousPolicy = task.ConflictPolicy;
            var previousDestinationPath = task.DestinationPath;
            var previousBytesTransferred = task.BytesTransferred;
            snapshots = [];
            if (task.Checkpoint is not null)
            {
                if (policy == TransferConflictPolicy.Skip && !RecordCancellation(task, skip: true))
                {
                    return false;
                }
                task.ContinueUnderNewName = policy == TransferConflictPolicy.Rename;
                task.ConflictPolicy = policy;
                RequeueSettled(task);
                snapshots.Add(task.Snapshot());
            }
            else if (policy == TransferConflictPolicy.Skip)
            {
                task.ConflictPolicy = policy;
                task.State = TransferState.Skipped;
                task.FailureReason = null;
                task.StagingPath = null;
                snapshots.Add(task.Snapshot());
                foreach (var descendant in _tasks)
                {
                    if (descendant.State == TransferState.Canceled ||
                        !IsBatchDescendant(descendant, task))
                    {
                        continue;
                    }

                    descendant.State = TransferState.Skipped;
                    descendant.FailureReason = null;
                    descendant.StagingPath = null;
                    SetFinishedLocked(descendant, true);
                    snapshots.Add(descendant.Snapshot());
                }

                idle = CompleteIdleLocked();
            }
            else
            {
                ResetTaskForRetry(task, policy);

                if (!_work.Writer.TryWrite(task.Id))
                {
                    task.ConflictPolicy = previousPolicy;
                    task.State = TransferState.Failed;
                    task.FailureReason = TransferFailureReason.Conflict;
                    task.BytesTransferred = previousBytesTransferred;
                    task.DestinationPath = previousDestinationPath;
                    SetFinishedLocked(task, true);
                    throw new InvalidOperationException("The transfer queue stopped accepting work.");
                }

                snapshots.Add(task.Snapshot());
                if (task.EntryKind == TransferEntryKind.Directory)
                {
                    foreach (var descendant in _tasks)
                    {
                        if (!IsBatchDescendant(descendant, task) ||
                            descendant.State == TransferState.Canceled ||
                            (descendant.State != TransferState.Queued &&
                             (descendant.State != TransferState.Failed ||
                              descendant.FailureReason !=
                              TransferFailureReason.ParentDirectoryUnavailable)))
                        {
                            continue;
                        }

                        ResetTaskForRetry(descendant, descendant.ConflictPolicy);
                        if (!_work.Writer.TryWrite(descendant.Id))
                        {
                            throw new InvalidOperationException(
                                "The transfer queue stopped accepting work.");
                        }

                        snapshots.Add(descendant.Snapshot());
                    }
                }
            }

        }

        foreach (var changed in snapshots)
        {
            Notify(changed, TransferChangeKind.Updated);
        }

        CompleteIdle(idle);
        return true;
    }

    private void ResetTaskForRetry(
        TransferTask task,
        TransferConflictPolicy policy)
    {
        task.ConflictPolicy = policy;
        task.State = TransferState.Queued;
        task.FailureReason = null;
        task.BytesTransferred = 0;
        task.StagingPath = null;
        if (task.EntryKind != TransferEntryKind.Directory)
        {
            task.DestinationPath = FilePathRules.Combine(
                task.DestinationDirectory,
                task.OriginalFileName,
                task.DestinationPathStyle);
        }

        SetFinishedLocked(task, false);
    }

    public bool Remove(Guid transferId)
    {
        TransferTaskSnapshot snapshot;
        CancellationTokenSource cancellation;
        TaskCompletionSource? idle = null;
        lock (_gate)
        {
            if (!_tasksById.TryGetValue(transferId, out var task) || !task.CanRemove)
            {
                return false;
            }

            _tasks.Remove(task);
            _tasksById.Remove(task.Id);
            snapshot = task.Snapshot();
            cancellation = task.Cancellation;
            idle = CompleteIdleLocked();
        }

        cancellation.Dispose();
        Notify(snapshot, TransferChangeKind.Removed);
        CompleteIdle(idle);
        return true;
    }

    public int ClearFinished()
    {
        var removed = new List<TransferTask>();
        TaskCompletionSource? idle;
        lock (_gate)
        {
            _tasks.RemoveAll(task =>
            {
                if (!task.CanRemove)
                {
                    return false;
                }

                _tasksById.Remove(task.Id);
                removed.Add(task);
                return true;
            });

            idle = CompleteIdleLocked();
        }

        foreach (var task in removed)
        {
            task.Cancellation.Dispose();
            Notify(task.Snapshot(), TransferChangeKind.Removed);
        }

        CompleteIdle(idle);
        return removed.Count;
    }

    public Task WaitForIdleAsync(CancellationToken cancellationToken = default)
    {
        Task wait;
        lock (_gate)
        {
            if (_unfinishedCount == 0)
            {
                return Task.CompletedTask;
            }

            _idle ??= CreateIdleSignal();
            wait = _idle.Task;
        }

        return cancellationToken.CanBeCanceled
            ? wait.WaitAsync(cancellationToken)
            : wait;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        var cancellations = new List<(Guid Id, CancellationTokenSource Cancellation)>();
        var canceled = new List<TransferTaskSnapshot>();
        TaskCompletionSource? idle;
        lock (_gate)
        {
            foreach (var task in _tasks.Where(static task => !task.IsFinished && !IsTerminal(task.State)))
            {
                cancellations.Add((task.Id, task.Cancellation));
                if (task.State == TransferState.Queued)
                {
                    task.State = TransferState.Canceled;
                    SetFinishedLocked(task, true);
                    canceled.Add(task.Snapshot());
                }
            }

            _work.Writer.TryComplete();
            idle = CompleteIdleLocked();
        }

        foreach (var (id, cancellation) in cancellations)
        {
            CancelSource(cancellation, id);
        }

        foreach (var snapshot in canceled)
        {
            Notify(snapshot, TransferChangeKind.Updated);
        }

        CompleteIdle(idle);
        await _pump.ConfigureAwait(false);

        List<CancellationTokenSource> sources;
        lock (_gate)
        {
            sources = _tasks.Select(static task => task.Cancellation).ToList();
            _tasks.Clear();
            _tasksById.Clear();
            _idle = null;
        }

        foreach (var cancellation in sources)
        {
            cancellation.Dispose();
        }
    }

    private async Task PumpAsync()
    {
        while (await _work.Reader.WaitToReadAsync().ConfigureAwait(false))
        {
            var task = TakeQueuedTask();
            var leases = new TransferLeases();
            while (task is not null)
            {
                TransferTask? next = null;
                try
                {
                    await ExecuteTaskAsync(task, leases).ConfigureAwait(false);
                    if (task.UploadBatchId is { } batchId &&
                        task.State is TransferState.Succeeded or TransferState.Skipped &&
                        leases.Destination is not null && !leases.Disconnected)
                    {
                        next = TakeQueuedTask(batchId);
                    }
                }
                finally
                {
                    var releaseFailed = await ReleaseTransferStorageAsync(task.Id, leases.Source).ConfigureAwait(false);
                    if (next is null)
                    {
                        releaseFailed |= await ReleaseTransferStorageAsync(task.Id, leases.Destination).ConfigureAwait(false);
                    }
                    FinishTask(task, releaseFailed);
                }

                task = next;
            }
        }
    }

    private TransferTask? TakeQueuedTask(Guid? uploadBatchId = null)
    {
        lock (_gate)
        {
            while (_work.Reader.TryPeek(out var id))
            {
                var task = _tasksById.GetValueOrDefault(id);
                if (uploadBatchId.HasValue && task?.UploadBatchId != uploadBatchId)
                {
                    return null;
                }

                _work.Reader.TryRead(out _);
                if (task?.State == TransferState.Queued)
                {
                    task.State = TransferState.Connecting;
                    return task;
                }
            }

            return null;
        }
    }

    private async ValueTask ExecuteTaskAsync(TransferTask task, TransferLeases leases)
    {
        var cancellationToken = task.Cancellation.Token;
        var restarted = task.RestartCheckpoint;
        try
        {
            if (cancellationToken.IsCancellationRequested)
            {
                SetStopped(task);
                return;
            }

            if (task.CancelCheckpoint && task.Checkpoint is null)
            {
                SetState(task, task.SkipCheckpoint ? TransferState.Skipped : TransferState.Canceled);
                return;
            }

            var parentDecision = task.CancelCheckpoint ? BatchStartDecision.Ready : GetBatchStartDecision(task);
            if (parentDecision == BatchStartDecision.Canceled)
            {
                SetState(task, TransferState.Canceled);
                return;
            }

            if (parentDecision == BatchStartDecision.Skipped)
            {
                SetState(task, TransferState.Skipped);
                return;
            }

            if (parentDecision == BatchStartDecision.Paused)
            {
                SetState(task, TransferState.Paused, stagingPath: task.Checkpoint?.StagingPath);
                return;
            }

            if (parentDecision == BatchStartDecision.Unavailable)
            {
                SetState(
                    task,
                    TransferState.Failed,
                    TransferFailureReason.ParentDirectoryUnavailable);
                return;
            }

            if (task.EntryKind == TransferEntryKind.Directory)
            {
                SetState(task, TransferState.Connecting);
                if (task.SourceHost is not null)
                {
                    leases.Source = await OpenTransferStorageAsync(
                            task.SourceHost,
                            task.SourceInteraction, task.IsRestored,
                            cancellationToken)
                        .ConfigureAwait(false);
                }

                var sourceStorage = leases.Source?.Storage ?? _localStorage;
                await ValidateBatchSourceAsync(task, sourceStorage, cancellationToken)
                    .ConfigureAwait(false);
                if (task.DestinationHost is not null)
                {
                    leases.Destination ??= await OpenTransferStorageAsync(
                            task.DestinationHost,
                            task.DestinationInteraction, task.IsRestored,
                            cancellationToken)
                        .ConfigureAwait(false);
                }

                var destinationStorage = leases.Destination?.Storage ?? _localStorage;
                await TransferDirectoryGuard
                    .EnsurePosixDestinationParentDirectoryAsync(
                        destinationStorage,
                        task.DestinationPath,
                        cancellationToken)
                    .ConfigureAwait(false);
                var directory = await ExecuteDirectoryAsync(
                        task,
                        destinationStorage,
                        cancellationToken)
                    .ConfigureAwait(false);
                if (directory.Skip)
                {
                    SetState(
                        task,
                        TransferState.Skipped,
                        destinationPath: directory.Path);
                    return;
                }

                if (directory.Conflict)
                {
                    SetState(
                        task,
                        TransferState.Failed,
                        TransferFailureReason.Conflict,
                        directory.Path);
                    return;
                }

                SetState(
                    task,
                    TransferState.Succeeded,
                    destinationPath: directory.Path);
                return;
            }

            SetState(task, TransferState.Connecting);
            if (task.DestinationHost is not null)
            {
                leases.Destination ??= await OpenTransferStorageAsync(
                        task.DestinationHost,
                        task.DestinationInteraction, task.IsRestored,
                        cancellationToken)
                    .ConfigureAwait(false);
            }

            var fileDestinationStorage = leases.Destination?.Storage ?? _localStorage;
            await TransferDirectoryGuard
                .EnsurePosixDestinationParentDirectoryAsync(
                    fileDestinationStorage,
                    task.DestinationPath,
                    cancellationToken)
                .ConfigureAwait(false);
            if (task.Checkpoint is { Publishing: true } publishing)
            {
                var verified = await FileCopier.CheckPublishedAsync(fileDestinationStorage, task.DestinationPath,
                    publishing, cancellationToken).ConfigureAwait(false);
                if (verified)
                {
                    SaveCheckpoint(task, null);
                    SetState(task, TransferState.Succeeded, bytesTransferred: publishing.Bytes);
                }
                else
                {
                    SetState(task, TransferState.NeedsReview, TransferFailureReason.PublishUnconfirmed,
                        stagingPath: publishing.StagingPath);
                }

                return;
            }

            if (task.CancelCheckpoint || task.RestartCheckpoint)
            {
                await RemoveCheckpointAsync(task, fileDestinationStorage, cancellationToken).ConfigureAwait(false);
                if (task.CancelCheckpoint)
                {
                    SetState(task, task.SkipCheckpoint ? TransferState.Skipped : TransferState.Canceled);
                    return;
                }
            }

            var destination = task.Checkpoint is null || task.ContinueUnderNewName
                ? await ResolveDestinationAsync(
                    task,
                    fileDestinationStorage,
                    cancellationToken)
                .ConfigureAwait(false)
                : new DestinationResolution(task.DestinationPath, false,
                    await fileDestinationStorage.GetEntryAsync(task.DestinationPath, cancellationToken).ConfigureAwait(false) is not null);
            if (destination.Skip)
            {
                SetState(
                    task,
                    TransferState.Skipped,
                    destinationPath: destination.Path);
                return;
            }

            if (destination.Conflict)
            {
                SetState(
                    task,
                    TransferState.Failed,
                    TransferFailureReason.Conflict,
                    destination.Path, stagingPath: task.Checkpoint?.StagingPath);
                return;
            }

            if (!string.Equals(
                    destination.Path,
                    task.DestinationPath,
                    StringComparison.Ordinal))
            {
                UpdateDestination(task, destination.Path);
            }

            task.ContinueUnderNewName = false;

            if (task.SourceHost is not null)
            {
                leases.Source = await OpenTransferStorageAsync(
                        task.SourceHost,
                        task.SourceInteraction, task.IsRestored,
                        cancellationToken)
                    .ConfigureAwait(false);
            }

            var fileSourceStorage = leases.Source?.Storage ?? _localStorage;
            if (restarted)
            {
                var replacement = await fileSourceStorage.GetEntryAsync(task.SourcePath, cancellationToken).ConfigureAwait(false);
                if (replacement is not { Kind: FileEntryKind.File, Size: >= 0, LastWriteTimeUtc: not null })
                {
                    throw new FileCopyException(FileCopyFailure.SourceNotFile, "The source is no longer a regular transfer file.");
                }

                task.SourceSize = replacement.Size;
                task.SourceLastWriteTimeUtc = replacement.LastWriteTimeUtc;
            }
            else if (task.Checkpoint is null)
            {
                await ValidateBatchSourceAsync(task, fileSourceStorage, cancellationToken).ConfigureAwait(false);
            }
            if (SetState(task, TransferState.Transferring) is not { } transferring)
            {
                return;
            }
            var destinationFileName = FilePathRules.GetFileName(
                destination.Path,
                fileDestinationStorage.PathStyle);
            var request = new FileCopyRequest(
                        fileSourceStorage,
                        task.SourcePath,
                        fileDestinationStorage,
                        task.DestinationDirectory,
                        destinationFileName,
                        SourceLastWriteTimeUtc: task.SourceLastWriteTimeUtc,
                        SourceSize: task.SourceSize);
            var operation = new FileCopier.CheckpointOperation(
                task.Checkpoint, checkpoint => SaveCheckpoint(task, checkpoint),
                () => task.PauseRequested,
                () => leases.Disconnected);
            var result = await _copier.CopyResumableAsync(request, new QueueProgress(this, task, transferring), operation,
                cancellationToken).ConfigureAwait(false);
            SetState(
                task,
                TransferState.Succeeded,
                destinationPath: result.DestinationPath,
                bytesTransferred: result.BytesCopied);
        }
        catch (OperationCanceledException)
        {
            SetStopped(task);
        }
        catch (FileCopyException exception)
        {
            TraceFailure(task.Id, exception);
            if (task.Checkpoint is { Publishing: true } publishing)
            {
                SetState(task, TransferState.NeedsReview, TransferFailureReason.PublishUnconfirmed, stagingPath: publishing.StagingPath);
                return;
            }

            if (task.CancelCheckpoint && task.Checkpoint is not null)
            {
                SetStopped(task);
                return;
            }

            if (exception.Failure == FileCopyFailure.CheckpointMismatch)
            {
                SetState(task, TransferState.Paused, TransferFailureReason.CheckpointMismatch,
                    bytesTransferred: task.Checkpoint?.Bytes ?? 0, stagingPath: exception.StagingPath);
                return;
            }

            var state = exception.Failure is
                FileCopyFailure.PublishUnconfirmed or
                FileCopyFailure.PublishVerificationFailed
                ? TransferState.NeedsReview
                : TransferState.Failed;
            SetState(
                task,
                state,
                MapFailure(exception.Failure),
                exception.DestinationPath ?? task.DestinationPath,
                stagingPath: exception.StagingPath);
        }
        catch (HostConnectionException exception)
        {
            TraceFailure(task.Id, exception);
            if (task.CancelCheckpoint || task.Checkpoint is { Publishing: true })
            {
                SetStopped(task);
                return;
            }

            if ((task.EntryKind == TransferEntryKind.File && (exception.Error == HostConnectionError.Disconnected ||
                 task.Checkpoint is not null && exception.Error is (HostConnectionError.Network or HostConnectionError.Timeout))) ||
                task.PauseRequested)
            {
                SetStopped(task, disconnected: true);
                return;
            }

            SetState(
                task,
                TransferState.Failed,
                exception.Error == HostConnectionError.Disconnected
                    ? TransferFailureReason.Disconnected
                    : TransferFailureReason.ConnectionFailed);
        }
        catch (RemoteFileException exception)
        {
            TraceFailure(task.Id, exception);
            if (task.CancelCheckpoint || task.Checkpoint is { Publishing: true } || exception.Error == RemoteFileError.Cancelled)
            {
                SetStopped(task);
            }
            else if (exception.Error == RemoteFileError.Disconnected && task.EntryKind == TransferEntryKind.File)
            {
                SetStopped(task, disconnected: true);
            }
            else if (exception.Error == RemoteFileError.Unconfirmed)
            {
                SetState(
                    task,
                    TransferState.NeedsReview,
                    TransferFailureReason.PublishUnconfirmed);
            }
            else
            {
                SetState(task, TransferState.Failed, MapFailure(exception.Error));
            }
        }
        catch (Exception exception)
        {
            TraceFailure(task.Id, exception);
            if (task.CancelCheckpoint || task.Checkpoint is { Publishing: true } || task.PauseRequested ||
                (task.EntryKind == TransferEntryKind.File && leases.Disconnected))
            {
                SetStopped(task, disconnected: !task.PauseRequested);
            }
            else
            {
                SetState(task, TransferState.Failed, TransferFailureReason.Unknown);
            }
        }
    }

    private async ValueTask<TransferStorageLease> OpenTransferStorageAsync(
        HostProfile host,
        ISshConnectionInteraction? interaction,
        bool isRestored,
        CancellationToken cancellationToken)
    {
        if (interaction is null)
        {
            throw new InvalidOperationException(
                "A remote transfer host requires a connection interaction.");
        }

        if (isRestored && _getHost is not null && host.Id != Guid.Empty)
        {
            var current = await _getHost(host.Id, cancellationToken).ConfigureAwait(false);
            if (current is null || !string.Equals(current.Address, host.Address, StringComparison.OrdinalIgnoreCase) ||
                current.Port != host.Port || current.Username != host.Username || current.Protocol != host.Protocol)
            {
                throw new FileCopyException(FileCopyFailure.CheckpointMismatch, "The saved transfer endpoint has changed.");
            }

            host = current;
        }

        var lease = await _openRemote(host, interaction, cancellationToken)
            .ConfigureAwait(false);
        return lease ?? throw new InvalidOperationException(
            "The transfer connection factory returned no storage.");
    }

    private static async ValueTask<bool> ReleaseTransferStorageAsync(
        Guid transferId,
        TransferStorageLease? lease)
    {
        if (lease is null)
        {
            return false;
        }

        try
        {
            await lease.DisposeAsync().ConfigureAwait(false);
            return false;
        }
        catch (Exception exception)
        {
            TraceFailure(transferId, exception);
            return true;
        }
    }

    private async ValueTask ValidateBatchSourceAsync(
        TransferTask task,
        IFileStorage sourceStorage,
        CancellationToken cancellationToken)
    {
        await TransferDirectoryGuard
            .EnsurePosixSourceParentDirectoryAsync(
                sourceStorage,
                task.SourcePath,
                cancellationToken)
            .ConfigureAwait(false);
        var source = await sourceStorage
            .GetEntryAsync(task.SourcePath, cancellationToken)
            .ConfigureAwait(false);
        if (source is null)
        {
            throw new FileCopyException(
                FileCopyFailure.SourceMissing,
                $"The planned source '{task.SourcePath}' no longer exists.");
        }

        if (!TransferPathPolicy.AreSamePath(
                source.Path,
                task.SourcePath,
                sourceStorage.PathStyle))
        {
            throw new FileCopyException(
                FileCopyFailure.SourceChanged,
                $"The source metadata path '{source.Path}' does not match '{task.SourcePath}'.");
        }

        if (task.EntryKind == TransferEntryKind.File &&
            source.Kind != FileEntryKind.File)
        {
            throw new FileCopyException(
                FileCopyFailure.SourceNotFile,
                $"The planned source '{task.SourcePath}' is no longer a regular file.");
        }

        if (task.EntryKind == TransferEntryKind.Directory &&
            source.Kind != FileEntryKind.Directory)
        {
            throw new FileCopyException(
                FileCopyFailure.SourceChanged,
                $"The planned source '{task.SourcePath}' is no longer a plain directory.");
        }
    }

    private async ValueTask<DestinationResolution> ExecuteDirectoryAsync(
        TransferTask task,
        IFileStorage destinationStorage,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt <= MaxRenameAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var currentPath = task.DestinationPath;
            var existing = await destinationStorage
                .GetEntryAsync(currentPath, cancellationToken)
                .ConfigureAwait(false);
            if (existing is not null)
            {
                EnsureExpectedEntryPath(existing, currentPath, destinationStorage.PathStyle);
                if (existing.Kind == FileEntryKind.Directory &&
                    task.Direction == TransferDirection.Upload)
                {
                    return new DestinationResolution(
                        currentPath,
                        Skip: false,
                        Conflict: false);
                }

                var conflict = await ResolveDirectoryConflictAsync(
                        task,
                        destinationStorage,
                        currentPath,
                        attempt,
                        cancellationToken)
                    .ConfigureAwait(false);
                if (conflict is not null)
                {
                    return conflict;
                }

                continue;
            }

            try
            {
                await destinationStorage
                    .EnsureDirectoryAsync(currentPath, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (RemoteFileException exception) when (
                exception.Error == RemoteFileError.Conflict)
            {
                var conflict = await ResolveDirectoryConflictAsync(
                        task,
                        destinationStorage,
                        currentPath,
                        attempt,
                        cancellationToken)
                    .ConfigureAwait(false);
                if (conflict is not null)
                {
                    return conflict;
                }

                continue;
            }

            FileEntry? verified;
            try
            {
                verified = await destinationStorage
                    .GetEntryAsync(currentPath, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException exception)
            {
                throw new RemoteFileException(
                    RemoteFileError.Unconfirmed,
                    $"The created directory '{currentPath}' could not be verified because the operation was canceled.",
                    exception);
            }
            catch (Exception exception)
            {
                throw new RemoteFileException(
                    RemoteFileError.Unconfirmed,
                    $"The created directory '{currentPath}' could not be verified.",
                    exception);
            }

            if (verified is not null)
            {
                EnsureExpectedEntryPath(
                    verified,
                    currentPath,
                    destinationStorage.PathStyle);
            }

            if (verified?.Kind == FileEntryKind.Directory)
            {
                return new DestinationResolution(currentPath, Skip: false, Conflict: false);
            }

            throw new RemoteFileException(
                RemoteFileError.Unconfirmed,
                $"The created directory '{currentPath}' does not match a plain directory.");
        }

        return new DestinationResolution(
            task.DestinationPath,
            Skip: false,
            Conflict: true);
    }

    private async ValueTask<DestinationResolution?> ResolveDirectoryConflictAsync(
        TransferTask task,
        IFileStorage destinationStorage,
        string currentPath,
        int attempt,
        CancellationToken cancellationToken)
    {
        switch (task.ConflictPolicy)
        {
            case TransferConflictPolicy.Skip:
                return new DestinationResolution(currentPath, Skip: true, Conflict: false);
            case TransferConflictPolicy.Fail:
                return new DestinationResolution(currentPath, Skip: false, Conflict: true);
            case TransferConflictPolicy.Rename:
                if (attempt < MaxRenameAttempts &&
                    await TryRenameDirectoryAsync(
                            task,
                            destinationStorage,
                            cancellationToken)
                        .ConfigureAwait(false))
                {
                    return null;
                }

                return new DestinationResolution(currentPath, Skip: false, Conflict: true);
            default:
                throw new ArgumentOutOfRangeException(nameof(task));
        }
    }

    private static void EnsureExpectedEntryPath(
        FileEntry entry,
        string expectedPath,
        FilePathStyle pathStyle)
    {
        if (!TransferPathPolicy.AreSamePath(entry.Path, expectedPath, pathStyle))
        {
            throw new RemoteFileException(
                RemoteFileError.Unconfirmed,
                $"The destination metadata path '{entry.Path}' does not match '{expectedPath}'.");
        }
    }

    private async ValueTask<bool> TryRenameDirectoryAsync(
        TransferTask task,
        IFileStorage destinationStorage,
        CancellationToken cancellationToken)
    {
        var candidate = await FindAvailableDestinationAsync(
                task,
                destinationStorage,
                cancellationToken)
            .ConfigureAwait(false);
        if (candidate.Conflict)
        {
            return false;
        }

        RewriteBatchDestinations(task, candidate.Path);
        return true;
    }

    private BatchStartDecision GetBatchStartDecision(TransferTask task)
    {
        lock (_gate)
        {
            var parent = task.Parent;
            if (parent is null || parent.State == TransferState.Succeeded)
            {
                return BatchStartDecision.Ready;
            }

            return parent.State switch
            {
                TransferState.Canceled => BatchStartDecision.Canceled,
                TransferState.Skipped => BatchStartDecision.Skipped,
                TransferState.Paused => BatchStartDecision.Paused,
                _ => BatchStartDecision.Unavailable,
            };
        }
    }

    private async ValueTask<DestinationResolution> ResolveDestinationAsync(
        TransferTask task,
        IFileStorage destinationStorage,
        CancellationToken cancellationToken)
    {
        var destinationPath = FilePathRules.Combine(
            task.DestinationDirectory,
            task.OriginalFileName,
            destinationStorage.PathStyle);
        var existing = await destinationStorage
            .GetEntryAsync(destinationPath, cancellationToken)
            .ConfigureAwait(false);
        if (existing is null)
        {
            return new DestinationResolution(destinationPath, Skip: false, Conflict: false);
        }

        switch (task.ConflictPolicy)
        {
            case TransferConflictPolicy.Fail:
                return new DestinationResolution(destinationPath, Skip: false, Conflict: true);
            case TransferConflictPolicy.Skip:
                return new DestinationResolution(destinationPath, Skip: true, Conflict: false);
            case TransferConflictPolicy.Rename:
                return await FindAvailableDestinationAsync(
                        task,
                        destinationStorage,
                        cancellationToken)
                    .ConfigureAwait(false);
            default:
                throw new ArgumentOutOfRangeException(nameof(task));
        }
    }

    private async ValueTask<DestinationResolution> FindAvailableDestinationAsync(
        TransferTask task,
        IFileStorage destinationStorage,
        CancellationToken cancellationToken)
    {
        for (var index = 1; index <= MaxRenameAttempts; index++)
        {
            var candidateName = AddNumberSuffix(
                task.OriginalFileName,
                index,
                task.EntryKind == TransferEntryKind.File);
            var candidatePath = FilePathRules.Combine(
                task.DestinationDirectory,
                candidateName,
                destinationStorage.PathStyle);
            var existing = await destinationStorage
                .GetEntryAsync(candidatePath, cancellationToken)
                .ConfigureAwait(false);
            if (existing is null)
            {
                return new DestinationResolution(candidatePath, Skip: false, Conflict: false);
            }
        }

        return new DestinationResolution(task.DestinationPath, Skip: false, Conflict: true);
    }

    private static string AddNumberSuffix(
        string fileName,
        long index,
        bool preserveExtension)
    {
        var extensionIndex = preserveExtension ? fileName.LastIndexOf('.') : -1;
        var suffix = $" ({index.ToString(CultureInfo.InvariantCulture)})";
        return extensionIndex <= 0
            ? fileName + suffix
            : fileName[..extensionIndex] + suffix + fileName[extensionIndex..];
    }

    private void UpdateDestination(TransferTask task, string destinationPath)
    {
        TransferTaskSnapshot snapshot;
        lock (_gate)
        {
            if (IsTerminal(task.State))
            {
                return;
            }

            task.DestinationPath = destinationPath;
            snapshot = task.Snapshot();
        }

        Notify(snapshot, TransferChangeKind.Updated);
    }

    private void RewriteBatchDestinations(TransferTask directory, string destinationPath)
    {
        var previousPath = directory.DestinationPath;
        if (string.Equals(previousPath, destinationPath, StringComparison.Ordinal))
        {
            return;
        }

        var snapshots = new List<TransferTaskSnapshot>();
        lock (_gate)
        {
            if (IsTerminal(directory.State))
            {
                return;
            }

            directory.DestinationPath = destinationPath;
            snapshots.Add(directory.Snapshot());
            foreach (var descendant in _tasks)
            {
                if (!IsBatchDescendant(descendant, directory) ||
                    IsTerminal(descendant.State) ||
                    !HasPathPrefix(
                        descendant.DestinationPath,
                        previousPath,
                        descendant.DestinationPathStyle))
                {
                    continue;
                }

                descendant.DestinationPath =
                    destinationPath + descendant.DestinationPath[previousPath.Length..];
                descendant.DestinationDirectory = FilePathRules.GetDirectoryName(
                    descendant.DestinationPath,
                    descendant.DestinationPathStyle);
                snapshots.Add(descendant.Snapshot());
            }
        }

        foreach (var snapshot in snapshots)
        {
            Notify(snapshot, TransferChangeKind.Updated);
        }
    }

    private static bool HasPathPrefix(
        string path,
        string directory,
        FilePathStyle pathStyle)
    {
        var separator = pathStyle == FilePathStyle.Windows ? '\\' : '/';
        return path.Length > directory.Length &&
            path[directory.Length] == separator &&
            path.StartsWith(directory, StringComparison.Ordinal);
    }

    private TransferTaskSnapshot? SetState(
        TransferTask task,
        TransferState state,
        TransferFailureReason? failureReason = null,
        string? destinationPath = null,
        long? bytesTransferred = null,
        string? stagingPath = null)
    {
        TransferTaskSnapshot snapshot;
        lock (_gate)
        {
            if (IsTerminal(task.State))
            {
                return null;
            }

            task.State = state;
            task.FailureReason = failureReason;
            task.StagingPath = stagingPath;
            if (destinationPath is not null)
            {
                task.DestinationPath = destinationPath;
            }

            if (bytesTransferred is not null)
            {
                task.BytesTransferred = bytesTransferred.Value;
            }

            snapshot = task.Snapshot();
        }

        Notify(snapshot, TransferChangeKind.Updated);
        return snapshot;
    }

    private void FinishTask(TransferTask task, bool releaseFailed)
    {
        JournalEntry? entry;
        lock (_gate)
        {
            if (task.IsFinished)
            {
                return;
            }

            if (releaseFailed && task.FailureReason is null)
            {
                task.FailureReason = TransferFailureReason.StorageReleaseFailed;
            }

            entry = CaptureJournal(task);
        }

        // The worker owns this settled task until IsFinished allows retry, resume or removal.
        var failed = false;
        try
        {
            PersistTransfer(task.Id, entry);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            TraceFailure(task.Id, exception);
            failed = true;
        }

        TransferTaskSnapshot snapshot;
        TaskCompletionSource? idle;
        lock (_gate)
        {
            if (failed)
            {
                task.FailureReason = TransferFailureReason.CheckpointStoreFailed;
            }

            SetFinishedLocked(task, true);
            idle = CompleteIdleLocked();
            snapshot = task.Snapshot();
        }

        Notify(snapshot, TransferChangeKind.Updated);
        CompleteIdle(idle);
    }

    private void Notify(TransferTaskSnapshot snapshot, TransferChangeKind change) =>
        Notify(new TransferTaskChangedEventArgs(snapshot, change));

    private void Notify(TransferTaskChangedEventArgs arguments)
    {
        var handlers = TaskChanged;
        if (handlers is null)
        {
            return;
        }

        foreach (var handler in Delegate.EnumerateInvocationList(handlers))
        {
            try
            {
                handler(this, arguments);
            }
            catch (Exception exception)
            {
                TraceFailure(arguments.Id, exception);
            }
        }
    }

    private void SetFinishedLocked(TransferTask task, bool finished)
    {
        if (task.IsFinished == finished)
        {
            return;
        }

        task.IsFinished = finished;
        _unfinishedCount += finished ? -1 : 1;
    }

    private TaskCompletionSource? CompleteIdleLocked()
    {
        if (_unfinishedCount != 0)
        {
            return null;
        }

        var idle = _idle;
        _idle = null;
        return idle;
    }

    private static void CompleteIdle(TaskCompletionSource? idle)
    {
        idle?.TrySetResult();
    }

    private static TaskCompletionSource CreateIdleSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static void CancelSource(
        CancellationTokenSource? cancellation,
        Guid transferId)
    {
        try
        {
            cancellation?.Cancel();
        }
        catch (Exception exception)
        {
            Trace.TraceError(
                "Transfer {0} cancellation callback failed with {1}.",
                transferId,
                exception.GetType().Name);
        }
    }

    private static bool IsTerminal(TransferState state) =>
        state is
            TransferState.Succeeded or
            TransferState.Skipped or
            TransferState.Canceled or
            TransferState.Failed or
            TransferState.NeedsReview;

    private static bool IsBatchDescendant(
        TransferTask candidate,
        TransferTask ancestor)
    {
        for (var parent = candidate.Parent; parent is not null; parent = parent.Parent)
        {
            if (ReferenceEquals(parent, ancestor))
            {
                return true;
            }
        }

        return false;
    }

    private static TransferFailureReason MapFailure(FileCopyFailure failure) =>
        failure switch
        {
            FileCopyFailure.SourceMissing => TransferFailureReason.SourceMissing,
            FileCopyFailure.SourceNotFile => TransferFailureReason.SourceNotFile,
            FileCopyFailure.SourceMetadataUnavailable => TransferFailureReason.SourceMetadataUnavailable,
            FileCopyFailure.SourceChanged => TransferFailureReason.SourceChanged,
            FileCopyFailure.DestinationMissing => TransferFailureReason.DestinationMissing,
            FileCopyFailure.DestinationNotDirectory => TransferFailureReason.DestinationNotDirectory,
            FileCopyFailure.Conflict => TransferFailureReason.Conflict,
            FileCopyFailure.StagingVerificationFailed => TransferFailureReason.StagingVerificationFailed,
            FileCopyFailure.PublishUnconfirmed => TransferFailureReason.PublishUnconfirmed,
            FileCopyFailure.PublishVerificationFailed => TransferFailureReason.PublishVerificationFailed,
            FileCopyFailure.CleanupFailed => TransferFailureReason.CleanupFailed,
            _ => TransferFailureReason.Unknown,
        };

    private static TransferFailureReason MapFailure(RemoteFileError error) =>
        error switch
        {
            RemoteFileError.NotFound => TransferFailureReason.Io,
            RemoteFileError.PermissionDenied => TransferFailureReason.PermissionDenied,
            RemoteFileError.Conflict => TransferFailureReason.Conflict,
            RemoteFileError.Disconnected => TransferFailureReason.Disconnected,
            RemoteFileError.Unsupported => TransferFailureReason.Unsupported,
            RemoteFileError.Unconfirmed => TransferFailureReason.PublishUnconfirmed,
            RemoteFileError.Io => TransferFailureReason.Io,
            RemoteFileError.Cancelled => TransferFailureReason.Unknown,
            _ => TransferFailureReason.Unknown,
        };

    private static void TraceFailure(Guid transferId, Exception exception) =>
        Trace.TraceError(
            "Transfer {0} failed with {1}.",
            transferId,
            exception.GetType().Name);

    private sealed record DestinationResolution(string Path, bool Skip, bool Conflict);

    private sealed class TransferLeases
    {
        public TransferStorageLease? Source { get; set; }
        public TransferStorageLease? Destination { get; set; }
        public bool Disconnected => Source?.Storage is ISftpDirectorySession { IsConnected: false } ||
                                    Destination?.Storage is ISftpDirectorySession { IsConnected: false };
    }

    private enum BatchStartDecision
    {
        Ready,
        Canceled,
        Skipped,
        Unavailable,
        Paused,
    }

    private sealed class QueueProgress(TransferQueue queue, TransferTask task, TransferTaskSnapshot transferring)
        : IProgress<long>
    {
        private long _lastNotification;

        public void Report(long value)
        {
            bool hasCheckpoint;
            lock (queue._gate)
            {
                if (task.State != TransferState.Transferring || task.BytesTransferred == value)
                {
                    return;
                }

                task.BytesTransferred = value;
                if (_lastNotification != 0 && Stopwatch.GetElapsedTime(_lastNotification) < TimeSpan.FromMilliseconds(100))
                {
                    return;
                }

                _lastNotification = Stopwatch.GetTimestamp();
                hasCheckpoint = task.Checkpoint is not null;
            }

            queue.Notify(new TransferTaskChangedEventArgs(transferring, value, hasCheckpoint));
        }
    }

    private sealed class TransferTask(
        Guid id,
        HostProfile? sourceHost,
        ISshConnectionInteraction? sourceInteraction,
        HostProfile? destinationHost,
        ISshConnectionInteraction? destinationInteraction,
        string sourcePath,
        long sourceSize,
        string destinationDirectory,
        string originalFileName,
        TransferConflictPolicy conflictPolicy,
        string destinationPath,
        DateTimeOffset? sourceLastWriteTimeUtc,
        TransferDirection direction = TransferDirection.Download,
        TransferEntryKind entryKind = TransferEntryKind.File,
        FilePathStyle destinationPathStyle = FilePathStyle.Windows)
    {
        public Guid Id { get; } = id;

        public HostProfile? SourceHost { get; } = sourceHost;

        public ISshConnectionInteraction? SourceInteraction { get; } = sourceInteraction;

        public HostProfile? DestinationHost { get; } = destinationHost;

        public ISshConnectionInteraction? DestinationInteraction { get; } = destinationInteraction;

        public string SourcePath { get; } = sourcePath;

        public long SourceSize { get; set; } = sourceSize;

        public string DestinationDirectory { get; set; } = destinationDirectory;

        public string OriginalFileName { get; } = originalFileName;

        public TransferConflictPolicy ConflictPolicy { get; set; } = conflictPolicy;

        public DateTimeOffset? SourceLastWriteTimeUtc { get; set; } = sourceLastWriteTimeUtc;

        public TransferDirection Direction { get; } = direction;

        public TransferEntryKind EntryKind { get; } = entryKind;

        public FilePathStyle DestinationPathStyle { get; } = destinationPathStyle;

        public TransferTask? Parent { get; set; }

        public Guid? UploadBatchId { get; init; }

        public Guid? RestoredParentId { get; init; }

        public CancellationTokenSource Cancellation { get; set; } = new();

        public volatile bool PauseRequested;

        public bool RestartCheckpoint { get; set; }

        public volatile bool CancelCheckpoint;

        public bool SkipCheckpoint { get; set; }

        public bool ContinueUnderNewName { get; set; }

        public TransferCheckpoint? Checkpoint { get; set; }

        public TransferState State { get; set; } = TransferState.Queued;

        public string DestinationPath { get; set; } = destinationPath;

        public long BytesTransferred { get; set; }

        public TransferFailureReason? FailureReason { get; set; }

        public string? StagingPath { get; set; }

        // New tasks count as active only after the channel accepts them.
        public bool IsFinished { get; set; } = true;

        public bool CanRemove => IsFinished && IsTerminal(State) && Checkpoint is null && State != TransferState.NeedsReview;

        public bool IsRestored { get; init; }

        public TransferTaskSnapshot Snapshot()
        {
            var primaryHost = Direction == TransferDirection.Upload
                ? DestinationHost
                : SourceHost;
            return new TransferTaskSnapshot
            {
                Id = Id,
                HostId = primaryHost?.Id ?? Guid.Empty,
                HostName = HostName(primaryHost),
                SourcePath = SourcePath,
                DestinationPath = DestinationPath,
                BytesTransferred = BytesTransferred,
                TotalBytes = SourceSize,
                State = State,
                Direction = Direction,
                EntryKind = EntryKind,
                IsFinished = IsFinished,
                FailureReason = FailureReason,
                StagingPath = StagingPath,
                CanRestart = State == TransferState.Paused && FailureReason == TransferFailureReason.CheckpointMismatch,
                CanVerify = State == TransferState.NeedsReview && Checkpoint is { Publishing: true },
                CancelPending = CancelCheckpoint && State == TransferState.Paused,
                WaitsForParent = Parent is { State: not TransferState.Succeeded },
                HasCheckpoint = Checkpoint is not null,
                SourceHostId = SourceHost?.Id,
                SourceHostName = SourceHost is null ? null : HostName(SourceHost),
                DestinationHostId = DestinationHost?.Id,
                DestinationHostName = DestinationHost is null
                    ? null
                    : HostName(DestinationHost),
            };
        }

        private static string HostName(HostProfile? host) =>
            host is null
                ? string.Empty
                : string.IsNullOrWhiteSpace(host.Name)
                    ? host.Address
                    : host.Name;
    }
}
