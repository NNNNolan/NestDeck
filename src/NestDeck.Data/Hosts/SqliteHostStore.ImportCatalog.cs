using Microsoft.Data.Sqlite;
using NestDeck.Core.Hosts;
using NestDeck.Core.Importing;
using NestDeck.Core.Security;

namespace NestDeck.Data.Hosts;

public sealed partial class SqliteHostStore
{
    public async Task<HostImportCatalog> GetImportCatalogAsync(
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        using var transaction = connection.BeginTransaction(deferred: true);
        var catalog = await ReadImportCatalogCoreAsync(
            connection,
            transaction,
            cancellationToken).ConfigureAwait(false);
        transaction.Commit();
        return catalog;
    }

    public Task<bool> TryCommitImportAsync(
        HostImportCatalog expected,
        IReadOnlyList<HostProfile> hosts,
        IReadOnlyList<ImportSourceBinding> sourceBindings,
        CancellationToken cancellationToken = default) =>
        TryCommitImportCoreAsync(expected, hosts, sourceBindings, null, null, cancellationToken);

    public Task<bool> TryCommitCredentialImportAsync(
        HostImportCatalog expected,
        IReadOnlyList<HostProfile> hosts,
        IReadOnlyList<ImportSourceBinding> sourceBindings,
        IReadOnlyDictionary<SecretReference, SecretMaterial> credentials,
        ISecretStore secretStore,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(credentials);
        ArgumentNullException.ThrowIfNull(secretStore);
        return TryCommitImportCoreAsync(expected, hosts, sourceBindings, credentials, secretStore, cancellationToken);
    }

    private async Task<bool> TryCommitImportCoreAsync(
        HostImportCatalog expected,
        IReadOnlyList<HostProfile> hosts,
        IReadOnlyList<ImportSourceBinding> sourceBindings,
        IReadOnlyDictionary<SecretReference, SecretMaterial>? credentials,
        ISecretStore? secretStore,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(expected.Hosts);
        ArgumentNullException.ThrowIfNull(expected.SourceBindings);
        ArgumentNullException.ThrowIfNull(hosts);
        ArgumentNullException.ThrowIfNull(sourceBindings);
        cancellationToken.ThrowIfCancellationRequested();

        var normalizedHosts = hosts
            .Select(HostProfileRules.NormalizeOrThrow)
            .ToArray();
        if (normalizedHosts.Select(host => host.Id).Distinct().Count() != normalizedHosts.Length)
        {
            throw new ArgumentException("Host ids must be unique.", nameof(hosts));
        }

        ValidateSourceBindings(sourceBindings);

        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        var reserved = new Dictionary<SecretReference, Guid>();
        if (credentials is { Count: > 0 })
        {
            foreach (var host in normalizedHosts.Where(host => host.Revision == 0))
            {
                foreach (var reference in GetHostSecretReferences(host))
                {
                    reserved.Add(reference, host.Id);
                }
            }

            if (!reserved.Keys.ToHashSet().SetEquals(credentials.Keys) || credentials.Values.Any(secret => secret.IsEmpty))
            {
                throw new ArgumentException("Credentials must match the references of new imported hosts.", nameof(credentials));
            }

            await using var reservationConnection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            using var reservation = reservationConnection.BeginTransaction(deferred: false);
            var active = await ReadAllHostSecretReferencesAsync(
                reservationConnection, reservation, cancellationToken).ConfigureAwait(false);
            if (reserved.Keys.Any(active.Contains))
            {
                throw new HostValidationException(
                    [new HostValidationError("credentialReference", "active-reference")]);
            }

            foreach (var (reference, hostId) in reserved)
            {
                await AddPendingSecretReservationAsync(reservationConnection, reservation, hostId, reference, cancellationToken)
                    .ConfigureAwait(false);
            }

            reservation.Commit();
        }

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        using var transaction = connection.BeginTransaction(deferred: false);
        var current = await ReadImportCatalogCoreAsync(
            connection,
            transaction,
            cancellationToken).ConfigureAwait(false);
        if (!CatalogMatches(expected, current))
        {
            return false;
        }

        if (credentials is { Count: > 0 })
        {
            foreach (var (reference, hostId) in reserved)
            {
                if (!await IsPendingSecretCleanupAsync(connection, transaction, reference, cancellationToken).ConfigureAwait(false))
                {
                    throw new HostSecretReservationLostException(hostId);
                }
            }

            foreach (var (reference, secret) in credentials)
            {
                await secretStore!.SaveAsync(reference, secret, cancellationToken).ConfigureAwait(false);
            }
        }

        foreach (var host in normalizedHosts)
        {
            _ = await SaveCoreAsync(
                connection,
                transaction,
                host,
                cancellationToken).ConfigureAwait(false);
        }

        await WriteImportSourceBindingsAsync(
            connection,
            transaction,
            sourceBindings,
            cancellationToken).ConfigureAwait(false);

        cancellationToken.ThrowIfCancellationRequested();
        transaction.Commit();
        return true;
    }

    private static async Task<HostImportCatalog> ReadImportCatalogCoreAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        var hosts = await ReadAllHostsAsync(
            connection,
            transaction,
            cancellationToken).ConfigureAwait(false);

        var sourceBindings = new List<ImportSourceBinding>();
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = """
                SELECT Format, RecordId, HostId
                FROM ImportSourceBindings
                ORDER BY Format, RecordId;
                """;

            await using var reader = await command
                .ExecuteReaderAsync(cancellationToken)
                .ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                sourceBindings.Add(new ImportSourceBinding(
                    new ImportSourceKey(
                        (ImportFormat)reader.GetInt32(0),
                        reader.GetString(1)),
                    Guid.Parse(reader.GetString(2))));
            }
        }

        return new HostImportCatalog(
            hosts,
            Array.AsReadOnly(sourceBindings.ToArray()));
    }

    private static bool CatalogMatches(HostImportCatalog expected, HostImportCatalog current)
    {
        return expected.Hosts
                .Select(host => (host.Id, host.Revision))
                .ToHashSet()
                .SetEquals(current.Hosts.Select(host => (host.Id, host.Revision))) &&
            expected.SourceBindings
                .ToHashSet()
                .SetEquals(current.SourceBindings);
    }

    private static void ValidateSourceBindings(IReadOnlyList<ImportSourceBinding> sourceBindings)
    {
        var sources = new HashSet<ImportSourceKey>();
        foreach (var binding in sourceBindings)
        {
            ArgumentNullException.ThrowIfNull(binding);
            ArgumentNullException.ThrowIfNull(binding.Source);
            if (!Enum.IsDefined(binding.Source.Format) ||
                binding.Source.Format == ImportFormat.Auto)
            {
                throw new ArgumentException(
                    "Import source bindings require a concrete format.",
                    nameof(sourceBindings));
            }

            if (!ImportSourceKey.IsValidRecordId(binding.Source.RecordId))
            {
                throw new ArgumentException(
                    $"Import source record ids must be 1-{ImportSourceKey.MaxRecordIdLength} non-whitespace characters without control characters.",
                    nameof(sourceBindings));
            }

            if (binding.HostId == Guid.Empty)
            {
                throw new ArgumentException(
                    "Import source host ids are required.",
                    nameof(sourceBindings));
            }

            if (!sources.Add(binding.Source))
            {
                throw new ArgumentException(
                    "Import source keys must be unique.",
                    nameof(sourceBindings));
            }
        }
    }

    private static async Task WriteImportSourceBindingsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        IReadOnlyList<ImportSourceBinding> sourceBindings,
        CancellationToken cancellationToken)
    {
        using var insertCommand = connection.CreateCommand();
        insertCommand.Transaction = transaction;
        insertCommand.CommandText = """
            INSERT INTO ImportSourceBindings (Format, RecordId, HostId)
            VALUES ($format, $recordId, $hostId)
            ON CONFLICT(Format, RecordId) DO NOTHING;
            """;
        var insertFormat = insertCommand.Parameters.Add("$format", SqliteType.Integer);
        var insertRecordId = insertCommand.Parameters.Add("$recordId", SqliteType.Text);
        var insertHostId = insertCommand.Parameters.Add("$hostId", SqliteType.Text);

        using var readCommand = connection.CreateCommand();
        readCommand.Transaction = transaction;
        readCommand.CommandText = """
            SELECT HostId
            FROM ImportSourceBindings
            WHERE Format = $format AND RecordId = $recordId;
            """;
        var readFormat = readCommand.Parameters.Add("$format", SqliteType.Integer);
        var readRecordId = readCommand.Parameters.Add("$recordId", SqliteType.Text);

        foreach (var binding in sourceBindings)
        {
            insertFormat.Value = (int)binding.Source.Format;
            insertRecordId.Value = binding.Source.RecordId;
            insertHostId.Value = binding.HostId.ToString("D");
            var inserted = await insertCommand
                .ExecuteNonQueryAsync(cancellationToken)
                .ConfigureAwait(false);
            if (inserted == 1)
            {
                continue;
            }

            readFormat.Value = (int)binding.Source.Format;
            readRecordId.Value = binding.Source.RecordId;
            var existingValue = await readCommand
                .ExecuteScalarAsync(cancellationToken)
                .ConfigureAwait(false);
            if (existingValue is not string existingText ||
                !Guid.TryParse(existingText, out var existingHostId))
            {
                throw new InvalidOperationException(
                    "The conflicting import source binding could not be read.");
            }

            if (existingHostId != binding.HostId)
            {
                throw new InvalidOperationException(
                    "An import source record cannot be rebound to a different host.");
            }
        }
    }
}
