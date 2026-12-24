using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using NestDeck.Mobile.Platform;
using NestDeck.Mobile.Services;
using NestDeck.Mobile.Styles;
using NestDeck.Mobile.ViewModels;
using NestDeck.Mobile.Views;
using NestDeck.Services;
using TKCode.Arc;

namespace NestDeck.Mobile;

public sealed partial class App : Application
{
    private ServiceProvider? _services;
    private MainViewModel? _viewModel;
    private bool _colorValuesSubscribed;

    public static AppBuilder ConfigureArc(AppBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.UseArc(arc => arc
            .WithThemeLoading(ArcThemeLoading.Lazy)
            .UseArcControls(controls => controls
                .UseButton()
                .UseInput()
                .UsePasswordField()
                .UseProgress()
                .UseScrollArea()
                .UseSearchField()
                .UseSegmentedControl()
                .UseSelect()
                .UseSelectItem()
                .UseSwitch()));
    }

    internal static ServiceProvider BuildServiceProvider(
        IMobilePlatform platform,
        bool validateOnBuild = false)
    {
        ArgumentNullException.ThrowIfNull(platform);
        var services = new ServiceCollection();
        services.AddSingleton(platform);
        services.AddNestDeckServices(platform.DatabasePath, platform.CreateSecretStore());
        services.AddSingleton<MobilePreferencesService>();
        services.AddSingleton<MobileSessionManager>();
        services.AddSingleton<MobileRdpLauncher>();
        services.AddSingleton<MainViewModel>();
        return validateOnBuild
            ? services.BuildServiceProvider(new ServiceProviderOptions
            {
                ValidateOnBuild = true,
                ValidateScopes = true,
            })
            : services.BuildServiceProvider();
    }

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IActivityApplicationLifetime activity)
        {
            // Android invokes Application.OnCreate under strict PROC_START_TIMEOUT before any Activity exists;
            // defer DI, SQLite, preferences, and ViewModel construction until MainActivity creates the view.
            activity.MainViewFactory = CreateMainView;
        }
        else if (ApplicationLifetime is ISingleViewApplicationLifetime singleView)
        {
            singleView.MainView = CreateMainView();
        }

        base.OnFrameworkInitializationCompleted();
    }

    private MainView CreateMainView()
    {
        var viewModel = EnsureInitialized();
        return new MainView { DataContext = viewModel };
    }

    private MainViewModel EnsureInitialized()
    {
        if (_viewModel is not null)
        {
            return _viewModel;
        }

        _services = BuildServiceProvider(MobileHost.Platform);
        var preferences = _services.GetRequiredService<MobilePreferencesService>();
        ThemePalette.Apply(
            preferences.Current.Theme,
            preferences.Current.TerminalFontSize,
            preferences.Current.TerminalLineHeight);
        _viewModel = _services.GetRequiredService<MainViewModel>();
        MobileHost.Dialogs = _viewModel;
        Dispatcher.UIThread.Post(
            () => _ = _viewModel.Hosts.LoadAsync(),
            DispatcherPriority.Background);

        if (!_colorValuesSubscribed && PlatformSettings is { } settings)
        {
            _colorValuesSubscribed = true;
            settings.ColorValuesChanged += (_, _) =>
            {
                if (!string.Equals(preferences.Current.Theme, "System", StringComparison.Ordinal))
                {
                    return;
                }

                Dispatcher.UIThread.Post(() => ThemePalette.Apply(
                    preferences.Current.Theme,
                    preferences.Current.TerminalFontSize,
                    preferences.Current.TerminalLineHeight));
            };
        }

        return _viewModel;
    }
}
