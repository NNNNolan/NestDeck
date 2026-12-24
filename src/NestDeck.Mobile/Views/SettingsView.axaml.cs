using Avalonia.Controls;
using Avalonia.Interactivity;
using NestDeck.Mobile.ViewModels;

namespace NestDeck.Mobile.Views;

public partial class SettingsView : UserControl
{
    public SettingsView()
    {
        InitializeComponent();
    }

    private SettingsViewModel? ViewModel => DataContext as SettingsViewModel;

    private void OnOpenAppearanceClick(object? sender, RoutedEventArgs e) => ViewModel?.OpenAppearance();
    private void OnCloseAppearanceClick(object? sender, RoutedEventArgs e) => ViewModel?.CloseAppearance();
    private void OnSelectLightThemeClick(object? sender, RoutedEventArgs e) => ViewModel?.SelectLightTheme();
    private void OnSelectDarkThemeClick(object? sender, RoutedEventArgs e) => ViewModel?.SelectDarkTheme();
    private void OnDecreaseFontClick(object? sender, RoutedEventArgs e) => ViewModel?.DecreaseFontSize();
    private void OnIncreaseFontClick(object? sender, RoutedEventArgs e) => ViewModel?.IncreaseFontSize();
    private void OnCheckUpdatesClick(object? sender, RoutedEventArgs e) => ViewModel?.CheckForUpdates();
}
