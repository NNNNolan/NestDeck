using System.Data.Common;
using System.Globalization;
using System.Text;
using Microsoft.Data.Sqlite;
using NestDeck.Core.Events;

namespace NestDeck.Data.Hosts;

public sealed partial class SqliteHostStore : IEventLogStore
{
    /// <inheritdoc />
    public async Task<EventLogEntry> AddAsync(
        EventLogDraft draft,
        DateTimeOffset occurredUtc,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(draft);
        try
        {
            await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
            await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO EventLog (
                    OccurredUtcTicks, Protocol, Category, Stage, FailureReason,
                    HostId, SessionId, TaskId)
                SELECT
                    $occurredUtcTicks, $protocol, $category, $stage, $failureReason,
                    $hostId, $sessionId, $taskId
                WHERE $isActionIntent = 0 OR NOT EXISTS (
                    SELECT 1 FROM EventLog
                    WHERE Category = $category AND TaskId = $taskId)
                RETURNING Id;
                """;
            var isActionIntent = draft.Category == EventCategory.AiOperation &&
                                 draft.Stage == EventStage.Unknown &&
                                 draft.TaskId.HasValue;
            command.Parameters.AddWithValue("$isActionIntent", isActionIntent ? 1 : 0);
            command.Parameters.AddWithValue("$occurredUtcTicks", occurredUtc.UtcTicks);
            command.Parameters.AddWithValue("$protocol", (int)draft.Protocol);
            command.Parameters.AddWithValue("$category", (int)draft.Category);
            command.Parameters.AddWithValue("$stage", (int)draft.Stage);
            command.Parameters.AddWithValue(
                "$failureReason",
                draft.FailureReason is { } failureReason ? (int)failureReason : DBNull.Value);
            AddNullableGuidParameter(command, "$hostId", draft.HostId);
            AddNullableGuidParameter(command, "$sessionId", draft.SessionId);
            AddNullableGuidParameter(command, "$taskId", draft.TaskId);

            var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            if (value is null)
            {
                throw new EventLogException(
                    EventLogError.AlreadyRecorded, "This AI operation is already recorded.");
            }

            var id = Convert.ToInt64(value, CultureInfo.InvariantCulture);
            return ToEntry(id, occurredUtc, draft);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (EventLogException)
        {
            throw;
        }
        catch (Exception exception)
        {
            throw StorageFailure(exception);
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<EventLogEntry>> QueryAsync(
        EventLogQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.HostIds is { Count: 0 } ||
            query.Protocols is { Count: 0 } ||
            query.Categories is { Count: 0 } ||
            query.Stages is { Count: 0 })
        {
            return [];
        }

        try
        {
            await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
            await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            using var command = connection.CreateCommand();
            var sql = new StringBuilder(
                """
                SELECT Id, OccurredUtcTicks, Protocol, Category, Stage, FailureReason,
                       HostId, SessionId, TaskId
                FROM EventLog
                WHERE OccurredUtcTicks >= $fromUtcTicks
                  AND OccurredUtcTicks < $toUtcTicks
                """);
            command.Parameters.AddWithValue("$fromUtcTicks", query.FromUtc.UtcTicks);
            command.Parameters.AddWithValue("$toUtcTicks", query.ToUtcExclusive.UtcTicks);

            AppendGuidFilter(command, sql, "HostId", "host", query.HostIds);
            AppendEnumFilter(command, sql, "Protocol", "protocol", query.Protocols);
            AppendEnumFilter(command, sql, "Category", "category", query.Categories);
            AppendEnumFilter(command, sql, "Stage", "stage", query.Stages);
            sql.Append(" ORDER BY OccurredUtcTicks DESC, Id DESC;");
            command.CommandText = sql.ToString();

            var entries = new List<EventLogEntry>();
            await using var reader = await command
                .ExecuteReaderAsync(cancellationToken)
                .ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                entries.Add(ReadEntry(reader));
            }

            return Array.AsReadOnly(entries.ToArray());
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (EventLogException)
        {
            throw;
        }
        catch (Exception exception)
        {
            throw StorageFailure(exception);
        }
    }

    /// <inheritdoc />
    public async Task<int> DeleteBeforeAsync(
        DateTimeOffset cutoffUtc,
        CancellationToken cancellationToken = default)
    {
        try
        {
            await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
            await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            using var command = connection.CreateCommand();
            command.CommandText = """
                DELETE FROM EventLog
                WHERE OccurredUtcTicks < $cutoffUtcTicks;
                """;
            command.Parameters.AddWithValue("$cutoffUtcTicks", cutoffUtc.UtcTicks);
            return await command
                .ExecuteNonQueryAsync(cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (EventLogException)
        {
            throw;
        }
        catch (Exception exception)
        {
            throw StorageFailure(exception);
        }
    }

    private static void AppendGuidFilter(
        SqliteCommand command,
        StringBuilder sql,
        string column,
        string prefix,
        IReadOnlyCollection<Guid>? values)
    {
        if (values is null)
        {
            return;
        }

        sql.Append(" AND ").Append(column).Append(" IN (");
        var index = 0;
        foreach (var value in values)
        {
            if (index > 0)
            {
                sql.Append(", ");
            }

            var parameterName = $"${prefix}{index++}";
            sql.Append(parameterName);
            command.Parameters.AddWithValue(parameterName, value.ToString("D"));
        }

        sql.Append(')');
    }

    private static void AppendEnumFilter<T>(
        SqliteCommand command,
        StringBuilder sql,
        string column,
        string prefix,
        IReadOnlyCollection<T>? values)
        where T : struct, Enum
    {
        if (values is null)
        {
            return;
        }

        sql.Append(" AND ").Append(column).Append(" IN (");
        var index = 0;
        foreach (var value in values)
        {
            if (index > 0)
            {
                sql.Append(", ");
            }

            var parameterName = $"${prefix}{index++}";
            sql.Append(parameterName);
            command.Parameters.AddWithValue(parameterName, Convert.ToInt32(value, CultureInfo.InvariantCulture));
        }

        sql.Append(')');
    }

    private static EventLogEntry ReadEntry(DbDataReader reader)
    {
        return new EventLogEntry
        {
            Id = reader.GetInt64(0),
            OccurredUtc = new DateTimeOffset(reader.GetInt64(1), TimeSpan.Zero),
            Protocol = (EventProtocol)reader.GetInt32(2),
            Category = (EventCategory)reader.GetInt32(3),
            Stage = (EventStage)reader.GetInt32(4),
            FailureReason = reader.IsDBNull(5)
                ? null
                : (EventFailureReason)reader.GetInt32(5),
            HostId = ReadNullableGuid(reader, 6),
            SessionId = ReadNullableGuid(reader, 7),
            TaskId = ReadNullableGuid(reader, 8),
        };
    }

    private static EventLogEntry ToEntry(
        long id,
        DateTimeOffset occurredUtc,
        EventLogDraft draft)
    {
        return new EventLogEntry
        {
            Id = id,
            OccurredUtc = occurredUtc.ToUniversalTime(),
            Protocol = draft.Protocol,
            Category = draft.Category,
            Stage = draft.Stage,
            FailureReason = draft.FailureReason,
            HostId = draft.HostId,
            SessionId = draft.SessionId,
            TaskId = draft.TaskId,
        };
    }

    private static Guid? ReadNullableGuid(DbDataReader reader, int ordinal)
    {
        return reader.IsDBNull(ordinal) ? null : Guid.Parse(reader.GetString(ordinal));
    }

    private static void AddNullableGuidParameter(
        SqliteCommand command,
        string name,
        Guid? value)
    {
        command.Parameters.AddWithValue(name, value is { } id ? id.ToString("D") : DBNull.Value);
    }

    private static EventLogException StorageFailure(Exception exception)
    {
        return new EventLogException(
            EventLogError.StorageUnavailable,
            "Event log storage is unavailable.",
            exception);
    }
}
