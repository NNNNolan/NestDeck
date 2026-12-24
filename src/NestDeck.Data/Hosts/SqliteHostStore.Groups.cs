using Microsoft.Data.Sqlite;
using NestDeck.Core.Hosts;

namespace NestDeck.Data.Hosts;

public sealed partial class SqliteHostStore
{
    public async Task<IReadOnlyList<string>> ListGroupsAsync(
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT Path
            FROM HostGroups
            ORDER BY SortOrder NULLS LAST, Path COLLATE {HostGroupPathCollation};
            """;

        var groups = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            groups.Add(reader.GetString(0));
        }

        return Array.AsReadOnly(groups.ToArray());
    }

    public async Task SetGroupOrderAsync(IReadOnlyList<string> paths, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var ordered = paths.Select(RequireGroupPath).ToArray();
        if (ordered.Length < 2 || ordered.Distinct(StringComparer.OrdinalIgnoreCase).Count() != ordered.Length ||
            ordered.Select(HostProfileRules.ParentGroup).Distinct(StringComparer.OrdinalIgnoreCase).Count() != 1)
        {
            throw new ArgumentException("Expected distinct sibling groups.", nameof(paths));
        }

        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        using var transaction = connection.BeginTransaction(deferred: false);
        using var update = connection.CreateCommand();
        update.Transaction = transaction;
        update.CommandText = "UPDATE HostGroups SET SortOrder = $position WHERE Path = $path;";
        var path = update.Parameters.Add("$path", SqliteType.Text);
        var position = update.Parameters.Add("$position", SqliteType.Integer);
        for (var index = 0; index < ordered.Length; index++)
        {
            path.Value = ordered[index];
            position.Value = index;
            if (await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1)
            {
                throw new HostValidationException([new HostValidationError("groupPath", "not-found")]);
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        transaction.Commit();
    }

    public async Task CreateGroupAsync(
        string groupPath,
        CancellationToken cancellationToken = default)
    {
        var normalized = RequireGroupPath(groupPath);
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        using var transaction = connection.BeginTransaction(deferred: false);
        await EnsureGroupPathAsync(
            connection,
            transaction,
            normalized,
            cancellationToken).ConfigureAwait(false);
        transaction.Commit();
    }

    public async Task RenameGroupAsync(
        string groupPath,
        string newGroupName,
        CancellationToken cancellationToken = default)
    {
        var normalized = RequireGroupPath(groupPath);
        var name = HostProfileRules.NormalizeGroupName(newGroupName);

        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        using var transaction = connection.BeginTransaction(deferred: false);
        string source;
        using (var lookup = connection.CreateCommand())
        {
            lookup.Transaction = transaction;
            lookup.CommandText = $"""
                SELECT Path
                FROM HostGroups
                WHERE Path COLLATE {HostGroupPathCollation} = $path;
                """;
            lookup.Parameters.AddWithValue("$path", normalized);
            source = await lookup.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string
                ?? throw new HostValidationException(
                    [new HostValidationError("groupPath", "not-found")]);
        }

        var parent = HostProfileRules.ParentGroup(source);
        var target = HostProfileRules.NormalizeGroupPath(
            parent.Length == 0 ? name : $"{parent}/{name}");

        if (string.Equals(source, target, StringComparison.Ordinal))
        {
            transaction.Commit();
            return;
        }

        using (var collision = connection.CreateCommand())
        {
            collision.Transaction = transaction;
            collision.CommandText = $"""
                SELECT 1
                FROM HostGroups
                WHERE Path COLLATE {HostGroupPathCollation} = $target
                  AND Path COLLATE {HostGroupPathCollation} <> $source;
                """;
            collision.Parameters.AddWithValue("$target", target);
            collision.Parameters.AddWithValue("$source", source);
            if (await collision.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not null)
            {
                throw new HostValidationException(
                    [new HostValidationError("groupPath", "already-exists")]);
            }
        }

        var prefix = source + "/";
        using (var updateGroups = connection.CreateCommand())
        {
            updateGroups.Transaction = transaction;
            updateGroups.CommandText = $"""
                UPDATE HostGroups
                SET Path = $target || substr(Path, length($source) + 1)
                WHERE Path COLLATE {HostGroupPathCollation} = $source
                   OR substr(Path, 1, length($prefix))
                        COLLATE {HostGroupPathCollation} = $prefix;
                """;
            updateGroups.Parameters.AddWithValue("$target", target);
            updateGroups.Parameters.AddWithValue("$source", source);
            updateGroups.Parameters.AddWithValue("$prefix", prefix);
            await updateGroups.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        using (var updateHosts = connection.CreateCommand())
        {
            updateHosts.Transaction = transaction;
            updateHosts.CommandText = $"""
                UPDATE HostProfiles
                SET GroupPath = $target || substr(GroupPath, length($source) + 1),
                    Revision = Revision + 1
                WHERE GroupPath COLLATE {HostGroupPathCollation} = $source
                   OR substr(GroupPath, 1, length($prefix))
                        COLLATE {HostGroupPathCollation} = $prefix;
                """;
            updateHosts.Parameters.AddWithValue("$target", target);
            updateHosts.Parameters.AddWithValue("$source", source);
            updateHosts.Parameters.AddWithValue("$prefix", prefix);
            await updateHosts.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        cancellationToken.ThrowIfCancellationRequested();
        transaction.Commit();
    }

    public async Task DeleteGroupAsync(
        string groupPath,
        CancellationToken cancellationToken = default)
    {
        var normalized = RequireGroupPath(groupPath);
        var prefix = normalized + "/";
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        using var transaction = connection.BeginTransaction(deferred: false);

        using (var clearHosts = connection.CreateCommand())
        {
            clearHosts.Transaction = transaction;
            clearHosts.CommandText = $"""
                UPDATE HostProfiles
                SET GroupPath = '',
                    Revision = Revision + 1
                WHERE GroupPath COLLATE {HostGroupPathCollation} = $groupPath
                   OR substr(GroupPath, 1, length($prefix))
                        COLLATE {HostGroupPathCollation} = $prefix;
                """;
            clearHosts.Parameters.AddWithValue("$groupPath", normalized);
            clearHosts.Parameters.AddWithValue("$prefix", prefix);
            await clearHosts.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        using (var deleteGroups = connection.CreateCommand())
        {
            deleteGroups.Transaction = transaction;
            deleteGroups.CommandText = $"""
                DELETE FROM HostGroups
                WHERE Path COLLATE {HostGroupPathCollation} = $groupPath
                   OR substr(Path, 1, length($prefix))
                        COLLATE {HostGroupPathCollation} = $prefix;
                """;
            deleteGroups.Parameters.AddWithValue("$groupPath", normalized);
            deleteGroups.Parameters.AddWithValue("$prefix", prefix);
            await deleteGroups.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        cancellationToken.ThrowIfCancellationRequested();
        transaction.Commit();
    }

    public async Task<IReadOnlyList<HostProfile>> MoveHostsToGroupAsync(
        IReadOnlyList<HostRevision> hosts,
        string? groupPath,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(hosts);
        var normalizedGroupPath = HostProfileRules.NormalizeGroupPath(groupPath);
        var seen = new HashSet<Guid>();
        foreach (var selection in hosts)
        {
            if (selection.Id == Guid.Empty || selection.Revision <= 0)
            {
                throw new ArgumentException(
                    "Every selected host requires an id and a positive revision.",
                    nameof(hosts));
            }

            if (!seen.Add(selection.Id))
            {
                throw new ArgumentException("Host ids must be unique.", nameof(hosts));
            }
        }

        if (hosts.Count == 0)
        {
            return [];
        }

        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        using var transaction = connection.BeginTransaction(deferred: false);
        await RequireExistingGroupAsync(
            connection,
            transaction,
            normalizedGroupPath,
            cancellationToken).ConfigureAwait(false);

        using var update = connection.CreateCommand();
        update.Transaction = transaction;
        update.CommandText = """
            UPDATE HostProfiles
            SET GroupPath = $groupPath,
                Revision = Revision + 1
            WHERE Id = $id AND Revision = $revision;
            """;
        var groupPathParameter = update.Parameters.AddWithValue("$groupPath", normalizedGroupPath);
        var idParameter = update.Parameters.AddWithValue("$id", string.Empty);
        var revisionParameter = update.Parameters.AddWithValue("$revision", 0L);

        foreach (var selection in hosts)
        {
            idParameter.Value = selection.Id.ToString("D");
            revisionParameter.Value = selection.Revision;
            var affected = await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            if (affected == 1)
            {
                continue;
            }

            var currentRevision = await ReadRevisionAsync(
                connection,
                transaction,
                selection.Id,
                cancellationToken).ConfigureAwait(false);
            if (!currentRevision.HasValue)
            {
                throw new HostNotFoundException(selection.Id);
            }

            throw new HostRevisionConflictException(
                selection.Id,
                selection.Revision,
                currentRevision.Value);
        }

        var saved = new List<HostProfile>(hosts.Count);
        foreach (var selection in hosts)
        {
            saved.Add(await ReadHostAsync(
                    connection,
                    transaction,
                    selection.Id,
                    cancellationToken)
                .ConfigureAwait(false));
        }

        cancellationToken.ThrowIfCancellationRequested();
        transaction.Commit();
        return Array.AsReadOnly(saved.ToArray());
    }

    private static async Task EnsureGroupPathAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string groupPath,
        CancellationToken cancellationToken)
    {
        if (groupPath.Length == 0)
        {
            return;
        }

        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT OR IGNORE INTO HostGroups (Path) VALUES ($path);";
        var pathParameter = command.Parameters.Add("$path", SqliteType.Text);
        var segments = groupPath.Split('/');
        for (var index = 1; index <= segments.Length; index++)
        {
            pathParameter.Value = string.Join('/', segments.Take(index));
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task BackfillHostGroupsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        var hostPaths = new List<string>();
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = """
                SELECT DISTINCT GroupPath
                FROM HostProfiles
                WHERE GroupPath <> '';
                """;
            await using var reader = await command
                .ExecuteReaderAsync(cancellationToken)
                .ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                hostPaths.Add(reader.GetString(0));
            }
        }

        foreach (var hostPath in hostPaths)
        {
            await EnsureGroupPathAsync(
                    connection,
                    transaction,
                    hostPath,
                    cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private static async Task RequireExistingGroupAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string groupPath,
        CancellationToken cancellationToken)
    {
        if (groupPath.Length == 0)
        {
            return;
        }

        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"""
            SELECT 1
            FROM HostGroups
            WHERE Path COLLATE {HostGroupPathCollation} = $path;
            """;
        command.Parameters.AddWithValue("$path", groupPath);
        if (await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not null)
        {
            return;
        }

        throw new HostValidationException(
            [new HostValidationError("groupPath", "not-found")]);
    }

    private static async Task<HostProfile> ReadHostAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        Guid id,
        CancellationToken cancellationToken)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT Id, Name, Address, Port, Username, Protocol, GroupPath, Tags,
                   Notes, IsPinned, LastConnectedUtc, Revision, CredentialReference, PrivateKeyReference,
                   CredentialStrategy, SshOptions, RdpOptions, TelnetOptions, SerialOptions, VncOptions
            FROM HostProfiles
            WHERE Id = $id;
            """;
        command.Parameters.AddWithValue("$id", id.ToString("D"));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            throw new HostNotFoundException(id);
        }

        return ReadHost(reader);
    }

    private static string RequireGroupPath(string groupPath)
    {
        var normalized = HostProfileRules.NormalizeGroupPath(groupPath);
        if (normalized.Length == 0)
        {
            throw new HostValidationException(
                [new HostValidationError("groupPath", "required")]);
        }

        return normalized;
    }
}
