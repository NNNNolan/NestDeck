using System.Globalization;
using NestDeck.Ssh;

namespace NestDeck.Services.Sessions;

public enum DockerOverviewKind
{
    Usage,
    Images,
    Volumes,
    Networks,
}

public sealed record DockerResource(string Name, string Detail, string Value);

public sealed record DockerUsage(double CpuPercent, double MemoryMiB, double LimitMiB);

public sealed record SshDockerOverview(SshDockerListStatus Status, IReadOnlyList<DockerResource> Resources)
{
    public IReadOnlyDictionary<string, DockerUsage> Usage { get; private init; } = new Dictionary<string, DockerUsage>();

    internal static SshDockerOverview Parse(DockerOverviewKind kind, SshCommandResult result)
    {
        if (result.Truncated)
        {
            return new(SshDockerListStatus.MalformedOutput, []);
        }

        if (result.ExitStatus != 0 || result.ExitSignal is not null)
        {
            return new(SshDockerListParser.Parse(result, out _), []);
        }

        var usage = new Dictionary<string, DockerUsage>(StringComparer.Ordinal);
        var rows = new List<DockerResource>();
        using var reader = new StringReader(result.StandardOutput);
        while (reader.ReadLine() is { } line)
        {
            if (line.Length > 1024 || line.Any(char.IsControl) ||
                line.Split('|') is not [var name, var detail, var value] || string.IsNullOrWhiteSpace(name))
            {
                return new(SshDockerListStatus.MalformedOutput, []);
            }

            if (kind != DockerOverviewKind.Usage)
            {
                rows.Add(new DockerResource(name, detail, value));
                continue;
            }

            if (name.Length != 64 || !name.All(char.IsAsciiHexDigit) || !detail.EndsWith('%') ||
                !TryNumber(detail[..^1], out var cpu) || value.Split('/', StringSplitOptions.TrimEntries) is not [var used, var limit] ||
                !TryMemory(used, out var memory) || !TryMemory(limit, out var max) ||
                !usage.TryAdd(name, new DockerUsage(cpu, memory, max)))
            {
                return new(SshDockerListStatus.MalformedOutput, []);
            }
        }

        return new SshDockerOverview(SshDockerListStatus.Available, rows) { Usage = usage };
    }

    private static bool TryNumber(string value, out double number) =>
        double.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out number) &&
        double.IsFinite(number) && number >= 0 && number <= 1e12;

    private static bool TryMemory(string value, out double mib)
    {
        mib = 0;
        var unit = value.AsSpan().IndexOfAnyExcept("0123456789.");
        if (unit <= 0 || !TryNumber(value[..unit], out var amount))
        {
            return false;
        }

        var multiplier = value[unit..] switch
        {
            "B" => 1d / 1048576,
            "KiB" => 1d / 1024,
            "MiB" => 1d,
            "GiB" => 1024d,
            "TiB" => 1048576d,
            _ => 0,
        };
        mib = amount * multiplier;
        return multiplier > 0;
    }
}
