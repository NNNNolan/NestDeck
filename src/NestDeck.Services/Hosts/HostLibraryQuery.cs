using System.Globalization;
using NestDeck.Core.Hosts;

namespace NestDeck.Services.Hosts;

public enum HostSortField
{
    Name,
    LastConnected
}

public sealed record HostLibraryQuery
{
    public string? SearchText { get; init; }
    public string? GroupPath { get; init; }
    public string? Tag { get; init; }
    public ConnectionProtocol? Protocol { get; init; }
    public bool PinnedOnly { get; init; }
    public bool RecentlyConnectedOnly { get; init; }
    public HostSortField SortBy { get; init; } = HostSortField.Name;
    public bool Descending { get; init; }

    public static string SearchFields(HostProfile host, string endpoint) =>
        string.Join('\n', host.Name, host.GroupPath, string.Join('\n', host.Tags), endpoint,
            host.Port.ToString(CultureInfo.InvariantCulture), host.Protocol.ToString());

    public static string[] Terms(string? text) => (text ?? string.Empty)
        .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

    public static bool Matches(string fields, string[] terms)
    {
        foreach (var term in terms)
        {
            if (!fields.Contains(term, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    public static bool IsInGroup(HostProfile host, string path) =>
        host.GroupPath.Equals(path, StringComparison.OrdinalIgnoreCase) ||
        (host.GroupPath.Length > path.Length && host.GroupPath[path.Length] == '/' &&
         host.GroupPath.StartsWith(path, StringComparison.OrdinalIgnoreCase));
}
