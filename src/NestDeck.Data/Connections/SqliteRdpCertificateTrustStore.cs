using Microsoft.Data.Sqlite;
using NestDeck.Core.Connections;
using NestDeck.Data.Hosts;

namespace NestDeck.Data.Connections;

public sealed class SqliteRdpCertificateTrustStore : IRdpCertificateTrustStore, IDisposable
{
    private const int SchemaVersion = 1;
    private readonly string _connectionString;
    private readonly SemaphoreSlim _initializationLock = new(1, 1);
    private bool _initialized;
    private int _disposed;

    public SqliteRdpCertificateTrustStore(string databasePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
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

    public static SqliteRdpCertificateTrustStore CreateDefault() =>
        new(SqliteHostStore.GetDefaultDatabasePath());

    public async ValueTask<string?> FindFingerprintAsync(
        NetworkEndpoint endpoint,
        RdpCertificateTarget target,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        var canonicalEndpoint = NetworkEndpoint.Create(endpoint.Host, endpoint.Port);
        RdpCertificateTrustRules.ValidateTarget(target);
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Sha256Fingerprint
            FROM RdpCertificateTrust
            WHERE EndpointHost = $host AND EndpointPort = $port AND CertificateTarget = $target;
            """;
        command.Parameters.AddWithValue("$host", canonicalEndpoint.Host);
        command.Parameters.AddWithValue("$port", canonicalEndpoint.Port);
        command.Parameters.AddWithValue("$target", (int)target);
        var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return value is null ? null : RdpCertificateTrustRules.NormalizeFingerprint((string)value);
    }

    public async ValueTask<bool> TryRememberAsync(
        NetworkEndpoint endpoint,
        RdpCertificateTarget target,
        string? expectedFingerprint,
        string fingerprint,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        var canonicalEndpoint = NetworkEndpoint.Create(endpoint.Host, endpoint.Port);
        RdpCertificateTrustRules.ValidateTarget(target);
        var canonicalFingerprint = RdpCertificateTrustRules.NormalizeFingerprint(fingerprint);
        var canonicalExpected = expectedFingerprint is null
            ? null
            : RdpCertificateTrustRules.NormalizeFingerprint(expectedFingerprint);
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        // SQLite can finish a busy wait after cancellation; the pin must remain rollbackable until commit.
        using var transaction = connection.BeginTransaction(deferred: false);
        cancellationToken.ThrowIfCancellationRequested();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = canonicalExpected is null
            ? """
                INSERT INTO RdpCertificateTrust (EndpointHost, EndpointPort, CertificateTarget, Sha256Fingerprint)
                VALUES ($host, $port, $target, $fingerprint)
                ON CONFLICT (EndpointHost, EndpointPort, CertificateTarget) DO NOTHING;
                """
            : """
                UPDATE RdpCertificateTrust
                SET Sha256Fingerprint = $fingerprint
                WHERE EndpointHost = $host AND EndpointPort = $port AND CertificateTarget = $target
                    AND Sha256Fingerprint = $expected;
                """;
        command.Parameters.AddWithValue("$host", canonicalEndpoint.Host);
        command.Parameters.AddWithValue("$port", canonicalEndpoint.Port);
        command.Parameters.AddWithValue("$target", (int)target);
        command.Parameters.AddWithValue("$fingerprint", canonicalFingerprint);
        if (canonicalExpected is not null)
        {
            command.Parameters.AddWithValue("$expected", canonicalExpected);
        }

        var affected = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        transaction.Commit();
        return affected == 1;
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

    private async ValueTask EnsureInitializedAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();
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
            using var transaction = connection.BeginTransaction(deferred: false);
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
                "SELECT Version FROM SchemaMetadata WHERE Component = 'rdp-certificate-trust';";
            var version = await versionCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            if (version is null)
            {
                using var migrationCommand = connection.CreateCommand();
                migrationCommand.Transaction = transaction;
                migrationCommand.CommandText = """
                    CREATE TABLE RdpCertificateTrust (
                        EndpointHost TEXT NOT NULL,
                        EndpointPort INTEGER NOT NULL CHECK (EndpointPort BETWEEN 1 AND 65535),
                        CertificateTarget INTEGER NOT NULL CHECK (CertificateTarget IN (1, 2)),
                        Sha256Fingerprint TEXT NOT NULL CHECK (length(Sha256Fingerprint) = 95),
                        PRIMARY KEY (EndpointHost, EndpointPort, CertificateTarget)
                    );
                    INSERT INTO SchemaMetadata (Component, Version)
                    VALUES ('rdp-certificate-trust', $version);
                    """;
                migrationCommand.Parameters.AddWithValue("$version", SchemaVersion);
                await migrationCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
            else if (version is not long storedVersion || storedVersion != SchemaVersion)
            {
                throw new InvalidOperationException($"Unsupported RDP certificate trust schema version {version}.");
            }

            cancellationToken.ThrowIfCancellationRequested();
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
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA journal_mode = WAL; PRAGMA busy_timeout = 5000;";
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }
}
