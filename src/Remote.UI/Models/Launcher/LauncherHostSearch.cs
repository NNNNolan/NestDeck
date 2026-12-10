using System.Globalization;
using Remote.Core.Hosts;

namespace Remote.UI.Models.Launcher;

public static class LauncherHostSearch
{
    public static string FormatEndpoint(HostProfile host)
    {
        ArgumentNullException.ThrowIfNull(host);

        var address = host.Address.Contains(':') &&
                      !host.Address.StartsWith("[", StringComparison.Ordinal)
            ? $"[{host.Address}]"
            : host.Address;
        var endpoint = string.IsNullOrWhiteSpace(host.Username)
            ? address
            : $"{host.Username}@{address}";
        var defaultPort = HostProfileRules.GetDefaultPort(host.Protocol);
        var port = host.Port == 0 ? defaultPort : host.Port;
        return port == defaultPort ? endpoint : $"{endpoint}:{port}";
    }

    public static IReadOnlyList<HostProfile> Select(
        IReadOnlyList<HostProfile> hosts,
        string? searchText)
    {
        ArgumentNullException.ThrowIfNull(hosts);

        var query = (searchText ?? string.Empty).Trim();
        var unique = hosts
            .GroupBy(host => host.Id)
            .Select(group => group
                .OrderByDescending(host => host.Revision)
                .ThenBy(host => host.Name, StringComparer.OrdinalIgnoreCase)
                .First())
            .ToArray();
        var hasRecent = unique.Any(host => host.LastConnectedUtc.HasValue);

        HostProfile[] candidates;
        if (query.Length == 0)
        {
            candidates = hasRecent
                ? unique.Where(host => host.LastConnectedUtc.HasValue).ToArray()
                : unique;
        }
        else
        {
            var terms = query.Split(
                (char[]?)null,
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            candidates = unique
                .Where(host => terms.All(term => Matches(host, term)))
                .ToArray();
        }

        if (query.Length == 0)
        {
            return hasRecent
                ? candidates
                    .OrderByDescending(host => host.LastConnectedUtc)
                    .ThenBy(host => host.Name, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(host => host.Id)
                    .ToArray()
                : candidates
                    .OrderBy(host => host.Name, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(host => host.Id)
                    .ToArray();
        }

        return candidates
            .OrderByDescending(host =>
                string.Equals(host.Name, query, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(host =>
                host.Name.StartsWith(query, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(host => host.LastConnectedUtc)
            .ThenBy(host => host.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(host => host.Id)
            .ToArray();
    }

    private static bool Matches(HostProfile host, string term)
    {
        return host.Name.Contains(term, StringComparison.OrdinalIgnoreCase) ||
               FormatEndpoint(host).Contains(term, StringComparison.OrdinalIgnoreCase) ||
               host.Username.Contains(term, StringComparison.OrdinalIgnoreCase) ||
               host.Address.Contains(term, StringComparison.OrdinalIgnoreCase) ||
               host.Port.ToString(CultureInfo.InvariantCulture)
                   .Contains(term, StringComparison.OrdinalIgnoreCase) ||
               ProtocolLabel(host.Protocol).Contains(term, StringComparison.OrdinalIgnoreCase) ||
               host.GroupPath.Contains(term, StringComparison.OrdinalIgnoreCase) ||
               host.Tags.Any(tag => tag.Contains(term, StringComparison.OrdinalIgnoreCase));
    }

    private static string ProtocolLabel(ConnectionProtocol protocol)
    {
        return protocol == ConnectionProtocol.Rdp ? "RDP" : "SSH";
    }
}
