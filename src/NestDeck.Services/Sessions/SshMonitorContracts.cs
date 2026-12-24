namespace NestDeck.Services.Sessions;

/// <summary>
/// Describes whether one monitoring metric was obtained from a valid sample.
/// </summary>
public enum SshMonitorReadingState
{
    /// <summary>The value was parsed from a successful fixed command.</summary>
    Available,

    /// <summary>The command failed or its output could not be used.</summary>
    Unavailable,

    /// <summary>The remote account or command reported missing permission.</summary>
    PermissionDenied,

    /// <summary>The metric exceeded its command or sample time limit.</summary>
    TimedOut,

    /// <summary>The command succeeded but its output did not satisfy the metric format.</summary>
    Malformed,

    /// <summary>The active connection has no fixed-command monitoring capability.</summary>
    Unsupported,
}

/// <summary>
/// Carries one metric value or its explicit unavailable state.
/// </summary>
/// <typeparam name="T">The metric payload type.</typeparam>
/// <param name="Value">The metric value, or <see langword="null"/> when unavailable.</param>
/// <param name="State">The availability or failure category.</param>
public sealed record SshMonitorReading<T>(T? Value, SshMonitorReadingState State)
    where T : class;

/// <summary>Remote host uptime.</summary>
/// <param name="Duration">Elapsed time since boot.</param>
public sealed record SshUptimeMetrics(TimeSpan Duration);

/// <summary>Linux load averages.</summary>
public sealed record SshLoadMetrics(
    double OneMinute,
    double FiveMinutes,
    double FifteenMinutes);

/// <summary>
/// CPU topology and utilization. A null utilization means no prior counter
/// baseline or an invalid counter delta; it never means zero utilization.
/// </summary>
public sealed record SshCpuMetrics(
    int LogicalProcessorCount,
    double? UsagePercent);

/// <summary>Physical memory totals in bytes.</summary>
public sealed record SshMemoryMetrics(
    ulong TotalBytes,
    ulong AvailableBytes,
    ulong UsedBytes);

/// <summary>Swap totals in bytes.</summary>
public sealed record SshSwapMetrics(
    ulong TotalBytes,
    ulong FreeBytes,
    ulong UsedBytes);

/// <summary>One process row from the fixed ps sample.</summary>
public sealed record SshProcessMetrics(
    int ProcessId,
    string Name,
    double CpuPercent,
    ulong ResidentSetBytes);

/// <summary>
/// One non-loopback network interface. Per-second values are null until a
/// prior valid counter sample exists or when counters move backwards.
/// </summary>
public sealed record SshNetworkInterfaceMetrics(
    string Name,
    ulong ReceivedBytes,
    ulong TransmittedBytes,
    double? ReceivedBytesPerSecond,
    double? TransmittedBytesPerSecond);

/// <summary>One mounted filesystem from the fixed df sample.</summary>
public sealed record SshDiskMetrics(
    string FileSystem,
    string MountPoint,
    ulong TotalBytes,
    ulong UsedBytes,
    ulong AvailableBytes,
    double UsedPercent);

/// <summary>
/// One atomic monitoring sample bound to an SSH runtime and connection generation.
/// </summary>
public sealed record SshMonitorSample(
    Guid SessionId,
    long Generation,
    DateTimeOffset SampledAt,
    SshMonitorReading<SshUptimeMetrics> Uptime,
    SshMonitorReading<SshLoadMetrics> Load,
    SshMonitorReading<SshCpuMetrics> Cpu,
    SshMonitorReading<SshMemoryMetrics> Memory,
    SshMonitorReading<SshSwapMetrics> Swap,
    SshMonitorReading<IReadOnlyList<SshProcessMetrics>> Processes,
    SshMonitorReading<IReadOnlyList<SshNetworkInterfaceMetrics>> NetworkInterfaces,
    SshMonitorReading<IReadOnlyList<SshDiskMetrics>> Disks);
