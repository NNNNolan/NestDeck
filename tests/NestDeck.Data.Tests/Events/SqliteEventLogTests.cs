using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.Core.Events;
using NestDeck.Data.Hosts;

namespace NestDeck.Data.Tests.Events;

[TestClass]
public sealed class SqliteEventLogTests : IDisposable
{
    private string _testDirectory = null!;
    private string _databasePath = null!;
    private SqliteHostStore _store = null!;

    [TestInitialize]
    public void Initialize()
    {
        _testDirectory = Path.Combine(
            Path.GetTempPath(),
            "NestDeck.Tests",
            Guid.NewGuid().ToString("N"));
        _databasePath = Path.Combine(_testDirectory, "remote.db");
        _store = new SqliteHostStore(_databasePath);
    }

    [TestCleanup]
    public void Cleanup() => Dispose();

    public void Dispose()
    {
        _store.Dispose();
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_testDirectory))
        {
            Directory.Delete(_testDirectory, recursive: true);
        }

        GC.SuppressFinalize(this);
    }

    [TestMethod]
    public async Task AiOperationIntent_DuplicateAcrossStoresPreservesSingleAdmissionAndFinalResult()
    {
        using var secondStore = new SqliteHostStore(_databasePath);
        var now = DateTimeOffset.UtcNow;
        var draft = new EventLogDraft
        {
            Protocol = EventProtocol.Ssh,
            Category = EventCategory.AiOperation,
            Stage = EventStage.Unknown,
            TaskId = Guid.NewGuid(),
        };
        _ = await _store.AddAsync(draft, now);

        var duplicate = await Assert.ThrowsExactlyAsync<EventLogException>(
            () => secondStore.AddAsync(draft, now));
        Assert.AreEqual(EventLogError.AlreadyRecorded, duplicate.Error);
        _ = await secondStore.AddAsync(draft with { Stage = EventStage.Succeeded }, now);

        var events = await _store.QueryAsync(new EventLogQuery
        {
            FromUtc = now.AddMinutes(-1),
            ToUtcExclusive = now.AddMinutes(1),
        });
        CollectionAssert.AreEqual(
            new[] { EventStage.Succeeded, EventStage.Unknown },
            events.Select(entry => entry.Stage).ToArray());
    }

    [TestMethod]
    public async Task Query_UsesUtcHalfOpenIntervalAndStableDescendingOrder()
    {
        var hostId = Guid.NewGuid();
        var from = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var to = from.AddDays(1);
        var first = await AddAsync(
            hostId,
            EventProtocol.Ssh,
            EventCategory.Connection,
            from);
        var second = await AddAsync(
            hostId,
            EventProtocol.Ssh,
            EventCategory.Authentication,
            from);
        var latest = await AddAsync(
            Guid.NewGuid(),
            EventProtocol.Rdp,
            EventCategory.Connection,
            from.AddHours(12));
        _ = await AddAsync(
            hostId,
            EventProtocol.Ssh,
            EventCategory.Connection,
            from.AddTicks(-1));
        _ = await AddAsync(
            hostId,
            EventProtocol.Ssh,
            EventCategory.Connection,
            to);

        var entries = await _store.QueryAsync(new EventLogQuery
        {
            FromUtc = from,
            ToUtcExclusive = to,
            HostIds = [hostId],
        });

        CollectionAssert.AreEqual(
            new[] { second.Id, first.Id },
            entries.Select(entry => entry.Id).ToArray());
        Assert.AreEqual(from, entries[1].OccurredUtc);
        Assert.AreEqual(TimeSpan.Zero, entries[1].OccurredUtc.Offset);

        var all = await _store.QueryAsync(new EventLogQuery
        {
            FromUtc = from,
            ToUtcExclusive = to,
        });
        CollectionAssert.AreEqual(
            new[] { latest.Id, second.Id, first.Id },
            all.Select(entry => entry.Id).ToArray());
    }

    [TestMethod]
    public async Task Query_AppliesClosedProtocolCategoryAndStageFilters()
    {
        var hostId = Guid.NewGuid();
        var occurred = new DateTimeOffset(2026, 2, 3, 4, 5, 6, TimeSpan.Zero);
        var target = await AddAsync(
            hostId,
            EventProtocol.Sftp,
            EventCategory.Sftp,
            occurred,
            EventStage.Cancelled);
        _ = await AddAsync(
            hostId,
            EventProtocol.Ssh,
            EventCategory.Connection,
            occurred,
            EventStage.Succeeded);

        var entries = await _store.QueryAsync(new EventLogQuery
        {
            FromUtc = occurred.AddMinutes(-1),
            ToUtcExclusive = occurred.AddMinutes(1),
            Protocols = [EventProtocol.Sftp],
            Categories = [EventCategory.Sftp],
            Stages = [EventStage.Cancelled],
        });

        Assert.AreEqual(1, entries.Count);
        Assert.AreEqual(target.Id, entries[0].Id);
    }

    [TestMethod]
    public async Task DeleteBefore_RemovesOnlyEventsStrictlyOlderThanCutoff()
    {
        var hostId = Guid.NewGuid();
        var cutoff = new DateTimeOffset(2026, 6, 10, 12, 0, 0, TimeSpan.Zero);
        _ = await AddAsync(
            hostId,
            EventProtocol.Ssh,
            EventCategory.Connection,
            cutoff.AddTicks(-1));
        var boundary = await AddAsync(
            hostId,
            EventProtocol.Ssh,
            EventCategory.Connection,
            cutoff);
        var newer = await AddAsync(
            hostId,
            EventProtocol.Ssh,
            EventCategory.Connection,
            cutoff.AddTicks(1));

        var deleted = await _store.DeleteBeforeAsync(cutoff);

        Assert.AreEqual(1, deleted);
        var entries = await _store.QueryAsync(new EventLogQuery
        {
            FromUtc = cutoff.AddDays(-1),
            ToUtcExclusive = cutoff.AddDays(1),
        });
        CollectionAssert.AreEqual(
            new[] { newer.Id, boundary.Id },
            entries.Select(entry => entry.Id).ToArray());
    }

    [TestMethod]
    public async Task EventTable_HasOnlyClosedAndLocalIdentifierColumns()
    {
        _ = await _store.ListAsync();

        await using var connection = new SqliteConnection(
            $"Data Source={_databasePath};Mode=ReadOnly");
        await connection.OpenAsync();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT name
            FROM pragma_table_info('EventLog')
            ORDER BY cid;
            """;
        var columns = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            columns.Add(reader.GetString(0));
        }

        CollectionAssert.AreEqual(
            new[]
            {
                "Id",
                "OccurredUtcTicks",
                "Protocol",
                "Category",
                "Stage",
                "FailureReason",
                "HostId",
                "SessionId",
                "TaskId",
            },
            columns);
    }

    [TestMethod]
    public async Task Entry_SerializesWithoutFreeFormContent()
    {
        var entry = await AddAsync(
            Guid.NewGuid(),
            EventProtocol.Ssh,
            EventCategory.Connection,
            new DateTimeOffset(2026, 3, 4, 5, 6, 7, TimeSpan.Zero),
            EventStage.Failed,
            EventFailureReason.Timeout);

        var json = JsonSerializer.Serialize(
            entry,
            new JsonSerializerOptions
            {
                Converters =
                {
                    new JsonStringEnumConverter(JsonNamingPolicy.CamelCase)
                }
            });

        StringAssert.Contains(json, "OccurredUtc");
        StringAssert.Contains(json, "\"timeout\"");
        Assert.IsFalse(json.Contains("Exception", StringComparison.OrdinalIgnoreCase));
        Assert.IsFalse(json.Contains("Message", StringComparison.OrdinalIgnoreCase));
        Assert.IsFalse(json.Contains("Address", StringComparison.OrdinalIgnoreCase));
        Assert.IsFalse(json.Contains("Username", StringComparison.OrdinalIgnoreCase));
    }

    private Task<EventLogEntry> AddAsync(
        Guid hostId,
        EventProtocol protocol,
        EventCategory category,
        DateTimeOffset occurredUtc,
        EventStage stage = EventStage.Succeeded,
        EventFailureReason? failureReason = null)
    {
        return _store.AddAsync(
            new EventLogDraft
            {
                Protocol = protocol,
                Category = category,
                Stage = stage,
                FailureReason = failureReason,
                HostId = hostId,
                SessionId = Guid.NewGuid(),
            },
            occurredUtc);
    }
}
