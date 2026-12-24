using NestDeck.Styles;
using NestDeck.ViewModels.Sessions;
using TKCode.Arc;

namespace NestDeck.Views.Sessions;

public partial class DockerLogsWindow : ArcWindow
{
    internal DockerLogsWindow(SshDockerLogsViewModel viewModel)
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

    internal SshDockerLogsViewModel ViewModel { get; }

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
