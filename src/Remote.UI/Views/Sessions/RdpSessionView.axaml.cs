using Avalonia;
using Avalonia.Controls;

namespace Remote.UI.Views.Sessions;

public partial class RdpSessionView : UserControl
{
    public RdpSessionView()
    {
        InitializeComponent();
    }

    internal RdpViewportView ViewportControl => Viewport;

    internal void SetFullscreen(bool fullscreen)
    {
        RdpStatusRail.IsVisible = !fullscreen;
        RdpLayout.RowDefinitions[1].Height = fullscreen
            ? new GridLength(0)
            : GridLength.Auto;
    }
}
