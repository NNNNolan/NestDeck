using Microsoft.Extensions.DependencyInjection;
using NestDeck.Core.Connections;
using NestDeck.Core.Events;
using NestDeck.Mcp;
using NestDeck.Sftp;
using NestDeck.Services;
using NestDeck.Services.Ai;
using NestDeck.Services.Files;
using NestDeck.Services.Hosts;
using NestDeck.Services.Importing;
using NestDeck.Services.Sessions;
using NestDeck.Services.Transfers;
using NestDeck.Ssh.OhMyPosh;
using NestDeck.Models.Sessions;
using NestDeck.Platform;
using NestDeck.ViewModels.EventLogs;
using NestDeck.ViewModels.Settings;
using NestDeck.ViewModels.Sftp;
using NestDeck.ViewModels.Workspace;
using NestDeck.Views.Workspace;
using NestDeck.Transfers;

namespace NestDeck;

public static class AppServiceRegistration
{
    public static IServiceCollection AddNestDeckApplication(
        this IServiceCollection services,
        string? databasePath = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        var paths = ApplicationDataPaths.Resolve(databasePath);
        services.AddNestDeckServices(paths.DatabasePath);
        services.AddSingleton<OpenLocalTerminal>(LocalTerminalSession.StartAsync);
        services.AddSingleton<TimeProvider>(TimeProvider.System);
        services.AddSingleton(
            _ => new AppearanceSettingsStore(paths.AppearancePath));
        services.AddSingleton(
            _ => OhMyPoshThemeStore.CreateDefault(
                Path.Combine(paths.DataDirectory, "oh-my-posh", "themes")));
        services.AddSingleton<ILaunchAtLoginService>(
            _ => LaunchAtLoginService.CreateDefault());
        services.AddSingleton<ILauncherHotkeyService>(
            _ => LauncherHotkeyService.CreateDefault());
        services.AddSingleton(static _ => new ApplicationUpdateService());
        services.AddSingleton(static provider =>
            new ApplicationUpdateViewModel(
                provider.GetRequiredService<ApplicationUpdateService>()));
        services.AddSingleton<AiSettingsViewModel>();
        services.AddSingleton(provider => new McpHttpServer(new McpTools(paths.DatabasePath,
            token => McpHttpServer.ReadTabsAsync(provider.GetRequiredService<WorkspaceViewModel>, token))));
        services.AddSingleton<AppearanceSettingsViewModel>(static provider =>
            new AppearanceSettingsViewModel(
                provider.GetRequiredService<AppearanceSettingsStore>(),
                provider.GetRequiredService<AiSettingsViewModel>(),
                provider.GetRequiredService<ILaunchAtLoginService>(),
                provider.GetRequiredService<ILauncherHotkeyService>(),
                provider.GetRequiredService<OhMyPoshThemeStore>(),
                provider.GetRequiredService<IEventLogService>(),
                provider.GetRequiredService<ApplicationUpdateViewModel>())
            {
                Mcp = new McpSettingsViewModel(provider.GetRequiredService<McpHttpServer>(), Environment.ProcessPath)
            });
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
                provider.GetRequiredService<AppearanceSettingsViewModel>(),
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
