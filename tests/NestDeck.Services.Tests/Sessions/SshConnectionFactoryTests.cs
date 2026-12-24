using System.Security.Cryptography;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.Core.Connections;
using NestDeck.Core.Files;
using NestDeck.Core.Hosts;
using NestDeck.Core.Security;
using NestDeck.Security;
using NestDeck.Services.Sessions;
using NestDeck.Services.Tests.Fakes;
using NestDeck.Ssh;

namespace NestDeck.Services.Tests.Sessions;

[TestClass]
public sealed class SshConnectionFactoryTests
{
    [TestMethod]
    public async Task PromptStrategy_RequestsCredentialWithoutReadingStoredSecret()
    {
        using var store = new RecordingSecretStore
        {
            ResolveFailure = new InvalidOperationException("The stored secret must not be read.")
        };
        var interaction = new RecordingInteraction
        {
            Request = static (_, _) => ValueTask.FromResult<SecretMaterial?>(
                SecretMaterial.FromString("typed-secret"))
        };
        var received = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = new SshConnectionFactory(
            store,
            new EmptyTrustRepository(),
            async (spec, secrets, _, _, _, token) =>
            {
                using var secret = await secrets
                    .ResolveAsync(GetPasswordReference(spec), token)
                    .ConfigureAwait(false);
                received.TrySetResult(secret?.CopyAsString() ?? string.Empty);
                return new FakeSshSessionConnection();
            });
        await using var session = await factory.ConnectAsync(
            CreateHost(),
            interaction,
            progress: null,
            CancellationToken.None);

        Assert.IsTrue(session.IsConnected);
        Assert.AreEqual("typed-secret", await received.Task);
        Assert.AreEqual(0, store.ResolveCount);
        Assert.AreEqual(1, interaction.Requests.Count);
        Assert.AreEqual(SshCredentialKind.Password, interaction.Requests[0].Kind);
        Assert.IsFalse(interaction.Requests[0].ReferenceMissing);
        Assert.IsNull(interaction.Requests[0].StoreError);
    }

    [TestMethod]
    public async Task StoredReference_ResolvesCredentialWithoutPrompting()
    {
        var host = CreateHost();
        var reference = HostSecretReferences.CreateSshLogin(host.Id, Guid.NewGuid());
        using var store = new RecordingSecretStore();
        store.Values[reference] = SecretMaterial.FromString("stored-secret");
        var interaction = new RecordingInteraction();
        var received = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = new SshConnectionFactory(
            store,
            new EmptyTrustRepository(),
            async (spec, secrets, _, _, _, token) =>
            {
                using var secret = await secrets
                    .ResolveAsync(GetPasswordReference(spec), token)
                    .ConfigureAwait(false);
                received.TrySetResult(secret?.CopyAsString() ?? string.Empty);
                return new FakeSshSessionConnection();
            });
        host = host with
        {
            CredentialStrategy = CredentialStrategy.StoredReference,
            CredentialReference = reference.Value
        };
        await using var session = await factory.ConnectAsync(
            host,
            interaction,
            progress: null,
            CancellationToken.None);

        Assert.AreEqual("stored-secret", await received.Task);
        Assert.AreEqual(1, store.ResolveCount);
        Assert.AreEqual(0, interaction.Requests.Count);
    }

    [TestMethod]
    public async Task StoreFailure_RequestsCredentialAndPreservesErrorCategory()
    {
        var host = CreateHost();
        var reference = HostSecretReferences.CreateSshLogin(host.Id, Guid.NewGuid());
        using var store = new RecordingSecretStore
        {
            ResolveFailure = new SecretStoreException(SecretStoreError.Locked, "locked")
        };
        var interaction = new RecordingInteraction
        {
            Request = static (_, _) => ValueTask.FromResult<SecretMaterial?>(
                SecretMaterial.FromString("typed-secret"))
        };
        var factory = new SshConnectionFactory(
            store,
            new EmptyTrustRepository(),
            static (_, _, _, _, _, _) =>
                ValueTask.FromResult<ISshSessionConnection>(new FakeSshSessionConnection()));
        host = host with
        {
            CredentialStrategy = CredentialStrategy.StoredReference,
            CredentialReference = reference.Value
        };

        await using var session = await factory.ConnectAsync(
            host,
            interaction,
            progress: null,
            CancellationToken.None);

        var request = interaction.Requests.Single();
        Assert.AreEqual<SecretStoreError?>(SecretStoreError.Locked, request.StoreError);
        Assert.IsFalse(request.ReferenceMissing);
        Assert.IsTrue(session.IsConnected);
    }

    [TestMethod]
    public async Task StoredPrivateKeyPassphrase_ResolvesWithMatchingPurpose()
    {
        var host = CreateHost();
        var reference = HostSecretReferences.CreateSshPrivateKeyPassphrase(
            host.Id,
            Guid.NewGuid());
        using var store = new RecordingSecretStore();
        store.Values[reference] = SecretMaterial.FromString("stored-passphrase");
        var interaction = new RecordingInteraction();
        var received = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = new SshConnectionFactory(
            store,
            new EmptyTrustRepository(),
            async (spec, secrets, _, _, _, token) =>
            {
                var privateKey = (SshAuthentication.PrivateKey)spec.Authentication;
                using var secret = await secrets
                    .ResolveAsync(privateKey.Passphrase!.Value, token)
                    .ConfigureAwait(false);
                received.TrySetResult(secret?.CopyAsString() ?? string.Empty);
                return new FakeSshSessionConnection();
            });
        host = host with
        {
            CredentialStrategy = CredentialStrategy.StoredReference,
            PrivateKeyReference = "keys/id_test",
            SshOptions = new SshOptions
            {
                AuthenticationMethod = SshAuthenticationMethod.PrivateKey,
                PrivateKeyPassphraseReference = reference.Value
            }
        };

        await using var session = await factory.ConnectAsync(
            host,
            interaction,
            progress: null,
            CancellationToken.None);

        Assert.AreEqual("stored-passphrase", await received.Task);
        Assert.AreEqual(1, store.ResolveCount);
        Assert.AreEqual(0, interaction.Requests.Count);
        Assert.IsTrue(session.IsConnected);
    }

    [TestMethod]
    public async Task WrongPurposeReference_RequestsInputWithoutReadingStore()
    {
        var host = CreateHost();
        var wrongReference = HostSecretReferences.CreateSshPrivateKeyPassphrase(
            host.Id,
            Guid.NewGuid());
        using var store = new RecordingSecretStore
        {
            ResolveFailure = new InvalidOperationException("A wrong-purpose reference must not be read.")
        };
        var interaction = new RecordingInteraction
        {
            Request = static (_, _) => ValueTask.FromResult<SecretMaterial?>(
                SecretMaterial.FromString("typed-secret"))
        };
        var factory = new SshConnectionFactory(
            store,
            new EmptyTrustRepository(),
            static (_, _, _, _, _, _) =>
                ValueTask.FromResult<ISshSessionConnection>(new FakeSshSessionConnection()));
        host = host with
        {
            CredentialStrategy = CredentialStrategy.StoredReference,
            CredentialReference = wrongReference.Value
        };

        await using var session = await factory.ConnectAsync(
            host,
            interaction,
            progress: null,
            CancellationToken.None);

        Assert.AreEqual(0, store.ResolveCount);
        Assert.IsTrue(interaction.Requests.Single().ReferenceMissing);
        Assert.IsTrue(session.IsConnected);
    }

    [TestMethod]
    public async Task WrongHostReference_RequestsInputWithoutReadingStore()
    {
        var host = CreateHost();
        var wrongReference = HostSecretReferences.CreateSshLogin(
            Guid.NewGuid(),
            Guid.NewGuid());
        using var store = new RecordingSecretStore
        {
            ResolveFailure = new InvalidOperationException("A reference for another host must not be read.")
        };
        var interaction = new RecordingInteraction
        {
            Request = static (_, _) => ValueTask.FromResult<SecretMaterial?>(
                SecretMaterial.FromString("typed-secret"))
        };
        var factory = new SshConnectionFactory(
            store,
            new EmptyTrustRepository(),
            static (_, _, _, _, _, _) =>
                ValueTask.FromResult<ISshSessionConnection>(new FakeSshSessionConnection()));
        host = host with
        {
            CredentialStrategy = CredentialStrategy.StoredReference,
            CredentialReference = wrongReference.Value
        };

        await using var session = await factory.ConnectAsync(
            host,
            interaction,
            progress: null,
            CancellationToken.None);

        Assert.AreEqual(0, store.ResolveCount);
        Assert.IsTrue(interaction.Requests.Single().ReferenceMissing);
        Assert.IsTrue(session.IsConnected);
    }

    [TestMethod]
    public async Task LegacyReference_RequestsInputWithoutReadingStore()
    {
        using var store = new RecordingSecretStore
        {
            ResolveFailure = new InvalidOperationException("A legacy reference must not be read.")
        };
        var interaction = new RecordingInteraction
        {
            Request = static (_, _) => ValueTask.FromResult<SecretMaterial?>(
                SecretMaterial.FromString("typed-secret"))
        };
        var factory = new SshConnectionFactory(
            store,
            new EmptyTrustRepository(),
            static (_, _, _, _, _, _) =>
                ValueTask.FromResult<ISshSessionConnection>(new FakeSshSessionConnection()));
        var host = CreateHost() with
        {
            CredentialStrategy = CredentialStrategy.StoredReference,
            CredentialReference = "legacy/login"
        };

        await using var session = await factory.ConnectAsync(
            host,
            interaction,
            progress: null,
            CancellationToken.None);

        Assert.AreEqual(0, store.ResolveCount);
        Assert.IsTrue(interaction.Requests.Single().ReferenceMissing);
        Assert.IsTrue(session.IsConnected);
    }

    [TestMethod]
    public async Task InvalidReferenceWithoutManualCredential_FailsConfiguration()
    {
        using var store = new RecordingSecretStore
        {
            ResolveFailure = new InvalidOperationException("An invalid reference must not be read.")
        };
        var interaction = new RecordingInteraction();
        var factory = new SshConnectionFactory(
            store,
            new EmptyTrustRepository(),
            static (_, _, _, _, _, _) =>
                ValueTask.FromResult<ISshSessionConnection>(new FakeSshSessionConnection()));
        var host = CreateHost() with
        {
            CredentialStrategy = CredentialStrategy.StoredReference,
            CredentialReference = "legacy/login"
        };

        var failure = await Assert.ThrowsExactlyAsync<HostConnectionException>(
            async () => await factory.ConnectAsync(
                host,
                interaction,
                progress: null,
                CancellationToken.None));

        Assert.AreEqual(HostConnectionError.Configuration, failure.Error);
        Assert.AreEqual(0, store.ResolveCount);
        Assert.IsTrue(interaction.Requests.Single().ReferenceMissing);
    }

    [TestMethod]
    public async Task ConnectedSession_ExposesAndForwardsShellCommands()
    {
        using var store = new RecordingSecretStore();
        var interaction = new RecordingInteraction
        {
            Request = static (_, _) => ValueTask.FromResult<SecretMaterial?>(
                SecretMaterial.FromString("typed-secret"))
        };
        string? receivedCommand = null;
        string? receivedWorkingDirectory = null;
        TimeSpan receivedTimeout = default;
        CancellationToken receivedToken = default;
        var expected = new SshCommandResult(0, "ready\n", string.Empty, null, false);
        var connection = new FakeSshSessionConnection
        {
            CanRunShellCommands = true,
        };
        connection.RunShellCommand = (
            command,
            workingDirectory,
            timeout,
            cancellationToken) =>
        {
            receivedCommand = command;
            receivedWorkingDirectory = workingDirectory;
            receivedTimeout = timeout;
            receivedToken = cancellationToken;
            return ValueTask.FromResult(expected);
        };
        var factory = new SshConnectionFactory(
            store,
            new EmptyTrustRepository(),
            (_, _, _, _, _, _) =>
                ValueTask.FromResult<ISshSessionConnection>(connection));
        using var cancellation = new CancellationTokenSource();

        await using var session = await factory.ConnectAsync(
            CreateHost(),
            interaction,
            progress: null,
            CancellationToken.None);

        Assert.IsInstanceOfType<ISshShellCommandSession>(session);
        var shellSession = (ISshShellCommandSession)session;
        Assert.IsTrue(shellSession.CanRunShellCommands);
        var actual = await shellSession.RunShellCommandAsync(
            "printf '%s\\n' ready",
            "/srv/app",
            TimeSpan.FromSeconds(7),
            cancellation.Token);

        Assert.AreEqual(expected, actual);
        Assert.AreEqual("printf '%s\\n' ready", receivedCommand);
        Assert.AreEqual("/srv/app", receivedWorkingDirectory);
        Assert.AreEqual(TimeSpan.FromSeconds(7), receivedTimeout);
        Assert.AreEqual(cancellation.Token, receivedToken);
    }

    [TestMethod]
    public async Task MissingReference_RequestsCredentialWithMissingFlag()
    {
        using var store = new RecordingSecretStore();
        var interaction = new RecordingInteraction
        {
            Request = static (_, _) => ValueTask.FromResult<SecretMaterial?>(
                SecretMaterial.FromString("typed-secret"))
        };
        var factory = new SshConnectionFactory(
            store,
            new EmptyTrustRepository(),
            static (_, _, _, _, _, _) =>
                ValueTask.FromResult<ISshSessionConnection>(new FakeSshSessionConnection()));
        var host = CreateHost() with
        {
            CredentialStrategy = CredentialStrategy.StoredReference,
            CredentialReference = null
        };

        await using var session = await factory.ConnectAsync(
            host,
            interaction,
            progress: null,
            CancellationToken.None);

        var request = interaction.Requests.Single();
        Assert.IsTrue(request.ReferenceMissing);
        Assert.IsNull(request.StoreError);
        Assert.IsTrue(session.IsConnected);
        Assert.AreEqual(0, store.ResolveCount);
    }

    [TestMethod]
    public async Task EmptyPrivateKeyPassphrase_DoesNotAttachPassphrase()
    {
        var interaction = new RecordingInteraction
        {
            Request = static (_, _) => ValueTask.FromResult<SecretMaterial?>(
                SecretMaterial.FromString(string.Empty))
        };
        SshAuthentication.PrivateKey? authentication = null;
        var factory = new SshConnectionFactory(
            new RecordingSecretStore(),
            new EmptyTrustRepository(),
            (spec, _, _, _, _, _) =>
            {
                authentication = spec.Authentication as SshAuthentication.PrivateKey;
                return ValueTask.FromResult<ISshSessionConnection>(new FakeSshSessionConnection());
            });
        var host = CreateHost() with
        {
            PrivateKeyReference = "keys/id_test",
            SshOptions = new SshOptions
            {
                AuthenticationMethod = SshAuthenticationMethod.PrivateKey
            }
        };

        await using var session = await factory.ConnectAsync(
            host,
            interaction,
            progress: null,
            CancellationToken.None);

        Assert.IsNotNull(authentication);
        Assert.IsNull(authentication.Passphrase);
        Assert.AreEqual(SshCredentialKind.PrivateKeyPassphrase, interaction.Requests.Single().Kind);
        Assert.IsTrue(session.IsConnected);
    }

    [TestMethod]
    public async Task DisposingSession_ClearsEphemeralCredential()
    {
        ISecretProvider? capturedSecrets = null;
        SecretReference? capturedReference = null;
        var interaction = new RecordingInteraction
        {
            Request = static (_, _) => ValueTask.FromResult<SecretMaterial?>(
                SecretMaterial.FromString("typed-secret"))
        };
        var factory = new SshConnectionFactory(
            new RecordingSecretStore(),
            new EmptyTrustRepository(),
            (spec, secrets, _, _, _, _) =>
            {
                capturedSecrets = secrets;
                capturedReference = GetPasswordReference(spec);
                return ValueTask.FromResult<ISshSessionConnection>(new FakeSshSessionConnection());
            });
        var session = await factory.ConnectAsync(
            CreateHost(),
            interaction,
            progress: null,
            CancellationToken.None);

        await session.DisposeAsync();

        Assert.IsNotNull(capturedSecrets);
        Assert.IsTrue(capturedReference.HasValue);
        await Assert.ThrowsExactlyAsync<ObjectDisposedException>(
            async () => await capturedSecrets.ResolveAsync(
                capturedReference.Value,
                CancellationToken.None));
    }

    [TestMethod]
    public async Task EachConnection_GetsAnIndependentTrustScope()
    {
        var interaction = new RecordingInteraction
        {
            Request = static (_, _) => ValueTask.FromResult<SecretMaterial?>(
                SecretMaterial.FromString("typed-secret"))
        };
        var trusts = new List<HostKeyTrustService>();
        var factory = new SshConnectionFactory(
            new RecordingSecretStore(),
            new EmptyTrustRepository(),
            (_, _, trust, _, _, _) =>
            {
                trusts.Add(trust);
                return ValueTask.FromResult<ISshSessionConnection>(new FakeSshSessionConnection());
            });

        var first = await factory.ConnectAsync(
            CreateHost(),
            interaction,
            progress: null,
            CancellationToken.None);
        var second = await factory.ConnectAsync(
            CreateHost(),
            interaction,
            progress: null,
            CancellationToken.None);
        await first.DisposeAsync();
        await second.DisposeAsync();

        Assert.AreEqual(2, trusts.Count);
        Assert.AreNotSame(trusts[0], trusts[1]);
    }

    [TestMethod]
    public async Task SameEndpoint_SerializesTheFullHandshake()
    {
        using var store = new RecordingSecretStore();
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callCount = 0;
        var requestCount = 0;
        var interaction = new RecordingInteraction
        {
            Request = (_, _) =>
            {
                if (Interlocked.Increment(ref requestCount) == 2)
                {
                    secondRequested.TrySetResult();
                }

                return ValueTask.FromResult<SecretMaterial?>(
                    SecretMaterial.FromString("typed-secret"));
            }
        };
        var factory = new SshConnectionFactory(
            store,
            new EmptyTrustRepository(),
            async (_, _, _, _, _, _) =>
            {
                if (Interlocked.Increment(ref callCount) == 1)
                {
                    firstEntered.TrySetResult();
                    await releaseFirst.Task.ConfigureAwait(false);
                }
                else
                {
                    secondEntered.TrySetResult();
                }

                return new FakeSshSessionConnection();
            });

        var firstTask = factory.ConnectAsync(
            CreateHost(),
            interaction,
            progress: null,
            CancellationToken.None).AsTask();
        await firstEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var secondTask = factory.ConnectAsync(
            CreateHost(),
            interaction,
            progress: null,
            CancellationToken.None).AsTask();
        try
        {
            await secondRequested.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Task.Delay(50);
            Assert.IsFalse(secondEntered.Task.IsCompleted);
        }
        finally
        {
            releaseFirst.TrySetResult();
        }

        var first = await firstTask.WaitAsync(TimeSpan.FromSeconds(5));
        var second = await secondTask.WaitAsync(TimeSpan.FromSeconds(5));
        await first.DisposeAsync();
        await second.DisposeAsync();

        Assert.IsTrue(secondEntered.Task.IsCompleted);
    }

    [TestMethod]
    public async Task SharedJumpPreparesTrustOnceAcrossConcurrentSshAndSftpHandshakes()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var store = new RecordingSecretStore();
        var repository = new MemoryTrustRepository();
        var hosts = new FakeHostStore();
        var shared = CreateHost() with { Address = "shared.example.com" };
        var inner = CreateHost() with { Address = "inner.example.com", SshOptions = new() { JumpHostId = shared.Id } };
        hosts.Seed(shared, inner);
        var sshTarget = CreateHost() with { Address = "one.example.com", SshOptions = new() { JumpHostId = inner.Id } };
        var sftpTarget = CreateHost() with { Address = "two.example.com", SshOptions = new() { JumpHostId = shared.Id } };
        var interaction = new RecordingInteraction
        {
            Request = static (_, _) => ValueTask.FromResult<SecretMaterial?>(SecretMaterial.FromString(Guid.NewGuid().ToString("N"))),
            Decision = HostKeyDecision.Trust,
        };
        var fingerprint = CreateFingerprint("shared-jump");
        var prepared = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var factory = new SshConnectionFactory(
            store, repository,
            async (spec, _, trust, approver, _, token) =>
            {
                var jump = spec.JumpHosts[0];
                await trust.PrepareAsync(jump.Endpoint, token);
                prepared.SetResult();
                await release.Task.WaitAsync(token);
                await SimulateHostKeyCheckAsync(jump, trust, approver, fingerprint, token);
                return new FakeSshSessionConnection();
            },
            sftpConnectHandler: async (spec, _, trust, approver, token) =>
            {
                await SimulateHostKeyCheckAsync(spec.JumpHosts.Single(), trust, approver, fingerprint, token);
                return new FakeSftpDirectorySession();
            },
            hosts: hosts);

        var first = factory.ConnectAsync(sshTarget, interaction, null, timeout.Token).AsTask();
        await prepared.Task.WaitAsync(timeout.Token);
        var second = factory.ConnectSftpAsync(sftpTarget, interaction, timeout.Token).AsTask();
        release.SetResult();
        await using var ssh = await first;
        await using var sftp = await second;
        Assert.AreEqual(1, interaction.HostKeyApprovalCount);
        Assert.AreEqual(1, repository.SaveCount);
    }

    [TestMethod]
    public async Task CancelingAnOverlappingRouteReleasesOnlyAcquiredEndpointsAndAllowsRetry()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        using var store = new RecordingSecretStore();
        var interaction = new RecordingInteraction
        {
            Request = static (_, _) => ValueTask.FromResult<SecretMaterial?>(SecretMaterial.FromString(Guid.NewGuid().ToString("N"))),
        };
        var hosts = new FakeHostStore();
        var blocked = CreateHost() with { Port = 2222 };
        var alias = CreateHost() with { Address = "HOST.EXAMPLE.COM.", SshOptions = new() { JumpHostId = blocked.Id } };
        hosts.Seed(blocked, alias);
        var direct = CreateHost();
        var routed = direct with { SshOptions = new() { JumpHostId = alias.Id } };
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var factory = new SshConnectionFactory(
            store, new EmptyTrustRepository(),
            async (spec, _, _, _, _, token) =>
            {
                if (spec.Endpoint.Port == blocked.Port)
                {
                    entered.SetResult();
                    await release.Task.WaitAsync(token);
                }

                return new FakeSshSessionConnection();
            },
            sftpConnectHandler: static (_, _, _, _, _) =>
                ValueTask.FromResult<ISftpDirectorySession>(new FakeSftpDirectorySession()),
            hosts: hosts);

        var first = factory.ConnectAsync(blocked, interaction, null, timeout.Token).AsTask();
        await entered.Task.WaitAsync(timeout.Token);
        try
        {
            // The route is 2222 -> 22 -> 22. It must hold port 22 once while waiting for 2222.
            var pending = factory.ConnectSftpAsync(routed, interaction, cancel.Token).AsTask();
            var follower = factory.ConnectAsync(direct, interaction, null, timeout.Token).AsTask();
            Assert.IsFalse(follower.IsCompleted);
            await cancel.CancelAsync();
            await Assert.ThrowsAsync<OperationCanceledException>(() => pending);
            await using var ssh = await follower;
            Assert.IsTrue(ssh.IsConnected);
        }
        finally
        {
            release.TrySetResult();
        }

        await using var original = await first;
        await using var retry = await factory.ConnectSftpAsync(routed, interaction, timeout.Token);
        Assert.IsTrue(retry.IsConnected);
    }

    [TestMethod]
    public async Task DifferentEndpoints_DoNotBlockEachOther()
    {
        using var store = new RecordingSecretStore();
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callCount = 0;
        var interaction = new RecordingInteraction
        {
            Request = static (_, _) => ValueTask.FromResult<SecretMaterial?>(
                SecretMaterial.FromString("typed-secret"))
        };
        var factory = new SshConnectionFactory(
            store,
            new EmptyTrustRepository(),
            async (_, _, _, _, _, _) =>
            {
                if (Interlocked.Increment(ref callCount) == 1)
                {
                    firstEntered.TrySetResult();
                    await releaseFirst.Task.ConfigureAwait(false);
                }
                else
                {
                    secondEntered.TrySetResult();
                }

                return new FakeSshSessionConnection();
            });

        var firstTask = factory.ConnectAsync(
            CreateHost() with { Address = "first.example.com" },
            interaction,
            progress: null,
            CancellationToken.None).AsTask();
        await firstEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var secondTask = factory.ConnectAsync(
            CreateHost() with { Address = "second.example.com" },
            interaction,
            progress: null,
            CancellationToken.None).AsTask();
        try
        {
            await secondEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            releaseFirst.TrySetResult();
        }

        var first = await firstTask.WaitAsync(TimeSpan.FromSeconds(5));
        var second = await secondTask.WaitAsync(TimeSpan.FromSeconds(5));
        await first.DisposeAsync();
        await second.DisposeAsync();
    }

    [TestMethod]
    public async Task TrustOnce_IsNotReusedByTheNextConnection()
    {
        using var store = new RecordingSecretStore();
        var repository = new MemoryTrustRepository();
        var fingerprint = CreateFingerprint("once");
        var interaction = new RecordingInteraction
        {
            Decision = HostKeyDecision.TrustOnce,
            Request = static (_, _) => ValueTask.FromResult<SecretMaterial?>(
                SecretMaterial.FromString("typed-secret"))
        };
        var factory = new SshConnectionFactory(
            store,
            repository,
            async (spec, _, trust, approver, _, token) =>
            {
                await SimulateHostKeyCheckAsync(spec, trust, approver, fingerprint, token);
                return new FakeSshSessionConnection();
            });

        var first = await factory.ConnectAsync(
            CreateHost(),
            interaction,
            progress: null,
            CancellationToken.None);
        await first.DisposeAsync();
        var second = await factory.ConnectAsync(
            CreateHost(),
            interaction,
            progress: null,
            CancellationToken.None);
        await second.DisposeAsync();

        Assert.AreEqual(2, interaction.HostKeyApprovalCount);
        Assert.AreEqual(0, repository.SaveCount);
    }

    [TestMethod]
    public async Task RememberedKey_IsReusedByTheNextConnection()
    {
        using var store = new RecordingSecretStore();
        var repository = new MemoryTrustRepository();
        var fingerprint = CreateFingerprint("remembered");
        var interaction = new RecordingInteraction
        {
            Decision = HostKeyDecision.Trust,
            Request = static (_, _) => ValueTask.FromResult<SecretMaterial?>(
                SecretMaterial.FromString("typed-secret"))
        };
        var factory = new SshConnectionFactory(
            store,
            repository,
            async (spec, _, trust, approver, _, token) =>
            {
                await SimulateHostKeyCheckAsync(spec, trust, approver, fingerprint, token);
                return new FakeSshSessionConnection();
            });

        var first = await factory.ConnectAsync(
            CreateHost(),
            interaction,
            progress: null,
            CancellationToken.None);
        await first.DisposeAsync();
        var second = await factory.ConnectAsync(
            CreateHost(),
            interaction,
            progress: null,
            CancellationToken.None);
        await second.DisposeAsync();

        Assert.AreEqual(1, interaction.HostKeyApprovalCount);
        Assert.AreEqual(1, repository.SaveCount);
    }

    [TestMethod]
    public async Task ChangedKey_IsRejectedWithoutOverwritingTrust()
    {
        using var store = new RecordingSecretStore();
        var endpoint = NetworkEndpoint.Create("host.example.com", 22);
        var repository = new MemoryTrustRepository();
        repository.Seed(endpoint, "ssh-ed25519", CreateFingerprint("old"));
        var interaction = new RecordingInteraction
        {
            Request = static (_, _) => ValueTask.FromResult<SecretMaterial?>(
                SecretMaterial.FromString("typed-secret"))
        };
        var factory = new SshConnectionFactory(
            store,
            repository,
            async (spec, _, trust, approver, _, token) =>
            {
                await SimulateHostKeyCheckAsync(
                    spec,
                    trust,
                    approver,
                    CreateFingerprint("changed"),
                    token);
                return new FakeSshSessionConnection();
            });

        var failure = await Assert.ThrowsExactlyAsync<HostKeyRejectedException>(
            async () => await factory.ConnectAsync(
                CreateHost(),
                interaction,
                progress: null,
                CancellationToken.None));

        Assert.AreEqual(HostKeyTrustState.Changed, failure.Challenge.State);
        Assert.AreEqual(1, interaction.HostKeyApprovalCount);
        Assert.AreEqual(0, repository.SaveCount);
    }

    private static SecretReference GetPasswordReference(SshConnectionSpec spec) =>
        spec.Authentication is SshAuthentication.Password password
            ? password.Secret
            : throw new InvalidOperationException("The connection did not use password authentication.");

    private static async ValueTask SimulateHostKeyCheckAsync(
        SshConnectionSpec spec,
        HostKeyTrustService trust,
        IHostKeyApprover approver,
        string fingerprint,
        CancellationToken cancellationToken)
    {
        await trust.PrepareAsync(spec.Endpoint, cancellationToken).ConfigureAwait(false);
        var evaluation = trust.Evaluate(spec.Endpoint, "ssh-ed25519", fingerprint);
        if (evaluation.CanConnect)
        {
            return;
        }

        var decision = await approver
            .ApproveAsync(evaluation.Challenge, cancellationToken)
            .ConfigureAwait(false);
        if (decision == HostKeyDecision.Reject)
        {
            throw new HostKeyRejectedException(
                evaluation.Challenge,
                "The changed host key was rejected.");
        }

        await trust
            .ApplyDecisionAsync(evaluation.Challenge, decision, cancellationToken)
            .ConfigureAwait(false);
    }

    private static string CreateFingerprint(string seed) =>
        "SHA256:" + Convert.ToBase64String(
            SHA256.HashData(Encoding.UTF8.GetBytes(seed))).TrimEnd('=');

    private static HostProfile CreateHost()
    {
        return new HostProfile
        {
            Id = Guid.NewGuid(),
            Name = "Test host",
            Address = "host.example.com",
            Port = 22,
            Username = "operator",
            Protocol = ConnectionProtocol.Ssh,
            Revision = 1,
            CredentialStrategy = CredentialStrategy.AskEveryTime
        };
    }

    private sealed class RecordingInteraction : ISshConnectionInteraction
    {
        private readonly Lock _gate = new();
        private readonly List<SshCredentialRequest> _requests = [];
        private int _hostKeyApprovalCount;

        public Func<SshCredentialRequest, CancellationToken, ValueTask<SecretMaterial?>> Request { get; set; } =
            static (_, _) => ValueTask.FromResult<SecretMaterial?>(null);

        public HostKeyDecision Decision { get; set; } = HostKeyDecision.Reject;

        public IReadOnlyList<SshCredentialRequest> Requests
        {
            get
            {
                lock (_gate)
                {
                    return _requests.ToArray();
                }
            }
        }

        public int HostKeyApprovalCount => Volatile.Read(ref _hostKeyApprovalCount);

        public ValueTask<HostKeyDecision> ApproveAsync(
            HostKeyChallenge challenge,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Interlocked.Increment(ref _hostKeyApprovalCount);
            return ValueTask.FromResult(Decision);
        }

        public ValueTask<SecretMaterial?> RequestCredentialAsync(
            SshCredentialRequest request,
            CancellationToken token)
        {
            lock (_gate)
            {
                _requests.Add(request);
            }

            return Request(request, token);
        }
    }

    private sealed class RecordingSecretStore : ISecretStore, IDisposable
    {
        public Dictionary<SecretReference, SecretMaterial> Values { get; } = [];

        public Exception? ResolveFailure { get; set; }

        public int ResolveCount { get; private set; }

        public ValueTask<SecretMaterial?> ResolveAsync(
            SecretReference reference,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ResolveCount++;
            if (ResolveFailure is not null)
            {
                throw ResolveFailure;
            }

            return ValueTask.FromResult<SecretMaterial?>(
                Values.TryGetValue(reference, out var value) ? value.Copy() : null);
        }

        public ValueTask<bool> ExistsAsync(
            SecretReference reference,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(Values.ContainsKey(reference));
        }

        public ValueTask SaveAsync(
            SecretReference reference,
            SecretMaterial value,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.CompletedTask;
        }

        public ValueTask DeleteAsync(
            SecretReference reference,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.CompletedTask;
        }

        public void Dispose()
        {
            foreach (var value in Values.Values)
            {
                value.Dispose();
            }

            Values.Clear();
        }
    }

    private sealed class EmptyTrustRepository : IHostKeyTrustRepository
    {
        public ValueTask<IReadOnlyList<KeyValuePair<string, HostKeyRecord>>> ListAsync(
            NetworkEndpoint endpoint,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult<IReadOnlyList<KeyValuePair<string, HostKeyRecord>>>([]);
        }

        public ValueTask SaveAsync(
            NetworkEndpoint endpoint,
            HostKeyRecord record,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new AssertFailedException("Host key persistence was not expected.");
        }

        public ValueTask RemoveAsync(
            NetworkEndpoint endpoint,
            string algorithm,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new AssertFailedException("Host key removal was not expected.");
        }
    }

    private sealed class MemoryTrustRepository : IHostKeyTrustRepository
    {
        private readonly Lock _gate = new();
        private readonly Dictionary<(NetworkEndpoint Endpoint, string Algorithm), HostKeyRecord> _records = [];
        private int _saveCount;

        public int SaveCount => Volatile.Read(ref _saveCount);

        public void Seed(NetworkEndpoint endpoint, string algorithm, string fingerprint)
        {
            lock (_gate)
            {
                _records[(endpoint, algorithm)] = new HostKeyRecord(algorithm, fingerprint);
            }
        }

        public ValueTask<IReadOnlyList<KeyValuePair<string, HostKeyRecord>>> ListAsync(
            NetworkEndpoint endpoint,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_gate)
            {
                IReadOnlyList<KeyValuePair<string, HostKeyRecord>> records = _records
                    .Where(entry => entry.Key.Endpoint == endpoint)
                    .Select(entry => new KeyValuePair<string, HostKeyRecord>(
                        entry.Key.Algorithm,
                        entry.Value))
                    .ToArray();
                return ValueTask.FromResult(records);
            }
        }

        public ValueTask SaveAsync(
            NetworkEndpoint endpoint,
            HostKeyRecord record,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_gate)
            {
                _records[(endpoint, record.Algorithm)] = record;
                _saveCount++;
            }

            return ValueTask.CompletedTask;
        }

        public ValueTask RemoveAsync(
            NetworkEndpoint endpoint,
            string algorithm,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_gate)
            {
                _records.Remove((endpoint, algorithm));
            }

            return ValueTask.CompletedTask;
        }
    }
}
