using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.Core.AI;
using NestDeck.Core.Hosts;
using NestDeck.Data.Hosts;

namespace NestDeck.Data.Tests.Ai;

[TestClass]
public sealed class SqliteAiHistoryTests : IDisposable
{
    private string _testDirectory = null!;
    private string _databasePath = null!;
    private SqliteHostStore _store = null!;
    private IAiHistoryStore _history = null!;

    [TestInitialize]
    public void Initialize()
    {
        _testDirectory = Path.Combine(
            Path.GetTempPath(),
            "NestDeck.Tests",
            Guid.NewGuid().ToString("N"));
        _databasePath = Path.Combine(_testDirectory, "remote.db");
        _store = new SqliteHostStore(_databasePath);
        _history = _store;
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
    public async Task UpsertListAndGet_KeepAllRecordsInStableOrderAndReplaceAtomically()
    {
        var start = new DateTimeOffset(2026, 12, 7, 0, 0, 0, TimeSpan.Zero);
        var firstId = Guid.NewGuid();
        for (var index = 0; index < 70; index++)
        {
            var id = index == 0 ? firstId : Guid.NewGuid();
            var transcript = CreateTranscript(
                id,
                $"title {index}",
                start.AddMinutes(index),
                $"question {index}",
                $"answer {index}");
            Assert.AreEqual(
                AiHistoryWriteStatus.Saved,
                await _history.UpsertAsync(transcript));
        }

        var updated = CreateTranscript(
            firstId,
            "updated title",
            start.AddHours(2),
            "replacement question",
            "replacement answer");
        Assert.AreEqual(
            AiHistoryWriteStatus.Saved,
            await _history.UpsertAsync(updated));

        var summaries = await _history.ListAsync();
        Assert.AreEqual(70, summaries.Count);
        Assert.AreEqual(firstId, summaries[0].ConversationId);
        Assert.AreEqual("updated title", summaries[0].Title);
        Assert.AreEqual(start.AddHours(2), summaries[0].LastActivityUtc);
        for (var index = 1; index < summaries.Count; index++)
        {
            Assert.IsTrue(
                summaries[index - 1].LastActivityUtc >=
                summaries[index].LastActivityUtc);
        }

        var loaded = await _history.GetAsync(firstId);
        Assert.IsNotNull(loaded);
        CollectionAssert.AreEqual(
            new[] { "replacement question", "replacement answer" },
            loaded.Messages.Select(static message => message.Content).ToArray());
        Assert.AreEqual("updated title", loaded.Summary.Title);
        Assert.AreEqual(2, loaded.Messages.Count);
        CollectionAssert.AreEqual(
            new[] { AiRole.User, AiRole.Assistant },
            loaded.Messages.Select(static message => message.Role).ToArray());
    }

    [TestMethod]
    public async Task Upsert_UsesParametersForHostileText()
    {
        var id = Guid.NewGuid();
        const string hostile = "Robert'); DROP TABLE AiHistory;-- 'quoted'";

        Assert.AreEqual(
            AiHistoryWriteStatus.Saved,
            await _history.UpsertAsync(CreateTranscript(
                id,
                hostile,
                DateTimeOffset.UtcNow,
                hostile,
                "answer")));

        var loaded = await _history.GetAsync(id);
        Assert.IsNotNull(loaded);
        Assert.AreEqual(hostile, loaded.Summary.Title);
        Assert.AreEqual(hostile, loaded.Messages[0].Content);
        Assert.AreEqual(1, (await _history.ListAsync()).Count);
    }

    [TestMethod]
    public async Task Delete_RemovesTextAndLateUpsertCannotResurrect()
    {
        var id = Guid.NewGuid();
        Assert.AreEqual(
            AiHistoryWriteStatus.Saved,
            await _history.UpsertAsync(CreateTranscript(
                id,
                "sensitive safe title",
                DateTimeOffset.UtcNow,
                "safe question",
                "safe answer")));

        await _history.DeleteAsync(id);

        Assert.IsNull(await _history.GetAsync(id));
        Assert.AreEqual(0, (await _history.ListAsync()).Count);
        await using (var connection = new SqliteConnection(
                         $"Data Source={_databasePath};Mode=ReadOnly"))
        {
            await connection.OpenAsync();
            using var summaryCommand = connection.CreateCommand();
            summaryCommand.CommandText = """
                SELECT SessionId, HostId, Protocol, Title, LastActivityUtcTicks, IsDeleted
                FROM AiHistory
                WHERE ConversationId = $conversationId;
                """;
            summaryCommand.Parameters.AddWithValue(
                "$conversationId",
                id.ToString("D"));
            await using var reader = await summaryCommand.ExecuteReaderAsync();
            Assert.IsTrue(await reader.ReadAsync());
            Assert.IsTrue(reader.IsDBNull(0));
            Assert.IsTrue(reader.IsDBNull(1));
            Assert.IsTrue(reader.IsDBNull(2));
            Assert.AreEqual(string.Empty, reader.GetString(3));
            Assert.AreEqual(0, reader.GetInt64(4));
            Assert.AreEqual(1, reader.GetInt32(5));
            await reader.CloseAsync();

            using var messagesCommand = connection.CreateCommand();
            messagesCommand.CommandText =
                "SELECT COUNT(*) FROM AiHistoryMessages WHERE ConversationId = $conversationId;";
            messagesCommand.Parameters.AddWithValue(
                "$conversationId",
                id.ToString("D"));
            Assert.AreEqual(
                0,
                Convert.ToInt32(await messagesCommand.ExecuteScalarAsync()));
        }

        Assert.AreEqual(
            AiHistoryWriteStatus.Deleted,
            await _history.UpsertAsync(CreateTranscript(
                id,
                "late title",
                DateTimeOffset.UtcNow.AddMinutes(1),
                "late question",
                "late answer")));
        Assert.IsNull(await _history.GetAsync(id));
        Assert.AreEqual(0, (await _history.ListAsync()).Count);
    }

    [TestMethod]
    public async Task ConcurrentUpsertAndDelete_DeletionWinsAcrossStoreInstances()
    {
        var id = Guid.NewGuid();
        using var secondStore = new SqliteHostStore(_databasePath);
        IAiHistoryStore secondHistory = secondStore;
        _ = await _history.ListAsync();
        _ = await secondHistory.ListAsync();
        var transcript = CreateTranscript(
            id,
            "concurrent title",
            DateTimeOffset.UtcNow,
            "concurrent question",
            "concurrent answer");

        await Task.WhenAll(
            _history.UpsertAsync(transcript),
            secondHistory.DeleteAsync(id));

        Assert.IsNull(await _history.GetAsync(id));
        Assert.IsNull(await secondHistory.GetAsync(id));
        Assert.AreEqual(0, (await _history.ListAsync()).Count);
        Assert.AreEqual(
            AiHistoryWriteStatus.Deleted,
            await secondHistory.UpsertAsync(transcript));
    }

    private static AiHistoryTranscript CreateTranscript(
        Guid id,
        string title,
        DateTimeOffset lastActivityUtc,
        string question,
        string answer)
    {
        return new AiHistoryTranscript(
            new AiHistorySummary(
                id,
                Guid.NewGuid(),
                Guid.NewGuid(),
                ConnectionProtocol.Ssh,
                title,
                lastActivityUtc),
            [
                new AiMessage(AiRole.User, question),
                new AiMessage(AiRole.Assistant, answer),
            ]);
    }
}
