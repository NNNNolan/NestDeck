using Avalonia.Media;
using Remote.UI.Resources;
using TKCode.Arc;

namespace Remote.UI.Models.Hosts;

public enum HostScope
{
    All,
    Pinned,
    Recent,
    Group,
    Tag
}

public sealed class HostGroupFilter : LocalizedObservableObject
{
    private static readonly IBrush[] TagColors =
    [
        Brush.Parse("#FF6961"), Brush.Parse("#FFAD32"), Brush.Parse("#34C759"),
        Brush.Parse("#459BFF"), Brush.Parse("#BF73E1")
    ];

    public HostGroupFilter(HostScope scope, int count, string value = "", int tagIndex = 0)
    {
        Scope = scope;
        Value = value;
        Count = count;
        TagColor = TagColors[tagIndex % TagColors.Length];
    }

    public HostScope Scope { get; }

    public string Value { get; }

    public bool IsTag => Scope == HostScope.Tag;

    public IBrush TagColor { get; }

    public string Label => Scope switch
    {
        HostScope.All => Strings.Get("AllHosts"),
        HostScope.Pinned => Strings.Get("Pinned"),
        HostScope.Recent => Strings.Get("QuickLauncherRecentHeading"),
        HostScope.Group => Value[(Value.LastIndexOf('/') + 1)..],
        _ => Value
    };

    public Geometry Icon => Scope switch
    {
        HostScope.All => ArcIcons.Server,
        HostScope.Pinned => ArcIcons.Pin,
        HostScope.Recent => ArcIcons.Clock3,
        HostScope.Tag => ArcIcons.Tag,
        _ => Children.Count > 0 ? ArcIcons.FolderOpen : ArcIcons.Folder
    };

    public string Path => Scope == HostScope.Group ? Value : string.Empty;

    public List<HostGroupFilter> Children { get; } = [];

    public int Count { get; }

    public override string ToString()
    {
        return Strings.Format("GroupWithCount", Label, Count);
    }
}
