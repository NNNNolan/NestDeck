namespace Remote.UI.Models.Hosts;

public sealed class HostGroupFilter : LocalizedObservableObject
{
    private readonly string _label;
    private readonly string? _labelResourceKey;

    public HostGroupFilter(
        string label,
        string path,
        int count,
        string? labelResourceKey = null)
    {
        _label = label;
        _labelResourceKey = labelResourceKey;
        Path = path;
        Count = count;
    }

    public string Label => _labelResourceKey is null
        ? _label
        : Remote.UI.Resources.Strings.Get(_labelResourceKey);

    public string Path { get; }

    public int Count { get; }

    public override string ToString()
    {
        return Remote.UI.Resources.Strings.Format("GroupWithCount", Label, Count);
    }
}
