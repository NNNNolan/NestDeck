using Microsoft.Extensions.DependencyInjection;
using NestDeck.AI;
using NestDeck.Core.AI;
using NestDeck.Core.Connections;
using NestDeck.Core.Events;
using NestDeck.Core.Hosts;
using NestDeck.Core.Security;
using NestDeck.Data.Connections;
using NestDeck.Data.Hosts;
using NestDeck.Importers;
using NestDeck.Rdp;
using NestDeck.Security;
using NestDeck.Sftp;
using NestDeck.Services.Ai;
using NestDeck.Services.Events;
using NestDeck.Services.Files;
using NestDeck.Services.Hosts;
using NestDeck.Services.Importing;
using NestDeck.Services.Sessions;
using NestDeck.Services.Transfers;
using NestDeck.Transfers;

namespace NestDeck.Services;

public static class NestDeckServiceRegistration
{
    public static IServiceCollection AddNestDeckServices(
        this IServiceCollection services,
        string? databasePath = null)
    {
        return AddNestDeckServices(
            services,
            databasePath,
            static () => SystemSecretStore.CreateDefault());
    }

    public static IServiceCollection AddNestDeckServices(
        this IServiceCollection services,
        string databasePath,
        ISecretStore secretStore)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        ArgumentNullException.ThrowIfNull(secretStore);
        return AddNestDeckServices(
            services,
            databasePath,
            () => SystemSecretStore.Create(secretStore));
    }

    private static IServiceCollection AddNestDeckServices(
        IServiceCollection services,
        string? databasePath,
        Func<SystemSecretStore> createSecretStore)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(createSecretStore);
        var resolvedDatabasePath = databasePath ?? SqliteHostStore.GetDefaultDatabasePath();

        services.AddSingleton(_ => new SqliteHostStore(resolvedDatabasePath));
        services.AddSingleton<IHostStore>(static provider =>
            provider.GetRequiredService<SqliteHostStore>());
        services.AddSingleton<IEventLogStore>(static provider =>
            provider.GetRequiredService<SqliteHostStore>());
        services.AddSingleton<IAiHistoryStore>(static provider =>
            provider.GetRequiredService<SqliteHostStore>());
        services.AddSingleton<IHostKeyTrustRepository>(
            _ => new SqliteHostKeyTrustRepository(resolvedDatabasePath));
        services.AddSingleton<IRdpCertificateTrustStore>(
            _ => new SqliteRdpCertificateTrustStore(resolvedDatabasePath));
        services.AddSingleton<RdpCertificateTrustService>();
        services.AddSingleton<ISecretStore>(_ => createSecretStore());
        services.AddSingleton<SensitiveTextRedactor>();
        services.AddSingleton<ConversationAliasRegistry>();
        services.AddSingleton<IConversationAliasRegistry>(static provider =>
            provider.GetRequiredService<ConversationAliasRegistry>());
        services.AddSingleton<IAiChatStreamer>(static provider =>
            new OpenAiChatCompletionsClient(
                provider.GetRequiredService<ISecretStore>(),
                provider.GetRequiredService<SensitiveTextRedactor>(),
                provider.GetRequiredService<ConversationAliasRegistry>()));
        services.AddSingleton<AiModelCatalogClient>(_ => new AiModelCatalogClient());
        services.AddSingleton<AiSettingsService>(provider =>
            new AiSettingsService(
                resolvedDatabasePath,
                provider.GetRequiredService<ISecretStore>(),
                provider.GetRequiredService<AiModelCatalogClient>(),
                provider.GetRequiredService<SensitiveTextRedactor>()));
        services.AddSingleton<AiChatService>(static provider =>
            new AiChatService(
                provider.GetRequiredService<AiSettingsService>(),
                provider.GetRequiredService<IAiChatStreamer>(),
                provider.GetRequiredService<SensitiveTextRedactor>(),
                provider.GetRequiredService<IConversationAliasRegistry>(),
                provider.GetRequiredService<IEventLogService>()));
        services.AddSingleton<IAiChatService>(static provider =>
            provider.GetRequiredService<AiChatService>());
        services.AddSingleton<PublicDescriptionTranslationService>();
        services.AddSingleton<IAiConversationHistoryService>(static provider =>
            new AiConversationHistoryService(
                provider.GetRequiredService<IAiHistoryStore>(),
                provider.GetRequiredService<SensitiveTextRedactor>(),
                provider.GetService<TimeProvider>() ?? TimeProvider.System));
        services.AddSingleton<RdpSessionFactory>(static provider =>
            new RdpSessionFactory(
                provider.GetRequiredService<ISecretStore>()));
        services.AddSingleton<TerminalConnectionFactory>();
        services.AddSingleton<ITerminalConnectionFactory>(static provider =>
            new EventRecordingTerminalConnectionFactory(
                provider.GetRequiredService<TerminalConnectionFactory>(),
                provider.GetRequiredService<IEventLogService>()));
        services.AddSingleton<VncSessionFactory>();
        services.AddSingleton<IVncSessionFactory>(static provider =>
            new EventRecordingVncSessionFactory(
                provider.GetRequiredService<VncSessionFactory>(),
                provider.GetRequiredService<IEventLogService>()));
        services.AddSingleton<ImportEngine>();
        services.AddSingleton<HostLibraryService>(static provider => new HostLibraryService(
            provider.GetRequiredService<IHostStore>(),
            provider.GetRequiredService<ISecretStore>()));
        services.AddSingleton<HostImportService>();
        services.AddSingleton<SshConnectionFactory>(static provider => new SshConnectionFactory(
            provider.GetRequiredService<ISecretStore>(),
            provider.GetRequiredService<IHostKeyTrustRepository>(),
            provider.GetRequiredService<IHostStore>()));
        services.AddSingleton<IEventLogService>(static provider => new EventLogService(
            provider.GetRequiredService<IEventLogStore>(),
            provider.GetService<TimeProvider>() ?? TimeProvider.System));
        services.AddSingleton<ISshConnectionFactory>(static provider =>
            new EventRecordingSshConnectionFactory(
                provider.GetRequiredService<SshConnectionFactory>(),
                provider.GetRequiredService<IEventLogService>()));
        services.AddSingleton<ISftpConnectionFactory>(static provider =>
            new EventRecordingSftpConnectionFactory(
                provider.GetRequiredService<SshConnectionFactory>(),
                provider.GetRequiredService<IEventLogService>()));
        services.AddSingleton<LocalFileSystem>();
        services.AddSingleton<LocalUploadBatchPlanner>();
        services.AddSingleton<RemoteFileBatchPlanner>();
        services.AddSingleton<LocalFileStorage>();
        services.AddSingleton<FileCopier>();
        services.AddSingleton<SftpFileOperations>();
        services.AddSingleton<SftpTransferStorageFactory>();
        services.AddSingleton<EventRecordingTransferQueue>(provider =>
        {
            var destinationStorage = provider.GetRequiredService<LocalFileStorage>();
            var queue = new TransferQueue(
                provider.GetRequiredService<FileCopier>(),
                provider.GetRequiredService<SftpTransferStorageFactory>().OpenSourceAsync,
                destinationStorage,
                storage => storage is LocalFileStorage
                {
                    SupportsSafePublish: true,
                    SupportsSafeSourceReads: true
                },
                journalDirectory: Path.Combine(Path.GetDirectoryName(Path.GetFullPath(resolvedDatabasePath))!, "transfer-checkpoints"),
                getHost: provider.GetRequiredService<IHostStore>().GetAsync);
            return new EventRecordingTransferQueue(
                queue,
                provider.GetRequiredService<IEventLogService>(),
                provider.GetService<TimeProvider>() ?? TimeProvider.System);
        });
        services.AddSingleton<ITransferQueue>(static provider =>
            provider.GetRequiredService<EventRecordingTransferQueue>());
        services.AddSingleton<IRemoteBatchTransferQueue>(static provider =>
            provider.GetRequiredService<EventRecordingTransferQueue>());

        return services;
    }
}
