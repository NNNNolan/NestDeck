using System.Globalization;

namespace Remote.UI.Models.Sessions;

public sealed class SshMonitorCombinedTrendPoint(
    DateTimeOffset sampledAt,
    double cpuPercent,
    double memoryPercent)
{
    public DateTimeOffset SampledAt { get; } = sampledAt;

    public string TimeLabel => SampledAt.ToLocalTime()
        .ToString("HH:mm:ss", CultureInfo.CurrentCulture);

    public double CpuPercent { get; } = cpuPercent;

    public double MemoryPercent { get; } = memoryPercent;
}

public sealed class SshMonitorNetworkTrendPoint(
    DateTimeOffset sampledAt,
    double receivedBytesPerSecond,
    double transmittedBytesPerSecond)
{
    public DateTimeOffset SampledAt { get; } = sampledAt;

    public string TimeLabel => SampledAt.ToLocalTime()
        .ToString("HH:mm:ss", CultureInfo.CurrentCulture);

    public double ReceivedBytesPerSecond { get; } = receivedBytesPerSecond;

    public double TransmittedBytesPerSecond { get; } = transmittedBytesPerSecond;
}

public sealed record SshMonitorProcessRow(
    string Name,
    string CpuLabel,
    string MemoryLabel);

public sealed record SshMonitorDiskRow(
    string MountPoint,
    string UsageLabel,
    double UsedPercent);
