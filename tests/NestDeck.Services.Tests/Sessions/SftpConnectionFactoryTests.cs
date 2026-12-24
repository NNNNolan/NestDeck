using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.Core.Connections;
using NestDeck.Core.Files;
using NestDeck.Core.Hosts;
using NestDeck.Core.Security;
using NestDeck.Services.Sessions;
using NestDeck.Services.Tests.Fakes;

namespace NestDeck.Services.Tests.Sessions;

[TestClass]
public sealed class SftpConnectionFactoryTests
{
    [TestMethod]
    public async Task ConnectSftpAsync_PromptStrategyUsesScopedCredentialWithoutOpeningShell()
    {
        using var storedSecrets = new RecordingSecretProvider
        {
            ResolveFailure = new AssertFailedException(
                "The stored secret must not be read for prompt credentials.")
        };
        var interaction = new FakeSshConnectionInteraction
        {
            RequestCredential = static (_, _) => ValueTask.FromResult<SecretMaterial?>(
                SecretMaterial.FromString("typed-secret"))
        };
        var sshHandlerCount = 0;
        ISecretProvider? capturedSecrets = null;
        SecretReference? capturedReference = null;
        var factory = new SshConnectionFactory(
            storedSecrets,
            new EmptyTrustRepository(),
            (_, _, _, _, _, _) =>
            {
                Interlocked.Increment(ref sshHandlerCount);
                throw new AssertFailedException("SFTP must not open a Shell session.");
            },
            sftpConnectHandler: async (spec, secrets, _, _, token) =>
            {
                capturedSecrets = secrets;
                capturedReference = GetPasswordReference(spec);
                using var secret = await secrets
                    .ResolveAsync(capturedReference.Value, token)
                    .ConfigureAwait(false);
                Assert.AreEqual("typed-secret", secret?.CopyAsString());
                return new FakeSftpDirectorySession();
            });

        var session = await ((ISftpConnectionFactory)factory).ConnectSftpAsync(
            CreateHost(),
            interaction,
            CancellationToken.None);
        try
        {
            Assert.IsTrue(session.IsConnected);
            Assert.AreEqual("/home/operator", session.WorkingDirectory);
            Assert.AreEqual(1, interaction.CredentialRequestCount);
            Assert.AreEqual(SshCredentialKind.Password, interaction.LastRequest?.Kind);
            Assert.AreEqual(0, storedSecrets.ResolveCount);
            Assert.AreEqual(0, sshHandlerCount);
        }
        finally
        {
            await session.DisposeAsync();
        }

        Assert.IsNotNull(capturedSecrets);
        Assert.IsTrue(capturedReference.HasValue);
        await Assert.ThrowsExactlyAsync<ObjectDisposedException>(
            async () => await capturedSecrets.ResolveAsync(
                capturedReference.Value,
                CancellationToken.None));
    }

    [TestMethod]
    public async Task ConnectSftpAsync_StoredReferenceResolvesWithoutPrompting()
    {
        var host = CreateHost();
        var reference = HostSecretReferences.CreateSshLogin(host.Id, Guid.NewGuid());
        using var storedSecrets = new RecordingSecretProvider();
        storedSecrets.Values[reference] = SecretMaterial.FromString("stored-secret");
        var interaction = new FakeSshConnectionInteraction
        {
            RequestCredential = static (_, _) => throw new AssertFailedException(
                "Stored credentials must not prompt.")
        };
        string? received = null;
        var factory = new SshConnectionFactory(
            storedSecrets,
            new EmptyTrustRepository(),
            static (_, _, _, _, _, _) => throw new AssertFailedException(
                "SFTP must not open a Shell session."),
            sftpConnectHandler: async (spec, secrets, _, _, token) =>
            {
                using var secret = await secrets
                    .ResolveAsync(GetPasswordReference(spec), token)
                    .ConfigureAwait(false);
                received = secret?.CopyAsString();
                return new FakeSftpDirectorySession();
            });
        host = host with
        {
            CredentialStrategy = CredentialStrategy.StoredReference,
            CredentialReference = reference.Value
        };

        await using var session = await factory.ConnectSftpAsync(
            host,
            interaction,
            CancellationToken.None);

        Assert.AreEqual("stored-secret", received);
        Assert.AreEqual(1, storedSecrets.ResolveCount);
        Assert.AreEqual(0, interaction.CredentialRequestCount);
        Assert.IsTrue(session.IsConnected);
    }

    [TestMethod]
    public async Task ConnectSftpAsync_CancellationAfterTransportReturnsDisposesLateSession()
    {
        using var storedSecrets = new RecordingSecretProvider();
        var interaction = new FakeSshConnectionInteraction
        {
            RequestCredential = static (_, _) => ValueTask.FromResult<SecretMaterial?>(
                SecretMaterial.FromString("typed-secret"))
        };
        var entered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var lateSession = new FakeSftpDirectorySession();
        ISecretProvider? capturedSecrets = null;
        SecretReference? capturedReference = null;
        var factory = new SshConnectionFactory(
            storedSecrets,
            new EmptyTrustRepository(),
            static (_, _, _, _, _, _) => throw new AssertFailedException(
                "SFTP must not open a Shell session."),
            sftpConnectHandler: async (spec, secrets, _, _, _) =>
            {
                capturedSecrets = secrets;
                capturedReference = GetPasswordReference(spec);
                entered.TrySetResult();
                await release.Task.ConfigureAwait(false);
                return lateSession;
            });
        using var cancellation = new CancellationTokenSource();

        var connectTask = factory.ConnectSftpAsync(
            CreateHost(),
            interaction,
            cancellation.Token).AsTask();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();
        release.TrySetResult();

        var exception = await Assert.ThrowsExactlyAsync<OperationCanceledException>(
            async () => await connectTask.WaitAsync(TimeSpan.FromSeconds(5)));

        Assert.AreEqual(cancellation.Token, exception.CancellationToken);
        Assert.IsTrue(lateSession.IsDisposed);
        Assert.IsNotNull(capturedSecrets);
        Assert.IsTrue(capturedReference.HasValue);
        await Assert.ThrowsExactlyAsync<ObjectDisposedException>(
            async () => await capturedSecrets.ResolveAsync(
                capturedReference.Value,
                CancellationToken.None));
    }

    [TestMethod]
    public async Task SameEndpoint_SerializesSshAndSftpHandshakes()
    {
        using var storedSecrets = new RecordingSecretProvider();
        var interaction = new FakeSshConnectionInteraction
        {
            RequestCredential = static (_, _) => ValueTask.FromResult<SecretMaterial?>(
                SecretMaterial.FromString("typed-secret"))
        };
        var sftpEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSftp = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var sshEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = new SshConnectionFactory(
            storedSecrets,
            new EmptyTrustRepository(),
            (_, _, _, _, _, _) =>
            {
                sshEntered.TrySetResult();
                return ValueTask.FromResult<ISshSessionConnection>(
                    new FakeSshSessionConnection());
            },
            sftpConnectHandler: async (_, _, _, _, _) =>
            {
                sftpEntered.TrySetResult();
                await releaseSftp.Task.ConfigureAwait(false);
                return new FakeSftpDirectorySession();
            });
        var host = CreateHost();

        var sftpTask = factory.ConnectSftpAsync(
            host,
            interaction,
            CancellationToken.None).AsTask();
        await sftpEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var sshTask = factory.ConnectAsync(
            host,
            interaction,
            progress: null,
            CancellationToken.None).AsTask();
        try
        {
            await Task.Delay(100);
            Assert.IsFalse(sshEntered.Task.IsCompleted);
        }
        finally
        {
            releaseSftp.TrySetResult();
        }

        await using var sftpSession = await sftpTask.WaitAsync(TimeSpan.FromSeconds(5));
        await using var sshSession = await sshTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(sshEntered.Task.IsCompleted);
    }

    [TestMethod]
    public async Task ConnectSftpAsync_FailureReleasesSecretsAndEndpointGate()
    {
        using var storedSecrets = new RecordingSecretProvider();
        var interaction = new FakeSshConnectionInteraction
        {
            RequestCredential = static (_, _) => ValueTask.FromResult<SecretMaterial?>(
                SecretMaterial.FromString("typed-secret"))
        };
        var attempts = 0;
        ISecretProvider? failedSecrets = null;
        SecretReference? failedReference = null;
        var factory = new SshConnectionFactory(
            storedSecrets,
            new EmptyTrustRepository(),
            static (_, _, _, _, _, _) => throw new AssertFailedException(
                "SFTP must not open a Shell session."),
            sftpConnectHandler: (spec, secrets, _, _, _) =>
            {
                if (Interlocked.Increment(ref attempts) == 1)
                {
                    failedSecrets = secrets;
                    failedReference = GetPasswordReference(spec);
                    throw new HostConnectionException(
                        HostConnectionError.Protocol,
                        "The SFTP subsystem was rejected.");
                }

                return ValueTask.FromResult<ISftpDirectorySession>(
                    new FakeSftpDirectorySession());
            });

        var failure = await Assert.ThrowsExactlyAsync<HostConnectionException>(
            async () => await factory.ConnectSftpAsync(
                CreateHost(),
                interaction,
                CancellationToken.None));

        Assert.AreEqual(HostConnectionError.Protocol, failure.Error);
        Assert.IsNotNull(failedSecrets);
        Assert.IsTrue(failedReference.HasValue);
        await Assert.ThrowsExactlyAsync<ObjectDisposedException>(
            async () => await failedSecrets.ResolveAsync(
                failedReference.Value,
                CancellationToken.None));

        await using var session = await factory.ConnectSftpAsync(
            CreateHost(),
            interaction,
            CancellationToken.None).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(session.IsConnected);
        Assert.AreEqual(2, attempts);
    }

    [TestMethod]
    public async Task ReturnedSession_RejectsNonAbsoluteAndControlCharacterPathsBeforeAccess()
    {
        using var storedSecrets = new RecordingSecretProvider();
        var interaction = new FakeSshConnectionInteraction
        {
            RequestCredential = static (_, _) => ValueTask.FromResult<SecretMaterial?>(
                SecretMaterial.FromString("typed-secret"))
        };
        var backingSession = new FakeSftpDirectorySession();
        var factory = new SshConnectionFactory(
            storedSecrets,
            new EmptyTrustRepository(),
            static (_, _, _, _, _, _) => throw new AssertFailedException(
                "SFTP must not open a Shell session."),
            sftpConnectHandler: (_, _, _, _, _) =>
                ValueTask.FromResult<ISftpDirectorySession>(backingSession));

        var session = await factory.ConnectSftpAsync(
            CreateHost(),
            interaction,
            CancellationToken.None);
        try
        {
            foreach (var invalidPath in new[] { "relative", "C:\\remote", "/bad\npath" })
            {
                await Assert.ThrowsExactlyAsync<ArgumentException>(
                    async () => await session.ListAsync(
                        invalidPath,
                        CancellationToken.None));
            }

            Assert.AreEqual(0, backingSession.ListPaths.Count);
            await session.ListAsync("/readonly", CancellationToken.None);
            CollectionAssert.AreEqual(
                new[] { "/readonly" },
                backingSession.ListPaths);

            backingSession.Disconnect();
            Assert.IsFalse(session.IsConnected);
        }
        finally
        {
            await session.DisposeAsync();
            await session.DisposeAsync();
        }

        Assert.IsTrue(backingSession.IsDisposed);
        await Assert.ThrowsExactlyAsync<ObjectDisposedException>(
            async () => await session.ListAsync("/readonly", CancellationToken.None));
        Assert.ThrowsExactly<ObjectDisposedException>(
            () => _ = session.WorkingDirectory);
    }

    [TestMethod]
    public async Task ConnectSftpAsync_RejectsRdpHostWithoutPromptOrTransport()
    {
        using var storedSecrets = new RecordingSecretProvider();
        var interaction = new FakeSshConnectionInteraction
        {
            RequestCredential = static (_, _) => throw new AssertFailedException(
                "An RDP host must not request SSH credentials.")
        };
        var transports = 0;
        var factory = new SshConnectionFactory(
            storedSecrets,
            new EmptyTrustRepository(),
            static (_, _, _, _, _, _) => throw new AssertFailedException(
                "SFTP must not open a Shell session."),
            sftpConnectHandler: (_, _, _, _, _) =>
            {
                Interlocked.Increment(ref transports);
                return ValueTask.FromResult<ISftpDirectorySession>(
                    new FakeSftpDirectorySession());
            });
        var host = CreateHost() with { Protocol = ConnectionProtocol.Rdp };

        var failure = await Assert.ThrowsExactlyAsync<HostConnectionException>(
            async () => await factory.ConnectSftpAsync(
                host,
                interaction,
                CancellationToken.None));

        Assert.AreEqual(HostConnectionError.Configuration, failure.Error);
        Assert.AreEqual(0, interaction.CredentialRequestCount);
        Assert.AreEqual(0, transports);
    }

    private static SecretReference GetPasswordReference(SshConnectionSpec spec) =>
        spec.Authentication is SshAuthentication.Password password
            ? password.Secret
            : throw new AssertFailedException("The connection did not use password authentication.");

    private static HostProfile CreateHost()
    {
        return new HostProfile
        {
            Id = Guid.NewGuid(),
            Name = "SFTP test host",
            Address = "host.example.com",
            Port = 22,
            Username = "operator",
            Protocol = ConnectionProtocol.Ssh,
            Revision = 1,
            CredentialStrategy = CredentialStrategy.AskEveryTime
        };
    }

    private sealed class RecordingSecretProvider : ISecretProvider, IDisposable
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
}
