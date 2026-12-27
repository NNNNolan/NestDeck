using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.Core.Connections;
using NestDeck.Services.Sessions;
using NestDeck.Services.Tests.Fakes;
using NestDeck.Ssh;

namespace NestDeck.Services.Tests.Sessions;

[TestClass]
public sealed class SshMonitorSamplerTests
{
    [TestMethod]
    public async Task CombinedSampleUsesThreeRequestsAndPreservesProcessTieBreaks()
    {
        var calls = 0;
        var session = new FakeMonitorSshSessionConnection
        {
            CanReadProcSnapshot = true,
            RunFixed = (action, _) =>
            {
                calls++;
                return ValueTask.FromResult(Successful(action switch
                {
                    SshFixedAction.ProcSnapshot => string.Join('\u001e', "3.25 9.1\n", "0.1 0.2 0.3\n",
                        CpuOutput("100 0 50 800 50 0 0 0 0 0", "100 0 50 800 50 0 0 0 0 0"),
                        MemoryOutput(), NetworkOutput(1, 2, 3, 4)),
                    SshFixedAction.ProcessList => "8 low 1 200\n6 other 2 3\n4 name with spaces 2 3\n3 large 2 4\n1 high 5 1\n",
                    SshFixedAction.DiskUsage => DiskOutput(),
                    _ => throw new AssertFailedException(action.ToString())
                }));
            }
        };
        var sample = await new SshMonitorSampler().SampleAsync(Guid.NewGuid(), 1, session, CancellationToken.None);
        Assert.AreEqual(3, calls);
        Assert.AreEqual(3.25, sample.Uptime.Value!.Duration.TotalSeconds);
        Assert.AreEqual(0.1, sample.Load.Value!.OneMinute);
        Assert.AreEqual(1, sample.Cpu.Value!.LogicalProcessorCount);
        Assert.IsNotNull(sample.Memory.Value);
        Assert.IsNotNull(sample.NetworkInterfaces.Value);
        var processes = sample.Processes.Value!;
        CollectionAssert.AreEqual(new[] { 1, 3, 4, 6 }, processes.Select(p => p.ProcessId).ToArray());
        Assert.AreEqual("name with spaces", processes[2].Name);
    }

    [TestMethod]
    public async Task SampleAsync_ParsesLinuxMetricsAndComputesCounterDeltas()
    {
        var time = new ManualTimeProvider(
            new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero));
        var cpuOutputs = new Queue<string>(
        [
            CpuOutput(
                "100 0 50 800 50 0 0 0 0 0",
                "25 0 10 200 10 0 0 0 0 0",
                "25 0 15 200 10 0 0 0 0 0",
                "25 0 10 200 15 0 0 0 0 0",
                "25 0 15 200 15 0 0 0 0 0"),
            CpuOutput(
                "200 0 100 1600 100 0 0 0 0 0",
                "50 0 20 400 20 0 0 0 0 0",
                "50 0 30 400 20 0 0 0 0 0",
                "50 0 20 400 30 0 0 0 0 0",
                "50 0 30 400 30 0 0 0 0 0"),
        ]);
        var networkOutputs = new Queue<string>(
        [
            NetworkOutput(1000, 500, 2000, 100),
            NetworkOutput(7000, 2500, 3000, 300),
        ]);
        var session = new FakeMonitorSshSessionConnection
        {
            RunFixed = (action, _) => ValueTask.FromResult(
                Successful(action switch
                {
                    SshFixedAction.Uptime => "12345.67 45678.90\n",
                    SshFixedAction.LoadAverage => "0.42 0.53 0.48 2/120 4567\n",
                    SshFixedAction.CpuStatistics => cpuOutputs.Dequeue(),
                    SshFixedAction.MemoryInfo => MemoryOutput(),
                    SshFixedAction.ProcessList => ProcessOutput(),
                    SshFixedAction.NetworkCounters => networkOutputs.Dequeue(),
                    SshFixedAction.DiskUsage => DiskOutput(),
                    _ => throw new AssertFailedException(
                        $"Unexpected fixed action {action}."),
                }))
        };
        var sampler = new SshMonitorSampler(time);
        var sessionId = Guid.NewGuid();

        var first = await sampler.SampleAsync(
            sessionId,
            1,
            session,
            CancellationToken.None);

        Assert.AreEqual(sessionId, first.SessionId);
        Assert.AreEqual(1, first.Generation);
        Assert.AreEqual(
            new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero),
            first.SampledAt);
        Assert.AreEqual(TimeSpan.FromSeconds(12345.67), first.Uptime.Value!.Duration);
        Assert.AreEqual(0.42, first.Load.Value!.OneMinute);
        Assert.AreEqual(4, first.Cpu.Value!.LogicalProcessorCount);
        Assert.IsNull(first.Cpu.Value.UsagePercent);
        Assert.AreEqual((ulong)16_777_216, first.Memory.Value!.TotalBytes);
        Assert.AreEqual((ulong)8_388_608, first.Memory.Value.AvailableBytes);
        Assert.AreEqual((ulong)8_388_608, first.Memory.Value.UsedBytes);
        Assert.AreEqual((ulong)262_144, first.Swap.Value!.TotalBytes);
        Assert.AreEqual((ulong)131_072, first.Swap.Value.FreeBytes);
        CollectionAssert.AreEqual(
            new[] { 5, 4, 3, 2 },
            first.Processes.Value!.Select(static process => process.ProcessId).ToArray());
        CollectionAssert.AreEqual(
            new[] { "docker0", "eth0" },
            first.NetworkInterfaces.Value!.Select(static network => network.Name).ToArray());
        Assert.IsNull(first.NetworkInterfaces.Value[1].ReceivedBytesPerSecond);
        Assert.AreEqual(2, first.Disks.Value!.Count);

        time.Advance(TimeSpan.FromSeconds(2));
        var second = await sampler.SampleAsync(
            sessionId,
            1,
            session,
            CancellationToken.None);

        Assert.AreEqual(15d, second.Cpu.Value!.UsagePercent!.Value, 0.001);
        var eth0 = second.NetworkInterfaces.Value!.Single(
            static network => network.Name == "eth0");
        Assert.AreEqual(3000d, eth0.ReceivedBytesPerSecond!.Value, 0.001);
        Assert.AreEqual(1000d, eth0.TransmittedBytesPerSecond!.Value, 0.001);
        var docker0 = second.NetworkInterfaces.Value.Single(
            static network => network.Name == "docker0");
        Assert.AreEqual(500d, docker0.ReceivedBytesPerSecond!.Value, 0.001);
        Assert.AreEqual(100d, docker0.TransmittedBytesPerSecond!.Value, 0.001);
    }

    [TestMethod]
    public async Task SampleAsync_KeepsSuccessfulMetricsWhenOthersFail()
    {
        var session = new FakeMonitorSshSessionConnection
        {
            CanReadProcSnapshot = true,
            RunFixed = (action, _) => ValueTask.FromResult(
                action switch
                {
                    SshFixedAction.ProcSnapshot => new SshCommandResult(1, "", "permission denied", null, false),
                    SshFixedAction.Uptime => Successful("3.68 9.50\n"),
                    SshFixedAction.LoadAverage => Successful("0.00 0.00 0.00 3/228 324\n"),
                    SshFixedAction.CpuStatistics => Successful(
                        CpuOutput("1 0 1 8 0 0 0 0 0 0", "1 0 0 0 0 0 0 0 0 0")),
                    SshFixedAction.MemoryInfo => Successful(MemoryOutput()),
                    SshFixedAction.ProcessList => new SshCommandResult(
                        1,
                        string.Empty,
                        "permission denied",
                        null,
                        false),
                    SshFixedAction.NetworkCounters => Successful(NetworkOutput(0, 0, 0, 0)),
                    SshFixedAction.DiskUsage => Successful("not df output\n"),
                    _ => throw new AssertFailedException(
                        $"Unexpected fixed action {action}."),
                })
        };
        var sampler = new SshMonitorSampler();

        var sample = await sampler.SampleAsync(
            Guid.NewGuid(),
            3,
            session,
            CancellationToken.None);

        Assert.AreEqual(SshMonitorReadingState.Available, sample.Uptime.State);
        Assert.IsNotNull(sample.Uptime.Value);
        Assert.AreEqual(SshMonitorReadingState.PermissionDenied, sample.Processes.State);
        Assert.IsNull(sample.Processes.Value);
        Assert.AreEqual(SshMonitorReadingState.Malformed, sample.Disks.State);
        Assert.IsNull(sample.Disks.Value);
        Assert.AreEqual(SshMonitorReadingState.Available, sample.Memory.State);
    }

    [TestMethod]
    public async Task SampleAsync_TimesOutOneMetricWithoutDiscardingLaterMetrics()
    {
        var session = new FakeMonitorSshSessionConnection
        {
            RunFixed = async (action, cancellationToken) =>
            {
                if (action == SshFixedAction.Uptime)
                {
                    await Task.Delay(
                        TimeSpan.FromSeconds(5),
                        cancellationToken).ConfigureAwait(false);
                }

                return Successful(action switch
                {
                    SshFixedAction.LoadAverage => "0.10 0.20 0.30 1/10 100\n",
                    SshFixedAction.CpuStatistics => CpuOutput(
                        "1 0 1 8 0 0 0 0 0 0",
                        "1 0 0 0 0 0 0 0 0 0"),
                    SshFixedAction.MemoryInfo => MemoryOutput(),
                    SshFixedAction.ProcessList => ProcessOutput(),
                    SshFixedAction.NetworkCounters => NetworkOutput(0, 0, 0, 0),
                    SshFixedAction.DiskUsage => DiskOutput(),
                    _ => string.Empty,
                });
            }
        };
        var sampler = new SshMonitorSampler(
            TimeProvider.System,
            TimeSpan.FromMilliseconds(30),
            TimeSpan.FromSeconds(2));

        var sample = await sampler.SampleAsync(
            Guid.NewGuid(),
            1,
            session,
            CancellationToken.None);

        Assert.AreEqual(SshMonitorReadingState.TimedOut, sample.Uptime.State);
        Assert.IsNull(sample.Uptime.Value);
        Assert.AreEqual(SshMonitorReadingState.Available, sample.Load.State);
        Assert.IsNotNull(sample.Load.Value);
        Assert.AreEqual(SshMonitorReadingState.Available, sample.Cpu.State);
    }

    [TestMethod]
    public async Task SampleAsync_CallerCancellationPropagates()
    {
        var entered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var session = new FakeMonitorSshSessionConnection
        {
            RunFixed = async (_, cancellationToken) =>
            {
                entered.TrySetResult();
                await Task.Delay(
                    Timeout.InfiniteTimeSpan,
                    cancellationToken).ConfigureAwait(false);
                throw new InvalidOperationException("The delay completed unexpectedly.");
            }
        };
        var sampler = new SshMonitorSampler();
        using var cancellation = new CancellationTokenSource();

        var sampleTask = sampler.SampleAsync(
            Guid.NewGuid(),
            1,
            session,
            cancellation.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(
            async () => await sampleTask);
    }

    [TestMethod]
    public async Task SampleAsync_WithoutCapabilityReturnsUnsupportedValues()
    {
        var calls = 0;
        var session = new FakeMonitorSshSessionConnection
        {
            CanRunFixedCommands = false,
            RunFixed = (_, _) =>
            {
                Interlocked.Increment(ref calls);
                throw new AssertFailedException("No fixed command should run.");
            }
        };
        var sampler = new SshMonitorSampler();

        var sample = await sampler.SampleAsync(
            Guid.NewGuid(),
            1,
            session,
            CancellationToken.None);

        Assert.AreEqual(0, calls);
        Assert.AreEqual(SshMonitorReadingState.Unsupported, sample.Uptime.State);
        Assert.AreEqual(SshMonitorReadingState.Unsupported, sample.Disks.State);
        Assert.IsNull(sample.Cpu.Value);
    }

    [TestMethod]
    public async Task SampleAsync_ParsesMemoryAndSwapIndependently()
    {
        var memoryOutputs = new Queue<string>(
        [
            "MemTotal:       16384 kB\n" +
            "MemAvailable:    8192 kB\n",
            "MemTotal:       16384 kB\n" +
            "MemFree:         1024 kB\n" +
            "Buffers:         1024 kB\n" +
            "Cached:          2048 kB\n" +
            "SwapTotal:       4096 kB\n" +
            "SwapFree:        1024 kB\n",
            "SwapTotal:       4096 kB\n" +
            "SwapFree:        1024 kB\n",
        ]);
        var session = new FakeMonitorSshSessionConnection
        {
            RunFixed = (action, _) => ValueTask.FromResult(
                Successful(action switch
                {
                    SshFixedAction.Uptime => "12345.67 45678.90\n",
                    SshFixedAction.LoadAverage => "0.42 0.53 0.48 2/120 4567\n",
                    SshFixedAction.CpuStatistics => CpuOutput(
                        "1 0 1 8 0 0 0 0 0 0",
                        "1 0 0 0 0 0 0 0 0 0"),
                    SshFixedAction.MemoryInfo => memoryOutputs.Dequeue(),
                    SshFixedAction.ProcessList => ProcessOutput(),
                    SshFixedAction.NetworkCounters => NetworkOutput(0, 0, 0, 0),
                    SshFixedAction.DiskUsage => DiskOutput(),
                    _ => throw new AssertFailedException(
                        $"Unexpected fixed action {action}."),
                }))
        };
        var sampler = new SshMonitorSampler();

        var memoryOnly = await sampler.SampleAsync(
            Guid.NewGuid(),
            1,
            session,
            CancellationToken.None);

        Assert.AreEqual(SshMonitorReadingState.Available, memoryOnly.Memory.State);
        Assert.AreEqual((ulong)8_388_608, memoryOnly.Memory.Value!.AvailableBytes);
        Assert.AreEqual(SshMonitorReadingState.Malformed, memoryOnly.Swap.State);
        Assert.IsNull(memoryOnly.Swap.Value);

        var fallbackMemory = await sampler.SampleAsync(
            Guid.NewGuid(),
            1,
            session,
            CancellationToken.None);

        Assert.AreEqual(SshMonitorReadingState.Available, fallbackMemory.Memory.State);
        Assert.AreEqual((ulong)4_194_304, fallbackMemory.Memory.Value!.AvailableBytes);
        Assert.AreEqual((ulong)12_582_912, fallbackMemory.Memory.Value.UsedBytes);
        Assert.AreEqual(SshMonitorReadingState.Available, fallbackMemory.Swap.State);
        Assert.AreEqual((ulong)4_194_304, fallbackMemory.Swap.Value!.TotalBytes);

        var swapOnly = await sampler.SampleAsync(
            Guid.NewGuid(),
            1,
            session,
            CancellationToken.None);

        Assert.AreEqual(SshMonitorReadingState.Malformed, swapOnly.Memory.State);
        Assert.IsNull(swapOnly.Memory.Value);
        Assert.AreEqual(SshMonitorReadingState.Available, swapOnly.Swap.State);
        Assert.AreEqual((ulong)3_145_728, swapOnly.Swap.Value!.UsedBytes);
    }

    [TestMethod]
    public async Task SampleAsync_ConnectionLossPropagates()
    {
        var session = new FakeMonitorSshSessionConnection
        {
            RunFixed = (_, _) => ValueTask.FromException<SshCommandResult>(
                new HostConnectionException(
                    HostConnectionError.Network,
                    "The test transport disconnected."))
        };
        var sampler = new SshMonitorSampler();

        var exception = await Assert.ThrowsExactlyAsync<HostConnectionException>(
            async () => await sampler.SampleAsync(
                Guid.NewGuid(),
                1,
                session,
                CancellationToken.None));

        Assert.AreEqual(HostConnectionError.Network, exception.Error);
    }

    private static SshCommandResult Successful(string output) =>
        new(0, output, string.Empty, null, false);

    private static string CpuOutput(string aggregate, params string[] processors) =>
        "cpu  " + aggregate + "\n" +
        string.Concat(processors.Select(
            static (processor, index) => $"cpu{index} {processor}\n")) +
        "intr 1 2 3\nctxt 4\nbtime 5\nprocesses 6\n";

    private static string MemoryOutput() =>
        "MemTotal:       16384 kB\n" +
        "MemFree:         4096 kB\n" +
        "MemAvailable:    8192 kB\n" +
        "Buffers:            0 kB\n" +
        "Cached:             0 kB\n" +
        "SwapTotal:        256 kB\n" +
        "SwapFree:         128 kB\n";

    private static string ProcessOutput() =>
        "      1 first         1.0  1000\n" +
        "      2 second        2.0  2000\n" +
        "      3 third         3.0  3000\n" +
        "      4 fourth        4.0  4000\n" +
        "      5 fifth         5.0  5000\n";

    private static string NetworkOutput(
        ulong eth0Received,
        ulong eth0Transmitted,
        ulong docker0Received,
        ulong docker0Transmitted) =>
        "Inter-|   Receive                                                |  Transmit\n" +
        " face |bytes    packets errs drop fifo frame compressed multicast|bytes    packets errs drop fifo colls carrier compressed\n" +
        $"    lo:   999999       8    0    0    0     0          0         0   999999       8    0    0    0     0       0          0\n" +
        $"  eth0: {eth0Received,8}       3    0    0    0     0          0         0 {eth0Transmitted,8}       6    0    0    0     0       0          0\n" +
        $"docker0: {docker0Received,8}       3    0    0    0     0          0         0 {docker0Transmitted,8}       6    0    0    0     0       0          0\n";

    private static string DiskOutput() =>
        "Filesystem     1024-blocks      Used Available Capacity Mounted on\n" +
        "none               4067608         0   4067608       0% /usr/lib/modules/test\n" +
        "/dev/sdc        1055762868  26615400 975443996       3% /\n";

    private sealed class ManualTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        private long _timestamp;
        private DateTimeOffset _utcNow = utcNow;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public override long GetTimestamp() => Volatile.Read(ref _timestamp);

        public void Advance(TimeSpan duration)
        {
            Interlocked.Add(ref _timestamp, duration.Ticks);
            _utcNow += duration;
        }
    }
}
