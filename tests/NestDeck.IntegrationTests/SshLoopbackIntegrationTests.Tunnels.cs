using System.Net;
using System.Net.Sockets;
using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.Core.Connections;
using NestDeck.Core.Hosts;
using NestDeck.Data.Hosts;
using NestDeck.Services.Hosts;
using NestDeck.Services.Sessions;
using NestDeck.Ssh;

namespace NestDeck.IntegrationTests;

public sealed partial class SshLoopbackIntegrationTests
{
    [TestMethod]
    [Timeout(45000)]
    public async Task SavedJumpChain_AuthenticatesEveryHopAndNeverFallsBackToDirect()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var token = timeout.Token;
        await using var fixture = await StartFixtureAsync(token);
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            using var store = new SqliteHostStore(Path.Combine(directory.FullName, "hosts.db"));
            using var secrets = new RecordingSecretStore();
            using var hosts = new HostLibraryService(store, secrets);
            var first = await hosts.CreateAsync(CreateHost(fixture.Startup), token);
            var second = await hosts.CreateAsync(CreateHost(fixture.Startup) with
            {
                Address = "jump.test", SshOptions = new SshOptions { JumpHostId = first.Id }
            }, token);
            var target = await hosts.CreateAsync(CreateHost(fixture.Startup) with
            {
                Address = "target.test", SshOptions = new SshOptions { JumpHostId = second.Id }
            }, token);
            using var factory = new SshConnectionFactory(secrets, new InMemoryHostKeyTrustRepository(), store);
            var interaction = new FixtureInteraction(fixture.Startup.TestPassword);
            var rejection = await Assert.ThrowsExactlyAsync<HostKeyRejectedException>(() =>
                factory.ConnectAsync(target, interaction, null, token).AsTask());
            Assert.AreEqual(first.Address, rejection.Challenge.Endpoint.Host);

            interaction.Decision = HostKeyDecision.Trust;
            await using (var session = await factory.ConnectAsync(target, interaction, null, token))
            {
                await using var terminal = await session.OpenTerminalAsync(new PtySize(), token);
                await ReadUntilAsync(terminal, "ready", token);
            }

            Assert.AreEqual(4, interaction.ApprovalCount);
            Assert.AreEqual(target.Address, interaction.LastChallenge!.Endpoint.Host);
            await using (var sftp = await factory.ConnectSftpAsync(target, interaction, token))
            {
                Assert.IsTrue(sftp.IsConnected);
            }

            var stats = await WaitForFixtureIdleAsync(fixture, token);
            Assert.AreEqual(6, stats.AcceptedAuthentications);
            Assert.AreEqual(4, interaction.ApprovalCount);

            await Assert.ThrowsExactlyAsync<HostValidationException>(() => hosts.UpdateAsync(first with
            {
                SshOptions = new SshOptions { JumpHostId = target.Id }
            }, token));
            await hosts.DeleteAsync(first.Id, first.Revision, token);
            var requests = interaction.CredentialRequestCount;
            var missing = await Assert.ThrowsExactlyAsync<HostConnectionException>(() =>
                factory.ConnectAsync(target, interaction, null, token).AsTask());
            Assert.AreEqual(HostConnectionError.Configuration, missing.Error);
            Assert.AreEqual(requests, interaction.CredentialRequestCount);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            directory.Delete(recursive: true);
        }
    }

    [TestMethod]
    [DataRow(SshTunnelKind.Local)]
    [DataRow(SshTunnelKind.Remote)]
    [DataRow(SshTunnelKind.Dynamic)]
    [Timeout(30000)]
    public async Task SshTunnel_CarriesSftpAndReleasesListener(SshTunnelKind kind)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var token = timeout.Token;
        await using var fixture = await StartFixtureAsync(token);
        var host = CreateHost(fixture.Startup);
        using var factory = CreateFactory();
        var interaction = new FixtureInteraction(fixture.Startup.TestPassword) { Decision = HostKeyDecision.TrustOnce };
        await using var runtime = new SshSessionRuntime(host, factory, interaction);
        await runtime.StartAsync(new PtySize(), token);

        using var port = new TcpListener(IPAddress.Loopback, 0);
        port.Start();
        var listenPort = ((IPEndPoint)port.LocalEndpoint).Port;
        var rule = new SshTunnel(kind, "127.0.0.1", listenPort,
            kind == SshTunnelKind.Remote ? host.Address : "target.test", host.Port);
        await Assert.ThrowsExactlyAsync<SshTunnelListenException>(() =>
            runtime.OpenTunnelAsync(runtime.Generation, rule, null, token).AsTask());
        port.Stop();

        var forwarded = kind == SshTunnelKind.Dynamic
            ? host with
            {
                Address = "target.test",
                SshOptions = new SshOptions { Proxy = new SshProxyOptions(SshProxyKind.Socks5, host.Address, listenPort) }
            }
            : host with { Port = listenPort };
        await using (var tunnel = await runtime.OpenTunnelAsync(runtime.Generation, rule, null, token))
        {
            await using var sftp = await factory.ConnectSftpAsync(forwarded, interaction, token);
            Assert.IsTrue(sftp.IsConnected);
            Assert.AreEqual(1, (await fixture.GetStatsAsync(token)).AcceptedSftpCount);
        }

        using var probe = new TcpClient();
        var refused = await Assert.ThrowsExactlyAsync<SocketException>(() =>
            probe.ConnectAsync(IPAddress.Loopback, listenPort, token).AsTask());
        Assert.AreEqual(SocketError.ConnectionRefused, refused.SocketErrorCode);
        Assert.AreEqual(SshSessionState.Connected, runtime.State);
    }
}
