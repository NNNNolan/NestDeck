using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.Core.Connections;
using NestDeck.Core.Events;
using NestDeck.Core.Hosts;
using NestDeck.Core.Security;
using NestDeck.Services.Events;
using NestDeck.Transfers;

namespace NestDeck.Services.Tests.Events;

[TestClass]
public sealed class EventRecordingTransferQueueTests
{
    private static readonly DateTimeOffset ObservedAt =
        new(2026, 12, 6, 11, 22, 33, TimeSpan.FromHours(8));

    [DataTestMethod]
    [DataRow(TransferState.Succeeded, EventStage.Succeeded)]
    [DataRow(TransferState.Failed, EventStage.Failed)]
    [DataRow(TransferState.Canceled, EventStage.Cancelled)]
    [DataRow(TransferState.NeedsReview, EventStage.Unknown)]
    public async Task TerminalUpdate_RecordsOnlyClosedMetadata(
        TransferState state,
        EventStage expectedStage)
    {
        var taskId = Guid.NewGuid();
        var hostId = Guid.NewGuid();
        var inner = new FakeTransferQueue();
        var eventLog = new RecordingEventLogService();
        var queue = new EventRecordingTransferQueue(
            inner,
            eventLog,
            new FixedTimeProvider(ObservedAt));

        inner.Raise(CreateTask(taskId, hostId, state));
        await eventLog.WaitForCountAsync(1).WaitAsync(TimeSpan.FromSeconds(5));
        await queue.DisposeAsync();

        var draft = eventLog.Drafts.Single();
        Assert.AreEqual(ObservedAt.ToUniversalTime(), draft.OccurredUtc);
        Assert.AreEqual(TimeSpan.Zero, draft.OccurredUtc!.Value.Offset);
        Assert.AreEqual(EventProtocol.Sftp, draft.Protocol);
        Assert.AreEqual(EventCategory.SftpTransfer, draft.Category);
        Assert.AreEqual(expectedStage, draft.Stage);
        Assert.AreEqual<Guid?>(taskId, draft.TaskId);
        Assert.AreEqual<Guid?>(hostId, draft.HostId);
        Assert.IsNull(draft.SessionId);
        Assert.IsNull(draft.FailureReason);
        Assert.IsFalse(draft.ToString().Contains(
            "private-transfer",
            StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task SameTaskId_RecordsEachTerminalOutcome()
    {
        var taskId = Guid.NewGuid();
        var hostId = Guid.NewGuid();
        var inner = new FakeTransferQueue();
        var eventLog = new RecordingEventLogService();
        var queue = new EventRecordingTransferQueue(inner, eventLog);

        inner.Raise(CreateTask(taskId, hostId, TransferState.Failed));
        await eventLog.WaitForCountAsync(1).WaitAsync(TimeSpan.FromSeconds(5));
        inner.Raise(CreateTask(taskId, hostId, TransferState.Succeeded));
        await eventLog.WaitForCountAsync(2).WaitAsync(TimeSpan.FromSeconds(5));
        await queue.DisposeAsync();

        Assert.AreEqual(2, eventLog.Drafts.Count);
        Assert.IsTrue(eventLog.Drafts.All(draft => draft.TaskId == taskId));
        CollectionAssert.AreEqual(
            new[] { EventStage.Failed, EventStage.Succeeded },
            eventLog.Drafts.Select(draft => draft.Stage).ToArray());
    }

    [TestMethod]
    public async Task IntermediateRemovedAndSkippedUpdates_DoNotDuplicateOrFabricate()
    {
        var taskId = Guid.NewGuid();
        var hostId = Guid.NewGuid();
        var inner = new FakeTransferQueue();
        var eventLog = new RecordingEventLogService();
        var queue = new EventRecordingTransferQueue(inner, eventLog);
        var terminal = CreateTask(taskId, hostId, TransferState.Succeeded);

        inner.Raise(CreateTask(
            taskId,
            hostId,
            TransferState.Succeeded,
            isFinished: false));
        inner.Raise(terminal);
        await eventLog.WaitForCountAsync(1).WaitAsync(TimeSpan.FromSeconds(5));
        inner.Raise(terminal, TransferChangeKind.Removed);
        inner.Raise(CreateTask(taskId, hostId, TransferState.Skipped));
        await queue.DisposeAsync();

        Assert.AreEqual(1, eventLog.Drafts.Count);
        Assert.AreEqual(EventStage.Succeeded, eventLog.Drafts[0].Stage);
    }

    [TestMethod]
    public async Task BlockedRecord_DoesNotDelayTerminalNotification()
    {
        var inner = new FakeTransferQueue();
        var eventLog = new RecordingEventLogService
        {
            Block = true,
        };
        var queue = new EventRecordingTransferQueue(inner, eventLog);
        var forwarded = 0;
        queue.TaskChanged += (_, _) => forwarded++;

        inner.Raise(CreateTask(
            Guid.NewGuid(),
            Guid.NewGuid(),
            TransferState.Succeeded));

        Assert.AreEqual(1, forwarded);
        await eventLog.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsFalse(eventLog.Release.Task.IsCompleted);
        eventLog.Release.TrySetResult();
        await queue.DisposeAsync();
        Assert.AreEqual(1, eventLog.Drafts.Count);
    }

    [TestMethod]
    public async Task RecordFailure_DoesNotEscapeOrChangeInnerDisposal()
    {
        var inner = new FakeTransferQueue();
        var eventLog = new RecordingEventLogService
        {
            RecordFailure = new InvalidOperationException("event storage failed"),
        };
        var queue = new EventRecordingTransferQueue(inner, eventLog);
        var forwarded = 0;
        queue.TaskChanged += (_, _) => forwarded++;

        inner.Raise(CreateTask(
            Guid.NewGuid(),
            Guid.NewGuid(),
            TransferState.Failed));
        await eventLog.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await queue.DisposeAsync();

        Assert.AreEqual(1, forwarded);
        Assert.AreEqual(1, inner.DisposeCount);
        Assert.AreEqual(0, eventLog.Drafts.Count);
    }

    [TestMethod]
    public async Task DisposeAsync_DrainsTerminalPublishedDuringInnerRelease()
    {
        var inner = new FakeTransferQueue();
        var eventLog = new RecordingEventLogService();
        var queue = new EventRecordingTransferQueue(inner, eventLog);
        var task = CreateTask(
            Guid.NewGuid(),
            Guid.NewGuid(),
            TransferState.Canceled);
        inner.DisposeAction = () =>
        {
            inner.Raise(task);
            return ValueTask.CompletedTask;
        };

        await queue.DisposeAsync();

        var draft = eventLog.Drafts.Single();
        Assert.AreEqual<Guid?>(task.Id, draft.TaskId);
        Assert.AreEqual(EventStage.Cancelled, draft.Stage);
    }

    [TestMethod]
    public async Task EventLogService_PreservesDraftObservationTime()
    {
        var store = new CapturingEventLogStore();
        var service = new EventLogService(
            store,
            new FixedTimeProvider(ObservedAt.AddMinutes(1)));

        var result = await service.RecordAsync(new EventLogDraft
        {
            OccurredUtc = ObservedAt,
            Protocol = EventProtocol.Sftp,
            Category = EventCategory.SftpTransfer,
            Stage = EventStage.Succeeded,
        });

        Assert.AreEqual(EventLogWriteResult.Recorded, result);
        Assert.AreEqual(ObservedAt.ToUniversalTime(), store.OccurredUtc);
    }

    [TestMethod]
    public async Task RemoteBatchMethods_ForwardToTheSameWrappedQueue()
    {
        var inner = new FakeTransferQueue();
        var eventLog = new RecordingEventLogService();
        var queue = new EventRecordingTransferQueue(inner, eventLog);
        var host = new HostProfile
        {
            Id = Guid.NewGuid(),
            Name = "source",
            Address = "192.0.2.10",
            Port = 22,
            Username = "operator",
            Protocol = ConnectionProtocol.Ssh,
        };
        var destinationHost = new HostProfile
        {
            Id = Guid.NewGuid(),
            Name = "destination",
            Address = "192.0.2.20",
            Port = 22,
            Username = "operator",
            Protocol = ConnectionProtocol.Ssh,
        };
        var entries = new TransferBatchEntry[]
        {
            new(
                "/source/item.txt",
                "item.txt",
                TransferEntryKind.File,
                1,
                ObservedAt),
        };

        queue.EnqueueRemoteDownloadBatch(
            new TransferRemoteDownloadBatchRequest(
                host,
                "/source",
                "/downloads",
                entries,
                TransferConflictPolicy.Fail,
                new NoopInteraction()));
        queue.EnqueueRemoteCopyBatch(
            new TransferRemoteCopyBatchRequest(
                host,
                destinationHost,
                "/source",
                "/destination",
                entries,
                TransferConflictPolicy.Fail,
                new NoopInteraction(),
                new NoopInteraction()));
        await queue.DisposeAsync();

        Assert.AreEqual(1, inner.RemoteDownloadBatchCalls);
        Assert.AreEqual(1, inner.RemoteCopyBatchCalls);
    }

    private static TransferTaskSnapshot CreateTask(
        Guid taskId,
        Guid hostId,
        TransferState state,
        bool isFinished = true)
    {
        return new TransferTaskSnapshot
        {
            Id = taskId,
            HostId = hostId,
            HostName = "private-transfer-host",
            SourcePath = "/private-transfer/source",
            DestinationPath = "C:\\private-transfer\\destination",
            BytesTransferred = 1,
            TotalBytes = 1,
            State = state,
            IsFinished = isFinished,
        };
    }

    private sealed class FakeTransferQueue : ITransferQueue, IRemoteBatchTransferQueue
    {
        private int _disposed;

        public bool CanDownload => true;

        public bool CanUpload => true;

        public int DisposeCount { get; private set; }

        public Func<ValueTask>? DisposeAction { get; set; }

        public int RemoteDownloadBatchCalls { get; private set; }

        public int RemoteCopyBatchCalls { get; private set; }

        public event EventHandler<TransferTaskChangedEventArgs>? TaskChanged;

        public void Raise(
            TransferTaskSnapshot task,
            TransferChangeKind change = TransferChangeKind.Updated)
        {
            TaskChanged?.Invoke(this, new TransferTaskChangedEventArgs(task, change));
        }

        public IReadOnlyList<TransferTaskSnapshot> GetTasks() => [];

        public TransferTaskSnapshot EnqueueDownload(TransferDownloadRequest request) =>
            throw new NotSupportedException();

        public IReadOnlyList<TransferTaskSnapshot> EnqueueUploadBatch(
            TransferUploadBatchRequest request) =>
            throw new NotSupportedException();

        public IReadOnlyList<TransferTaskSnapshot> EnqueueRemoteDownloadBatch(
            TransferRemoteDownloadBatchRequest request)
        {
            RemoteDownloadBatchCalls++;
            return [];
        }

        public IReadOnlyList<TransferTaskSnapshot> EnqueueRemoteCopyBatch(
            TransferRemoteCopyBatchRequest request)
        {
            RemoteCopyBatchCalls++;
            return [];
        }

        public bool Cancel(Guid transferId) => false;

        public bool ResolveConflict(Guid transferId, TransferConflictPolicy policy) => false;

        public bool Remove(Guid transferId) => false;

        public int ClearFinished() => 0;

        public Task WaitForIdleAsync(CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            DisposeCount++;
            if (DisposeAction is not null)
            {
                await DisposeAction();
            }
        }
    }

    private sealed class NoopInteraction : ISshConnectionInteraction
    {
        public ValueTask<HostKeyDecision> ApproveAsync(
            HostKeyChallenge challenge,
            CancellationToken cancellationToken) =>
            ValueTask.FromResult(HostKeyDecision.Reject);

        public ValueTask<SecretMaterial?> RequestCredentialAsync(
            SshCredentialRequest request,
            CancellationToken token) =>
            ValueTask.FromResult<SecretMaterial?>(null);
    }

    private sealed class RecordingEventLogService : IEventLogService
    {
        private readonly object _gate = new();
        private readonly List<EventLogDraft> _drafts = [];
        private readonly List<(int Count, TaskCompletionSource Completion)> _waiters = [];

        public IReadOnlyList<EventLogDraft> Drafts
        {
            get
            {
                lock (_gate)
                {
                    return _drafts.ToArray();
                }
            }
        }

        public bool Block { get; set; }

        public Exception? RecordFailure { get; set; }

        public TaskCompletionSource Started { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public event EventHandler<EventLogWriteFailedEventArgs>? WriteFailed
        {
            add { }
            remove { }
        }

        public Task WaitForCountAsync(int count)
        {
            lock (_gate)
            {
                if (_drafts.Count >= count)
                {
                    return Task.CompletedTask;
                }

                var completion = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                _waiters.Add((count, completion));
                return completion.Task;
            }
        }

        public Task<IReadOnlyList<EventLogEntry>> QueryAsync(
            EventLogQuery query,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult<IReadOnlyList<EventLogEntry>>([]);
        }

        public async ValueTask<EventLogWriteResult> RecordAsync(
            EventLogDraft draft,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Started.TrySetResult();
            if (Block)
            {
                await Release.Task.ConfigureAwait(false);
            }

            if (RecordFailure is not null)
            {
                throw RecordFailure;
            }

            TaskCompletionSource[] completed;
            lock (_gate)
            {
                _drafts.Add(draft);
                completed = _waiters
                    .Where(waiter => _drafts.Count >= waiter.Count)
                    .Select(waiter => waiter.Completion)
                    .ToArray();
                _waiters.RemoveAll(waiter => _drafts.Count >= waiter.Count);
            }

            foreach (var completion in completed)
            {
                completion.TrySetResult();
            }

            return EventLogWriteResult.Recorded;
        }

        public Task<int> PurgeExpiredAsync(
            int retentionDays,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(0);
        }
    }

    private sealed class CapturingEventLogStore : IEventLogStore
    {
        public DateTimeOffset? OccurredUtc { get; private set; }

        public Task<EventLogEntry> AddAsync(
            EventLogDraft draft,
            DateTimeOffset occurredUtc,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            OccurredUtc = occurredUtc;
            return Task.FromResult(new EventLogEntry
            {
                Id = 1,
                OccurredUtc = occurredUtc,
                Protocol = draft.Protocol,
                Category = draft.Category,
                Stage = draft.Stage,
            });
        }

        public Task<IReadOnlyList<EventLogEntry>> QueryAsync(
            EventLogQuery query,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult<IReadOnlyList<EventLogEntry>>([]);
        }

        public Task<int> DeleteBeforeAsync(
            DateTimeOffset cutoffUtc,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(0);
        }
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }
}
