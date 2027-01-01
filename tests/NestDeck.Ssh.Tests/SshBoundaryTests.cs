using System.Net;
using System.Net.Sockets;
using NestDeck.Core.Connections;
using NestDeck.Core.Security;
using NestDeck.Security;
using NestDeck.Ssh;
using NestDeck.Protocols.Ssh.Auth;
using NestDeck.Protocols.Ssh.Diagnostics;
using NestDeck.Protocols.Ssh.HostKeys;

namespace NestDeck.Ssh.Tests;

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
    public void PodmanCommandsUseOnlyFixedOperationsAndValidatedIds()
    {
        const SshContainerEngine podman = SshContainerEngine.Podman;
        var id = new string('a', 64);
        StringAssert.StartsWith(SshFixedCommands.GetText(SshFixedAction.ListContainers, podman),
            "LC_ALL=C podman ps --all --no-trunc --format ");
        StringAssert.StartsWith(SshFixedCommands.GetText(SshFixedAction.ListDockerImages, podman),
            "LC_ALL=C podman image ls --format ");
        StringAssert.StartsWith(SshFixedCommands.GetText(SshFixedAction.ListDockerVolumes, podman),
            "LC_ALL=C podman volume ls --format ");
        var inspect = SshFixedCommands.GetDockerText(SshDockerCommand.Inspect, id, podman);
        StringAssert.Contains(inspect, "{{json .ID}}");
        StringAssert.Contains(inspect, "{{with $mount.Name}}");
        Assert.IsFalse(inspect.Contains(".Source", StringComparison.Ordinal));
        var shell = SshFixedCommands.GetContainerShell(id, podman);
        StringAssert.StartsWith(
            shell,
            $"LC_ALL=C podman exec -i -t {id} /bin/sh -c '");
        StringAssert.Contains(shell, "exec /bin/bash --noprofile --rcfile /dev/fd/3 -i");
        StringAssert.Contains(shell, "remote-completion-ready");
        StringAssert.Contains(shell, "exec /bin/sh");
        Assert.ThrowsExactly<ArgumentException>(() => SshFixedCommands.GetContainerShell("--all", podman));
        foreach (var command in Enum.GetValues<SshDockerCommand>())
        {
            StringAssert.StartsWith(SshFixedCommands.GetDockerText(command, id, podman), "LC_ALL=C podman ");
            Assert.ThrowsExactly<ArgumentException>(() =>
                SshFixedCommands.GetDockerText(command, id + "\necho unexpected", podman));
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
    public async Task HostKeyPolicy_UnknownKeyWithoutApproverRejectsAndRecordsChallenge()
    {
        using var signer = InMemorySshSigner.GenerateEd25519();
        var endpoint = NetworkEndpoint.Create("host.example", 22);
        var trust = new HostKeyTrustService();
        await trust.PrepareAsync(endpoint, CancellationToken.None);
        var policy = new SshHostKeyPolicy(trust, endpoint, approver: null, progress: null);

        var verdict = await policy.EvaluateAsync(CreateHostKeyContext(endpoint, signer.PublicKey));

        Assert.AreEqual(SshHostKeyDecision.Reject, verdict.Decision);
        Assert.AreEqual(SshFailureReason.HostKeyRejected, verdict.Reason);
        Assert.IsNotNull(policy.RejectedChallenge);
        Assert.AreEqual(
            signer.PublicKey.Sha256Fingerprint,
            policy.RejectedChallenge.Sha256Fingerprint);
    }

    [TestMethod]
    public async Task HostKeyPolicy_UserRejectRecordsChallenge()
    {
        using var signer = InMemorySshSigner.GenerateEd25519();
        var endpoint = NetworkEndpoint.Create("host.example", 22);
        var trust = new HostKeyTrustService();
        await trust.PrepareAsync(endpoint, CancellationToken.None);
        var policy = new SshHostKeyPolicy(
            trust,
            endpoint,
            new FixedApprover(HostKeyDecision.Reject),
            progress: null);

        var verdict = await policy.EvaluateAsync(CreateHostKeyContext(endpoint, signer.PublicKey));

        Assert.IsFalse(verdict.IsAccepted);
        Assert.IsNotNull(policy.RejectedChallenge);
        StringAssert.Contains(policy.RejectionMessage, "rejected");
    }

    [TestMethod]
    public async Task HostKeyPolicy_TrustWithoutRepositoryReportsStorageFailure()
    {
        using var signer = InMemorySshSigner.GenerateEd25519();
        var endpoint = NetworkEndpoint.Create("host.example", 22);
        var trust = new HostKeyTrustService();
        await trust.PrepareAsync(endpoint, CancellationToken.None);
        var policy = new SshHostKeyPolicy(
            trust,
            endpoint,
            new FixedApprover(HostKeyDecision.Trust),
            progress: null);

        var exception = await Assert.ThrowsExactlyAsync<HostConnectionException>(
            async () => await policy.EvaluateAsync(CreateHostKeyContext(endpoint, signer.PublicKey)));

        Assert.AreEqual(HostConnectionError.HostKeyVerificationUnavailable, exception.Error);
    }

    [TestMethod]
    public async Task HostKeyPolicy_TrustOnceIsAcceptedOnSubsequentEvaluation()
    {
        using var signer = InMemorySshSigner.GenerateEd25519();
        var endpoint = NetworkEndpoint.Create("host.example", 22);
        var trust = new HostKeyTrustService();
        await trust.PrepareAsync(endpoint, CancellationToken.None);
        var context = CreateHostKeyContext(endpoint, signer.PublicKey);
        var firstPolicy = new SshHostKeyPolicy(
            trust,
            endpoint,
            new FixedApprover(HostKeyDecision.TrustOnce),
            progress: null);

        var first = await firstPolicy.EvaluateAsync(context);
        var second = await new SshHostKeyPolicy(trust, endpoint, approver: null, progress: null)
            .EvaluateAsync(context);

        Assert.IsTrue(first.IsAccepted);
        Assert.IsTrue(second.IsAccepted);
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

    private static SshHostKeyContext CreateHostKeyContext(
        NetworkEndpoint endpoint,
        SshPublicKey key) =>
        new()
        {
            Host = endpoint.Host,
            Port = endpoint.Port,
            Key = key,
            NegotiatedAlgorithm = key.KeyType,
        };

    private sealed class FixedApprover(HostKeyDecision decision) : IHostKeyApprover
    {
        public ValueTask<HostKeyDecision> ApproveAsync(
            HostKeyChallenge challenge,
            CancellationToken cancellationToken) =>
            ValueTask.FromResult(decision);
    }
}
