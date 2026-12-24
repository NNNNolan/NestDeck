using System.Globalization;
using Microsoft.Data.Sqlite;
using NestDeck.Core.Connections;
using NestDeck.Data.Hosts;

namespace NestDeck.Data.Connections;

public sealed class SqliteHostKeyTrustRepository : IHostKeyTrustRepository, IDisposable
{
    private const int SchemaVersion = 1;
    private readonly string _connectionString;
    private readonly SemaphoreSlim _initializationLock = new(1, 1);
    private bool _initialized;
    private int _disposed;

    public SqliteHostKeyTrustRepository(string databasePath)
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
            Pooling = true,
            DefaultTimeout = 5
        }.ToString();
    }

    public string DatabasePath { get; }

    public static SqliteHostKeyTrustRepository CreateDefault()
    {
        return new SqliteHostKeyTrustRepository(SqliteHostStore.GetDefaultDatabasePath());
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _initializationLock.Dispose();
        GC.SuppressFinalize(this);
    }

    public async ValueTask<IReadOnlyList<KeyValuePair<string, HostKeyRecord>>> ListAsync(
        NetworkEndpoint endpoint,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        var canonicalEndpoint = NetworkEndpoint.Create(endpoint.Host, endpoint.Port);
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Algorithm, Sha256Fingerprint
            FROM HostKeyTrust
            WHERE EndpointHost = $host AND EndpointPort = $port
            ORDER BY Algorithm;
            """;
        command.Parameters.AddWithValue("$host", canonicalEndpoint.Host);
        command.Parameters.AddWithValue("$port", canonicalEndpoint.Port);

        var records = new List<KeyValuePair<string, HostKeyRecord>>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var algorithm = HostKeyTrustRules.NormalizeAlgorithm(reader.GetString(0));
            var fingerprint = HostKeyTrustRules.NormalizeFingerprint(reader.GetString(1));
            records.Add(new KeyValuePair<string, HostKeyRecord>(
                algorithm,
                new HostKeyRecord(algorithm, fingerprint)));
        }

        return records;
    }

    public async ValueTask SaveAsync(
        NetworkEndpoint endpoint,
        HostKeyRecord record,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentNullException.ThrowIfNull(record);
        var canonicalEndpoint = NetworkEndpoint.Create(endpoint.Host, endpoint.Port);
        var normalized = HostKeyTrustRules.NormalizeRecord(record);

        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO HostKeyTrust (EndpointHost, EndpointPort, Algorithm, Sha256Fingerprint)
            VALUES ($host, $port, $algorithm, $fingerprint)
            ON CONFLICT (EndpointHost, EndpointPort, Algorithm)
            DO UPDATE SET Sha256Fingerprint = excluded.Sha256Fingerprint;
            """;
        command.Parameters.AddWithValue("$host", canonicalEndpoint.Host);
        command.Parameters.AddWithValue("$port", canonicalEndpoint.Port);
        command.Parameters.AddWithValue("$algorithm", normalized.Algorithm);
        command.Parameters.AddWithValue("$fingerprint", normalized.Sha256Fingerprint);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask RemoveAsync(
        NetworkEndpoint endpoint,
        string algorithm,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        var canonicalEndpoint = NetworkEndpoint.Create(endpoint.Host, endpoint.Port);
        var normalizedAlgorithm = HostKeyTrustRules.NormalizeAlgorithm(algorithm);

        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        using var command = connection.CreateCommand();
        command.CommandText = """
            DELETE FROM HostKeyTrust
            WHERE EndpointHost = $host AND EndpointPort = $port AND Algorithm = $algorithm;
            """;
        command.Parameters.AddWithValue("$host", canonicalEndpoint.Host);
        command.Parameters.AddWithValue("$port", canonicalEndpoint.Port);
        command.Parameters.AddWithValue("$algorithm", normalizedAlgorithm);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask EnsureInitializedAsync(CancellationToken cancellationToken)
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
            versionCommand.CommandText =
                "SELECT Version FROM SchemaMetadata WHERE Component = 'host-key-trust';";
            var versionValue = await versionCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            var version = versionValue is null ? 0 : Convert.ToInt32(versionValue, CultureInfo.InvariantCulture);

            if (version == 0)
            {
                using var migrationCommand = connection.CreateCommand();
                migrationCommand.Transaction = transaction;
                migrationCommand.CommandText = """
                    CREATE TABLE HostKeyTrust (
                        EndpointHost TEXT NOT NULL,
                        EndpointPort INTEGER NOT NULL CHECK (EndpointPort BETWEEN 1 AND 65535),
                        Algorithm TEXT NOT NULL,
                        Sha256Fingerprint TEXT NOT NULL,
                        PRIMARY KEY (EndpointHost, EndpointPort, Algorithm)
                    );
                    """;
                await migrationCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

                using var recordVersionCommand = connection.CreateCommand();
                recordVersionCommand.Transaction = transaction;
                recordVersionCommand.CommandText = """
                    INSERT INTO SchemaMetadata (Component, Version)
                    VALUES ('host-key-trust', $version);
                    """;
                recordVersionCommand.Parameters.AddWithValue("$version", SchemaVersion);
                await recordVersionCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
            else if (version != SchemaVersion)
            {
                throw new InvalidOperationException($"Unsupported host key trust schema version {version}.");
            }

            transaction.Commit();
            _initialized = true;
        }
        finally
        {
            _initializationLock.Release();
        }
    }

    private async ValueTask<SqliteConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA journal_mode = WAL; PRAGMA busy_timeout = 5000;";
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        return connection;
    }
}
