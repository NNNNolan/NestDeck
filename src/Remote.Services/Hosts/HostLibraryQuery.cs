using Remote.Core.Hosts;

namespace Remote.Services.Hosts;

public enum HostSortField
{
    Name,
    LastConnected
}

public sealed record HostLibraryQuery
{
    public string? SearchText { get; init; }
    public string? GroupPath { get; init; }
    public HostSortField SortBy { get; init; } = HostSortField.Name;
    public bool Descending { get; init; }
}
