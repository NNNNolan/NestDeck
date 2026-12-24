using NestDeck.Core.Hosts;
using NestDeck.Services.Hosts;
using NestDeck.ViewModels.Launcher;

namespace NestDeck.Models.Launcher;

public sealed class LauncherHostSearch
{
    private readonly LauncherHostItemViewModel[] _ordered;
    private readonly LauncherHostItemViewModel[] _initial;

    public LauncherHostSearch(IReadOnlyList<HostProfile> hosts)
    {
        ArgumentNullException.ThrowIfNull(hosts);
        _ordered = hosts.OrderByDescending(host => host.Revision)
            .ThenBy(host => host.Name, StringComparer.OrdinalIgnoreCase)
            .DistinctBy(host => host.Id)
            .OrderByDescending(host => host.LastConnectedUtc)
            .ThenBy(host => host.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(host => host.Id)
            .Select(host => new LauncherHostItemViewModel(host))
            .ToArray();
        HasRecent = _ordered.FirstOrDefault()?.Profile.LastConnectedUtc.HasValue == true;
        _initial = HasRecent ? _ordered.TakeWhile(item => item.Profile.LastConnectedUtc.HasValue).ToArray() : _ordered;
    }

    public bool HasRecent { get; }

    public bool IsEmpty => _ordered.Length == 0;

    public IReadOnlyList<LauncherHostItemViewModel> Find(string? searchText)
    {
        var query = searchText?.Trim() ?? string.Empty;
        if (query.Length == 0)
        {
            return _initial;
        }

        var terms = HostLibraryQuery.Terms(query);
        var exact = new List<LauncherHostItemViewModel>();
        var prefixes = new List<LauncherHostItemViewModel>();
        var matches = new List<LauncherHostItemViewModel>();
        foreach (var item in _ordered)
        {
            if (item.Name.Equals(query, StringComparison.OrdinalIgnoreCase))
            {
                exact.Add(item);
            }
            else if (item.Name.StartsWith(query, StringComparison.OrdinalIgnoreCase))
            {
                prefixes.Add(item);
            }
            else if (HostLibraryQuery.Matches(item.SearchFields, terms))
            {
                matches.Add(item);
            }
        }

        return [.. exact, .. prefixes, .. matches];
    }

    public static IReadOnlyList<HostProfile> Select(IReadOnlyList<HostProfile> hosts, string? searchText) =>
        new LauncherHostSearch(hosts).Find(searchText).Select(item => item.Profile).ToArray();
}
