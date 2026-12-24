using NestDeck.Core.Connections;
using NestDeck.Core.Events;
using NestDeck.Core.Hosts;
using NestDeck.Services.Sessions;

namespace NestDeck.Services.Events;

/// <summary>
/// Records observable terminal connection outcomes without claiming unobserved phases.
/// </summary>
public sealed class EventRecordingTerminalConnectionFactory : ITerminalConnectionFactory
{
    private readonly ITerminalConnectionFactory _inner;
    private readonly IEventLogService _eventLog;

    public EventRecordingTerminalConnectionFactory(
        ITerminalConnectionFactory inner,
        IEventLogService eventLog)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _eventLog = eventLog ?? throw new ArgumentNullException(nameof(eventLog));
    }

    /// <inheritdoc />
    public async ValueTask<ITerminalSession> ConnectAsync(
        HostProfile host,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(host);
        var protocol = host.Protocol switch
        {
            ConnectionProtocol.Serial => EventProtocol.Serial,
            ConnectionProtocol.Local => EventProtocol.Local,
            ConnectionProtocol.Telnet => EventProtocol.Telnet,
            _ => throw new HostConnectionException(HostConnectionError.Configuration, "Unsupported terminal protocol.")
        };
        var correlationId = Guid.NewGuid();
        ITerminalSession session;
        try
        {
            session = await _inner
                .ConnectAsync(host, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await EventConnectionLog.RecordAsync(
                _eventLog,
                protocol,
                host,
                correlationId,
                EventStage.Cancelled,
                failureReason: null).ConfigureAwait(false);
            throw;
        }
        catch (HostConnectionException exception)
        {
            await EventConnectionLog.RecordAsync(
                _eventLog,
                protocol,
                host,
                correlationId,
                exception.Error is HostConnectionError.HostKeyRejected
                    ? EventStage.Denied
                    : EventStage.Failed,
                EventFailureReasonMapper.Map(exception.Error)).ConfigureAwait(false);
            throw;
        }
        catch (Exception)
        {
            await EventConnectionLog.RecordAsync(
                _eventLog,
                protocol,
                host,
                correlationId,
                EventStage.Failed,
                EventFailureReason.Unknown).ConfigureAwait(false);
            throw;
        }

        await EventConnectionLog.RecordAsync(
            _eventLog,
            protocol,
            host,
            correlationId,
            EventStage.Succeeded,
            failureReason: null).ConfigureAwait(false);
        return session;
    }
}

/// <summary>
/// Records observable VNC connection outcomes without claiming unobserved phases.
/// </summary>
public sealed class EventRecordingVncSessionFactory : IVncSessionFactory
{
    private readonly IVncSessionFactory _inner;
    private readonly IEventLogService _eventLog;

    public EventRecordingVncSessionFactory(
        IVncSessionFactory inner,
        IEventLogService eventLog)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _eventLog = eventLog ?? throw new ArgumentNullException(nameof(eventLog));
    }

    /// <inheritdoc />
    public async ValueTask<NestDeck.Protocols.Vnc.IVncSession> ConnectAsync(
        HostProfile host,
        IVncConnectionInteraction interaction,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(host);
        var correlationId = Guid.NewGuid();
        NestDeck.Protocols.Vnc.IVncSession session;
        try
        {
            session = await _inner
                .ConnectAsync(host, interaction, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await EventConnectionLog.RecordAsync(
                _eventLog,
                EventProtocol.Vnc,
                host,
                correlationId,
                EventStage.Cancelled,
                failureReason: null).ConfigureAwait(false);
            throw;
        }
        catch (HostConnectionException exception)
        {
            await EventConnectionLog.RecordAsync(
                _eventLog,
                EventProtocol.Vnc,
                host,
                correlationId,
                exception.Error is HostConnectionError.HostKeyRejected
                    ? EventStage.Denied
                    : EventStage.Failed,
                EventFailureReasonMapper.Map(exception.Error)).ConfigureAwait(false);
            throw;
        }
        catch (Exception)
        {
            await EventConnectionLog.RecordAsync(
                _eventLog,
                EventProtocol.Vnc,
                host,
                correlationId,
                EventStage.Failed,
                EventFailureReason.Unknown).ConfigureAwait(false);
            throw;
        }

        await EventConnectionLog.RecordAsync(
            _eventLog,
            EventProtocol.Vnc,
            host,
            correlationId,
            EventStage.Succeeded,
            failureReason: null).ConfigureAwait(false);
        return session;
    }
}

internal static class EventConnectionLog
{
    public static ValueTask RecordAsync(
        IEventLogService eventLog,
        EventProtocol protocol,
        HostProfile host,
        Guid correlationId,
        EventStage stage,
        EventFailureReason? failureReason)
    {
        return EventRecordingGuard.BestEffortAsync(async () =>
        {
            _ = await eventLog.RecordAsync(
                new EventLogDraft
                {
                    Protocol = protocol,
                    Category = EventCategory.Connection,
                    Stage = stage,
                    FailureReason = failureReason,
                    HostId = host.Id == Guid.Empty ? null : host.Id,
                    SessionId = correlationId,
                },
                CancellationToken.None).ConfigureAwait(false);
        });
    }
}
