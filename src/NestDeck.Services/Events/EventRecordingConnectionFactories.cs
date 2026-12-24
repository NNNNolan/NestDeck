using System.Diagnostics;
using NestDeck.Core.Connections;
using NestDeck.Core.Events;
using NestDeck.Core.Files;
using NestDeck.Core.Hosts;
using NestDeck.Services.Sessions;

namespace NestDeck.Services.Events;

/// <summary>
/// Records observable SSH connection milestones without changing connection outcomes.
/// </summary>
public sealed class EventRecordingSshConnectionFactory : ISshConnectionFactory
{
    private readonly ISshConnectionFactory _inner;
    private readonly IEventLogService _eventLog;

    public EventRecordingSshConnectionFactory(
        ISshConnectionFactory inner,
        IEventLogService eventLog)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _eventLog = eventLog ?? throw new ArgumentNullException(nameof(eventLog));
    }

    /// <inheritdoc />
    public async ValueTask<ISshSessionConnection> ConnectAsync(
        HostProfile host,
        ISshConnectionInteraction interaction,
        IProgress<SshConnectionPhase>? progress,
        CancellationToken cancellationToken)
    {
        var sessionId = progress is IEventConnectionContext context
            ? context.SessionId
            : (Guid?)null;
        var monitor = new ConnectionMonitor(progress);
        ISshSessionConnection connection;
        try
        {
            connection = await _inner
                .ConnectAsync(host, interaction, monitor, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await EventRecordingGuard.BestEffortAsync(
                () => RecordSshCancellationAsync(host, sessionId)).ConfigureAwait(false);
            throw;
        }
        catch (HostConnectionException exception)
        {
            await EventRecordingGuard.BestEffortAsync(
                () => RecordSshFailureAsync(
                    host,
                    sessionId,
                    monitor,
                    exception.Error)).ConfigureAwait(false);
            throw;
        }
        catch (Exception)
        {
            await EventRecordingGuard.BestEffortAsync(
                () => RecordSshFailureAsync(
                    host,
                    sessionId,
                    monitor,
                    EventFailureReason.Unknown,
                    EventStage.Failed,
                    trustFailed: false)).ConfigureAwait(false);
            throw;
        }

        await EventRecordingGuard.BestEffortAsync(
            () => RecordSshSuccessAsync(host, sessionId, monitor)).ConfigureAwait(false);
        return connection;
    }

    private async ValueTask RecordSshSuccessAsync(
        HostProfile host,
        Guid? sessionId,
        ConnectionMonitor monitor)
    {
        if (monitor.VerifiedHostKey && monitor.AuthenticationStarted)
        {
            await RecordAsync(
                EventProtocol.Ssh,
                EventCategory.HostTrust,
                EventStage.Succeeded,
                failureReason: null,
                host,
                sessionId).ConfigureAwait(false);
        }

        if (monitor.AuthenticationStarted)
        {
            await RecordAsync(
                EventProtocol.Ssh,
                EventCategory.Authentication,
                EventStage.Succeeded,
                failureReason: null,
                host,
                sessionId).ConfigureAwait(false);
        }

        await RecordAsync(
            EventProtocol.Ssh,
            EventCategory.Connection,
            EventStage.Succeeded,
            failureReason: null,
            host,
            sessionId).ConfigureAwait(false);
    }

    private async ValueTask RecordSshFailureAsync(
        HostProfile host,
        Guid? sessionId,
        ConnectionMonitor monitor,
        HostConnectionError error)
    {
        await RecordSshFailureAsync(
            host,
            sessionId,
            monitor,
            EventFailureReasonMapper.Map(error),
            error is HostConnectionError.HostKeyRejected
                ? EventStage.Denied
                : EventStage.Failed,
            error is HostConnectionError.HostKeyRejected or
                HostConnectionError.HostKeyVerificationUnavailable).ConfigureAwait(false);
    }

    private async ValueTask RecordSshFailureAsync(
        HostProfile host,
        Guid? sessionId,
        ConnectionMonitor monitor,
        EventFailureReason reason,
        EventStage trustFailureStage,
        bool trustFailed)
    {
        if (trustFailed)
        {
            await RecordAsync(
                EventProtocol.Ssh,
                EventCategory.HostTrust,
                trustFailureStage,
                reason,
                host,
                sessionId).ConfigureAwait(false);
        }
        else if (monitor.VerifiedHostKey && monitor.AuthenticationStarted)
        {
            await RecordAsync(
                EventProtocol.Ssh,
                EventCategory.HostTrust,
                EventStage.Succeeded,
                failureReason: null,
                host,
                sessionId).ConfigureAwait(false);
        }

        if (reason is EventFailureReason.Authentication or EventFailureReason.PrivateKey)
        {
            await RecordAsync(
                EventProtocol.Ssh,
                EventCategory.Authentication,
                EventStage.Failed,
                reason,
                host,
                sessionId).ConfigureAwait(false);
        }

        await RecordAsync(
            EventProtocol.Ssh,
            EventCategory.Connection,
            EventStage.Failed,
            reason,
            host,
            sessionId).ConfigureAwait(false);
    }

    private ValueTask RecordSshCancellationAsync(HostProfile host, Guid? sessionId)
    {
        return RecordAsync(
            EventProtocol.Ssh,
            EventCategory.Connection,
            EventStage.Cancelled,
            failureReason: null,
            host,
            sessionId);
    }

    private async ValueTask RecordAsync(
        EventProtocol protocol,
        EventCategory category,
        EventStage stage,
        EventFailureReason? failureReason,
        HostProfile host,
        Guid? sessionId)
    {
        _ = await _eventLog.RecordAsync(
            new EventLogDraft
            {
                Protocol = protocol,
                Category = category,
                Stage = stage,
                FailureReason = failureReason,
                HostId = host.Id == Guid.Empty ? null : host.Id,
                SessionId = sessionId == Guid.Empty ? null : sessionId,
            },
            CancellationToken.None).ConfigureAwait(false);
    }

    private sealed class ConnectionMonitor(IProgress<SshConnectionPhase>? inner)
        : IProgress<SshConnectionPhase>
    {
        private int _verifiedHostKey;
        private int _authenticationStarted;

        public bool VerifiedHostKey => Volatile.Read(ref _verifiedHostKey) != 0;

        public bool AuthenticationStarted => Volatile.Read(ref _authenticationStarted) != 0;

        public void Report(SshConnectionPhase value)
        {
            if (value is SshConnectionPhase.VerifyingHostKey or
                SshConnectionPhase.AwaitingHostKeyDecision)
            {
                Interlocked.Exchange(ref _verifiedHostKey, 1);
            }

            if (value == SshConnectionPhase.Authenticating)
            {
                Interlocked.Exchange(ref _authenticationStarted, 1);
            }

            inner?.Report(value);
        }
    }
}

/// <summary>
/// Records independent SFTP login outcomes without claiming unobserved trust or authentication steps.
/// </summary>
public sealed class EventRecordingSftpConnectionFactory : ISftpConnectionFactory
{
    private readonly ISftpConnectionFactory _inner;
    private readonly IEventLogService _eventLog;

    public EventRecordingSftpConnectionFactory(
        ISftpConnectionFactory inner,
        IEventLogService eventLog)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _eventLog = eventLog ?? throw new ArgumentNullException(nameof(eventLog));
    }

    /// <inheritdoc />
    public async ValueTask<ISftpDirectorySession> ConnectSftpAsync(
        HostProfile host,
        ISshConnectionInteraction interaction,
        CancellationToken cancellationToken)
    {
        var correlationId = Guid.NewGuid();
        ISftpDirectorySession session;
        try
        {
            session = await _inner
                .ConnectSftpAsync(host, interaction, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await EventRecordingGuard.BestEffortAsync(
                () => RecordAsync(
                    host,
                    correlationId,
                    EventCategory.Sftp,
                    EventStage.Cancelled,
                    failureReason: null)).ConfigureAwait(false);
            throw;
        }
        catch (HostConnectionException exception)
        {
            await EventRecordingGuard.BestEffortAsync(
                () => RecordSftpFailureAsync(
                    host,
                    correlationId,
                    exception.Error)).ConfigureAwait(false);
            throw;
        }
        catch (Exception)
        {
            await EventRecordingGuard.BestEffortAsync(
                () => RecordSftpFailureAsync(
                    host,
                    correlationId,
                    EventFailureReason.Unknown,
                    trustFailureStage: null)).ConfigureAwait(false);
            throw;
        }

        await EventRecordingGuard.BestEffortAsync(
            () => RecordAsync(
                host,
                correlationId,
                EventCategory.Sftp,
                EventStage.Succeeded,
                failureReason: null)).ConfigureAwait(false);
        return session;
    }

    private async ValueTask RecordSftpFailureAsync(
        HostProfile host,
        Guid correlationId,
        HostConnectionError error)
    {
        await RecordSftpFailureAsync(
            host,
            correlationId,
            EventFailureReasonMapper.Map(error),
            error is HostConnectionError.HostKeyRejected
                ? EventStage.Denied
                : error is HostConnectionError.HostKeyVerificationUnavailable
                    ? EventStage.Failed
                    : null).ConfigureAwait(false);
    }

    private async ValueTask RecordSftpFailureAsync(
        HostProfile host,
        Guid correlationId,
        EventFailureReason reason,
        EventStage? trustFailureStage)
    {
        if (trustFailureStage is { } trustStage)
        {
            await RecordAsync(
                host,
                correlationId,
                EventCategory.HostTrust,
                trustStage,
                reason).ConfigureAwait(false);
        }
        else if (reason is EventFailureReason.Authentication or EventFailureReason.PrivateKey)
        {
            await RecordAsync(
                host,
                correlationId,
                EventCategory.Authentication,
                EventStage.Failed,
                reason).ConfigureAwait(false);
        }

        await RecordAsync(
            host,
            correlationId,
            EventCategory.Sftp,
            EventStage.Failed,
            reason).ConfigureAwait(false);
    }

    private async ValueTask RecordAsync(
        HostProfile host,
        Guid correlationId,
        EventCategory category,
        EventStage stage,
        EventFailureReason? failureReason)
    {
        _ = await _eventLog.RecordAsync(
            new EventLogDraft
            {
                Protocol = EventProtocol.Sftp,
                Category = category,
                Stage = stage,
                FailureReason = failureReason,
                HostId = host.Id == Guid.Empty ? null : host.Id,
                SessionId = correlationId,
            },
            CancellationToken.None).ConfigureAwait(false);
    }

}

internal static class EventRecordingGuard
{
    public static async ValueTask BestEffortAsync(Func<ValueTask> action)
    {
        try
        {
            await action().ConfigureAwait(false);
        }
        catch (Exception)
        {
            Trace.TraceError("EventLog.RecordUnexpectedFailure");
        }
    }
}

internal static class EventFailureReasonMapper
{
    public static EventFailureReason Map(HostConnectionError error)
    {
        return error switch
        {
            HostConnectionError.Network => EventFailureReason.Network,
            HostConnectionError.Timeout => EventFailureReason.Timeout,
            HostConnectionError.Authentication or HostConnectionError.ProxyCredentials =>
                EventFailureReason.Authentication,
            HostConnectionError.HostKeyRejected => EventFailureReason.HostKeyRejected,
            HostConnectionError.HostKeyVerificationUnavailable =>
                EventFailureReason.HostKeyUnavailable,
            HostConnectionError.PrivateKey => EventFailureReason.PrivateKey,
            HostConnectionError.Protocol => EventFailureReason.Protocol,
            HostConnectionError.Configuration => EventFailureReason.Configuration,
            HostConnectionError.Disconnected => EventFailureReason.Disconnected,
            _ => EventFailureReason.Unknown,
        };
    }
}
