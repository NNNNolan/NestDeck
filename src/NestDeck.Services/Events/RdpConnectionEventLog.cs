using System.Diagnostics;
using NestDeck.Core.Connections;
using NestDeck.Core.Events;
using NestDeck.Rdp;

namespace NestDeck.Services.Events;

/// <summary>Records safe milestones for one RDP connection attempt.</summary>
public sealed class RdpConnectionEventLog(
    IEventLogService eventLog, TimeProvider clock, Guid hostId, Guid sessionId)
{
    private readonly Lock _gate = new();
    private Task _writes = Task.CompletedTask;
    private bool _connectionRecorded;
    private bool _certificateRejected;

    /// <summary>Observes the session's results before the caller starts it.</summary>
    public void Attach(RdpSession session)
    {
        session.CertificateDecisionMade += RecordCertificateDecision;
        session.StatusChanged += OnStatusChanged;
    }

    /// <summary>Records a failure before native session ownership was handed to the caller.</summary>
    public Task RecordCreationFailureAsync(Exception exception)
    {
        lock (_gate)
        {
            var cancelled = exception is OperationCanceledException;
            RecordConnection(cancelled ? EventStage.Cancelled : EventStage.Failed,
                cancelled ? null : MapFailure(exception));
            return _writes;
        }
    }

    /// <summary>Waits for outcomes captured before the session finished disposing.</summary>
    public Task FlushAsync()
    {
        lock (_gate)
        {
            return _writes;
        }
    }

    private void RecordCertificateDecision(RdpCertificateDecision decision)
    {
        lock (_gate)
        {
            var rejected = decision == RdpCertificateDecision.Reject;
            _certificateRejected |= rejected;
            Enqueue(EventCategory.HostTrust, rejected ? EventStage.Denied : EventStage.Succeeded);
        }
    }

    private void OnStatusChanged(RdpSessionStatus status)
    {
        try
        {
            RecordStatus(status);
        }
        catch (Exception)
        {
            Trace.TraceError("EventLog.RdpStatusCaptureFailure");
        }
    }

    private void RecordStatus(RdpSessionStatus status)
    {
        lock (_gate)
        {
            if (_connectionRecorded)
            {
                return;
            }

            switch (status.State)
            {
                case RdpSessionState.Connected:
                    Enqueue(EventCategory.Authentication, EventStage.Succeeded);
                    RecordConnection(EventStage.Succeeded);
                    break;
                case RdpSessionState.Failed:
                case RdpSessionState.Disconnected:
                case RdpSessionState.Cancelled:
                    RecordTerminalStatus(status);
                    break;
            }
        }
    }

    private void RecordTerminalStatus(RdpSessionStatus status)
    {
        if (status.CancelReason == RdpCancelReason.Timeout)
        {
            RecordConnection(EventStage.Failed, EventFailureReason.Timeout);
        }
        else if (status.State == RdpSessionState.Cancelled ||
                 status.CancelReason == RdpCancelReason.User)
        {
            RecordConnection(EventStage.Cancelled);
        }
        else if (_certificateRejected)
        {
            RecordConnection(EventStage.Denied);
        }
        else
        {
            var reason = MapStatusFailure(status);
            if (reason == EventFailureReason.Authentication)
            {
                Enqueue(EventCategory.Authentication, EventStage.Failed, reason);
            }

            RecordConnection(EventStage.Failed, reason);
        }
    }

    private static EventFailureReason MapStatusFailure(RdpSessionStatus status)
    {
        if (status.LogonErrorType != 0 || status.LogonErrorInfo != 0)
        {
            return EventFailureReason.Authentication;
        }

        return status.Failure switch
        {
            { } failure => MapFailure(failure),
            null when status.State == RdpSessionState.Disconnected =>
                EventFailureReason.Disconnected,
            null => EventFailureReason.Unknown
        };
    }

    private static EventFailureReason MapFailure(Exception failure) => failure switch
    {
        HostConnectionException exception => EventFailureReasonMapper.Map(exception.Error),
        TimeoutException => EventFailureReason.Timeout,
        RdpBridgeException => EventFailureReason.Protocol,
        ArgumentException => EventFailureReason.Configuration,
        _ => EventFailureReason.Unknown,
    };

    private void RecordConnection(EventStage stage, EventFailureReason? reason = null)
    {
        if (!_connectionRecorded)
        {
            _connectionRecorded = true;
            Enqueue(EventCategory.Connection, stage, reason);
        }
    }

    private void Enqueue(EventCategory category, EventStage stage, EventFailureReason? reason = null)
    {
        var draft = new EventLogDraft
        {
            OccurredUtc = clock.GetUtcNow(),
            Protocol = EventProtocol.Rdp,
            Category = category,
            Stage = stage,
            FailureReason = reason,
            HostId = hostId == Guid.Empty ? null : hostId,
            SessionId = sessionId,
        };
        // Never do storage work on the native callback thread.
        _writes = _writes.ContinueWith(_ => WriteAsync(draft), CancellationToken.None,
            TaskContinuationOptions.None, TaskScheduler.Default).Unwrap();
    }

    private Task WriteAsync(EventLogDraft draft) => EventRecordingGuard.BestEffortAsync(async () =>
    {
        _ = await eventLog.RecordAsync(draft, CancellationToken.None).ConfigureAwait(false);
    }).AsTask();
}
