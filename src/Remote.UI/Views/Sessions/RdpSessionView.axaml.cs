using Avalonia.Controls;

namespace Remote.UI.Views.Sessions;

public partial class RdpSessionView : UserControl
{
    public RdpSessionView()
    {
        InitializeComponent();
    }

    internal RdpViewportView ViewportControl => Viewport;
}
