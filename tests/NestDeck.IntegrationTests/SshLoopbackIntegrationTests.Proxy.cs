using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.Core.Connections;
using NestDeck.Core.Hosts;
using NestDeck.Core.Security;
using NestDeck.Data.Hosts;
using NestDeck.Services.Hosts;
using NestDeck.Services.Sessions;
using NestDeck.Ssh;

namespace NestDeck.IntegrationTests;

public sealed partial class SshLoopbackIntegrationTests
{
    [TestMethod]
    [DataRow(SshProxyKind.HttpConnect)]
    [DataRow(SshProxyKind.Socks5)]
    [Timeout(30000)]
    public async Task SavedProxyAndLoginConnectWithoutPromptsOverSshAndSftp(SshProxyKind kind)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var token = timeout.Token;
        await using var fixture = await StartFixtureAsync(token);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var proxy = new SshProxyOptions(
            kind, "127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port, Guid.NewGuid().ToString("N"));
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            using var store = new SqliteHostStore(Path.Combine(directory.FullName, "hosts.db"));
            using var secrets = new RecordingSecretStore();
            using var hosts = new HostLibraryService(store, secrets);
            var draft = CreateHost(fixture.Startup) with
            {
                CredentialStrategy = CredentialStrategy.StoredReference,
                SshOptions = new SshOptions { Proxy = proxy }
            };
            using var login = SecretMaterial.FromString(fixture.Startup.TestPassword);
            using var password = SecretMaterial.FromString(Guid.NewGuid().ToString("N"));
            var created = await hosts.CreateAsync(draft, login, password, token);
            var host = await hosts.GetAsync(created.Id, token);
            Assert.IsNotNull(host);
            Assert.IsTrue(HostSecretReferences.TryGetSshLogin(host.Id, host.CredentialReference, out var loginRef));
            Assert.IsTrue(HostSecretReferences.TryGetSshProxy(host.Id, host.SshOptions.ProxyCredentialReference, out var proxyRef));
            Assert.IsTrue(loginRef != proxyRef);
            Assert.AreEqual(2, secrets.SaveCount);

            var trust = new InMemoryHostKeyTrustRepository();
            await trust.SaveAsync(NetworkEndpoint.Create(host.Address, host.Port),
                new HostKeyRecord("ssh-ed25519", fixture.Startup.Fingerprint), token);
            using var factory = new SshConnectionFactory(secrets, trust, store);
            var interaction = new FailingCredentialInteraction();
            await VerifyThroughProxyAsync(sftp: false);
            await VerifyThroughProxyAsync(sftp: true);
            Assert.AreEqual(2, (await WaitForFixtureIdleAsync(fixture, token)).AcceptedAuthentications);

            // Missing proxy credentials must fail before dialing or requesting a login password.
            listener.Stop();
            await secrets.DeleteAsync(proxyRef, token);
            var error = await Assert.ThrowsExactlyAsync<HostConnectionException>(() =>
                factory.ConnectAsync(host, interaction, progress: null, token).AsTask());
            Assert.AreEqual(HostConnectionError.ProxyCredentials, error.Error);
            Assert.IsTrue(await secrets.ExistsAsync(loginRef, token));
            Assert.AreEqual(0, interaction.CredentialRequestCount);
            Assert.AreEqual(0, interaction.ApprovalCount);

            async Task VerifyThroughProxyAsync(bool sftp)
            {
                using var forwarding = CancellationTokenSource.CreateLinkedTokenSource(token);
                var relay = RelayFixtureOnceAsync(listener, proxy, password, fixture.Startup.Port, forwarding.Token);
                IAsyncDisposable? connection = null;
                try
                {
                    if (sftp)
                    {
                        var session = await factory.ConnectSftpAsync(host, interaction, token);
                        connection = session;
                        Assert.IsTrue(session.IsConnected);
                    }
                    else
                    {
                        var session = await factory.ConnectAsync(host, interaction, progress: null, token);
                        connection = session;
                        await using var terminal = await session.OpenTerminalAsync(new PtySize(80, 24), token);
                        await ReadUntilAsync(terminal, "ready", token);
                    }
                }
                finally
                {
                    // Quiesce both copy operations before closing the authenticated client.
                    await using (connection)
                    {
                        await forwarding.CancelAsync();
                        await relay;
                    }
                }
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            directory.Delete(recursive: true);
        }
    }

    private static async Task RelayFixtureOnceAsync(
        TcpListener listener, SshProxyOptions proxy, SecretMaterial password, int fixturePort, CancellationToken token)
    {
        using var client = await listener.AcceptTcpClientAsync(token);
        var stream = client.GetStream();
        if (proxy.Kind == SshProxyKind.HttpConnect)
        {
            using var headers = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
            Assert.IsTrue(await headers.ReadLineAsync(token) == $"CONNECT 127.0.0.1:{fixturePort} HTTP/1.1");
            var basic = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{proxy.Username}:{password.CopyAsString()}"));
            var authenticated = false;
            while (await headers.ReadLineAsync(token) is { Length: > 0 } header)
            {
                authenticated |= header == $"Proxy-Authorization: Basic {basic}";
            }

            Assert.IsTrue(authenticated, "Unexpected HTTP proxy credentials.");
            await stream.WriteAsync("HTTP/1.1 200 OK\r\n\r\n"u8.ToArray(), token);
        }
        else
        {
            await ExpectAsync([5, 2, 0, 2]);
            await stream.WriteAsync(new byte[] { 5, 2 }, token);
            var user = Encoding.UTF8.GetBytes(proxy.Username);
            var secret = password.CopyBytes();
            await ExpectAsync([1, (byte)user.Length, ..user, (byte)secret.Length, ..secret]);
            await stream.WriteAsync(new byte[] { 1, 0 }, token);
            await ExpectAsync([5, 1, 0, 1, 127, 0, 0, 1, (byte)(fixturePort >> 8), (byte)fixturePort]);
            await stream.WriteAsync(new byte[] { 5, 0, 0, 1, 127, 0, 0, 1, 0, 0 }, token);
        }

        // Never use a destination from the request. This fixture only connects back to its own SSH server.
        using var fixture = new TcpClient(AddressFamily.InterNetwork);
        await fixture.ConnectAsync(IPAddress.Loopback, fixturePort, token);
        var remote = fixture.GetStream();
        try
        {
            await Task.WhenAll(stream.CopyToAsync(remote, token), remote.CopyToAsync(stream, token));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return;
        }

        async Task ExpectAsync(byte[] expected)
        {
            var received = new byte[expected.Length];
            await stream.ReadExactlyAsync(received, token);
            Assert.IsTrue(received.AsSpan().SequenceEqual(expected), "Unexpected SOCKS5 handshake.");
        }
    }
}
