using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.Core.Connections;
using NestDeck.Core.Hosts;
using NestDeck.Services.Sessions;
using NestDeck.Services.Tests.Fakes;
using NestDeck.Ssh;

namespace NestDeck.Services.Tests.Sessions;

[TestClass]
public sealed class SshSessionRuntimeMonitorTests
{
    [TestMethod]
    public async Task SampleMonitorAsync_UsesCurrentConnectionAndGenerationWithoutAnotherTerminal()
    {
        var channel = new FakeMonitorTerminalChannel();
        var connection = new FakeMonitorSshSessionConnection
        {
            OpenTerminal = (_, _) =>
                ValueTask.FromResult<ISshTerminalChannel>(channel),
            RunFixed = (action, _) =>
                ValueTask.FromResult(SuccessfulOutput(action)),
        };
        var connectionCount = 0;
        var factory = new FakeSshConnectionFactory
        {
            Connect = (_, _, _, _) =>
            {
                Interlocked.Increment(ref connectionCount);
                return ValueTask.FromResult<ISshSessionConnection>(connection);
            }
        };
        await using var runtime = new SshSessionRuntime(
            CreateHost(),
            factory,
            new FakeSshConnectionInteraction());
        _ = await runtime.StartAsync(new PtySize(100, 40), CancellationToken.None);

        Assert.IsTrue(runtime.CanSampleMonitor);
        var sample = await runtime.SampleMonitorAsync(CancellationToken.None);

        Assert.AreEqual(1, connectionCount);
        Assert.AreEqual(runtime.Id, sample.SessionId);
        Assert.AreEqual(1, sample.Generation);
        Assert.AreEqual(1, connection.OpenSizes.Count);
        Assert.IsFalse(channel.IsDisposed);
        Assert.AreEqual(SshMonitorReadingState.Available, sample.Uptime.State);
    }

    [TestMethod]
    public async Task SampleMonitorAsync_WithoutCapabilityReturnsUnsupportedWithoutStarting()
    {
        var channel = new FakeSshTerminalChannel();
        var connection = new FakeSshSessionConnection
        {
            OpenTerminal = (_, _) =>
                ValueTask.FromResult<ISshTerminalChannel>(channel)
        };
        await using var runtime = new SshSessionRuntime(
            CreateHost(),
            CreateFactory(connection),
            new FakeSshConnectionInteraction());
        _ = await runtime.StartAsync(new PtySize(100, 40), CancellationToken.None);

        Assert.IsFalse(runtime.CanSampleMonitor);
        var sample = await runtime.SampleMonitorAsync(CancellationToken.None);

        Assert.AreEqual(SshMonitorReadingState.Unsupported, sample.Uptime.State);
        Assert.AreEqual(SshMonitorReadingState.Unsupported, sample.Disks.State);
        Assert.IsFalse(channel.IsDisposed);
    }

    [TestMethod]
    public async Task ReconnectAsync_CancelsInFlightSampleAndBindsNextSampleToNewGeneration()
    {
        var firstEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var firstConnection = new FakeMonitorSshSessionConnection
        {
            OpenTerminal = (_, _) =>
                ValueTask.FromResult<ISshTerminalChannel>(
                    new FakeMonitorTerminalChannel()),
            RunFixed = async (_, cancellationToken) =>
            {
                firstEntered.TrySetResult();
                await Task.Delay(
                    Timeout.InfiniteTimeSpan,
                    cancellationToken).ConfigureAwait(false);
                throw new InvalidOperationException("The delay completed unexpectedly.");
            }
        };
        var secondConnection = new FakeMonitorSshSessionConnection
        {
            OpenTerminal = (_, _) =>
                ValueTask.FromResult<ISshTerminalChannel>(
                    new FakeMonitorTerminalChannel()),
            RunFixed = (action, _) =>
                ValueTask.FromResult(SuccessfulOutput(action)),
        };
        var connections = new Queue<FakeMonitorSshSessionConnection>(
            [firstConnection, secondConnection]);
        var factory = new FakeSshConnectionFactory
        {
            Connect = (_, _, _, _) =>
                ValueTask.FromResult<ISshSessionConnection>(connections.Dequeue())
        };
        await using var runtime = new SshSessionRuntime(
            CreateHost(),
            factory,
            new FakeSshConnectionInteraction());
        _ = await runtime.StartAsync(new PtySize(100, 40), CancellationToken.None);

        var firstSample = runtime.SampleMonitorAsync(CancellationToken.None);
        await firstEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        _ = await runtime.ReconnectAsync(CancellationToken.None);

        await Assert.ThrowsAsync<OperationCanceledException>(
            async () => await firstSample);
        Assert.AreEqual(2, runtime.Generation);
        Assert.IsTrue(runtime.CanSampleMonitor);

        var secondSample = await runtime.SampleMonitorAsync(CancellationToken.None);

        Assert.AreEqual(2, secondSample.Generation);
        Assert.AreEqual(runtime.Id, secondSample.SessionId);
        Assert.AreEqual(SshMonitorReadingState.Available, secondSample.Load.State);
    }

    [TestMethod]
    public async Task PaneDisconnect_CancelsMonitorSampleWithoutDisposingConnection()
    {
        var readRelease = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var readStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var channel = new FakeMonitorTerminalChannel
        {
            Read = async (_, _) =>
            {
                readStarted.TrySetResult();
                await readRelease.Task.ConfigureAwait(false);
                throw new HostConnectionException(
                    HostConnectionError.Network,
                    "The test transport disconnected.");
            }
        };
        var monitorEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var connection = new FakeMonitorSshSessionConnection
        {
            OpenTerminal = (_, _) =>
                ValueTask.FromResult<ISshTerminalChannel>(channel),
            RunFixed = async (_, cancellationToken) =>
            {
                monitorEntered.TrySetResult();
                await Task.Delay(
                    Timeout.InfiniteTimeSpan,
                    cancellationToken).ConfigureAwait(false);
                throw new InvalidOperationException("The delay completed unexpectedly.");
            }
        };
        await using var runtime = new SshSessionRuntime(
            CreateHost(),
            CreateFactory(connection),
            new FakeSshConnectionInteraction());
        var pane = (await runtime.StartAsync(
            new PtySize(100, 40),
            CancellationToken.None)).Single();
        var sampleTask = runtime.SampleMonitorAsync(CancellationToken.None);
        await monitorEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        connection.DisconnectTransport();
        var readTask = pane.ReadAsync(new byte[1], CancellationToken.None).AsTask();
        await readStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        readRelease.TrySetResult();

        await Assert.ThrowsExactlyAsync<HostConnectionException>(
            async () => await readTask);
        await Assert.ThrowsAsync<OperationCanceledException>(
            async () => await sampleTask);
        Assert.AreEqual(SshSessionState.Disconnected, runtime.State);
        Assert.IsFalse(connection.IsDisposed);
    }

    [TestMethod]
    public async Task SampleMonitorAsync_RejectsOverlappingSample()
    {
        var entered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var connection = new FakeMonitorSshSessionConnection
        {
            OpenTerminal = (_, _) =>
                ValueTask.FromResult<ISshTerminalChannel>(
                    new FakeMonitorTerminalChannel()),
            RunFixed = async (_, cancellationToken) =>
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                return SuccessfulOutput(SshFixedAction.Uptime);
            }
        };
        await using var runtime = new SshSessionRuntime(
            CreateHost(),
            CreateFactory(connection),
            new FakeSshConnectionInteraction());
        _ = await runtime.StartAsync(new PtySize(100, 40), CancellationToken.None);
        using var cancellation = new CancellationTokenSource();

        var first = runtime.SampleMonitorAsync(cancellation.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            async () => await runtime.SampleMonitorAsync(CancellationToken.None));

        cancellation.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await first);
        release.TrySetResult();
    }

    [TestMethod]
    public async Task SampleMonitorAsync_ConnectionLossCancelsAndMarksDisconnected()
    {
        var connection = new FakeMonitorSshSessionConnection
        {
            OpenTerminal = (_, _) =>
                ValueTask.FromResult<ISshTerminalChannel>(
                    new FakeMonitorTerminalChannel()),
            RunFixed = (_, _) => ValueTask.FromException<SshCommandResult>(
                new HostConnectionException(
                    HostConnectionError.Network,
                    "The test transport disconnected."))
        };
        await using var runtime = new SshSessionRuntime(
            CreateHost(),
            CreateFactory(connection),
            new FakeSshConnectionInteraction());
        _ = await runtime.StartAsync(new PtySize(100, 40), CancellationToken.None);

        var exception = await Assert.ThrowsExactlyAsync<OperationCanceledException>(
            async () => await runtime.SampleMonitorAsync(CancellationToken.None));

        Assert.IsTrue(exception.CancellationToken.IsCancellationRequested);
        Assert.AreEqual(SshSessionState.Disconnected, runtime.State);
        Assert.IsFalse(runtime.CanSampleMonitor);
    }

    private static FakeSshConnectionFactory CreateFactory(
        FakeMonitorSshSessionConnection connection)
    {
        return new FakeSshConnectionFactory
        {
            Connect = (_, _, _, _) =>
                ValueTask.FromResult<ISshSessionConnection>(connection)
        };
    }

    private static FakeSshConnectionFactory CreateFactory(
        FakeSshSessionConnection connection)
    {
        return new FakeSshConnectionFactory
        {
            Connect = (_, _, _, _) =>
                ValueTask.FromResult<ISshSessionConnection>(connection)
        };
    }

    private static HostProfile CreateHost()
    {
        return new HostProfile
        {
            Id = Guid.NewGuid(),
            Name = "Monitor test host",
            Address = "host.example.com",
            Port = 22,
            Username = "operator",
            Protocol = ConnectionProtocol.Ssh,
            Revision = 1
        };
    }

    private static SshCommandResult SuccessfulOutput(SshFixedAction action)
    {
        var output = action switch
        {
            SshFixedAction.Uptime => "1.00 2.00\n",
            SshFixedAction.LoadAverage => "0.10 0.20 0.30 1/10 100\n",
            SshFixedAction.CpuStatistics =>
                "cpu  1 0 1 8 0 0 0 0 0 0\ncpu0 1 0 1 8 0 0 0 0 0 0\n",
            SshFixedAction.MemoryInfo =>
                "MemTotal: 1024 kB\nMemAvailable: 512 kB\n" +
                "SwapTotal: 0 kB\nSwapFree: 0 kB\n",
            SshFixedAction.ProcessList => "      1 init 0.0 100\n",
            SshFixedAction.NetworkCounters =>
                "Inter-| Receive | Transmit\n" +
                " face |bytes packets errs drop fifo frame compressed multicast|bytes packets errs drop fifo colls carrier compressed\n" +
                "  eth0: 1 1 0 0 0 0 0 0 2 1 0 0 0 0 0 0\n",
            SshFixedAction.DiskUsage =>
                "Filesystem 1024-blocks Used Available Capacity Mounted on\n" +
                "/dev/sda 1000 400 600 40% /\n",
            _ => throw new ArgumentOutOfRangeException(nameof(action)),
        };
        return new SshCommandResult(0, output, string.Empty, null, false);
    }
}
