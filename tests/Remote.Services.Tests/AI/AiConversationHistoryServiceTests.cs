using Microsoft.VisualStudio.TestTools.UnitTesting;
using Remote.Core.AI;
using Remote.Core.Hosts;
using Remote.Security;
using Remote.Services.Ai;

namespace Remote.Services.Tests.AI;

[TestClass]
public sealed class AiConversationHistoryServiceTests
{
    [TestMethod]
    public async Task SaveAsync_DerivesSafeTitleAndUsesServiceTime()
    {
        var store = new RecordingHistoryStore();
        var now = new DateTimeOffset(2026, 12, 7, 10, 11, 12, TimeSpan.Zero);
        var service = CreateService(store, now);
        var id = Guid.NewGuid();
        var sessionId = Guid.NewGuid();
        var hostId = Guid.NewGuid();
        var callerTitle = new string('x', 200);
        var transcript = new AiHistoryTranscript(
            new AiHistorySummary(
                id,
                sessionId,
                hostId,
                ConnectionProtocol.Ssh,
                callerTitle,
                now.AddDays(-1)),
            [
                new AiMessage(
                    AiRole.User,
                    "  First line\n\n second\tline  "),
                new AiMessage(AiRole.Assistant, "safe answer"),
            ]);

        var result = await service.SaveAsync(transcript);

        Assert.AreEqual(AiHistoryWriteStatus.Saved, result);
        Assert.AreEqual(1, store.Upserts.Count);
        var saved = store.Upserts[0];
        Assert.AreEqual(id, saved.Summary.ConversationId);
        Assert.AreEqual(sessionId, saved.Summary.SessionId);
        Assert.AreEqual(hostId, saved.Summary.HostId);
        Assert.AreEqual(ConnectionProtocol.Ssh, saved.Summary.Protocol);
        Assert.AreEqual("First line second line", saved.Summary.Title);
        Assert.AreEqual(now, saved.Summary.LastActivityUtc);
        Assert.AreEqual(TimeSpan.Zero, saved.Summary.LastActivityUtc.Offset);
        Assert.AreEqual("  First line\n\n second\tline  ", saved.Messages[0].Content);
    }

    [TestMethod]
    public async Task SaveAsync_RejectsUnsafeOrBoundInvalidTranscripts()
    {
        var unsafeMessages = new IReadOnlyList<AiMessage>[]
        {
            [new AiMessage(AiRole.User, "Authorization: Bearer opaque")],
            [new AiMessage(AiRole.User, "host 10.20.30.40")],
            [new AiMessage(AiRole.User, "safe\u001b[31mred")],
            [new AiMessage((AiRole)int.MaxValue, "safe")],
            [],
            Enumerable
                .Range(0, AiConversationHistoryService.MaximumMessages + 1)
                .Select(static _ => new AiMessage(AiRole.User, "safe"))
                .ToArray(),
        };

        foreach (var messages in unsafeMessages)
        {
            var store = new RecordingHistoryStore();
            var service = CreateService(store, DateTimeOffset.UtcNow);
            var transcript = new AiHistoryTranscript(
                new AiHistorySummary(
                    Guid.NewGuid(),
                    Guid.NewGuid(),
                    Guid.NewGuid(),
                    ConnectionProtocol.Ssh,
                    "title",
                    DateTimeOffset.UtcNow),
                messages);

            var error = await Assert.ThrowsExactlyAsync<AiHistoryException>(
                () => service.SaveAsync(transcript));

            Assert.AreEqual(AiHistoryError.InvalidRecord, error.Error);
            Assert.AreEqual(0, store.Upserts.Count);
        }
    }

    [TestMethod]
    public async Task DeleteAsync_BlocksLateSaveForSameConversation()
    {
        var store = new RecordingHistoryStore();
        var service = CreateService(
            store,
            new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero));
        var transcript = CreateSafeTranscript(Guid.NewGuid());

        Assert.AreEqual(
            AiHistoryWriteStatus.Saved,
            await service.SaveAsync(transcript));
        await service.DeleteAsync(transcript.Summary.ConversationId);

        Assert.AreEqual(
            AiHistoryWriteStatus.Deleted,
            await service.SaveAsync(transcript));
        Assert.IsNull(await service.GetAsync(transcript.Summary.ConversationId));
        Assert.AreEqual(0, (await service.ListAsync()).Count);
    }

    [TestMethod]
    public async Task GetAsync_RejectsUnsafeStoredText()
    {
        var store = new RecordingHistoryStore();
        var service = CreateService(store, DateTimeOffset.UtcNow);
        var transcript = CreateSafeTranscript(Guid.NewGuid());
        store.Stored = new AiHistoryTranscript(
            transcript.Summary,
            [
                new AiMessage(AiRole.User, "password=visible"),
                new AiMessage(AiRole.Assistant, "answer"),
            ]);

        var error = await Assert.ThrowsExactlyAsync<AiHistoryException>(
            () => service.GetAsync(transcript.Summary.ConversationId));

        Assert.AreEqual(AiHistoryError.InvalidRecord, error.Error);
    }

    [TestMethod]
    public async Task SaveAsync_PassesThroughDeletedStatusFromStore()
    {
        var store = new RecordingHistoryStore
        {
            NextWriteStatus = AiHistoryWriteStatus.Deleted,
        };
        var service = CreateService(store, DateTimeOffset.UtcNow);

        Assert.AreEqual(
            AiHistoryWriteStatus.Deleted,
            await service.SaveAsync(CreateSafeTranscript(Guid.NewGuid())));
    }

    private static AiConversationHistoryService CreateService(
        RecordingHistoryStore store,
        DateTimeOffset now)
    {
        return new AiConversationHistoryService(
            store,
            new SensitiveTextRedactor(),
            new ConversationAliasRegistry(),
            new FixedTimeProvider(now));
    }

    private static AiHistoryTranscript CreateSafeTranscript(Guid conversationId)
    {
        return new AiHistoryTranscript(
            new AiHistorySummary(
                conversationId,
                Guid.NewGuid(),
                Guid.NewGuid(),
                ConnectionProtocol.Ssh,
                "ignored title",
                DateTimeOffset.UtcNow.AddDays(-1)),
            [
                new AiMessage(AiRole.User, "safe question"),
                new AiMessage(AiRole.Assistant, "safe answer"),
            ]);
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class RecordingHistoryStore : IAiHistoryStore
    {
        public List<AiHistoryTranscript> Upserts { get; } = [];

        public List<Guid> Deletes { get; } = [];

        public AiHistoryTranscript? Stored { get; set; }

        public AiHistoryWriteStatus NextWriteStatus { get; set; } =
            AiHistoryWriteStatus.Saved;

        public Task<IReadOnlyList<AiHistorySummary>> ListAsync(
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            IReadOnlyList<AiHistorySummary> summaries = Stored is null
                ? []
                : [Stored.Summary];
            return Task.FromResult(summaries);
        }

        public Task<AiHistoryTranscript?> GetAsync(
            Guid conversationId,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(
                Stored?.Summary.ConversationId == conversationId
                    ? Stored
                    : null);
        }

        public Task<AiHistoryWriteStatus> UpsertAsync(
            AiHistoryTranscript transcript,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (NextWriteStatus == AiHistoryWriteStatus.Saved)
            {
                Upserts.Add(transcript);
                Stored = transcript;
            }

            return Task.FromResult(NextWriteStatus);
        }

        public Task DeleteAsync(
            Guid conversationId,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Deletes.Add(conversationId);
            if (Stored?.Summary.ConversationId == conversationId)
            {
                Stored = null;
            }

            NextWriteStatus = AiHistoryWriteStatus.Deleted;
            return Task.CompletedTask;
        }
    }
}
