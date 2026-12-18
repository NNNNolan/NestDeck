using Microsoft.Extensions.DependencyInjection;
using Remote.Core.Connections;
using Remote.Core.Events;
using Remote.Sftp;
using Remote.Services;
using Remote.Services.Ai;
using Remote.Services.Files;
using Remote.Services.Hosts;
using Remote.Services.Importing;
using Remote.Services.Sessions;
using Remote.Services.Transfers;
using Remote.Ssh.OhMyPosh;
using Remote.UI.Models.Sessions;
using Remote.UI.Platform;
using Remote.UI.ViewModels.EventLogs;
using Remote.UI.ViewModels.Settings;
using Remote.UI.ViewModels.Sftp;
using Remote.UI.ViewModels.Workspace;
using Remote.UI.Views.Workspace;
using Remote.Transfers;

namespace Remote.UI;

public static class AppServiceRegistration
{
    public static IServiceCollection AddRemoteApplication(
        this IServiceCollection services,
        string? databasePath = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        var paths = ApplicationDataPaths.Resolve(databasePath);
        services.AddRemoteServices(paths.DatabasePath);
        services.AddSingleton<TimeProvider>(TimeProvider.System);
        services.AddSingleton(
            _ => new AppearanceSettingsStore(paths.AppearancePath));
        services.AddSingleton(
            _ => OhMyPoshThemeStore.CreateDefault(
                Path.Combine(paths.DataDirectory, "oh-my-posh", "themes")));
        services.AddSingleton<ICloseBehaviorStore>(
            _ => new CloseBehaviorStore(paths.CloseBehaviorPath));
        services.AddSingleton<ILaunchAtLoginService>(
            _ => LaunchAtLoginService.CreateDefault());
        services.AddSingleton<ILauncherHotkeyService>(
            _ => LauncherHotkeyService.CreateDefault());
        services.AddSingleton(static _ => new ApplicationUpdateService());
        services.AddSingleton(static provider =>
            new ApplicationUpdateViewModel(
                provider.GetRequiredService<ApplicationUpdateService>()));
        services.AddSingleton<AiSettingsViewModel>();
        services.AddSingleton<AppearanceSettingsViewModel>(static provider =>
            new AppearanceSettingsViewModel(
                provider.GetRequiredService<AppearanceSettingsStore>(),
                provider.GetRequiredService<AiSettingsViewModel>(),
                provider.GetRequiredService<ILaunchAtLoginService>(),
                provider.GetRequiredService<ILauncherHotkeyService>(),
                provider.GetRequiredService<OhMyPoshThemeStore>(),
                provider.GetRequiredService<IEventLogService>(),
                provider.GetRequiredService<ApplicationUpdateViewModel>()));
        services.AddSingleton<EventLogViewModel>(static provider =>
            new EventLogViewModel(
                provider.GetRequiredService<IEventLogService>(),
                provider.GetRequiredService<HostLibraryService>(),
                provider.GetRequiredService<TimeProvider>()));
        services.AddSingleton<IRdpSessionConnectionFactory>(static provider =>
            new RdpSessionConnectionFactory(
                provider.GetRequiredService<RdpSessionFactory>(),
                provider.GetRequiredService<RdpCertificateTrustService>(),
                provider.GetRequiredService<IEventLogService>(),
                provider.GetRequiredService<TimeProvider>()));
        services.AddSingleton<WorkspaceViewModel>(static provider =>
        {
            var sftpFactory =
                provider.GetRequiredService<ISftpConnectionFactory>();
            var fileOperations =
                provider.GetRequiredService<SftpFileOperations>();
            return new WorkspaceViewModel(
                provider.GetRequiredService<HostLibraryService>(),
                provider.GetRequiredService<ISshConnectionFactory>(),
                provider.GetRequiredService<HostImportService>(),
                new SftpBrowserViewModel(
                    provider.GetRequiredService<HostLibraryService>(),
                    provider.GetRequiredService<LocalFileSystem>(),
                    sftpFactory,
                    fileOperations,
                    provider.GetRequiredService<LocalFileStorage>()),
                timeProvider: provider.GetRequiredService<TimeProvider>(),
                eventLog: provider.GetRequiredService<EventLogViewModel>(),
                filesFactory: sftpFactory,
                appearanceSettings:
                    provider.GetRequiredService<AppearanceSettingsViewModel>(),
                transferQueue: provider.GetRequiredService<ITransferQueue>(),
                rdpFactory:
                    provider.GetRequiredService<IRdpSessionConnectionFactory>(),
                uploadPlanner:
                    provider.GetRequiredService<LocalUploadBatchPlanner>(),
                fileOperations: fileOperations,
                aiChatService:
                    provider.GetRequiredService<IAiChatService>(),
                aiHistoryService:
                    provider.GetRequiredService<IAiConversationHistoryService>(),
                remotePlanner:
                    provider.GetRequiredService<RemoteFileBatchPlanner>(),
                terminalFactory:
                    provider.GetRequiredService<ITerminalConnectionFactory>(),
                vncFactory:
                    provider.GetRequiredService<IVncSessionFactory>())
            {
                PublicTranslations = provider.GetRequiredService<PublicDescriptionTranslationService>(),
                AiRuntimeSettingsService = provider.GetRequiredService<AiSettingsService>()
            };
        });
        services.AddSingleton<WorkspaceWindow>();
        services.AddSingleton<TrayIconService>();
        return services;
    }
}
