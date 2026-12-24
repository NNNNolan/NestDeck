using System.Data.Common;
using System.Globalization;
using Microsoft.Data.Sqlite;
using NestDeck.Core.AI;

namespace NestDeck.Data.Hosts;

public sealed partial class SqliteHostStore : IAiHistoryStore
{
    /// <inheritdoc />
    async Task<IReadOnlyList<AiHistorySummary>> IAiHistoryStore.ListAsync(
        CancellationToken cancellationToken)
    {
        try
        {
            await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
            await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT ConversationId, SessionId, HostId, Protocol, Title, LastActivityUtcTicks
                FROM AiHistory
                WHERE IsDeleted = 0
                ORDER BY LastActivityUtcTicks DESC, ConversationId ASC;
                """;

            var summaries = new List<AiHistorySummary>();
            await using var reader = await command
                .ExecuteReaderAsync(cancellationToken)
                .ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                summaries.Add(ReadSummary(reader));
            }

            return Array.AsReadOnly(summaries.ToArray());
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (AiHistoryException)
        {
            throw;
        }
        catch (Exception)
        {
            throw StorageFailure();
        }
    }

    /// <inheritdoc />
    async Task<AiHistoryTranscript?> IAiHistoryStore.GetAsync(
        Guid conversationId,
        CancellationToken cancellationToken)
    {
        ValidateConversationId(conversationId);
        try
        {
            await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
            await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            using var transaction = connection.BeginTransaction();
            using var summaryCommand = connection.CreateCommand();
            summaryCommand.Transaction = transaction;
            summaryCommand.CommandText = """
                SELECT ConversationId, SessionId, HostId, Protocol, Title, LastActivityUtcTicks
                FROM AiHistory
                WHERE ConversationId = $conversationId AND IsDeleted = 0;
                """;
            summaryCommand.Parameters.AddWithValue(
                "$conversationId",
                conversationId.ToString("D"));

            AiHistorySummary? summary;
            await using (var reader = await summaryCommand
                             .ExecuteReaderAsync(cancellationToken)
                             .ConfigureAwait(false))
            {
                summary = await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
                    ? ReadSummary(reader)
                    : null;
            }

            if (summary is null)
            {
                transaction.Commit();
                return null;
            }

            using var messagesCommand = connection.CreateCommand();
            messagesCommand.Transaction = transaction;
            messagesCommand.CommandText = """
                SELECT Role, Content
                FROM AiHistoryMessages
                WHERE ConversationId = $conversationId
                ORDER BY Sequence ASC;
                """;
            messagesCommand.Parameters.AddWithValue(
                "$conversationId",
                conversationId.ToString("D"));
            var messages = new List<AiMessage>();
            await using (var reader = await messagesCommand
                             .ExecuteReaderAsync(cancellationToken)
                             .ConfigureAwait(false))
            {
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    messages.Add(new AiMessage(
                        (AiRole)reader.GetInt32(0),
                        reader.GetString(1)));
                }
            }

            var sshActions = new List<AiSshActionHistoryRecord>();
            using (var actionsCommand = connection.CreateCommand())
            {
                actionsCommand.Transaction = transaction;
                actionsCommand.CommandText = """
                    SELECT
                        Id, MessageSequence, Kind, ToolTarget, TargetIdentity,
                        Label, Input, SessionId, HostId, Generation, PaneId,
                        Host, Account, WorkingDirectory, Name, Command,
                        TimeoutSeconds, Purpose, Impact, CreatedAtUtcTicks,
                        Status, Summary, Output, CanUseResult
                    FROM AiHistorySshActions
                    WHERE ConversationId = $conversationId
                    ORDER BY Sequence ASC;
                    """;
                actionsCommand.Parameters.AddWithValue(
                    "$conversationId",
                    conversationId.ToString("D"));
                await using var reader = await actionsCommand
                    .ExecuteReaderAsync(cancellationToken)
                    .ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    sshActions.Add(ReadSshAction(reader));
                }
            }

            var sshPermissionHashes = new List<string>();
            using (var permissionsCommand = connection.CreateCommand())
            {
                permissionsCommand.Transaction = transaction;
                permissionsCommand.CommandText = """
                    SELECT PermissionHash
                    FROM AiHistorySshPermissions
                    WHERE ConversationId = $conversationId
                    ORDER BY PermissionHash ASC;
                    """;
                permissionsCommand.Parameters.AddWithValue(
                    "$conversationId",
                    conversationId.ToString("D"));
                await using var reader = await permissionsCommand
                    .ExecuteReaderAsync(cancellationToken)
                    .ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    sshPermissionHashes.Add(reader.GetString(0));
                }
            }

            transaction.Commit();
            return new AiHistoryTranscript(
                summary,
                messages,
                sshActions,
                sshPermissionHashes);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (AiHistoryException)
        {
            throw;
        }
        catch (Exception)
        {
            throw StorageFailure();
        }
    }

    /// <inheritdoc />
    async Task<AiHistoryWriteStatus> IAiHistoryStore.UpsertAsync(
        AiHistoryTranscript transcript,
        CancellationToken cancellationToken)
    {
        ValidateTranscript(transcript);
        try
        {
            await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
            await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            using var transaction = connection.BeginTransaction(deferred: false);
            var summary = transcript.Summary;
            if (await IsDeletedAsync(
                    connection,
                    transaction,
                    summary.ConversationId,
                    cancellationToken).ConfigureAwait(false))
            {
                transaction.Commit();
                return AiHistoryWriteStatus.Deleted;
            }

            using var summaryCommand = connection.CreateCommand();
            summaryCommand.Transaction = transaction;
            summaryCommand.CommandText = """
                INSERT INTO AiHistory (
                    ConversationId, SessionId, HostId, Protocol, Title,
                    LastActivityUtcTicks, IsDeleted)
                VALUES (
                    $conversationId, $sessionId, $hostId, $protocol, $title,
                    $lastActivityUtcTicks, 0)
                ON CONFLICT(ConversationId) DO UPDATE SET
                    SessionId = excluded.SessionId,
                    HostId = excluded.HostId,
                    Protocol = excluded.Protocol,
                    Title = excluded.Title,
                    LastActivityUtcTicks = excluded.LastActivityUtcTicks,
                    IsDeleted = 0;
                """;
            summaryCommand.Parameters.AddWithValue(
                "$conversationId",
                summary.ConversationId.ToString("D"));
            AddNullableGuidParameter(summaryCommand, "$sessionId", summary.SessionId);
            AddNullableGuidParameter(summaryCommand, "$hostId", summary.HostId);
            summaryCommand.Parameters.AddWithValue(
                "$protocol",
                summary.Protocol is { } protocol
                    ? Convert.ToInt32(protocol, CultureInfo.InvariantCulture)
                    : DBNull.Value);
            summaryCommand.Parameters.AddWithValue("$title", summary.Title);
            summaryCommand.Parameters.AddWithValue(
                "$lastActivityUtcTicks",
                summary.LastActivityUtc.ToUniversalTime().UtcTicks);
            await summaryCommand
                .ExecuteNonQueryAsync(cancellationToken)
                .ConfigureAwait(false);

            using (var deleteMessagesCommand = connection.CreateCommand())
            {
                deleteMessagesCommand.Transaction = transaction;
                deleteMessagesCommand.CommandText =
                    "DELETE FROM AiHistoryMessages WHERE ConversationId = $conversationId;";
                deleteMessagesCommand.Parameters.AddWithValue(
                    "$conversationId",
                    summary.ConversationId.ToString("D"));
                await deleteMessagesCommand
                    .ExecuteNonQueryAsync(cancellationToken)
                    .ConfigureAwait(false);
            }

            using var messageCommand = connection.CreateCommand();
            messageCommand.Transaction = transaction;
            messageCommand.CommandText = """
                INSERT INTO AiHistoryMessages (ConversationId, Sequence, Role, Content)
                VALUES ($conversationId, $sequence, $role, $content);
                """;
            messageCommand.Parameters.AddWithValue(
                "$conversationId",
                summary.ConversationId.ToString("D"));
            var sequenceParameter = messageCommand.Parameters.Add(
                "$sequence",
                SqliteType.Integer);
            var roleParameter = messageCommand.Parameters.Add(
                "$role",
                SqliteType.Integer);
            var contentParameter = messageCommand.Parameters.Add(
                "$content",
                SqliteType.Text);
            for (var index = 0; index < transcript.Messages.Count; index++)
            {
                var message = transcript.Messages[index];
                sequenceParameter.Value = index;
                roleParameter.Value = Convert.ToInt32(
                    message.Role,
                    CultureInfo.InvariantCulture);
                contentParameter.Value = message.Content;
                await messageCommand
                    .ExecuteNonQueryAsync(cancellationToken)
                    .ConfigureAwait(false);
            }

            using (var deleteActionsCommand = connection.CreateCommand())
            {
                deleteActionsCommand.Transaction = transaction;
                deleteActionsCommand.CommandText =
                    "DELETE FROM AiHistorySshActions WHERE ConversationId = $conversationId;";
                deleteActionsCommand.Parameters.AddWithValue(
                    "$conversationId",
                    summary.ConversationId.ToString("D"));
                await deleteActionsCommand
                    .ExecuteNonQueryAsync(cancellationToken)
                    .ConfigureAwait(false);
            }

            using var actionCommand = connection.CreateCommand();
            actionCommand.Transaction = transaction;
            actionCommand.CommandText = """
                INSERT INTO AiHistorySshActions (
                    ConversationId, Sequence, Id, MessageSequence, Kind,
                    ToolTarget, TargetIdentity, Label, Input, SessionId,
                    HostId, Generation, PaneId, Host, Account,
                    WorkingDirectory, Name, Command, TimeoutSeconds, Purpose,
                    Impact, CreatedAtUtcTicks, Status, Summary, Output,
                    CanUseResult)
                VALUES (
                    $conversationId, $sequence, $id, $messageSequence, $kind,
                    $toolTarget, $targetIdentity, $label, $input, $sessionId,
                    $hostId, $generation, $paneId, $host, $account,
                    $workingDirectory, $name, $command, $timeoutSeconds, $purpose,
                    $impact, $createdAtUtcTicks, $status, $summary, $output,
                    $canUseResult);
                """;
            actionCommand.Parameters.AddWithValue(
                "$conversationId",
                summary.ConversationId.ToString("D"));
            var actionSequenceParameter = actionCommand.Parameters.Add(
                "$sequence",
                SqliteType.Integer);
            var idParameter = actionCommand.Parameters.Add(
                "$id",
                SqliteType.Text);
            var messageSequenceParameter = actionCommand.Parameters.Add(
                "$messageSequence",
                SqliteType.Integer);
            var kindParameter = actionCommand.Parameters.Add(
                "$kind",
                SqliteType.Integer);
            var toolTargetParameter = actionCommand.Parameters.Add(
                "$toolTarget",
                SqliteType.Text);
            var targetIdentityParameter = actionCommand.Parameters.Add(
                "$targetIdentity",
                SqliteType.Text);
            var labelParameter = actionCommand.Parameters.Add(
                "$label",
                SqliteType.Text);
            var inputParameter = actionCommand.Parameters.Add(
                "$input",
                SqliteType.Text);
            var sessionIdParameter = actionCommand.Parameters.Add(
                "$sessionId",
                SqliteType.Text);
            var hostIdParameter = actionCommand.Parameters.Add(
                "$hostId",
                SqliteType.Text);
            var generationParameter = actionCommand.Parameters.Add(
                "$generation",
                SqliteType.Integer);
            var paneIdParameter = actionCommand.Parameters.Add(
                "$paneId",
                SqliteType.Text);
            var hostParameter = actionCommand.Parameters.Add(
                "$host",
                SqliteType.Text);
            var accountParameter = actionCommand.Parameters.Add(
                "$account",
                SqliteType.Text);
            var workingDirectoryParameter = actionCommand.Parameters.Add(
                "$workingDirectory",
                SqliteType.Text);
            var nameParameter = actionCommand.Parameters.Add(
                "$name",
                SqliteType.Text);
            var commandParameter = actionCommand.Parameters.Add(
                "$command",
                SqliteType.Text);
            var timeoutSecondsParameter = actionCommand.Parameters.Add(
                "$timeoutSeconds",
                SqliteType.Integer);
            var purposeParameter = actionCommand.Parameters.Add(
                "$purpose",
                SqliteType.Text);
            var impactParameter = actionCommand.Parameters.Add(
                "$impact",
                SqliteType.Text);
            var createdAtUtcTicksParameter = actionCommand.Parameters.Add(
                "$createdAtUtcTicks",
                SqliteType.Integer);
            var statusParameter = actionCommand.Parameters.Add(
                "$status",
                SqliteType.Integer);
            var summaryParameter = actionCommand.Parameters.Add(
                "$summary",
                SqliteType.Text);
            var outputParameter = actionCommand.Parameters.Add(
                "$output",
                SqliteType.Text);
            var canUseResultParameter = actionCommand.Parameters.Add(
                "$canUseResult",
                SqliteType.Integer);
            for (var index = 0; index < transcript.SshActions.Count; index++)
            {
                var action = transcript.SshActions[index];
                actionSequenceParameter.Value = index;
                idParameter.Value = action.Id.ToString("D");
                messageSequenceParameter.Value = action.MessageSequence;
                kindParameter.Value = Convert.ToInt32(
                    action.Tool.Kind,
                    CultureInfo.InvariantCulture);
                toolTargetParameter.Value = action.Tool.Target;
                targetIdentityParameter.Value = action.TargetIdentity;
                labelParameter.Value = action.Label;
                inputParameter.Value = action.Input;
                sessionIdParameter.Value = action.SessionId.ToString("D");
                hostIdParameter.Value = action.HostId.ToString("D");
                generationParameter.Value = action.Generation;
                paneIdParameter.Value = action.PaneId.ToString("D");
                hostParameter.Value = action.Host;
                accountParameter.Value = action.Account;
                workingDirectoryParameter.Value = action.WorkingDirectory;
                nameParameter.Value = action.Name ?? (object)DBNull.Value;
                commandParameter.Value = action.Command ?? (object)DBNull.Value;
                timeoutSecondsParameter.Value =
                    action.TimeoutSeconds ?? (object)DBNull.Value;
                purposeParameter.Value = action.Purpose ?? (object)DBNull.Value;
                impactParameter.Value = action.Impact;
                createdAtUtcTicksParameter.Value =
                    action.CreatedAt.ToUniversalTime().UtcTicks;
                statusParameter.Value = Convert.ToInt32(
                    action.Status,
                    CultureInfo.InvariantCulture);
                summaryParameter.Value = action.Summary;
                outputParameter.Value = action.Output ?? (object)DBNull.Value;
                canUseResultParameter.Value = action.CanUseResult ? 1 : 0;
                await actionCommand
                    .ExecuteNonQueryAsync(cancellationToken)
                    .ConfigureAwait(false);
            }

            using (var deletePermissionsCommand = connection.CreateCommand())
            {
                deletePermissionsCommand.Transaction = transaction;
                deletePermissionsCommand.CommandText =
                    "DELETE FROM AiHistorySshPermissions WHERE ConversationId = $conversationId;";
                deletePermissionsCommand.Parameters.AddWithValue(
                    "$conversationId",
                    summary.ConversationId.ToString("D"));
                await deletePermissionsCommand
                    .ExecuteNonQueryAsync(cancellationToken)
                    .ConfigureAwait(false);
            }

            using var permissionCommand = connection.CreateCommand();
            permissionCommand.Transaction = transaction;
            permissionCommand.CommandText = """
                INSERT INTO AiHistorySshPermissions (
                    ConversationId, PermissionHash)
                VALUES ($conversationId, $permissionHash);
                """;
            permissionCommand.Parameters.AddWithValue(
                "$conversationId",
                summary.ConversationId.ToString("D"));
            var permissionHashParameter = permissionCommand.Parameters.Add(
                "$permissionHash",
                SqliteType.Text);
            foreach (var permissionHash in transcript.SshPermissionHashes)
            {
                permissionHashParameter.Value = permissionHash;
                await permissionCommand
                    .ExecuteNonQueryAsync(cancellationToken)
                    .ConfigureAwait(false);
            }

            transaction.Commit();
            return AiHistoryWriteStatus.Saved;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (AiHistoryException)
        {
            throw;
        }
        catch (Exception)
        {
            throw StorageFailure();
        }
    }

    /// <inheritdoc />
    async Task IAiHistoryStore.DeleteAsync(
        Guid conversationId,
        CancellationToken cancellationToken)
    {
        ValidateConversationId(conversationId);
        try
        {
            await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
            await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            using var transaction = connection.BeginTransaction(deferred: false);
            using var deleteMessagesCommand = connection.CreateCommand();
            deleteMessagesCommand.Transaction = transaction;
            deleteMessagesCommand.CommandText =
                "DELETE FROM AiHistoryMessages WHERE ConversationId = $conversationId;";
            deleteMessagesCommand.Parameters.AddWithValue(
                "$conversationId",
                conversationId.ToString("D"));
            await deleteMessagesCommand
                .ExecuteNonQueryAsync(cancellationToken)
                .ConfigureAwait(false);

            foreach (var table in new[]
                     {
                         "AiHistorySshActions",
                         "AiHistorySshPermissions",
                     })
            {
                using var deleteAuxiliaryCommand = connection.CreateCommand();
                deleteAuxiliaryCommand.Transaction = transaction;
                deleteAuxiliaryCommand.CommandText =
                    $"DELETE FROM {table} WHERE ConversationId = $conversationId;";
                deleteAuxiliaryCommand.Parameters.AddWithValue(
                    "$conversationId",
                    conversationId.ToString("D"));
                await deleteAuxiliaryCommand
                    .ExecuteNonQueryAsync(cancellationToken)
                    .ConfigureAwait(false);
            }

            using var tombstoneCommand = connection.CreateCommand();
            tombstoneCommand.Transaction = transaction;
            tombstoneCommand.CommandText = """
                INSERT INTO AiHistory (
                    ConversationId, SessionId, HostId, Protocol, Title,
                    LastActivityUtcTicks, IsDeleted)
                VALUES ($conversationId, NULL, NULL, NULL, '', 0, 1)
                ON CONFLICT(ConversationId) DO UPDATE SET
                    SessionId = NULL,
                    HostId = NULL,
                    Protocol = NULL,
                    Title = '',
                    LastActivityUtcTicks = 0,
                    IsDeleted = 1;
                """;
            tombstoneCommand.Parameters.AddWithValue(
                "$conversationId",
                conversationId.ToString("D"));
            await tombstoneCommand
                .ExecuteNonQueryAsync(cancellationToken)
                .ConfigureAwait(false);
            transaction.Commit();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (AiHistoryException)
        {
            throw;
        }
        catch (Exception)
        {
            throw StorageFailure();
        }
    }

    private static async Task<bool> IsDeletedAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        Guid conversationId,
        CancellationToken cancellationToken)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT IsDeleted
            FROM AiHistory
            WHERE ConversationId = $conversationId;
            """;
        command.Parameters.AddWithValue(
            "$conversationId",
            conversationId.ToString("D"));
        var value = await command
            .ExecuteScalarAsync(cancellationToken)
            .ConfigureAwait(false);
        return value is not null &&
               Convert.ToInt32(value, CultureInfo.InvariantCulture) != 0;
    }

    private static AiHistorySummary ReadSummary(DbDataReader reader)
    {
        return new AiHistorySummary(
            Guid.Parse(reader.GetString(0)),
            ReadNullableGuid(reader, 1),
            ReadNullableGuid(reader, 2),
            reader.IsDBNull(3)
                ? null
                : (NestDeck.Core.Hosts.ConnectionProtocol)reader.GetInt32(3),
            reader.GetString(4),
            new DateTimeOffset(reader.GetInt64(5), TimeSpan.Zero));
    }

    private static AiSshActionHistoryRecord ReadSshAction(DbDataReader reader)
    {
        var kind = (AiSshActionKind)reader.GetInt32(2);
        return new AiSshActionHistoryRecord(
            Guid.Parse(reader.GetString(0)),
            reader.GetInt32(1),
            new AiSshActionTool(kind, reader.GetString(3)),
            reader.GetString(4),
            reader.GetString(5),
            reader.GetString(6),
            Guid.Parse(reader.GetString(7)),
            Guid.Parse(reader.GetString(8)),
            reader.GetInt64(9),
            Guid.Parse(reader.GetString(10)),
            reader.GetString(11),
            reader.GetString(12),
            reader.GetString(13),
            reader.IsDBNull(14) ? null : reader.GetString(14),
            reader.IsDBNull(15) ? null : reader.GetString(15),
            reader.IsDBNull(16) ? null : reader.GetInt32(16),
            reader.IsDBNull(17) ? null : reader.GetString(17),
            reader.GetString(18),
            new DateTimeOffset(reader.GetInt64(19), TimeSpan.Zero),
            (AiSshActionHistoryStatus)reader.GetInt32(20),
            reader.GetString(21),
            reader.IsDBNull(22) ? null : reader.GetString(22),
            reader.GetInt32(23) != 0);
    }

    private static void ValidateTranscript(AiHistoryTranscript transcript)
    {
        ArgumentNullException.ThrowIfNull(transcript);
        ArgumentNullException.ThrowIfNull(transcript.Summary);
        ArgumentNullException.ThrowIfNull(transcript.Messages);
        ArgumentNullException.ThrowIfNull(transcript.SshActions);
        ArgumentNullException.ThrowIfNull(transcript.SshPermissionHashes);
        ValidateConversationId(transcript.Summary.ConversationId);
        if (transcript.Summary.Title is null ||
            transcript.Summary.SessionId == Guid.Empty ||
            transcript.Summary.HostId == Guid.Empty ||
            transcript.Summary.Protocol is { } protocol && !Enum.IsDefined(protocol) ||
            transcript.Messages.Count == 0)
        {
            throw InvalidRecord();
        }

        foreach (var message in transcript.Messages)
        {
            if (message is null ||
                !Enum.IsDefined(message.Role) ||
                string.IsNullOrWhiteSpace(message.Content))
            {
                throw InvalidRecord();
            }
        }

        var actionIds = new HashSet<Guid>();
        foreach (var action in transcript.SshActions)
        {
            if (action is null ||
                action.Id == Guid.Empty ||
                !actionIds.Add(action.Id) ||
                action.MessageSequence < 0 ||
                action.MessageSequence >= transcript.Messages.Count ||
                action.Tool is null ||
                !Guid.TryParseExact(action.Tool.Target, "N", out var toolTarget) ||
                toolTarget == Guid.Empty ||
                !Enum.IsDefined(action.Tool.Kind) ||
                action.SessionId == Guid.Empty ||
                action.HostId == Guid.Empty ||
                action.PaneId == Guid.Empty ||
                !Enum.IsDefined(action.Status) ||
                action.Label is null ||
                action.Input is null ||
                action.TargetIdentity is null ||
                action.Host is null ||
                action.Account is null ||
                action.WorkingDirectory is null ||
                action.Impact is null ||
                action.Summary is null ||
                action.Label.Length > 512 ||
                action.Input.Length > 4096 ||
                action.TargetIdentity.Length > 4096 ||
                action.Host.Length > 512 ||
                action.Account.Length > 512 ||
                action.WorkingDirectory.Length > 4096 ||
                action.Name is { Length: > 255 } ||
                action.Command is { Length: > ShellCommandPolicy.MaximumCommandCharacters } ||
                action.Purpose is { Length: > ShellCommandPolicy.MaximumPurposeCharacters } ||
                action.TimeoutSeconds is { } timeout &&
                (timeout < ShellCommandPolicy.MinimumTimeoutSeconds ||
                 timeout > ShellCommandPolicy.MaximumTimeoutSeconds) ||
                action.Impact.Length > 4096 ||
                action.Summary.Length > 16 * 1024 ||
                action.Output is { Length: > 32 * 1024 })
            {
                throw InvalidRecord();
            }
        }

        var permissionHashes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var permissionHash in transcript.SshPermissionHashes)
        {
            if (string.IsNullOrWhiteSpace(permissionHash) ||
                permissionHash.Length != 64 ||
                permissionHash.Any(
                    static character => !char.IsAsciiHexDigit(character)) ||
                !permissionHashes.Add(permissionHash))
            {
                throw InvalidRecord();
            }
        }
    }

    private static void ValidateConversationId(Guid conversationId)
    {
        if (conversationId == Guid.Empty)
        {
            throw InvalidRecord();
        }
    }

    private static AiHistoryException InvalidRecord()
    {
        return new AiHistoryException(
            AiHistoryError.InvalidRecord,
            "The AI history record is invalid.");
    }

    private static AiHistoryException StorageFailure()
    {
        return new AiHistoryException(
            AiHistoryError.StorageUnavailable,
            "AI history storage is unavailable.");
    }
}
