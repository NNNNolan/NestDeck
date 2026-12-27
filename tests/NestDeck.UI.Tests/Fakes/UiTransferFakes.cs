using NestDeck.Core.Files;
using NestDeck.Core.Hosts;
using NestDeck.Transfers;

namespace NestDeck.UI.Tests;

internal sealed class RecordingTransferQueue :
    ITransferQueue,
    IRemoteBatchTransferQueue
{
    private readonly object _gate = new();
    private readonly List<TransferTaskSnapshot> _tasks = [];
    private TaskCompletionSource? _idle;
    private int _waitForIdleCalls;

    public event EventHandler<TransferTaskChangedEventArgs>? TaskChanged;

    public bool CanDownload { get; set; } = true;

    public bool CanUpload { get; set; } = true;

    public List<TransferDownloadRequest> Requests { get; } = [];

    public List<TransferUploadBatchRequest> UploadRequests { get; } = [];

    public List<TransferRemoteDownloadBatchRequest> RemoteDownloadBatchRequests { get; } = [];

    public List<TransferRemoteCopyBatchRequest> RemoteCopyBatchRequests { get; } = [];

    public List<Guid> CanceledIds { get; } = [];

    public List<Guid> RemovedIds { get; } = [];

    public List<(Guid Id, TransferConflictPolicy Policy)> ResolvedConflicts { get; } = [];

    public int ClearFinishedCount { get; private set; }

    public int WaitForIdleCalls => Volatile.Read(ref _waitForIdleCalls);

    public Task WaitForIdleGate { get; set; } = Task.CompletedTask;

    public TaskCompletionSource WaitForIdleStarted { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public IReadOnlyList<TransferTaskSnapshot> GetTasks()
    {
        lock (_gate)
        {
            return _tasks.ToArray();
        }
    }

    public TransferTaskSnapshot EnqueueDownload(TransferDownloadRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        lock (_gate)
        {
            Requests.Add(request);
            var snapshot = Snapshot(
                Guid.NewGuid(),
                TransferState.Queued,
                isFinished: false,
                totalBytes: request.SourceSize);
            _tasks.Add(snapshot);
            _idle ??= CreateIdleSignal();
            Notify(snapshot, TransferChangeKind.Added);
            return snapshot;
        }
    }

    public IReadOnlyList<TransferTaskSnapshot> EnqueueUploadBatch(
        TransferUploadBatchRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var snapshots = new List<TransferTaskSnapshot>();
        lock (_gate)
        {
            UploadRequests.Add(request);
            foreach (var entry in request.Entries)
            {
                var snapshot = Snapshot(
                    Guid.NewGuid(),
                    TransferState.Queued,
                    isFinished: false,
                    totalBytes: entry.Kind == TransferEntryKind.File ? entry.Size : 0)
                    with
                    {
                        SourcePath = entry.SourcePath,
                        DestinationPath = FilePathRules.Combine(
                            request.DestinationDirectory,
                            FilePathRules.GetFileName(entry.RelativePath, FilePathStyle.Posix),
                            FilePathStyle.Posix),
                        Direction = TransferDirection.Upload,
                        EntryKind = entry.Kind,
                    };
                _tasks.Add(snapshot);
                snapshots.Add(snapshot);
            }

            _idle ??= CreateIdleSignal();
            foreach (var snapshot in snapshots)
            {
                Notify(snapshot, TransferChangeKind.Added);
            }
        }

        return snapshots;
    }

    public IReadOnlyList<TransferTaskSnapshot> EnqueueRemoteDownloadBatch(
        TransferRemoteDownloadBatchRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return RecordRemoteBatch(
            request.Entries,
            TransferDirection.Download,
            request.Host,
            destinationHost: null,
            request.DestinationDirectory,
            () => RemoteDownloadBatchRequests.Add(request));
    }

    public IReadOnlyList<TransferTaskSnapshot> EnqueueRemoteCopyBatch(
        TransferRemoteCopyBatchRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return RecordRemoteBatch(
            request.Entries,
            TransferDirection.RemoteCopy,
            request.SourceHost,
            request.DestinationHost,
            request.DestinationDirectory,
            () => RemoteCopyBatchRequests.Add(request));
    }

    private IReadOnlyList<TransferTaskSnapshot> RecordRemoteBatch(
        IReadOnlyList<TransferBatchEntry> entries,
        TransferDirection direction,
        HostProfile sourceHost,
        HostProfile? destinationHost,
        string destinationDirectory,
        Action record)
    {
        var snapshots = new List<TransferTaskSnapshot>(entries.Count);
        lock (_gate)
        {
            record();
            foreach (var entry in entries)
            {
                var snapshot = Snapshot(
                    Guid.NewGuid(),
                    TransferState.Queued,
                    isFinished: false,
                    totalBytes: entry.Kind == TransferEntryKind.File
                        ? entry.Size
                        : 0)
                    with
                    {
                        HostId = sourceHost.Id,
                        HostName = sourceHost.Name,
                        SourcePath = entry.SourcePath,
                        DestinationPath =
                            $"{destinationDirectory.TrimEnd('/')}/{entry.RelativePath}",
                        Direction = direction,
                        EntryKind = entry.Kind,
                        SourceHostId = sourceHost.Id,
                        SourceHostName = sourceHost.Name,
                        DestinationHostId = destinationHost?.Id,
                        DestinationHostName = destinationHost?.Name,
                    };
                _tasks.Add(snapshot);
                snapshots.Add(snapshot);
            }

            _idle ??= CreateIdleSignal();
            foreach (var snapshot in snapshots)
            {
                Notify(snapshot, TransferChangeKind.Added);
            }
        }

        return snapshots;
    }

    public bool Cancel(Guid transferId)
    {
        TransferTaskSnapshot? snapshot = null;
        TaskCompletionSource? idle = null;
        lock (_gate)
        {
            CanceledIds.Add(transferId);
            var index = _tasks.FindIndex(task => task.Id == transferId);
            if (index < 0 || _tasks[index].IsFinished)
            {
                return false;
            }

            snapshot = _tasks[index] with
            {
                State = TransferState.Canceled,
                IsFinished = true,
            };
            _tasks[index] = snapshot;
            idle = CompleteIdleLocked();
        }

        Notify(snapshot, TransferChangeKind.Updated);
        CompleteIdle(idle);
        return true;
    }

    public bool ResolveConflict(
        Guid transferId,
        TransferConflictPolicy policy)
    {
        TransferTaskSnapshot? snapshot;
        lock (_gate)
        {
            var index = _tasks.FindIndex(task => task.Id == transferId);
            if (index < 0 ||
                !_tasks[index].IsFinished ||
                _tasks[index].State != TransferState.Failed ||
                _tasks[index].FailureReason != TransferFailureReason.Conflict)
            {
                return false;
            }

            ResolvedConflicts.Add((transferId, policy));
            snapshot = _tasks[index] with
            {
                State = TransferState.Queued,
                IsFinished = false,
                FailureReason = null,
            };
            _tasks[index] = snapshot;
            _idle ??= CreateIdleSignal();
        }

        Notify(snapshot, TransferChangeKind.Updated);
        return true;
    }

    public bool Remove(Guid transferId)
    {
        TransferTaskSnapshot snapshot;
        TaskCompletionSource? idle = null;
        lock (_gate)
        {
            var index = _tasks.FindIndex(task => task.Id == transferId);
            if (index < 0 ||
                !_tasks[index].IsFinished ||
                _tasks[index].State == TransferState.NeedsReview)
            {
                return false;
            }

            snapshot = _tasks[index];
            _tasks.RemoveAt(index);
            RemovedIds.Add(transferId);
            idle = CompleteIdleLocked();
        }

        Notify(snapshot, TransferChangeKind.Removed);
        CompleteIdle(idle);
        return true;
    }

    public int ClearFinished()
    {
        TransferTaskSnapshot[] removed;
        TaskCompletionSource? idle;
        lock (_gate)
        {
            ClearFinishedCount++;
            removed = _tasks
                .Where(static task =>
                    task.IsFinished &&
                    task.State != TransferState.NeedsReview)
                .ToArray();
            foreach (var task in removed)
            {
                _tasks.Remove(task);
            }

            idle = CompleteIdleLocked();
        }

        foreach (var task in removed)
        {
            Notify(task, TransferChangeKind.Removed);
        }

        CompleteIdle(idle);
        return removed.Length;
    }

    public async Task WaitForIdleAsync(
        CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _waitForIdleCalls);
        WaitForIdleStarted.TrySetResult();
        await WaitForIdleGate
            .WaitAsync(cancellationToken)
            .ConfigureAwait(false);

        Task wait;
        lock (_gate)
        {
            if (_tasks.All(static task => task.IsFinished))
            {
                return;
            }

            _idle ??= CreateIdleSignal();
            wait = _idle.Task;
        }

        await wait.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    public void Seed(
        TransferTaskSnapshot snapshot,
        TransferChangeKind change)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        lock (_gate)
        {
            var index = _tasks.FindIndex(task => task.Id == snapshot.Id);
            if (index < 0)
            {
                _tasks.Add(snapshot);
            }
            else
            {
                _tasks[index] = snapshot;
            }

            _idle ??= CreateIdleSignal();
        }

        Notify(snapshot, change);
    }

    public void Raise(TransferTaskChangedEventArgs args) => TaskChanged?.Invoke(this, args);

    public void Raise(
        TransferTaskSnapshot snapshot,
        TransferChangeKind change)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        Notify(snapshot, change);
    }

    public static TransferTaskSnapshot Snapshot(
        Guid id,
        TransferState state,
        bool isFinished,
        TransferFailureReason? failureReason = null,
        long bytesTransferred = 0,
        long totalBytes = 100,
        string fileName = "report.tar.gz",
        string sourceDirectory = "/srv/app")
    {
        return new TransferTaskSnapshot
        {
            Id = id,
            HostId = Guid.NewGuid(),
            HostName = "atlas-prod-01",
            SourcePath = $"{sourceDirectory}/{fileName}",
            DestinationPath = $"C:\\Downloads\\{fileName}",
            BytesTransferred = bytesTransferred,
            TotalBytes = totalBytes,
            State = state,
            IsFinished = isFinished,
            FailureReason = failureReason,
        };
    }

    private TaskCompletionSource? CompleteIdleLocked()
    {
        if (_tasks.Any(static task => !task.IsFinished))
        {
            return null;
        }

        var idle = _idle;
        _idle = null;
        return idle;
    }

    private static TaskCompletionSource CreateIdleSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static void CompleteIdle(TaskCompletionSource? idle)
    {
        idle?.TrySetResult();
    }

    private void Notify(
        TransferTaskSnapshot snapshot,
        TransferChangeKind change)
    {
        TaskChanged?.Invoke(
            this,
            new TransferTaskChangedEventArgs(snapshot, change));
    }
}

internal sealed class PlainTransferQueue : ITransferQueue
{
    public RecordingTransferQueue Inner { get; } = new();

    public bool CanDownload
    {
        get => Inner.CanDownload;
        set => Inner.CanDownload = value;
    }

    public bool CanUpload
    {
        get => Inner.CanUpload;
        set => Inner.CanUpload = value;
    }

    public event EventHandler<TransferTaskChangedEventArgs>? TaskChanged
    {
        add => Inner.TaskChanged += value;
        remove => Inner.TaskChanged -= value;
    }

    public IReadOnlyList<TransferTaskSnapshot> GetTasks() =>
        Inner.GetTasks();

    public TransferTaskSnapshot EnqueueDownload(
        TransferDownloadRequest request) =>
        Inner.EnqueueDownload(request);

    public IReadOnlyList<TransferTaskSnapshot> EnqueueUploadBatch(
        TransferUploadBatchRequest request) =>
        Inner.EnqueueUploadBatch(request);

    public bool Cancel(Guid transferId) =>
        Inner.Cancel(transferId);

    public bool ResolveConflict(
        Guid transferId,
        TransferConflictPolicy policy) =>
        Inner.ResolveConflict(transferId, policy);

    public bool Remove(Guid transferId) =>
        Inner.Remove(transferId);

    public int ClearFinished() =>
        Inner.ClearFinished();

    public Task WaitForIdleAsync(
        CancellationToken cancellationToken = default) =>
        Inner.WaitForIdleAsync(cancellationToken);

    public ValueTask DisposeAsync() =>
        Inner.DisposeAsync();
}
