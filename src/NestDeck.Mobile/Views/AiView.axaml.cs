using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using NestDeck.Mobile.ViewModels;

namespace NestDeck.Mobile.Views;

public partial class AiView : UserControl
{
    private AiViewModel? _subscribedViewModel;

    public AiView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
    }

    private AiViewModel? ViewModel => DataContext as AiViewModel;

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (ReferenceEquals(_subscribedViewModel, ViewModel))
        {
            return;
        }

        if (_subscribedViewModel is not null)
        {
            _subscribedViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        }

        _subscribedViewModel = ViewModel;
        if (_subscribedViewModel is not null)
        {
            _subscribedViewModel.PropertyChanged += OnViewModelPropertyChanged;
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AiViewModel.IsConfigOpen) &&
            _subscribedViewModel is { IsConfigOpen: false })
        {
            AiModelSelect.Close();
        }
    }

    private void OnConfigClick(object? sender, RoutedEventArgs e) => ViewModel?.OpenConfig();
    private async void OnHistoryClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } viewModel)
        {
            await viewModel.OpenHistoryAsync();
        }
    }

    private void OnNewConversationClick(object? sender, RoutedEventArgs e) => ViewModel?.NewConversation();

    private async void OnReturnSessionClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } viewModel)
        {
            MainView.HideSoftInput();
            await viewModel.ReturnToContextSessionAsync();
        }
    }

    private async void OnSwitchContextClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } viewModel)
        {
            await viewModel.SwitchContextAsync();
        }
    }

    private async void OnQuickPromptClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } viewModel &&
            sender is Control { DataContext: string prompt })
        {
            await viewModel.SendQuickAsync(prompt);
        }
    }

    private async void OnSendClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } viewModel)
        {
            MainView.HideSoftInput();
            await viewModel.SendAsync();
        }
    }

    private void OnStopClick(object? sender, RoutedEventArgs e) => ViewModel?.Stop();

    private async void OnDraftKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && ViewModel is { } viewModel)
        {
            e.Handled = true;
            await viewModel.SendAsync();
        }
    }

    private void OnConfigScrimPressed(object? sender, PointerPressedEventArgs e)
    {
        MainView.HideSoftInput();
        ViewModel?.CloseConfig();
    }

    private void OnCloseConfigClick(object? sender, RoutedEventArgs e)
    {
        MainView.HideSoftInput();
        ViewModel?.CloseConfig();
    }

    private async void OnFetchModelsClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } viewModel)
        {
            MainView.HideSoftInput();
            await viewModel.FetchModelsAsync();
        }
    }

    private async void OnSaveConfigClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } viewModel)
        {
            await viewModel.SaveConfigAsync();
            if (!viewModel.IsConfigOpen)
            {
                MainView.HideSoftInput();
            }
        }
    }

    private void OnHistoryScrimPressed(object? sender, PointerPressedEventArgs e) => ViewModel?.CloseHistory();
    private void OnHistoryNewClick(object? sender, RoutedEventArgs e)
    {
        ViewModel?.NewConversation();
        ViewModel?.CloseHistory();
    }

    private async void OnHistoryItemPressed(object? sender, PointerPressedEventArgs e)
    {
        if (ViewModel is { } viewModel &&
            sender is Control { DataContext: AiHistoryItem item })
        {
            e.Handled = true;
            await viewModel.OpenConversationAsync(item);
        }
    }

    private async void OnDeleteHistoryClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } viewModel &&
            sender is Control { DataContext: AiHistoryItem item })
        {
            await viewModel.DeleteHistoryAsync(item);
        }
    }
}
