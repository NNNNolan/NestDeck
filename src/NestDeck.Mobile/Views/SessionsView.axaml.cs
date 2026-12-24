using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using NestDeck.Mobile.ViewModels;

namespace NestDeck.Mobile.Views;

public partial class SessionsView : UserControl
{
    public SessionsView()
    {
        InitializeComponent();
    }

    private SessionsViewModel? ViewModel => DataContext as SessionsViewModel;

    private async void OnOpenSessionClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } viewModel &&
            sender is Control { DataContext: SessionItem item })
        {
            await viewModel.OpenAsync(item);
        }
    }

    private async void OnCloseSessionClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } viewModel &&
            sender is Control { DataContext: SessionItem item })
        {
            await viewModel.CloseAsync(item);
        }
    }

    private async void OnReconnectSessionClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } viewModel &&
            sender is Control { DataContext: SessionItem item })
        {
            await viewModel.ReconnectAsync(item);
        }
    }

    private async void OnRecentPressed(object? sender, PointerPressedEventArgs e)
    {
        if (ViewModel is { } viewModel &&
            sender is Control { DataContext: SessionItem item })
        {
            e.Handled = true;
            await viewModel.ReconnectAsync(item);
        }
    }
}
