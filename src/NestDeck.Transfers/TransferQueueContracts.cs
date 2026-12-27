using NestDeck.Core.Connections;
using NestDeck.Core.Files;
using NestDeck.Core.Hosts;

namespace NestDeck.Transfers;

public enum TransferState
{
    Queued,
    Connecting,
    Transferring,
    Succeeded,
    Skipped,
    Canceled,
    Failed,
    NeedsReview,
    Paused,
}

public enum TransferDirection
{
    Download,
    Upload,
    RemoteCopy,
}

public enum TransferEntryKind
{
    File,
    Directory,
}

public enum TransferConflictPolicy
{
    Fail,
    Rename,
    Skip,
}

public enum TransferFailureReason
{
    SourceMissing,
    SourceNotFile,
    SourceMetadataUnavailable,
    SourceChanged,
    DestinationMissing,
    DestinationNotDirectory,
    Conflict,
    StagingVerificationFailed,
    PublishUnconfirmed,
    PublishVerificationFailed,
    CleanupFailed,
    ConnectionFailed,
    PermissionDenied,
    Disconnected,
    Unsupported,
    Io,
    StorageReleaseFailed,
    ParentDirectoryUnavailable,
    Unknown,
    CheckpointMismatch,
    CheckpointStoreFailed,
}

public enum TransferChangeKind
{
    Added,
    Updated,
    Removed,
}

public sealed record TransferTaskSnapshot
{
    public required Guid Id { get; init; }

    public required Guid HostId { get; init; }

    public required string HostName { get; init; }

    public required string SourcePath { get; init; }

    public required string DestinationPath { get; init; }

    public required long BytesTransferred { get; init; }

    public required long TotalBytes { get; init; }

    public required TransferState State { get; init; }

    public TransferDirection Direction { get; init; } = TransferDirection.Download;

    public TransferEntryKind EntryKind { get; init; } = TransferEntryKind.File;

    public bool IsFinished { get; init; }

    public TransferFailureReason? FailureReason { get; init; }

    public string? StagingPath { get; init; }

    public bool CanRestart { get; init; }

    public bool CanVerify { get; init; }

    public bool CancelPending { get; init; }

    public bool WaitsForParent { get; init; }

    public bool HasCheckpoint { get; init; }

    public Guid? SourceHostId { get; init; }

    public string? SourceHostName { get; init; }

    public Guid? DestinationHostId { get; init; }

    public string? DestinationHostName { get; init; }
}

public sealed record TransferDownloadRequest(
    HostProfile Host,
    string SourcePath,
    long SourceSize,
    string DestinationDirectory,
    string DestinationFileName,
    TransferConflictPolicy ConflictPolicy,
    ISshConnectionInteraction Interaction,
    DateTimeOffset? SourceLastWriteTimeUtc = null);

public sealed record TransferUploadEntry(
    string SourcePath,
    string RelativePath,
    TransferEntryKind Kind,
    long Size,
    DateTimeOffset? LastWriteTimeUtc);

public sealed record TransferUploadBatchRequest(
    HostProfile Host,
    string DestinationDirectory,
    IReadOnlyList<TransferUploadEntry> Entries,
    TransferConflictPolicy ConflictPolicy,
    ISshConnectionInteraction Interaction);

public sealed record TransferBatchEntry(
    string SourcePath,
    string RelativePath,
    TransferEntryKind Kind,
    long Size,
    DateTimeOffset? LastWriteTimeUtc);

public sealed record TransferRemoteDownloadBatchRequest(
    HostProfile Host,
    string SourceDirectory,
    string DestinationDirectory,
    IReadOnlyList<TransferBatchEntry> Entries,
    TransferConflictPolicy ConflictPolicy,
    ISshConnectionInteraction Interaction);

public sealed record TransferRemoteCopyBatchRequest(
    HostProfile SourceHost,
    HostProfile DestinationHost,
    string SourceDirectory,
    string DestinationDirectory,
    IReadOnlyList<TransferBatchEntry> Entries,
    TransferConflictPolicy ConflictPolicy,
    ISshConnectionInteraction SourceInteraction,
    ISshConnectionInteraction DestinationInteraction);

public static class TransferBatchLimits
{
    public const int MaxEntries = 20_000;

    public const int MaxDepth = 32;
}

public enum TransferBatchLimit
{
    Entries,
    Depth,
}

public sealed class TransferBatchLimitException(
    TransferBatchLimit limit,
    int maximum) : IOException(
        limit == TransferBatchLimit.Entries
            ? $"The transfer batch exceeds the {maximum} entry limit."
            : $"The transfer batch exceeds the {maximum} directory depth limit.")
{
    public TransferBatchLimit Limit { get; } = limit;

    public int Maximum { get; } = maximum;
}

public delegate ValueTask<TransferStorageLease> OpenTransferStorageAsync(
    HostProfile host,
    ISshConnectionInteraction interaction,
    CancellationToken cancellationToken);

public sealed class TransferStorageLease : IAsyncDisposable
{
    private readonly IAsyncDisposable _owner;
    private int _disposed;

    public TransferStorageLease(IFileStorage storage, IAsyncDisposable owner)
    {
        Storage = storage ?? throw new ArgumentNullException(nameof(storage));
        _owner = owner ?? throw new ArgumentNullException(nameof(owner));
    }

    public IFileStorage Storage { get; }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await _owner.DisposeAsync().ConfigureAwait(false);
    }
}

public readonly struct TransferTaskChangedEventArgs(
    TransferTaskSnapshot task,
    TransferChangeKind change)
{
    private readonly TransferTaskSnapshot _task = task ??
        throw new ArgumentNullException(nameof(task));

    public TransferTaskChangedEventArgs(TransferTaskSnapshot task, long bytesTransferred, bool hasCheckpoint)
        : this(task, TransferChangeKind.Updated)
    {
        ProgressBytes = bytesTransferred;
        _hasCheckpoint = hasCheckpoint;
    }

    private readonly bool _hasCheckpoint;

    // Only observers requesting a full snapshot materialize the progress update.
    public TransferTaskSnapshot Task => ProgressBytes is { } bytes
        ? _task with { BytesTransferred = bytes, HasCheckpoint = _hasCheckpoint }
        : _task;

    public Guid Id => _task.Id;

    public long? ProgressBytes { get; }

    public TransferChangeKind Change { get; } = change;

    public bool IsProgress => ProgressBytes.HasValue;
}

public interface ITransferQueue : IAsyncDisposable
{
    bool CanDownload { get; }

    bool CanUpload { get; }

    event EventHandler<TransferTaskChangedEventArgs>? TaskChanged;

    IReadOnlyList<TransferTaskSnapshot> GetTasks();

    TransferTaskSnapshot? GetTask(Guid id) => GetTasks().FirstOrDefault(task => task.Id == id);

    TransferTaskSnapshot EnqueueDownload(TransferDownloadRequest request);

    IReadOnlyList<TransferTaskSnapshot> EnqueueUploadBatch(
        TransferUploadBatchRequest request);

    bool Cancel(Guid transferId);

    bool ResolveConflict(Guid transferId, TransferConflictPolicy policy);

    bool Remove(Guid transferId);

    int ClearFinished();

    Task WaitForIdleAsync(CancellationToken cancellationToken = default);
}

public interface IRemoteBatchTransferQueue
{
    IReadOnlyList<TransferTaskSnapshot> EnqueueRemoteDownloadBatch(
        TransferRemoteDownloadBatchRequest request);

    IReadOnlyList<TransferTaskSnapshot> EnqueueRemoteCopyBatch(
        TransferRemoteCopyBatchRequest request);
}

public interface IPausableTransferQueue
{
    bool Pause(Guid transferId);

    bool Resume(Guid transferId);

    bool Restart(Guid transferId);

    int PauseForHost(Guid hostId);

    int PauseAll();
}

public interface IRecoverableTransferQueue
{
    void RestoreTransfers(ISshConnectionInteraction interaction);

    bool Verify(Guid transferId);
}
