using Avalonia.Controls;
using Avalonia.Interactivity;
using NestDeck.Models.Sessions;
using NestDeck.ViewModels.Workspace;

namespace NestDeck.Views.Workspace;

public partial class WorkspaceToolsView : UserControl
{
    public WorkspaceToolsView() => InitializeComponent();

    private async void OpenDocker(object? sender, RoutedEventArgs args)
    {
        if (DataContext is not WorkspaceViewModel { ToolSession: { CanOpenDocker: true } session } workspace ||
            TopLevel.GetTopLevel(this) is not WorkspaceWindow window)
        {
            return;
        }

        var selected = (sender as Control)?.DataContext as DockerContainerRow;
        workspace.SelectedSession = session;
        await window.OpenDockerWindowAsync();
        if (selected is not null && window.ActiveDockerWindow?.ViewModel == session.Docker &&
            session.Docker.Containers.Any(row => row.Id == selected.Id))
        {
            session.Docker.SelectedKeys = [selected.Id];
        }
    }
}
