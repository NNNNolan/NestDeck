using System.Diagnostics;
using System.Threading.Channels;
using NestDeck.Core.Events;
using NestDeck.Transfers;

namespace NestDeck.Services.Events;

/// <summary>
/// Records observed SFTP transfer outcomes without delaying transfer completion.
/// </summary>
public sealed class EventRecordingTransferQueue : ITransferQueue, IRemoteBatchTransferQueue, IPausableTransferQueue, IRecoverableTransferQueue
{
    private readonly ITransferQueue _inner;
    private readonly IEventLogService _eventLog;
    private readonly TimeProvider _timeProvider;
    private readonly Channel<EventLogDraft> _records;
    private readonly Task _writer;
    private readonly object _disposeGate = new();
    private Task? _disposeTask;

    public EventRecordingTransferQueue(
        ITransferQueue inner,
        IEventLogService eventLog,
        TimeProvider? timeProvider = null)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _eventLog = eventLog ?? throw new ArgumentNullException(nameof(eventLog));
        _timeProvider = timeProvider ?? TimeProvider.System;
        _records = Channel.CreateUnbounded<EventLogDraft>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false,
            AllowSynchronousContinuations = false,
        });
        _writer = WriteAsync();
        _inner.TaskChanged += OnTaskChanged;
    }

    public bool CanDownload => _inner.CanDownload;

    public bool CanUpload => _inner.CanUpload;

    public event EventHandler<TransferTaskChangedEventArgs>? TaskChanged;

    public IReadOnlyList<TransferTaskSnapshot> GetTasks() => _inner.GetTasks();

    public TransferTaskSnapshot EnqueueDownload(TransferDownloadRequest request) =>
        _inner.EnqueueDownload(request);

    public IReadOnlyList<TransferTaskSnapshot> EnqueueUploadBatch(
        TransferUploadBatchRequest request) =>
        _inner.EnqueueUploadBatch(request);

    public IReadOnlyList<TransferTaskSnapshot> EnqueueRemoteDownloadBatch(
        TransferRemoteDownloadBatchRequest request) =>
        RemoteQueue.EnqueueRemoteDownloadBatch(request);

    public IReadOnlyList<TransferTaskSnapshot> EnqueueRemoteCopyBatch(
        TransferRemoteCopyBatchRequest request) =>
        RemoteQueue.EnqueueRemoteCopyBatch(request);

    public bool Cancel(Guid transferId) => _inner.Cancel(transferId);

    public bool Pause(Guid transferId) => (_inner as IPausableTransferQueue)?.Pause(transferId) == true;

    public bool Resume(Guid transferId) => (_inner as IPausableTransferQueue)?.Resume(transferId) == true;

    public bool Restart(Guid transferId) => (_inner as IPausableTransferQueue)?.Restart(transferId) == true;

    public int PauseForHost(Guid hostId) => (_inner as IPausableTransferQueue)?.PauseForHost(hostId) ?? 0;

    public int PauseAll() => (_inner as IPausableTransferQueue)?.PauseAll() ?? 0;

    public void RestoreTransfers(NestDeck.Core.Connections.ISshConnectionInteraction interaction) =>
        (_inner as IRecoverableTransferQueue)?.RestoreTransfers(interaction);

    public bool Verify(Guid transferId) => (_inner as IRecoverableTransferQueue)?.Verify(transferId) == true;

    public bool ResolveConflict(Guid transferId, TransferConflictPolicy policy) =>
        _inner.ResolveConflict(transferId, policy);

    public bool Remove(Guid transferId) => _inner.Remove(transferId);

    public int ClearFinished() => _inner.ClearFinished();

    public Task WaitForIdleAsync(CancellationToken cancellationToken = default) =>
        _inner.WaitForIdleAsync(cancellationToken);

    private IRemoteBatchTransferQueue RemoteQueue =>
        _inner as IRemoteBatchTransferQueue ??
        throw new InvalidOperationException(
            "The wrapped transfer queue does not support remote batches.");

    public ValueTask DisposeAsync()
    {
        lock (_disposeGate)
        {
            _disposeTask ??= DisposeCoreAsync();
            return new ValueTask(_disposeTask);
        }
    }

    private async Task DisposeCoreAsync()
    {
        try
        {
            await _inner.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            _inner.TaskChanged -= OnTaskChanged;
            _records.Writer.TryComplete();
            await _writer.ConfigureAwait(false);
        }
    }

    private void OnTaskChanged(object? sender, TransferTaskChangedEventArgs args)
    {
        try
        {
            Capture(args);
        }
        catch (Exception exception)
        {
            Trace.TraceError(
                "EventLog.TransferCaptureFailure {0}.",
                exception.GetType().Name);
        }

        var handlers = TaskChanged?.GetInvocationList();
        if (handlers is null)
        {
            return;
        }

        foreach (var handler in handlers)
        {
            try
            {
                ((EventHandler<TransferTaskChangedEventArgs>)handler)(this, args);
            }
            catch (Exception exception)
            {
                Trace.TraceError(
                    "EventLog.TransferSubscriberFailure {0}.",
                    exception.GetType().Name);
            }
        }
    }

    private void Capture(TransferTaskChangedEventArgs args)
    {
        if (args.Change != TransferChangeKind.Updated ||
            !args.Task.IsFinished ||
            !TryMapStage(args.Task.State, out var stage))
        {
            return;
        }

        var draft = new EventLogDraft
        {
            OccurredUtc = _timeProvider.GetUtcNow().ToUniversalTime(),
            Protocol = EventProtocol.Sftp,
            Category = EventCategory.SftpTransfer,
            Stage = stage,
            HostId = args.Task.HostId == Guid.Empty ? null : args.Task.HostId,
            TaskId = args.Task.Id,
        };
        if (!_records.Writer.TryWrite(draft))
        {
            Trace.TraceError("EventLog.TransferRecordQueueClosed");
        }
    }

    private async Task WriteAsync()
    {
        await foreach (var draft in _records.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try
            {
                _ = await _eventLog
                    .RecordAsync(draft, CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                Trace.TraceError(
                    "EventLog.TransferRecordFailure {0}.",
                    exception.GetType().Name);
            }
        }
    }

    private static bool TryMapStage(TransferState state, out EventStage stage)
    {
        switch (state)
        {
            case TransferState.Succeeded:
                stage = EventStage.Succeeded;
                return true;
            case TransferState.Failed:
                stage = EventStage.Failed;
                return true;
            case TransferState.Canceled:
                stage = EventStage.Cancelled;
                return true;
            case TransferState.NeedsReview:
                stage = EventStage.Unknown;
                return true;
            default:
                stage = default;
                return false;
        }
    }
}
