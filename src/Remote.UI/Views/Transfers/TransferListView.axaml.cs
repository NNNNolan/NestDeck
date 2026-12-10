using Avalonia.Controls;

namespace Remote.UI.Views.Transfers;

public partial class TransferListView : UserControl
{
    public TransferListView()
    {
        InitializeComponent();
        Resources[TKCode.Arc.DesignTokens.ProgressTokenKind.TrackHeight] = 5d;
    }
}
