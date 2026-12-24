using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Data.Sqlite;
using NestDeck.Core.Hosts;
using NestDeck.Core.Security;

namespace NestDeck.Data.Hosts;

public sealed partial class SqliteHostStore : IHostStore, IDisposable
{
    private const int SchemaVersion = 14;
    private const string HostGroupPathCollation = "RemoteHostGroupPathOrdinalIgnoreCase";
    private static readonly JsonSerializerOptions HostOptionsJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters =
        {
            new JsonStringEnumConverter<SshAuthenticationMethod>(JsonNamingPolicy.CamelCase, allowIntegerValues: false),
            new JsonStringEnumConverter<SshDefaultEntry>(JsonNamingPolicy.CamelCase, allowIntegerValues: false),
            new JsonStringEnumConverter<SshProxyKind>(JsonNamingPolicy.CamelCase, allowIntegerValues: false),
            new JsonStringEnumConverter<SshTunnelKind>(JsonNamingPolicy.CamelCase, allowIntegerValues: false),
            new JsonStringEnumConverter<RdpGatewayMode>(JsonNamingPolicy.CamelCase, allowIntegerValues: false),
            new JsonStringEnumConverter<TelnetEnterMode>(JsonNamingPolicy.CamelCase, allowIntegerValues: false),
            new JsonStringEnumConverter<TelnetLocalEcho>(JsonNamingPolicy.CamelCase, allowIntegerValues: false),
            new JsonStringEnumConverter<SerialStopBits>(JsonNamingPolicy.CamelCase, allowIntegerValues: false),
            new JsonStringEnumConverter<SerialParity>(JsonNamingPolicy.CamelCase, allowIntegerValues: false),
            new JsonStringEnumConverter<SerialFlowControl>(JsonNamingPolicy.CamelCase, allowIntegerValues: false),
            new JsonStringEnumConverter<SerialEnterMode>(JsonNamingPolicy.CamelCase, allowIntegerValues: false),
            new JsonStringEnumConverter<VncSecurityMode>(JsonNamingPolicy.CamelCase, allowIntegerValues: false),
            new JsonStringEnumConverter<VncEncodingPreference>(JsonNamingPolicy.CamelCase, allowIntegerValues: false)
        }
    };
    private static readonly HostJsonContext HostJson = new(HostOptionsJson);

    private readonly string _connectionString;
    private readonly SemaphoreSlim _initializationLock = new(1, 1);
    private bool _initialized;
    private int _disposed;

    public SqliteHostStore(string databasePath)
    {
        if (string.IsNullOrWhiteSpace(databasePath))
        {
            throw new ArgumentException("A database path is required.", nameof(databasePath));
        }

        DatabasePath = Path.GetFullPath(databasePath);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            ForeignKeys = true,
            Pooling = true,
            DefaultTimeout = 5
        }.ToString();
    }

    public string DatabasePath { get; }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _initializationLock.Dispose();
        GC.SuppressFinalize(this);
    }

    public static string GetDefaultDatabasePath()
    {
        var root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(root))
        {
            throw new InvalidOperationException("The local application data directory is unavailable.");
        }

        return Path.Combine(root, "Remote", "remote.db");
    }

    public async Task<IReadOnlyList<HostProfile>> ListAsync(CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await ReadAllHostsAsync(
            connection,
            transaction: null,
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private static async Task<IReadOnlyList<HostProfile>> ReadAllHostsAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        CancellationToken cancellationToken)
    {
        using var command = connection.CreateCommand();
        if (transaction is not null)
        {
            command.Transaction = transaction;
        }

        command.CommandText = """
            SELECT Id, Name, Address, Port, Username, Protocol, GroupPath, Tags,
                   Notes, IsPinned, LastConnectedUtc, Revision, CredentialReference, PrivateKeyReference,
                   CredentialStrategy, SshOptions, RdpOptions, TelnetOptions, SerialOptions, VncOptions
            FROM HostProfiles
            ORDER BY Id;
            """;

        var hosts = new List<HostProfile>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            hosts.Add(ReadHost(reader));
        }

        return Array.AsReadOnly(hosts.ToArray());
    }

    public async Task<HostProfile?> GetAsync(Guid id, CancellationToken cancellationToken = default)
    {
        if (id == Guid.Empty)
        {
            throw new ArgumentException("Host id is required.", nameof(id));
        }

        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT Id, Name, Address, Port, Username, Protocol, GroupPath, Tags,
                   Notes, IsPinned, LastConnectedUtc, Revision, CredentialReference, PrivateKeyReference,
                   CredentialStrategy, SshOptions, RdpOptions, TelnetOptions, SerialOptions, VncOptions
            FROM HostProfiles
            WHERE Id = $id;
            """;
        command.Parameters.AddWithValue("$id", id.ToString("D"));

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? ReadHost(reader)
            : null;
    }

    public async Task<HostProfile> SaveAsync(HostProfile host, CancellationToken cancellationToken = default)
    {
        var normalized = HostProfileRules.NormalizeOrThrow(host);
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        using var transaction = connection.BeginTransaction(deferred: false);
        var saved = await SaveCoreAsync(
            connection,
            transaction,
            normalized,
            cancellationToken).ConfigureAwait(false);
        transaction.Commit();
        return saved;
    }

    public Task<HostProfile> SaveWithLoginSecretAsync(
        HostProfile host,
        Func<SecretReference, CancellationToken, ValueTask> writeLoginSecret,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(writeLoginSecret);
        return SaveWithSecretsAsync(host, writeLoginSecret, null, cancellationToken);
    }

    public async Task<HostProfile> SaveWithSecretsAsync(
        HostProfile host,
        Func<SecretReference, CancellationToken, ValueTask>? writeLoginSecret,
        Func<SecretReference, CancellationToken, ValueTask>? writeProxySecret,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(host);
        if (writeLoginSecret is not null && host.CredentialStrategy != CredentialStrategy.StoredReference)
        {
            throw new HostValidationException(
                [new HostValidationError("credentialStrategy", "stored-reference-required")]);
        }

        var normalized = HostProfileRules.NormalizeOrThrow(host);
        var writes = new Dictionary<SecretReference, Func<SecretReference, CancellationToken, ValueTask>>();
        if (writeLoginSecret is not null)
        {
            if (!HostSecretReferences.TryGetLogin(normalized, out var login))
            {
                throw new HostValidationException([new("credentialReference", "invalid-login-reference")]);
            }

            writes.Add(login, writeLoginSecret);
        }

        if (writeProxySecret is not null)
        {
            if (!HostSecretReferences.TryGetSshProxy(normalized.Id, normalized.SshOptions.ProxyCredentialReference, out var proxy))
            {
                throw new HostValidationException([new("sshProxyPassword", "invalid")]);
            }

            writes.Add(proxy, writeProxySecret);
        }

        if (writes.Count == 0)
        {
            throw new ArgumentException("At least one credential writer is required.");
        }

        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await ReserveSecretsAsync(normalized.Id, writes.Keys, cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        using var transaction = connection.BeginTransaction(deferred: false);
        foreach (var reference in writes.Keys)
        {
            if (!await IsPendingSecretCleanupAsync(connection, transaction, reference, cancellationToken).ConfigureAwait(false))
            {
                throw new HostSecretReservationLostException(normalized.Id);
            }
        }

        await EnsureSecretsInactiveAsync(connection, transaction, writes.Keys, cancellationToken).ConfigureAwait(false);
        await EnsureRevisionAvailableForSecretCommitAsync(connection, transaction, normalized, cancellationToken)
            .ConfigureAwait(false);
        foreach (var (reference, write) in writes)
        {
            await write(reference, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
        }

        var saved = await SaveCoreAsync(connection, transaction, normalized, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        transaction.Commit();
        return saved;
    }

    public async Task DeleteAsync(Guid id, long expectedRevision, CancellationToken cancellationToken = default)
    {
        if (id == Guid.Empty)
        {
            throw new ArgumentException("Host id is required.", nameof(id));
        }

        if (expectedRevision <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(expectedRevision), "A positive revision is required.");
        }

        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        using var transaction = connection.BeginTransaction(deferred: false);
        var previousReferences = await ReadHostSecretReferencesAsync(
            connection,
            transaction,
            id,
            cancellationToken).ConfigureAwait(false);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "DELETE FROM HostProfiles WHERE Id = $id AND Revision = $revision;";
        command.Parameters.AddWithValue("$id", id.ToString("D"));
        command.Parameters.AddWithValue("$revision", expectedRevision);
        var affected = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        if (affected == 0)
        {
            var currentRevision = await ReadRevisionAsync(
                connection,
                transaction,
                id,
                cancellationToken).ConfigureAwait(false);
            if (!currentRevision.HasValue)
            {
                throw new HostNotFoundException(id);
            }

            throw new HostRevisionConflictException(id, expectedRevision, currentRevision.Value);
        }

        await QueuePendingSecretCleanupsAsync(
            connection,
            transaction,
            previousReferences,
            cancellationToken).ConfigureAwait(false);

        transaction.Commit();
    }

    public Task<SecretCleanupResult> CleanupPendingSecretsAsync(
        ISecretStore secretStore,
        CancellationToken cancellationToken = default) =>
        CleanupPendingSecretsCoreAsync(secretStore, references: null, cancellationToken);

    public Task<SecretCleanupResult> CleanupPendingSecretsAsync(
        ISecretStore secretStore,
        IReadOnlySet<SecretReference> references,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(references);
        return CleanupPendingSecretsCoreAsync(secretStore, references, cancellationToken);
    }

    private async Task<SecretCleanupResult> CleanupPendingSecretsCoreAsync(
        ISecretStore secretStore,
        IReadOnlySet<SecretReference>? references,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(secretStore);
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        using var transaction = connection.BeginTransaction(deferred: false);
        var pending = await ReadPendingSecretCleanupsAsync(
            connection,
            transaction,
            cancellationToken).ConfigureAwait(false);
        if (pending.Count == 0)
        {
            transaction.Commit();
            return SecretCleanupResult.Complete;
        }

        var activeReferences = await ReadAllHostSecretReferencesAsync(
            connection,
            transaction,
            cancellationToken).ConfigureAwait(false);
        var selectedReferences = references?.Select(reference => reference.Value).ToHashSet(StringComparer.Ordinal);
        var failures = new List<SecretCleanupFailure>();
        foreach (var pendingReference in pending)
        {
            if (selectedReferences is not null && !selectedReferences.Contains(pendingReference))
            {
                continue;
            }

            if (!HostSecretReferences.IsHostSecretReference(pendingReference))
            {
                failures.Add(new SecretCleanupFailure(SecretStoreError.Unavailable));
                continue;
            }

            var reference = new SecretReference(pendingReference);
            if (activeReferences.Contains(reference))
            {
                await RemovePendingSecretCleanupAsync(
                    connection,
                    transaction,
                    reference,
                    cancellationToken).ConfigureAwait(false);
                continue;
            }

            try
            {
                await secretStore.DeleteAsync(reference, cancellationToken).ConfigureAwait(false);
            }
            catch (SecretStoreException exception)
            {
                failures.Add(new SecretCleanupFailure(exception.Error));
                continue;
            }

            await RemovePendingSecretCleanupAsync(
                connection,
                transaction,
                reference,
                cancellationToken).ConfigureAwait(false);
        }

        transaction.Commit();
        return failures.Count == 0
            ? SecretCleanupResult.Complete
            : new SecretCleanupResult(failures.Count, failures);
    }

    private async Task EnsureInitializedAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        if (_initialized)
        {
            return;
        }

        await _initializationLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_initialized)
            {
                return;
            }

            var directory = Path.GetDirectoryName(DatabasePath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            using (var foreignKeysOff = connection.CreateCommand())
            {
                foreignKeysOff.CommandText = "PRAGMA foreign_keys = OFF;";
                await foreignKeysOff.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            try
            {
            using var transaction = connection.BeginTransaction();
            using var metadataCommand = connection.CreateCommand();
            metadataCommand.Transaction = transaction;
            metadataCommand.CommandText = """
                CREATE TABLE IF NOT EXISTS SchemaMetadata (
                    Component TEXT NOT NULL PRIMARY KEY,
                    Version INTEGER NOT NULL
                );
                """;
            await metadataCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

            using var versionCommand = connection.CreateCommand();
            versionCommand.Transaction = transaction;
            versionCommand.CommandText = "SELECT Version FROM SchemaMetadata WHERE Component = 'hosts';";
            var versionValue = await versionCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            var version = versionValue is null ? 0 : Convert.ToInt32(versionValue, CultureInfo.InvariantCulture);

            if (version == 0)
            {
                using var migrationCommand = connection.CreateCommand();
                migrationCommand.Transaction = transaction;
                migrationCommand.CommandText = """
                    CREATE TABLE HostProfiles (
                        Id TEXT NOT NULL PRIMARY KEY,
                        Name TEXT NOT NULL,
                        Address TEXT NOT NULL,
                        Port INTEGER NOT NULL CHECK (Port BETWEEN 1 AND 65535),
                        Username TEXT NOT NULL,
                        Protocol INTEGER NOT NULL CHECK (Protocol IN (1, 2, 3, 4, 5, 6)),
                        GroupPath TEXT NOT NULL,
                        Tags TEXT NOT NULL,
                        Notes TEXT NOT NULL,
                        IsPinned INTEGER NOT NULL CHECK (IsPinned IN (0, 1)),
                        LastConnectedUtc TEXT NULL,
                        Revision INTEGER NOT NULL CHECK (Revision >= 1),
                        CredentialReference TEXT NULL,
                        PrivateKeyReference TEXT NULL,
                        CredentialStrategy INTEGER NOT NULL DEFAULT 1
                            CHECK (CredentialStrategy IN (1, 2)),
                        SshOptions TEXT NOT NULL DEFAULT '{}',
                        RdpOptions TEXT NOT NULL DEFAULT '{}',
                        TelnetOptions TEXT NOT NULL DEFAULT '{}',
                        SerialOptions TEXT NOT NULL DEFAULT '{}',
                        VncOptions TEXT NOT NULL DEFAULT '{}'
                    );

                    CREATE TABLE PendingSecretCleanups (
                        Reference TEXT NOT NULL PRIMARY KEY,
                        CreatedUtc TEXT NOT NULL
                    );
                    """;
                await migrationCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
            else if (version == 1)
            {
                using var migrationCommand = connection.CreateCommand();
                migrationCommand.Transaction = transaction;
                migrationCommand.CommandText = """
                    ALTER TABLE HostProfiles
                        ADD COLUMN CredentialStrategy INTEGER NOT NULL DEFAULT 1
                            CHECK (CredentialStrategy IN (1, 2));
                    ALTER TABLE HostProfiles
                        ADD COLUMN SshOptions TEXT NOT NULL DEFAULT '{}';
                    ALTER TABLE HostProfiles
                        ADD COLUMN RdpOptions TEXT NOT NULL DEFAULT '{}';

                    CREATE TABLE PendingSecretCleanups (
                        Reference TEXT NOT NULL PRIMARY KEY,
                        CreatedUtc TEXT NOT NULL
                    );
                    """;
                await migrationCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
            else if (version == 2)
            {
                using var migrationCommand = connection.CreateCommand();
                migrationCommand.Transaction = transaction;
                migrationCommand.CommandText = """
                    CREATE TABLE PendingSecretCleanups (
                        Reference TEXT NOT NULL PRIMARY KEY,
                        CreatedUtc TEXT NOT NULL
                    );
                    """;
                await migrationCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
            else if (version is < 3 or > SchemaVersion)
            {
                throw new InvalidOperationException($"Unsupported host database schema version {version}.");
            }

            if (version < 4)
            {
                using var migrationCommand = connection.CreateCommand();
                migrationCommand.Transaction = transaction;
                migrationCommand.CommandText = """
                    CREATE TABLE ImportSourceBindings (
                        Format INTEGER NOT NULL,
                        RecordId TEXT NOT NULL,
                        HostId TEXT NOT NULL,
                        PRIMARY KEY (Format, RecordId),
                        FOREIGN KEY (HostId) REFERENCES HostProfiles(Id) ON DELETE CASCADE
                    );

                    CREATE INDEX IX_ImportSourceBindings_HostId
                    ON ImportSourceBindings (HostId);
                    """;
                await migrationCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            if (version < 5)
            {
                using var migrationCommand = connection.CreateCommand();
                migrationCommand.Transaction = transaction;
                migrationCommand.CommandText = """
                    CREATE TABLE EventLog (
                        Id INTEGER PRIMARY KEY AUTOINCREMENT,
                        OccurredUtcTicks INTEGER NOT NULL,
                        Protocol INTEGER NOT NULL CHECK (Protocol IN (1, 2, 3, 4, 5, 6, 7)),
                        Category INTEGER NOT NULL CHECK (Category IN (1, 2, 3, 4, 5, 6)),
                        Stage INTEGER NOT NULL CHECK (Stage IN (1, 2, 3, 4, 5)),
                        FailureReason INTEGER NULL
                            CHECK (FailureReason IS NULL OR FailureReason BETWEEN 1 AND 10),
                        HostId TEXT NULL,
                        SessionId TEXT NULL,
                        TaskId TEXT NULL
                    );

                    CREATE INDEX IX_EventLog_OccurredUtc_Protocol
                    ON EventLog (OccurredUtcTicks DESC, Protocol, Id DESC);

                    CREATE INDEX IX_EventLog_HostId_OccurredUtc
                    ON EventLog (HostId, OccurredUtcTicks DESC, Id DESC);
                    """;
                await migrationCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            if (version < 6)
            {
                using var migrationCommand = connection.CreateCommand();
                migrationCommand.Transaction = transaction;
                migrationCommand.CommandText = """
                    CREATE TABLE AiHistory (
                        ConversationId TEXT NOT NULL PRIMARY KEY,
                        SessionId TEXT NULL,
                        HostId TEXT NULL,
                        Protocol INTEGER NULL CHECK (Protocol IS NULL OR Protocol IN (1, 2, 3, 4, 5, 6)),
                        Title TEXT NOT NULL,
                        LastActivityUtcTicks INTEGER NOT NULL,
                        IsDeleted INTEGER NOT NULL DEFAULT 0 CHECK (IsDeleted IN (0, 1))
                    );

                    CREATE INDEX IX_AiHistory_Active_LastActivity
                    ON AiHistory (LastActivityUtcTicks DESC, ConversationId ASC)
                    WHERE IsDeleted = 0;

                    CREATE INDEX IX_AiHistory_Session_LastActivity
                    ON AiHistory (SessionId, LastActivityUtcTicks DESC, ConversationId ASC)
                    WHERE IsDeleted = 0;

                    CREATE TABLE AiHistoryMessages (
                        ConversationId TEXT NOT NULL,
                        Sequence INTEGER NOT NULL CHECK (Sequence >= 0),
                        Role INTEGER NOT NULL CHECK (Role IN (0, 1)),
                        Content TEXT NOT NULL,
                        PRIMARY KEY (ConversationId, Sequence),
                        FOREIGN KEY (ConversationId) REFERENCES AiHistory(ConversationId)
                            ON DELETE CASCADE
                    );
                    """;
                await migrationCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            if (version < 7)
            {
                using var migrationCommand = connection.CreateCommand();
                migrationCommand.Transaction = transaction;
                migrationCommand.CommandText = """
                    CREATE TABLE PublicDescriptionTranslations (
                        CacheKey TEXT NOT NULL PRIMARY KEY,
                        Translation TEXT NOT NULL
                    );
                    """;
                await migrationCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            if (version < 9)
            {
                using var migrationCommand = connection.CreateCommand();
                migrationCommand.Transaction = transaction;
                migrationCommand.CommandText = """
                    CREATE TABLE AiHistorySshActions (
                        ConversationId TEXT NOT NULL,
                        Sequence INTEGER NOT NULL CHECK (Sequence >= 0),
                        Id TEXT NOT NULL,
                        MessageSequence INTEGER NOT NULL CHECK (MessageSequence >= 0),
                        Kind INTEGER NOT NULL CHECK (Kind BETWEEN 0 AND 4),
                        ToolTarget TEXT NOT NULL,
                        TargetIdentity TEXT NOT NULL,
                        Label TEXT NOT NULL,
                        Input TEXT NOT NULL,
                        SessionId TEXT NOT NULL,
                        HostId TEXT NOT NULL,
                        Generation INTEGER NOT NULL,
                        PaneId TEXT NOT NULL,
                        Host TEXT NOT NULL,
                        Account TEXT NOT NULL,
                        WorkingDirectory TEXT NOT NULL,
                        Name TEXT NULL,
                        Command TEXT NULL,
                        TimeoutSeconds INTEGER NULL,
                        Purpose TEXT NULL,
                        Impact TEXT NOT NULL,
                        CreatedAtUtcTicks INTEGER NOT NULL,
                        Status INTEGER NOT NULL CHECK (Status BETWEEN 0 AND 7),
                        Summary TEXT NOT NULL,
                        Output TEXT NULL,
                        CanUseResult INTEGER NOT NULL CHECK (CanUseResult IN (0, 1)),
                        PRIMARY KEY (ConversationId, Sequence),
                        UNIQUE (ConversationId, Id),
                        FOREIGN KEY (ConversationId) REFERENCES AiHistory(ConversationId)
                            ON DELETE CASCADE
                    );

                    CREATE TABLE AiHistorySshPermissions (
                        ConversationId TEXT NOT NULL,
                        PermissionHash TEXT NOT NULL,
                        PRIMARY KEY (ConversationId, PermissionHash),
                        FOREIGN KEY (ConversationId) REFERENCES AiHistory(ConversationId)
                            ON DELETE CASCADE
                    );
                    """;
                await migrationCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            if (version < 10)
            {
                using var migrationCommand = connection.CreateCommand();
                migrationCommand.Transaction = transaction;
                migrationCommand.CommandText = $"""
                    CREATE TABLE IF NOT EXISTS HostGroups (
                        Path TEXT NOT NULL COLLATE {HostGroupPathCollation} PRIMARY KEY
                    );
                    """;
                await migrationCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                await BackfillHostGroupsAsync(
                        connection,
                        transaction,
                        cancellationToken)
                    .ConfigureAwait(false);
            }

            if (version < 11)
            {
                using var migrationCommand = connection.CreateCommand();
                migrationCommand.Transaction = transaction;
                migrationCommand.CommandText = "ALTER TABLE HostGroups ADD COLUMN SortOrder INTEGER;";
                await migrationCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            if (version is > 0 and < 12)
            {
                using var migrationCommand = connection.CreateCommand();
                migrationCommand.Transaction = transaction;
                migrationCommand.CommandText = """
                    ALTER TABLE HostProfiles ADD COLUMN TelnetOptions TEXT NOT NULL DEFAULT '{}';
                    ALTER TABLE HostProfiles ADD COLUMN SerialOptions TEXT NOT NULL DEFAULT '{}';
                    ALTER TABLE HostProfiles ADD COLUMN VncOptions TEXT NOT NULL DEFAULT '{}';
                    """;
                await migrationCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            if (version is > 0 and < 14)
            {
                using var migrationCommand = connection.CreateCommand();
                migrationCommand.Transaction = transaction;
                migrationCommand.CommandText = """
                    CREATE TABLE HostProfiles_Next (
                        Id TEXT NOT NULL PRIMARY KEY,
                        Name TEXT NOT NULL,
                        Address TEXT NOT NULL,
                        Port INTEGER NOT NULL CHECK (Port BETWEEN 1 AND 65535),
                        Username TEXT NOT NULL,
                        Protocol INTEGER NOT NULL CHECK (Protocol IN (1, 2, 3, 4, 5, 6)),
                        GroupPath TEXT NOT NULL,
                        Tags TEXT NOT NULL,
                        Notes TEXT NOT NULL,
                        IsPinned INTEGER NOT NULL CHECK (IsPinned IN (0, 1)),
                        LastConnectedUtc TEXT NULL,
                        Revision INTEGER NOT NULL CHECK (Revision >= 1),
                        CredentialReference TEXT NULL,
                        PrivateKeyReference TEXT NULL,
                        CredentialStrategy INTEGER NOT NULL DEFAULT 1
                            CHECK (CredentialStrategy IN (1, 2)),
                        SshOptions TEXT NOT NULL DEFAULT '{}',
                        RdpOptions TEXT NOT NULL DEFAULT '{}',
                        TelnetOptions TEXT NOT NULL DEFAULT '{}',
                        SerialOptions TEXT NOT NULL DEFAULT '{}',
                        VncOptions TEXT NOT NULL DEFAULT '{}'
                    );

                    INSERT INTO HostProfiles_Next (
                        Id, Name, Address, Port, Username, Protocol, GroupPath, Tags,
                        Notes, IsPinned, LastConnectedUtc, Revision, CredentialReference, PrivateKeyReference,
                        CredentialStrategy, SshOptions, RdpOptions, TelnetOptions, SerialOptions, VncOptions)
                    SELECT Id, Name, Address, Port, Username, Protocol, GroupPath, Tags,
                           Notes, IsPinned, LastConnectedUtc, Revision, CredentialReference, PrivateKeyReference,
                           CredentialStrategy, SshOptions, RdpOptions, TelnetOptions, SerialOptions, VncOptions
                    FROM HostProfiles;

                    DROP TABLE HostProfiles;
                    ALTER TABLE HostProfiles_Next RENAME TO HostProfiles;
                    """;
                await migrationCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            if (version is >= 5 and < 14 &&
                await TableExistsAsync(
                        connection,
                        transaction,
                        "EventLog",
                        cancellationToken)
                    .ConfigureAwait(false))
            {
                using var migrationCommand = connection.CreateCommand();
                migrationCommand.Transaction = transaction;
                migrationCommand.CommandText = """
                    CREATE TABLE EventLog_Next (
                        Id INTEGER PRIMARY KEY AUTOINCREMENT,
                        OccurredUtcTicks INTEGER NOT NULL,
                        Protocol INTEGER NOT NULL CHECK (Protocol IN (1, 2, 3, 4, 5, 6, 7)),
                        Category INTEGER NOT NULL CHECK (Category IN (1, 2, 3, 4, 5, 6)),
                        Stage INTEGER NOT NULL CHECK (Stage IN (1, 2, 3, 4, 5)),
                        FailureReason INTEGER NULL
                            CHECK (FailureReason IS NULL OR FailureReason BETWEEN 1 AND 10),
                        HostId TEXT NULL,
                        SessionId TEXT NULL,
                        TaskId TEXT NULL
                    );

                    INSERT INTO EventLog_Next (
                        Id, OccurredUtcTicks, Protocol, Category, Stage, FailureReason,
                        HostId, SessionId, TaskId)
                    SELECT Id, OccurredUtcTicks, Protocol, Category, Stage, FailureReason,
                           HostId, SessionId, TaskId
                    FROM EventLog;

                    DROP TABLE EventLog;
                    ALTER TABLE EventLog_Next RENAME TO EventLog;

                    CREATE INDEX IX_EventLog_OccurredUtc_Protocol
                    ON EventLog (OccurredUtcTicks DESC, Protocol, Id DESC);

                    CREATE INDEX IX_EventLog_HostId_OccurredUtc
                    ON EventLog (HostId, OccurredUtcTicks DESC, Id DESC);
                    """;
                await migrationCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            if (version is >= 6 and < 14 &&
                await TableExistsAsync(
                        connection,
                        transaction,
                        "AiHistory",
                        cancellationToken)
                    .ConfigureAwait(false))
            {
                using var migrationCommand = connection.CreateCommand();
                migrationCommand.Transaction = transaction;
                migrationCommand.CommandText = """
                    CREATE TABLE AiHistory_Next (
                        ConversationId TEXT NOT NULL PRIMARY KEY,
                        SessionId TEXT NULL,
                        HostId TEXT NULL,
                        Protocol INTEGER NULL
                            CHECK (Protocol IS NULL OR Protocol IN (1, 2, 3, 4, 5, 6)),
                        Title TEXT NOT NULL,
                        LastActivityUtcTicks INTEGER NOT NULL,
                        IsDeleted INTEGER NOT NULL DEFAULT 0 CHECK (IsDeleted IN (0, 1))
                    );

                    INSERT INTO AiHistory_Next (
                        ConversationId, SessionId, HostId, Protocol, Title,
                        LastActivityUtcTicks, IsDeleted)
                    SELECT ConversationId, SessionId, HostId, Protocol, Title,
                           LastActivityUtcTicks, IsDeleted
                    FROM AiHistory;

                    DROP TABLE AiHistory;
                    ALTER TABLE AiHistory_Next RENAME TO AiHistory;

                    CREATE INDEX IX_AiHistory_Active_LastActivity
                    ON AiHistory (LastActivityUtcTicks DESC, ConversationId ASC)
                    WHERE IsDeleted = 0;

                    CREATE INDEX IX_AiHistory_Session_LastActivity
                    ON AiHistory (SessionId, LastActivityUtcTicks DESC, ConversationId ASC)
                    WHERE IsDeleted = 0;
                    """;
                await migrationCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            if (version < SchemaVersion)
            {
                using var recordVersionCommand = connection.CreateCommand();
                recordVersionCommand.Transaction = transaction;
                recordVersionCommand.CommandText = """
                    INSERT INTO SchemaMetadata (Component, Version)
                    VALUES ('hosts', $version)
                    ON CONFLICT(Component) DO UPDATE SET Version = excluded.Version;
                    """;
                recordVersionCommand.Parameters.AddWithValue("$version", SchemaVersion);
                await recordVersionCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            transaction.Commit();
            }
            finally
            {
                using var foreignKeysOn = connection.CreateCommand();
                foreignKeysOn.CommandText = "PRAGMA foreign_keys = ON;";
                await foreignKeysOn.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
            }

            _initialized = true;
        }
        finally
        {
            _initializationLock.Release();
        }
    }

    private async Task<SqliteConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        connection.CreateCollation(
            HostGroupPathCollation,
            (left, right) => StringComparer.OrdinalIgnoreCase.Compare(left, right));

        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA journal_mode = WAL; PRAGMA busy_timeout = 5000;";
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        return connection;
    }

    private static async Task<bool> TableExistsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string tableName,
        CancellationToken cancellationToken)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT 1
            FROM sqlite_master
            WHERE type = 'table' AND name = $name
            LIMIT 1;
            """;
        command.Parameters.AddWithValue("$name", tableName);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)
            is not null;
    }

    private async Task ReserveSecretsAsync(
        Guid hostId,
        IReadOnlyCollection<SecretReference> references,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        using var transaction = connection.BeginTransaction(deferred: false);
        await EnsureSecretsInactiveAsync(connection, transaction, references, cancellationToken).ConfigureAwait(false);
        foreach (var reference in references)
        {
            await AddPendingSecretReservationAsync(connection, transaction, hostId, reference, cancellationToken)
                .ConfigureAwait(false);
        }

        transaction.Commit();
    }

    private static async Task AddPendingSecretReservationAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        Guid hostId,
        SecretReference reference,
        CancellationToken cancellationToken)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO PendingSecretCleanups (Reference, CreatedUtc)
            VALUES ($reference, $createdUtc);
            """;
        command.Parameters.AddWithValue("$reference", reference.Value);
        command.Parameters.AddWithValue(
            "$createdUtc",
            DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        int affected;
        try
        {
            affected = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (SqliteException exception) when (exception.SqliteErrorCode == 19)
        {
            throw new HostSecretReservationLostException(hostId);
        }

        if (affected != 1)
        {
            throw new HostSecretReservationLostException(hostId);
        }
    }

    private static async Task<bool> IsPendingSecretCleanupAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        SecretReference reference,
        CancellationToken cancellationToken)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT 1
            FROM PendingSecretCleanups
            WHERE Reference = $reference;
            """;
        command.Parameters.AddWithValue("$reference", reference.Value);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not null;
    }

    private static async Task EnsureSecretsInactiveAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        IReadOnlyCollection<SecretReference> references,
        CancellationToken cancellationToken)
    {
        var active = await ReadAllHostSecretReferencesAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        if (active.Overlaps(references))
        {
            throw new HostValidationException([new("credentialReference", "active-reference")]);
        }
    }

    private static async Task EnsureRevisionAvailableForSecretCommitAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        HostProfile host,
        CancellationToken cancellationToken)
    {
        var currentRevision = await ReadRevisionAsync(
            connection,
            transaction,
            host.Id,
            cancellationToken).ConfigureAwait(false);
        if (host.Revision == 0)
        {
            if (currentRevision.HasValue)
            {
                throw new HostRevisionConflictException(host.Id, 0, currentRevision.Value);
            }

            return;
        }

        if (!currentRevision.HasValue)
        {
            throw new HostNotFoundException(host.Id);
        }

        if (currentRevision.Value != host.Revision)
        {
            throw new HostRevisionConflictException(host.Id, host.Revision, currentRevision.Value);
        }
    }

    private static async Task<HostProfile> SaveCoreAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        HostProfile normalized,
        CancellationToken cancellationToken)
    {
        await EnsureGroupPathAsync(
                connection,
                transaction,
                normalized.GroupPath,
                cancellationToken)
            .ConfigureAwait(false);
        var nextRevision = normalized.Revision + 1;
        HashSet<SecretReference> previousReferences = normalized.Revision == 0
            ? []
            : await ReadHostSecretReferencesAsync(
                connection,
                transaction,
                normalized.Id,
                cancellationToken).ConfigureAwait(false);
        var affected = normalized.Revision == 0
            ? await InsertAsync(connection, transaction, normalized, nextRevision, cancellationToken).ConfigureAwait(false)
            : await UpdateAsync(connection, transaction, normalized, cancellationToken).ConfigureAwait(false);

        if (affected == 0)
        {
            var currentRevision = await ReadRevisionAsync(
                connection,
                transaction,
                normalized.Id,
                cancellationToken).ConfigureAwait(false);
            if (!currentRevision.HasValue)
            {
                throw new HostNotFoundException(normalized.Id);
            }

            throw new HostRevisionConflictException(normalized.Id, normalized.Revision, currentRevision.Value);
        }

        var currentReferences = GetHostSecretReferences(normalized);
        await RemovePendingSecretCleanupsAsync(
            connection,
            transaction,
            currentReferences,
            cancellationToken).ConfigureAwait(false);
        await QueuePendingSecretCleanupsAsync(
            connection,
            transaction,
            previousReferences.Except(currentReferences),
            cancellationToken).ConfigureAwait(false);

        return normalized with { Revision = nextRevision };
    }

    private static async Task<int> InsertAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        HostProfile host,
        long revision,
        CancellationToken cancellationToken)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO HostProfiles (
                Id, Name, Address, Port, Username, Protocol, GroupPath, Tags,
                Notes, IsPinned, LastConnectedUtc, Revision, CredentialReference, PrivateKeyReference,
                CredentialStrategy, SshOptions, RdpOptions, TelnetOptions, SerialOptions, VncOptions)
            VALUES (
                $id, $name, $address, $port, $username, $protocol, $groupPath, $tags,
                $notes, $isPinned, $lastConnectedUtc, $revision, $credentialReference, $privateKeyReference,
                $credentialStrategy, $sshOptions, $rdpOptions, $telnetOptions, $serialOptions, $vncOptions);
            """;
        AddHostParameters(command, host, revision);
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<int> UpdateAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        HostProfile host,
        CancellationToken cancellationToken)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE HostProfiles
            SET Name = $name,
                Address = $address,
                Port = $port,
                Username = $username,
                Protocol = $protocol,
                GroupPath = $groupPath,
                Tags = $tags,
                Notes = $notes,
                IsPinned = $isPinned,
                LastConnectedUtc = $lastConnectedUtc,
                Revision = Revision + 1,
                CredentialReference = $credentialReference,
                PrivateKeyReference = $privateKeyReference,
                CredentialStrategy = $credentialStrategy,
                SshOptions = $sshOptions,
                RdpOptions = $rdpOptions,
                TelnetOptions = $telnetOptions,
                SerialOptions = $serialOptions,
                VncOptions = $vncOptions
            WHERE Id = $id AND Revision = $revision;
            """;
        AddHostParameters(command, host, host.Revision);
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static HashSet<SecretReference> GetHostSecretReferences(HostProfile host)
    {
        return GetHostSecretReferences(
            host.Id,
            host.Protocol,
            host.CredentialReference,
            host.SshOptions?.PrivateKeyPassphraseReference,
            host.SshOptions?.ProxyCredentialReference,
            host.RdpOptions?.GatewayCredentialReference);
    }

    private static HashSet<SecretReference> GetHostSecretReferences(
        Guid hostId,
        ConnectionProtocol protocol,
        string? credentialReference,
        string? privateKeyPassphraseReference,
        string? proxyCredentialReference,
        string? gatewayCredentialReference)
    {
        var references = new HashSet<SecretReference>();
        if (protocol == ConnectionProtocol.Ssh)
        {
            if (HostSecretReferences.TryGetSshLogin(hostId, credentialReference, out var login))
            {
                references.Add(login);
            }

            if (HostSecretReferences.TryGetSshPrivateKeyPassphrase(
                    hostId,
                    privateKeyPassphraseReference,
                    out var passphrase))
            {
                references.Add(passphrase);
            }

            if (HostSecretReferences.TryGetSshProxy(hostId, proxyCredentialReference, out var proxy))
            {
                references.Add(proxy);
            }
        }
        else if (protocol == ConnectionProtocol.Rdp &&
                 HostSecretReferences.TryGetRdpLogin(hostId, credentialReference, out var rdpLogin))
        {
            references.Add(rdpLogin);
        }
        else if (protocol == ConnectionProtocol.Vnc &&
                 HostSecretReferences.TryGetVncLogin(hostId, credentialReference, out var vncLogin))
        {
            references.Add(vncLogin);
        }

        if (HostSecretReferences.TryGetRdpGateway(
                hostId,
                gatewayCredentialReference,
                out var gateway))
        {
            references.Add(gateway);
        }

        return references;
    }

    private static void AddReferencedHostSecrets(
        HashSet<SecretReference> references,
        params ReadOnlySpan<string?> values)
    {
        foreach (var value in values)
        {
            if (HostSecretReferences.IsHostSecretReference(value))
            {
                references.Add(new SecretReference(value!));
            }
        }
    }

    private static async Task<HashSet<SecretReference>> ReadHostSecretReferencesAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        Guid hostId,
        CancellationToken cancellationToken)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT Id, Protocol, CredentialReference, SshOptions, RdpOptions
            FROM HostProfiles
            WHERE Id = $id;
            """;
        command.Parameters.AddWithValue("$id", hostId.ToString("D"));

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return [];
        }

        var credentialOrdinal = reader.GetOrdinal("CredentialReference");
        var sshOptions = ReadOptions(reader, "SshOptions", HostJson.SshOptions);
        var rdpOptions = ReadOptions(reader, "RdpOptions", HostJson.RdpOptions);
        return GetHostSecretReferences(
            Guid.Parse(reader.GetString(reader.GetOrdinal("Id"))),
            (ConnectionProtocol)reader.GetInt32(reader.GetOrdinal("Protocol")),
            reader.IsDBNull(credentialOrdinal) ? null : reader.GetString(credentialOrdinal),
            sshOptions.PrivateKeyPassphraseReference,
            sshOptions.ProxyCredentialReference,
            rdpOptions.GatewayCredentialReference);
    }

    private static async Task<HashSet<SecretReference>> ReadAllHostSecretReferencesAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT Id, Protocol, CredentialReference, SshOptions, RdpOptions
            FROM HostProfiles;
            """;

        var references = new HashSet<SecretReference>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var credentialOrdinal = reader.GetOrdinal("CredentialReference");
            var sshOptions = ReadOptions(reader, "SshOptions", HostJson.SshOptions);
            var rdpOptions = ReadOptions(reader, "RdpOptions", HostJson.RdpOptions);
            AddReferencedHostSecrets(
                references,
                reader.IsDBNull(credentialOrdinal) ? null : reader.GetString(credentialOrdinal),
                sshOptions.PrivateKeyPassphraseReference,
                sshOptions.ProxyCredentialReference,
                rdpOptions.GatewayCredentialReference);
        }

        return references;
    }

    private static async Task<List<string>> ReadPendingSecretCleanupsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT Reference
            FROM PendingSecretCleanups
            ORDER BY CreatedUtc, Reference;
            """;

        var references = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            references.Add(reader.GetString(0));
        }

        return references;
    }

    private static async Task QueuePendingSecretCleanupsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        IEnumerable<SecretReference> references,
        CancellationToken cancellationToken)
    {
        foreach (var reference in references.Distinct())
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT OR IGNORE INTO PendingSecretCleanups (Reference, CreatedUtc)
                VALUES ($reference, $createdUtc);
                """;
            command.Parameters.AddWithValue("$reference", reference.Value);
            command.Parameters.AddWithValue(
                "$createdUtc",
                DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task RemovePendingSecretCleanupsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        IEnumerable<SecretReference> references,
        CancellationToken cancellationToken)
    {
        foreach (var reference in references.Distinct())
        {
            await RemovePendingSecretCleanupAsync(
                connection,
                transaction,
                reference,
                cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task RemovePendingSecretCleanupAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        SecretReference reference,
        CancellationToken cancellationToken)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "DELETE FROM PendingSecretCleanups WHERE Reference = $reference;";
        command.Parameters.AddWithValue("$reference", reference.Value);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static void AddHostParameters(SqliteCommand command, HostProfile host, long revision)
    {
        command.Parameters.AddWithValue("$id", host.Id.ToString("D"));
        command.Parameters.AddWithValue("$name", host.Name);
        command.Parameters.AddWithValue("$address", host.Address);
        command.Parameters.AddWithValue("$port", host.Port);
        command.Parameters.AddWithValue("$username", host.Username);
        command.Parameters.AddWithValue("$protocol", (int)host.Protocol);
        command.Parameters.AddWithValue("$groupPath", host.GroupPath);
        command.Parameters.AddWithValue("$tags", JsonSerializer.Serialize(host.Tags, HostJson.IReadOnlyListString));
        command.Parameters.AddWithValue("$notes", host.Notes);
        command.Parameters.AddWithValue("$isPinned", host.IsPinned ? 1 : 0);
        command.Parameters.AddWithValue(
            "$lastConnectedUtc",
            host.LastConnectedUtc.HasValue
                ? host.LastConnectedUtc.Value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)
                : DBNull.Value);
        command.Parameters.AddWithValue("$revision", revision);
        command.Parameters.AddWithValue(
            "$credentialReference",
            host.CredentialReference is null ? DBNull.Value : host.CredentialReference);
        command.Parameters.AddWithValue(
            "$privateKeyReference",
            host.PrivateKeyReference is null ? DBNull.Value : host.PrivateKeyReference);
        command.Parameters.AddWithValue("$credentialStrategy", (int)host.CredentialStrategy);
        command.Parameters.AddWithValue(
            "$sshOptions",
            JsonSerializer.Serialize(host.SshOptions, HostJson.SshOptions));
        command.Parameters.AddWithValue(
            "$rdpOptions",
            JsonSerializer.Serialize(host.RdpOptions, HostJson.RdpOptions));
        command.Parameters.AddWithValue(
            "$telnetOptions",
            JsonSerializer.Serialize(host.TelnetOptions, HostJson.TelnetOptions));
        command.Parameters.AddWithValue(
            "$serialOptions",
            JsonSerializer.Serialize(host.SerialOptions, HostJson.SerialOptions));
        command.Parameters.AddWithValue(
            "$vncOptions",
            JsonSerializer.Serialize(host.VncOptions, HostJson.VncOptions));
    }

    private static HostProfile ReadHost(DbDataReader reader)
    {
        var tagsJson = reader.GetString(reader.GetOrdinal("Tags"));
        var tags = JsonSerializer.Deserialize(tagsJson, HostJson.ListString)
            ?? throw new JsonException("Host tags cannot be null.");
        var lastConnectedOrdinal = reader.GetOrdinal("LastConnectedUtc");
        var lastConnected = reader.IsDBNull(lastConnectedOrdinal)
            ? (DateTimeOffset?)null
            : DateTimeOffset.Parse(
                reader.GetString(lastConnectedOrdinal),
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind);
        var credentialOrdinal = reader.GetOrdinal("CredentialReference");
        var privateKeyOrdinal = reader.GetOrdinal("PrivateKeyReference");
        var sshOptions = ReadOptions(reader, "SshOptions", HostJson.SshOptions);
        var rdpOptions = ReadOptions(reader, "RdpOptions", HostJson.RdpOptions);
        var telnetOptions = ReadOptions(reader, "TelnetOptions", HostJson.TelnetOptions);
        var serialOptions = ReadOptions(reader, "SerialOptions", HostJson.SerialOptions);
        var vncOptions = ReadOptions(reader, "VncOptions", HostJson.VncOptions);

        return new HostProfile
        {
            Id = Guid.Parse(reader.GetString(reader.GetOrdinal("Id"))),
            Name = reader.GetString(reader.GetOrdinal("Name")),
            Address = reader.GetString(reader.GetOrdinal("Address")),
            Port = reader.GetInt32(reader.GetOrdinal("Port")),
            Username = reader.GetString(reader.GetOrdinal("Username")),
            Protocol = (ConnectionProtocol)reader.GetInt32(reader.GetOrdinal("Protocol")),
            GroupPath = reader.GetString(reader.GetOrdinal("GroupPath")),
            Tags = Array.AsReadOnly(tags.ToArray()),
            Notes = reader.GetString(reader.GetOrdinal("Notes")),
            IsPinned = reader.GetInt32(reader.GetOrdinal("IsPinned")) != 0,
            LastConnectedUtc = lastConnected,
            Revision = reader.GetInt64(reader.GetOrdinal("Revision")),
            CredentialStrategy = (CredentialStrategy)reader.GetInt32(reader.GetOrdinal("CredentialStrategy")),
            CredentialReference = reader.IsDBNull(credentialOrdinal)
                ? null
                : reader.GetString(credentialOrdinal),
            PrivateKeyReference = reader.IsDBNull(privateKeyOrdinal)
                ? null
                : reader.GetString(privateKeyOrdinal),
            SshOptions = sshOptions,
            RdpOptions = rdpOptions,
            TelnetOptions = telnetOptions,
            SerialOptions = serialOptions,
            VncOptions = vncOptions
        };
    }

    private static T ReadOptions<T>(DbDataReader reader, string column, JsonTypeInfo<T> typeInfo)
        where T : class
    {
        var json = reader.GetString(reader.GetOrdinal(column));
        return JsonSerializer.Deserialize(json, typeInfo)
            ?? throw new JsonException($"Host option column '{column}' cannot be null.");
    }

    private static async Task<long?> ReadRevisionAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        Guid id,
        CancellationToken cancellationToken)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT Revision FROM HostProfiles WHERE Id = $id;";
        command.Parameters.AddWithValue("$id", id.ToString("D"));
        var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return value is null ? null : Convert.ToInt64(value, CultureInfo.InvariantCulture);
    }
}
