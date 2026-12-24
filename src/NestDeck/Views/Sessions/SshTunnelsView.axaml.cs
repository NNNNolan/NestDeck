using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using NestDeck.Resources;
using NestDeck.ViewModels.Sessions;

namespace NestDeck.Views.Sessions;

public partial class SshTunnelsView : UserControl
{
    public SshTunnelsView() => InitializeComponent();

    private async void OnCopyAddress(object? sender, RoutedEventArgs args)
    {
        if (sender is not Control { DataContext: SshTunnelItemViewModel item } ||
            DataContext is not SshTunnelsViewModel tunnels)
        {
            return;
        }

        try
        {
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard
                ?? throw new InvalidOperationException(Strings.Get("HostCopyUnavailable", Strings.Culture));
            await clipboard.SetTextAsync(item.Address);
            tunnels.Error = null;
        }
        catch (Exception)
        {
            tunnels.Error = Strings.Get("SshTunnelCopyFailed", Strings.Culture);
        }
    }
}
