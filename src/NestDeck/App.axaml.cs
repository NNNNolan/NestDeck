using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using NestDeck.Platform;
using NestDeck.Resources;
using NestDeck.Styles;
using NestDeck.ViewModels.Settings;
using NestDeck.Views.Workspace;
using TKCode.Arc;

namespace NestDeck;

public sealed partial class App : Application
{
    private readonly object _disposeGate = new();
    private ServiceProvider? _services;
    private Task<bool>? _disposeTask;

    internal SingleInstance? Instance { get; init; }
    internal bool StartHidden { get; init; }

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
        Control.LoadedEvent.AddClassHandler<ToolTip>(
            (tip, _) => TextOptions.SetTextRenderingMode(tip, TextRenderingMode.Antialias));
        Control.LoadedEvent.AddClassHandler<TKCode.Arc.Tooltip>(
            (tip, _) => TextOptions.SetTextRenderingMode(tip, TextRenderingMode.Antialias));
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var dark = PlatformSettings?.GetColorValues().ThemeVariant == PlatformThemeVariant.Dark;
            Palette.Apply(dark);
            CreateMainWindow(desktop);
        }

        base.OnFrameworkInitializationCompleted();
    }

    private void CreateMainWindow(IClassicDesktopStyleApplicationLifetime desktop)
    {
        try
        {
            var services = new ServiceCollection();
            services.AddNestDeckApplication();
            _services = services.BuildServiceProvider(new ServiceProviderOptions
            {
                ValidateOnBuild = true,
                ValidateScopes = true
            });

            // Reading the login entry upgrades enabled commands before the next sign-in.
            if (_services.GetRequiredService<ILaunchAtLoginService>() is LaunchAtLoginService login &&
                login.Read() is { State: LaunchAtLoginState.Unavailable } status)
            {
                System.Diagnostics.Trace.TraceWarning("Could not update the login entry. {0}", status.Detail);
            }

            var appearance =
                _services.GetRequiredService<AppearanceSettingsViewModel>();
            var updates =
                _services.GetRequiredService<ApplicationUpdateViewModel>();
            appearance.ApplyStartupLanguage();
            appearance.ApplySaved();
            if (PlatformSettings is { } platform)
            {
                platform.ColorValuesChanged += (_, _) => Dispatcher.UIThread.Post(appearance.RefreshSystemTheme);
            }
            var mainWindow = _services.GetRequiredService<WorkspaceWindow>();
            mainWindow.PlaceMainWindow();
            updates.ConfirmUpdateAsync = version => ConfirmUpdateAsync(mainWindow, version, updates.ReleaseNotes);
            updates.NotifyStatus = message => Toast.Show(mainWindow, message, ToastKind.Info);
            updates.InstallStarted = restart =>
            {
                Program.RestartAfterExit = restart;
                mainWindow.CloseForApplicationExit();
            };
            if (StartHidden)
            {
                mainWindow.Opacity = 0;
                mainWindow.ShowActivated = false;
                mainWindow.ShowInTaskbar = false;
                mainWindow.WindowState = WindowState.Minimized;
            }
            mainWindow.ApplicationServicesDisposer = DisposeServicesAsync;
            var trayIcon = _services.GetRequiredService<TrayIconService>();
            var launcherHotkey =
                _services.GetRequiredService<ILauncherHotkeyService>();
            void InitializeWindowServices(
                object? sender,
                EventArgs e)
            {
                mainWindow.Opened -= InitializeWindowServices;
                launcherHotkey.Attach(mainWindow);
                launcherHotkey.Activated += (_, _) =>
                    Dispatcher.UIThread.Post(mainWindow.ShowQuickLauncher);
                launcherHotkey.ApplySaved(appearance.LauncherShortcutText);
                trayIcon.Start();
                _ = appearance.PurgeExpiredLogsAsync();
                if (StartHidden)
                {
                    trayIcon.HideOnStartup();
                }

                _ = CheckForUpdatesOnStartupAsync(
                    updates,
                    mainWindow);
                Instance?.StartListening(async token => await Dispatcher.UIThread.InvokeAsync(
                    trayIcon.RestoreMainWindow, DispatcherPriority.Input, token));
            }

            mainWindow.Opened += InitializeWindowServices;
            desktop.MainWindow = mainWindow;
            desktop.Exit += OnDesktopExit;
        }
        catch (Exception exception)
        {
            DisposeServicesAfterStartupFailure();
            throw new InvalidOperationException("NestDeck could not start.", exception);
        }
    }

    internal static async Task<bool> ConfirmUpdateAsync(Window owner, string version, string notes)
    {
        var content = new StackPanel
        {
            Width = 420,
            Spacing = 12,
            Children =
            {
                new ScrollViewer
                {
                    MaxHeight = 260,
                    Content = new Markdown { Text = notes, OpensLinks = false },
                },
                new TextBlock
                {
                    Text = Strings.Get("SettingsAboutUpdateConfirm"),
                    TextWrapping = TextWrapping.Wrap,
                },
            },
        };
        var choice = await Dialog.ShowAsync(
            owner,
            Strings.Format("SettingsAboutUpdateAvailable", version),
            content,
            null,
            new DialogAction(Strings.Get("Cancel"), false, ButtonVariant.Secondary),
            new DialogAction(Strings.Get("SettingsAboutDownloadUpdate"), true, ButtonVariant.Primary));
        return choice is true;
    }

    private static async Task CheckForUpdatesOnStartupAsync(
        ApplicationUpdateViewModel updates,
        WorkspaceWindow mainWindow)
    {
        var hasUpdate = await updates
            .CheckOnStartupAsync()
            .ConfigureAwait(true);
        if (!hasUpdate || updates.LatestVersion.Length == 0)
        {
            return;
        }

        if (!mainWindow.IsVisible || mainWindow.WindowState == WindowState.Minimized)
        {
            mainWindow.Activated += PromptWhenVisible;
            return;
        }

        PromptWhenVisible(null, EventArgs.Empty);

        void PromptWhenVisible(object? sender, EventArgs args)
        {
            mainWindow.Activated -= PromptWhenVisible;
            if (!updates.InstallUpdateCommand.CanExecute(null))
            {
                return;
            }

            updates.InstallUpdateCommand.Execute(null);
        }
    }

    private void OnDesktopExit(object? sender, ControlledApplicationLifetimeExitEventArgs e)
    {
        if (sender is IControlledApplicationLifetime lifetime)
        {
            lifetime.Exit -= OnDesktopExit;
        }

        var disposal = DisposeServicesAsync();
        if (!disposal.Wait(TimeSpan.FromSeconds(5)) ||
            !disposal.Result)
        {
            e.ApplicationExitCode = 1;
        }
    }

    internal Task<bool> DisposeServicesAsync()
    {
        lock (_disposeGate)
        {
            return _disposeTask ??= DisposeServicesCoreAsync();
        }
    }

    private async Task<bool> DisposeServicesCoreAsync()
    {
        var services = Interlocked.Exchange(ref _services, null);
        if (services is null)
        {
            return true;
        }

        try
        {
            await services.DisposeAsync().ConfigureAwait(false);
            return true;
        }
        catch (Exception exception)
        {
            System.Diagnostics.Trace.TraceError("NestDeck.Shutdown.ServiceDisposalFailed {0} {1}",
                exception.GetType().Name, exception.StackTrace);
            return false;
        }
    }

    private void DisposeServicesAfterStartupFailure()
    {
        DisposeServicesAsync().Wait(TimeSpan.FromSeconds(5));
    }
}
