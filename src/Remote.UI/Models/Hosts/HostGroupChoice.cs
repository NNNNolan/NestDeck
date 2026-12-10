using Remote.UI.Resources;

namespace Remote.UI.Models.Hosts;

public sealed class HostGroupChoice
{
    private readonly string? _labelResourceKey;
    private readonly string? _label;

    public HostGroupChoice(string label, string path)
        : this(label, path, LabelKind.Raw)
    {
    }

    private HostGroupChoice(
        string label,
        string path,
        LabelKind kind)
    {
        Path = path ?? string.Empty;
        if (kind == LabelKind.ResourceKey)
        {
            _labelResourceKey = label;
        }
        else
        {
            _label = label ?? string.Empty;
        }
    }

    public string Label => _labelResourceKey is null
        ? _label ?? string.Empty
        : Strings.Get(_labelResourceKey);

    public string Path { get; }

    public static HostGroupChoice Localized(
        string labelResourceKey,
        string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(labelResourceKey);
        return new HostGroupChoice(
            labelResourceKey,
            path,
            LabelKind.ResourceKey);
    }

    public override string ToString()
    {
        return Label;
    }

    private enum LabelKind
    {
        Raw,
        ResourceKey,
    }
}
