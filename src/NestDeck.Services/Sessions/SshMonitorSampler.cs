using System.Globalization;
using System.Text.RegularExpressions;
using NestDeck.Core.Connections;
using NestDeck.Ssh;

namespace NestDeck.Services.Sessions;

internal sealed class SshMonitorSampler
{
    private const int ProcessLimit = 4;
    private static readonly TimeSpan DefaultCommandTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan DefaultSampleTimeout = TimeSpan.FromSeconds(10);
    private static readonly Regex DiskLine = new(
        @"^\s*(\S+)\s+(\d+)\s+(\d+)\s+(\d+)\s+(\d+)%\s+(.+?)\s*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _commandTimeout;
    private readonly TimeSpan _sampleTimeout;
    private CpuCounters? _cpuBaseline;
    private NetworkBaseline? _networkBaseline;

    internal SshMonitorSampler(TimeProvider? timeProvider = null)
        : this(
            timeProvider ?? TimeProvider.System,
            DefaultCommandTimeout,
            DefaultSampleTimeout)
    {
    }

    internal SshMonitorSampler(
        TimeProvider timeProvider,
        TimeSpan commandTimeout,
        TimeSpan sampleTimeout)
    {
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        if (commandTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(commandTimeout));
        }

        if (sampleTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(sampleTimeout));
        }

        _commandTimeout = commandTimeout;
        _sampleTimeout = sampleTimeout;
    }

    internal async Task<SshMonitorSample> SampleAsync(
        Guid sessionId,
        long generation,
        ISshFixedCommandSession connection,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        if (!connection.CanRunFixedCommands)
        {
            return CreateUnsupportedSample(sessionId, generation);
        }

        using var sampleTimeout = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken);
        sampleTimeout.CancelAfter(_sampleTimeout);
        var sampleToken = sampleTimeout.Token;

        ValueTask<ProbeResult> Probe(SshFixedAction action) =>
            ProbeAsync(connection, action, sampleToken, cancellationToken);

        string[]? sections = null;
        if (connection.CanReadProcSnapshot)
        {
            var combined = await Probe(SshFixedAction.ProcSnapshot).ConfigureAwait(false);
            if (combined.Output?.Split('\u001e', 6) is { Length: 5 } fields)
            {
                sections = fields;
            }
            else
            {
                // Retry independently so a missing /proc file only affects its own metric.
                System.Diagnostics.Trace.TraceWarning("SSH monitor snapshot unavailable ({0}), probing individually.",
                    combined.Output is null ? combined.Failure : SshMonitorReadingState.Malformed);
            }
        }

        ValueTask<ProbeResult> ReadSection(int index, SshFixedAction action) => sections is null
            ? Probe(action)
            : ValueTask.FromResult(ProbeResult.Success(sections[index]));

        var uptime = ParseUptime(await ReadSection(0, SshFixedAction.Uptime).ConfigureAwait(false));
        var load = ParseLoad(await ReadSection(1, SshFixedAction.LoadAverage).ConfigureAwait(false));
        var cpu = ParseCpu(await ReadSection(2, SshFixedAction.CpuStatistics).ConfigureAwait(false));
        var (memory, swap) = ParseMemory(await ReadSection(3, SshFixedAction.MemoryInfo).ConfigureAwait(false));
        var processes = ParseProcesses(await Probe(SshFixedAction.ProcessList).ConfigureAwait(false));
        var network = ParseNetwork(await ReadSection(4, SshFixedAction.NetworkCounters).ConfigureAwait(false));
        var disks = ParseDisks(await Probe(SshFixedAction.DiskUsage).ConfigureAwait(false));

        cancellationToken.ThrowIfCancellationRequested();
        return new SshMonitorSample(
            sessionId,
            generation,
            _timeProvider.GetUtcNow(),
            uptime,
            load,
            cpu,
            memory,
            swap,
            processes,
            network,
            disks);
    }

    internal SshMonitorSample CreateUnsupportedSample(Guid sessionId, long generation)
    {
        var state = SshMonitorReadingState.Unsupported;
        return new SshMonitorSample(
            sessionId,
            generation,
            _timeProvider.GetUtcNow(),
            new SshMonitorReading<SshUptimeMetrics>(null, state),
            new SshMonitorReading<SshLoadMetrics>(null, state),
            new SshMonitorReading<SshCpuMetrics>(null, state),
            new SshMonitorReading<SshMemoryMetrics>(null, state),
            new SshMonitorReading<SshSwapMetrics>(null, state),
            new SshMonitorReading<IReadOnlyList<SshProcessMetrics>>(null, state),
            new SshMonitorReading<IReadOnlyList<SshNetworkInterfaceMetrics>>(null, state),
            new SshMonitorReading<IReadOnlyList<SshDiskMetrics>>(null, state));
    }

    private async ValueTask<ProbeResult> ProbeAsync(
        ISshFixedCommandSession connection,
        SshFixedAction action,
        CancellationToken sampleToken,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (sampleToken.IsCancellationRequested)
        {
            return ProbeResult.Failed(SshMonitorReadingState.TimedOut);
        }

        using var commandTimeout = CancellationTokenSource.CreateLinkedTokenSource(
            sampleToken);
        commandTimeout.CancelAfter(_commandTimeout);
        try
        {
            var result = await connection
                .RunFixedAsync(action, commandTimeout.Token)
                .ConfigureAwait(false);
            if (result.Truncated)
            {
                return ProbeResult.Failed(SshMonitorReadingState.Malformed);
            }

            if (result.ExitStatus is not 0 || result.ExitSignal is not null)
            {
                return ProbeResult.Failed(ClassifyFailure(result));
            }

            return ProbeResult.Success(result.StandardOutput);
        }
        catch (OperationCanceledException)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                throw;
            }

            return ProbeResult.Failed(SshMonitorReadingState.TimedOut);
        }
        catch (HostConnectionException exception)
            when (exception.Error == HostConnectionError.Timeout)
        {
            return ProbeResult.Failed(SshMonitorReadingState.TimedOut);
        }
        catch (HostConnectionException exception)
            when (exception.Error is HostConnectionError.Disconnected or
                HostConnectionError.Network)
        {
            throw;
        }
        catch (NotSupportedException)
        {
            return ProbeResult.Failed(SshMonitorReadingState.Unsupported);
        }
        catch (HostConnectionException)
        {
            return ProbeResult.Failed(SshMonitorReadingState.Unavailable);
        }
        catch (ObjectDisposedException)
        {
            return ProbeResult.Failed(SshMonitorReadingState.Unavailable);
        }
    }

    private static SshMonitorReadingState ClassifyFailure(SshCommandResult result)
    {
        return result.StandardError.Contains(
                   "permission denied",
                   StringComparison.OrdinalIgnoreCase) ||
               result.StandardError.Contains(
                   "operation not permitted",
                   StringComparison.OrdinalIgnoreCase)
            ? SshMonitorReadingState.PermissionDenied
            : SshMonitorReadingState.Unavailable;
    }

    private static SshMonitorReading<SshUptimeMetrics> ParseUptime(ProbeResult probe)
    {
        if (probe.Output is not { } result)
        {
            return new SshMonitorReading<SshUptimeMetrics>(null, probe.Failure);
        }

        var fields = SplitFields(result);
        if (fields.Length == 0 ||
            !double.TryParse(
                fields[0],
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out var seconds) ||
            !double.IsFinite(seconds) ||
            seconds < 0)
        {
            return new SshMonitorReading<SshUptimeMetrics>(
                null,
                SshMonitorReadingState.Malformed);
        }

        try
        {
            return new SshMonitorReading<SshUptimeMetrics>(
                new SshUptimeMetrics(TimeSpan.FromSeconds(seconds)),
                SshMonitorReadingState.Available);
        }
        catch (OverflowException)
        {
            return new SshMonitorReading<SshUptimeMetrics>(
                null,
                SshMonitorReadingState.Malformed);
        }
    }

    private static SshMonitorReading<SshLoadMetrics> ParseLoad(ProbeResult probe)
    {
        if (probe.Output is not { } result)
        {
            return new SshMonitorReading<SshLoadMetrics>(null, probe.Failure);
        }

        var fields = SplitFields(result);
        if (fields.Length < 3 ||
            !TryParseNonNegative(fields[0], out var oneMinute) ||
            !TryParseNonNegative(fields[1], out var fiveMinutes) ||
            !TryParseNonNegative(fields[2], out var fifteenMinutes))
        {
            return new SshMonitorReading<SshLoadMetrics>(
                null,
                SshMonitorReadingState.Malformed);
        }

        return new SshMonitorReading<SshLoadMetrics>(
            new SshLoadMetrics(oneMinute, fiveMinutes, fifteenMinutes),
            SshMonitorReadingState.Available);
    }

    private SshMonitorReading<SshCpuMetrics> ParseCpu(ProbeResult probe)
    {
        if (probe.Output is not { } result)
        {
            return new SshMonitorReading<SshCpuMetrics>(null, probe.Failure);
        }

        if (!TryParseCpu(
                result,
                out var counters,
                out var logicalProcessorCount))
        {
            return new SshMonitorReading<SshCpuMetrics>(
                null,
                SshMonitorReadingState.Malformed);
        }

        double? usagePercent = null;
        if (_cpuBaseline is { } baseline &&
            counters.Total >= baseline.Total &&
            counters.Idle >= baseline.Idle)
        {
            var totalDelta = counters.Total - baseline.Total;
            var idleDelta = counters.Idle - baseline.Idle;
            if (totalDelta > 0 && idleDelta <= totalDelta)
            {
                usagePercent = Math.Clamp(
                    (totalDelta - idleDelta) * 100d / totalDelta,
                    0d,
                    100d);
            }
        }

        _cpuBaseline = counters;
        return new SshMonitorReading<SshCpuMetrics>(
            new SshCpuMetrics(logicalProcessorCount, usagePercent),
            SshMonitorReadingState.Available);
    }

    private static (
        SshMonitorReading<SshMemoryMetrics> Memory,
        SshMonitorReading<SshSwapMetrics> Swap) ParseMemory(ProbeResult probe)
    {
        if (probe.Output is not { } result)
        {
            return (
                new SshMonitorReading<SshMemoryMetrics>(null, probe.Failure),
                new SshMonitorReading<SshSwapMetrics>(null, probe.Failure));
        }

        var values = ReadMemoryValues(result);
        return (
            ParseMemoryMetrics(values),
            ParseSwapMetrics(values));
    }

    private static SshMonitorReading<SshMemoryMetrics> ParseMemoryMetrics(
        IReadOnlyDictionary<string, ulong> values)
    {
        if (!values.TryGetValue("MemTotal", out var totalKilobytes) ||
            totalKilobytes == 0)
        {
            return MalformedMemory();
        }

        if (!values.TryGetValue("MemAvailable", out var availableKilobytes))
        {
            if (!TryCalculateAvailableMemory(values, out availableKilobytes))
            {
                return MalformedMemory();
            }

            availableKilobytes = Math.Min(availableKilobytes, totalKilobytes);
        }

        if (availableKilobytes > totalKilobytes ||
            !TryConvertKilobytes(totalKilobytes, out var totalBytes) ||
            !TryConvertKilobytes(availableKilobytes, out var availableBytes))
        {
            return MalformedMemory();
        }

        return new SshMonitorReading<SshMemoryMetrics>(
            new SshMemoryMetrics(
                totalBytes,
                availableBytes,
                totalBytes - availableBytes),
            SshMonitorReadingState.Available);
    }

    private static SshMonitorReading<SshSwapMetrics> ParseSwapMetrics(
        IReadOnlyDictionary<string, ulong> values)
    {
        if (!values.TryGetValue("SwapTotal", out var totalKilobytes) ||
            !values.TryGetValue("SwapFree", out var freeKilobytes) ||
            freeKilobytes > totalKilobytes ||
            !TryConvertKilobytes(totalKilobytes, out var totalBytes) ||
            !TryConvertKilobytes(freeKilobytes, out var freeBytes))
        {
            return new SshMonitorReading<SshSwapMetrics>(
                null,
                SshMonitorReadingState.Malformed);
        }

        return new SshMonitorReading<SshSwapMetrics>(
            new SshSwapMetrics(totalBytes, freeBytes, totalBytes - freeBytes),
            SshMonitorReadingState.Available);
    }

    private static SshMonitorReading<SshMemoryMetrics> MalformedMemory() =>
        new(null, SshMonitorReadingState.Malformed);

    private static bool TryCalculateAvailableMemory(
        IReadOnlyDictionary<string, ulong> values,
        out ulong availableKilobytes)
    {
        availableKilobytes = 0;
        if (!values.TryGetValue("MemFree", out var free) ||
            !values.TryGetValue("Buffers", out var buffers) ||
            !values.TryGetValue("Cached", out var cached))
        {
            return false;
        }

        try
        {
            availableKilobytes = checked(free + buffers + cached);
            return true;
        }
        catch (OverflowException)
        {
            return false;
        }
    }

    private static bool TryConvertKilobytes(ulong kilobytes, out ulong bytes)
    {
        try
        {
            bytes = checked(kilobytes * 1024);
            return true;
        }
        catch (OverflowException)
        {
            bytes = 0;
            return false;
        }
    }

    private static SshMonitorReading<IReadOnlyList<SshProcessMetrics>> ParseProcesses(
        ProbeResult probe)
    {
        if (probe.Output is not { } result)
        {
            return new SshMonitorReading<IReadOnlyList<SshProcessMetrics>>(
                null,
                probe.Failure);
        }

        var output = result.AsSpan();
        Span<ProcessCandidate> top = stackalloc ProcessCandidate[ProcessLimit];
        var count = 0;
        foreach (var raw in output.EnumerateLines())
        {
            var line = raw.Trim();
            if (line.IsEmpty)
            {
                continue;
            }

            // Process names may contain spaces. Read PID from the left and CPU/RSS from the right.
            var rss = TakeLastField(ref line);
            var cpu = TakeLastField(ref line);
            var separator = 0;
            while (separator < line.Length && !char.IsWhiteSpace(line[separator]))
            {
                separator++;
            }

            var name = line[separator..].TrimStart();
            if (name.IsEmpty || !int.TryParse(line[..separator], NumberStyles.None, CultureInfo.InvariantCulture, out var id) ||
                id <= 0 || cpu.IsEmpty || !char.IsAsciiDigit(cpu[0]) || !char.IsAsciiDigit(cpu[^1]) ||
                !double.TryParse(cpu, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var percent) ||
                !double.IsFinite(percent) || !ulong.TryParse(rss, NumberStyles.None, CultureInfo.InvariantCulture, out var kb) ||
                kb > ulong.MaxValue / 1024)
            {
                return new(null, SshMonitorReadingState.Malformed);
            }

            output.Overlaps(name, out var offset);
            var candidate = new ProcessCandidate(id, percent, kb * 1024, offset, name.Length);
            var index = 0;
            while (index < count && !candidate.RanksBefore(top[index]))
            {
                index++;
            }
            if (index == ProcessLimit)
            {
                continue;
            }

            count = Math.Min(count + 1, ProcessLimit);
            for (var i = count - 1; i > index; i--)
            {
                top[i] = top[i - 1];
            }
            top[index] = candidate;
        }

        if (count == 0)
        {
            return new(null, SshMonitorReadingState.Malformed);
        }

        var processes = new SshProcessMetrics[count];
        for (var i = 0; i < count; i++)
        {
            var process = top[i];
            processes[i] = new SshProcessMetrics(process.Id, output.Slice(process.Offset, process.Length).ToString(),
                process.Cpu, process.Bytes);
        }
        return new(processes, SshMonitorReadingState.Available);
    }

    private static ReadOnlySpan<char> TakeLastField(ref ReadOnlySpan<char> line)
    {
        var start = line.Length;
        while (start > 0 && !char.IsWhiteSpace(line[start - 1]))
        {
            start--;
        }

        var field = line[start..];
        line = line[..start].TrimEnd();
        return field;
    }

    private readonly record struct ProcessCandidate(int Id, double Cpu, ulong Bytes, int Offset, int Length)
    {
        public bool RanksBefore(ProcessCandidate other) =>
            Cpu != other.Cpu ? Cpu > other.Cpu : Bytes != other.Bytes ? Bytes > other.Bytes : Id < other.Id;
    }

    private SshMonitorReading<IReadOnlyList<SshNetworkInterfaceMetrics>> ParseNetwork(
        ProbeResult probe)
    {
        if (probe.Output is not { } result)
        {
            return new SshMonitorReading<IReadOnlyList<SshNetworkInterfaceMetrics>>(
                null,
                probe.Failure);
        }

        if (!TryParseNetworkCounters(
                result,
                out var currentCounters))
        {
            return new SshMonitorReading<IReadOnlyList<SshNetworkInterfaceMetrics>>(
                null,
                SshMonitorReadingState.Malformed);
        }

        var timestamp = _timeProvider.GetTimestamp();
        var elapsedSeconds = _networkBaseline is null
            ? 0d
            : _timeProvider
                .GetElapsedTime(_networkBaseline.Value.Timestamp, timestamp)
                .TotalSeconds;
        var interfaces = currentCounters
            .OrderBy(static pair => pair.Key, StringComparer.Ordinal)
            .Select(pair =>
            {
                double? receivedPerSecond = null;
                double? transmittedPerSecond = null;
                if (_networkBaseline is { } baseline &&
                    elapsedSeconds > 0 &&
                    baseline.Counters.TryGetValue(pair.Key, out var previous) &&
                    pair.Value.Received >= previous.Received &&
                    pair.Value.Transmitted >= previous.Transmitted)
                {
                    receivedPerSecond =
                        (pair.Value.Received - previous.Received) / elapsedSeconds;
                    transmittedPerSecond =
                        (pair.Value.Transmitted - previous.Transmitted) / elapsedSeconds;
                }

                return new SshNetworkInterfaceMetrics(
                    pair.Key,
                    pair.Value.Received,
                    pair.Value.Transmitted,
                    receivedPerSecond,
                    transmittedPerSecond);
            })
            .ToArray();
        _networkBaseline = new NetworkBaseline(timestamp, currentCounters);
        return new SshMonitorReading<IReadOnlyList<SshNetworkInterfaceMetrics>>(
            interfaces,
            SshMonitorReadingState.Available);
    }

    private static SshMonitorReading<IReadOnlyList<SshDiskMetrics>> ParseDisks(
        ProbeResult probe)
    {
        if (probe.Output is not { } result)
        {
            return new SshMonitorReading<IReadOnlyList<SshDiskMetrics>>(
                null,
                probe.Failure);
        }

        var disks = new List<SshDiskMetrics>();
        using var reader = new StringReader(result);
        while (reader.ReadLine() is { } line)
        {
            if (string.IsNullOrWhiteSpace(line) ||
                line.StartsWith("Filesystem", StringComparison.Ordinal))
            {
                continue;
            }

            var match = DiskLine.Match(line);
            if (!match.Success ||
                !ulong.TryParse(
                    match.Groups[2].Value,
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out var totalKilobytes) ||
                !ulong.TryParse(
                    match.Groups[3].Value,
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out var usedKilobytes) ||
                !ulong.TryParse(
                    match.Groups[4].Value,
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out var availableKilobytes) ||
                !double.TryParse(
                    match.Groups[5].Value,
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out var usedPercent) ||
                usedPercent is < 0 or > 100)
            {
                return new SshMonitorReading<IReadOnlyList<SshDiskMetrics>>(
                    null,
                    SshMonitorReadingState.Malformed);
            }

            try
            {
                disks.Add(new SshDiskMetrics(
                    match.Groups[1].Value,
                    match.Groups[6].Value,
                    checked(totalKilobytes * 1024),
                    checked(usedKilobytes * 1024),
                    checked(availableKilobytes * 1024),
                    usedPercent));
            }
            catch (OverflowException)
            {
                return new SshMonitorReading<IReadOnlyList<SshDiskMetrics>>(
                    null,
                    SshMonitorReadingState.Malformed);
            }
        }

        if (disks.Count == 0)
        {
            return new SshMonitorReading<IReadOnlyList<SshDiskMetrics>>(
                null,
                SshMonitorReadingState.Malformed);
        }

        return new SshMonitorReading<IReadOnlyList<SshDiskMetrics>>(
            disks,
            SshMonitorReadingState.Available);
    }

    private static bool TryParseCpu(
        string output,
        out CpuCounters counters,
        out int logicalProcessorCount)
    {
        counters = default;
        logicalProcessorCount = 0;
        var aggregateFound = false;
        using var reader = new StringReader(output);
        while (reader.ReadLine() is { } line)
        {
            if (line.StartsWith("cpu ", StringComparison.Ordinal))
            {
                if (aggregateFound ||
                    !TryParseCpuCounters(line[4..], out counters))
                {
                    return false;
                }

                aggregateFound = true;
            }
            else if (line.StartsWith("cpu", StringComparison.Ordinal) &&
                     line.Length > 3 &&
                     char.IsAsciiDigit(line[3]))
            {
                logicalProcessorCount++;
            }
        }

        return aggregateFound && logicalProcessorCount > 0;
    }

    private static bool TryParseCpuCounters(string text, out CpuCounters counters)
    {
        counters = default;
        var fields = SplitFields(text);
        if (fields.Length < 4)
        {
            return false;
        }

        var ticks = new ulong[Math.Min(fields.Length, 8)];
        for (var index = 0; index < ticks.Length; index++)
        {
            if (!ulong.TryParse(
                    fields[index],
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out ticks[index]))
            {
                return false;
            }
        }

        try
        {
            var total = ticks.Aggregate(0UL, static (sum, value) =>
                checked(sum + value));
            var idle = checked(ticks[3] + (ticks.Length > 4 ? ticks[4] : 0));
            counters = new CpuCounters(total, idle);
            return true;
        }
        catch (OverflowException)
        {
            return false;
        }
    }

    private static Dictionary<string, ulong> ReadMemoryValues(string output)
    {
        var values = new Dictionary<string, ulong>(StringComparer.Ordinal);
        using var reader = new StringReader(output);
        while (reader.ReadLine() is { } line)
        {
            var separator = line.IndexOf(':');
            if (separator <= 0)
            {
                continue;
            }

            var fields = SplitFields(line[(separator + 1)..]);
            if (fields.Length == 0 ||
                !ulong.TryParse(
                    fields[0],
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out var kilobytes))
            {
                continue;
            }

            values[line[..separator].Trim()] = kilobytes;
        }

        return values;
    }

    private static bool TryParseNetworkCounters(
        string output,
        out IReadOnlyDictionary<string, NetworkCounters> counters)
    {
        var parsed = new Dictionary<string, NetworkCounters>(StringComparer.Ordinal);
        using var reader = new StringReader(output);
        while (reader.ReadLine() is { } line)
        {
            var separator = line.IndexOf(':');
            if (separator <= 0)
            {
                continue;
            }

            var name = line[..separator].Trim();
            if (name.Length == 0 || name == "lo")
            {
                continue;
            }

            var fields = SplitFields(line[(separator + 1)..]);
            if (fields.Length < 16 ||
                !ulong.TryParse(
                    fields[0],
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out var received) ||
                !ulong.TryParse(
                    fields[8],
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out var transmitted))
            {
                counters = new Dictionary<string, NetworkCounters>();
                return false;
            }

            parsed[name] = new NetworkCounters(received, transmitted);
        }

        counters = parsed;
        return parsed.Count > 0;
    }

    private static bool TryParseNonNegative(string text, out double value)
    {
        return double.TryParse(
                   text,
                   NumberStyles.Float,
                   CultureInfo.InvariantCulture,
                   out value) &&
               double.IsFinite(value) &&
               value >= 0;
    }

    private static string[] SplitFields(string text) =>
        text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

    private readonly record struct CpuCounters(ulong Total, ulong Idle);

    private readonly record struct NetworkCounters(ulong Received, ulong Transmitted);

    private readonly record struct NetworkBaseline(
        long Timestamp,
        IReadOnlyDictionary<string, NetworkCounters> Counters);

    private readonly record struct ProbeResult(
        string? Output,
        SshMonitorReadingState Failure)
    {
        public static ProbeResult Success(string result) =>
            new(result, SshMonitorReadingState.Available);

        public static ProbeResult Failed(SshMonitorReadingState failure) =>
            new(null, failure);
    }
}
