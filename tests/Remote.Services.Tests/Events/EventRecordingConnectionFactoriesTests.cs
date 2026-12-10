using Microsoft.VisualStudio.TestTools.UnitTesting;
using Remote.Core.Connections;
using Remote.Core.Events;
using Remote.Core.Files;
using Remote.Core.Hosts;
using Remote.Services.Events;
using Remote.Services.Sessions;
using Remote.Services.Tests.Fakes;

namespace Remote.Services.Tests.Events;

[TestClass]
public sealed class EventRecordingConnectionFactoriesTests
{
    [TestMethod]
    public async Task SshSuccess_RecordsTrustAuthenticationAndConnectionWithRuntimeSessionId()
    {
        var session = new FakeSshSessionConnection();
        var inner = new FakeSshConnectionFactory
        {
            Connect = (_, _, progress, _) =>
            {
                progress?.Report(SshConnectionPhase.VerifyingHostKey);
                progress?.Report(SshConnectionPhase.Authenticating);
                return ValueTask.FromResult<ISshSessionConnection>(session);
            },
        };
        var eventLog = new RecordingEventLogService();
        var factory = new EventRecordingSshConnectionFactory(inner, eventLog);
        var host = CreateHost();
        var sessionId = Guid.NewGuid();

        await using var connection = await factory.ConnectAsync(
            host,
            new FakeSshConnectionInteraction(),
            new SessionProgress(sessionId),
            CancellationToken.None);

        Assert.AreSame(session, connection);
        CollectionAssert.AreEqual(
            new[]
            {
                (EventCategory.HostTrust, EventStage.Succeeded),
                (EventCategory.Authentication, EventStage.Succeeded),
                (EventCategory.Connection, EventStage.Succeeded),
            },
            eventLog.Drafts.Select(draft => (draft.Category, draft.Stage)).ToArray());
        Assert.IsTrue(eventLog.Drafts.All(draft => draft.HostId == host.Id));
        Assert.IsTrue(eventLog.Drafts.All(draft => draft.SessionId == sessionId));
    }

    [TestMethod]
    public async Task SshTrustIsNotReportedFromVerificationPhaseAlone()
    {
        var inner = new FakeSshConnectionFactory
        {
            Connect = (_, _, progress, _) =>
            {
                progress?.Report(SshConnectionPhase.VerifyingHostKey);
                throw new HostConnectionException(HostConnectionError.Timeout, "timed out");
            },
        };
        var eventLog = new RecordingEventLogService();
        var factory = new EventRecordingSshConnectionFactory(inner, eventLog);

        await Assert.ThrowsExactlyAsync<HostConnectionException>(
            async () => await factory.ConnectAsync(
                CreateHost(),
                new FakeSshConnectionInteraction(),
                new SessionProgress(Guid.NewGuid()),
                CancellationToken.None));

        Assert.AreEqual(1, eventLog.Drafts.Count);
        Assert.AreEqual(EventCategory.Connection, eventLog.Drafts[0].Category);
        Assert.AreEqual(EventStage.Failed, eventLog.Drafts[0].Stage);
        Assert.AreEqual(EventFailureReason.Timeout, eventLog.Drafts[0].FailureReason);
    }

    [TestMethod]
    public async Task SshAuthenticationFailure_PreservesExceptionAndRecordsFailureCategories()
    {
        var failure = new HostConnectionException(
            HostConnectionError.Authentication,
            "The server rejected the password.");
        var inner = new FakeSshConnectionFactory
        {
            Connect = (_, _, progress, _) =>
            {
                progress?.Report(SshConnectionPhase.VerifyingHostKey);
                progress?.Report(SshConnectionPhase.Authenticating);
                throw failure;
            },
        };
        var eventLog = new RecordingEventLogService();
        var factory = new EventRecordingSshConnectionFactory(inner, eventLog);

        var thrown = await Assert.ThrowsExactlyAsync<HostConnectionException>(
            async () => await factory.ConnectAsync(
                CreateHost(),
                new FakeSshConnectionInteraction(),
                new SessionProgress(Guid.NewGuid()),
                CancellationToken.None));

        Assert.AreSame(failure, thrown);
        CollectionAssert.AreEqual(
            new[]
            {
                (EventCategory.HostTrust, EventStage.Succeeded),
                (EventCategory.Authentication, EventStage.Failed),
                (EventCategory.Connection, EventStage.Failed),
            },
            eventLog.Drafts.Select(draft => (draft.Category, draft.Stage)).ToArray());
        Assert.IsFalse(eventLog.Drafts.Any(draft =>
            draft.FailureReason is EventFailureReason.Unknown));
    }

    [TestMethod]
    public async Task SshLoggingFailure_DoesNotHideReturnedConnection()
    {
        var session = new FakeSshSessionConnection();
        var inner = new FakeSshConnectionFactory
        {
            Connect = (_, _, progress, _) =>
            {
                progress?.Report(SshConnectionPhase.VerifyingHostKey);
                progress?.Report(SshConnectionPhase.Authenticating);
                return ValueTask.FromResult<ISshSessionConnection>(session);
            },
        };
        var eventLog = new RecordingEventLogService
        {
            RecordFailure = new InvalidOperationException("sensitive database detail"),
        };
        var factory = new EventRecordingSshConnectionFactory(inner, eventLog);

        await using var connection = await factory.ConnectAsync(
            CreateHost(),
            new FakeSshConnectionInteraction(),
            new SessionProgress(Guid.NewGuid()),
            CancellationToken.None);

        Assert.AreSame(session, connection);
    }

    [TestMethod]
    public async Task SftpSuccess_RecordsOneSftpEventAndReturnsSameSession()
    {
        var session = new FakeSftpDirectorySession();
        var inner = new FakeSftpConnectionFactory
        {
            Connect = (_, _, _) => ValueTask.FromResult<ISftpDirectorySession>(session),
        };
        var eventLog = new RecordingEventLogService();
        var factory = new EventRecordingSftpConnectionFactory(inner, eventLog);

        var connected = await factory.ConnectSftpAsync(
            CreateHost(),
            new FakeSshConnectionInteraction(),
            CancellationToken.None);

        Assert.AreSame(session, connected);
        Assert.AreEqual(1, eventLog.Drafts.Count);
        Assert.AreEqual(EventCategory.Sftp, eventLog.Drafts[0].Category);
        Assert.AreEqual(EventStage.Succeeded, eventLog.Drafts[0].Stage);
        Assert.IsNotNull(eventLog.Drafts[0].SessionId);
        Assert.AreNotEqual(Guid.Empty, eventLog.Drafts[0].SessionId);
        await connected.DisposeAsync();
    }

    [TestMethod]
    public async Task SftpAuthenticationFailure_UsesOneCorrelationIdForObservedEvents()
    {
        var inner = new FakeSftpConnectionFactory
        {
            Connect = (_, _, _) => throw new HostConnectionException(
                HostConnectionError.Authentication,
                "SFTP authentication failed."),
        };
        var eventLog = new RecordingEventLogService();
        var factory = new EventRecordingSftpConnectionFactory(inner, eventLog);

        var thrown = await Assert.ThrowsExactlyAsync<HostConnectionException>(
            async () => await factory.ConnectSftpAsync(
                CreateHost(),
                new FakeSshConnectionInteraction(),
                CancellationToken.None));

        Assert.AreEqual(HostConnectionError.Authentication, thrown.Error);
        CollectionAssert.AreEqual(
            new[] { EventCategory.Authentication, EventCategory.Sftp },
            eventLog.Drafts.Select(draft => draft.Category).ToArray());
        Assert.IsTrue(eventLog.Drafts.All(draft => draft.Stage == EventStage.Failed));
        Assert.AreEqual(1, eventLog.Drafts.Select(draft => draft.SessionId).Distinct().Count());
    }

    [TestMethod]
    public async Task SftpLoggingFailure_DoesNotHideReturnedSession()
    {
        var session = new FakeSftpDirectorySession();
        var inner = new FakeSftpConnectionFactory
        {
            Connect = (_, _, _) => ValueTask.FromResult<ISftpDirectorySession>(session),
        };
        var eventLog = new RecordingEventLogService
        {
            RecordFailure = new InvalidOperationException("sensitive database detail"),
        };
        var factory = new EventRecordingSftpConnectionFactory(inner, eventLog);

        var connected = await factory.ConnectSftpAsync(
            CreateHost(),
            new FakeSshConnectionInteraction(),
            CancellationToken.None);

        Assert.AreSame(session, connected);
        await connected.DisposeAsync();
    }

    private static HostProfile CreateHost()
    {
        return new HostProfile
        {
            Id = Guid.NewGuid(),
            Name = "Event host",
            Address = "event.example.com",
            Port = 22,
            Username = "operator",
            Protocol = ConnectionProtocol.Ssh,
            Revision = 1,
        };
    }

    private sealed class SessionProgress(Guid sessionId)
        : IProgress<SshConnectionPhase>, IEventConnectionContext
    {
        public Guid SessionId { get; } = sessionId;

        public void Report(SshConnectionPhase value)
        {
        }
    }

    private sealed class RecordingEventLogService : IEventLogService
    {
        public List<EventLogDraft> Drafts { get; } = [];

        public Exception? RecordFailure { get; set; }

        public event EventHandler<EventLogWriteFailedEventArgs>? WriteFailed
        {
            add { }
            remove { }
        }

        public Task<IReadOnlyList<EventLogEntry>> QueryAsync(
            EventLogQuery query,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult<IReadOnlyList<EventLogEntry>>([]);
        }

        public ValueTask<EventLogWriteResult> RecordAsync(
            EventLogDraft draft,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (RecordFailure is not null)
            {
                throw RecordFailure;
            }

            Drafts.Add(draft);
            return ValueTask.FromResult(EventLogWriteResult.Recorded);
        }
    }
}
