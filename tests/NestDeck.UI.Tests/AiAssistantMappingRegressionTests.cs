using System.Globalization;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.Core.AI;
using NestDeck.Core.Hosts;
using NestDeck.Services.Ai;
using NestDeck.Resources;
using NestDeck.ViewModels.Ai;

namespace NestDeck.UI.Tests;

[TestClass]
public sealed class AiAssistantMappingRegressionTests
{
    private CultureInfo _originalCulture = null!;

    [TestInitialize]
    public void Initialize()
    {
        _originalCulture = Strings.Culture;
        Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
    }

    [TestCleanup]
    public void Cleanup()
    {
        Strings.UseCulture(_originalCulture);
    }

    [TestMethod]
    public async Task ArchiveLiveSession_WhileViewingHistory_NewConversationLeavesArchive()
    {
        var history = new MemoryHistoryService();
        var host = CreateHost();
        var liveSessionId = Guid.NewGuid();
        var archivedSessionId = Guid.NewGuid();
        var archivedConversationId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        history.Seed(
            new AiHistorySummary(
                archivedConversationId,
                archivedSessionId,
                host.Id,
                host.Protocol,
                "archived conversation",
                now),
            new AiMessage(AiRole.User, "archived question"),
            new AiMessage(AiRole.Assistant, "archived answer"));

        using var viewModel = new AiAssistantViewModel(
            new MemoryChatService(),
            null,
            history);
        viewModel.UpdateLiveSessions([liveSessionId]);
        viewModel.BindSession(
            liveSessionId,
            host,
            isConnected: true,
            paneId: Guid.NewGuid());
        await viewModel.OpenAsync();
        await SendTurnAsync(viewModel, "live question");

        var archived = viewModel.Conversations.Single(
            item => item.ConversationId == archivedConversationId);
        await archived.OpenCommand.ExecuteAsync(null);
        Assert.IsTrue(viewModel.IsArchived);

        viewModel.ArchiveSession(liveSessionId);
        viewModel.NewConversationCommand.Execute(null);

        Assert.IsFalse(viewModel.IsArchived);
        Assert.IsTrue(viewModel.IsStandalone);
        Assert.AreEqual(0, viewModel.Messages.Count);
    }

    [TestMethod]
    public async Task DeletingLastArchivedConversation_ReconnectStartsFreshMapping()
    {
        var history = new MemoryHistoryService();
        var host = CreateHost();
        var sessionId = Guid.NewGuid();
        var paneId = Guid.NewGuid();
        using var viewModel = new AiAssistantViewModel(
            new MemoryChatService(),
            null,
            history);
        viewModel.BindSession(
            sessionId,
            host,
            isConnected: true,
            paneId);
        await viewModel.OpenAsync();
        await SendTurnAsync(viewModel, "archived question");
        var archivedConversationId = viewModel.Conversations
            .Single(static item => item.IsCurrent)
            .ConversationId;

        viewModel.ArchiveSession(sessionId);
        Assert.IsTrue(await viewModel.DeleteHistoryByIdAsync(
            archivedConversationId));
        Assert.IsFalse(viewModel.IsSessionArchived(sessionId));

        viewModel.BindSession(
            sessionId,
            host,
            isConnected: true,
            paneId);

        Assert.IsFalse(viewModel.IsArchived);
        Assert.AreEqual(0, viewModel.Messages.Count);
        Assert.IsFalse(viewModel.Conversations.Any(
            item => item.ConversationId == archivedConversationId));
        await SendTurnAsync(viewModel, "fresh question");
        Assert.AreEqual("fresh question", viewModel.Messages[0].Text);
    }

    [TestMethod]
    public async Task LoadingHistory_ExpiresPendingSshAction()
    {
        var history = new MemoryHistoryService();
        var host = CreateHost();
        var conversationId = Guid.NewGuid();
        var actionId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var summary = new AiHistorySummary(
            conversationId,
            SessionId: null,
            host.Id,
            host.Protocol,
            "old conversation",
            now);
        history.Seed(
            new AiHistoryTranscript(
                summary,
                [
                    new AiMessage(AiRole.User, "run the old command"),
                    new AiMessage(AiRole.Assistant, "approval required"),
                ],
                [
                    new AiSshActionHistoryRecord(
                        actionId,
                        MessageSequence: 1,
                        new AiSshActionTool(
                            AiSshActionKind.RunShellCommand,
                            Guid.NewGuid().ToString("N")),
                        TargetIdentity: "target",
                        Label: "Run command",
                        Input: host.Name,
                        SessionId: Guid.NewGuid(),
                        host.Id,
                        Generation: 1,
                        PaneId: Guid.NewGuid(),
                        Host: "operator@192.0.2.91:22",
                        Account: "operator",
                        WorkingDirectory: "/tmp",
                        Name: null,
                        Command: "true",
                        TimeoutSeconds: 30,
                        Purpose: "legacy approval",
                        Impact: "runs one command",
                        CreatedAt: now,
                        AiSshActionHistoryStatus.Pending,
                        Summary: "pending",
                        Output: null,
                        CanUseResult: false),
                ],
                ["stale-permission-hash"]));
        using var viewModel = new AiAssistantViewModel(
            new MemoryChatService(),
            null,
            history);
        await viewModel.OpenAsync();
        await viewModel.Conversations
            .Single(item => item.ConversationId == conversationId)
            .OpenCommand.ExecuteAsync(null);

        var message = viewModel.Messages.Last(static item => item.IsAssistant);
        var activity = viewModel.GetSshActions(message.Id).Single();
        Assert.AreEqual(AiSshActionActivityStatus.Expired, activity.Status);
        Assert.IsFalse(activity.CanApprove);
    }

    private static async Task SendTurnAsync(
        AiAssistantViewModel viewModel,
        string text)
    {
        viewModel.Draft = text;
        await viewModel.SubmitDraftCommand.ExecuteAsync(null);
    }

    private static HostProfile CreateHost()
    {
        return new HostProfile
        {
            Id = Guid.NewGuid(),
            Name = "Mapping regression",
            Address = "192.0.2.91",
            Port = 22,
            Username = "operator",
            Protocol = ConnectionProtocol.Ssh,
        };
    }

    private sealed class MemoryChatService : IAiChatService
    {
        private readonly object _revisionIdentity = new();
        private readonly object _serviceIdentity = new();

        public AiSettingsSnapshot Settings { get; } = new(
            "https://api.example.test/v1",
            "model-a",
            AiProtocol.OpenAiChatCompletions,
            HasApiKey: true);

        public Task<AiSettingsSnapshot> GetSettingsAsync(
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(Settings);
        }

        public Task<AiChatPreview> PrepareAsync(
            Guid conversationId,
            HostProfile? host,
            string draft,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(new AiChatPreview(
                conversationId,
                draft,
                Settings.Model,
                _serviceIdentity,
                _revisionIdentity));
        }

        public Task<string> SendAsync(
            AiChatPreview preview,
            IReadOnlyList<AiMessage> earlierMessages,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult("answer");
        }

        public void ForgetConversation(Guid conversationId)
        {
        }
    }

    private sealed class MemoryHistoryService : IAiConversationHistoryService
    {
        private readonly Dictionary<Guid, AiHistoryTranscript> _records = [];

        public void Seed(
            AiHistorySummary summary,
            params AiMessage[] messages)
        {
            _records[summary.ConversationId] =
                new AiHistoryTranscript(summary, messages);
        }

        public void Seed(AiHistoryTranscript transcript)
        {
            _records[transcript.Summary.ConversationId] = transcript;
        }

        public Task<IReadOnlyList<AiHistorySummary>> ListAsync(
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult<IReadOnlyList<AiHistorySummary>>(
                _records.Values
                    .Select(static transcript => transcript.Summary)
                    .OrderByDescending(static summary =>
                        summary.LastActivityUtc)
                    .ThenBy(static summary => summary.ConversationId)
                    .ToArray());
        }

        public Task<AiHistoryTranscript?> GetAsync(
            Guid conversationId,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(
                _records.GetValueOrDefault(conversationId));
        }

        public Task<AiHistoryWriteStatus> SaveAsync(
            AiHistoryTranscript transcript,
            CancellationToken cancellationToken = default)
        {
            _records[transcript.Summary.ConversationId] = transcript;
            return Task.FromResult(AiHistoryWriteStatus.Saved);
        }

        public Task DeleteAsync(
            Guid conversationId,
            CancellationToken cancellationToken = default)
        {
            _records.Remove(conversationId);
            return Task.CompletedTask;
        }
    }
}
