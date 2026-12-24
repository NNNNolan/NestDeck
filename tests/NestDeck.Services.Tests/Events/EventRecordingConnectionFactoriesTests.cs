using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.Core.Connections;
using NestDeck.Core.Events;
using NestDeck.Core.Files;
using NestDeck.Core.Hosts;
using NestDeck.Core.Security;
using NestDeck.Services.Events;
using NestDeck.Services.Sessions;
using NestDeck.Services.Tests.Fakes;
using NestDeck.Protocols.Vnc;

namespace NestDeck.Services.Tests.Events;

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
    [DataRow(HostConnectionError.Authentication)]
    [DataRow(HostConnectionError.ProxyCredentials)]
    public async Task SftpAuthenticationFailure_UsesOneCorrelationIdForObservedEvents(HostConnectionError error)
    {
        var inner = new FakeSftpConnectionFactory
        {
            Connect = (_, _, _) => throw new HostConnectionException(error, "SFTP authentication failed."),
        };
        var eventLog = new RecordingEventLogService();
        var factory = new EventRecordingSftpConnectionFactory(inner, eventLog);

        var thrown = await Assert.ThrowsExactlyAsync<HostConnectionException>(
            async () => await factory.ConnectSftpAsync(
                CreateHost(),
                new FakeSshConnectionInteraction(),
                CancellationToken.None));

        Assert.AreEqual(error, thrown.Error);
        CollectionAssert.AreEqual(
            new[] { EventCategory.Authentication, EventCategory.Sftp },
            eventLog.Drafts.Select(draft => draft.Category).ToArray());
        Assert.IsTrue(eventLog.Drafts.All(draft => draft.Stage == EventStage.Failed));
        Assert.IsTrue(eventLog.Drafts.All(draft => draft.FailureReason == EventFailureReason.Authentication));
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

    [TestMethod]
    public async Task TerminalSuccess_RecordsProtocolAndReturnsSession()
    {
        var session = new FakeTerminalSession();
        var inner = new FakeTerminalConnectionFactory
        {
            Connect = (_, _) => ValueTask.FromResult<ITerminalSession>(session),
        };
        var eventLog = new RecordingEventLogService();
        var factory = new EventRecordingTerminalConnectionFactory(inner, eventLog);
        var host = CreateHost() with { Protocol = ConnectionProtocol.Serial };

        var connected = await factory.ConnectAsync(host, CancellationToken.None);

        Assert.AreSame(session, connected);
        Assert.AreEqual(1, eventLog.Drafts.Count);
        Assert.AreEqual(EventProtocol.Serial, eventLog.Drafts[0].Protocol);
        Assert.AreEqual(EventStage.Succeeded, eventLog.Drafts[0].Stage);
    }

    [TestMethod]
    public async Task TerminalFailure_RecordsMappedFailureAndPreservesException()
    {
        var failure = new HostConnectionException(
            HostConnectionError.Network,
            "The Telnet service is unreachable.");
        var inner = new FakeTerminalConnectionFactory
        {
            Connect = (_, _) => ValueTask.FromException<ITerminalSession>(failure),
        };
        var eventLog = new RecordingEventLogService();
        var factory = new EventRecordingTerminalConnectionFactory(inner, eventLog);
        var host = CreateHost() with { Protocol = ConnectionProtocol.Telnet, Port = 23 };

        var thrown = await Assert.ThrowsExactlyAsync<HostConnectionException>(
            async () => await factory.ConnectAsync(host, CancellationToken.None));

        Assert.AreSame(failure, thrown);
        Assert.AreEqual(1, eventLog.Drafts.Count);
        Assert.AreEqual(EventProtocol.Telnet, eventLog.Drafts[0].Protocol);
        Assert.AreEqual(EventStage.Failed, eventLog.Drafts[0].Stage);
        Assert.AreEqual(EventFailureReason.Network, eventLog.Drafts[0].FailureReason);
    }

    [TestMethod]
    public async Task VncCancellation_RecordsCancelledAndRethrows()
    {
        using var cancellation = new CancellationTokenSource();
        var inner = new FakeVncSessionFactory
        {
            Connect = async (_, _, token) =>
            {
                await Task.Delay(Timeout.Infinite, token);
                throw new InvalidOperationException("unreachable");
            },
        };
        var eventLog = new RecordingEventLogService();
        var factory = new EventRecordingVncSessionFactory(inner, eventLog);
        var host = CreateHost() with { Protocol = ConnectionProtocol.Vnc, Port = 5900 };

        var task = factory.ConnectAsync(
            host,
            new FakeVncInteraction(),
            cancellation.Token);
        cancellation.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(
            async () => await task);
        Assert.AreEqual(1, eventLog.Drafts.Count);
        Assert.AreEqual(EventProtocol.Vnc, eventLog.Drafts[0].Protocol);
        Assert.AreEqual(EventStage.Cancelled, eventLog.Drafts[0].Stage);
    }

    [TestMethod]
    public async Task VncLoggingFailure_DoesNotHideReturnedSession()
    {
        var session = new FakeVncSession();
        var inner = new FakeVncSessionFactory
        {
            Connect = (_, _, _) => ValueTask.FromResult<IVncSession>(session),
        };
        var eventLog = new RecordingEventLogService
        {
            RecordFailure = new InvalidOperationException("sensitive database detail"),
        };
        var factory = new EventRecordingVncSessionFactory(inner, eventLog);
        var host = CreateHost() with { Protocol = ConnectionProtocol.Vnc, Port = 5900 };

        var connected = await factory.ConnectAsync(
            host,
            new FakeVncInteraction(),
            CancellationToken.None);

        Assert.AreSame(session, connected);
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

        public Task<int> PurgeExpiredAsync(
            int retentionDays,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(0);
        }
    }

    private sealed class FakeTerminalConnectionFactory : ITerminalConnectionFactory
    {
        public Func<HostProfile, CancellationToken, ValueTask<ITerminalSession>> Connect
        {
            get;
            set;
        } = static (_, _) => ValueTask.FromException<ITerminalSession>(
            new InvalidOperationException("Not configured."));

        public ValueTask<ITerminalSession> ConnectAsync(
            HostProfile host,
            CancellationToken cancellationToken = default) =>
            Connect(host, cancellationToken);
    }

    private sealed class FakeTerminalSession : ITerminalSession
    {
        public bool IsConnected => true;

        public ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(0);

        public ValueTask WriteAsync(
            ReadOnlyMemory<byte> data,
            CancellationToken cancellationToken = default) =>
            ValueTask.CompletedTask;

        public ValueTask ResizeAsync(
            int columns,
            int rows,
            CancellationToken cancellationToken = default) =>
            ValueTask.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeVncSessionFactory : IVncSessionFactory
    {
        public Func<HostProfile, IVncConnectionInteraction, CancellationToken, ValueTask<IVncSession>>
            Connect
        {
            get;
            set;
        } = static (_, _, _) => ValueTask.FromException<IVncSession>(
            new InvalidOperationException("Not configured."));

        public ValueTask<IVncSession> ConnectAsync(
            HostProfile host,
            IVncConnectionInteraction interaction,
            CancellationToken cancellationToken) =>
            Connect(host, interaction, cancellationToken);
    }

    private sealed class FakeVncInteraction : IVncConnectionInteraction
    {
        public ValueTask<VncCredentials?> RequestCredentialAsync(
            VncCredentialRequest request,
            CancellationToken cancellationToken) =>
            ValueTask.FromResult<VncCredentials?>(null);

        public ValueTask<VncCertificateDecision> VerifyCertificateAsync(
            VncCertificateRequest request,
            CancellationToken cancellationToken) =>
            ValueTask.FromResult(VncCertificateDecision.Reject);
    }

    private sealed class FakeVncSession : IVncSession
    {
        public event Action? FrameAvailable
        {
            add { }
            remove { }
        }

        public event Action<Exception?>? Disconnected
        {
            add { }
            remove { }
        }

        public event Action<VncPointer>? PointerChanged
        {
            add { }
            remove { }
        }

        public event Action<string>? ClipboardReceived
        {
            add { }
            remove { }
        }

        public event Action? InfoChanged
        {
            add { }
            remove { }
        }

        public event Action<Exception>? AudioFailed
        {
            add { }
            remove { }
        }

        public bool IsConnected => true;

        public VncSessionInfo Info { get; } = new("3.8", "None", "Event VNC", false);

        public string LastEncoding => "Raw";

        public bool CanResize => false;

        public bool SupportsScanCodes => false;

        public bool AudioActive => false;

        public IVncFileTransfer? FileTransfer => null;

        public VncFrameCopy CopyFrame(
            Span<byte> destination,
            int stride,
            int width,
            int height,
            bool full = false) => default;

        public Task KeyAsync(
            uint keysym,
            uint scanCode,
            bool down,
            CancellationToken ct = default) => Task.CompletedTask;

        public Task PointerAsync(
            VncButtons buttons,
            int x,
            int y,
            CancellationToken ct = default) => Task.CompletedTask;

        public Task SendClipboardAsync(
            string text,
            CancellationToken ct = default) => Task.CompletedTask;

        public Task RequestResizeAsync(
            int width,
            int height,
            CancellationToken ct = default) => Task.CompletedTask;

        public Task SetDisplayUpdatesAsync(
            bool visible,
            CancellationToken ct = default) => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
