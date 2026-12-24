using NestDeck.Core.Files;

namespace NestDeck.Transfers;

public sealed partial class TransferQueue
{
    public bool Pause(Guid transferId) => PauseMatching(task => task.Id == transferId ||
        _tasksById.TryGetValue(transferId, out var ancestor) && IsBatchDescendant(task, ancestor)) != 0;

    public int PauseForHost(Guid hostId) => PauseMatching(task =>
        task.SourceHost?.Id == hostId || task.DestinationHost?.Id == hostId);

    public int PauseAll() => PauseMatching(static _ => true);

    private int PauseMatching(Func<TransferTask, bool> matches)
    {
        var cancel = new List<(Guid Id, CancellationTokenSource Source)>();
        var paused = new List<TransferTaskSnapshot>();
        TaskCompletionSource? idle;
        lock (_gate)
        {
            foreach (var task in _tasks)
            {
                if (!matches(task) || task.IsFinished || task.PauseRequested || task.CancelCheckpoint ||
                    IsTerminal(task.State) || (task.EntryKind == TransferEntryKind.Directory && task.State != TransferState.Queued))
                {
                    continue;
                }

                task.PauseRequested = true;
                if (task.State == TransferState.Queued)
                {
                    task.State = TransferState.Paused;
                    task.IsFinished = true;
                    try
                    {
                        PersistTransfer(task);
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                    {
                        TraceFailure(task.Id, exception);
                        task.FailureReason = TransferFailureReason.CheckpointStoreFailed;
                    }
                    paused.Add(task.Snapshot());
                }
                else
                {
                    cancel.Add((task.Id, task.Cancellation));
                }
            }

            idle = CompleteIdleLocked();
        }

        foreach (var (id, source) in cancel)
        {
            CancelSource(source, id);
        }

        foreach (var snapshot in paused)
        {
            Notify(snapshot, TransferChangeKind.Updated);
        }

        CompleteIdle(idle);
        return cancel.Count + paused.Count;
    }

    public bool Resume(Guid transferId) => RequeuePaused(transferId, restart: false);

    public bool Restart(Guid transferId) => RequeuePaused(transferId, restart: true);

    private bool RequeuePaused(Guid transferId, bool restart)
    {
        List<TransferTaskSnapshot> snapshots;
        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) != 0 || !_tasksById.TryGetValue(transferId, out var task) ||
                task.State != TransferState.Paused || !task.IsFinished || task.CancelCheckpoint ||
                task.Parent is { State: not TransferState.Succeeded } ||
                (task.FailureReason == TransferFailureReason.CheckpointMismatch) != restart)
            {
                return false;
            }

            task.RestartCheckpoint = restart;
            RequeueSettled(task);
            snapshots = [task.Snapshot()];
            if (task.EntryKind == TransferEntryKind.Directory)
            {
                foreach (var child in _tasks.Where(child => child.State == TransferState.Paused && child.IsFinished &&
                             !child.CancelCheckpoint &&
                             child.FailureReason != TransferFailureReason.CheckpointMismatch && IsBatchDescendant(child, task))
                         .OrderBy(Depth))
                {
                    RequeueSettled(child);
                    snapshots.Add(child.Snapshot());
                }
            }
        }

        foreach (var snapshot in snapshots)
        {
            Notify(snapshot, TransferChangeKind.Updated);
        }
        return true;
    }

    private static int Depth(TransferTask task)
    {
        var depth = 0;
        for (var parent = task.Parent; parent is not null; parent = parent.Parent)
        {
            depth++;
        }

        return depth;
    }

    private void RequeueSettled(TransferTask task)
    {
        task.Cancellation.Dispose();
        task.Cancellation = new CancellationTokenSource();
        task.State = TransferState.Queued;
        task.FailureReason = null;
        task.PauseRequested = false;
        task.IsFinished = false;
        _idle ??= CreateIdleSignal();
        if (!_work.Writer.TryWrite(task.Id))
        {
            throw new InvalidOperationException("The transfer queue stopped accepting work.");
        }
    }

    private bool QueuePausedCancellation(TransferTask task)
    {
        if (!RecordCancellation(task))
        {
            return false;
        }

        RequeueSettled(task);
        return true;
    }

    private bool RecordCancellation(TransferTask task, bool skip = false)
    {
        var previousCancel = task.CancelCheckpoint;
        var previousSkip = task.SkipCheckpoint;
        task.CancelCheckpoint = true;
        task.SkipCheckpoint = skip || task.SkipCheckpoint;
        try
        {
            PersistTransfer(task);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            task.CancelCheckpoint = previousCancel;
            task.SkipCheckpoint = previousSkip;
            TraceFailure(task.Id, exception);
            task.FailureReason = TransferFailureReason.CheckpointStoreFailed;
            return false;
        }
    }

    private void SetStopped(TransferTask task, bool disconnected = false)
    {
        if (task.Checkpoint is { Publishing: true } publishing)
        {
            SetState(task, TransferState.NeedsReview, TransferFailureReason.PublishUnconfirmed, stagingPath: publishing.StagingPath);
            return;
        }

        if (task.CancelCheckpoint && task.Checkpoint is { } cleanup)
        {
            SetState(task, TransferState.Paused, TransferFailureReason.CleanupFailed,
                bytesTransferred: cleanup.Bytes, stagingPath: cleanup.StagingPath);
            return;
        }

        if (task.PauseRequested || disconnected)
        {
            SetState(task, TransferState.Paused, disconnected ? TransferFailureReason.Disconnected : null,
                bytesTransferred: task.Checkpoint?.Bytes ?? 0, stagingPath: task.Checkpoint?.StagingPath);
        }
        else
        {
            SetState(task, TransferState.Canceled);
        }
    }

    private void SaveCheckpoint(TransferTask task, TransferCheckpoint? checkpoint)
    {
        lock (_gate)
        {
            var previous = task.Checkpoint;
            task.Checkpoint = checkpoint;
            try
            {
                PersistTransfer(task);
            }
            catch
            {
                task.Checkpoint = previous;
                throw;
            }
        }
    }

    private async ValueTask RemoveCheckpointAsync(TransferTask task, IFileStorage storage, CancellationToken cancellationToken)
    {
        if (task.Checkpoint is { } checkpoint)
        {
            try
            {
                await FileCopier.DeleteCheckpointAsync(storage, checkpoint, cancellationToken).ConfigureAwait(false);
            }
            catch (FileCopyException exception) when (exception.Failure == FileCopyFailure.CheckpointMismatch && task.CancelCheckpoint)
            {
                SetState(task, task.SkipCheckpoint ? TransferState.Skipped : TransferState.Canceled,
                    TransferFailureReason.CleanupFailed, stagingPath: checkpoint.StagingPath);
            }
            catch (FileCopyException exception) when (exception.Failure == FileCopyFailure.CheckpointMismatch && task.RestartCheckpoint)
            {
                // The user authorized a fresh copy. Leave a staging file whose ownership cannot be verified alone.
            }

            SaveCheckpoint(task, null);
        }

        task.RestartCheckpoint = false;
    }
}
