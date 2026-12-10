using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Remote.Core.Connections;
using Remote.Core.Events;
using Remote.Core.Hosts;
using Remote.Core.Security;
using Remote.Rdp;
using Remote.Rdp.Native;
using Remote.Services;
using Remote.Services.Events;
using Remote.Services.Sessions;
using Remote.Services.Tests.Fakes;

namespace Remote.Services.Tests.Sessions;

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
        var recorder = new RdpConnectionEventLog(new EventLogService(store), TimeProvider.System, host.Id, sessionId);
        var interaction = new RecordingInteraction((_, _) =>
            ValueTask.FromResult<SecretMaterial?>(SecretMaterial.FromString("fixture-secret")));
        await using var session = await fixture.Factory.CreateSessionAsync(host, interaction, CancellationToken.None);
        recorder.Attach(session);
        session.CertificateVerifier = (_, _) => Task.FromResult(outcome == "denied"
            ? RdpCertificateDecision.Reject
            : RdpCertificateDecision.AcceptOnce);
        var native = fixture.Bridge.Session!;
        session.Start();

        if (outcome is "connected" or "denied")
        {
            using var key = RSA.Create(2048);
            var request = new CertificateRequest("CN=desktop.example.com", key,
                HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var current = DateTimeOffset.UtcNow;
            using var certificate = request.CreateSelfSigned(current.AddDays(-1), current.AddDays(1));
            var decision = native.Callbacks.Certificate(new RdpNativeCertificateRequest(
                1, 0x80, 3389, 42, "desktop.example.com", Encoding.UTF8.GetBytes(certificate.ExportCertificatePem())));
            Assert.AreEqual(outcome == "denied" ? RdpNativeCertificateDecision.Deny : RdpNativeCertificateDecision.AcceptOnce,
                decision);
        }

        if (outcome == "connected")
        {
            Publish(RdpNativeConnectionState.Connected);
            Publish(RdpNativeConnectionState.Disconnected);
        }
        else if (outcome == "cancelled")
        {
            session.Cancel(RdpCancelReason.User);
            Publish(RdpNativeConnectionState.Cancelled, RdpCancelReason.User);
        }
        else
        {
            Publish(RdpNativeConnectionState.Failed, error: outcome == "authentication"
                ? "ERRCONNECT_LOGON_FAILURE"
                : "ERRCONNECT_CONNECT_CANCELLED");
        }

        await recorder.FlushAsync();
        var expected = outcome switch
        {
            "connected" => new[] { (EventCategory.HostTrust, EventStage.Succeeded),
                (EventCategory.Authentication, EventStage.Succeeded), (EventCategory.Connection, EventStage.Succeeded) },
            "denied" => [(EventCategory.HostTrust, EventStage.Denied), (EventCategory.Connection, EventStage.Denied)],
            "authentication" => [(EventCategory.Authentication, EventStage.Failed), (EventCategory.Connection, EventStage.Failed)],
            _ => [(EventCategory.Connection, EventStage.Cancelled)],
        };
        CollectionAssert.AreEqual(expected, store.Drafts.Select(draft => (draft.Category, draft.Stage)).ToArray());
        Assert.IsTrue(store.Drafts.All(draft => draft.Protocol == EventProtocol.Rdp &&
            draft.HostId == host.Id && draft.SessionId == sessionId && draft.TaskId is null &&
            draft.OccurredUtc?.Offset == TimeSpan.Zero && draft.FailureReason ==
            (outcome == "authentication" ? EventFailureReason.Authentication : (EventFailureReason?)null)));

        void Publish(RdpNativeConnectionState state, RdpCancelReason reason = RdpCancelReason.None, string? error = null)
        {
            native.Callbacks.Status(new RdpNativeStatusEvent((uint)state, (uint)reason, 0, 0, 0, 0,
                error, null, "fixture detail must never reach the event store"));
        }
    }

    private sealed class RdpEventLogStore : IEventLogStore
    {
        public List<EventLogDraft> Drafts { get; } = [];

        public Task<EventLogEntry> AddAsync(EventLogDraft draft, DateTimeOffset occurredUtc, CancellationToken cancellationToken = default)
        {
            Drafts.Add(draft);
            return Task.FromResult(new EventLogEntry());
        }

        public Task<IReadOnlyList<EventLogEntry>> QueryAsync(EventLogQuery query, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<EventLogEntry>>([]);
    }

    [TestMethod]
    public void ConstructorAndDispose_DoNotPrepareNativeModule()
    {
        using var fixture = new FactoryFixture();

        fixture.Factory.Dispose();

        Assert.AreEqual(0, fixture.LoadCalls);
        Assert.AreEqual(0, fixture.Bridge.PreflightCalls);
        Assert.AreEqual(0, fixture.Bridge.DisposeCalls);
    }

    [TestMethod]
    public void ServiceRegistration_ResolvesOneFactoryWithoutNativeLoad()
    {
        var services = new ServiceCollection();
        var secretStore = new RecordingSecretStore();
        services.AddRemoteServices(
            Path.Combine(Path.GetTempPath(), $"remote-rdp-{Guid.NewGuid():N}.db"));
        services.AddSingleton<ISecretStore>(secretStore);

        var registration = services.Single(descriptor =>
            descriptor.ServiceType == typeof(RdpSessionFactory));
        Assert.AreEqual(ServiceLifetime.Singleton, registration.Lifetime);
        Assert.IsFalse(
            services.Any(descriptor =>
                descriptor.ServiceType == typeof(RdpNativeModule)));

        using var provider = services.BuildServiceProvider();
        using var firstScope = provider.CreateScope();
        using var secondScope = provider.CreateScope();
        var first = firstScope.ServiceProvider.GetRequiredService<RdpSessionFactory>();
        var second = secondScope.ServiceProvider.GetRequiredService<RdpSessionFactory>();

        Assert.AreSame(first, second);
        Assert.AreSame(first, provider.GetRequiredService<RdpSessionFactory>());
        Assert.AreSame(
            secretStore,
            firstScope.ServiceProvider.GetRequiredService<ISecretStore>());
    }

    [TestMethod]
    public async Task InvalidHostConfiguration_FailsBeforeNativeOrCredentialAccess()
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

            AssertNoNativeOrCredentialAccess(fixture, interaction);
        }
    }

    [TestMethod]
    public async Task InvalidNetworkOrPlan_FailsBeforeNativeOrCredentialAccess()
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
    public async Task NativePreflightFailure_DoesNotReadCredentialsAndDisposesBridge()
    {
        using var fixture = new FactoryFixture();
        var expected = new RdpBridgeException(
            RdpBridgeFailureKind.AbiVersion,
            "preflight failed");
        fixture.Bridge.PreflightException = expected;
        var interaction = new RecordingInteraction((_, _) =>
            throw new InvalidOperationException(
                "A credential must not be requested."));

        var actual = await Assert.ThrowsAsync<RdpBridgeException>(() =>
            fixture.Factory.CreateSessionAsync(
                CreateHost(),
                interaction,
                CancellationToken.None).AsTask());

        Assert.AreSame(expected, actual);
        Assert.AreEqual(1, fixture.LoadCalls);
        Assert.AreEqual(1, fixture.Bridge.PreflightCalls);
        Assert.AreEqual(1, fixture.Bridge.DisposeCalls);
        Assert.AreEqual(0, fixture.Bridge.CreateCalls);
        Assert.AreEqual(0, fixture.Secrets.ResolveCalls);
        Assert.AreEqual(0, interaction.Requests.Count);
    }

    [TestMethod]
    public async Task NativeModuleLoadFailure_DoesNotReadCredentials()
    {
        var secrets = new RecordingSecretStore();
        var expected = new RdpBridgeException(
            RdpBridgeFailureKind.LibraryLoad,
            "library load failed");
        var loadCalls = 0;
        using var factory = new RdpSessionFactory(
            secrets,
            new Lazy<RdpNativeModule>(
                () =>
                {
                    loadCalls++;
                    throw expected;
                },
                LazyThreadSafetyMode.ExecutionAndPublication));
        var interaction = new RecordingInteraction((_, _) =>
            throw new InvalidOperationException(
                "A credential must not be requested."));

        var actual = await Assert.ThrowsAsync<RdpBridgeException>(() =>
            factory.CreateSessionAsync(
                CreateHost(),
                interaction,
                CancellationToken.None).AsTask());

        Assert.AreSame(expected, actual);
        Assert.AreEqual(1, loadCalls);
        Assert.AreEqual(0, secrets.ResolveCalls);
        Assert.AreEqual(0, interaction.Requests.Count);
    }

    [TestMethod]
    public async Task CreateSession_PreflightsBeforeCredentialAndReturnsUnstartedSession()
    {
        using var fixture = new FactoryFixture();
        SecretMaterial? requestedSecret = null;
        var interaction = new RecordingInteraction((request, _) =>
        {
            Assert.AreEqual(1, fixture.Bridge.PreflightCalls);
            Assert.AreEqual(0, fixture.Bridge.CreateCalls);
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
        Assert.AreEqual(1, fixture.LoadCalls);
        Assert.AreEqual(1, fixture.Bridge.PreflightCalls);
        Assert.AreEqual(1, fixture.Bridge.CreateCalls);
        Assert.AreEqual(0, fixture.Bridge.Session!.StartCalls);
        Assert.AreEqual(1, interaction.Requests.Count);
        CollectionAssert.AreEqual(
            "desktop-secret"u8.ToArray(),
            fixture.Bridge.CredentialAtCreate);
        CollectionAssert.AreEqual(
            new[] { "preflight", "create" },
            fixture.Bridge.Calls);
        AssertDisposed(requestedSecret!);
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
        Assert.AreEqual(1, fixture.Bridge.PreflightCalls);
        Assert.AreEqual(1, fixture.Bridge.CreateCalls);
    }

    [TestMethod]
    public async Task ConcurrentCreates_ShareOnePreparedNativeModule()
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
        Assert.AreEqual(1, fixture.LoadCalls);
        Assert.AreEqual(1, fixture.Bridge.PreflightCalls);
        Assert.AreEqual(0, fixture.Bridge.CreateCalls);

        firstRelease.SetResult(SecretMaterial.FromString("first-secret"));
        secondRelease.SetResult(SecretMaterial.FromString("second-secret"));
        var sessions = await Task.WhenAll(firstTask, secondTask);
        try
        {
            Assert.AreEqual(1, fixture.LoadCalls);
            Assert.AreEqual(1, fixture.Bridge.PreflightCalls);
            Assert.AreEqual(2, fixture.Bridge.CreateCalls);
            Assert.AreEqual(1, fixture.Bridge.MaxConcurrentCreateCalls);
            Assert.IsTrue(sessions.All(session =>
                session.State == RdpSessionState.Created));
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

        Assert.AreEqual(0, fixture.Secrets.ResolveCalls);
        Assert.AreEqual(1, interaction.Requests.Count);
        CollectionAssert.AreEqual(
            "typed-secret"u8.ToArray(),
            fixture.Bridge.CredentialAtCreate);
        AssertDisposed(requestedSecret!);
    }

    [TestMethod]
    public async Task DesktopStoredReference_ResolvesCredentialWithoutPrompting()
    {
        using var fixture = new FactoryFixture();
        var host = CreateHost(strategy: CredentialStrategy.StoredReference);
        var reference = HostSecretReferences.CreateRdpLogin(host.Id, Guid.NewGuid());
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

        Assert.AreEqual(1, fixture.Secrets.ResolveCalls);
        Assert.AreEqual(0, interaction.Requests.Count);
        CollectionAssert.AreEqual(
            "stored-secret"u8.ToArray(),
            fixture.Bridge.CredentialAtCreate);
        AssertDisposed(storedSecret!);
    }

    [TestMethod]
    public async Task DesktopStoreFailure_RequestsStoreError()
    {
        using var fixture = new FactoryFixture();
        var host = CreateHost(strategy: CredentialStrategy.StoredReference);
        var reference = HostSecretReferences.CreateRdpLogin(host.Id, Guid.NewGuid());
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
        CollectionAssert.AreEqual(
            "manual-secret"u8.ToArray(),
            fixture.Bridge.CredentialAtCreate);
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

        Assert.AreEqual(1, fixture.Secrets.ResolveCalls);
        Assert.AreEqual(
            gatewayReference.Value,
            fixture.Secrets.ResolveReferences.Single().Value);
        Assert.AreEqual(1, interaction.Requests.Count);
        Assert.AreEqual(RdpCredentialKind.Desktop, interaction.Requests[0].Kind);
        Assert.AreEqual("EXAMPLE", session.Plan.Domain);
        Assert.AreEqual("gateway.example.com", session.Plan.Gateway!.Host);
        Assert.AreEqual(443, session.Plan.Gateway.Port);
        Assert.AreEqual("gateway-user", session.Plan.Gateway.Username);
        Assert.AreEqual(string.Empty, session.Plan.Gateway.Domain);
        Assert.AreEqual("EXAMPLE", fixture.Bridge.LastRequest!.Domain);
        Assert.AreEqual(string.Empty, fixture.Bridge.LastRequest.Gateway!.Domain);
        CollectionAssert.AreEqual(
            "desktop-secret"u8.ToArray(),
            fixture.Bridge.CredentialAtCreate);
        CollectionAssert.AreEqual(
            "gateway-secret"u8.ToArray(),
            fixture.Bridge.GatewayCredentialAtCreate);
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

        Assert.AreEqual(1, fixture.Secrets.ResolveCalls);
        Assert.AreEqual(2, interaction.Requests.Count);
        CollectionAssert.AreEqual(
            "manual-gateway-secret"u8.ToArray(),
            fixture.Bridge.GatewayCredentialAtCreate);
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
        CollectionAssert.AreEqual(
            "manual-gateway-secret"u8.ToArray(),
            fixture.Bridge.GatewayCredentialAtCreate);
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
        Assert.AreEqual(0, fixture.Bridge.CreateCalls);
        AssertDisposed(desktopSecret!);
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task GatewaySecretWait_ClearsDesktopAndLateGatewayWithoutNativeCreate(
        bool desktopStored,
        bool gatewayStored)
    {
        using var fixture = new FactoryFixture();
        using var cancellation = new CancellationTokenSource();
        CredentialStrategy? strategy = desktopStored
            ? CredentialStrategy.StoredReference
            : null;
        var host = CreateHost(strategy: strategy);
        SecretReference desktopReference = default;
        if (desktopStored)
        {
            desktopReference = HostSecretReferences.CreateRdpLogin(
                host.Id,
                Guid.NewGuid());
            host = host with { CredentialReference = desktopReference.Value };
        }

        var gatewayReference = HostSecretReferences.CreateRdpGateway(
            host.Id,
            Guid.NewGuid());
        host = host with
        {
            RdpOptions = CreateGatewayOptions(
                gatewayStored ? gatewayReference.Value : null),
        };

        var entered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<SecretMaterial?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        SecretMaterial? desktopSecret = null;
        SecretMaterial? lateGatewaySecret = null;
        fixture.Secrets.Handler = (reference, _) =>
        {
            if (desktopStored && reference.Value == desktopReference.Value)
            {
                desktopSecret = SecretMaterial.FromString("desktop-stored");
                return ValueTask.FromResult<SecretMaterial?>(desktopSecret);
            }

            if (gatewayStored && reference.Value == gatewayReference.Value)
            {
                entered.TrySetResult();
                return new ValueTask<SecretMaterial?>(release.Task);
            }

            throw new InvalidOperationException("Unexpected secret reference.");
        };
        var interaction = new RecordingInteraction((request, _) =>
        {
            if (request.Kind == RdpCredentialKind.Desktop)
            {
                Assert.IsFalse(desktopStored);
                desktopSecret = SecretMaterial.FromString("desktop-prompt");
                return ValueTask.FromResult<SecretMaterial?>(desktopSecret);
            }

            Assert.AreEqual(RdpCredentialKind.Gateway, request.Kind);
            Assert.IsFalse(gatewayStored);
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
        Assert.AreEqual(1, fixture.Bridge.PreflightCalls);
        Assert.AreEqual(0, fixture.Bridge.CreateCalls);
        if (gatewayStored)
        {
            cancellation.Cancel();
        }
        else
        {
            await Task.Run(fixture.Factory.Dispose)
                .WaitAsync(TimeSpan.FromSeconds(5));
            Assert.AreEqual(1, fixture.Bridge.DisposeCalls);
        }

        lateGatewaySecret = SecretMaterial.FromString("late-gateway-secret");
        release.SetResult(lateGatewaySecret);

        if (gatewayStored)
        {
            await Assert.ThrowsAsync<OperationCanceledException>(() => create);
        }
        else
        {
            await Assert.ThrowsAsync<ObjectDisposedException>(() => create);
        }

        Assert.AreEqual(0, fixture.Bridge.CreateCalls);
        Assert.IsNull(fixture.Bridge.Session);
        AssertDisposed(desktopSecret!);
        AssertDisposed(lateGatewaySecret!);
    }

    [TestMethod]
    public async Task NativeCreateFailure_ClearsAllSecrets()
    {
        using var fixture = new FactoryFixture();
        var expected = new RdpBridgeException(
            RdpBridgeFailureKind.Create,
            "create failed");
        fixture.Bridge.CreateException = expected;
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
        fixture.Secrets.Handler = (_, _) =>
        {
            gatewaySecret = SecretMaterial.FromString("gateway-secret");
            return ValueTask.FromResult<SecretMaterial?>(gatewaySecret);
        };
        var interaction = new RecordingInteraction((_, _) =>
        {
            desktopSecret = SecretMaterial.FromString("desktop-secret");
            return ValueTask.FromResult<SecretMaterial?>(desktopSecret);
        });

        var actual = await Assert.ThrowsAsync<RdpBridgeException>(() =>
            fixture.Factory.CreateSessionAsync(
                host,
                interaction,
                CancellationToken.None).AsTask());

        Assert.AreSame(expected, actual);
        Assert.AreEqual(1, fixture.Bridge.CreateCalls);
        AssertDisposed(desktopSecret!);
        AssertDisposed(gatewaySecret!);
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
        Assert.AreEqual(0, fixture.Bridge.CreateCalls);
        AssertDisposed(desktopSecret!);
    }

    [TestMethod]
    public async Task DisposeDuringCredentialPrompt_StopsBeforeNextSecretAndCreate()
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

        await Task.Run(fixture.Factory.Dispose)
            .WaitAsync(TimeSpan.FromSeconds(5));
        var lateSecret = SecretMaterial.FromString("late-secret");
        release.SetResult(lateSecret);

        await Assert.ThrowsAsync<ObjectDisposedException>(() => create);
        Assert.AreEqual(1, interaction.Requests.Count);
        Assert.AreEqual(0, fixture.Secrets.ResolveCalls);
        Assert.AreEqual(0, fixture.Bridge.CreateCalls);
        Assert.AreEqual(1, fixture.Bridge.DisposeCalls);
        AssertDisposed(lateSecret);
    }

    [TestMethod]
    public async Task CancellationAfterNativeCreate_DisposesLateSession()
    {
        using var fixture = new FactoryFixture();
        using var cancellation = new CancellationTokenSource();
        fixture.Bridge.AfterCreate = cancellation.Cancel;
        SecretMaterial? requestedSecret = null;
        var interaction = new RecordingInteraction((_, _) =>
        {
            requestedSecret = SecretMaterial.FromString("desktop-secret");
            return ValueTask.FromResult<SecretMaterial?>(requestedSecret);
        });

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            fixture.Factory.CreateSessionAsync(
                CreateHost(),
                interaction,
                cancellation.Token).AsTask());

        Assert.AreEqual(1, fixture.Bridge.CreateCalls);
        Assert.AreEqual(1, fixture.Bridge.Session!.FreeCalls);
        Assert.AreEqual(0, fixture.Bridge.Session!.StartCalls);
        AssertDisposed(requestedSecret!);
    }

    [TestMethod]
    public async Task FreeFailureDuringLateCancellation_ClearsAllSecretsAndIsExposed()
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
        fixture.Bridge.AfterCreate = () =>
        {
            cancellation.Cancel();
            fixture.Bridge.Session!.FreeStatus = RdpNativeStatus.InvalidState;
        };
        SecretMaterial? desktopSecret = null;
        SecretMaterial? gatewaySecret = null;
        fixture.Secrets.Handler = (_, _) =>
        {
            gatewaySecret = SecretMaterial.FromString("gateway-secret");
            return ValueTask.FromResult<SecretMaterial?>(gatewaySecret);
        };
        var interaction = new RecordingInteraction((_, _) =>
        {
            desktopSecret = SecretMaterial.FromString("desktop-secret");
            return ValueTask.FromResult<SecretMaterial?>(desktopSecret);
        });

        var failure = await Assert.ThrowsAsync<RdpBridgeException>(() =>
            fixture.Factory.CreateSessionAsync(
                host,
                interaction,
                cancellation.Token).AsTask());

        Assert.AreEqual(RdpBridgeFailureKind.Free, failure.Kind);
        Assert.AreEqual(1, fixture.Bridge.Session!.FreeCalls);
        AssertDisposed(desktopSecret!);
        AssertDisposed(gatewaySecret!);

        fixture.Bridge.Session.FreeStatus = RdpNativeStatus.Ok;
        await fixture.Factory.DisposeAsync();
    }

    [TestMethod]
    public async Task FactoryDisposeAsync_WhenPendingSessionAlreadyDisposed_UsesSnapshotCleanup()
    {
        using var fixture = new FactoryFixture();
        using var cancellation = new CancellationTokenSource();
        SecretMaterial? requestedSecret = null;
        fixture.Bridge.AfterCreate = () =>
        {
            cancellation.Cancel();
            fixture.Bridge.Session!.FreeStatus = RdpNativeStatus.InvalidState;
        };
        var interaction = new RecordingInteraction((_, _) =>
        {
            requestedSecret = SecretMaterial.FromString("desktop-secret");
            return ValueTask.FromResult<SecretMaterial?>(requestedSecret);
        });

        await Assert.ThrowsAsync<RdpBridgeException>(() =>
            fixture.Factory.CreateSessionAsync(
                CreateHost(),
                interaction,
                cancellation.Token).AsTask());

        var native = fixture.Bridge.Session!;
        var session = native.ManagedSession;
        Assert.AreEqual(1, native.FreeCalls);
        Assert.IsFalse(session.IsDisposed);

        native.FreeStatus = RdpNativeStatus.Ok;
        await session.DisposeAsync();
        Assert.AreEqual(2, native.FreeCalls);
        Assert.IsTrue(session.IsDisposed);

        await fixture.Factory.DisposeAsync();
        await fixture.Factory.DisposeAsync();

        Assert.AreEqual(2, native.FreeCalls);
        Assert.AreEqual(1, fixture.Bridge.DisposeCalls);
        Assert.IsTrue(session.IsDisposed);
        AssertDisposed(requestedSecret!);
    }

    [TestMethod]
    public async Task FreeNonOkDuringLateCancellation_IsRetainedUntilFactoryDisposeRetry()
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
        fixture.Bridge.AfterCreate = () =>
        {
            cancellation.Cancel();
            fixture.Bridge.Session!.FreeStatus = RdpNativeStatus.InvalidState;
        };
        SecretMaterial? desktopSecret = null;
        SecretMaterial? gatewaySecret = null;
        fixture.Secrets.Handler = (_, _) =>
        {
            gatewaySecret = SecretMaterial.FromString("gateway-secret");
            return ValueTask.FromResult<SecretMaterial?>(gatewaySecret);
        };
        var interaction = new RecordingInteraction((_, _) =>
        {
            desktopSecret = SecretMaterial.FromString("desktop-secret");
            return ValueTask.FromResult<SecretMaterial?>(desktopSecret);
        });

        var failure = await Assert.ThrowsAsync<RdpBridgeException>(() =>
            fixture.Factory.CreateSessionAsync(
                host,
                interaction,
                cancellation.Token).AsTask());

        var native = fixture.Bridge.Session!;
        var session = native.ManagedSession;
        try
        {
            Assert.AreEqual(RdpBridgeFailureKind.Free, failure.Kind);
            Assert.AreEqual(
                (int)RdpNativeStatus.InvalidState,
                failure.NativeStatus);
            Assert.AreEqual(1, native.FreeCalls);
            AssertDisposed(desktopSecret!);
            AssertDisposed(gatewaySecret!);
            Assert.IsFalse(session.IsDisposed);

            native.FreeStatus = RdpNativeStatus.Ok;
            await fixture.Factory.DisposeAsync();
            await fixture.Factory.DisposeAsync();

            Assert.AreEqual(2, native.FreeCalls);
            Assert.AreEqual(1, fixture.Bridge.DisposeCalls);
            Assert.IsTrue(session.IsDisposed);
        }
        finally
        {
            native.FreeStatus = RdpNativeStatus.Ok;
            await fixture.Factory.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task FreeExceptionDuringLateCancellation_CanBeRetriedThroughDispose()
    {
        using var fixture = new FactoryFixture();
        using var cancellation = new CancellationTokenSource();
        var expected = new InvalidOperationException("free failed");
        SecretMaterial? requestedSecret = null;
        fixture.Bridge.AfterCreate = () =>
        {
            cancellation.Cancel();
            fixture.Bridge.Session!.FreeException = expected;
        };
        var interaction = new RecordingInteraction((_, _) =>
        {
            requestedSecret = SecretMaterial.FromString("desktop-secret");
            return ValueTask.FromResult<SecretMaterial?>(requestedSecret);
        });

        var failure = await Assert.ThrowsAsync<RdpBridgeException>(() =>
            fixture.Factory.CreateSessionAsync(
                CreateHost(),
                interaction,
                cancellation.Token).AsTask());

        var native = fixture.Bridge.Session!;
        var session = native.ManagedSession;
        try
        {
            Assert.AreEqual(RdpBridgeFailureKind.Free, failure.Kind);
            Assert.AreSame(expected, failure.InnerException);
            Assert.AreEqual(1, native.FreeCalls);
            AssertDisposed(requestedSecret!);
            Assert.IsFalse(session.IsDisposed);

            var disposeFailure = Assert.Throws<RdpBridgeException>(
                fixture.Factory.Dispose);

            Assert.AreEqual(RdpBridgeFailureKind.Free, disposeFailure.Kind);
            Assert.AreSame(expected, disposeFailure.InnerException);
            Assert.AreEqual(2, native.FreeCalls);
            Assert.AreEqual(1, fixture.Bridge.DisposeCalls);

            native.FreeException = null;
            fixture.Factory.Dispose();
            fixture.Factory.Dispose();

            Assert.AreEqual(3, native.FreeCalls);
            Assert.AreEqual(1, fixture.Bridge.DisposeCalls);
            Assert.IsTrue(session.IsDisposed);
        }
        finally
        {
            native.FreeException = null;
            fixture.Factory.Dispose();
        }
    }

    [TestMethod]
    public async Task PendingFreeFailures_AreRetainedIndependentlyAndRetried()
    {
        using var fixture = new FactoryFixture();
        using var firstCancellation = new CancellationTokenSource();
        using var secondCancellation = new CancellationTokenSource();
        var createCalls = 0;
        fixture.Bridge.SessionFactory = callbacks =>
        {
            var session = new FakeRdpNativeSession(callbacks)
            {
                FreeStatus = RdpNativeStatus.InvalidState,
            };
            return session;
        };
        fixture.Bridge.AfterCreate = () =>
        {
            var index = Interlocked.Increment(ref createCalls);
            (index == 1 ? firstCancellation : secondCancellation).Cancel();
        };
        SecretMaterial? firstSecret = null;
        SecretMaterial? secondSecret = null;
        var firstInteraction = new RecordingInteraction((_, _) =>
        {
            firstSecret = SecretMaterial.FromString("first-secret");
            return ValueTask.FromResult<SecretMaterial?>(firstSecret);
        });
        var secondInteraction = new RecordingInteraction((_, _) =>
        {
            secondSecret = SecretMaterial.FromString("second-secret");
            return ValueTask.FromResult<SecretMaterial?>(secondSecret);
        });
        var host = CreateHost();

        await Assert.ThrowsAsync<RdpBridgeException>(() =>
            fixture.Factory.CreateSessionAsync(
                host,
                firstInteraction,
                firstCancellation.Token).AsTask());
        await Assert.ThrowsAsync<RdpBridgeException>(() =>
            fixture.Factory.CreateSessionAsync(
                host,
                secondInteraction,
                secondCancellation.Token).AsTask());

        try
        {
            Assert.AreEqual(2, fixture.Bridge.Sessions.Count);
            var firstSession = fixture.Bridge.Sessions[0];
            var secondSession = fixture.Bridge.Sessions[1];
            var firstManagedSession = firstSession.ManagedSession;
            var secondManagedSession = secondSession.ManagedSession;
            Assert.AreEqual(1, firstSession.FreeCalls);
            Assert.AreEqual(1, secondSession.FreeCalls);
            AssertDisposed(firstSecret!);
            AssertDisposed(secondSecret!);
            Assert.IsFalse(firstManagedSession.IsDisposed);
            Assert.IsFalse(secondManagedSession.IsDisposed);

            var disposeFailure = await Assert.ThrowsAsync<AggregateException>(
                () => fixture.Factory.DisposeAsync().AsTask());

            Assert.AreEqual(2, disposeFailure.InnerExceptions.Count);
            Assert.IsTrue(disposeFailure.InnerExceptions.All(
                exception => exception is RdpBridgeException
                {
                    Kind: RdpBridgeFailureKind.Free,
                }));
            Assert.AreEqual(2, firstSession.FreeCalls);
            Assert.AreEqual(2, secondSession.FreeCalls);
            Assert.AreEqual(1, fixture.Bridge.DisposeCalls);

            secondSession.FreeStatus = RdpNativeStatus.Ok;
            var retryFailure = await Assert.ThrowsAsync<RdpBridgeException>(
                () => fixture.Factory.DisposeAsync().AsTask());

            Assert.AreEqual(RdpBridgeFailureKind.Free, retryFailure.Kind);
            Assert.AreEqual(3, firstSession.FreeCalls);
            Assert.AreEqual(3, secondSession.FreeCalls);
            Assert.AreEqual(1, fixture.Bridge.DisposeCalls);
            Assert.IsFalse(firstManagedSession.IsDisposed);
            Assert.IsTrue(secondManagedSession.IsDisposed);

            firstSession.FreeStatus = RdpNativeStatus.Ok;
            await fixture.Factory.DisposeAsync();

            Assert.AreEqual(4, firstSession.FreeCalls);
            Assert.AreEqual(3, secondSession.FreeCalls);
            Assert.AreEqual(1, fixture.Bridge.DisposeCalls);
            Assert.IsTrue(firstManagedSession.IsDisposed);
            Assert.IsTrue(secondManagedSession.IsDisposed);
        }
        finally
        {
            foreach (var session in fixture.Bridge.Sessions)
            {
                session.FreeStatus = RdpNativeStatus.Ok;
            }

            await fixture.Factory.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task ConcurrentCreateCleanupAndDispose_FreesPendingSessionOnce()
    {
        using var fixture = new FactoryFixture();
        using var cancellation = new CancellationTokenSource();
        using var freeEntered = new ManualResetEventSlim();
        using var releaseFree = new ManualResetEventSlim();
        SecretMaterial? requestedSecret = null;
        fixture.Bridge.AfterCreate = () =>
        {
            fixture.Bridge.Session!.BeforeFree = () =>
            {
                freeEntered.Set();
                releaseFree.Wait();
            };
            cancellation.Cancel();
        };
        var interaction = new RecordingInteraction((_, _) =>
        {
            requestedSecret = SecretMaterial.FromString("desktop-secret");
            return ValueTask.FromResult<SecretMaterial?>(requestedSecret);
        });

        var create = fixture.Factory.CreateSessionAsync(
            CreateHost(),
            interaction,
            cancellation.Token).AsTask();
        try
        {
            Assert.IsTrue(freeEntered.Wait(TimeSpan.FromSeconds(5)));
            var session = fixture.Bridge.Session!.ManagedSession;
            var firstDispose = fixture.Factory.DisposeAsync().AsTask();
            var secondDispose = fixture.Factory.DisposeAsync().AsTask();
            Assert.AreEqual(1, fixture.Bridge.Session!.FreeCalls);

            releaseFree.Set();

            await Assert.ThrowsAsync<OperationCanceledException>(() => create);
            await Task.WhenAll(firstDispose, secondDispose)
                .WaitAsync(TimeSpan.FromSeconds(5));

            Assert.AreEqual(1, fixture.Bridge.Session!.FreeCalls);
            Assert.AreEqual(1, fixture.Bridge.DisposeCalls);
            AssertDisposed(requestedSecret!);
            Assert.IsTrue(session.IsDisposed);
        }
        finally
        {
            releaseFree.Set();
            await fixture.Factory.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task FactoryDisposeAsync_DoesNotFreeReturnedSession()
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

        Assert.AreEqual(1, fixture.Bridge.DisposeCalls);
        Assert.AreEqual(0, fixture.Bridge.Session!.FreeCalls);
        Assert.IsFalse(session.IsDisposed);
        Assert.AreEqual(RdpSessionState.Created, session.State);

        await session.DisposeAsync();

        Assert.AreEqual(1, fixture.Bridge.Session.FreeCalls);
        Assert.IsTrue(session.IsDisposed);
    }

    [TestMethod]
    public async Task DisposeAfterSession_DisposesModuleOnce()
    {
        using var fixture = new FactoryFixture();
        var interaction = new RecordingInteraction((_, _) =>
            ValueTask.FromResult<SecretMaterial?>(
                SecretMaterial.FromString("desktop-secret")));

        var session = await fixture.Factory.CreateSessionAsync(
            CreateHost(),
            interaction,
            CancellationToken.None);
        await session.DisposeAsync();

        fixture.Factory.Dispose();
        fixture.Factory.Dispose();

        Assert.AreEqual(1, fixture.Bridge.DisposeCalls);
    }

    [TestMethod]
    public async Task FactoryDispose_DoesNotFreeLiveSession_ThenSessionDisposesOnceAndModuleOnce()
    {
        using var fixture = new FactoryFixture();
        SecretMaterial? requestedSecret = null;
        var interaction = new RecordingInteraction((_, _) =>
        {
            requestedSecret = SecretMaterial.FromString("desktop-secret");
            return ValueTask.FromResult<SecretMaterial?>(requestedSecret);
        });

        var session = await fixture.Factory.CreateSessionAsync(
            CreateHost(),
            interaction,
            CancellationToken.None);
        Assert.AreEqual(RdpSessionState.Created, session.State);
        Assert.IsFalse(session.IsDisposed);
        Assert.AreEqual(0, fixture.Bridge.Session!.FreeCalls);
        AssertDisposed(requestedSecret!);

        fixture.Factory.Dispose();
        fixture.Factory.Dispose();

        Assert.AreEqual(1, fixture.Bridge.DisposeCalls);
        Assert.AreEqual(0, fixture.Bridge.Session!.FreeCalls);
        Assert.AreEqual(0, fixture.Bridge.Session.StartCalls);
        Assert.IsFalse(session.IsDisposed);
        Assert.AreEqual(RdpSessionState.Created, session.State);

        await session.DisposeAsync();
        await session.DisposeAsync();

        Assert.AreEqual(1, fixture.Bridge.Session!.FreeCalls);
        Assert.IsTrue(session.IsDisposed);
        Assert.AreEqual(1, fixture.Bridge.DisposeCalls);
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
        CollectionAssert.AreEqual(
            "gateway-secret"u8.ToArray(),
            fixture.Bridge.GatewayCredentialAtCreate);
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
        AssertNoNativeOrCredentialAccess(fixture, interaction);
    }

    private static void AssertNoNativeOrCredentialAccess(
        FactoryFixture fixture,
        RecordingInteraction interaction)
    {
        Assert.AreEqual(0, fixture.LoadCalls);
        Assert.AreEqual(0, fixture.Bridge.PreflightCalls);
        Assert.AreEqual(0, fixture.Bridge.CreateCalls);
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
            Factory = new RdpSessionFactory(
                Secrets,
                new Lazy<RdpNativeModule>(
                    () =>
                    {
                        LoadCalls++;
                        return RdpNativeModule.Prepare(
                            nativeLibraryPath: null,
                            _ => Bridge);
                    },
                    LazyThreadSafetyMode.ExecutionAndPublication));
        }

        public FakeRdpNativeBridge Bridge { get; } = new();

        public RecordingSecretStore Secrets { get; } = new();

        public int LoadCalls { get; private set; }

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
}
