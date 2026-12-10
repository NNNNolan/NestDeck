using Avalonia.Layout;
using Remote.UI.ViewModels.Sessions;

namespace Remote.UI.Models.Sessions;

public enum SessionSplitDirection
{
    Right,
    Down
}

public abstract record SessionLayoutNode
{
    public abstract IEnumerable<SshTerminalPaneViewModel> Panes { get; }
}

public sealed record SessionPaneNode(SshTerminalPaneViewModel Pane) : SessionLayoutNode
{
    public override IEnumerable<SshTerminalPaneViewModel> Panes
    {
        get
        {
            yield return Pane;
        }
    }
}

public sealed record SessionSplitNode(
    SessionSplitDirection Direction,
    SessionLayoutNode First,
    SessionLayoutNode Second) : SessionLayoutNode
{
    public Orientation Orientation => Direction == SessionSplitDirection.Right
        ? Orientation.Horizontal
        : Orientation.Vertical;

    public override IEnumerable<SshTerminalPaneViewModel> Panes =>
        First.Panes.Concat(Second.Panes);
}
