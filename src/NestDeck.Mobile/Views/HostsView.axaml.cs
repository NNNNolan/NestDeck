using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using NestDeck.Mobile.Platform;
using NestDeck.Mobile.ViewModels;

namespace NestDeck.Mobile.Views;

public partial class HostsView : UserControl
{
    public HostsView()
    {
        InitializeComponent();
    }

    private HostsViewModel? ViewModel => DataContext as HostsViewModel;

    private void OnQuickConnectClick(object? sender, RoutedEventArgs e)
    {
        ViewModel?.OpenQuickConnect("SSH");
    }

    private void OnAddHostClick(object? sender, RoutedEventArgs e)
    {
        ViewModel?.OpenNewEditor("SSH");
    }

    private void OnGroupClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } viewModel &&
            sender is Control { DataContext: HostGroupItem group })
        {
            viewModel.SelectGroup(group);
        }
    }

    private void OnHostCardPressed(object? sender, PointerPressedEventArgs e)
    {
        if (ViewModel is { } viewModel &&
            sender is Control { DataContext: HostCardItem host })
        {
            viewModel.OpenDetail(host);
            e.Handled = true;
        }
    }

    private async void OnHostConnectClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } viewModel &&
            sender is Control { DataContext: HostCardItem host })
        {
            await viewModel.ConnectAsync(host, host.Host.Protocol == NestDeck.Core.Hosts.ConnectionProtocol.Ssh &&
                                               host.Host.SshOptions.DefaultEntry == NestDeck.Core.Hosts.SshDefaultEntry.Sftp);
        }
    }

    private void OnDetailScrimPressed(object? sender, PointerPressedEventArgs e) => ViewModel?.CloseDetail();
    private void OnDetailCloseClick(object? sender, RoutedEventArgs e) => ViewModel?.CloseDetail();

    private async void OnDetailTerminalClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } viewModel)
        {
            await viewModel.ConnectSelectedAsync(files: false);
        }
    }

    private async void OnDetailFilesClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } viewModel)
        {
            await viewModel.ConnectSelectedAsync(files: true);
        }
    }

    private async void OnDetailRdpClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } viewModel)
        {
            await viewModel.ConnectSelectedAsync(files: false);
        }
    }

    private void OnDetailEditClick(object? sender, RoutedEventArgs e) => ViewModel?.OpenSelectedEditor();

    private async void OnDetailDeleteClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } viewModel)
        {
            await viewModel.DeleteSelectedAsync();
        }
    }

    private void OnEditorScrimPressed(object? sender, PointerPressedEventArgs e)
    {
        MainView.HideSoftInput();
        ViewModel?.CloseEditor();
    }

    private void OnEditorCloseClick(object? sender, RoutedEventArgs e)
    {
        MainView.HideSoftInput();
        ViewModel?.CloseEditor();
    }

    private async void OnBrowsePrivateKeyClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is not { } viewModel || TopLevel.GetTopLevel(this) is not { } topLevel)
        {
            return;
        }

        try
        {
            var files = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "选择私钥文件",
                AllowMultiple = false,
            });
            if (files.Count == 0)
            {
                return;
            }

            var name = Path.GetFileName(files[0].Name);
            var directory = Path.Combine(MobileHost.Platform.AppDataDirectory, "keys");
            Directory.CreateDirectory(directory);
            var target = Path.Combine(directory, $"{Guid.NewGuid():N}-{name}");
            await using (var source = await files[0].OpenReadAsync())
            await using (var destination = File.Create(target))
            {
                await source.CopyToAsync(destination);
            }

            viewModel.EditorPrivateKeyPath = target;
        }
        catch (Exception exception)
        {
            viewModel.EditorError = exception.Message;
        }
    }

    private async void OnSaveEditorClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } viewModel)
        {
            await viewModel.SaveEditorAsync();
            if (!viewModel.IsEditorOpen)
            {
                MainView.HideSoftInput();
            }
        }
    }

    private void OnQuickScrimPressed(object? sender, PointerPressedEventArgs e)
    {
        MainView.HideSoftInput();
        ViewModel?.CloseQuickConnect();
    }

    private void OnQuickCloseClick(object? sender, RoutedEventArgs e)
    {
        MainView.HideSoftInput();
        ViewModel?.CloseQuickConnect();
    }

    private async void OnQuickSaveClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } viewModel)
        {
            await viewModel.SaveQuickAsHostAsync();
            if (!viewModel.IsQuickConnectOpen)
            {
                MainView.HideSoftInput();
            }
        }
    }

    private async void OnQuickConnectNowClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } viewModel)
        {
            MainView.HideSoftInput();
            await viewModel.ConnectQuickAsync();
        }
    }
}
