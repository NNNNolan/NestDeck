using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using NestDeck.Core.Connections;
using NestDeck.Core.Security;
using NestDeck.Security;
using NestDeck.Ssh;

namespace NestDeck.Ssh.Tests;

[TestClass]
public sealed class SshTerminalIntegrationTests
{
    private const int WindowExhaustingPayloadSize = 4 * 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    [TestMethod]
    [Timeout(30000)]
    public async Task TransportLeaseAndSessionParallelDisposeAreStable()
    {
        await using var fixture = await StartFixtureAsync();
        var connector = new SshConnector(
            new FixedSecretProvider(fixture.Startup.TestPassword),
            new HostKeyTrustService(),
            new TrustOnceApprover());
        var spec = new SshConnectionSpec(
            NetworkEndpoint.Create("127.0.0.1", fixture.Startup.Port),
            fixture.Startup.TestUsername,
            new SshAuthentication.Password(new SecretReference("ssh/integration-test")));

        var lease = await connector.ConnectTransportAsync(
            spec,
            progress: null,
            CancellationToken.None);
        StringAssert.StartsWith(lease.Fingerprint, "SHA256:");
        var firstLeaseDispose = lease.DisposeAsync().AsTask();
        var secondLeaseDispose = lease.DisposeAsync().AsTask();
        await Task.WhenAll(firstLeaseDispose, secondLeaseDispose)
            .WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(firstLeaseDispose.IsCompletedSuccessfully);
        Assert.IsTrue(secondLeaseDispose.IsCompletedSuccessfully);

        var session = await connector.ConnectAsync(spec, CancellationToken.None);
        var firstSessionDispose = session.DisposeAsync().AsTask();
        var secondSessionDispose = session.DisposeAsync().AsTask();
        await Task.WhenAll(firstSessionDispose, secondSessionDispose)
            .WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(firstSessionDispose.IsCompletedSuccessfully);
        Assert.IsTrue(secondSessionDispose.IsCompletedSuccessfully);
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task TrustStoreFailureIsReportedAsHostKeyVerificationUnavailable()
    {
        await using var fixture = await StartFixtureAsync();
        var connector = new SshConnector(
            new FixedSecretProvider(fixture.Startup.TestPassword),
            new HostKeyTrustService(),
            new TrustApprover());
        var spec = new SshConnectionSpec(
            NetworkEndpoint.Create("127.0.0.1", fixture.Startup.Port),
            fixture.Startup.TestUsername,
            new SshAuthentication.Password(new SecretReference("ssh/integration-test")));

        var exception = await Assert.ThrowsExactlyAsync<HostConnectionException>(
            async () => await connector.ConnectAsync(spec, CancellationToken.None));

        Assert.AreEqual(HostConnectionError.HostKeyVerificationUnavailable, exception.Error);
    }

    [TestMethod]
    [DataRow(true, true)]
    [DataRow(true, false)]
    [DataRow(false, false)]
    [Timeout(30000)]
    public async Task PrivateKeyAuthenticationOpensTerminalAndRunsFixedCommand(bool encrypted, bool stored)
    {
        var keyPath = Path.Combine(
            Path.GetTempPath(),
            $"remote-ssh-{Guid.NewGuid():N}.pem");
        var fixtureKeyPath = keyPath + ".fixture";
        var passphrase = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        try
        {
            using (var key = RSA.Create(2048))
            {
                var pem = key.ExportEncryptedPkcs8PrivateKeyPem(
                    passphrase,
                    new PbeParameters(
                        PbeEncryptionAlgorithm.Aes256Cbc,
                        HashAlgorithmName.SHA256,
                        iterationCount: 10000));
                await File.WriteAllTextAsync(keyPath, pem, Encoding.ASCII);
                await File.WriteAllTextAsync(
                    fixtureKeyPath,
                    key.ExportRSAPrivateKeyPem(),
                    Encoding.ASCII);
            }

            await using var fixture = await StartFixtureAsync(fixtureKeyPath);
            var connector = new SshConnector(
                new FixedSecretProvider(passphrase),
                new HostKeyTrustService(),
                new TrustOnceApprover());
            var prompts = 0;
            var authentication = new SshAuthentication.PrivateKey(
                encrypted ? keyPath : fixtureKeyPath,
                stored ? new SecretReference("ssh/integration-test-passphrase") : null)
            {
                RequestPassphrase = _ =>
                {
                    prompts++;
                    return ValueTask.FromResult(SecretMaterial.FromString(passphrase));
                }
            };
            var spec = new SshConnectionSpec(
                NetworkEndpoint.Create("127.0.0.1", fixture.Startup.Port),
                fixture.Startup.TestUsername,
                authentication);

            SshSession session;
            try
            {
                session = await connector.ConnectAsync(spec, CancellationToken.None);
            }
            catch (HostConnectionException exception)
            {
                var stats = await fixture.GetAuthenticationStatsAsync(CancellationToken.None);
                throw new AssertFailedException(
                    $"Private-key authentication failed. attempts={stats.PublicKeyAttemptCount}, " +
                    $"mismatches={stats.PublicKeyMismatchCount}, " +
                    $"signatureFailures={stats.PublicKeySignatureFailureCount}.",
                    exception);
            }

            await using (session)
            {
                Assert.AreEqual(encrypted && !stored ? 1 : 0, prompts);
                await using var terminal = session.OpenTerminal(new PtySize(80, 24));
                await ReadUntilAsync(terminal, "ready", CancellationToken.None);

                var command = await session.RunFixedAsync(
                    SshFixedAction.SystemIdentity,
                    CancellationToken.None);
                Assert.AreEqual(0, command.ExitStatus);
                StringAssert.Contains(command.StandardOutput, "Linux");

                await terminal.WriteAsync(
                    Encoding.UTF8.GetBytes("echo private-key-auth\n"),
                    CancellationToken.None);
                var output = await ReadUntilAsync(
                    terminal,
                    "private-key-auth",
                    CancellationToken.None);
                Assert.IsTrue(output.Contains("private-key-auth", StringComparison.Ordinal));
            }

            var authenticationStats =
                await fixture.GetAuthenticationStatsAsync(CancellationToken.None);
            Assert.AreEqual(1, authenticationStats.AcceptedPublicKeySignatureCount);
        }
        finally
        {
            File.Delete(keyPath);
            File.Delete(fixtureKeyPath);
        }
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task CancelledReadKeepsTerminalUsableAndClosedStreamDrains()
    {
        await using var fixture = await StartFixtureAsync();
        var connector = new SshConnector(
            new FixedSecretProvider(fixture.Startup.TestPassword),
            new HostKeyTrustService(),
            new TrustOnceApprover());
        var spec = new SshConnectionSpec(
            NetworkEndpoint.Create("127.0.0.1", fixture.Startup.Port),
            fixture.Startup.TestUsername,
            new SshAuthentication.Password(new SecretReference("ssh/integration-test")));

        await using var session = await connector.ConnectAsync(spec, CancellationToken.None);
        await using var terminal = session.OpenTerminal(new PtySize(80, 24));
        await ReadUntilAsync(terminal, "ready", CancellationToken.None);

        using var cancellation = new CancellationTokenSource();
        var read = terminal.ReadAsync(new byte[1024], cancellation.Token).AsTask();
        await Task.Delay(100);
        Assert.IsFalse(read.IsCompleted);
        cancellation.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
        {
            _ = await read;
        });
        Assert.IsTrue(session.IsConnected);

        await terminal.WriteAsync(
            Encoding.UTF8.GetBytes("echo after-cancel\n"),
            CancellationToken.None);
        var output = await ReadUntilAsync(terminal, "after-cancel", CancellationToken.None);
        Assert.IsTrue(output.Contains("after-cancel", StringComparison.Ordinal));

        await terminal.WriteAsync(
            Encoding.UTF8.GetBytes("exit\n"),
            CancellationToken.None);
        var finalOutput = await ReadUntilClosedAsync(terminal, CancellationToken.None);
        Assert.IsTrue(finalOutput.Contains("exit 0", StringComparison.Ordinal));

        var firstDispose = terminal.DisposeAsync().AsTask();
        var secondDispose = terminal.DisposeAsync().AsTask();
        await Task.WhenAll(firstDispose, secondDispose);
        Assert.IsTrue(firstDispose.IsCompletedSuccessfully);
        Assert.IsTrue(secondDispose.IsCompletedSuccessfully);
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task CancelledBeforeCommitDoesNotWriteAndPaneRemainsUsable()
    {
        await using var fixture = await StartFixtureAsync();
        var connector = new SshConnector(
            new FixedSecretProvider(fixture.Startup.TestPassword),
            new HostKeyTrustService(),
            new TrustOnceApprover());
        var spec = new SshConnectionSpec(
            NetworkEndpoint.Create("127.0.0.1", fixture.Startup.Port),
            fixture.Startup.TestUsername,
            new SshAuthentication.Password(new SecretReference("ssh/integration-test")));

        await using var session = await connector.ConnectAsync(spec, CancellationToken.None);
        await using var terminal = session.OpenTerminal(new PtySize(80, 24));
        await ReadUntilAsync(terminal, "ready", CancellationToken.None);

        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(
            async () => await terminal.WriteAsync(
                Encoding.UTF8.GetBytes("echo rejected-before-commit\n"),
                cancellation.Token));

        var initialState = await fixture.GetShellStateAsync(CancellationToken.None);
        Assert.AreEqual(1, initialState.ActiveCount);
        Assert.AreEqual(1, initialState.ReceivedBytes.Length);
        Assert.AreEqual(0, initialState.ReceivedBytes[0]);

        var payload = Encoding.UTF8.GetBytes("echo after-cancel\n");
        await terminal.WriteAsync(payload, CancellationToken.None);
        var output = await ReadUntilAsync(terminal, "after-cancel", CancellationToken.None);
        Assert.IsFalse(output.Contains("rejected-before-commit", StringComparison.Ordinal));
        var receivedBytes = await WaitForReceivedBytesAsync(
            fixture,
            payload.Length,
            CancellationToken.None);
        Assert.AreEqual(payload.Length, receivedBytes);
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task DisposeInterruptsWriteBlockedByRemoteWindow()
    {
        await using var fixture = await StartFixtureAsync();
        var connector = new SshConnector(
            new FixedSecretProvider(fixture.Startup.TestPassword),
            new HostKeyTrustService(),
            new TrustOnceApprover());
        var spec = new SshConnectionSpec(
            NetworkEndpoint.Create("127.0.0.1", fixture.Startup.Port),
            fixture.Startup.TestUsername,
            new SshAuthentication.Password(new SecretReference("ssh/integration-test")));

        await using var session = await connector.ConnectAsync(spec, CancellationToken.None);
        await using var terminal = session.OpenTerminal(new PtySize(80, 24));
        await ReadUntilAsync(terminal, "ready", CancellationToken.None);
        Assert.AreEqual(1, await fixture.PauseShellAsync(CancellationToken.None));

        var write = terminal
            .WriteAsync(CreateWindowExhaustingPayload(), CancellationToken.None)
            .AsTask();
        await WaitForWindowExhaustionAsync(fixture, write, CancellationToken.None);
        Assert.IsFalse(write.IsCompleted);

        await terminal.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsExactlyAsync<ObjectDisposedException>(
            async () => await write.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task CommittedWriteIgnoresCancellationWithoutBufferedReplay()
    {
        await using var fixture = await StartFixtureAsync();
        var connector = new SshConnector(
            new FixedSecretProvider(fixture.Startup.TestPassword),
            new HostKeyTrustService(),
            new TrustOnceApprover());
        var spec = new SshConnectionSpec(
            NetworkEndpoint.Create("127.0.0.1", fixture.Startup.Port),
            fixture.Startup.TestUsername,
            new SshAuthentication.Password(new SecretReference("ssh/integration-test")));

        await using var session = await connector.ConnectAsync(spec, CancellationToken.None);
        await using var terminal = session.OpenTerminal(new PtySize(80, 24));
        await ReadUntilAsync(terminal, "ready", CancellationToken.None);
        Assert.AreEqual(1, await fixture.PauseShellAsync(CancellationToken.None));

        var payload = CreateWindowExhaustingPayload();
        using var cancellation = new CancellationTokenSource();
        var write = terminal.WriteAsync(payload, cancellation.Token).AsTask();
        await WaitForWindowExhaustionAsync(fixture, write, CancellationToken.None);
        Assert.IsFalse(write.IsCompleted);

        cancellation.Cancel();
        Assert.IsFalse(write.IsCompleted);
        Assert.AreEqual(1, await fixture.ResumeShellAsync(CancellationToken.None));
        await write.WaitAsync(TimeSpan.FromSeconds(10));
        var committedBytes = await WaitForReceivedBytesAsync(
            fixture,
            payload.Length,
            CancellationToken.None);
        Assert.AreEqual(payload.Length, committedBytes);

        var afterCommit = Encoding.UTF8.GetBytes("echo after-commit\n");
        await terminal.WriteAsync(afterCommit, CancellationToken.None);
        var output = await ReadUntilAsync(terminal, "after-commit", CancellationToken.None);
        Assert.IsTrue(output.Contains("after-commit", StringComparison.Ordinal));
        var totalBytes = await WaitForReceivedBytesAsync(
            fixture,
            payload.Length + afterCommit.Length,
            CancellationToken.None);
        Assert.AreEqual(payload.Length + afterCommit.Length, totalBytes);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task BackpressuredWriteFailsAfterIdleTimeout()
    {
        await using var fixture = await StartFixtureAsync();
        var connector = new SshConnector(
            new FixedSecretProvider(fixture.Startup.TestPassword),
            new HostKeyTrustService(),
            new TrustOnceApprover());
        var spec = new SshConnectionSpec(
            NetworkEndpoint.Create("127.0.0.1", fixture.Startup.Port),
            fixture.Startup.TestUsername,
            new SshAuthentication.Password(new SecretReference("ssh/integration-test")));

        await using var session = await connector.ConnectAsync(spec, CancellationToken.None);
        await using var terminal = session.OpenTerminal(new PtySize(80, 24));
        await ReadUntilAsync(terminal, "ready", CancellationToken.None);
        Assert.AreEqual(1, await fixture.PauseShellAsync(CancellationToken.None));

        var write = terminal
            .WriteAsync(CreateWindowExhaustingPayload(), CancellationToken.None)
            .AsTask();
        await WaitForWindowExhaustionAsync(fixture, write, CancellationToken.None);

        var exception = await Assert.ThrowsExactlyAsync<HostConnectionException>(
            async () => await write.WaitAsync(TimeSpan.FromSeconds(45)));
        Assert.AreEqual(HostConnectionError.Timeout, exception.Error);

        var faulted = await Assert.ThrowsExactlyAsync<HostConnectionException>(
            async () => await terminal.WriteAsync(
                new byte[] { (byte)'x' },
                CancellationToken.None));
        Assert.AreEqual(HostConnectionError.Timeout, faulted.Error);
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task ResizeCompletesWhileWriteBlockedByRemoteWindow()
    {
        await using var fixture = await StartFixtureAsync();
        var connector = new SshConnector(
            new FixedSecretProvider(fixture.Startup.TestPassword),
            new HostKeyTrustService(),
            new TrustOnceApprover());
        var spec = new SshConnectionSpec(
            NetworkEndpoint.Create("127.0.0.1", fixture.Startup.Port),
            fixture.Startup.TestUsername,
            new SshAuthentication.Password(new SecretReference("ssh/integration-test")));

        await using var session = await connector.ConnectAsync(spec, CancellationToken.None);
        await using var terminal = session.OpenTerminal(new PtySize(80, 24));
        await ReadUntilAsync(terminal, "ready", CancellationToken.None);
        Assert.AreEqual(1, await fixture.PauseShellAsync(CancellationToken.None));

        var write = terminal
            .WriteAsync(CreateWindowExhaustingPayload(), CancellationToken.None)
            .AsTask();
        await WaitForWindowExhaustionAsync(fixture, write, CancellationToken.None);
        Assert.IsFalse(write.IsCompleted);

        var resize = Task.Run(() => terminal.Resize(new PtySize(132, 43)));
        await resize.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.AreEqual(1, await fixture.ResumeShellAsync(CancellationToken.None));
        await write.WaitAsync(TimeSpan.FromSeconds(10));
        var output = await ReadUntilAsync(terminal, "resize 132 43", CancellationToken.None);
        Assert.IsTrue(output.Contains("resize 132 43", StringComparison.Ordinal));
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task DisposingOneTerminalLeavesSiblingTerminalUsable()
    {
        await using var fixture = await StartFixtureAsync();
        var connector = new SshConnector(
            new FixedSecretProvider(fixture.Startup.TestPassword),
            new HostKeyTrustService(),
            new TrustOnceApprover());
        var spec = new SshConnectionSpec(
            NetworkEndpoint.Create("127.0.0.1", fixture.Startup.Port),
            fixture.Startup.TestUsername,
            new SshAuthentication.Password(new SecretReference("ssh/integration-test")));

        await using var session = await connector.ConnectAsync(spec, CancellationToken.None);
        await using var first = session.OpenTerminal(new PtySize(80, 24));
        await using var second = session.OpenTerminal(new PtySize(100, 40));
        var firstPtyId = await ReadReadyPtyIdAsync(first, CancellationToken.None);
        var secondPtyId = await ReadReadyPtyIdAsync(second, CancellationToken.None);
        Assert.AreEqual(1, await fixture.PauseShellAsync(firstPtyId, CancellationToken.None));

        var write = first
            .WriteAsync(CreateWindowExhaustingPayload(), CancellationToken.None)
            .AsTask();
        await WaitForWindowExhaustionAsync(
            fixture,
            write,
            CancellationToken.None,
            expectedActiveCount: 2,
            targetPtyId: firstPtyId);
        Assert.IsFalse(write.IsCompleted);

        await first.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsExactlyAsync<ObjectDisposedException>(
            async () => await write.WaitAsync(TimeSpan.FromSeconds(5)));

        Assert.IsTrue(session.IsConnected);
        await WaitForShellClosedAsync(
            fixture,
            firstPtyId,
            secondPtyId,
            CancellationToken.None);
        await second.WriteAsync(
            Encoding.UTF8.GetBytes("echo sibling-alive\n"),
            CancellationToken.None);
        var output = await ReadUntilAsync(second, "sibling-alive", CancellationToken.None);
        Assert.IsTrue(output.Contains("sibling-alive", StringComparison.Ordinal));
    }

    private static byte[] CreateWindowExhaustingPayload()
    {
        var payload = new byte[WindowExhaustingPayloadSize];
        Array.Fill(payload, (byte)'x');
        payload[^1] = (byte)'\n';
        return payload;
    }

    private static async Task WaitForWindowExhaustionAsync(
        TerminalFixture fixture,
        Task write,
        CancellationToken cancellationToken,
        int expectedActiveCount = 1,
        int? targetPtyId = null)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        while (true)
        {
            var state = await fixture.GetShellStateAsync(timeout.Token);
            if (write.IsCompleted)
            {
                throw new AssertFailedException(
                    "The write completed before the remote window was exhausted.");
            }

            if (state.ActiveCount != expectedActiveCount ||
                state.Windows.Length != expectedActiveCount ||
                state.PtyIds.Length != expectedActiveCount)
            {
                throw new AssertFailedException(
                    $"The SSH fixture expected {expectedActiveCount} active shells.");
            }

            if (targetPtyId is int ptyId)
            {
                var index = Array.IndexOf(state.PtyIds, ptyId);
                if (index < 0)
                {
                    throw new AssertFailedException(
                        $"The SSH fixture did not expose PTY {ptyId}.");
                }

                if (state.Windows[index] == 0)
                {
                    return;
                }
            }
            else if (state.Windows.Any(window => window == 0))
            {
                return;
            }

            await Task.Delay(25, timeout.Token);
        }
    }

    private static async Task WaitForShellClosedAsync(
        TerminalFixture fixture,
        int closedPtyId,
        int remainingPtyId,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        while (true)
        {
            var state = await fixture.GetShellStateAsync(timeout.Token);
            if (state.ActiveCount == 1 &&
                state.PtyIds.Length == 1 &&
                state.PtyIds[0] == remainingPtyId &&
                state.ClosedPtyIds.Contains(closedPtyId))
            {
                return;
            }

            if (state.PtyIds.Contains(closedPtyId))
            {
                await Task.Delay(25, timeout.Token);
                continue;
            }

            throw new AssertFailedException(
                $"The SSH fixture did not retain PTY {remainingPtyId}.");
        }
    }

    private static async Task<int> ReadReadyPtyIdAsync(
        SshTerminal terminal,
        CancellationToken cancellationToken)
    {
        const string prefix = "ready ";
        var output = await ReadUntilAsync(terminal, "\r\n", cancellationToken);
        var lineEnd = output.IndexOf("\r\n", StringComparison.Ordinal);
        if (lineEnd < prefix.Length ||
            !output.StartsWith(prefix, StringComparison.Ordinal) ||
            !int.TryParse(output.AsSpan(prefix.Length, lineEnd - prefix.Length), out var ptyId))
        {
            throw new AssertFailedException(
                "The SSH fixture did not publish a valid PTY identifier.");
        }

        return ptyId;
    }

    private static async Task<int> WaitForReceivedBytesAsync(
        TerminalFixture fixture,
        int expected,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        while (true)
        {
            var state = await fixture.GetShellStateAsync(timeout.Token);
            if (state.ReceivedBytes.Length == 1 &&
                state.ReceivedBytes[0] >= expected)
            {
                return state.ReceivedBytes[0];
            }

            await Task.Delay(25, timeout.Token);
        }
    }

    private static async Task<string> ReadUntilAsync(
        SshTerminal terminal,
        string expected,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var output = new StringBuilder();
        var buffer = new byte[1024];
        while (!output.ToString().Contains(expected, StringComparison.Ordinal))
        {
            var read = await terminal.ReadAsync(buffer, timeout.Token);
            if (read == 0)
            {
                throw new AssertFailedException(
                    "The SSH terminal closed before the expected output arrived.");
            }

            output.Append(Encoding.UTF8.GetString(buffer, 0, read));
        }

        return output.ToString();
    }

    private static async Task<string> ReadUntilClosedAsync(
        SshTerminal terminal,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var output = new StringBuilder();
        var buffer = new byte[1024];
        while (true)
        {
            var read = await terminal.ReadAsync(buffer, timeout.Token);
            if (read == 0)
            {
                return output.ToString();
            }

            output.Append(Encoding.UTF8.GetString(buffer, 0, read));
        }
    }

    private static async Task<TerminalFixture> StartFixtureAsync(
        string? clientKeyPath = null)
    {
        var modulePath = Environment.GetEnvironmentVariable("REMOTE_SSH2_MODULE");
        if (string.IsNullOrWhiteSpace(modulePath))
        {
            Assert.Inconclusive(
                "Set REMOTE_SSH2_MODULE to the absolute ssh2 module directory to run SSH integration tests.");
        }

        var repositoryRoot = FindRepositoryRoot();
        var startInfo = new ProcessStartInfo(
            Environment.GetEnvironmentVariable("REMOTE_NODE_EXECUTABLE") ?? "node")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = repositoryRoot,
        };
        startInfo.ArgumentList.Add(Path.Combine(
            repositoryRoot,
            "tests",
            "NestDeck.IntegrationTests",
            "Fixtures",
            "ssh-loopback.cjs"));
        startInfo.Environment["REMOTE_SSH2_MODULE"] = modulePath;
        if (clientKeyPath is not null)
        {
            startInfo.Environment["REMOTE_SSH_CLIENT_KEY"] = clientKeyPath;
        }

        var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("The SSH fixture process could not start.");
        try
        {
            var line = await process.StandardOutput
                .ReadLineAsync()
                .WaitAsync(TimeSpan.FromSeconds(10));
            if (string.IsNullOrWhiteSpace(line))
            {
                throw new InvalidOperationException(
                    "The SSH fixture did not publish startup data.");
            }

            var startup = JsonSerializer.Deserialize<FixtureStartup>(line, JsonOptions)
                ?? throw new InvalidOperationException("The SSH fixture startup data was invalid.");
            return new TerminalFixture(process, startup);
        }
        catch
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }

            process.Dispose();
            throw;
        }
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "NestDeck.slnx")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new InvalidOperationException("The repository root containing NestDeck.slnx was not found.");
    }

    private sealed record FixtureStartup(int Port, string TestUsername, string TestPassword);

    private sealed record FixtureShellState(
        int ActiveCount,
        int[] PtyIds,
        int[] ClosedPtyIds,
        int[] ReceivedBytes,
        int[] Windows);

    private sealed record FixtureAuthenticationStats(
        int PublicKeyAttemptCount,
        int PublicKeyMismatchCount,
        int PublicKeySignatureFailureCount,
        int AcceptedPublicKeySignatureCount);

    private sealed class TerminalFixture(
        Process process,
        FixtureStartup startup) : IAsyncDisposable
    {
        private readonly SemaphoreSlim _controlGate = new(1, 1);
        private readonly Task<string> _standardError = process.StandardError.ReadToEndAsync();

        public FixtureStartup Startup { get; } = startup;

        public Task<int> PauseShellAsync(CancellationToken cancellationToken) =>
            PauseShellAsyncCore(null, cancellationToken);

        public Task<int> PauseShellAsync(
            int ptyId,
            CancellationToken cancellationToken) =>
            PauseShellAsyncCore(ptyId, cancellationToken);

        private async Task<int> PauseShellAsyncCore(
            int? ptyId,
            CancellationToken cancellationToken)
        {
            var response = await SendControlAsync("pause-shell", cancellationToken, ptyId);
            if (response.GetProperty("type").GetString() != "shell-paused")
            {
                throw new InvalidOperationException("The SSH fixture did not pause the shell.");
            }

            return response.GetProperty("count").GetInt32();
        }

        public async Task<int> ResumeShellAsync(CancellationToken cancellationToken)
        {
            var response = await SendControlAsync("resume-shell", cancellationToken);
            if (response.GetProperty("type").GetString() != "shell-resumed")
            {
                throw new InvalidOperationException("The SSH fixture did not resume the shell.");
            }

            return response.GetProperty("count").GetInt32();
        }

        public async Task<FixtureShellState> GetShellStateAsync(
            CancellationToken cancellationToken)
        {
            var response = await SendControlAsync("shell-state", cancellationToken);
            var state = JsonSerializer.Deserialize<FixtureShellState>(
                response.GetRawText(),
                JsonOptions);
            return state
                ?? throw new InvalidOperationException("The SSH fixture returned an invalid shell state.");
        }

        public async Task<FixtureAuthenticationStats> GetAuthenticationStatsAsync(
            CancellationToken cancellationToken)
        {
            var response = await SendControlAsync("stats", cancellationToken);
            var stats = JsonSerializer.Deserialize<FixtureAuthenticationStats>(
                response.GetRawText(),
                JsonOptions);
            return stats
                ?? throw new InvalidOperationException(
                    "The SSH fixture returned invalid authentication statistics.");
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch (InvalidOperationException)
            {
            }

            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            await _standardError.WaitAsync(TimeSpan.FromSeconds(5));
            process.Dispose();
        }

        private async Task<JsonElement> SendControlAsync(
            string command,
            CancellationToken cancellationToken,
            int? ptyId = null)
        {
            await _controlGate.WaitAsync(cancellationToken);
            try
            {
                var serializedCommand = ptyId is int id
                    ? JsonSerializer.Serialize(new { command, ptyId = id })
                    : JsonSerializer.Serialize(new { command });
                await process.StandardInput
                    .WriteLineAsync(serializedCommand)
                    .WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
                await process.StandardInput.FlushAsync(cancellationToken);
                var line = await process.StandardOutput
                    .ReadLineAsync()
                    .WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
                if (string.IsNullOrWhiteSpace(line))
                {
                    throw new InvalidOperationException(
                        "The SSH fixture did not return a control response.");
                }

                using var document = JsonDocument.Parse(line);
                return document.RootElement.Clone();
            }
            finally
            {
                _controlGate.Release();
            }
        }
    }

    private sealed class FixedSecretProvider(string value) : ISecretProvider
    {
        public ValueTask<SecretMaterial?> ResolveAsync(
            SecretReference reference,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult<SecretMaterial?>(SecretMaterial.FromString(value));
        }
    }

    private sealed class TrustOnceApprover : IHostKeyApprover
    {
        public ValueTask<HostKeyDecision> ApproveAsync(
            HostKeyChallenge challenge,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(HostKeyDecision.TrustOnce);
        }
    }

    private sealed class TrustApprover : IHostKeyApprover
    {
        public ValueTask<HostKeyDecision> ApproveAsync(
            HostKeyChallenge challenge,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(HostKeyDecision.Trust);
        }
    }
}
