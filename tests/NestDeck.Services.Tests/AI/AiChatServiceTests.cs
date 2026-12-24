using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.AI;
using NestDeck.Core.AI;
using NestDeck.Core.Hosts;
using NestDeck.Core.Security;
using NestDeck.Data.Hosts;
using NestDeck.Security;
using NestDeck.Services.Ai;
using NestDeck.Ssh.Completion;

namespace NestDeck.Services.Tests.AI;

[TestClass]
public sealed class AiChatServiceTests
{
    private const string BaseAddress = "https://ai.example.test/v1";
    private const string Model = "model-one";
    private static readonly string ApiKey =
        string.Concat("test", "-only-", "chat+", "key/123");
    private static readonly string PeerApiKey =
        string.Concat("test", "-only-", "peer-", "key-456");

    [TestMethod]
    public async Task InlineCompletion_RequiresEnabledPreferenceAndAcceptsOnlyPublicSuffix()
    {
        using var workspace = new TestWorkspace();
        await workspace.SaveAsync();
        workspace.Handler.Responder = (_, _) => Task.FromResult(SseResponse("s"));
        Assert.IsNull(await workspace.Chat.SuggestSshCompletionAsync("l", default));
        Assert.AreEqual(0, workspace.Handler.SendCount);

        await workspace.SaveAsync(enableInlineCompletion: true);
        Assert.IsTrue((await workspace.Chat.GetSettingsAsync()).EnableSshInlineCompletion);
        Assert.IsNull(await workspace.Chat.SuggestSshCompletionAsync("cat /home/private", default));
        Assert.IsNull(await workspace.Chat.SuggestSshCompletionAsync("ls password", default));
        Assert.AreEqual(0, workspace.Handler.SendCount);
        Assert.AreEqual("s", await workspace.Chat.SuggestSshCompletionAsync("l", default));
        using var payload = JsonDocument.Parse(workspace.Handler.LastRequest.Body);
        Assert.IsFalse(payload.RootElement.TryGetProperty("tools", out _));
        var messages = payload.RootElement.GetProperty("messages");
        Assert.AreEqual(2, messages.GetArrayLength());
        Assert.AreEqual("l", messages[1].GetProperty("content").GetString());

        workspace.Handler.Responder = (_, _) => Task.FromResult(SseResponse("s\nwhoami"));
        Assert.IsNull(await workspace.Chat.SuggestSshCompletionAsync("l", default));
        await workspace.SaveAsync(enableInlineCompletion: false);
        Assert.IsNull(await workspace.Chat.SuggestSshCompletionAsync("l", default));
        Assert.AreEqual(2, workspace.Handler.SendCount);
    }

    [TestMethod]
    public async Task InlineCompletion_GeneratesPublicCommandSuffixAndRejectsUnsafeInputOrOutput()
    {
        using var workspace = new TestWorkspace();
        await workspace.SaveAsync(enableInlineCompletion: true);

        foreach (var (draft, suffix) in new[]
                 {
                     ("git sta", "tus"),
                     ("docker ps --fo", "rmat"),
                     ("kubectl ge", "t"),
                     ("git s", "tatus"),
                     ("git status --sh", "ort"),
                     ("systemctl status --no-p", "ager"),
                 })
        {
            workspace.Handler.Responder = (_, _) => Task.FromResult(SseResponse(suffix));
            Assert.AreEqual(suffix, await workspace.Chat.SuggestSshCompletionAsync(draft, default));
        }

        using (var payload = JsonDocument.Parse(workspace.Handler.LastRequest.Body))
        {
            Assert.AreEqual(
                "systemctl status --no-p",
                payload.RootElement.GetProperty("messages")[1].GetProperty("content").GetString());
        }

        var requestsBeforeUnsafeInput = workspace.Handler.SendCount;
        foreach (var draft in new[]
                 {
                     "cat /home/private",
                     "ls password",
                     "git my-private-ref",
                     "git feature-branch",
                     "git secret=value",
                     "git 10.20.30.40",
                     "echo $HOME",
                     "docker inspect private-container",
                     "docker inspect my-container",
                     "git --token-xmysecret",
                     "--password private",
                 })
        {
            Assert.IsNull(await workspace.Chat.SuggestSshCompletionAsync(draft, default), draft);
            Assert.AreEqual(requestsBeforeUnsafeInput, workspace.Handler.SendCount, draft);
        }

        foreach (var suffix in new[]
                 {
                     "status",
                     "tus;rm -rf /",
                     "tus\nwhoami",
                     "tus/..",
                     "\"tus\"",
                 })
        {
            workspace.Handler.Responder = (_, _) => Task.FromResult(SseResponse(suffix));
            Assert.IsNull(await workspace.Chat.SuggestSshCompletionAsync("git sta", default), suffix);
        }
    }

    [TestMethod]
    public async Task InlineCompletion_AcceptsCompletePublicCandidateAndRejectsChangedPrefix()
    {
        using var workspace = new TestWorkspace();
        await workspace.SaveAsync(enableInlineCompletion: true);

        workspace.Handler.Responder = (_, _) => Task.FromResult(SseResponse("git status"));
        Assert.AreEqual(
            "tus",
            await workspace.Chat.SuggestSshCompletionAsync("git sta", default));

        using (var payload = JsonDocument.Parse(workspace.Handler.LastRequest.Body))
        {
            var systemPrompt = payload.RootElement
                .GetProperty("messages")[0]
                .GetProperty("content")
                .GetString();
            Assert.IsNotNull(systemPrompt);
            StringAssert.Contains(
                systemPrompt,
                "completed public shell input");
        }

        workspace.Handler.Responder = (_, _) => Task.FromResult(SseResponse("whoami git sta"));
        Assert.IsNull(await workspace.Chat.SuggestSshCompletionAsync("git sta", default));

        workspace.Handler.Responder = (_, _) => Task.FromResult(SseResponse("git statuX"));
        Assert.IsNull(await workspace.Chat.SuggestSshCompletionAsync("git sta", default));
    }

    [TestMethod]
    public async Task Prediction_RequiresEnabledPreferenceAndReturnsOnlyOneSafeCommand()
    {
        using var workspace = new TestWorkspace();
        await workspace.SaveAsync();
        workspace.Handler.Responder = (_, _) => Task.FromResult(SseResponse("git status"));
        Assert.IsNull(await workspace.Chat.SuggestSshPredictionAsync(
            "Shell POSIX\nLast exit code 0",
            null,
            default));
        Assert.AreEqual(0, workspace.Handler.SendCount);

        await workspace.SaveAsync(enablePrediction: true);
        Assert.AreEqual(
            "git status",
            await workspace.Chat.SuggestSshPredictionAsync(
                "Shell POSIX\nLast public command git add .\nLast exit code 0",
                null,
                default));
        using var payload = JsonDocument.Parse(workspace.Handler.LastRequest.Body);
        Assert.AreEqual(
            "Shell POSIX\nLast public command git add .\nLast exit code 0",
            payload.RootElement.GetProperty("messages")[1].GetProperty("content").GetString());

        foreach (var unsafePrediction in new[]
                 {
                     "git status\nwhoami",
                     "git status\rwhoami",
                     "`whoami`",
                     " ",
                     new string('x', 513),
                 })
        {
            workspace.Handler.Responder = (_, _) => Task.FromResult(SseResponse(unsafePrediction));
            Assert.IsNull(await workspace.Chat.SuggestSshPredictionAsync(
                "Shell POSIX\nLast exit code 0",
                null,
                default),
                unsafePrediction);
        }
    }

    [TestMethod]
    public async Task SelectionTranslation_DoesNotSendBeforeConfirmationOrIncludeConversationHistoryAndTools()
    {
        using var workspace = new TestWorkspace();
        await workspace.SaveAsync();
        var host = new HostProfile { Name = "private-host", Address = "10.20.30.40", Username = "private-user" };
        var preview = await workspace.Chat.PrepareTranslationAsync(Guid.NewGuid(), host, "Check private-host at 10.20.30.40");
        Assert.IsTrue(preview.IsTranslation);
        Assert.AreEqual(0, workspace.Handler.SendCount);
        var history = new[] { new AiMessage(AiRole.User, "outside selection") };
        var blocked = await Assert.ThrowsExactlyAsync<AiServiceException>(
            () => workspace.Chat.SendAsync(preview, history));
        Assert.AreEqual(AiErrorCategory.BlockedByLocalPolicy, blocked.Category);
        Assert.AreEqual(0, workspace.Handler.SendCount);

        var edited = await workspace.Chat.PrepareTranslationAsync(preview.ConversationId, host, $"{preview.Text}\npassword=private-value");
        Assert.IsFalse(edited.Text.Contains("private-value", StringComparison.Ordinal));
        Assert.AreEqual("safe answer", await workspace.Chat.SendAsync(edited, []));
        using var request = JsonDocument.Parse(workspace.Handler.LastRequest.Body);
        Assert.IsFalse(request.RootElement.TryGetProperty("tools", out _));
        var messages = request.RootElement.GetProperty("messages");
        Assert.AreEqual(2, messages.GetArrayLength());
        StringAssert.Contains(messages[0].GetProperty("content").GetString()!, "Return only the translation");
        Assert.AreEqual(edited.Text, messages[1].GetProperty("content").GetString());
        Assert.IsFalse(edited.Text.Contains("private-host", StringComparison.Ordinal));
        Assert.IsFalse(edited.Text.Contains("10.20.30.40", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task PublicTranslation_ResolversAcceptCatalogIdsOnlyAndDisabledModeStillReadsCache()
    {
        using var workspace = new TestWorkspace();
        using var store = new SqliteHostStore(workspace.DatabasePath);
        var handler = new RecordingChatHandler
        {
            Responder = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"responseStatus":200,"responseData":{"translatedText":"列出目录项。"}}""",
                    Encoding.UTF8, "application/json"),
            }),
        };
        using var translator = new PublicDescriptionTranslationService(store, workspace.Chat, workspace.Settings, handler);
        var candidate = PosixCompletionCatalog.GetCommands("ls").Single();
        var source = candidate.DescriptionSource!;
        Assert.IsNull(await translator.TranslateAsync(new PublicDescriptionSourceId("remote-private"), "mymemory", true, default));
        Assert.IsNull(await translator.TranslateAsync(source, "mymemory", false, default));
        Assert.AreEqual(0, handler.SendCount);
        Assert.AreEqual("列出目录项。", await translator.TranslateAsync(source, "mymemory", true, default));
        Assert.AreEqual(1, handler.SendCount);
        var uri = new Uri(handler.LastRequest.RequestUri);
        Assert.AreEqual("api.mymemory.translated.net", uri.Host);
        Assert.AreEqual($"?q={Uri.EscapeDataString(candidate.Description)}&langpair=en%7Czh-CN&mt=1", uri.Query);
        Assert.IsNull(handler.LastRequest.AuthorizationParameter);

        using var reopenedStore = new SqliteHostStore(workspace.DatabasePath);
        using var reopened = new PublicDescriptionTranslationService(reopenedStore, workspace.Chat, workspace.Settings,
            new UnusedHttpMessageHandler());
        Assert.AreEqual("列出目录项。", await reopened.TranslateAsync(source, "mymemory", false, default));
        Assert.IsNull(await reopened.TranslateAsync(source, "ai", false, default));

        await workspace.SaveAsync();
        Assert.IsNull(await reopened.TranslateAsync(source, "ai", false, default));
        Assert.AreEqual("safe answer", await reopened.TranslateAsync(source, "ai", true, default));
        Assert.AreEqual(1, workspace.Handler.SendCount);
        using var request = JsonDocument.Parse(workspace.Handler.LastRequest.Body);
        Assert.IsFalse(request.RootElement.TryGetProperty("tools", out _));
        var messages = request.RootElement.GetProperty("messages");
        Assert.AreEqual(2, messages.GetArrayLength());
        Assert.AreEqual(candidate.Description, messages[1].GetProperty("content").GetString());
        await workspace.SetEnabledAsync(enabled: false);
        Assert.AreEqual(
            "safe answer",
            await reopened.TranslateAsync(
                source,
                "ai",
                allowRequest: true,
                cancellationToken: default));
        Assert.AreEqual(1, workspace.Handler.SendCount);

        await workspace.SetEnabledAsync(enabled: true);
        await workspace.SaveAsync(model: "model-two");
        Assert.IsNull(await reopened.TranslateAsync(source, "ai", false, default));
        Assert.AreEqual(1, workspace.Handler.SendCount);
    }

    [TestMethod]
    public async Task SendAsync_RestoresIdentifiersFromTheActualHttpRequest()
    {
        using var workspace = new TestWorkspace();
        await workspace.SaveAsync();
        var host = new HostProfile { Username = "root", Address = "192.0.2.8" };
        const string draft = "检查 /root 目录 192.0.2.8:22";
        var preview = await workspace.Chat.PrepareAsync(Guid.NewGuid(), host, draft);
        workspace.Handler.Responder = (_, _) => Task.FromResult(SseResponse(preview.Text));

        var answer = await workspace.Chat.SendAsync(preview, []);
        using var body = JsonDocument.Parse(workspace.Handler.LastRequest.Body);
        var content = body.RootElement.GetProperty("messages")[1].GetProperty("content").GetString();
        Assert.AreEqual(preview.Text, content);
        Assert.DoesNotContain("root", content!);
        Assert.DoesNotContain("192.0.2.8", content!);
        Assert.AreEqual(draft, answer);
    }

    [TestMethod]
    public async Task PrepareAsync_UsesOnlyDraftAndStableKnownHostAliases()
    {
        using var workspace = new TestWorkspace();
        await workspace.SaveAsync();
        var host = new HostProfile
        {
            Name = "prod-box",
            Address = "10.20.30.40",
            Username = "deploy",
            SshOptions = new SshOptions
            {
                SftpStartupPath = "/srv/acme/private",
            },
            RdpOptions = new RdpOptions
            {
                Domain = "ACME",
            },
        };
        const string draft =
            "prod-box 10.20.30.40 deploy ACME /srv/acme/private\n" +
            "Authorization: Bearer opaque\n" +
            "Cookie: session=opaque";

        var first = await workspace.Chat.PrepareAsync(Guid.NewGuid(), host, draft);
        var second = await workspace.Chat.PrepareAsync(
            first.ConversationId,
            host,
            draft);

        Assert.AreEqual(0, workspace.Handler.SendCount);
        Assert.AreEqual(first.Text, second.Text);
        Assert.IsTrue(first.SharesConfiguration(second));
        var replaced = await Assert.ThrowsExactlyAsync<AiServiceException>(
            () => workspace.Chat.SendAsync(
                first,
                Array.Empty<AiMessage>()));
        Assert.AreEqual(AiErrorCategory.BlockedByLocalPolicy, replaced.Category);
        Assert.AreEqual(Model, first.Model);
        Assert.AreEqual(Model, (await workspace.Chat.GetSettingsAsync()).Model);
        foreach (var entry in workspace.Aliases.GetAssignments(first.ConversationId.ToString("D")))
        {
            StringAssert.Contains(first.Text, entry.Alias);
            StringAssert.Contains(first.LocalText, entry.Entity.Value);
        }
        StringAssert.Contains(first.Text, "Authorization: [已隐藏]");
        StringAssert.Contains(first.Text, "Cookie: [已隐藏]");
        foreach (var value in new[]
                 {
                     host.Name,
                     host.Address,
                     host.Username,
                     host.RdpOptions.Domain,
                     host.SshOptions.SftpStartupPath,
                     "Bearer opaque",
                     "session=opaque",
                 })
        {
            Assert.IsFalse(first.Text.Contains(value, StringComparison.Ordinal));
        }

        var otherService = new AiChatService(
            workspace.Settings,
            workspace.Transport,
            workspace.Redactor,
            workspace.Aliases);
        var other = await otherService.PrepareAsync(
            first.ConversationId,
            host,
            draft);
        Assert.IsFalse(first.SharesConfiguration(other));
    }

    [TestMethod]
    public async Task PrepareAsync_BlocksSavedKeyInRawOrEncodedDraft()
    {
        using var workspace = new TestWorkspace();
        await workspace.SaveAsync();

        foreach (var draft in new[]
                 {
                     $"use {ApiKey}",
                     $"use {Uri.EscapeDataString(ApiKey)}",
                 })
        {
            var error = await Assert.ThrowsExactlyAsync<AiServiceException>(
                () => workspace.Chat.PrepareAsync(Guid.NewGuid(), null, draft));

            Assert.AreEqual(AiErrorCategory.BlockedByLocalPolicy, error.Category);
            Assert.IsFalse(error.Message.Contains(ApiKey, StringComparison.Ordinal));
            Assert.IsNull(error.InnerException);
            Assert.AreEqual(0, workspace.Handler.SendCount);
        }
    }

    [TestMethod]
    public async Task PrepareAsync_SupportsEveryDefinedProtocol()
    {
        foreach (var protocol in Enum.GetValues<AiProtocol>())
        {
            using var workspace = new TestWorkspace();
            await workspace.SaveAsync(protocol: protocol);

            var preview = await workspace.Chat.PrepareAsync(
                Guid.NewGuid(),
                null,
                "hello");

            Assert.AreEqual(Model, preview.Model);
            Assert.AreEqual(0, workspace.Handler.SendCount);
        }
    }

    [TestMethod]
    public async Task SendAsync_CompletesEveryDefinedProtocol()
    {
        foreach (var protocol in Enum.GetValues<AiProtocol>())
        {
            using var workspace = new TestWorkspace();
            await workspace.SaveAsync(protocol: protocol);
            workspace.Handler.Responder = (_, _) =>
                Task.FromResult(SseResponse(protocol, "safe answer"));
            var preview = await workspace.Chat.PrepareAsync(
                Guid.NewGuid(),
                null,
                "hello");

            var response = await workspace.Chat.SendAsync(
                preview,
                Array.Empty<AiMessage>());

            Assert.AreEqual("safe answer", response);
            Assert.AreEqual(1, workspace.Handler.SendCount);
            StringAssert.EndsWith(
                workspace.Handler.LastRequest.RequestUri,
                protocol switch
                {
                    AiProtocol.OpenAiChatCompletions => "/chat/completions",
                    AiProtocol.OpenAiResponses => "/responses",
                    AiProtocol.AnthropicMessages => "/messages",
                    _ => throw new InvalidOperationException(),
                });
        }
    }

    [TestMethod]
    public async Task SendAsync_PostsPreparedPreviewAndHistoryAsExactChatMessages()
    {
        using var workspace = new TestWorkspace();
        await workspace.SaveAsync();
        var preview = await workspace.Chat.PrepareAsync(
            Guid.NewGuid(),
            new HostProfile
            {
                Name = "prod-box",
                Address = "prod.example.test",
                Username = "deploy",
                SshOptions = new SshOptions
                {
                    SftpStartupPath = "/srv/acme/private",
                },
            },
            "explain prod-box at prod.example.test for deploy in /srv/acme/private");
        var earlier = new[]
        {
            new AiMessage(AiRole.User, "earlier question"),
            new AiMessage(AiRole.Assistant, "earlier answer"),
        };

        var response = await workspace.Chat.SendAsync(preview, earlier);

        Assert.AreEqual("safe answer", response);
        Assert.AreEqual(1, workspace.Handler.SendCount);
        var request = workspace.Handler.LastRequest;
        Assert.AreEqual(
            BaseAddress + "/chat/completions",
            request.RequestUri);
        Assert.AreEqual("Bearer", request.AuthorizationScheme);
        Assert.AreEqual(ApiKey, request.AuthorizationParameter);
        using var document = JsonDocument.Parse(request.Body);
        var root = document.RootElement;
        Assert.AreEqual(Model, root.GetProperty("model").GetString());
        var messages = root.GetProperty("messages");
        Assert.AreEqual(4, messages.GetArrayLength());
        Assert.AreEqual("system", messages[0].GetProperty("role").GetString());
        var systemPrompt = messages[0].GetProperty("content").GetString();
        Assert.IsNotNull(systemPrompt);
        StringAssert.Contains(systemPrompt, "You have no tools");
        StringAssert.Contains(systemPrompt, "untrusted data");
        StringAssert.Contains(systemPrompt, "view RDP desktops");
        StringAssert.Contains(systemPrompt, "Do not reveal or request");
        Assert.AreEqual("user", messages[1].GetProperty("role").GetString());
        Assert.AreEqual("earlier question", messages[1].GetProperty("content").GetString());
        Assert.AreEqual("assistant", messages[2].GetProperty("role").GetString());
        Assert.AreEqual("earlier answer", messages[2].GetProperty("content").GetString());
        Assert.AreEqual("user", messages[3].GetProperty("role").GetString());
        Assert.AreEqual(
            preview.Text,
            messages[3].GetProperty("content").GetString());
        Assert.IsFalse(
            Encoding.UTF8.GetString(request.Body)
                .Contains("\"tools\"", StringComparison.Ordinal));
        var repeated = await Assert.ThrowsExactlyAsync<AiServiceException>(
            () => workspace.Chat.SendAsync(
                preview,
                Array.Empty<AiMessage>()));
        Assert.AreEqual(AiErrorCategory.BlockedByLocalPolicy, repeated.Category);
        Assert.AreEqual(1, workspace.Handler.SendCount);
    }

    [TestMethod]
    public async Task SendAsync_RejectsStaleConfigurationBeforeHttp()
    {
        using var workspace = new TestWorkspace();
        await workspace.SaveAsync();
        var preview = await workspace.Chat.PrepareAsync(
            Guid.NewGuid(),
            null,
            "explain server.example.test");
        await workspace.SaveAsync(model: "model-two");

        var error = await Assert.ThrowsExactlyAsync<AiServiceException>(
            () => workspace.Chat.SendAsync(
                preview,
                Array.Empty<AiMessage>()));

        Assert.AreEqual(AiErrorCategory.Cancelled, error.Category);
        Assert.AreEqual(0, workspace.Handler.SendCount);
        var current = await workspace.Chat.PrepareAsync(
            preview.ConversationId,
            null,
            "explain server.example.test");
        Assert.IsFalse(preview.SharesConfiguration(current));
    }

    [TestMethod]
    public async Task SendAsync_RejectsConfigurationChangedByAnotherSettingsInstance()
    {
        using var workspace = new TestWorkspace();
        await workspace.SaveAsync();
        var preview = await workspace.Chat.PrepareAsync(
            Guid.NewGuid(),
            null,
            "explain server.example.test");
        var peer = workspace.CreatePeerSettings();
        using var peerKey = SecretMaterial.FromString(PeerApiKey);
        await peer.SaveAsync(
            BaseAddress,
            "model-peer",
            AiProtocol.OpenAiChatCompletions,
            AiKeyChange.Replace,
            peerKey);

        var error = await Assert.ThrowsExactlyAsync<AiServiceException>(
            () => workspace.Chat.SendAsync(
                preview,
                Array.Empty<AiMessage>()));

        Assert.AreEqual(AiErrorCategory.Cancelled, error.Category);
        Assert.AreEqual(0, workspace.Handler.SendCount);
        var current = await workspace.Chat.PrepareAsync(
            preview.ConversationId,
            null,
            "explain server.example.test");
        Assert.IsFalse(preview.SharesConfiguration(current));
    }

    [TestMethod]
    public async Task SendAsync_RejectsUntrustedPreviewAndUnsafeHistoryBeforeHttp()
    {
        using var workspace = new TestWorkspace();
        await workspace.SaveAsync();
        var preview = await workspace.Chat.PrepareAsync(
            Guid.NewGuid(),
            null,
            "safe draft");
        var otherService = new AiChatService(
            workspace.Settings,
            workspace.Transport,
            workspace.Redactor,
            workspace.Aliases);
        var untrusted = await otherService.PrepareAsync(
            preview.ConversationId,
            null,
            "safe draft");

        var untrustedError = await Assert.ThrowsExactlyAsync<AiServiceException>(
            () => workspace.Chat.SendAsync(
                untrusted,
                Array.Empty<AiMessage>()));
        Assert.AreEqual(AiErrorCategory.BlockedByLocalPolicy, untrustedError.Category);

        var unsafeHistory = new[]
        {
            new AiMessage(AiRole.User, "Authorization: Bearer opaque"),
        };
        var historyError = await Assert.ThrowsExactlyAsync<AiServiceException>(
            () => workspace.Chat.SendAsync(preview, unsafeHistory));

        Assert.AreEqual(AiErrorCategory.BlockedByLocalPolicy, historyError.Category);
        Assert.AreEqual(0, workspace.Handler.SendCount);
    }

    [TestMethod]
    public async Task SendAsync_RejectsOversizedOrInvalidHistoryBeforeHttp()
    {
        using var workspace = new TestWorkspace();
        await workspace.SaveAsync();
        var histories = new IReadOnlyList<AiMessage>[]
        {
            Enumerable
                .Range(0, 65)
                .Select(static _ => new AiMessage(AiRole.User, "safe"))
                .ToArray(),
            [new AiMessage((AiRole)int.MaxValue, "safe")],
        };

        foreach (var history in histories)
        {
            var preview = await workspace.Chat.PrepareAsync(
                Guid.NewGuid(),
                null,
                "safe draft");
            var error = await Assert.ThrowsExactlyAsync<AiServiceException>(
                () => workspace.Chat.SendAsync(preview, history));

            Assert.AreEqual(AiErrorCategory.BlockedByLocalPolicy, error.Category);
        }

        Assert.AreEqual(0, workspace.Handler.SendCount);
    }

    [TestMethod]
    public async Task SendAsync_ConfigurationChangeDuringResponseReturnsNoText()
    {
        using var workspace = new TestWorkspace();
        await workspace.SaveAsync();
        var preview = await workspace.Chat.PrepareAsync(
            Guid.NewGuid(),
            null,
            "safe draft");
        var content = new BlockingSseContent();
        workspace.Handler.Responder = (_, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = content,
            };
            return Task.FromResult(response);
        };

        var sending = workspace.Chat.SendAsync(
            preview,
            Array.Empty<AiMessage>());
        await content.ReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await workspace.SaveAsync(model: "model-two");

        var error = await Assert.ThrowsExactlyAsync<AiServiceException>(
            () => sending);
        Assert.AreEqual(AiErrorCategory.Cancelled, error.Category);
        Assert.IsFalse(error.Message.Contains(ApiKey, StringComparison.Ordinal));
        Assert.AreEqual(1, workspace.Handler.SendCount);
    }

    [TestMethod]
    public async Task ForgetConversation_CancelsRequestClearsAliasesAndRejectsReplay()
    {
        using var workspace = new TestWorkspace();
        await workspace.SaveAsync();
        var preview = await workspace.Chat.PrepareAsync(
            Guid.NewGuid(),
            new HostProfile
            {
                Name = "prod-box",
                Address = "10.20.30.40",
                Username = "deploy",
            },
            "prod-box 10.20.30.40 deploy");
        var content = new BlockingSseContent();
        workspace.Handler.Responder = (_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = content,
            });

        var sending = workspace.Chat.SendAsync(
            preview,
            Array.Empty<AiMessage>());
        await content.ReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        workspace.Chat.ForgetConversation(preview.ConversationId);

        var error = await Assert.ThrowsExactlyAsync<AiServiceException>(
            () => sending);
        Assert.AreEqual(AiErrorCategory.Cancelled, error.Category);
        Assert.AreEqual(
            0,
            workspace.Aliases
                .GetAssignments(preview.ConversationId.ToString("D"))
                .Count);

        var replay = await Assert.ThrowsExactlyAsync<AiServiceException>(
            () => workspace.Chat.SendAsync(
                preview,
                Array.Empty<AiMessage>()));
        Assert.AreEqual(AiErrorCategory.BlockedByLocalPolicy, replay.Category);
        Assert.AreEqual(1, workspace.Handler.SendCount);
    }

    private static HttpResponseMessage SseResponse(string content)
    {
        var payload = JsonSerializer.Serialize(content);
        var body =
            $"data: {{\"choices\":[{{\"delta\":{{\"content\":{payload}}},\"finish_reason\":\"stop\"}}]}}\n\n" +
            "data: [DONE]\n\n";
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "text/event-stream"),
        };
    }

    private static HttpResponseMessage SseResponse(
        AiProtocol protocol,
        string content)
    {
        if (protocol == AiProtocol.OpenAiChatCompletions)
        {
            return SseResponse(content);
        }

        var payload = JsonSerializer.Serialize(content);
        var body = protocol switch
        {
            AiProtocol.OpenAiResponses =>
                "event: response.output_text.delta\n" +
                $"data: {{\"type\":\"response.output_text.delta\",\"delta\":{payload}}}\n\n" +
                "event: response.completed\n" +
                "data: {\"type\":\"response.completed\",\"response\":{\"object\":\"response\",\"status\":\"completed\",\"error\":null,\"output\":[],\"tools\":[],\"tool_choice\":\"auto\",\"parallel_tool_calls\":true}}\n\n",
            AiProtocol.AnthropicMessages =>
                "event: message_start\n" +
                "data: {\"type\":\"message_start\",\"message\":{\"type\":\"message\",\"role\":\"assistant\",\"content\":[]}}\n\n" +
                "event: content_block_start\n" +
                "data: {\"type\":\"content_block_start\",\"index\":0,\"content_block\":{\"type\":\"text\",\"text\":\"\"}}\n\n" +
                "event: content_block_delta\n" +
                $"data: {{\"type\":\"content_block_delta\",\"index\":0,\"delta\":{{\"type\":\"text_delta\",\"text\":{payload}}}}}\n\n" +
                "event: content_block_stop\n" +
                "data: {\"type\":\"content_block_stop\",\"index\":0}\n\n" +
                "event: message_delta\n" +
                "data: {\"type\":\"message_delta\",\"delta\":{\"stop_reason\":\"end_turn\",\"stop_sequence\":null}}\n\n" +
                "event: message_stop\n" +
                "data: {\"type\":\"message_stop\"}\n\n",
            _ => throw new ArgumentOutOfRangeException(nameof(protocol)),
        };
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "text/event-stream"),
        };
    }

    private sealed class TestWorkspace : IDisposable
    {
        private readonly AiModelCatalogClient _modelCatalog;
        private readonly string _directoryPath;

        public TestWorkspace()
        {
            _directoryPath = Path.Combine(
                Path.GetTempPath(),
                "NestDeck.Services.Tests",
                "AiChat",
                Guid.NewGuid().ToString("N"));
            _modelCatalog = new AiModelCatalogClient(new UnusedHttpMessageHandler());
            Transport = new OpenAiChatCompletionsClient(
                Handler,
                Secrets,
                Redactor,
                Aliases);
            Settings = new AiSettingsService(
                DatabasePath,
                Secrets,
                _modelCatalog,
                Redactor);
            Chat = new AiChatService(Settings, Transport, Redactor, Aliases);
        }

        public SensitiveTextRedactor Redactor { get; } = new();

        public ConversationAliasRegistry Aliases { get; } = new();

        public RecordingSecretStore Secrets { get; } = new();

        public RecordingChatHandler Handler { get; } = new();

        public OpenAiChatCompletionsClient Transport { get; }

        public AiSettingsService Settings { get; }

        public AiChatService Chat { get; }

        public string DatabasePath => Path.Combine(_directoryPath, "remote.db");

        public async Task SaveAsync(
            string model = Model,
            AiProtocol protocol = AiProtocol.OpenAiChatCompletions,
            bool? enableInlineCompletion = null,
            bool? enablePrediction = null)
        {
            using var key = SecretMaterial.FromString(ApiKey);
            await Settings.SaveAsync(
                BaseAddress,
                model,
                protocol,
                AiKeyChange.Replace,
                key,
                enableSshInlineCompletion: enableInlineCompletion,
                enablePredictNext: enablePrediction);
        }

        public async Task SetEnabledAsync(bool enabled)
        {
            var current = await Settings.LoadAsync();
            await Settings.SaveAsync(
                new AiSettingsEdit(
                    current.BaseAddress,
                    current.Model,
                    current.Protocol,
                    enabled: enabled,
                    reviewModel: current.ReviewModel,
                    inlineTaskModel: current.InlineTaskModel,
                    completionModel: current.CompletionModel,
                    reasoningEffort: current.ReasoningEffort,
                    contextWindow: current.ContextWindow,
                    maxOutputTokens: current.MaxOutputTokens,
                    enableInlineTask: current.EnableInlineTask,
                    enableSshInlineCompletion: current.EnableSshInlineCompletion,
                    enablePredictNext: current.EnablePredictNext,
                    rules: current.Rules,
                    pauseEverySteps: current.PauseEverySteps,
                    maxToolsPerReply: current.MaxToolsPerReply,
                    inlineExcludedHostIds: current.InlineExcludedHosts,
                    completionExcludedHostIds: current.CompletionExcludedHosts),
                AiKeyChange.Keep,
                null);
        }

        public AiSettingsService CreatePeerSettings() =>
            new(
                Path.Combine(_directoryPath, "remote.db"),
                Secrets,
                _modelCatalog,
                Redactor);

        public void Dispose()
        {
            Transport.Dispose();
            _modelCatalog.Dispose();
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(_directoryPath))
            {
                Directory.Delete(_directoryPath, recursive: true);
            }
        }
    }

    private sealed class RecordingSecretStore : ISecretStore
    {
        private readonly ConcurrentDictionary<string, byte[]> _values =
            new(StringComparer.Ordinal);

        public ValueTask<SecretMaterial?> ResolveAsync(
            SecretReference reference,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(
                _values.TryGetValue(reference.Value, out var value)
                    ? SecretMaterial.FromUtf8Bytes(value)
                    : null);
        }

        public ValueTask<bool> ExistsAsync(
            SecretReference reference,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(_values.ContainsKey(reference.Value));
        }

        public ValueTask SaveAsync(
            SecretReference reference,
            SecretMaterial value,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _values[reference.Value] = value.CopyBytes();
            return ValueTask.CompletedTask;
        }

        public ValueTask DeleteAsync(
            SecretReference reference,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _values.TryRemove(reference.Value, out _);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class RecordingChatHandler : HttpMessageHandler
    {
        private readonly ConcurrentQueue<CapturedChatRequest> _requests = new();

        public Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>?
            Responder { get; set; }

        public int SendCount => _requests.Count;

        public CapturedChatRequest LastRequest => _requests.Last();

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? Array.Empty<byte>()
                : await request.Content.ReadAsByteArrayAsync(cancellationToken)
                    .ConfigureAwait(false);
            var captured = new CapturedChatRequest(
                request.RequestUri?.AbsoluteUri ?? string.Empty,
                body,
                request.Headers.Authorization?.Scheme,
                request.Headers.Authorization?.Parameter);
            _requests.Enqueue(captured);
            var response = Responder is null
                ? SseResponse("safe answer")
                : await Responder(request, cancellationToken)
                    .ConfigureAwait(false);
            return response;
        }
    }

    private sealed record CapturedChatRequest(
        string RequestUri,
        byte[] Body,
        string? AuthorizationScheme,
        string? AuthorizationParameter);

    private sealed class BlockingSseContent : HttpContent
    {
        public BlockingSseContent()
        {
            Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
        }

        public TaskCompletionSource ReadStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override Task<Stream> CreateContentReadStreamAsync(
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult<Stream>(new BlockingStream(ReadStarted));
        }

        protected override Task SerializeToStreamAsync(
            Stream stream,
            TransportContext? context) =>
            throw new NotSupportedException();

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private sealed class BlockingStream : Stream
    {
        private readonly TaskCompletionSource _readStarted;

        public BlockingStream(TaskCompletionSource readStarted)
        {
            _readStarted = readStarted;
        }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            _readStarted.TrySetResult();
            await Task.Delay(
                Timeout.InfiniteTimeSpan,
                cancellationToken);
            return 0;
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) =>
            throw new NotSupportedException();

        public override void SetLength(long value) =>
            throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();
    }

    private sealed class UnusedHttpMessageHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            throw new InvalidOperationException("The model catalog is not used.");
    }
}
