using System.Net;
using System.Net.Sockets;
using Remote.Core.Connections;
using Remote.Core.Security;
using Remote.Security;
using Remote.Ssh;
using Renci.SshNet;

namespace Remote.Ssh.Tests;

[TestClass]
public sealed class SshBoundaryTests
{
    [TestMethod]
    public void PtyOptions_RejectsInvalidDimensions()
    {
        var defaults = new PtyOptions();

        Assert.AreEqual(120u, defaults.Columns);
        Assert.AreEqual(32u, defaults.Rows);
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new PtyOptions(Columns: 0));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new PtyOptions(Rows: 1001));
    }

    [TestMethod]
    public void ConnectionSpec_RejectsControlCharactersAndTimeouts()
    {
        var endpoint = NetworkEndpoint.Create("host.example", 22);
        var password = new SshAuthentication.Password(new SecretReference("ssh/password"));

        Assert.ThrowsExactly<ArgumentException>(
            () => new SshConnectionSpec(endpoint, "user\nname", password));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(
            () => new SshConnectionSpec(endpoint, "user", password, TimeSpan.Zero));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(
            () => new SshConnectionSpec(endpoint, "user", password, keepAliveInterval: TimeSpan.Zero));
    }

    [TestMethod]
    public void FixedCommands_AreConstantsWithoutRequestData()
    {
        var commands = Enum.GetValues<SshFixedAction>()
            .Select(action => SshFixedCommands.GetText(action))
            .ToArray();

        Assert.AreEqual("uname -srm", SshFixedCommands.GetText(SshFixedAction.SystemIdentity));
        Assert.AreEqual("LC_ALL=C df -Pk", SshFixedCommands.GetText(SshFixedAction.DiskUsage));
        Assert.AreEqual(
            "LC_ALL=C ps -eo pid=,comm=,%cpu=,rss=",
            SshFixedCommands.GetText(SshFixedAction.ProcessList));
        Assert.AreEqual(
            "LC_ALL=C docker ps --all --no-trunc --format " +
            "'{\"Id\":{{json .ID}},\"Name\":{{json .Names}},\"State\":{{json .State}}," +
            "\"Image\":{{json .Image}},\"Ports\":{{json .Ports}}}'",
            SshFixedCommands.GetText(SshFixedAction.ListContainers));
        Assert.AreEqual(commands.Length, commands.Distinct(StringComparer.Ordinal).Count());
        Assert.IsTrue(commands.All(command => command.Length > 0 && !command.Contains('\r') && !command.Contains('\n')));
    }

    [TestMethod]
    public void DockerFixedCommands_OnlyAppendValidatedContainerIds()
    {
        const string id =
            "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

        Assert.AreEqual(
            "LC_ALL=C docker inspect --type container --format " +
            $"'{SshFixedCommands.InspectFormat}' {id}",
            SshFixedCommands.GetDockerText(
                SshDockerCommand.Inspect,
                id));
        Assert.AreEqual(
            $"LC_ALL=C docker logs --timestamps --tail 200 {id}",
            SshFixedCommands.GetDockerText(
                SshDockerCommand.Logs,
                id));
        Assert.AreEqual(
            $"LC_ALL=C docker start {id}",
            SshFixedCommands.GetDockerText(
                SshDockerCommand.Start,
                id));
        Assert.AreEqual(
            $"LC_ALL=C docker stop {id}",
            SshFixedCommands.GetDockerText(
                SshDockerCommand.Stop,
                id));
        Assert.AreEqual(
            $"LC_ALL=C docker restart {id}",
            SshFixedCommands.GetDockerText(
                SshDockerCommand.Restart,
                id));
        Assert.AreEqual(
            $"LC_ALL=C docker rm {id}",
            SshFixedCommands.GetDockerText(
                SshDockerCommand.Remove,
                id));
        StringAssert.Contains(
            SshFixedCommands.InspectFormat,
            "range $index, $mount := .Mounts");
        StringAssert.Contains(
            SshFixedCommands.InspectFormat,
            "\"Name\":{{with index $mount \"Name\"}}{{json .}}" +
            "{{else}}{{json \"\"}}{{end}}");
        StringAssert.Contains(
            SshFixedCommands.InspectFormat,
            "\"Destination\":{{json $mount.Destination}}");
        Assert.IsFalse(
            SshFixedCommands.InspectFormat.Contains(
                "Source",
                StringComparison.Ordinal));
        Assert.IsFalse(
            SshFixedCommands.InspectFormat.Contains(
                "NetworkSettings",
                StringComparison.Ordinal));
        Assert.IsFalse(
            SshFixedCommands.InspectFormat.Contains(
                "Config.Image",
                StringComparison.Ordinal));
        Assert.IsFalse(
            SshFixedCommands.InspectFormat.Contains(
                "State.Status",
                StringComparison.Ordinal));

        foreach (var command in Enum.GetValues<SshDockerCommand>())
        {
            foreach (var invalid in new[]
                     {
                         string.Empty,
                         id.ToUpperInvariant(),
                         id[..63],
                         $"{id}\nrm -rf /",
                         "web",
                     })
            {
                Assert.ThrowsExactly<ArgumentException>(
                    () => SshFixedCommands.GetDockerText(
                        command,
                        invalid));
            }
        }
    }

    [TestMethod]
    public async Task AlreadyCancelledConnect_DoesNotResolveCredentials()
    {
        var secrets = new CountingSecretProvider();
        var connector = new SshConnector(secrets, new HostKeyTrustService());
        var spec = new SshConnectionSpec(
            NetworkEndpoint.Create("127.0.0.1", 1),
            "user",
            new SshAuthentication.Password(new SecretReference("ssh/password")));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var exception = await Assert.ThrowsAsync<OperationCanceledException>(
            async () => await connector.ConnectAsync(spec, cancellation.Token));

        Assert.AreEqual(cancellation.Token, exception.CancellationToken);
        Assert.AreEqual(0, secrets.ResolveCount);
    }

    [TestMethod]
    public async Task MissingPrivateKey_IsClassifiedAsPrivateKeyFailure()
    {
        var connector = new SshConnector(new CountingSecretProvider(), new HostKeyTrustService());
        var spec = new SshConnectionSpec(
            NetworkEndpoint.Create("127.0.0.1", 1),
            "user",
            new SshAuthentication.PrivateKey(
                Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.missing-key")));

        var exception = await Assert.ThrowsExactlyAsync<HostConnectionException>(
            async () => await connector.ConnectAsync(spec, CancellationToken.None));

        Assert.AreEqual(HostConnectionError.PrivateKey, exception.Error);
    }

    [TestMethod]
    public async Task HandshakeTimeout_IsClassifiedAsTimeout()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var acceptTask = listener.AcceptTcpClientAsync();
        var connector = new SshConnector(new CountingSecretProvider(), new HostKeyTrustService());
        var spec = new SshConnectionSpec(
            NetworkEndpoint.Create("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port),
            "user",
            new SshAuthentication.Password(new SecretReference("ssh/password")),
            connectTimeout: TimeSpan.FromMilliseconds(250));

        try
        {
            var exception = await Assert.ThrowsExactlyAsync<HostConnectionException>(
                async () => await connector.ConnectAsync(spec, CancellationToken.None));

            Assert.AreEqual(HostConnectionError.Timeout, exception.Error);
        }
        finally
        {
            listener.Stop();
            try
            {
                (await acceptTask).Dispose();
            }
            catch (ObjectDisposedException)
            {
            }
            catch (SocketException)
            {
            }
            catch (OperationCanceledException)
            {
            }
        }
    }

    [TestMethod]
    public async Task Dispose_ReleasesAllOwnedResourcesAndReturnsCleanupFailure()
    {
        var first = new TrackingDisposable(throwOnDispose: true);
        var second = new TrackingDisposable(throwOnDispose: false);
        var client = new SshClient(
            "127.0.0.1",
            1,
            "user",
            string.Concat("test-", "password"));
        var session = new SshSession(client, [first, second]);

        var exception = await Assert.ThrowsExactlyAsync<AggregateException>(
            async () => await session.DisposeAsync());

        Assert.IsTrue(first.Disposed);
        Assert.IsTrue(second.Disposed);
        Assert.IsTrue(exception.InnerExceptions.Count > 0);
    }

    [TestMethod]
    public async Task Dispose_ParallelCallersAwaitTheSameCleanup()
    {
        var cleanupStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanupRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resource = new BlockingDisposable(cleanupStarted, cleanupRelease.Task);
        var client = new SshClient(
            "127.0.0.1",
            1,
            "user",
            string.Concat("test-", "password"));
        var session = new SshSession(client, [resource]);

        var first = session.DisposeAsync().AsTask();
        var second = Task.CompletedTask;
        try
        {
            await cleanupStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            second = session.DisposeAsync().AsTask();
            Assert.IsFalse(first.IsCompleted);
            Assert.IsFalse(second.IsCompleted);
        }
        finally
        {
            cleanupRelease.TrySetResult();
        }

        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(resource.Disposed);
    }

    private sealed class CountingSecretProvider : ISecretProvider
    {
        public int ResolveCount { get; private set; }

        public ValueTask<SecretMaterial?> ResolveAsync(SecretReference reference, CancellationToken cancellationToken)
        {
            ResolveCount++;
            return ValueTask.FromResult<SecretMaterial?>(SecretMaterial.FromString("not-used"));
        }
    }

    private sealed class TrackingDisposable(bool throwOnDispose) : IDisposable
    {
        public bool Disposed { get; private set; }

        public void Dispose()
        {
            Disposed = true;
            if (throwOnDispose)
            {
                throw new InvalidOperationException("Dispose failed.");
            }
        }
    }

    private sealed class BlockingDisposable(
        TaskCompletionSource cleanupStarted,
        Task cleanupRelease) : IDisposable
    {
        public bool Disposed { get; private set; }

        public void Dispose()
        {
            cleanupStarted.TrySetResult();
            cleanupRelease.GetAwaiter().GetResult();
            Disposed = true;
        }
    }
}
