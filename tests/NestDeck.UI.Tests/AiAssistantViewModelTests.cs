using System.Collections.Specialized;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.AI;
using NestDeck.Core.AI;
using NestDeck.Core.Hosts;
using NestDeck.Core.Security;
using NestDeck.Security;
using NestDeck.Services.Ai;
using NestDeck.Resources;
using NestDeck.ViewModels.Ai;

namespace NestDeck.UI.Tests;

[TestClass]
public sealed class AiAssistantViewModelTests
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
    public async Task SubmitDraft_SendsPreparedTextDirectly()
    {
        var service = new RecordingChatService();
        service.PrepareHandler = (conversationId, _, _, _) =>
            Task.FromResult(
                service.CreatePreview(conversationId, "[user1] safe text"));
        using var viewModel = await CreateReadyViewModelAsync(service);

        viewModel.Draft = "private text";
        await viewModel.SubmitDraftCommand.ExecuteAsync(null);

        Assert.AreEqual(1, service.SendRequests.Count);
        Assert.AreEqual("[user1] safe text", service.SendRequests[0].Preview.Text);
        Assert.AreEqual(2, viewModel.Messages.Count);
        Assert.AreEqual("[user1] safe text", viewModel.Messages[0].Text);
        Assert.AreEqual(string.Empty, viewModel.Draft);
    }

    [TestMethod]
    public async Task SubmitDraft_PreparationFailureBlocksSend()
    {
        var service = new RecordingChatService
        {
            PrepareHandler = (_, _, _, _) => Task.FromException<AiChatPreview>(
                new AiServiceException(
                    AiErrorCategory.BlockedByLocalPolicy,
                    "synthetic preparation failure")),
        };
        using var viewModel = await CreateReadyViewModelAsync(service);

        viewModel.Draft = "private text";
        await viewModel.SubmitDraftCommand.ExecuteAsync(null);

        Assert.AreEqual(0, service.SendRequests.Count);
        Assert.AreEqual(AssistantStatusKind.Failed, viewModel.StatusKind);
        Assert.AreEqual(
            AiErrorCategory.BlockedByLocalPolicy,
            viewModel.ErrorCategory);
    }

    [TestMethod]
    public async Task LatePrepare_KeepsSendingCapturedDraftWithoutOverwritingNewDraft()
    {
        var service = new RecordingChatService();
        using var viewModel = await CreateReadyViewModelAsync(service);
        var prepareStarted = CreateSignal();
        var release = new TaskCompletionSource<AiChatPreview>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        Guid conversationId = Guid.Empty;
        service.PrepareHandler = async (id, _, _, _) =>
        {
            conversationId = id;
            prepareStarted.TrySetResult();
            return await release.Task;
        };

        viewModel.Draft = "old draft";
        var submit = viewModel.SubmitDraftCommand.ExecuteAsync(null);
        await prepareStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        viewModel.Draft = "unrelated new draft";
        release.SetResult(service.CreatePreview(conversationId, "old preview"));
        await submit.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.AreEqual("unrelated new draft", viewModel.Draft);
        Assert.AreEqual(1, service.SendRequests.Count);
        Assert.AreEqual("old preview", service.SendRequests[0].Preview.Text);
        Assert.AreEqual("old preview", viewModel.Messages[0].Text);
    }

    [TestMethod]
    public async Task SessionScopes_KeepDraftsSeparateForSameHost()
    {
        var service = new RecordingChatService();
        using var viewModel = await CreateReadyViewModelAsync(service);
        var host = CreateHost(ConnectionProtocol.Ssh);
        var firstSession = Guid.NewGuid();
        var secondSession = Guid.NewGuid();

        viewModel.BindSession(firstSession, host, isConnected: true);
        viewModel.Draft = "first draft";
        viewModel.BindSession(secondSession, host, isConnected: true);

        Assert.AreEqual(string.Empty, viewModel.Draft);

        viewModel.Draft = "second draft";
        viewModel.BindSession(firstSession, host, isConnected: true);
        Assert.AreEqual("first draft", viewModel.Draft);

        viewModel.BindSession(secondSession, host, isConnected: true);
        Assert.AreEqual("second draft", viewModel.Draft);
    }

    [TestMethod]
    public async Task SessionScopes_KeepPanesSeparateWithinOneSession()
    {
        var service = new RecordingChatService();
        var history = new RecordingHistoryService();
        using var viewModel = await CreateReadyViewModelAsync(service, history);
        var host = CreateHost(ConnectionProtocol.Ssh);
        var sessionId = Guid.NewGuid();
        var firstPaneId = Guid.NewGuid();
        var secondPaneId = Guid.NewGuid();

        viewModel.BindSession(
            sessionId, host, isConnected: true, paneId: firstPaneId);
        var firstConversationId = viewModel.ActiveConversationId;
        viewModel.Draft = "first pane draft";

        viewModel.BindSession(
            sessionId, host, isConnected: true, paneId: secondPaneId);
        var secondConversationId = viewModel.ActiveConversationId;
        Assert.AreNotEqual(firstConversationId, secondConversationId);
        Assert.AreEqual(string.Empty, viewModel.Draft);

        viewModel.Draft = "second pane draft";
        viewModel.BindSession(
            sessionId, host, isConnected: true, paneId: firstPaneId);
        Assert.AreEqual(firstConversationId, viewModel.ActiveConversationId);
        Assert.AreEqual("first pane draft", viewModel.Draft);

        await viewModel.SubmitDraftCommand.ExecuteAsync(null);
        Assert.AreEqual(2, viewModel.Messages.Count);
        Assert.AreEqual("first pane draft", viewModel.Messages[0].Text);

        viewModel.BindSession(
            sessionId, host, isConnected: true, paneId: secondPaneId);
        Assert.AreEqual(secondConversationId, viewModel.ActiveConversationId);
        Assert.AreEqual("second pane draft", viewModel.Draft);

        await viewModel.SubmitDraftCommand.ExecuteAsync(null);
        Assert.AreEqual(2, viewModel.Messages.Count);
        Assert.AreEqual("second pane draft", viewModel.Messages[0].Text);

        viewModel.BindSession(
            sessionId, host, isConnected: true, paneId: firstPaneId);
        Assert.AreEqual(firstConversationId, viewModel.ActiveConversationId);
        Assert.AreEqual("first pane draft", viewModel.Messages[0].Text);

        Assert.IsTrue(history.SavedTranscripts.All(
            transcript => transcript.Summary.SessionId == sessionId));
        CollectionAssert.AreEquivalent(
            new[] { firstConversationId, secondConversationId },
            history.SavedTranscripts
                .Select(transcript => transcript.Summary.ConversationId)
                .Distinct()
                .ToArray());
    }

    [TestMethod]
    public async Task DeletingConversationFromAnotherPane_DoesNotReviveOnPaneSwitch()
    {
        var service = new RecordingChatService();
        var history = new RecordingHistoryService();
        using var viewModel = await CreateReadyViewModelAsync(service, history);
        var host = CreateHost(ConnectionProtocol.Ssh);
        var sessionId = Guid.NewGuid();
        var firstPaneId = Guid.NewGuid();
        var secondPaneId = Guid.NewGuid();

        viewModel.BindSession(
            sessionId, host, isConnected: true, paneId: firstPaneId);
        await SendTurnAsync(viewModel, "first pane question");
        var deletedConversationId = viewModel.Conversations
            .Single(static item => item.IsCurrent)
            .ConversationId;

        viewModel.BindSession(
            sessionId, host, isConnected: true, paneId: secondPaneId);
        await SendTurnAsync(viewModel, "second pane question");
        Assert.IsTrue(await viewModel.DeleteHistoryByIdAsync(deletedConversationId));

        viewModel.BindSession(
            sessionId, host, isConnected: true, paneId: firstPaneId);
        Assert.AreEqual(string.Empty, viewModel.Draft);
        Assert.AreEqual(0, viewModel.Messages.Count);
        Assert.IsFalse(viewModel.Conversations.Any(
            item => item.ConversationId == deletedConversationId));

        await SendTurnAsync(viewModel, "fresh first pane question");
        Assert.AreEqual("fresh first pane question", viewModel.Messages[0].Text);

        viewModel.BindSession(
            sessionId, host, isConnected: true, paneId: secondPaneId);
        Assert.AreEqual("second pane question", viewModel.Messages[0].Text);
    }

    [TestMethod]
    public async Task SwitchingSessions_DiscardsLateSendResult()
    {
        var service = new RecordingChatService();
        using var viewModel = await CreateReadyViewModelAsync(service);
        var host = CreateHost(ConnectionProtocol.Ssh);
        var firstSession = Guid.NewGuid();
        var secondSession = Guid.NewGuid();
        var sendStarted = CreateSignal();
        var release = new TaskCompletionSource<string>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        service.SendHandler = async (_, _, _) =>
        {
            sendStarted.TrySetResult();
            return await release.Task;
        };

        viewModel.BindSession(firstSession, host, isConnected: true);
        viewModel.Draft = "first question";
        var send = viewModel.SubmitDraftCommand.ExecuteAsync(null);
        await sendStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        viewModel.BindSession(secondSession, host, isConnected: true);
        release.SetResult("late answer");
        await send.WaitAsync(TimeSpan.FromSeconds(5));

        viewModel.BindSession(firstSession, host, isConnected: true);

        Assert.AreEqual(1, viewModel.Messages.Count);
        Assert.IsTrue(viewModel.Messages[0].IsUser);
        Assert.AreEqual("first question", viewModel.Messages[0].Text);
    }

    [TestMethod]
    public async Task Stop_DiscardsLateAnswerAndKeepsSafeUserText()
    {
        var service = new RecordingChatService();
        using var viewModel = await CreateReadyViewModelAsync(service);
        var sendStarted = CreateSignal();
        var release = new TaskCompletionSource<string>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        service.SendHandler = async (_, _, _) =>
        {
            sendStarted.TrySetResult();
            return await release.Task;
        };

        viewModel.Draft = "question";
        var send = viewModel.SubmitDraftCommand.ExecuteAsync(null);
        await sendStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        viewModel.StopCommand.Execute(null);
        release.SetResult("late answer");
        await send.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.AreEqual(AssistantStatusKind.Cancelled, viewModel.StatusKind);
        Assert.AreEqual(1, viewModel.Messages.Count);
        Assert.IsTrue(viewModel.Messages[0].IsUser);
    }

    [TestMethod]
    public async Task Send_ClosesDraftBeforePersistenceAndCanStop()
    {
        var history = new RecordingHistoryService();
        var saveStarted = CreateSignal();
        var releaseSave = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        history.SaveHandler = async (_, _) =>
        {
            saveStarted.TrySetResult();
            await releaseSave.Task;
            return AiHistoryWriteStatus.Saved;
        };
        var service = new RecordingChatService();
        using var viewModel = await CreateReadyViewModelAsync(service, history);

        viewModel.Draft = "accepted question";
        var send = viewModel.SubmitDraftCommand.ExecuteAsync(null);
        await saveStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.AreEqual(AssistantStatusKind.Sending, viewModel.StatusKind);
        Assert.IsTrue(viewModel.CanStop);

        viewModel.StopCommand.Execute(null);
        releaseSave.SetResult();
        await send.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.AreEqual(0, service.SendRequests.Count);
        Assert.AreEqual(AssistantStatusKind.Cancelled, viewModel.StatusKind);
        Assert.AreEqual(1, viewModel.Messages.Count);
        Assert.AreEqual("accepted question", viewModel.Messages[0].Text);
    }

    [TestMethod]
    public async Task DestinationChange_StartsNewConversationWithoutOldHistory()
    {
        var service = new RecordingChatService();
        using var viewModel = await CreateReadyViewModelAsync(service);

        await SendTurnAsync(viewModel, "first question");
        Assert.AreEqual(2, viewModel.Messages.Count);
        Assert.AreEqual(0, service.SendRequests[0].EarlierMessages.Count);

        service.RevisionIdentity = new object();
        service.Settings = service.Settings with { Model = "model-b" };
        viewModel.Draft = "second question";
        await viewModel.SubmitDraftCommand.ExecuteAsync(null);

        Assert.AreEqual("model-b", viewModel.ModelName);
        Assert.IsTrue(
            service.PrepareRequests
                .Select(static request => request.ConversationId)
                .Distinct()
                .Count() >= 2);

        Assert.AreEqual(0, service.SendRequests[1].EarlierMessages.Count);
        Assert.AreEqual(2, viewModel.Conversations.Count);
        Assert.AreEqual("second question", viewModel.Messages[0].Text);
    }

    [TestMethod]
    public async Task SavedSettings_RefreshModelAndCancelInFlightSend()
    {
        var service = new RecordingChatService();
        using var viewModel = await CreateReadyViewModelAsync(service);
        Assert.AreEqual("model-a", viewModel.ModelName);
        var sendStarted = CreateSignal();
        var release = new TaskCompletionSource<string>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        service.SendHandler = async (_, _, _) =>
        {
            sendStarted.TrySetResult();
            return await release.Task;
        };

        viewModel.Draft = "question";
        var send = viewModel.SubmitDraftCommand.ExecuteAsync(null);
        await sendStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        service.Settings = service.Settings with { Model = "model-b" };
        await viewModel.NotifySettingsSavedAsync();
        release.SetResult("late answer");
        await send.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.AreEqual("model-b", viewModel.ModelName);
        Assert.AreEqual(1, viewModel.Messages.Count);
        Assert.IsTrue(viewModel.Messages[0].IsUser);
    }

    [TestMethod]
    public async Task SettingsSavedWithoutApiKey_RemoteEndpointAllowsSubmission()
    {
        var service = new RecordingChatService();
        using var viewModel = await CreateReadyViewModelAsync(service);
        Assert.AreEqual(AssistantStatusKind.Ready, viewModel.StatusKind);

        service.Settings = service.Settings with { HasApiKey = false };
        await viewModel.NotifySettingsSavedAsync();

        viewModel.Draft = "question";

        Assert.AreEqual(AssistantStatusKind.Ready, viewModel.StatusKind);
        Assert.IsTrue(viewModel.CanSubmitDraft);
        Assert.IsTrue(viewModel.SubmitDraftCommand.CanExecute(null));

        await viewModel.SubmitDraftCommand.ExecuteAsync(null);

        Assert.AreEqual(1, service.PrepareRequests.Count);
        Assert.AreEqual(1, service.SendRequests.Count);
    }

    [TestMethod]
    public async Task SettingsSavedWithoutApiKey_LoopbackAllowsSubmission()
    {
        var service = new RecordingChatService
        {
            Settings = new AiSettingsSnapshot(
                "http://127.0.0.1:11434/v1",
                "model-a",
                AiProtocol.OpenAiChatCompletions,
                HasApiKey: false),
        };
        using var viewModel = await CreateReadyViewModelAsync(service);

        viewModel.Draft = "question";
        await viewModel.SubmitDraftCommand.ExecuteAsync(null);

        Assert.AreEqual(AssistantStatusKind.Ready, viewModel.StatusKind);
        Assert.AreEqual(1, service.PrepareRequests.Count);
        Assert.AreEqual(1, service.SendRequests.Count);
    }

    [TestMethod]
    public async Task LanguageChange_RefreshesHistoryTextWithoutRebuildingRows()
    {
        var time = new AdvancingTimeProvider(
            new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero));
        var service = new RecordingChatService();
        using var viewModel = new AiAssistantViewModel(service, time);
        await viewModel.OpenAsync();
        await SendTurnAsync(viewModel, "question");
        var row = viewModel.Conversations.Single();
        var before = row.LastActivityLocalText;
        var collectionChanges = 0;
        NotifyCollectionChangedEventHandler handler = (_, _) => collectionChanges++;
        viewModel.Conversations.CollectionChanged += handler;

        try
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("zh-Hans"));

            Assert.AreEqual(0, collectionChanges);
            Assert.AreSame(row, viewModel.Conversations.Single());
            Assert.AreNotEqual(before, row.LastActivityLocalText);
        }
        finally
        {
            viewModel.Conversations.CollectionChanged -= handler;
            Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
        }
    }

    [TestMethod]
    public async Task RdpConversation_PassesHostOnlyToLocalPreparation()
    {
        var service = new RecordingChatService();
        using var viewModel = await CreateReadyViewModelAsync(service);
        var host = CreateHost(ConnectionProtocol.Rdp);

        viewModel.BindSession(Guid.NewGuid(), host, isConnected: true);
        viewModel.Draft = "question";
        await viewModel.SubmitDraftCommand.ExecuteAsync(null);

        Assert.AreEqual(1, service.PrepareRequests.Count);
        Assert.AreSame(host, service.PrepareRequests[0].Host);
        Assert.AreEqual("question", service.PrepareRequests[0].Draft);
        Assert.AreEqual("RDP", viewModel.ProtocolLabel);
        Assert.AreEqual(host.Name, viewModel.ContextTitle);

        Assert.AreEqual(1, service.SendRequests.Count);
        Assert.AreEqual(0, service.SendRequests[0].EarlierMessages.Count);
        Assert.AreEqual("question", service.SendRequests[0].Preview.Text);
    }

    [TestMethod]
    public async Task History_IsOrderedNewestFirstWithoutCapAndDeletesStableId()
    {
        var time = new AdvancingTimeProvider(
            new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero));
        var service = new RecordingChatService();
        var history = new RecordingHistoryService();
        using var viewModel = new AiAssistantViewModel(
            service,
            time,
            history);
        await viewModel.OpenAsync();

        var conversationIds = new List<Guid>();
        for (var index = 0; index < 21; index++)
        {
            if (index != 0)
            {
                viewModel.NewConversationCommand.Execute(null);
            }

            await SendTurnAsync(viewModel, $"question {index}");
            conversationIds.Add(viewModel.Conversations
                .Single(static item => item.IsCurrent)
                .ConversationId);
        }

        Assert.AreEqual(21, viewModel.Conversations.Count);
        CollectionAssert.AreEqual(
            conversationIds.AsEnumerable().Reverse().ToArray(),
            viewModel.Conversations
                .Select(static item => item.ConversationId)
                .ToArray());
        Assert.IsTrue(viewModel.Conversations.All(static item =>
            item.LastActivityLocalText.Length != 0));

        var current = viewModel.Conversations.Single(
            static item => item.IsCurrent);
        var currentId = current.ConversationId;
        await viewModel.DeleteConversationAsync(current);

        Assert.IsTrue(history.DeletedConversations.Contains(currentId));
        Assert.IsTrue(service.ForgottenConversations.Contains(currentId));
        Assert.IsFalse(viewModel.Conversations.Any(
            item => item.ConversationId == currentId));
        Assert.AreEqual(20, viewModel.Conversations.Count);
        Assert.AreEqual(0, viewModel.Messages.Count);
        Assert.IsTrue(viewModel.CanStartConversation);

        var old = viewModel.Conversations[^1];
        await old.DeleteCommand.ExecuteAsync(null);
        Assert.AreEqual(19, viewModel.Conversations.Count);
        Assert.IsTrue(history.DeletedConversations.Contains(
            old.ConversationId));
    }

    [TestMethod]
    public async Task DeletingArchivedConversation_DoesNotChangeAnotherSession()
    {
        var service = new RecordingChatService();
        var history = new RecordingHistoryService();
        using var viewModel = await CreateReadyViewModelAsync(service, history);
        var host = CreateHost(ConnectionProtocol.Ssh);
        var firstSession = Guid.NewGuid();
        var secondSession = Guid.NewGuid();
        viewModel.UpdateLiveSessions([firstSession, secondSession]);

        viewModel.BindSession(firstSession, host, isConnected: true);
        await SendTurnAsync(viewModel, "first session one");
        viewModel.NewConversationCommand.Execute(null);
        await SendTurnAsync(viewModel, "first session two");
        var archivedConversationId = viewModel.Conversations
            .Single(static item => item.IsCurrent)
            .ConversationId;

        viewModel.BindSession(secondSession, host, isConnected: true);
        await SendTurnAsync(viewModel, "second session");
        var secondSessionText = viewModel.Messages[0].Text;

        viewModel.ArchiveSession(firstSession);
        Assert.IsTrue(await viewModel.DeleteHistoryByIdAsync(
            archivedConversationId));

        Assert.IsTrue(viewModel.IsSessionArchived(firstSession));
        Assert.AreEqual(2, viewModel.GetRetainedMessages(firstSession).Count);
        Assert.IsFalse(viewModel.Conversations.Any(
            item => item.ConversationId == archivedConversationId));
        Assert.AreEqual(secondSessionText, viewModel.Messages[0].Text);
        Assert.AreEqual(2, viewModel.Messages.Count);
    }

    [TestMethod]
    public async Task DefinedProtocols_AreReadyAndSubmit()
    {
        foreach (var protocol in Enum.GetValues<AiProtocol>())
        {
            var service = new RecordingChatService
            {
                Settings = new AiSettingsSnapshot(
                    "https://api.example.test/v1",
                    "reasoning-model",
                    protocol,
                    HasApiKey: true),
            };
            using var viewModel = await CreateReadyViewModelAsync(service);

            viewModel.Draft = $"question-{protocol}";
            Assert.IsTrue(viewModel.CanSubmitDraft);
            await viewModel.SubmitDraftCommand.ExecuteAsync(null);

            Assert.AreEqual(protocol, service.Settings.Protocol);
            Assert.AreEqual(AssistantStatusKind.Ready, viewModel.StatusKind);
            Assert.IsFalse(viewModel.CanSubmitDraft);
            Assert.AreEqual(1, service.PrepareRequests.Count);
            Assert.AreEqual(1, service.SendRequests.Count);
            Assert.AreEqual("answer", viewModel.Messages[^1].Text);
        }
    }

    [TestMethod]
    public async Task RealPipeline_CompletesEveryProtocolFromViewModel()
    {
        const string baseAddress = "https://api.example.test/v1";
        const string model = "test-model";
        const string apiKey = "test-only-chat-key-123";
        const string draft = "question password=super-secret";
        var directory = Path.Combine(
            Path.GetTempPath(),
            "NestDeck.UI.Tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);

        try
        {
            using var secrets = new UiMemorySecretStore();
            using var catalogHandler = new ProtocolChatHandler();
            using var chatHandler = new ProtocolChatHandler();
            using var catalog = new AiModelCatalogClient(catalogHandler);
            using var client = new OpenAiChatCompletionsClient(
                chatHandler,
                secrets,
                new SensitiveTextRedactor(),
                new ConversationAliasRegistry());
            var settings = new AiSettingsService(
                Path.Combine(directory, "remote.db"),
                secrets,
                catalog,
                new SensitiveTextRedactor());
            var chat = new AiChatService(
                settings,
                client,
                new SensitiveTextRedactor(),
                new ConversationAliasRegistry());

            foreach (var protocol in Enum.GetValues<AiProtocol>())
            {
                using (var key = SecretMaterial.FromString(apiKey))
                {
                    await settings.SaveAsync(
                        baseAddress,
                        model,
                        protocol,
                        AiKeyChange.Replace,
                        key);
                }

                using var viewModel = new AiAssistantViewModel(chat);
                await viewModel.OpenAsync();
                Assert.AreEqual(AssistantStatusKind.Ready, viewModel.StatusKind);

                var requestCountBeforeSend = chatHandler.Requests.Count;
                viewModel.Draft = draft;
                await viewModel.SubmitDraftCommand.ExecuteAsync(null);

                Assert.AreEqual(
                    AssistantStatusKind.Ready,
                    viewModel.StatusKind,
                    $"protocol={protocol}, error={viewModel.ErrorCategory}, requests={chatHandler.Requests.Count}");
                Assert.AreEqual(2, viewModel.Messages.Count);
                Assert.AreEqual("answer", viewModel.Messages[^1].Text);
                Assert.AreEqual(
                    requestCountBeforeSend + 1,
                    chatHandler.Requests.Count);

                var request = chatHandler.Requests[^1];
                var expectedUri = protocol switch
                {
                    AiProtocol.OpenAiChatCompletions =>
                        "https://api.example.test/v1/chat/completions",
                    AiProtocol.OpenAiResponses =>
                        "https://api.example.test/v1/responses",
                    AiProtocol.AnthropicMessages =>
                        "https://api.example.test/v1/messages",
                    _ => throw new InvalidOperationException(),
                };
                Assert.AreEqual(expectedUri, request.Uri.AbsoluteUri);
                Assert.AreEqual("text/event-stream", request.Accept);
                Assert.IsFalse(
                    Encoding.UTF8.GetString(request.Body)
                        .Contains(apiKey, StringComparison.Ordinal));
                Assert.IsFalse(
                    request.Uri.AbsoluteUri.Contains(apiKey, StringComparison.Ordinal));

                if (protocol == AiProtocol.AnthropicMessages)
                {
                    Assert.IsNull(request.Authorization);
                    Assert.AreEqual(apiKey, request.ApiKeyHeader);
                }
                else
                {
                    Assert.AreEqual(
                        new AuthenticationHeaderValue("Bearer", apiKey),
                        request.Authorization);
                    Assert.IsNull(request.ApiKeyHeader);
                }

                using var document = JsonDocument.Parse(request.Body);
                var root = document.RootElement;
                Assert.AreEqual(model, root.GetProperty("model").GetString());
                Assert.IsTrue(root.GetProperty("stream").GetBoolean());
                Assert.IsFalse(
                    Encoding.UTF8.GetString(request.Body)
                        .Contains("super-secret", StringComparison.Ordinal));
                switch (protocol)
                {
                    case AiProtocol.OpenAiChatCompletions:
                        Assert.AreEqual(
                            "system",
                            root.GetProperty("messages")[0].GetProperty("role").GetString());
                        Assert.AreEqual(
                            "user",
                            root.GetProperty("messages")[1].GetProperty("role").GetString());
                        StringAssert.Contains(
                            root.GetProperty("messages")[1]
                                .GetProperty("content")
                                .GetString(),
                            "[已隐藏]");
                        break;
                    case AiProtocol.OpenAiResponses:
                        Assert.IsTrue(
                            root.GetProperty("instructions").GetString()!.Length > 0);
                        Assert.AreEqual(
                            "user",
                            root.GetProperty("input")[0].GetProperty("role").GetString());
                        StringAssert.Contains(
                            root.GetProperty("input")[0]
                                .GetProperty("content")
                                .GetString(),
                            "[已隐藏]");
                        break;
                    case AiProtocol.AnthropicMessages:
                        Assert.IsTrue(
                            root.GetProperty("system").GetString()!.Length > 0);
                        Assert.AreEqual(
                            4096,
                            root.GetProperty("max_tokens").GetInt32());
                        Assert.AreEqual(
                            "user",
                            root.GetProperty("messages")[0].GetProperty("role").GetString());
                        StringAssert.Contains(
                            root.GetProperty("messages")[0]
                                .GetProperty("content")
                                .GetString(),
                            "[已隐藏]");
                        break;
                }
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [TestMethod]
    public async Task UndefinedProtocol_IsExplicitAndBlocksSend()
    {
        var service = new RecordingChatService
        {
            Settings = new AiSettingsSnapshot(
                "https://api.example.test/v1",
                "reasoning-model",
                (AiProtocol)int.MaxValue,
                HasApiKey: true),
        };
        using var viewModel = await CreateReadyViewModelAsync(service);

        viewModel.Draft = "question";
        await viewModel.SubmitDraftCommand.ExecuteAsync(null);

        Assert.AreEqual(
            AssistantStatusKind.UnsupportedProtocol,
            viewModel.StatusKind);
        Assert.IsFalse(viewModel.CanSubmitDraft);
        Assert.AreEqual(0, service.PrepareRequests.Count);
    }

    [TestMethod]
    public async Task RestartHistory_IsReadOnlyAndNewConversationLeavesArchive()
    {
        var history = new RecordingHistoryService();
        var sessionId = Guid.NewGuid();
        var host = CreateHost(ConnectionProtocol.Ssh);
        using (var first = await CreateReadyViewModelAsync(
                   new RecordingChatService(),
                   history))
        {
            first.UpdateLiveSessions([sessionId]);
            first.BindSession(sessionId, host, isConnected: true);
            await SendTurnAsync(first, "question before restart");
        }

        var restartedService = new RecordingChatService();
        using var restarted = new AiAssistantViewModel(
            restartedService,
            null,
            history);
        await restarted.OpenAsync();

        Assert.AreEqual(1, restarted.Conversations.Count);
        var archived = restarted.Conversations[0];
        Assert.IsTrue(archived.IsReadOnly);
        await archived.OpenCommand.ExecuteAsync(null);

        Assert.IsTrue(restarted.IsArchived);
        Assert.IsFalse(restarted.CanEditDraft);
        Assert.AreEqual(2, restarted.Messages.Count);
        Assert.AreEqual(
            "question before restart",
            restarted.Messages[0].Text);

        restarted.NewConversationCommand.Execute(null);

        Assert.IsFalse(restarted.IsArchived);
        Assert.IsTrue(restarted.CanEditDraft);
        Assert.AreEqual(0, restarted.Messages.Count);
        Assert.AreEqual(1, restarted.Conversations.Count);
        Assert.AreEqual(0, restartedService.SendRequests.Count);
    }

    [TestMethod]
    public async Task ActiveTab_DoesNotMergeOtherLiveSessionHistory()
    {
        var history = new RecordingHistoryService();
        var host = CreateHost(ConnectionProtocol.Ssh);
        var firstSession = Guid.NewGuid();
        var secondSession = Guid.NewGuid();
        var time = new DateTimeOffset(
            2026,
            12,
            7,
            10,
            0,
            0,
            TimeSpan.Zero);
        var firstId = Guid.NewGuid();
        var secondId = Guid.NewGuid();
        history.Seed(
            new AiHistorySummary(
                firstId,
                firstSession,
                host.Id,
                ConnectionProtocol.Ssh,
                "first",
                time),
            new AiMessage(AiRole.User, "first"),
            new AiMessage(AiRole.Assistant, "answer"));
        history.Seed(
            new AiHistorySummary(
                secondId,
                secondSession,
                host.Id,
                ConnectionProtocol.Ssh,
                "second",
                time.AddMinutes(1)),
            new AiMessage(AiRole.User, "second"),
            new AiMessage(AiRole.Assistant, "answer"));

        using var viewModel = new AiAssistantViewModel(
            new RecordingChatService(),
            null,
            history);
        viewModel.UpdateLiveSessions([firstSession, secondSession]);
        viewModel.BindSession(firstSession, host, isConnected: true);
        await viewModel.OpenAsync();

        Assert.AreEqual(1, viewModel.Conversations.Count);
        Assert.AreEqual(firstId, viewModel.Conversations[0].ConversationId);

        viewModel.BindSession(secondSession, host, isConnected: true);
        Assert.AreEqual(1, viewModel.Conversations.Count);
        Assert.AreEqual(secondId, viewModel.Conversations[0].ConversationId);

        viewModel.ArchiveSession(firstSession);

        Assert.AreEqual(2, viewModel.Conversations.Count);
        Assert.IsTrue(viewModel.Conversations
            .Single(item => item.ConversationId == firstId)
            .IsReadOnly);
        Assert.IsFalse(viewModel.Conversations
            .Single(item => item.ConversationId == secondId)
            .IsReadOnly);
    }

    [TestMethod]
    public async Task HistoryLoadFailure_IsVisibleAndCanRetry()
    {
        var history = new RecordingHistoryService
        {
            ListHandler = _ => throw new IOException("history unavailable"),
        };
        using var viewModel = await CreateReadyViewModelAsync(
            new RecordingChatService(),
            history);

        Assert.IsFalse(viewModel.IsHistoryLoading);
        Assert.IsTrue(viewModel.IsHistoryStatusError);
        Assert.IsFalse(string.IsNullOrWhiteSpace(viewModel.HistoryStatusText));

        history.ListHandler = null;
        await viewModel.OpenAsync();

        Assert.IsFalse(viewModel.IsHistoryLoading);
        Assert.IsFalse(viewModel.IsHistoryStatusError);
        Assert.IsNull(viewModel.HistoryStatusText);
    }

    [TestMethod]
    public async Task HistorySaveFailure_KeepsConversationAndIsVisible()
    {
        var history = new RecordingHistoryService
        {
            SaveHandler = (_, _) => throw new IOException("history unavailable"),
        };
        using var viewModel = await CreateReadyViewModelAsync(
            new RecordingChatService(),
            history);

        await SendTurnAsync(viewModel, "question");

        Assert.AreEqual(2, viewModel.Messages.Count);
        Assert.AreEqual(1, viewModel.Conversations.Count);
        Assert.AreEqual(AssistantStatusKind.Ready, viewModel.StatusKind);
        Assert.IsTrue(viewModel.IsHistoryStatusError);
        Assert.IsFalse(string.IsNullOrWhiteSpace(viewModel.HistoryStatusText));
        Assert.AreEqual(2, history.SaveAttempts.Count);
    }

    [TestMethod]
    public async Task HistoryDeleteFailure_KeepsRowAndReportsError()
    {
        var history = new RecordingHistoryService
        {
            DeleteHandler = (_, _) => throw new IOException("history unavailable"),
        };
        var service = new RecordingChatService();
        using var viewModel = await CreateReadyViewModelAsync(service, history);

        await SendTurnAsync(viewModel, "question");
        var summary = viewModel.Conversations[0];

        await summary.DeleteCommand.ExecuteAsync(null);

        Assert.AreEqual(1, viewModel.Conversations.Count);
        Assert.AreEqual(
            summary.ConversationId,
            viewModel.Conversations[0].ConversationId);
        Assert.IsTrue(viewModel.IsHistoryStatusError);
        Assert.IsFalse(string.IsNullOrWhiteSpace(viewModel.HistoryStatusText));
        Assert.AreEqual(0, service.ForgottenConversations.Count);
        Assert.AreEqual(2, viewModel.Messages.Count);
    }

    [TestMethod]
    public async Task DeletedConversation_RejectsLateSaveAndDoesNotSend()
    {
        var service = new RecordingChatService();
        var history = new RecordingHistoryService();
        var saveStarted = CreateSignal();
        var releaseSave = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        history.SaveHandler = async (transcript, _) =>
        {
            saveStarted.TrySetResult();
            await releaseSave.Task;
            return history.Tombstones.Contains(
                transcript.Summary.ConversationId)
                ? AiHistoryWriteStatus.Deleted
                : AiHistoryWriteStatus.Saved;
        };
        using var viewModel = await CreateReadyViewModelAsync(service, history);

        viewModel.Draft = "question";
        var send = viewModel.SubmitDraftCommand.ExecuteAsync(null);
        await saveStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        history.Tombstones.Add(service.PrepareRequests[0].ConversationId);
        releaseSave.SetResult();
        await send.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.AreEqual(0, service.SendRequests.Count);
        Assert.AreEqual(0, viewModel.Messages.Count);
        Assert.AreEqual(0, viewModel.Conversations.Count);
    }

    [TestMethod]
    public async Task DeleteDuringSave_WaitsThenDiscardsLateAnswer()
    {
        var history = new RecordingHistoryService();
        var service = new RecordingChatService();
        var saveStarted = CreateSignal();
        var releaseSave = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var sendStarted = CreateSignal();
        var releaseSend = new TaskCompletionSource<string>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        history.SaveHandler = async (_, _) =>
        {
            saveStarted.TrySetResult();
            await releaseSave.Task;
            return AiHistoryWriteStatus.Saved;
        };
        service.SendHandler = async (_, _, _) =>
        {
            sendStarted.TrySetResult();
            return await releaseSend.Task;
        };
        using var viewModel = await CreateReadyViewModelAsync(service, history);

        viewModel.Draft = "question";
        var send = viewModel.SubmitDraftCommand.ExecuteAsync(null);
        await saveStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var summary = viewModel.Conversations[0];
        var delete = summary.DeleteCommand.ExecuteAsync(null);
        await Task.Delay(50);
        Assert.AreEqual(0, history.DeleteCalls);

        releaseSave.SetResult();
        await sendStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await delete.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.AreEqual(1, history.DeleteCalls);
        Assert.AreEqual(0, viewModel.Conversations.Count);

        releaseSend.SetResult("late answer");
        await send.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.AreEqual(0, viewModel.Messages.Count);
        Assert.AreEqual(0, viewModel.Conversations.Count);
    }

    [TestMethod]
    public async Task HistorySave_StoresOnlyConfirmedTextAndLocalIds()
    {
        var history = new RecordingHistoryService();
        var service = new RecordingChatService();
        using var viewModel = await CreateReadyViewModelAsync(service, history);
        var host = CreateHost(ConnectionProtocol.Ssh);
        var sessionId = Guid.NewGuid();
        viewModel.UpdateLiveSessions([sessionId]);
        viewModel.BindSession(sessionId, host, isConnected: true);

        viewModel.Draft = "confirmed question";
        await viewModel.SubmitDraftCommand.ExecuteAsync(null);

        var transcript = history.SavedTranscripts[^1];
        Assert.AreEqual(string.Empty, viewModel.Draft);
        Assert.AreEqual<Guid?>(sessionId, transcript.Summary.SessionId);
        Assert.AreEqual<Guid?>(host.Id, transcript.Summary.HostId);
        Assert.AreEqual<ConnectionProtocol?>(
            ConnectionProtocol.Ssh,
            transcript.Summary.Protocol);
        Assert.AreEqual(2, transcript.Messages.Count);
        Assert.AreEqual("confirmed question", transcript.Messages[0].Content);
    }

    [TestMethod]
    public async Task HistoryTime_UsesDateAndTieBreaksByConversationId()
    {
        var history = new RecordingHistoryService();
        var time = new DateTimeOffset(
            2026,
            12,
            7,
            10,
            0,
            0,
            TimeSpan.Zero);
        var firstId = Guid.Parse("00000000-0000-0000-0000-000000000001");
        var secondId = Guid.Parse("00000000-0000-0000-0000-000000000002");
        history.Seed(
            new AiHistorySummary(
                secondId,
                Guid.NewGuid(),
                null,
                null,
                "second",
                time),
            new AiMessage(AiRole.User, "second"));
        history.Seed(
            new AiHistorySummary(
                firstId,
                Guid.NewGuid(),
                null,
                null,
                "first",
                time),
            new AiMessage(AiRole.User, "first"));

        using var viewModel = new AiAssistantViewModel(
            new RecordingChatService(),
            null,
            history);
        await viewModel.OpenAsync();

        CollectionAssert.AreEqual(
            new[] { firstId, secondId },
            viewModel.Conversations
                .Select(static item => item.ConversationId)
                .ToArray());
        Assert.AreEqual(
            time.ToLocalTime().ToString("g", Strings.Culture),
            viewModel.Conversations[0].LastActivityLocalText);
    }

    private static async Task<AiAssistantViewModel> CreateReadyViewModelAsync(
        RecordingChatService service,
        RecordingHistoryService? history = null)
    {
        var viewModel = new AiAssistantViewModel(
            service,
            timeProvider: null,
            historyService: history);
        await viewModel.OpenAsync();
        return viewModel;
    }

    private static async Task SendTurnAsync(
        AiAssistantViewModel viewModel,
        string text)
    {
        viewModel.Draft = text;
        await viewModel.SubmitDraftCommand.ExecuteAsync(null);
    }

    private static HostProfile CreateHost(ConnectionProtocol protocol)
    {
        return new HostProfile
        {
            Id = Guid.NewGuid(),
            Name = "Test host",
            Address = "192.0.2.10",
            Port = protocol == ConnectionProtocol.Ssh ? 22 : 3389,
            Username = "operator",
            Protocol = protocol,
        };
    }

    private static TaskCompletionSource CreateSignal()
    {
        return new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class AdvancingTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private long _ticks;

        public override DateTimeOffset GetUtcNow() =>
            start.AddSeconds(Interlocked.Increment(ref _ticks));
    }

    internal sealed class ProtocolChatHandler : HttpMessageHandler
    {
        private readonly List<CapturedChatRequest> _requests = [];

        public IReadOnlyList<CapturedChatRequest> Requests => _requests;

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? []
                : await request.Content.ReadAsByteArrayAsync(cancellationToken)
                    .ConfigureAwait(false);
            var apiKeyHeader = request.Headers.TryGetValues(
                    "x-api-key",
                    out var values)
                ? values.SingleOrDefault()
                : null;
            _requests.Add(
                new CapturedChatRequest(
                    request.RequestUri
                        ?? throw new InvalidOperationException("The test request has no URI."),
                    body,
                    request.Headers.Authorization,
                    apiKeyHeader,
                    request.Headers.Accept.FirstOrDefault()?.MediaType
                        ?? string.Empty));

            var path = request.RequestUri!.AbsolutePath;
            var responseBody = path switch
            {
                "/v1/chat/completions" => ChatSse(),
                "/v1/responses" => ResponsesSse(),
                "/v1/messages" => AnthropicSse(),
                _ => throw new InvalidOperationException(
                    $"Unexpected test endpoint: {request.RequestUri}."),
            };
            var content = new ByteArrayContent(
                Encoding.UTF8.GetBytes(responseBody));
            content.Headers.ContentType =
                MediaTypeHeaderValue.Parse("text/event-stream; charset=utf-8");
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = content,
            };
        }

        private static string ChatSse() =>
            """
            data: {"choices":[{"delta":{"content":"answer"},"finish_reason":null}]}

            data: {"choices":[{"delta":{},"finish_reason":"stop"}]}

            data: [DONE]


            """;

        private static string ResponsesSse() =>
            """
            event: response.output_text.delta
            data: {"type":"response.output_text.delta","delta":"answer"}

            event: response.completed
            data: {"type":"response.completed","response":{"status":"completed","error":null,"output":[]}}


            """;

        private static string AnthropicSse() =>
            """
            event: message_start
            data: {"type":"message_start","message":{"type":"message","role":"assistant","content":[]}}

            event: content_block_start
            data: {"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}

            event: content_block_delta
            data: {"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"answer"}}

            event: content_block_stop
            data: {"type":"content_block_stop","index":0}

            event: message_delta
            data: {"type":"message_delta","delta":{"stop_reason":"end_turn","stop_sequence":null}}

            event: message_stop
            data: {"type":"message_stop"}


            """;
    }

    internal sealed record CapturedChatRequest(
        Uri Uri,
        byte[] Body,
        AuthenticationHeaderValue? Authorization,
        string? ApiKeyHeader,
        string Accept);

    private sealed class RecordingChatService : IAiChatService
    {
        public AiChatPreview CreatePreview(
            Guid conversationId,
            string text,
            string? model = null)
        {
            return new AiChatPreview(
                conversationId,
                text,
                model ?? Settings.Model,
                ServiceIdentity,
                RevisionIdentity);
        }

        public object ServiceIdentity { get; } = new();

        public object RevisionIdentity { get; set; } = new();

        public AiSettingsSnapshot Settings { get; set; } = new(
            "https://api.example.test/v1",
            "model-a",
            AiProtocol.OpenAiChatCompletions,
            HasApiKey: true);

        public Func<
            Guid,
            HostProfile?,
            string,
            CancellationToken,
            Task<AiChatPreview>>? PrepareHandler { get; set; }

        public Func<
            AiChatPreview,
            IReadOnlyList<AiMessage>,
            CancellationToken,
            Task<string>>? SendHandler { get; set; }

        public List<PrepareRequest> PrepareRequests { get; } = [];

        public List<SendRequest> SendRequests { get; } = [];

        public List<Guid> ForgottenConversations { get; } = [];

        public Task<AiSettingsSnapshot> GetSettingsAsync(
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(Settings);
        }

        public async Task<AiChatPreview> PrepareAsync(
            Guid conversationId,
            HostProfile? host,
            string draft,
            CancellationToken cancellationToken = default)
        {
            PrepareRequests.Add(new PrepareRequest(conversationId, host, draft));
            if (PrepareHandler is not null)
            {
                return await PrepareHandler(
                    conversationId,
                    host,
                    draft,
                    cancellationToken);
            }

            return CreatePreview(conversationId, draft);
        }

        public async Task<string> SendAsync(
            AiChatPreview preview,
            IReadOnlyList<AiMessage> earlierMessages,
            CancellationToken cancellationToken = default)
        {
            SendRequests.Add(new SendRequest(
                preview,
                earlierMessages.ToArray()));
            if (SendHandler is not null)
            {
                return await SendHandler(
                    preview,
                    earlierMessages,
                    cancellationToken);
            }

            return "answer";
        }

        public void ForgetConversation(Guid conversationId)
        {
            ForgottenConversations.Add(conversationId);
        }
    }

    private sealed class RecordingHistoryService : IAiConversationHistoryService
    {
        private readonly Lock _gate = new();
        private readonly Dictionary<Guid, AiHistoryTranscript> _records = [];

        public HashSet<Guid> Tombstones { get; } = [];

        public List<Guid> DeletedConversations { get; } = [];

        public List<AiHistoryTranscript> SavedTranscripts { get; } = [];

        public List<AiHistoryTranscript> SaveAttempts { get; } = [];

        public int DeleteCalls { get; private set; }

        public Func<CancellationToken, Task<IReadOnlyList<AiHistorySummary>>>?
            ListHandler { get; set; }

        public Func<
            Guid,
            CancellationToken,
            Task<AiHistoryTranscript?>>? GetHandler { get; set; }

        public Func<
            AiHistoryTranscript,
            CancellationToken,
            Task<AiHistoryWriteStatus>>? SaveHandler { get; set; }

        public Func<Guid, CancellationToken, Task>? DeleteHandler { get; set; }

        public void Seed(
            AiHistorySummary summary,
            params AiMessage[] messages)
        {
            lock (_gate)
            {
                _records[summary.ConversationId] =
                    new AiHistoryTranscript(summary, messages);
            }
        }

        public Task<IReadOnlyList<AiHistorySummary>> ListAsync(
            CancellationToken cancellationToken = default)
        {
            if (ListHandler is not null)
            {
                return ListHandler(cancellationToken);
            }

            lock (_gate)
            {
                return Task.FromResult<IReadOnlyList<AiHistorySummary>>(
                    _records.Values
                        .Select(static transcript => transcript.Summary)
                        .OrderByDescending(static summary =>
                            summary.LastActivityUtc)
                        .ThenBy(static summary => summary.ConversationId)
                        .ToArray());
            }
        }

        public Task<AiHistoryTranscript?> GetAsync(
            Guid conversationId,
            CancellationToken cancellationToken = default)
        {
            if (GetHandler is not null)
            {
                return GetHandler(conversationId, cancellationToken);
            }

            lock (_gate)
            {
                return Task.FromResult(
                    _records.GetValueOrDefault(conversationId));
            }
        }

        public async Task<AiHistoryWriteStatus> SaveAsync(
            AiHistoryTranscript transcript,
            CancellationToken cancellationToken = default)
        {
            SaveAttempts.Add(transcript);
            if (SaveHandler is not null)
            {
                return await SaveHandler(transcript, cancellationToken);
            }

            lock (_gate)
            {
                if (Tombstones.Contains(transcript.Summary.ConversationId))
                {
                    return AiHistoryWriteStatus.Deleted;
                }

                var title = transcript.Messages
                    .FirstOrDefault(static message => message.Role == AiRole.User)
                    ?.Content ?? transcript.Messages[0].Content;
                var saved = new AiHistoryTranscript(
                    transcript.Summary with { Title = title },
                    transcript.Messages);
                _records[saved.Summary.ConversationId] = saved;
                SavedTranscripts.Add(saved);
                return AiHistoryWriteStatus.Saved;
            }
        }

        public async Task DeleteAsync(
            Guid conversationId,
            CancellationToken cancellationToken = default)
        {
            DeleteCalls++;
            if (DeleteHandler is not null)
            {
                await DeleteHandler(conversationId, cancellationToken);
                return;
            }

            lock (_gate)
            {
                Tombstones.Add(conversationId);
                DeletedConversations.Add(conversationId);
                _records.Remove(conversationId);
            }
        }
    }

    private sealed record PrepareRequest(
        Guid ConversationId,
        HostProfile? Host,
        string Draft);

    private sealed record SendRequest(
        AiChatPreview Preview,
        IReadOnlyList<AiMessage> EarlierMessages);
}
