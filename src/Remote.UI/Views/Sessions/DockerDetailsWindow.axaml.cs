using Avalonia.Controls;
using Remote.UI.Styles;
using Remote.UI.ViewModels.Sessions;
using TKCode.Arc;

namespace Remote.UI.Views.Sessions;

public partial class DockerDetailsWindow : ArcWindow
{
    internal DockerDetailsWindow(SshDockerDetailsViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        ViewModel = viewModel;
        InitializeComponent();
        DockerTitleIcon.Data = DockerWindow.TitleIconGeometry;
        DataContext = viewModel;
        Palette.AttachWindow(this);
        Closing += (_, _) => ViewModel.CloseWindow();
        Closed += (_, _) => ViewModel.Dispose();
    }

    internal SshDockerDetailsViewModel ViewModel { get; }

    internal async Task LoadAsync()
    {
        try
        {
            await ViewModel.OpenWindowAsync();
        }
        catch (ObjectDisposedException)
        {
        }
        catch (Exception)
        {
            ViewModel.ShowFailure();
        }
    }
}
