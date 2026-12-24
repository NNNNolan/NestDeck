using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.Core.Connections;
using NestDeck.Core.Events;
using NestDeck.Core.Hosts;
using NestDeck.Core.Security;
using NestDeck.Rdp;
using NestDeck.Services;
using NestDeck.Services.Events;
using NestDeck.Services.Sessions;
using NestDeck.Services.Tests.Fakes;
using NestDeck.Protocols.Rdp;

namespace NestDeck.Services.Tests.Sessions;

[TestClass]
public sealed class RdpSessionFactoryTests
{
    [TestMethod]
    [DataRow("connected")]
    [DataRow("denied")]
    [DataRow("authentication")]
    [DataRow("cancelled")]
    public async Task RdpConnectionEventLog_RecordsObservedOutcomes(string outcome)
    {
        using var fixture = new FactoryFixture();
        var host = CreateHost();
        var sessionId = Guid.NewGuid();
        var store = new RdpEventLogStore();
        var recorder = new RdpConnectionEventLog(
            new EventLogService(store),
            TimeProvider.System,
            host.Id,
            sessionId);
        var interaction = new RecordingInteraction((_, _) =>
            ValueTask.FromResult<SecretMaterial?>(
                SecretMaterial.FromString("desktop-secret")));

        RdpCertificateRejectedException? rejection = null;
        if (outcome is "connected" or "denied")
        {
            using var key = RSA.Create(2048);
            var request = new CertificateRequest(
                "CN=desktop.example.com",
                key,
                HashAlgorithmName.SHA256,
                RSASignaturePadding.Pkcs1);
            var now = DateTimeOffset.UtcNow;
            using var certificate = request.CreateSelfSigned(
                now.AddDays(-1),
                now.AddDays(1));
            rejection = new RdpCertificateRejectedException(
                Encoding.UTF8.GetBytes(certificate.ExportCertificatePem()),
                new CryptographicException("untrusted certificate"));
        }

        var entered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Managed.ConnectHandler = outcome switch
        {
            "connected" => (_, attempt, _) => attempt == 1
                ? Task.FromException<RdpManagedConnection>(rejection!)
                : Task.FromResult(fixture.Managed.CreateConnection()),
            "denied" => (_, _, _) => Task.FromException<RdpManagedConnection>(
                rejection!),
            "authentication" => (_, _, _) =>
                Task.FromException<RdpManagedConnection>(
                    new HostConnectionException(
                        HostConnectionError.Authentication,
                        "The credentials were rejected.",
                        new InvalidOperationException("logon failed"))),
            "cancelled" => async (_, _, cancellationToken) =>
            {
                entered.TrySetResult();
                await Task.Delay(Timeout.Infinite, cancellationToken);
                throw new InvalidOperationException("unreachable");
            },
            _ => throw new InvalidOperationException("Unexpected outcome."),
        };

        await using var session = await fixture.Factory.CreateSessionAsync(
            host,
            interaction,
            CancellationToken.None);
        recorder.Attach(session);
        session.CertificateVerifier = (_, _) => Task.FromResult(
            outcome == "denied"
                ? RdpCertificateDecision.Reject
                : RdpCertificateDecision.AcceptOnce);
        session.Start();

        if (outcome == "connected")
        {
            await WaitForStateAsync(session, RdpSessionState.Connected);
            fixture.Managed.Sessions.Single().RaiseDisconnected(null);
        }
        else if (outcome == "cancelled")
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            session.Cancel(RdpCancelReason.User);
        }

        await session.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        await recorder.FlushAsync();
        var expected = outcome switch
        {
            "connected" => new[]
            {
                (EventCategory.HostTrust, EventStage.Succeeded),
                (EventCategory.Authentication, EventStage.Succeeded),
                (EventCategory.Connection, EventStage.Succeeded),
            },
            "denied" => new[]
            {
                (EventCategory.HostTrust, EventStage.Denied),
                (EventCategory.Connection, EventStage.Denied),
            },
            "authentication" => new[]
            {
                (EventCategory.Authentication, EventStage.Failed),
                (EventCategory.Connection, EventStage.Failed),
            },
            _ => new[]
            {
                (EventCategory.Connection, EventStage.Cancelled),
            },
        };
        CollectionAssert.AreEqual(
            expected,
            store.Drafts.Select(draft => (draft.Category, draft.Stage)).ToArray());
        Assert.IsTrue(store.Drafts.All(draft =>
            draft.Protocol == EventProtocol.Rdp &&
            draft.HostId == host.Id &&
            draft.SessionId == sessionId &&
            draft.TaskId is null &&
            draft.OccurredUtc?.Offset == TimeSpan.Zero &&
            draft.FailureReason ==
            (outcome == "authentication"
                ? EventFailureReason.Authentication
                : null)));
    }

    [TestMethod]
    public void ConstructorAndDispose_DoNotConnect()
    {
        using var fixture = new FactoryFixture();

        fixture.Factory.Dispose();
        fixture.Factory.Dispose();

        Assert.AreEqual(0, fixture.Managed.Attempts.Count);
    }

    [TestMethod]
    public void ServiceRegistration_ResolvesOneFactory()
    {
        var services = new ServiceCollection();
        var secretStore = new RecordingSecretStore();
        services.AddNestDeckServices(
            Path.Combine(
                Path.GetTempPath(),
                $"remote-rdp-{Guid.NewGuid():N}.db"));
        services.AddSingleton<ISecretStore>(secretStore);

        var registration = services.Single(descriptor =>
            descriptor.ServiceType == typeof(RdpSessionFactory));
        Assert.AreEqual(ServiceLifetime.Singleton, registration.Lifetime);

        using var provider = services.BuildServiceProvider();
        using var firstScope = provider.CreateScope();
        using var secondScope = provider.CreateScope();
        var first = firstScope.ServiceProvider
            .GetRequiredService<RdpSessionFactory>();
        var second = secondScope.ServiceProvider
            .GetRequiredService<RdpSessionFactory>();

        Assert.AreSame(first, second);
        Assert.AreSame(
            secretStore,
            firstScope.ServiceProvider.GetRequiredService<ISecretStore>());
    }

    [TestMethod]
    public async Task InvalidHostConfiguration_FailsBeforeCredentialOrConnect()
    {
        var cases = new[]
        {
            CreateHost(protocol: ConnectionProtocol.Ssh),
            CreateHost(id: Guid.Empty),
            CreateHost(strategy: (CredentialStrategy)int.MaxValue),
        };

        foreach (var host in cases)
        {
            using var fixture = new FactoryFixture();
            var interaction = new RecordingInteraction((_, _) =>
                throw new InvalidOperationException(
                    "A credential must not be requested."));

            await Assert.ThrowsAsync<HostConnectionException>(() =>
                fixture.Factory.CreateSessionAsync(
                    host,
                    interaction,
                    CancellationToken.None).AsTask());

            AssertNoCredentialOrConnect(fixture, interaction);
        }
    }

    [TestMethod]
    public async Task InvalidNetworkOrPlan_FailsBeforeCredentialOrConnect()
    {
        await AssertRejectedBeforeAccessAsync(
            CreateHost(port: 0),
            typeof(ArgumentOutOfRangeException));
        await AssertRejectedBeforeAccessAsync(
            CreateHost(options: new RdpOptions
            {
                DesktopWidth = 8193,
                DesktopHeight = 8193,
            }),
            typeof(ArgumentOutOfRangeException));
        await AssertRejectedBeforeAccessAsync(
            CreateHost(options: new RdpOptions
            {
                DesktopWidth = 16384,
                DesktopHeight = 16384,
            }),
            typeof(ArgumentOutOfRangeException));
        await AssertRejectedBeforeAccessAsync(
            CreateHost(options: new RdpOptions
            {
                DesktopWidth = 1280,
            }),
            typeof(ArgumentException));
        await AssertRejectedBeforeAccessAsync(
            CreateHost(options: new RdpOptions
            {
                GatewayMode = (RdpGatewayMode)int.MaxValue,
            }),
            typeof(HostConnectionException));
    }

    [TestMethod]
    public async Task CreateSession_ReturnsUnstartedSessionAndConnectsWithManagedOptions()
    {
        using var fixture = new FactoryFixture();
        SecretMaterial? requestedSecret = null;
        var interaction = new RecordingInteraction((request, _) =>
        {
            Assert.AreEqual(RdpCredentialKind.Desktop, request.Kind);
            Assert.IsFalse(request.ReferenceMissing);
            Assert.IsNull(request.StoreError);
            requestedSecret = SecretMaterial.FromString("desktop-secret");
            return ValueTask.FromResult<SecretMaterial?>(requestedSecret);
        });

        await using var session = await fixture.Factory.CreateSessionAsync(
            CreateHost(address: "DESKTOP.EXAMPLE.COM."),
            interaction,
            CancellationToken.None);

        Assert.AreEqual("desktop.example.com", session.Plan.Host);
        Assert.AreEqual(RdpSessionState.Created, session.State);
        Assert.AreEqual(0, fixture.Managed.Attempts.Count);

        await StartAndWaitConnectedAsync(session);

        var options = fixture.Managed.Attempts.Single();
        Assert.AreEqual("desktop.example.com", options.Host);
        Assert.AreEqual(3389, options.Port);
        Assert.AreEqual("operator", options.Username);
        Assert.AreEqual("desktop-secret", options.Password);
        Assert.AreEqual(session.Plan.DesktopWidth, options.Width);
        Assert.AreEqual(session.Plan.DesktopHeight, options.Height);
        Assert.AreEqual(32, options.ColorDepth);
        Assert.IsTrue(options.Clipboard);
        Assert.AreEqual(0, options.Drives.Count);
        Assert.IsNull(options.Gateway);
        AssertDisposed(requestedSecret!);
    }

    [TestMethod]
    public async Task ShareDrives_ConnectsWithReadyWindowsDrivesOrExplicitFolders()
    {
        using var fixture = new FactoryFixture();
        var interaction = new RecordingInteraction((_, _) =>
            ValueTask.FromResult<SecretMaterial?>(SecretMaterial.FromString("desktop-secret")));
        var sharing = new RdpDriveSharing(OperatingSystem.IsWindows(), [Path.GetTempPath()]);
        await using var session = await fixture.Factory.CreateSessionAsync(
            CreateHost(), interaction, sharing, CancellationToken.None);
        await StartAndWaitConnectedAsync(session);

        var drives = fixture.Managed.Attempts.Single().Drives;
        if (OperatingSystem.IsWindows())
        {
            var expected = DriveInfo.GetDrives().Where(drive => drive.IsReady)
                .Select(drive => new DriveMapping(drive.Name[..1], drive.Name)).ToArray();
            CollectionAssert.AreEquivalent(expected, drives.ToArray());
        }
        else
        {
            Assert.AreEqual(Path.TrimEndingDirectorySeparator(Path.GetTempPath()), drives.Single().LocalPath);
        }
    }

    [TestMethod]
    public async Task MaximumBackendDesktopSize_IsAccepted()
    {
        using var fixture = new FactoryFixture();
        var interaction = new RecordingInteraction((_, _) =>
            ValueTask.FromResult<SecretMaterial?>(
                SecretMaterial.FromString("desktop-secret")));

        await using var session = await fixture.Factory.CreateSessionAsync(
            CreateHost(options: new RdpOptions
            {
                DesktopWidth = 8192,
                DesktopHeight = 8192,
            }),
            interaction,
            CancellationToken.None);

        Assert.AreEqual(8192, session.Plan.DesktopWidth);
        Assert.AreEqual(8192, session.Plan.DesktopHeight);
        Assert.AreEqual(RdpSessionState.Created, session.State);
        Assert.AreEqual(0, fixture.Managed.Attempts.Count);
    }

    [TestMethod]
    public async Task ConcurrentCreates_ReturnIndependentUnstartedSessions()
    {
        using var fixture = new FactoryFixture();
        var host = CreateHost();
        var firstEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var secondEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var firstRelease = new TaskCompletionSource<SecretMaterial?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var secondRelease = new TaskCompletionSource<SecretMaterial?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var firstInteraction = new RecordingInteraction((_, _) =>
        {
            firstEntered.TrySetResult();
            return new ValueTask<SecretMaterial?>(firstRelease.Task);
        });
        var secondInteraction = new RecordingInteraction((_, _) =>
        {
            secondEntered.TrySetResult();
            return new ValueTask<SecretMaterial?>(secondRelease.Task);
        });

        var firstTask = fixture.Factory.CreateSessionAsync(
            host,
            firstInteraction,
            CancellationToken.None).AsTask();
        await firstEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var secondTask = fixture.Factory.CreateSessionAsync(
            host,
            secondInteraction,
            CancellationToken.None).AsTask();
        await secondEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.IsFalse(firstTask.IsCompleted);
        Assert.IsFalse(secondTask.IsCompleted);
        firstRelease.SetResult(SecretMaterial.FromString("first-secret"));
        secondRelease.SetResult(SecretMaterial.FromString("second-secret"));
        var sessions = await Task.WhenAll(firstTask, secondTask);
        try
        {
            Assert.IsTrue(sessions.All(session =>
                session.State == RdpSessionState.Created));
            Assert.AreEqual(0, fixture.Managed.Attempts.Count);
        }
        finally
        {
            foreach (var session in sessions)
            {
                await session.DisposeAsync();
            }
        }
    }

    [TestMethod]
    public async Task DesktopAskEachTime_RequestsCredentialWithoutReadingStore()
    {
        using var fixture = new FactoryFixture();
        fixture.Secrets.Handler = static (_, _) =>
            throw new InvalidOperationException(
                "The stored secret must not be read.");
        SecretMaterial? requestedSecret = null;
        var interaction = new RecordingInteraction((request, _) =>
        {
            Assert.AreEqual(RdpCredentialKind.Desktop, request.Kind);
            Assert.IsFalse(request.ReferenceMissing);
            Assert.IsNull(request.StoreError);
            requestedSecret = SecretMaterial.FromString("typed-secret");
            return ValueTask.FromResult<SecretMaterial?>(requestedSecret);
        });

        await using var session = await fixture.Factory.CreateSessionAsync(
            CreateHost(),
            interaction,
            CancellationToken.None);
        await StartAndWaitConnectedAsync(session);

        Assert.AreEqual(0, fixture.Secrets.ResolveCalls);
        Assert.AreEqual(1, interaction.Requests.Count);
        Assert.AreEqual("typed-secret", fixture.Managed.Attempts.Single().Password);
        AssertDisposed(requestedSecret!);
    }

    [TestMethod]
    public async Task DesktopStoredReference_ResolvesCredentialWithoutPrompting()
    {
        using var fixture = new FactoryFixture();
        var host = CreateHost(strategy: CredentialStrategy.StoredReference);
        var reference = HostSecretReferences.CreateRdpLogin(
            host.Id,
            Guid.NewGuid());
        host = host with { CredentialReference = reference.Value };
        SecretMaterial? storedSecret = null;
        fixture.Secrets.Handler = (resolved, _) =>
        {
            Assert.AreEqual(reference.Value, resolved.Value);
            storedSecret = SecretMaterial.FromString("stored-secret");
            return ValueTask.FromResult<SecretMaterial?>(storedSecret);
        };
        var interaction = new RecordingInteraction((_, _) =>
            throw new InvalidOperationException(
                "A credential must not be requested."));

        await using var session = await fixture.Factory.CreateSessionAsync(
            host,
            interaction,
            CancellationToken.None);
        await StartAndWaitConnectedAsync(session);

        Assert.AreEqual(1, fixture.Secrets.ResolveCalls);
        Assert.AreEqual(0, interaction.Requests.Count);
        Assert.AreEqual("stored-secret", fixture.Managed.Attempts.Single().Password);
        AssertDisposed(storedSecret!);
    }

    [TestMethod]
    public async Task DesktopStoreFailure_RequestsStoreError()
    {
        using var fixture = new FactoryFixture();
        var host = CreateHost(strategy: CredentialStrategy.StoredReference);
        var reference = HostSecretReferences.CreateRdpLogin(
            host.Id,
            Guid.NewGuid());
        host = host with { CredentialReference = reference.Value };
        fixture.Secrets.Handler = static (_, _) =>
            throw new SecretStoreException(
                SecretStoreError.AccessDenied,
                "Access was denied.");
        SecretMaterial? requestedSecret = null;
        var interaction = new RecordingInteraction((request, _) =>
        {
            Assert.AreEqual(RdpCredentialKind.Desktop, request.Kind);
            Assert.AreEqual<SecretStoreError?>(
                SecretStoreError.AccessDenied,
                request.StoreError);
            Assert.IsFalse(request.ReferenceMissing);
            requestedSecret = SecretMaterial.FromString("manual-secret");
            return ValueTask.FromResult<SecretMaterial?>(requestedSecret);
        });

        await using var session = await fixture.Factory.CreateSessionAsync(
            host,
            interaction,
            CancellationToken.None);

        Assert.AreEqual(1, fixture.Secrets.ResolveCalls);
        Assert.AreEqual(1, interaction.Requests.Count);
        AssertDisposed(requestedSecret!);
    }

    [TestMethod]
    public async Task GatewaySession_UsesIndependentStoredCredentialAndEmptyDomain()
    {
        using var fixture = new FactoryFixture();
        var host = CreateHost();
        var gatewayReference = HostSecretReferences.CreateRdpGateway(
            host.Id,
            Guid.NewGuid());
        host = host with
        {
            RdpOptions = CreateGatewayOptions(gatewayReference.Value),
        };
        SecretMaterial? desktopSecret = null;
        SecretMaterial? gatewaySecret = null;
        fixture.Secrets.Handler = (resolved, _) =>
        {
            Assert.AreEqual(gatewayReference.Value, resolved.Value);
            gatewaySecret = SecretMaterial.FromString("gateway-secret");
            return ValueTask.FromResult<SecretMaterial?>(gatewaySecret);
        };
        var interaction = new RecordingInteraction((request, _) =>
        {
            Assert.AreEqual(RdpCredentialKind.Desktop, request.Kind);
            desktopSecret = SecretMaterial.FromString("desktop-secret");
            return ValueTask.FromResult<SecretMaterial?>(desktopSecret);
        });

        await using var session = await fixture.Factory.CreateSessionAsync(
            host,
            interaction,
            CancellationToken.None);

        Assert.AreEqual("EXAMPLE", session.Plan.Domain);
        Assert.AreEqual("gateway.example.com", session.Plan.Gateway!.Host);
        Assert.AreEqual(443, session.Plan.Gateway.Port);
        Assert.AreEqual("gateway-user", session.Plan.Gateway.Username);
        Assert.AreEqual(string.Empty, session.Plan.Gateway.Domain);

        await StartAndWaitConnectedAsync(session);

        var options = fixture.Managed.Attempts.Single();
        Assert.AreEqual("EXAMPLE", options.Domain);
        Assert.AreEqual("desktop-secret", options.Password);
        Assert.AreEqual("gateway.example.com", options.Gateway!.Host);
        Assert.AreEqual(443, options.Gateway.Port);
        Assert.AreEqual("gateway-user", options.Gateway.Username);
        Assert.AreEqual("gateway-secret", options.Gateway.Password);
        Assert.AreEqual(string.Empty, options.Gateway.Domain);
        AssertDisposed(desktopSecret!);
        AssertDisposed(gatewaySecret!);
    }

    [TestMethod]
    public async Task InvalidGatewayReference_RequestsReferenceMissingWithoutBorrowingDesktop()
    {
        await AssertInvalidGatewayReferenceAsync(_ => null);
        await AssertInvalidGatewayReferenceAsync(host =>
            HostSecretReferences.CreateRdpLogin(host.Id, Guid.NewGuid()).Value);
        await AssertInvalidGatewayReferenceAsync(_ =>
            HostSecretReferences.CreateRdpGateway(Guid.NewGuid(), Guid.NewGuid()).Value);
        await AssertInvalidGatewayReferenceAsync(_ => "rdp/not-a-reference");
        await AssertInvalidGatewayReferenceAsync(_ => " ");
    }

    [TestMethod]
    public async Task GatewayStoreFailure_RequestsStoreErrorWithoutBorrowingDesktop()
    {
        using var fixture = new FactoryFixture();
        var host = CreateHost();
        var gatewayReference = HostSecretReferences.CreateRdpGateway(
            host.Id,
            Guid.NewGuid());
        host = host with
        {
            RdpOptions = CreateGatewayOptions(gatewayReference.Value),
        };
        fixture.Secrets.Handler = static (_, _) =>
            throw new SecretStoreException(
                SecretStoreError.Locked,
                "The store is locked.");
        SecretMaterial? desktopSecret = null;
        SecretMaterial? gatewaySecret = null;
        var interaction = new RecordingInteraction((request, _) =>
        {
            if (request.Kind == RdpCredentialKind.Desktop)
            {
                desktopSecret = SecretMaterial.FromString("desktop-secret");
                return ValueTask.FromResult<SecretMaterial?>(desktopSecret);
            }

            Assert.AreEqual<SecretStoreError?>(
                SecretStoreError.Locked,
                request.StoreError);
            Assert.IsFalse(request.ReferenceMissing);
            gatewaySecret = SecretMaterial.FromString("manual-gateway-secret");
            return ValueTask.FromResult<SecretMaterial?>(gatewaySecret);
        });

        await using var session = await fixture.Factory.CreateSessionAsync(
            host,
            interaction,
            CancellationToken.None);
        await StartAndWaitConnectedAsync(session);

        Assert.AreEqual(1, fixture.Secrets.ResolveCalls);
        Assert.AreEqual(2, interaction.Requests.Count);
        Assert.AreEqual(
            "manual-gateway-secret",
            fixture.Managed.Attempts.Single().Gateway!.Password);
        AssertDisposed(desktopSecret!);
        AssertDisposed(gatewaySecret!);
    }

    [TestMethod]
    public async Task GatewayStoredSecretMissing_RequestsReferenceMissing()
    {
        using var fixture = new FactoryFixture();
        var host = CreateHost();
        var gatewayReference = HostSecretReferences.CreateRdpGateway(
            host.Id,
            Guid.NewGuid());
        host = host with
        {
            RdpOptions = CreateGatewayOptions(gatewayReference.Value),
        };
        fixture.Secrets.Handler = static (_, _) =>
            ValueTask.FromResult<SecretMaterial?>(null);
        SecretMaterial? gatewaySecret = null;
        var interaction = new RecordingInteraction((request, _) =>
        {
            if (request.Kind == RdpCredentialKind.Desktop)
            {
                return ValueTask.FromResult<SecretMaterial?>(
                    SecretMaterial.FromString("desktop-secret"));
            }

            Assert.IsTrue(request.ReferenceMissing);
            Assert.IsNull(request.StoreError);
            gatewaySecret = SecretMaterial.FromString("manual-gateway-secret");
            return ValueTask.FromResult<SecretMaterial?>(gatewaySecret);
        });

        await using var session = await fixture.Factory.CreateSessionAsync(
            host,
            interaction,
            CancellationToken.None);

        Assert.AreEqual(1, fixture.Secrets.ResolveCalls);
        Assert.AreEqual(2, interaction.Requests.Count);
        AssertDisposed(gatewaySecret!);
    }

    [TestMethod]
    public async Task GatewayCredentialFailure_ClearsDesktopSecret()
    {
        using var fixture = new FactoryFixture();
        SecretMaterial? desktopSecret = null;
        var interaction = new RecordingInteraction((request, _) =>
        {
            if (request.Kind == RdpCredentialKind.Desktop)
            {
                desktopSecret = SecretMaterial.FromString("desktop-secret");
                return ValueTask.FromResult<SecretMaterial?>(desktopSecret);
            }

            Assert.IsTrue(request.ReferenceMissing);
            return ValueTask.FromResult<SecretMaterial?>(null);
        });
        var host = CreateHost(options: CreateGatewayOptions());

        var failure = await Assert.ThrowsAsync<HostConnectionException>(() =>
            fixture.Factory.CreateSessionAsync(
                host,
                interaction,
                CancellationToken.None).AsTask());

        Assert.AreEqual(HostConnectionError.Configuration, failure.Error);
        Assert.AreEqual(2, interaction.Requests.Count);
        Assert.AreEqual(0, fixture.Managed.Attempts.Count);
        AssertDisposed(desktopSecret!);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task WaitForGatewayCredential_CancellationOrDisposeClearsSecrets(
        bool dispose)
    {
        using var fixture = new FactoryFixture();
        using var cancellation = new CancellationTokenSource();
        var host = CreateHost(options: CreateGatewayOptions());
        var entered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<SecretMaterial?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        SecretMaterial? desktopSecret = null;
        fixture.Secrets.Handler = static (_, _) =>
            throw new InvalidOperationException("Unexpected secret reference.");
        var interaction = new RecordingInteraction((request, _) =>
        {
            if (request.Kind == RdpCredentialKind.Desktop)
            {
                desktopSecret = SecretMaterial.FromString("desktop-prompt");
                return ValueTask.FromResult<SecretMaterial?>(desktopSecret);
            }

            Assert.AreEqual(RdpCredentialKind.Gateway, request.Kind);
            Assert.IsTrue(request.ReferenceMissing);
            entered.TrySetResult();
            return new ValueTask<SecretMaterial?>(release.Task);
        });

        var create = fixture.Factory.CreateSessionAsync(
            host,
            interaction,
            cancellation.Token).AsTask();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.IsFalse(create.IsCompleted);
        if (dispose)
        {
            await fixture.Factory.DisposeAsync();
        }
        else
        {
            cancellation.Cancel();
        }

        var lateGatewaySecret = SecretMaterial.FromString("late-gateway-secret");
        release.SetResult(lateGatewaySecret);
        if (dispose)
        {
            await Assert.ThrowsAsync<ObjectDisposedException>(() => create);
        }
        else
        {
            await Assert.ThrowsAsync<OperationCanceledException>(() => create);
        }

        Assert.AreEqual(0, fixture.Managed.Attempts.Count);
        AssertDisposed(desktopSecret!);
        AssertDisposed(lateGatewaySecret);
    }

    [TestMethod]
    public async Task CancellationAfterDesktopSecret_StopsBeforeGatewayRead()
    {
        using var fixture = new FactoryFixture();
        using var cancellation = new CancellationTokenSource();
        var host = CreateHost();
        var gatewayReference = HostSecretReferences.CreateRdpGateway(
            host.Id,
            Guid.NewGuid());
        host = host with
        {
            RdpOptions = CreateGatewayOptions(gatewayReference.Value),
        };
        fixture.Secrets.Handler = static (_, _) =>
            throw new InvalidOperationException(
                "The gateway secret must not be read.");
        SecretMaterial? desktopSecret = null;
        var interaction = new RecordingInteraction((request, _) =>
        {
            Assert.AreEqual(RdpCredentialKind.Desktop, request.Kind);
            desktopSecret = SecretMaterial.FromString("desktop-secret");
            cancellation.Cancel();
            return ValueTask.FromResult<SecretMaterial?>(desktopSecret);
        });

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            fixture.Factory.CreateSessionAsync(
                host,
                interaction,
                cancellation.Token).AsTask());

        Assert.AreEqual(1, interaction.Requests.Count);
        Assert.AreEqual(0, fixture.Secrets.ResolveCalls);
        Assert.AreEqual(0, fixture.Managed.Attempts.Count);
        AssertDisposed(desktopSecret!);
    }

    [TestMethod]
    public async Task DisposeDuringCredentialPrompt_StopsBeforeNextSecretAndConnect()
    {
        using var fixture = new FactoryFixture();
        var host = CreateHost();
        var gatewayReference = HostSecretReferences.CreateRdpGateway(
            host.Id,
            Guid.NewGuid());
        host = host with
        {
            RdpOptions = CreateGatewayOptions(gatewayReference.Value),
        };
        fixture.Secrets.Handler = static (_, _) =>
            throw new InvalidOperationException(
                "The gateway secret must not be read.");
        var entered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<SecretMaterial?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var interaction = new RecordingInteraction((request, _) =>
        {
            Assert.AreEqual(RdpCredentialKind.Desktop, request.Kind);
            entered.TrySetResult();
            return new ValueTask<SecretMaterial?>(release.Task);
        });

        var create = fixture.Factory.CreateSessionAsync(
            host,
            interaction,
            CancellationToken.None).AsTask();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await fixture.Factory.DisposeAsync();
        var lateSecret = SecretMaterial.FromString("late-secret");
        release.SetResult(lateSecret);

        await Assert.ThrowsAsync<ObjectDisposedException>(() => create);
        Assert.AreEqual(1, interaction.Requests.Count);
        Assert.AreEqual(0, fixture.Secrets.ResolveCalls);
        Assert.AreEqual(0, fixture.Managed.Attempts.Count);
        AssertDisposed(lateSecret);
    }

    [TestMethod]
    public async Task FactoryDispose_DoesNotDisposeReturnedSession()
    {
        using var fixture = new FactoryFixture();
        var interaction = new RecordingInteraction((_, _) =>
            ValueTask.FromResult<SecretMaterial?>(
                SecretMaterial.FromString("desktop-secret")));

        var session = await fixture.Factory.CreateSessionAsync(
            CreateHost(),
            interaction,
            CancellationToken.None);

        await fixture.Factory.DisposeAsync();
        await fixture.Factory.DisposeAsync();

        Assert.AreEqual(RdpSessionState.Created, session.State);
        Assert.IsFalse(session.IsDisposed);
        Assert.AreEqual(0, fixture.Managed.Attempts.Count);

        await session.DisposeAsync();

        Assert.IsTrue(session.IsDisposed);
        Assert.AreEqual(RdpSessionState.Cancelled, session.State);
    }

    [TestMethod]
    public async Task CreateAfterDispose_ThrowsObjectDisposed()
    {
        using var fixture = new FactoryFixture();
        await fixture.Factory.DisposeAsync();
        var interaction = new RecordingInteraction((_, _) =>
            throw new InvalidOperationException(
                "A credential must not be requested."));

        await Assert.ThrowsAsync<ObjectDisposedException>(() =>
            fixture.Factory.CreateSessionAsync(
                CreateHost(),
                interaction,
                CancellationToken.None).AsTask());

        Assert.AreEqual(0, fixture.Secrets.ResolveCalls);
        Assert.AreEqual(0, fixture.Managed.Attempts.Count);
    }

    private static async Task StartAndWaitConnectedAsync(RdpSession session)
    {
        session.Start();
        await WaitForStateAsync(session, RdpSessionState.Connected);
    }

    private static async Task WaitForStateAsync(
        RdpSession session,
        RdpSessionState expected)
    {
        var reached = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        void OnStatusChanged(RdpSessionStatus status)
        {
            if (status.State == expected)
            {
                reached.TrySetResult();
            }
        }

        session.StatusChanged += OnStatusChanged;
        try
        {
            if (session.State == expected)
            {
                return;
            }

            await reached.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            session.StatusChanged -= OnStatusChanged;
        }
    }

    private static async Task AssertInvalidGatewayReferenceAsync(
        Func<HostProfile, string?> createReference)
    {
        using var fixture = new FactoryFixture();
        var host = CreateHost();
        host = host with
        {
            RdpOptions = CreateGatewayOptions(createReference(host)),
        };
        fixture.Secrets.Handler = static (_, _) =>
            throw new InvalidOperationException(
                "An invalid gateway reference must not be read.");
        SecretMaterial? desktopSecret = null;
        SecretMaterial? gatewaySecret = null;
        var interaction = new RecordingInteraction((request, _) =>
        {
            if (request.Kind == RdpCredentialKind.Desktop)
            {
                desktopSecret = SecretMaterial.FromString("desktop-secret");
                return ValueTask.FromResult<SecretMaterial?>(desktopSecret);
            }

            Assert.IsTrue(request.ReferenceMissing);
            Assert.IsNull(request.StoreError);
            gatewaySecret = SecretMaterial.FromString("gateway-secret");
            return ValueTask.FromResult<SecretMaterial?>(gatewaySecret);
        });

        await using var session = await fixture.Factory.CreateSessionAsync(
            host,
            interaction,
            CancellationToken.None);

        Assert.AreEqual(0, fixture.Secrets.ResolveCalls);
        Assert.AreEqual(2, interaction.Requests.Count);
        AssertDisposed(desktopSecret!);
        AssertDisposed(gatewaySecret!);
    }

    private static async Task AssertRejectedBeforeAccessAsync(
        HostProfile host,
        Type expectedException)
    {
        using var fixture = new FactoryFixture();
        var interaction = new RecordingInteraction((_, _) =>
            throw new InvalidOperationException(
                "A credential must not be requested."));
        Exception? failure = null;
        try
        {
            await fixture.Factory.CreateSessionAsync(
                host,
                interaction,
                CancellationToken.None);
        }
        catch (Exception exception)
        {
            failure = exception;
        }

        Assert.IsNotNull(failure);
        Assert.AreEqual(expectedException, failure!.GetType());
        AssertNoCredentialOrConnect(fixture, interaction);
    }

    private static void AssertNoCredentialOrConnect(
        FactoryFixture fixture,
        RecordingInteraction interaction)
    {
        Assert.AreEqual(0, fixture.Managed.Attempts.Count);
        Assert.AreEqual(0, fixture.Secrets.ResolveCalls);
        Assert.AreEqual(0, interaction.Requests.Count);
    }

    private static void AssertDisposed(SecretMaterial secret)
    {
        Assert.Throws<ObjectDisposedException>(() => _ = secret.IsEmpty);
    }

    private static RdpOptions CreateGatewayOptions(string? credentialReference = null)
    {
        return new RdpOptions
        {
            Domain = "EXAMPLE",
            GatewayMode = RdpGatewayMode.Required,
            GatewayHost = "GATEWAY.EXAMPLE.COM.",
            GatewayUsername = "gateway-user",
            GatewayCredentialReference = credentialReference,
        };
    }

    private static HostProfile CreateHost(
        string address = "desktop.example.com",
        int port = 3389,
        string username = "operator",
        ConnectionProtocol protocol = ConnectionProtocol.Rdp,
        RdpOptions? options = null,
        CredentialStrategy? strategy = null,
        string? credentialReference = null,
        Guid? id = null)
    {
        var host = new HostProfile
        {
            Id = id ?? Guid.NewGuid(),
            Name = "Desktop",
            Address = address,
            Port = port,
            Username = username,
            Protocol = protocol,
            CredentialReference = credentialReference,
            RdpOptions = options ?? new RdpOptions(),
        };
        return strategy.HasValue
            ? host with { CredentialStrategy = strategy.Value }
            : host;
    }

    private sealed class FactoryFixture : IDisposable
    {
        public FactoryFixture()
        {
            Factory = new RdpSessionFactory(Secrets, Managed);
        }

        public FakeRdpManagedSessionFactory Managed { get; } = new();

        public RecordingSecretStore Secrets { get; } = new();

        public RdpSessionFactory Factory { get; }

        public void Dispose()
        {
            Factory.Dispose();
        }
    }

    private sealed class RecordingInteraction : IRdpConnectionInteraction
    {
        private readonly Func<
            RdpCredentialRequest,
            CancellationToken,
            ValueTask<SecretMaterial?>> _handler;

        public RecordingInteraction(Func<
            RdpCredentialRequest,
            CancellationToken,
            ValueTask<SecretMaterial?>> handler)
        {
            _handler = handler;
        }

        public List<RdpCredentialRequest> Requests { get; } = [];

        public ValueTask<SecretMaterial?> RequestCredentialAsync(
            RdpCredentialRequest request,
            CancellationToken token)
        {
            Requests.Add(request);
            return _handler(request, token);
        }
    }

    private sealed class RdpEventLogStore : IEventLogStore
    {
        public List<EventLogDraft> Drafts { get; } = [];

        public Task<EventLogEntry> AddAsync(
            EventLogDraft draft,
            DateTimeOffset occurredUtc,
            CancellationToken cancellationToken = default)
        {
            Drafts.Add(draft);
            return Task.FromResult(new EventLogEntry());
        }

        public Task<IReadOnlyList<EventLogEntry>> QueryAsync(
            EventLogQuery query,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<EventLogEntry>>([]);

        public Task<int> DeleteBeforeAsync(
            DateTimeOffset cutoffUtc,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(0);
    }
}
