using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Remote.Core.AI;
using Remote.Core.Security;
using Remote.Security;

namespace Remote.AI.Tests;

[TestClass]
public sealed class OpenAiChatCompletionsClientTests
{
    private const string KeyReference = "provider-key";
    private const string Key = "opaque-key-123";
    private const string Endpoint = "https://ai.example.test/v1/chat/completions";
    private const string ResponsesEndpoint = "https://ai.example.test/v1/responses";
    private const string AnthropicEndpoint = "https://ai.example.test/v1/messages";
    private const string KnownApiKey = "sk-" + "0123456789abcdef";

    [TestMethod]
    public void AiRequest_RequiresConversationIdAndPreservesItWithoutTrimming()
    {
        const string conversationId = "  conversation  ";

        var request = CreateRequest(conversationId: conversationId);

        Assert.AreEqual(conversationId, request.ConversationId);
        Assert.ThrowsExactly<ArgumentException>(
            () => new AiRequest(
                AiProtocol.OpenAiChatCompletions,
                new Uri(Endpoint),
                new SecretReference(KeyReference),
                "model-1",
                [new AiMessage(AiRole.User, "hello")],
                string.Empty));
        Assert.ThrowsExactly<ArgumentNullException>(
            () => new AiRequest(
                AiProtocol.OpenAiChatCompletions,
                new Uri(Endpoint),
                new SecretReference(KeyReference),
                "model-1",
                [new AiMessage(AiRole.User, "hello")],
                null!));
    }

    [TestMethod]
    public void AiRequest_RejectsEndpointFragments()
    {
        Assert.ThrowsExactly<ArgumentException>(
            () => CreateRequest(endpoint: "https://ai.example.test/chat#fragment"));
        Assert.ThrowsExactly<ArgumentException>(
            () => CreateRequest(endpoint: "https://ai.example.test/chat#"));
    }

    [TestMethod]
    public async Task StreamAsync_PostsExactEndpointHeadersAndJson()
    {
        const string customEndpoint = "https://ai.example.test/custom/chat?api-version=1";
        var bundle = CreateClient(
            (_, _) => Task.FromResult(SseResponse(SseBody(ChunkJson("ok")))));
        using var client = bundle.Client;

        var result = await CollectAsync(
            client.StreamAsync(
                CreateRequest(
                    "hello",
                    systemPrompt: "system prompt",
                    endpoint: customEndpoint)));

        CollectionAssert.AreEqual(new[] { "ok" }, result);
        Assert.AreEqual(1, bundle.Handler.SendCount);
        Assert.AreEqual(1, bundle.Provider.ResolveCount);
        var request = bundle.Handler.LastRequest;
        Assert.AreEqual("POST", request.Method);
        Assert.AreEqual(customEndpoint, request.RequestUri);
        Assert.AreEqual("Bearer", request.AuthorizationScheme);
        Assert.AreEqual(Key, request.AuthorizationParameter);
        CollectionAssert.AreEqual(
            new[] { "text/event-stream", "application/json" },
            request.Accept.ToArray());
        var contentType = MediaTypeHeaderValue.Parse(request.ContentType!);
        Assert.AreEqual("application/json", contentType.MediaType);
        Assert.AreEqual("utf-8", contentType.CharSet);
        AssertNoKeyOutsideAuthorization(request, Key);
        Assert.IsFalse(
            Encoding.UTF8.GetString(request.Body)
                .Contains("conversation-1", StringComparison.Ordinal));

        using var document = JsonDocument.Parse(request.Body);
        var root = document.RootElement;
        Assert.AreEqual("model-1", root.GetProperty("model").GetString());
        Assert.IsTrue(root.GetProperty("stream").GetBoolean());
        var messages = root.GetProperty("messages");
        Assert.AreEqual(2, messages.GetArrayLength());
        Assert.AreEqual("system", messages[0].GetProperty("role").GetString());
        Assert.AreEqual("system prompt", messages[0].GetProperty("content").GetString());
        Assert.AreEqual("user", messages[1].GetProperty("role").GetString());
        Assert.AreEqual("hello", messages[1].GetProperty("content").GetString());
        var bodyText = Encoding.UTF8.GetString(request.Body);
        Assert.IsFalse(bodyText.Contains("\"tools\"", StringComparison.Ordinal));
        Assert.IsFalse(bodyText.Contains("\"functions\"", StringComparison.Ordinal));
        Assert.IsFalse(bodyText.Contains("\"tool_choice\"", StringComparison.Ordinal));
    }

    [TestMethod]
    [DataRow(AiProtocol.OpenAiChatCompletions, false)]
    [DataRow(AiProtocol.OpenAiResponses, false)]
    [DataRow(AiProtocol.AnthropicMessages, false)]
    [DataRow(AiProtocol.OpenAiChatCompletions, true)]
    [DataRow(AiProtocol.OpenAiResponses, true)]
    [DataRow(AiProtocol.AnthropicMessages, true)]
    public async Task SshTurn_ParsesOnlyAnOfferedActionWithItsCurrentHandle(AiProtocol protocol, bool shell)
    {
        var target = Guid.NewGuid().ToString("N");
        var fields = new Dictionary<string, object> { ["target"] = target };
        var name = shell ? "run_shell_command" : "read_server_status";
        var kind = shell ? AiSshActionKind.RunShellCommand : AiSshActionKind.ServerStatus;
        if (shell)
        {
            fields["command"] = "docker stats --no-stream";
            fields["purpose"] = "Inspect usage";
            fields["timeout_seconds"] = 20;
            fields["cwd"] = "/srv/My App";
        }
        var bundle = CreateClient((_, _) =>
        {
            var arguments = JsonSerializer.Serialize(fields);
            var body = protocol switch
            {
                AiProtocol.OpenAiChatCompletions => JsonSerializer.Serialize(new
                {
                    choices = new[] { new
                    {
                        finish_reason = "tool_calls",
                        message = new
                        {
                            role = "assistant",
                            content = (string?)null,
                            tool_calls = new[] { new
                            {
                                id = "call_1",
                                type = "function",
                                function = new { name, arguments },
                            } },
                        },
                    } },
                }),
                AiProtocol.OpenAiResponses => JsonSerializer.Serialize(new
                {
                    status = "completed",
                    output = new[] { new
                    {
                        type = "function_call", call_id = "call_1",
                        name, arguments,
                    } },
                }),
                _ => JsonSerializer.Serialize(new
                {
                    type = "message",
                    role = "assistant",
                    stop_reason = "tool_use",
                    content = new[] { new
                    {
                        type = "tool_use", id = "toolu_1",
                        name, input = fields,
                    } },
                }),
            };
            return Task.FromResult(JsonResponse(body, HttpStatusCode.OK));
        });
        using var client = bundle.Client;
        var request = CreateRequest(protocol: protocol, endpoint: protocol switch
        {
            AiProtocol.OpenAiResponses => ResponsesEndpoint,
            AiProtocol.AnthropicMessages => AnthropicEndpoint,
            _ => Endpoint,
        });
        AiSshActionTool[] tools = [new(kind, target, RequiresWorkingDirectory: shell)];

        var result = await client.CompleteSshTurnAsync(request, tools, CancellationToken.None);

        Assert.AreEqual(
            shell
                ? new AiSshActionCall(kind, target, Command: "docker stats --no-stream",
                    TimeoutSeconds: 20, Purpose: "Inspect usage", WorkingDirectory: "/srv/My App")
                : new AiSshActionCall(kind, target),
            result.Calls.Single());
        Assert.AreEqual(string.Empty, result.Text);
        CollectionAssert.AreEqual(
            new[] { "application/json" },
            bundle.Handler.LastRequest.Accept.ToArray());
        using var sent = JsonDocument.Parse(bundle.Handler.LastRequest.Body);
        Assert.IsFalse(sent.RootElement.GetProperty("stream").GetBoolean());
        var tool = sent.RootElement.GetProperty("tools")[0];
        var schema = protocol == AiProtocol.OpenAiChatCompletions
            ? tool.GetProperty("function").GetProperty("parameters")
            : tool.GetProperty(protocol == AiProtocol.AnthropicMessages ? "input_schema" : "parameters");
        Assert.AreEqual(target, schema.GetProperty("properties").GetProperty("target")
            .GetProperty("enum")[0].GetString());

        Assert.AreEqual(shell, schema.GetProperty("properties").TryGetProperty("cwd", out _));
        Assert.AreEqual(shell, schema.GetProperty("required").EnumerateArray().Any(x => x.GetString() == "cwd"));
        if (shell)
        {
            // A tool bound to the reported pane directory cannot accept an override.
            var overridden = await Assert.ThrowsExactlyAsync<AiServiceException>(() =>
                client.CompleteSshTurnAsync(request, [new(kind, target)], CancellationToken.None));
            Assert.AreEqual(AiErrorCategory.InvalidResponse, overridden.Category);
            foreach (var invalid in new[] { "relative/path", "/srv/../", null })
            {
                if (invalid is null)
                {
                    fields.Remove("cwd");
                }
                else
                {
                    fields["cwd"] = invalid;
                }

                var rejected = await Assert.ThrowsExactlyAsync<AiServiceException>(() =>
                    client.CompleteSshTurnAsync(request, tools, CancellationToken.None));
                Assert.AreEqual(AiErrorCategory.InvalidResponse, rejected.Category);
            }

            fields["cwd"] = "/srv/My App";
        }

        fields["target"] = Guid.NewGuid().ToString("N");
        var error = await Assert.ThrowsExactlyAsync<AiServiceException>(
            () => client.CompleteSshTurnAsync(request, tools, CancellationToken.None));
        Assert.AreEqual(AiErrorCategory.InvalidResponse, error.Category);
    }

    [TestMethod]
    public async Task SshTurn_RejectsSseInsteadOfDroppingToolData()
    {
        var bundle = CreateClient(
            (_, _) => Task.FromResult(SseResponse(SseBody(ChunkJson("text only")))));
        using var client = bundle.Client;
        AiSshActionTool[] tools =
            [new(AiSshActionKind.ServerStatus, Guid.NewGuid().ToString("N"))];

        var error = await Assert.ThrowsExactlyAsync<AiServiceException>(
            () => client.CompleteSshTurnAsync(
                CreateRequest(),
                tools,
                CancellationToken.None));

        Assert.AreEqual(AiErrorCategory.InvalidResponse, error.Category);
        CollectionAssert.AreEqual(
            new[] { "application/json" },
            bundle.Handler.LastRequest.Accept.ToArray());
    }

    [TestMethod]
    public async Task SshTurn_PreparesInternalSystemPromptWithStrictMessages()
    {
        var target = Guid.NewGuid().ToString("N");
        var bundle = CreateClient((_, _) =>
        {
            var arguments = JsonSerializer.Serialize(new { target });
            var body = JsonSerializer.Serialize(new
            {
                choices = new[] { new
                {
                    finish_reason = "tool_calls",
                    message = new
                    {
                        role = "assistant",
                        content = (string?)null,
                        tool_calls = new[] { new
                        {
                            id = "call_1",
                            type = "function",
                            function = new { name = "read_server_status", arguments },
                        } },
                    },
                } },
            });
            return Task.FromResult(JsonResponse(body, HttpStatusCode.OK));
        });
        using var client = bundle.Client;
        bundle.Aliases.GetOrCreateAlias(
            "conversation-1",
            new ProtectedEntity(ProtectedEntityKind.User, "user"));

        var result = await client.CompleteSshTurnAsync(
            CreateRequest(
                systemPrompt: "When the user approves an action, run it once.",
                strictPreparedMessages: true),
            [new AiSshActionTool(AiSshActionKind.ServerStatus, target)],
            CancellationToken.None);

        Assert.AreEqual(AiSshActionKind.ServerStatus, result.Calls.Single().Kind);
        using var sent = JsonDocument.Parse(bundle.Handler.LastRequest.Body);
        Assert.AreEqual(
            "When the [用户1] approves an action, run it once.",
            sent.RootElement.GetProperty("messages")[0].GetProperty("content").GetString());
    }

    [TestMethod]
    [DataRow("tools", "unsupported_parameter", AiErrorCategory.ToolsUnsupported)]
    [DataRow("model", "unsupported_parameter", AiErrorCategory.RequestRejected)]
    [DataRow("tools", "invalid_value", AiErrorCategory.RequestRejected)]
    public async Task SshTurn_ClassifiesOnlyExplicitToolCapabilityErrors(
        string parameter, string code, AiErrorCategory expected)
    {
        var bundle = CreateClient((_, _) => Task.FromResult(JsonResponse(
            JsonSerializer.Serialize(new { error = new { code, param = parameter } }),
            HttpStatusCode.BadRequest)));
        using var client = bundle.Client;
        var error = await Assert.ThrowsExactlyAsync<AiServiceException>(() =>
            client.CompleteSshTurnAsync(CreateRequest(),
                [new AiSshActionTool(AiSshActionKind.ServerStatus, Guid.NewGuid().ToString("N"))],
                CancellationToken.None));
        Assert.AreEqual(expected, error.Category);
        Assert.AreEqual(1, bundle.Handler.SendCount);
    }

    [TestMethod]
    public async Task StreamAsync_YieldsOneFullRedactedAliasedChunk()
    {
        var bundle = CreateClient(
            (_, _) => Task.FromResult(
                SseResponse(
                    SseBody(
                        ChunkJson("pass"),
                        ChunkJson("word =\nhunter2 connect server."),
                        ChunkJson("internal")))));
        using var client = bundle.Client;
        bundle.Aliases.GetOrCreateAlias(
            "conversation-1",
            new ProtectedEntity(ProtectedEntityKind.Host, "server.internal"));

        var result = await CollectAsync(client.StreamAsync(CreateRequest()));

        Assert.AreEqual(1, result.Count);
        Assert.IsTrue(result[0].StartsWith("pass", StringComparison.Ordinal));
        Assert.IsTrue(
            result[0].EndsWith(" =\n[已隐藏] connect [主机1]", StringComparison.Ordinal));
        Assert.IsFalse(result[0].Contains("hunter2", StringComparison.Ordinal));
        Assert.AreEqual(1, bundle.Aliases.GetAssignments("conversation-1").Count);
    }

    [TestMethod]
    public async Task StreamAsync_KeepsConversationAliasesIsolatedInRequestBody()
    {
        var bundle = CreateClient(
            (_, _) => Task.FromResult(SseResponse(SseBody(ChunkJson("ok")))));
        using var client = bundle.Client;
        Assert.AreEqual(
            "[主机1]",
            bundle.Aliases.GetOrCreateAlias(
                "conversation-a",
                new ProtectedEntity(ProtectedEntityKind.Host, "alpha.example")));
        Assert.AreEqual(
            "[主机1]",
            bundle.Aliases.GetOrCreateAlias(
                "conversation-b",
                new ProtectedEntity(ProtectedEntityKind.Host, "beta.example")));

        await CollectAsync(
            client.StreamAsync(
                CreateRequest(
                    "alpha.example then beta.example",
                    conversationId: "conversation-a")));
        using (var document = JsonDocument.Parse(bundle.Handler.LastRequest.Body))
        {
            Assert.AreEqual(
                "[主机1] then beta.example",
                document.RootElement.GetProperty("messages")[0].GetProperty("content").GetString());
        }

        await CollectAsync(
            client.StreamAsync(
                CreateRequest(
                    "alpha.example then beta.example",
                    conversationId: "conversation-b")));
        using (var document = JsonDocument.Parse(bundle.Handler.LastRequest.Body))
        {
            Assert.AreEqual(
                "alpha.example then [主机1]",
                document.RootElement.GetProperty("messages")[0].GetProperty("content").GetString());
        }
    }

    [TestMethod]
    public async Task StreamAsync_RedactsDatabaseUriAndPasswdBeforeHttp()
    {
        const string content =
            "postgresql://synthetic-user:synthetic-db-password@db.example.test:5432/app?sslmode=require " +
            "passwd=synthetic-passwd-value";
        var bundle = CreateClient(
            (_, _) => Task.FromResult(SseResponse(SseBody(ChunkJson("ok")))));
        using var client = bundle.Client;

        var result = await CollectAsync(client.StreamAsync(CreateRequest(content)));

        CollectionAssert.AreEqual(new[] { "ok" }, result);
        var request = bundle.Handler.LastRequest;
        using (var document = JsonDocument.Parse(request.Body))
        {
            Assert.AreEqual(
                "[已隐藏] passwd=[已隐藏]",
                document.RootElement.GetProperty("messages")[0].GetProperty("content").GetString());
        }

        var body = Encoding.UTF8.GetString(request.Body);
        foreach (var fragment in new[]
                 {
                     "postgresql://",
                     "synthetic-user",
                     "synthetic-db-password",
                     "db.example.test",
                     "5432/app",
                     "sslmode=require",
                     "synthetic-passwd-value",
                 })
        {
            Assert.IsFalse(body.Contains(fragment, StringComparison.Ordinal));
        }
    }

    [TestMethod]
    public async Task StreamAsync_RedactsDatabaseUriAndPasswdAcrossResponseEvents()
    {
        var bundle = CreateClient(
            (_, _) => Task.FromResult(
                SseResponse(
                    SseBody(
                        ChunkJson("rediss://synthetic-cache-user:synthetic-"),
                        ChunkJson("cache-password@cache.example.test:6379/0 passwd=synthetic-"),
                        ChunkJson("passwd-value")))));
        using var client = bundle.Client;

        var result = await CollectAsync(client.StreamAsync(CreateRequest()));

        CollectionAssert.AreEqual(new[] { "[已隐藏] passwd=[已隐藏]" }, result);
        foreach (var fragment in new[]
                 {
                     "rediss://",
                     "synthetic-cache-user",
                     "synthetic-cache-password",
                     "cache.example.test",
                     "synthetic-passwd-value",
                 })
        {
            Assert.IsFalse(
                result[0].Contains(fragment, StringComparison.Ordinal));
        }
    }

    [TestMethod]
    public async Task StreamAsync_RedactsCompletePrivateKeyAcrossEvents()
    {
        var bundle = CreateClient(
            (_, _) => Task.FromResult(
                SseResponse(
                    SseBody(
                        ChunkJson("-----BEGIN OPENSSH PRIVATE "),
                        ChunkJson("KEY-----\nABC\n"),
                        ChunkJson("-----END OPENSSH PRIVATE KEY-----")))));
        using var client = bundle.Client;

        var result = await CollectAsync(client.StreamAsync(CreateRequest()));

        CollectionAssert.AreEqual(
            new[] { SensitiveTextRedactor.Replacement },
            result);
    }

    [TestMethod]
    public async Task StreamAsync_BlocksIncompletePrivateKeyAcrossEvents()
    {
        var bundle = CreateClient(
            (_, _) => Task.FromResult(
                SseResponse(
                    SseBody(
                        ChunkJson("-----BEGIN OPENSSH PRIVATE "),
                        ChunkJson("KEY-----\nABC")))));
        using var client = bundle.Client;

        await ExpectAiErrorAsync(
            client.StreamAsync(CreateRequest()),
            AiErrorCategory.BlockedByLocalPolicy);
        Assert.AreEqual(1, bundle.Handler.SendCount);
    }

    [TestMethod]
    public async Task StreamAsync_BlocksKeyInRequestFieldsWithoutHttp()
    {
        var cases = new (string Name, Func<AiRequest> Request)[]
        {
            ("model", () => CreateRequest(model: Key)),
            ("user", () => CreateRequest(userContent: Key)),
            ("system", () => CreateRequest(systemPrompt: Key)),
            ("conversation", () => CreateRequest(conversationId: Key)),
            ("url", () => CreateRequest(endpoint: $"{Endpoint}?key={Key}")),
            ("url-encoded", () => CreateRequest(endpoint: $"{Endpoint}?key=%6Fpaque%2Dkey%2D123")),
        };

        foreach (var item in cases)
        {
            var bundle = CreateClient(
                (_, _) => Task.FromResult(SseResponse(SseBody(ChunkJson("unused")))));
            using var client = bundle.Client;

            var error = await ExpectAiErrorAsync(
                client.StreamAsync(item.Request()),
                AiErrorCategory.BlockedByLocalPolicy);

            Assert.IsFalse(
                error.Message.Contains(Key, StringComparison.Ordinal),
                item.Name);
            Assert.AreEqual(1, bundle.Provider.ResolveCount, item.Name);
            Assert.AreEqual(0, bundle.Handler.SendCount, item.Name);
        }
    }

    [TestMethod]
    public async Task StreamAsync_RejectsRawRequestLimitsBeforeSecretResolution()
    {
        var tooManyMessages = Enumerable
            .Range(0, OpenAiChatCompletionsClient.MaximumMessageCount + 1)
            .Select(static index => new AiMessage(AiRole.User, $"message-{index}"))
            .ToArray();
        Assert.ThrowsExactly<ArgumentException>(() =>
            CreateRequest(
                model: new string(
                    'm',
                    OpenAiChatCompletionsClient.MaximumModelCharacters + 1)));
        var requests = new[]
        {
            new AiRequest(
                AiProtocol.OpenAiChatCompletions,
                new Uri(Endpoint),
                new SecretReference(KeyReference),
                "model-1",
                tooManyMessages,
                "conversation-1"),
            new AiRequest(
                AiProtocol.OpenAiChatCompletions,
                new Uri(Endpoint),
                new SecretReference(KeyReference),
                "model-1",
                [new AiMessage((AiRole)int.MaxValue, "hello")],
                "conversation-1"),
        };

        foreach (var request in requests)
        {
            var bundle = CreateClient(
                (_, _) => Task.FromResult(SseResponse(SseBody(ChunkJson("unused")))));
            using var client = bundle.Client;

            await ExpectAiErrorAsync(
                client.StreamAsync(request),
                AiErrorCategory.BlockedByLocalPolicy);

            Assert.AreEqual(0, bundle.Provider.ResolveCount);
            Assert.AreEqual(0, bundle.Handler.SendCount);
        }
    }

    [TestMethod]
    public async Task StreamAsync_BlocksKeyOnlyVisibleInFinalJson()
    {
        var bundle = CreateClient(
            (_, _) => Task.FromResult(SseResponse(SseBody(ChunkJson("unused")))),
            key: "stream");
        using var client = bundle.Client;

        await ExpectAiErrorAsync(
            client.StreamAsync(CreateRequest()),
            AiErrorCategory.BlockedByLocalPolicy);
        Assert.AreEqual(0, bundle.Handler.SendCount);
    }

    [TestMethod]
    public async Task StreamAsync_BlocksKnownKeyBeforeRedactorCanMaskIt()
    {
        var bundle = CreateClient(
            (_, _) => Task.FromResult(SseResponse(SseBody(ChunkJson("unused")))),
            key: KnownApiKey);
        using var client = bundle.Client;

        await ExpectAiErrorAsync(
            client.StreamAsync(CreateRequest($"use {KnownApiKey}")),
            AiErrorCategory.BlockedByLocalPolicy);
        Assert.AreEqual(0, bundle.Handler.SendCount);
    }

    [TestMethod]
    public async Task StreamAsync_StrictPreparedMessagesAcceptsMaskedHeadersAndAliases()
    {
        const string content =
            "Authorization: [已隐藏]\n" +
            "Cookie: [已隐藏]\n" +
            "api_key=[已隐藏]\n" +
            "host [IP1]";
        var bundle = CreateClient(
            (_, _) => Task.FromResult(SseResponse(SseBody(ChunkJson("ok")))));
        using var client = bundle.Client;
        bundle.Aliases.GetOrCreateAlias(
            "conversation-1",
            new ProtectedEntity(ProtectedEntityKind.IpAddress, "10.0.0.7"));

        var result = await CollectAsync(
            client.StreamAsync(
                CreateRequest(
                    content,
                    strictPreparedMessages: true)));

        CollectionAssert.AreEqual(new[] { "ok" }, result);
        using var document = JsonDocument.Parse(bundle.Handler.LastRequest.Body);
        Assert.AreEqual(
            content,
            document.RootElement
                .GetProperty("messages")[0]
                .GetProperty("content")
                .GetString());
    }

    [TestMethod]
    public async Task StreamAsync_StrictPreparedMessagesRejectsAnyRequiredRewrite()
    {
        var contents = new[]
        {
            "Authorization: Bearer opaque",
            "Cookie: session=opaque",
            "connect to 10.0.0.7",
        };

        foreach (var content in contents)
        {
            var bundle = CreateClient(
                (_, _) => Task.FromResult(SseResponse(SseBody(ChunkJson("unused")))));
            using var client = bundle.Client;

            await ExpectAiErrorAsync(
                client.StreamAsync(
                    CreateRequest(
                        content,
                        strictPreparedMessages: true)),
                AiErrorCategory.BlockedByLocalPolicy);

            Assert.AreEqual(0, bundle.Handler.SendCount);
        }
    }

    [TestMethod]
    public async Task StreamAsync_TimesOutWholeRoundTripAsNetworkWithoutContent()
    {
        var handler = new RecordingHttpMessageHandler(
            async (_, cancellationToken) =>
            {
                await Task.Delay(
                    Timeout.InfiniteTimeSpan,
                    cancellationToken);
                throw new InvalidOperationException();
            });
        var provider = TestSecretProvider.ForKey(Key);
        using var client = new OpenAiChatCompletionsClient(
            handler,
            provider,
            new SensitiveTextRedactor(),
            new ConversationAliasRegistry(),
            TimeSpan.FromMilliseconds(100));

        var error = await ExpectAiErrorAsync(
            client.StreamAsync(CreateRequest()),
            AiErrorCategory.Network);

        Assert.IsFalse(error.Message.Contains(Key, StringComparison.Ordinal));
        Assert.AreEqual(1, handler.SendCount);
    }

    [TestMethod]
    public async Task StreamAsync_BlocksKeyInRawResponse()
    {
        var payload =
            $"{{\"id\":\"{KnownApiKey}\",\"choices\":[{{\"delta\":{{\"content\":\"safe\"}},\"finish_reason\":null}}]}}";
        var bundle = CreateClient(
            (_, _) => Task.FromResult(SseResponse(SseBody(payload))),
            key: KnownApiKey);
        using var client = bundle.Client;

        await ExpectAiErrorAsync(
            client.StreamAsync(CreateRequest()),
            AiErrorCategory.BlockedByLocalPolicy);
    }

    [TestMethod]
    public async Task StreamAsync_BlocksEscapedKeyInJsonMetadata()
    {
        var payload =
            "{\"choices\":[{\"delta\":{\"content\":\"\\u006fpaque-key-123\"},\"finish_reason\":null}]}";
        var bundle = CreateClient(
            (_, _) => Task.FromResult(SseResponse(SseBody(payload))));
        using var client = bundle.Client;

        await ExpectAiErrorAsync(
            client.StreamAsync(CreateRequest()),
            AiErrorCategory.BlockedByLocalPolicy);
    }

    [TestMethod]
    public async Task StreamAsync_BlocksKeySplitAcrossContentEvents()
    {
        var midpoint = Key.Length / 2;
        var bundle = CreateClient(
            (_, _) => Task.FromResult(
                SseResponse(
                    SseBody(
                        ChunkJson(Key[..midpoint]),
                        ChunkJson(Key[midpoint..])))));
        using var client = bundle.Client;

        await ExpectAiErrorAsync(
            client.StreamAsync(CreateRequest()),
            AiErrorCategory.BlockedByLocalPolicy);
    }

    [TestMethod]
    public async Task StreamAsync_MapsKeyResolutionFailuresToAuthentication()
    {
        var providers = new Func<TestSecretProvider>[]
        {
            () => new TestSecretProvider(
                static (_, _) => ValueTask.FromResult<SecretMaterial?>(null)),
            () => TestSecretProvider.FromBytes(Array.Empty<byte>()),
            () => TestSecretProvider.FromBytes(new byte[] { 0xFF }),
            () => TestSecretProvider.ForKey("contains a space"),
            () => TestSecretProvider.ForKey("contains\ncontrol"),
            () => TestSecretProvider.ForKey("密钥"),
            () => new TestSecretProvider(
                (_, _) => ValueTask.FromException<SecretMaterial?>(
                    new InvalidOperationException(Key))),
            () => new TestSecretProvider(
                (_, _) => ValueTask.FromException<SecretMaterial?>(
                    new ObjectDisposedException(Key))),
            () => new TestSecretProvider(
                (_, _) => ValueTask.FromException<SecretMaterial?>(
                    new OperationCanceledException(Key))),
        };

        foreach (var createProvider in providers)
        {
            var handler = new RecordingHttpMessageHandler(
                (_, _) => Task.FromResult(SseResponse(SseBody(ChunkJson("unused")))));
            var provider = createProvider();
            var client = new OpenAiChatCompletionsClient(
                handler,
                provider,
                new SensitiveTextRedactor(),
                new ConversationAliasRegistry());
            using (client)
            {
                var error = await ExpectAiErrorAsync(
                    client.StreamAsync(CreateRequest()),
                    AiErrorCategory.Authentication);

                Assert.IsFalse(error.Message.Contains(Key, StringComparison.Ordinal));
                Assert.AreEqual(1, provider.ResolveCount);
                Assert.AreEqual(0, handler.SendCount);
            }
        }
    }

    [TestMethod]
    public async Task StreamAsync_UndefinedProtocolSkipsKeyResolution()
    {
        var handler = new RecordingHttpMessageHandler(
            (_, _) => Task.FromResult(SseResponse(SseBody(ChunkJson("unused")))));
        var provider = TestSecretProvider.ForKey(Key);
        var client = new OpenAiChatCompletionsClient(
            handler,
            provider,
            new SensitiveTextRedactor(),
            new ConversationAliasRegistry());
        using (client)
        {
            var request = new AiRequest(
                (AiProtocol)int.MaxValue,
                new Uri(Endpoint),
                new SecretReference(KeyReference),
                "model-1",
                [new AiMessage(AiRole.User, "hello")],
                "conversation-1");

            await ExpectAiErrorAsync(
                client.StreamAsync(request),
                AiErrorCategory.UnsupportedProtocol);

            Assert.AreEqual(0, provider.ResolveCount);
            Assert.AreEqual(0, handler.SendCount);
        }
    }

    [TestMethod]
    public async Task StreamAsync_ClassifiesStatusWithoutBodyReadOrRetry()
    {
        var cases = new (HttpStatusCode Status, AiErrorCategory Category)[]
        {
            (HttpStatusCode.Unauthorized, AiErrorCategory.Authentication),
            (HttpStatusCode.Forbidden, AiErrorCategory.Authentication),
            (HttpStatusCode.TooManyRequests, AiErrorCategory.RateLimited),
            (HttpStatusCode.BadRequest, AiErrorCategory.RequestRejected),
            (HttpStatusCode.NotFound, AiErrorCategory.RequestRejected),
            (HttpStatusCode.Redirect, AiErrorCategory.RequestRejected),
            (HttpStatusCode.InternalServerError, AiErrorCategory.Network),
            (HttpStatusCode.BadGateway, AiErrorCategory.Network),
        };

        foreach (var item in cases)
        {
            var body = Encoding.UTF8.GetBytes(Key);
            var content = new ReadTrackingContent(
                () => new ChunkedMemoryStream(body, 1),
                body.Length);
            content.Headers.ContentType = MediaTypeHeaderValue.Parse("text/event-stream");
            var response = new HttpResponseMessage(item.Status)
            {
                Content = content,
                ReasonPhrase = Key,
            };
            var bundle = CreateClient((_, _) => Task.FromResult(response));
            using var client = bundle.Client;

            var error = await ExpectAiErrorAsync(
                client.StreamAsync(CreateRequest()),
                item.Category);

            Assert.AreEqual(0, content.StreamRequestCount);
            Assert.AreEqual(1, bundle.Handler.SendCount);
            Assert.IsFalse(error.Message.Contains(Key, StringComparison.Ordinal));
        }
    }

    [TestMethod]
    public async Task StreamAsync_RejectsUnsupportedContentTypeWithoutBodyRead()
    {
        var cases = new string?[]
        {
            null,
            "text/plain; charset=utf-8",
            "application/problem+json",
            "text/event-stream; charset=iso-8859-1",
        };

        foreach (var contentType in cases)
        {
            var body = Encoding.UTF8.GetBytes(SseBody(ChunkJson("ok")));
            var content = new ReadTrackingContent(
                () => new ChunkedMemoryStream(body, 8),
                body.Length);
            if (contentType is not null)
            {
                content.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType);
            }

            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = content,
            };
            var bundle = CreateClient((_, _) => Task.FromResult(response));
            using var client = bundle.Client;

            await ExpectAiErrorAsync(
                client.StreamAsync(CreateRequest()),
                AiErrorCategory.InvalidResponse);
            Assert.AreEqual(0, content.StreamRequestCount);
        }
    }

    [TestMethod]
    public async Task StreamAsync_RejectsForbiddenToolStructuresAtAnyDepth()
    {
        var payloads = new[]
        {
            "{\"choices\":[{\"delta\":{\"content\":\"ok\",\"tool_calls\":[{\"id\":\"call-1\"}]}}]}",
            "{\"choices\":[{\"delta\":{\"content\":\"ok\"},\"meta\":{\"x\":{\"function_call\":{}}}}]}",
            "{\"choices\":[{\"delta\":{\"content\":\"ok\"},\"meta\":{\"a\":[{\"b\":{\"tool_calls\":[{}]}}]}}]}",
        };

        foreach (var payload in payloads)
        {
            var bundle = CreateClient(
                (_, _) => Task.FromResult(SseResponse(SseBody(payload))));
            using var client = bundle.Client;

            await ExpectAiErrorAsync(
                client.StreamAsync(CreateRequest()),
                AiErrorCategory.InvalidResponse);
        }
    }

    [TestMethod]
    public async Task StreamAsync_RejectsToolRolesAndToolFinishReasons()
    {
        var payloads = new[]
        {
            "{\"choices\":[{\"delta\":{\"role\":\"tool\",\"content\":\"ok\"}}]}",
            "{\"choices\":[{\"delta\":{\"role\":\"function\",\"content\":\"ok\"}}]}",
            "{\"choices\":[{\"delta\":{\"content\":\"ok\"},\"meta\":{\"role\":\"tool\"}}]}",
            "{\"choices\":[{\"delta\":{\"content\":\"ok\"},\"finish_reason\":\"tool\"}]}",
            "{\"choices\":[{\"delta\":{\"content\":\"ok\"},\"finish_reason\":\"function\"}]}",
            "{\"choices\":[{\"delta\":{\"content\":\"ok\"},\"finish_reason\":\"tool_calls\"}]}",
            "{\"choices\":[{\"delta\":{\"content\":\"ok\"},\"finish_reason\":\"function_call\"}]}",
        };

        foreach (var payload in payloads)
        {
            var bundle = CreateClient(
                (_, _) => Task.FromResult(SseResponse(SseBody(payload))));
            using var client = bundle.Client;

            await ExpectAiErrorAsync(
                client.StreamAsync(CreateRequest()),
                AiErrorCategory.InvalidResponse);
        }
    }

    [TestMethod]
    public async Task StreamAsync_RejectsInvalidJsonAndChoiceShapes()
    {
        var payloads = new[]
        {
            "{\"choices\":[{\"delta\":{\"content\":[]}}]}",
            "{\"choices\":[{\"delta\":{\"content\":{}}}]}",
            "{\"choices\":[]}",
            "{\"choices\":[{\"delta\":{\"content\":\"one\"}},{\"delta\":{\"content\":\"two\"}}]}",
            "{\"choices\":[{\"content\":\"missing delta\"}]}",
            "[]",
            "{\"choices\":[{\"delta\":{\"content\":\"ok\"},}]}",
            "/* comment */{\"choices\":[{\"delta\":{\"content\":\"ok\"}}]}",
            "{\"choices\":[{\"delta\":{\"content\":\"ok\"}}]} trailing",
            "{\"choices\":[{\"delta\":{\"content\":\"ok\"},\"finish_reason\":\"unknown\"}]}",
            "{\"choices\":[{\"delta\":{\"content\":\"ok\"}}],\"choices\":[]}",
            "",
        };

        foreach (var payload in payloads)
        {
            var bundle = CreateClient(
                (_, _) => Task.FromResult(SseResponse(SseBody(payload))));
            using var client = bundle.Client;

            await ExpectAiErrorAsync(
                client.StreamAsync(CreateRequest()),
                AiErrorCategory.InvalidResponse);
        }
    }

    [TestMethod]
    public async Task StreamAsync_RejectsJsonDepthAboveLimit()
    {
        var nested = new StringBuilder();
        for (var depth = 0; depth < 70; depth++)
        {
            nested.Append("{\"x\":");
        }

        nested.Append("null");
        for (var depth = 0; depth < 70; depth++)
        {
            nested.Append('}');
        }

        var payload =
            $"{{\"choices\":[{{\"delta\":{{\"content\":\"ok\"}}}}],\"extra\":{nested}}}";
        var bundle = CreateClient(
            (_, _) => Task.FromResult(SseResponse(SseBody(payload))));
        using var client = bundle.Client;

        await ExpectAiErrorAsync(
            client.StreamAsync(CreateRequest()),
            AiErrorCategory.InvalidResponse);
    }

    [TestMethod]
    public async Task StreamAsync_RejectsNonMessageEventsAndLateTools()
    {
        var nonMessage =
            "event: error\n" +
            SseEvent(ChunkJson("ok")) +
            SseDone();
        var lateTool =
            SseEvent(ChunkJson("ok")) +
            SseEvent(
                "{\"choices\":[{\"delta\":{\"content\":\"late\"," +
                "\"tool_calls\":[{\"id\":\"call-1\"}]}}]}") +
            SseDone();

        foreach (var body in new[] { nonMessage, lateTool })
        {
            var bundle = CreateClient((_, _) => Task.FromResult(SseResponse(body)));
            using var client = bundle.Client;

            await ExpectAiErrorAsync(
                client.StreamAsync(CreateRequest()),
                AiErrorCategory.InvalidResponse);
        }
    }

    [TestMethod]
    public async Task StreamAsync_RequiresExactDoneAndNonEmptyContent()
    {
        var bodies = new[]
        {
            string.Empty,
            SseEvent(ChunkJson("ok")),
            SseBody(ChunkJson(string.Empty)),
            SseEvent(ChunkJson("ok")) + SseEvent("[DONE] "),
            SseEvent(string.Empty) + SseDone(),
            SseEvent(ChunkJson("ok")) + SseEvent("[DONE]") + SseEvent("[DONE]"),
        };

        foreach (var body in bodies)
        {
            var bundle = CreateClient((_, _) => Task.FromResult(SseResponse(body)));
            using var client = bundle.Client;

            await ExpectAiErrorAsync(
                client.StreamAsync(CreateRequest()),
                AiErrorCategory.InvalidResponse);
        }
    }

    [TestMethod]
    public async Task StreamAsync_RejectsContentAfterDone()
    {
        var valid = SseBody(ChunkJson("ok"));
        var bodies = new[]
        {
            valid + SseEvent(ChunkJson("late")),
            valid + ": late comment\n\n",
            valid + "unknown-field: late\n\n",
            valid + "\n",
        };

        foreach (var body in bodies)
        {
            var bundle = CreateClient((_, _) => Task.FromResult(SseResponse(body)));
            using var client = bundle.Client;

            await ExpectAiErrorAsync(
                client.StreamAsync(CreateRequest()),
                AiErrorCategory.InvalidResponse);
        }
    }

    [TestMethod]
    public async Task StreamAsync_RejectsInvalidUtf8InEveryRawField()
    {
        var valid = Encoding.UTF8.GetBytes(SseBody(ChunkJson("ok")));
        var done = Encoding.UTF8.GetBytes(SseDone());
        var dataPrefix = Encoding.UTF8.GetBytes(
            "data: {\"choices\":[{\"delta\":{\"content\":\"");
        var dataSuffix = Encoding.UTF8.GetBytes("\"}}]}\n\n");
        var invalidOneByte = new byte[] { 0xFF };
        var invalidLeadByte = new byte[] { 0xC3 };
        var bodies = new[]
        {
            Concat(Encoding.UTF8.GetBytes(": bad "), invalidOneByte, Encoding.UTF8.GetBytes("\n\n"), valid),
            Concat(Encoding.UTF8.GetBytes("x-unknown: bad "), invalidLeadByte, Encoding.UTF8.GetBytes("\n\n"), valid),
            Concat(dataPrefix, invalidOneByte, dataSuffix, done),
            Concat(valid, Encoding.UTF8.GetBytes(": late "), invalidOneByte, Encoding.UTF8.GetBytes("\n\n")),
        };

        foreach (var body in bodies)
        {
            var bundle = CreateClient(
                (_, _) => Task.FromResult(SseResponse(body, chunkSize: 1)));
            using var client = bundle.Client;

            await ExpectAiErrorAsync(
                client.StreamAsync(CreateRequest()),
                AiErrorCategory.InvalidResponse);
        }
    }

    [TestMethod]
    public async Task StreamAsync_AcceptsMixedLineEndingsAndUtf8AcrossTinyReads()
    {
        var body =
            ": note\r\n" +
            "x-unknown: value\r" +
            "data: {\"choices\":[{\"delta\":{\"content\":\"你好\"},\"finish_reason\":null}]}\n" +
            "\r\n" +
            "data: [DONE]\r\n" +
            "\r\n";
        var bundle = CreateClient(
            (_, _) => Task.FromResult(
                SseResponse(Encoding.UTF8.GetBytes(body), chunkSize: 1)));
        using var client = bundle.Client;

        var result = await CollectAsync(client.StreamAsync(CreateRequest()));

        CollectionAssert.AreEqual(new[] { "你好" }, result);
    }

    [TestMethod]
    public async Task StreamAsync_AcceptsNormalRoleFinishAndUsageFrames()
    {
        var body = SseBody(
            "{\"choices\":[{\"index\":0,\"delta\":{\"role\":\"assistant\"},\"finish_reason\":null}]}",
            ChunkJson("ok"),
            "{\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"stop\"}]}",
            "{\"choices\":[],\"usage\":{\"prompt_tokens\":1,\"completion_tokens\":1,\"total_tokens\":2}}");
        var bundle = CreateClient(
            (_, _) => Task.FromResult(SseResponse(body)));
        using var client = bundle.Client;

        var result = await CollectAsync(client.StreamAsync(CreateRequest()));

        CollectionAssert.AreEqual(new[] { "ok" }, result);
    }

    [TestMethod]
    public async Task StreamAsync_AcceptsNullContentAndToolSentinels()
    {
        var body = SseBody(
            "{\"choices\":[{\"delta\":{\"role\":\"assistant\",\"content\":null,\"tool_calls\":null}}]}",
            "{\"choices\":[{\"delta\":{\"role\":null,\"content\":null,\"tool_calls\":[]}}]}",
            ChunkJson("ok"),
            "{\"choices\":[{\"delta\":{\"content\":null,\"tool_calls\":null},\"finish_reason\":\"stop\"}]}");
        var bundle = CreateClient(
            (_, _) => Task.FromResult(SseResponse(body)));
        using var client = bundle.Client;

        var result = await CollectAsync(client.StreamAsync(CreateRequest()));

        CollectionAssert.AreEqual(new[] { "ok" }, result);
    }

    [TestMethod]
    public async Task StreamAsync_DeepSeekReasoningChunkDoesNotLeakBeforeVisibleContent()
    {
        var body = SseBody(
            ReasoningChunkJson("internal reasoning"),
            "{\"choices\":[{\"delta\":{\"role\":\"assistant\",\"content\":\"visible answer\"},\"finish_reason\":\"stop\"}]}");
        var bundle = CreateClient(
            (_, _) => Task.FromResult(SseResponse(body)));
        using var client = bundle.Client;

        var result = await CollectAsync(client.StreamAsync(CreateRequest()));

        CollectionAssert.AreEqual(new[] { "visible answer" }, result);
        Assert.AreEqual(1, bundle.Handler.SendCount);
    }

    [TestMethod]
    public async Task StreamAsync_BlocksCurrentKeyInsideDeepSeekReasoningWithoutOutput()
    {
        var body = SseBody(
            ReasoningChunkJson($"reasoning contains {KnownApiKey}"));
        var bundle = CreateClient(
            (_, _) => Task.FromResult(SseResponse(body)),
            key: KnownApiKey);
        using var client = bundle.Client;

        var error = await ExpectAiErrorAsync(
            client.StreamAsync(CreateRequest()),
            AiErrorCategory.BlockedByLocalPolicy);

        Assert.AreEqual(1, bundle.Handler.SendCount);
        Assert.IsFalse(error.Message.Contains(KnownApiKey, StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task StreamAsync_RejectsDeepSeekReasoningWithoutVisibleContent()
    {
        var body = SseBody(
            ReasoningChunkJson("reasoning only"));
        var bundle = CreateClient(
            (_, _) => Task.FromResult(SseResponse(body)));
        using var client = bundle.Client;

        await ExpectAiErrorAsync(
            client.StreamAsync(CreateRequest()),
            AiErrorCategory.InvalidResponse);

        Assert.AreEqual(1, bundle.Handler.SendCount);
    }

    [TestMethod]
    public async Task StreamAsync_EnforcesPhysicalLineLimitExactly()
    {
        var exact = CreateClient(
            (_, _) => Task.FromResult(
                SseResponse(CreateLineBody(OpenAiChatCompletionsClient.MaximumLineBytes))));
        using (var client = exact.Client)
        {
            var result = await CollectAsync(client.StreamAsync(CreateRequest()));
            CollectionAssert.AreEqual(new[] { "ok" }, result);
        }

        var over = CreateClient(
            (_, _) => Task.FromResult(
                SseResponse(
                    CreateLineBody(OpenAiChatCompletionsClient.MaximumLineBytes + 1))));
        using (var client = over.Client)
        {
            await ExpectAiErrorAsync(
                client.StreamAsync(CreateRequest()),
                AiErrorCategory.InvalidResponse);
        }
    }

    [TestMethod]
    public async Task StreamAsync_EnforcesRawEventLimitExactly()
    {
        var exact = CreateClient(
            (_, _) => Task.FromResult(
                SseResponse(CreateEventBody(OpenAiChatCompletionsClient.MaximumEventBytes))));
        using (var client = exact.Client)
        {
            var result = await CollectAsync(client.StreamAsync(CreateRequest()));
            CollectionAssert.AreEqual(new[] { "ok" }, result);
        }

        var over = CreateClient(
            (_, _) => Task.FromResult(
                SseResponse(
                    CreateEventBody(OpenAiChatCompletionsClient.MaximumEventBytes + 1))));
        using (var client = over.Client)
        {
            await ExpectAiErrorAsync(
                client.StreamAsync(CreateRequest()),
                AiErrorCategory.InvalidResponse);
        }
    }

    [TestMethod]
    [DataRow(AiProtocol.OpenAiChatCompletions, false)]
    [DataRow(AiProtocol.OpenAiResponses, false)]
    [DataRow(AiProtocol.AnthropicMessages, false)]
    [DataRow(AiProtocol.OpenAiChatCompletions, true)]
    public async Task CompleteWithPreviewAsync_PublishesSafeTextBeforeTerminator(
        AiProtocol protocol,
        bool failAfterPreview)
    {
        const string safe = "## Verified paragraph\n\n";
        const string keyBlock = "-----BEGIN " + "OPENSSH PRIVATE KEY-----\n" +
            "synthetic test content\n" +
            "-----END " + "OPENSSH PRIVATE KEY-----\n";
        var (endpoint, preamble, end, encodeDelta) = PreviewWireFormat(protocol);
        var first = Encoding.UTF8.GetBytes(preamble + encodeDelta(safe));
        var second = Encoding.UTF8.GetBytes(encodeDelta(keyBlock[..15]) +
            encodeDelta(keyBlock[15..]) + end + (failAfterPreview ? ": invalid after completion\n" : ""));
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var allowFinal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var published = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var snapshots = new List<string>();
        var reads = 0;
        using var stream = new ScriptedReadStream(async (destination, token) =>
        {
            if (reads++ == 0)
            {
                first.AsMemory().CopyTo(destination);
                return first.Length;
            }

            if (reads == 2)
            {
                await allowFinal.Task.WaitAsync(token);
                second.AsMemory().CopyTo(destination);
                return second.Length;
            }

            return 0;
        });
        var bundle = CreateClient((_, _) => Task.FromResult(StreamResponse(stream, first.Length + second.Length)));
        using var client = bundle.Client;

        var response = client.CompleteWithPreviewAsync(
            CreateRequest(protocol: protocol, endpoint: endpoint),
            snapshot =>
            {
                snapshots.Add(snapshot);
                published.TrySetResult(snapshot);
            }, lifetime.Token);
        try
        {
            Assert.AreEqual(safe, await published.Task.WaitAsync(lifetime.Token));
            Assert.IsFalse(response.IsCompleted);
        }
        finally
        {
            allowFinal.TrySetResult();
        }

        if (failAfterPreview)
        {
            var error = await Assert.ThrowsExactlyAsync<AiServiceException>(async () => await response);
            Assert.AreEqual(AiErrorCategory.InvalidResponse, error.Category);
        }
        else
        {
            Assert.AreEqual(safe + SensitiveTextRedactor.Replacement + "\n", await response);
        }

        CollectionAssert.AreEqual(new[] { safe }, snapshots);
    }

    private static (string Endpoint, string Preamble, string End, Func<string, string> Delta)
        PreviewWireFormat(AiProtocol protocol)
    {
        return protocol switch
        {
            AiProtocol.OpenAiChatCompletions => (Endpoint, "", SseDone(),
                value => SseEvent(ChunkJson(value))),
            AiProtocol.OpenAiResponses => (ResponsesEndpoint, "",
                NamedSse("response.completed", """{"type":"response.completed","response":{"status":"completed"}}"""),
                value => NamedSse("response.output_text.delta",
                    JsonSerializer.Serialize(new { type = "response.output_text.delta", delta = value }))),
            AiProtocol.AnthropicMessages => (AnthropicEndpoint,
                NamedSse("message_start", """{"type":"message_start","message":{"type":"message","role":"assistant","content":[]}}""") +
                NamedSse("content_block_start",
                    """{"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}"""),
                NamedSse("content_block_stop", """{"type":"content_block_stop","index":0}""") +
                NamedSse("message_delta", """{"type":"message_delta","delta":{"stop_reason":"end_turn"}}""") +
                NamedSse("message_stop", """{"type":"message_stop"}"""),
                value => NamedSse("content_block_delta",
                    JsonSerializer.Serialize(new
                    {
                        type = "content_block_delta",
                        index = 0,
                        delta = new { type = "text_delta", text = value },
                    }))),
            _ => throw new ArgumentOutOfRangeException(nameof(protocol)),
        };
    }

    [TestMethod]
    public async Task StreamAsync_EnforcesResponseLimitExactly()
    {
        var exact = CreateClient(
            (_, _) => Task.FromResult(
                SseResponse(CreateResponseBody(OpenAiChatCompletionsClient.MaximumResponseBytes))));
        using (var client = exact.Client)
        {
            var result = await CollectAsync(client.StreamAsync(CreateRequest()));
            CollectionAssert.AreEqual(new[] { "ok" }, result);
        }

        var over = CreateClient(
            (_, _) => Task.FromResult(
                SseResponse(
                    CreateResponseBody(OpenAiChatCompletionsClient.MaximumResponseBytes + 1))));
        using (var client = over.Client)
        {
            await ExpectAiErrorAsync(
                client.StreamAsync(CreateRequest()),
                AiErrorCategory.InvalidResponse);
        }
    }

    [TestMethod]
    public async Task StreamAsync_EnforcesRequestLimitExactly()
    {
        const string prefix =
            "{\"model\":\"m\",\"max_tokens\":4096,\"messages\":[{\"role\":\"user\",\"content\":\"";
        const string suffix = "\"}],\"stream\":true}";
        var overhead = Encoding.UTF8.GetByteCount(prefix) + Encoding.UTF8.GetByteCount(suffix);
        var exactContent = new string(
            'a',
            OpenAiChatCompletionsClient.MaximumRequestBytes - overhead);
        var bundle = CreateClient(
            (_, _) => Task.FromResult(SseResponse(SseBody(ChunkJson("ok")))));
        using (var client = bundle.Client)
        {
            var result = await CollectAsync(
                client.StreamAsync(CreateRequest(exactContent, model: "m")));
            CollectionAssert.AreEqual(new[] { "ok" }, result);
            Assert.AreEqual(
                OpenAiChatCompletionsClient.MaximumRequestBytes,
                bundle.Handler.LastRequest.Body.Length);
        }

        var over = CreateClient(
            (_, _) => Task.FromResult(SseResponse(SseBody(ChunkJson("ok")))));
        using (var client = over.Client)
        {
            await ExpectAiErrorAsync(
                client.StreamAsync(
                    CreateRequest(new string('a', exactContent.Length + 1), model: "m")),
                AiErrorCategory.BlockedByLocalPolicy);
            Assert.AreEqual(0, over.Handler.SendCount);
        }
    }

    [TestMethod]
    [DataRow(AiProtocol.OpenAiChatCompletions)]
    [DataRow(AiProtocol.OpenAiResponses)]
    [DataRow(AiProtocol.AnthropicMessages)]
    public async Task StreamAsync_EncodesAttachmentOnlyOnCurrentUserMessage(AiProtocol protocol)
    {
        var (endpoint, response) = protocol switch
        {
            AiProtocol.OpenAiResponses => (ResponsesEndpoint, ResponsesJson("visible")),
            AiProtocol.AnthropicMessages => (AnthropicEndpoint, AnthropicJson("visible")),
            _ => (Endpoint, ChatJson("visible")),
        };
        var bundle = CreateClient((_, _) => Task.FromResult(JsonResponse(response)));
        using var client = bundle.Client;
        var bytes = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jGd8AAAAASUVORK5CYII=");
        var expected = Convert.ToBase64String(bytes);
        var image = AiImageAttachment.FromBytes(bytes);
        Array.Clear(bytes);
        var request = new AiRequest(protocol, new Uri(endpoint), new SecretReference(KeyReference),
            "model-1", [new(AiRole.User, "caption"), new(AiRole.Assistant, "previous"), new(AiRole.User, "caption")],
            "conversation-1", image: image);
        CollectionAssert.AreEqual(new[] { "visible" }, await CollectAsync(client.StreamAsync(request)));

        using var document = JsonDocument.Parse(bundle.Handler.LastRequest.Body);
        var root = document.RootElement;
        Assert.IsFalse(root.TryGetProperty("tools", out _));
        var messages = root.GetProperty(protocol == AiProtocol.OpenAiResponses ? "input" : "messages");
        Assert.AreEqual("caption", messages[0].GetProperty("content").GetString());
        Assert.AreEqual("previous", messages[1].GetProperty("content").GetString());
        var parts = messages[2].GetProperty("content");
        Assert.AreEqual(2, parts.GetArrayLength());
        Assert.AreEqual(protocol == AiProtocol.OpenAiResponses ? "input_text" : "text",
            parts[0].GetProperty("type").GetString());
        Assert.AreEqual("caption", parts[0].GetProperty("text").GetString());
        var picture = parts[1];
        if (protocol == AiProtocol.AnthropicMessages)
        {
            Assert.AreEqual("image", picture.GetProperty("type").GetString());
            var source = picture.GetProperty("source");
            Assert.AreEqual("base64", source.GetProperty("type").GetString());
            Assert.AreEqual("image/png", source.GetProperty("media_type").GetString());
            Assert.AreEqual(expected, source.GetProperty("data").GetString());
        }
        else
        {
            Assert.AreEqual(protocol == AiProtocol.OpenAiResponses ? "input_image" : "image_url",
                picture.GetProperty("type").GetString());
            var url = picture.GetProperty("image_url");
            Assert.AreEqual("data:image/png;base64," + expected,
                (protocol == AiProtocol.OpenAiResponses ? url : url.GetProperty("url")).GetString());
        }
    }

    [TestMethod]
    public async Task StreamAsync_ImageBudgetOnlyExtendsTheRequestByTheEncodedBytes()
    {
        var input = new byte[AiImageAttachment.MaximumBytes];
        Array.Fill(input, (byte)0xfb);
        input[0] = 0xff;
        input[1] = 0xd8;
        input[2] = 0xff;
        var image = AiImageAttachment.FromBytes(input);
        Assert.AreEqual("image/jpeg", image.MediaType);
        Assert.ThrowsExactly<ArgumentException>(() => AiImageAttachment.FromBytes(new byte[input.Length + 1]));
        Assert.ThrowsExactly<ArgumentException>(() => AiImageAttachment.FromBytes("not an image"u8));
        var bundle = CreateClient((_, _) => Task.FromResult(JsonResponse(ChatJson("visible"))));
        using var client = bundle.Client;
        await CollectAsync(client.StreamAsync(CreateRequest(image: image)));
        using var document = JsonDocument.Parse(bundle.Handler.LastRequest.Body);
        var url = document.RootElement.GetProperty("messages")[0].GetProperty("content")[1]
            .GetProperty("image_url").GetProperty("url").GetString()!;
        Assert.AreEqual("data:image/jpeg;base64," + Convert.ToBase64String(input), url);
        await ExpectAiErrorAsync(client.StreamAsync(
            CreateRequest(new string('x', OpenAiChatCompletionsClient.MaximumRequestBytes), image: image)),
            AiErrorCategory.BlockedByLocalPolicy);
        Assert.AreEqual(1, bundle.Handler.SendCount);
    }

    [TestMethod]
    public async Task StreamAsync_BlocksInvalidConversationIdFromRegistry()
    {
        var conversationIds = new[]
        {
            new string('a', 201),
            "bad\tconversation",
        };

        foreach (var conversationId in conversationIds)
        {
            var bundle = CreateClient(
                (_, _) => Task.FromResult(SseResponse(SseBody(ChunkJson("unused")))));
            using var client = bundle.Client;
            var request = CreateRequest(conversationId: conversationId);

            await ExpectAiErrorAsync(
                client.StreamAsync(request),
                AiErrorCategory.BlockedByLocalPolicy);
            Assert.AreEqual(0, bundle.Provider.ResolveCount);
            Assert.AreEqual(0, bundle.Handler.SendCount);
        }
    }

    [TestMethod]
    public async Task StreamAsync_PropagatesCallerCancellationWithoutChunks()
    {
        var firstEvent = Encoding.UTF8.GetBytes(SseEvent(ChunkJson("ok")));
        var secondRead = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var callCount = 0;
        var stream = new ScriptedReadStream(
            async (buffer, cancellationToken) =>
            {
                if (Interlocked.Increment(ref callCount) == 1)
                {
                    var length = Math.Min(buffer.Length, firstEvent.Length);
                    firstEvent.AsMemory(0, length).Span.CopyTo(buffer.Span);
                    return length;
                }

                secondRead.TrySetResult(true);
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                return 0;
            });
        var bundle = CreateClient(
            (_, _) => Task.FromResult(StreamResponse(stream, firstEvent.Length)));
        using var client = bundle.Client;
        using var cancellation = new CancellationTokenSource();
        await using var enumerator = client
            .StreamAsync(CreateRequest(), cancellation.Token)
            .GetAsyncEnumerator(cancellation.Token);

        var moveNext = enumerator.MoveNextAsync().AsTask();
        await secondRead.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();

        try
        {
            await moveNext;
            Assert.Fail("The enumeration should have been cancelled.");
        }
        catch (OperationCanceledException)
        {
        }
    }

    [TestMethod]
    public async Task StreamAsync_MapsLateIoToNetworkWithoutYield()
    {
        var body = Encoding.UTF8.GetBytes(SseBody(ChunkJson("ok")));
        var offset = 0;
        var stream = new ScriptedReadStream(
            (buffer, _) =>
            {
                if (offset < body.Length)
                {
                    var length = Math.Min(buffer.Length, body.Length - offset);
                    body.AsMemory(offset, length).Span.CopyTo(buffer.Span);
                    offset += length;
                    return Task.FromResult(length);
                }

                return Task.FromException<int>(
                    new IOException($"late transport {Key}"));
            });
        var bundle = CreateClient(
            (_, _) => Task.FromResult(StreamResponse(stream, body.Length)));
        using var client = bundle.Client;

        var error = await ExpectAiErrorAsync(
            client.StreamAsync(CreateRequest()),
            AiErrorCategory.Network);

        Assert.IsFalse(error.Message.Contains(Key, StringComparison.Ordinal));
        Assert.AreEqual(1, bundle.Handler.SendCount);
        Assert.IsGreaterThan(0, stream.DisposeCount);
    }

    [TestMethod]
    public async Task StreamAsync_DisposeCancelsInflightAndIsIdempotent()
    {
        var firstEvent = Encoding.UTF8.GetBytes(SseEvent(ChunkJson("ok")));
        var secondRead = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var callCount = 0;
        var stream = new ScriptedReadStream(
            async (buffer, cancellationToken) =>
            {
                if (Interlocked.Increment(ref callCount) == 1)
                {
                    var length = Math.Min(buffer.Length, firstEvent.Length);
                    firstEvent.AsMemory(0, length).Span.CopyTo(buffer.Span);
                    return length;
                }

                secondRead.TrySetResult(true);
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                return 0;
            });
        var bundle = CreateClient(
            (_, _) => Task.FromResult(StreamResponse(stream, firstEvent.Length)));
        var client = bundle.Client;
        await using var enumerator = client.StreamAsync(CreateRequest()).GetAsyncEnumerator();

        var moveNext = enumerator.MoveNextAsync().AsTask();
        await secondRead.Task.WaitAsync(TimeSpan.FromSeconds(5));
        client.Dispose();
        client.Dispose();

        try
        {
            await moveNext;
            Assert.Fail("Disposal should have cancelled the in-flight request.");
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }

        Assert.AreEqual(1, bundle.Handler.DisposeCount);
        Assert.IsTrue(bundle.Handler.IsDisposed);

        await using var newEnumerator = client
            .StreamAsync(CreateRequest())
            .GetAsyncEnumerator();
        try
        {
            await newEnumerator.MoveNextAsync();
            Assert.Fail("A disposed client must not start a new enumeration.");
        }
        catch (ObjectDisposedException)
        {
        }
    }

    [TestMethod]
    public async Task StreamAsync_AllowsConcurrentRequests()
    {
        var bundle = CreateClient(
            async (_, _) =>
            {
                await Task.Yield();
                return SseResponse(SseBody(ChunkJson("ok")));
            });
        using var client = bundle.Client;

        var first = CollectAsync(
            client.StreamAsync(CreateRequest("first", conversationId: "first")));
        var second = CollectAsync(
            client.StreamAsync(CreateRequest("second", conversationId: "second")));
        var results = await Task.WhenAll(first, second);

        CollectionAssert.AreEqual(new[] { "ok" }, results[0]);
        CollectionAssert.AreEqual(new[] { "ok" }, results[1]);
        Assert.AreEqual(2, bundle.Handler.SendCount);
    }

    [TestMethod]
    public async Task StreamAsync_MapsTransportFailureToNetworkWithoutRetry()
    {
        var bundle = CreateClient(
            (_, _) => throw new HttpRequestException($"transport {Key}"));
        using var client = bundle.Client;

        var error = await ExpectAiErrorAsync(
            client.StreamAsync(CreateRequest()),
            AiErrorCategory.Network);

        Assert.IsFalse(error.Message.Contains(Key, StringComparison.Ordinal));
        Assert.AreEqual(1, bundle.Handler.SendCount);
    }

    [TestMethod]
    public async Task StreamAsync_HidesTransportCancellationAndDisposeFailures()
    {
        var failures = new Exception[]
        {
            new HttpRequestException($"transport {Key}"),
            new OperationCanceledException($"transport {Key}"),
            new ObjectDisposedException(Key),
        };

        foreach (var failure in failures)
        {
            var bundle = CreateClient((_, _) => throw failure);
            using var client = bundle.Client;

            var error = await ExpectAiErrorAsync(
                client.StreamAsync(CreateRequest()),
                AiErrorCategory.Network);

            Assert.IsFalse(error.Message.Contains(Key, StringComparison.Ordinal));
            Assert.AreEqual(1, bundle.Handler.SendCount);
        }
    }

    [TestMethod]
    public async Task StreamAsync_PostsResponsesRequestAndParsesNamedSse()
    {
        var bundle = CreateClient(
            (_, _) => Task.FromResult(SseResponse(ResponsesSse("visible"))));
        using var client = bundle.Client;

        var result = await CollectAsync(
            client.StreamAsync(
                CreateRequest(
                    "hello",
                    systemPrompt: "system prompt",
                    protocol: AiProtocol.OpenAiResponses,
                    endpoint: ResponsesEndpoint)));

        CollectionAssert.AreEqual(new[] { "visible" }, result);
        var request = bundle.Handler.LastRequest;
        Assert.AreEqual(ResponsesEndpoint, request.RequestUri);
        Assert.AreEqual("Bearer", request.AuthorizationScheme);
        Assert.AreEqual(Key, request.AuthorizationParameter);
        CollectionAssert.AreEqual(
            new[] { "text/event-stream", "application/json" },
            request.Accept.ToArray());
        AssertNoKeyOutsideExpectedAuthHeader(request, Key, "Authorization");

        using var document = JsonDocument.Parse(request.Body);
        var root = document.RootElement;
        Assert.AreEqual("model-1", root.GetProperty("model").GetString());
        Assert.AreEqual(
            "system prompt",
            root.GetProperty("instructions").GetString());
        Assert.IsTrue(root.GetProperty("stream").GetBoolean());
        var input = root.GetProperty("input");
        Assert.AreEqual(1, input.GetArrayLength());
        Assert.AreEqual("user", input[0].GetProperty("role").GetString());
        Assert.AreEqual("hello", input[0].GetProperty("content").GetString());
        Assert.IsFalse(root.TryGetProperty("messages", out _));
        Assert.IsFalse(root.TryGetProperty("tools", out _));
        Assert.IsFalse(root.TryGetProperty("functions", out _));
    }

    [TestMethod]
    public async Task StreamAsync_PostsAnthropicRequestAndParsesNamedSse()
    {
        var bundle = CreateClient(
            (_, _) => Task.FromResult(SseResponse(AnthropicSse("visible"))));
        using var client = bundle.Client;

        var result = await CollectAsync(
            client.StreamAsync(
                CreateRequest(
                    "hello",
                    systemPrompt: "system prompt",
                    protocol: AiProtocol.AnthropicMessages,
                    endpoint: AnthropicEndpoint)));

        CollectionAssert.AreEqual(new[] { "visible" }, result);
        var request = bundle.Handler.LastRequest;
        Assert.AreEqual(AnthropicEndpoint, request.RequestUri);
        Assert.IsNull(request.AuthorizationScheme);
        Assert.IsNull(request.AuthorizationParameter);
        Assert.AreEqual(Key, GetHeaderValue(request, "x-api-key"));
        Assert.AreEqual(
            AiModelCatalogClient.AnthropicVersion,
            GetHeaderValue(request, "anthropic-version"));
        CollectionAssert.AreEqual(
            new[] { "text/event-stream", "application/json" },
            request.Accept.ToArray());
        AssertNoKeyOutsideExpectedAuthHeader(request, Key, "x-api-key");

        using var document = JsonDocument.Parse(request.Body);
        var root = document.RootElement;
        Assert.AreEqual("model-1", root.GetProperty("model").GetString());
        Assert.AreEqual(
            OpenAiChatCompletionsClient.AnthropicMaximumOutputTokens,
            root.GetProperty("max_tokens").GetInt32());
        Assert.AreEqual(
            "system prompt",
            root.GetProperty("system").GetString());
        Assert.IsTrue(root.GetProperty("stream").GetBoolean());
        var messages = root.GetProperty("messages");
        Assert.AreEqual(1, messages.GetArrayLength());
        Assert.AreEqual("user", messages[0].GetProperty("role").GetString());
        Assert.AreEqual("hello", messages[0].GetProperty("content").GetString());
        Assert.IsFalse(root.TryGetProperty("tools", out _));
        Assert.IsFalse(root.TryGetProperty("thinking", out _));
    }

    [TestMethod]
    public async Task StreamAsync_RejectsAnthropicEventsOutsideMessageLifecycle()
    {
        var messageStart = NamedSse(
            "message_start",
            "{\"type\":\"message_start\",\"message\":{\"type\":\"message\",\"role\":\"assistant\",\"content\":[]}}");
        var blockStart = NamedSse(
            "content_block_start",
            "{\"type\":\"content_block_start\",\"index\":0,\"content_block\":{\"type\":\"text\",\"text\":\"\"}}");
        var blockDelta = NamedSse(
            "content_block_delta",
            "{\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"text_delta\",\"text\":\"ok\"}}");
        var blockStop = NamedSse(
            "content_block_stop",
            "{\"type\":\"content_block_stop\",\"index\":0}");
        var messageDelta = NamedSse(
            "message_delta",
            "{\"type\":\"message_delta\",\"delta\":{\"stop_reason\":\"end_turn\",\"stop_sequence\":null}}");
        var messageStop = NamedSse(
            "message_stop",
            "{\"type\":\"message_stop\"}");
        var lateBlockStart = NamedSse(
            "content_block_start",
            "{\"type\":\"content_block_start\",\"index\":1,\"content_block\":{\"type\":\"text\",\"text\":\"\"}}");
        var lateBlockDelta = NamedSse(
            "content_block_delta",
            "{\"type\":\"content_block_delta\",\"index\":1,\"delta\":{\"type\":\"text_delta\",\"text\":\"late\"}}");
        var lateBlockStop = NamedSse(
            "content_block_stop",
            "{\"type\":\"content_block_stop\",\"index\":1}");
        var bodies = new[]
        {
            blockStart + blockDelta + blockStop + messageDelta + messageStop,
            messageStart + messageStart + blockStart + blockDelta + blockStop + messageDelta + messageStop,
            messageStart + blockStart + blockDelta + messageDelta + blockStop + messageStop,
            messageStart + blockStart + blockDelta + blockStop + messageDelta +
            lateBlockStart + lateBlockDelta + lateBlockStop + messageStop,
        };

        foreach (var body in bodies)
        {
            var bundle = CreateClient(
                (_, _) => Task.FromResult(SseResponse(body)));
            using var client = bundle.Client;

            await ExpectAiErrorAsync(
                client.StreamAsync(
                    CreateRequest(
                        protocol: AiProtocol.AnthropicMessages,
                        endpoint: AnthropicEndpoint)),
                AiErrorCategory.InvalidResponse);
        }
    }

    [TestMethod]
    public async Task StreamAsync_AcceptsCompleteJsonForEveryProtocol()
    {
        var cases = new (AiProtocol Protocol, string Endpoint, string Body, string Expected)[]
        {
            (
                AiProtocol.OpenAiChatCompletions,
                Endpoint,
                ChatJson("chat json", reasoning: "hidden"),
                "chat json"),
            (
                AiProtocol.OpenAiResponses,
                ResponsesEndpoint,
                ResponsesJson("responses json", includeReasoning: true),
                "responses json"),
            (
                AiProtocol.AnthropicMessages,
                AnthropicEndpoint,
                AnthropicJson("anthropic json", includeThinking: true),
                "anthropic json"),
        };

        foreach (var item in cases)
        {
            var bundle = CreateClient(
                (_, _) => Task.FromResult(JsonResponse(item.Body)));
            using var client = bundle.Client;

            var result = await CollectAsync(
                client.StreamAsync(
                    CreateRequest(
                        protocol: item.Protocol,
                        endpoint: item.Endpoint)));

            CollectionAssert.AreEqual(new[] { item.Expected }, result);
            Assert.AreEqual(1, bundle.Handler.SendCount);
        }
    }

    [TestMethod]
    public async Task StreamAsync_AcceptsRefusalTextForEveryProtocolAndBodyKind()
    {
        var cases = new (AiProtocol Protocol, string Endpoint, HttpResponseMessage Response, string Expected)[]
        {
            (
                AiProtocol.OpenAiChatCompletions,
                Endpoint,
                SseResponse(ChatRefusalSse("chat refusal")),
                "chat refusal"),
            (
                AiProtocol.OpenAiChatCompletions,
                Endpoint,
                JsonResponse(ChatJson(null, refusal: "chat json refusal")),
                "chat json refusal"),
            (
                AiProtocol.OpenAiResponses,
                ResponsesEndpoint,
                SseResponse(ResponsesRefusalSse("responses refusal")),
                "responses refusal"),
            (
                AiProtocol.OpenAiResponses,
                ResponsesEndpoint,
                JsonResponse(ResponsesJson(null, refusal: "responses json refusal")),
                "responses json refusal"),
            (
                AiProtocol.AnthropicMessages,
                AnthropicEndpoint,
                SseResponse(AnthropicSse("anthropic refusal", stopReason: "refusal")),
                "anthropic refusal"),
            (
                AiProtocol.AnthropicMessages,
                AnthropicEndpoint,
                JsonResponse(AnthropicJson("anthropic json refusal", stopReason: "refusal")),
                "anthropic json refusal"),
        };

        foreach (var item in cases)
        {
            var bundle = CreateClient((_, _) => Task.FromResult(item.Response));
            using var client = bundle.Client;

            var result = await CollectAsync(
                client.StreamAsync(
                    CreateRequest(
                        protocol: item.Protocol,
                        endpoint: item.Endpoint)));

            CollectionAssert.AreEqual(new[] { item.Expected }, result);
        }
    }

    [TestMethod]
    public async Task StreamAsync_HidesReasoningWhenVisibleTextExists()
    {
        var cases = new (AiProtocol Protocol, string Endpoint, HttpResponseMessage Response)[]
        {
            (
                AiProtocol.OpenAiChatCompletions,
                Endpoint,
                SseResponse(
                    SseBody(
                        ReasoningChunkJson("hidden"),
                        ChunkJson("visible")))),
            (
                AiProtocol.OpenAiChatCompletions,
                Endpoint,
                JsonResponse(ChatJson("visible", reasoning: "hidden"))),
            (
                AiProtocol.OpenAiResponses,
                ResponsesEndpoint,
                SseResponse(ResponsesReasoningSse("visible"))),
            (
                AiProtocol.OpenAiResponses,
                ResponsesEndpoint,
                JsonResponse(ResponsesJson("visible", includeReasoning: true))),
            (
                AiProtocol.AnthropicMessages,
                AnthropicEndpoint,
                SseResponse(AnthropicReasoningSse("visible"))),
            (
                AiProtocol.AnthropicMessages,
                AnthropicEndpoint,
                JsonResponse(AnthropicJson("visible", includeThinking: true))),
        };

        foreach (var item in cases)
        {
            var bundle = CreateClient((_, _) => Task.FromResult(item.Response));
            using var client = bundle.Client;

            var result = await CollectAsync(
                client.StreamAsync(
                    CreateRequest(
                        protocol: item.Protocol,
                        endpoint: item.Endpoint)));

            CollectionAssert.AreEqual(new[] { "visible" }, result);
        }
    }

    [TestMethod]
    public async Task StreamAsync_RejectsReasoningWithoutVisibleText()
    {
        var cases = new (AiProtocol Protocol, string Endpoint, HttpResponseMessage Response)[]
        {
            (
                AiProtocol.OpenAiChatCompletions,
                Endpoint,
                SseResponse(SseBody(ReasoningChunkJson("hidden")))),
            (
                AiProtocol.OpenAiChatCompletions,
                Endpoint,
                JsonResponse(ChatJson(null, reasoning: "hidden"))),
            (
                AiProtocol.OpenAiResponses,
                ResponsesEndpoint,
                SseResponse(ResponsesReasoningOnlySse())),
            (
                AiProtocol.OpenAiResponses,
                ResponsesEndpoint,
                JsonResponse(ResponsesReasoningOnlyJson())),
            (
                AiProtocol.AnthropicMessages,
                AnthropicEndpoint,
                SseResponse(AnthropicReasoningOnlySse())),
            (
                AiProtocol.AnthropicMessages,
                AnthropicEndpoint,
                JsonResponse(AnthropicJson(null, includeThinking: true))),
        };

        foreach (var item in cases)
        {
            var bundle = CreateClient((_, _) => Task.FromResult(item.Response));
            using var client = bundle.Client;

            await ExpectAiErrorAsync(
                client.StreamAsync(
                    CreateRequest(
                        protocol: item.Protocol,
                        endpoint: item.Endpoint)),
                AiErrorCategory.InvalidResponse);
        }
    }

    [TestMethod]
    public async Task StreamAsync_RejectsToolAndActionPayloadsForEveryProtocol()
    {
        var cases = new (AiProtocol Protocol, string Endpoint, HttpResponseMessage Response)[]
        {
            (
                AiProtocol.OpenAiChatCompletions,
                Endpoint,
                JsonResponse(
                    """
                    {"choices":[{"message":{"role":"assistant","content":"ok","tool_calls":[{"id":"call-1"}]},"finish_reason":"tool_calls"}]}
                    """)),
            (
                AiProtocol.OpenAiResponses,
                ResponsesEndpoint,
                SseResponse(
                    NamedSse(
                        "response.function_call_arguments.delta",
                        "{\"type\":\"response.function_call_arguments.delta\",\"delta\":\"{}\"}"))),
            (
                AiProtocol.OpenAiResponses,
                ResponsesEndpoint,
                SseResponse(
                    NamedSse(
                        "response.output_item.added",
                        "{\"type\":\"response.output_item.added\",\"item\":{\"type\":\"web_search_call\"}}"))),
            (
                AiProtocol.OpenAiResponses,
                ResponsesEndpoint,
                JsonResponse(
                    """
                    {"status":"completed","error":null,"output":[{"type":"function_call","name":"shell","arguments":"{}"}],"tools":[],"tool_choice":"auto","parallel_tool_calls":true}
                    """)),
            (
                AiProtocol.OpenAiResponses,
                ResponsesEndpoint,
                SseResponse(
                    NamedSse(
                        "response.completed",
                        "{\"type\":\"response.completed\",\"response\":{\"status\":\"completed\",\"error\":null,\"output\":[],\"tools\":[{\"type\":\"web_search\"}]}}"))),
            (
                AiProtocol.OpenAiResponses,
                ResponsesEndpoint,
                SseResponse(
                    NamedSse(
                        "response.completed",
                        "{\"type\":\"response.completed\",\"response\":{\"status\":\"completed\",\"error\":null,\"output\":[],\"action\":{\"type\":\"shell\"}}}"))),
            (
                AiProtocol.AnthropicMessages,
                AnthropicEndpoint,
                SseResponse(
                    NamedSse(
                        "content_block_start",
                        "{\"type\":\"content_block_start\",\"index\":0,\"content_block\":{\"type\":\"tool_use\",\"id\":\"toolu_1\",\"name\":\"shell\",\"input\":{}}}"))),
            (
                AiProtocol.AnthropicMessages,
                AnthropicEndpoint,
                SseResponse(
                    NamedSse(
                        "content_block_delta",
                        "{\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"input_json_delta\",\"partial_json\":\"{}\"}}"))),
            (
                AiProtocol.AnthropicMessages,
                AnthropicEndpoint,
                JsonResponse(
                    """
                    {"type":"message","role":"assistant","content":[{"type":"tool_use","id":"toolu_1","name":"shell","input":{}}],"stop_reason":"tool_use"}
                    """)),
        };

        foreach (var item in cases)
        {
            var bundle = CreateClient((_, _) => Task.FromResult(item.Response));
            using var client = bundle.Client;

            await ExpectAiErrorAsync(
                client.StreamAsync(
                    CreateRequest(
                        protocol: item.Protocol,
                        endpoint: item.Endpoint)),
                AiErrorCategory.InvalidResponse);
        }
    }

    [TestMethod]
    public async Task StreamAsync_RejectsLateToolsAfterEveryProtocolTerminal()
    {
        var chatTool =
            "{\"choices\":[{\"delta\":{\"tool_calls\":[{\"id\":\"call-1\"}]}}]}";
        var responsesTool =
            NamedSse(
                "response.function_call_arguments.delta",
                "{\"type\":\"response.function_call_arguments.delta\",\"delta\":\"{}\"}");
        var anthropicTool =
            NamedSse(
                "content_block_start",
                "{\"type\":\"content_block_start\",\"index\":0,\"content_block\":{\"type\":\"tool_use\"}}");
        var cases = new (AiProtocol Protocol, string Endpoint, string Body)[]
        {
            (
                AiProtocol.OpenAiChatCompletions,
                Endpoint,
                SseBody(ChunkJson("ok")) + SseEvent(chatTool)),
            (
                AiProtocol.OpenAiResponses,
                ResponsesEndpoint,
                ResponsesSse("ok") + responsesTool),
            (
                AiProtocol.AnthropicMessages,
                AnthropicEndpoint,
                AnthropicSse("ok") + anthropicTool),
        };

        foreach (var item in cases)
        {
            var bundle = CreateClient(
                (_, _) => Task.FromResult(SseResponse(item.Body)));
            using var client = bundle.Client;

            await ExpectAiErrorAsync(
                client.StreamAsync(
                    CreateRequest(
                        protocol: item.Protocol,
                        endpoint: item.Endpoint)),
                AiErrorCategory.InvalidResponse);
            Assert.AreEqual(1, bundle.Handler.SendCount);
        }
    }

    [TestMethod]
    public async Task StreamAsync_AcceptsAny2xxAndValidatesItsBody()
    {
        foreach (var status in new[]
                 {
                     HttpStatusCode.OK,
                     HttpStatusCode.Created,
                     HttpStatusCode.Accepted,
                     (HttpStatusCode)299,
                 })
        {
            var bundle = CreateClient(
                (_, _) => Task.FromResult(
                    SseResponse(SseBody(ChunkJson("ok")), status)));
            using var client = bundle.Client;

            var result = await CollectAsync(client.StreamAsync(CreateRequest()));

            CollectionAssert.AreEqual(new[] { "ok" }, result);
        }

        var invalidCases = new (AiProtocol Protocol, string Endpoint, string Body)[]
        {
            (AiProtocol.OpenAiChatCompletions, Endpoint, "{}"),
            (
                AiProtocol.OpenAiResponses,
                ResponsesEndpoint,
                "{\"type\":\"response.completed\",\"response\":{\"status\":\"completed\"}}"),
            (
                AiProtocol.AnthropicMessages,
                AnthropicEndpoint,
                "{\"type\":\"message\"}"),
        };
        foreach (var item in invalidCases)
        {
            var bundle = CreateClient(
                (_, _) => Task.FromResult(
                    JsonResponse(item.Body, HttpStatusCode.Created)));
            using var client = bundle.Client;

            await ExpectAiErrorAsync(
                client.StreamAsync(
                    CreateRequest(
                        protocol: item.Protocol,
                        endpoint: item.Endpoint)),
                AiErrorCategory.InvalidResponse);
        }
    }

    [TestMethod]
    public async Task StreamAsync_BlocksHiddenReasoningThatContainsTheCurrentKey()
    {
        var cases = new (AiProtocol Protocol, string Endpoint, HttpResponseMessage Response)[]
        {
            (
                AiProtocol.OpenAiResponses,
                ResponsesEndpoint,
                SseResponse(
                    NamedSse(
                        "response.reasoning_summary_text.delta",
                        JsonSerializer.Serialize(
                            new
                            {
                                type = "response.reasoning_summary_text.delta",
                                delta = KnownApiKey,
                            })))),
            (
                AiProtocol.AnthropicMessages,
                AnthropicEndpoint,
                SseResponse(
                    AnthropicReasoningSse(
                        string.Empty,
                        reasoning: KnownApiKey))),
        };

        foreach (var item in cases)
        {
            var bundle = CreateClient(
                (_, _) => Task.FromResult(item.Response),
                key: KnownApiKey);
            using var client = bundle.Client;

            var error = await ExpectAiErrorAsync(
                client.StreamAsync(
                    CreateRequest(
                        protocol: item.Protocol,
                        endpoint: item.Endpoint)),
                AiErrorCategory.BlockedByLocalPolicy);

            Assert.IsFalse(error.Message.Contains(KnownApiKey, StringComparison.Ordinal));
        }
    }

    [TestMethod]
    public async Task StreamAsync_RejectsDuplicateFieldsAndInvalidUtf8ForNamedProtocols()
    {
        var duplicateCases = new (AiProtocol Protocol, string Endpoint, string Body)[]
        {
            (
                AiProtocol.OpenAiResponses,
                ResponsesEndpoint,
                NamedSse(
                    "response.output_text.delta",
                    "{\"type\":\"response.output_text.delta\",\"delta\":\"one\",\"delta\":\"two\"}")),
            (
                AiProtocol.AnthropicMessages,
                AnthropicEndpoint,
                NamedSse(
                    "content_block_delta",
                    "{\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"text_delta\",\"text\":\"one\",\"text\":\"two\"}}")),
        };

        foreach (var item in duplicateCases)
        {
            var bundle = CreateClient(
                (_, _) => Task.FromResult(SseResponse(item.Body)));
            using var client = bundle.Client;

            await ExpectAiErrorAsync(
                client.StreamAsync(
                    CreateRequest(
                        protocol: item.Protocol,
                        endpoint: item.Endpoint)),
                AiErrorCategory.InvalidResponse);
        }

        var invalidUtf8 = Concat(
            Encoding.UTF8.GetBytes(
                "event: response.output_text.delta\ndata: {\"type\":\"response.output_text.delta\",\"delta\":\""),
            new byte[] { 0xFF },
            Encoding.UTF8.GetBytes("\"}\n\n"));
        var invalidBundle = CreateClient(
            (_, _) => Task.FromResult(
                SseResponse(invalidUtf8, chunkSize: 1)));
        using var invalidClient = invalidBundle.Client;
        await ExpectAiErrorAsync(
            invalidClient.StreamAsync(
                CreateRequest(
                    protocol: AiProtocol.OpenAiResponses,
                    endpoint: ResponsesEndpoint)),
            AiErrorCategory.InvalidResponse);
    }

    private static (
        OpenAiChatCompletionsClient Client,
        RecordingHttpMessageHandler Handler,
        TestSecretProvider Provider,
        ConversationAliasRegistry Aliases) CreateClient(
            Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send,
            string key = Key)
    {
        var handler = new RecordingHttpMessageHandler(send);
        var provider = TestSecretProvider.ForKey(key);
        var aliases = new ConversationAliasRegistry();
        var client = new OpenAiChatCompletionsClient(
            handler,
            provider,
            new SensitiveTextRedactor(),
            aliases);
        return (client, handler, provider, aliases);
    }

    private static AiRequest CreateRequest(
        string userContent = "hello",
        string? systemPrompt = null,
        string conversationId = "conversation-1",
        string model = "model-1",
        string endpoint = Endpoint,
        string keyReference = KeyReference,
        bool strictPreparedMessages = false,
        AiProtocol protocol = AiProtocol.OpenAiChatCompletions,
        AiImageAttachment? image = null)
    {
        return new AiRequest(
            protocol,
            new Uri(endpoint),
            new SecretReference(keyReference),
            model,
            [new AiMessage(AiRole.User, userContent)],
            conversationId,
            systemPrompt,
            strictPreparedMessages,
            image: image);
    }

    private static async Task<List<string>> CollectAsync(IAsyncEnumerable<string> source)
    {
        var result = new List<string>();
        await foreach (var item in source)
        {
            result.Add(item);
        }

        return result;
    }

    private static async Task<AiServiceException> ExpectAiErrorAsync(
        IAsyncEnumerable<string> source,
        AiErrorCategory category)
    {
        var chunks = 0;
        try
        {
            await foreach (var _ in source)
            {
                chunks++;
            }
        }
        catch (AiServiceException error)
        {
            Assert.AreEqual(category, error.Category);
            Assert.AreEqual(0, chunks);
            Assert.IsNull(error.InnerException);
            return error;
        }

        Assert.Fail($"Expected {category}, but the stream completed with {chunks} chunk(s).");
        throw new InvalidOperationException();
    }

    private static HttpResponseMessage SseResponse(
        string body,
        HttpStatusCode statusCode = HttpStatusCode.OK,
        string? contentType = "text/event-stream",
        int chunkSize = 4096)
    {
        return SseResponse(
            Encoding.UTF8.GetBytes(body),
            statusCode,
            contentType,
            chunkSize);
    }

    private static HttpResponseMessage SseResponse(
        byte[] body,
        HttpStatusCode statusCode = HttpStatusCode.OK,
        string? contentType = "text/event-stream",
        int chunkSize = 4096)
    {
        var content = new ReadTrackingContent(
            () => new ChunkedMemoryStream(body, chunkSize),
            body.Length);
        if (contentType is not null)
        {
            content.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType);
        }

        return new HttpResponseMessage(statusCode)
        {
            Content = content,
        };
    }

    private static HttpResponseMessage JsonResponse(
        string body,
        HttpStatusCode statusCode = HttpStatusCode.OK) =>
        SseResponse(body, statusCode, "application/json");

    private static HttpResponseMessage StreamResponse(Stream stream, long length)
    {
        var content = new ReadTrackingContent(() => stream, length);
        content.Headers.ContentType = MediaTypeHeaderValue.Parse("text/event-stream");
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = content,
        };
    }

    private static string SseBody(params string[] payloads)
    {
        var builder = new StringBuilder();
        foreach (var payload in payloads)
        {
            builder.Append(SseEvent(payload));
        }

        return builder.Append(SseDone()).ToString();
    }

    private static string SseEvent(string payload) => $"data: {payload}\n\n";

    private static string SseDone() => "data: [DONE]\n\n";

    private static string ChunkJson(string content)
    {
        return $"{{\"choices\":[{{\"delta\":{{\"content\":{JsonSerializer.Serialize(content)}}},\"finish_reason\":null}}]}}";
    }

    private static string ReasoningChunkJson(string reasoning)
    {
        return $"{{\"choices\":[{{\"delta\":{{\"role\":null,\"content\":null,\"reasoning_content\":{JsonSerializer.Serialize(reasoning)}}},\"finish_reason\":null}}]}}";
    }

    private static string NamedSse(string eventName, string data) =>
        $"event: {eventName}\ndata: {data}\n\n";

    private static string ResponsesCompletedEvent() =>
        NamedSse(
            "response.completed",
            "{\"type\":\"response.completed\",\"response\":{\"object\":\"response\",\"status\":\"completed\",\"error\":null,\"output\":[],\"tools\":[],\"tool_choice\":\"auto\",\"parallel_tool_calls\":true}}");

    private static string ResponsesSse(string text) =>
        NamedSse(
            "response.output_text.delta",
            $"{{\"type\":\"response.output_text.delta\",\"delta\":{JsonSerializer.Serialize(text)}}}") +
        ResponsesCompletedEvent();

    private static string ResponsesRefusalSse(string refusal) =>
        NamedSse(
            "response.refusal.delta",
            $"{{\"type\":\"response.refusal.delta\",\"delta\":{JsonSerializer.Serialize(refusal)}}}") +
        ResponsesCompletedEvent();

    private static string ResponsesReasoningEvent(string reasoning) =>
        NamedSse(
            "response.reasoning_summary_text.delta",
            $"{{\"type\":\"response.reasoning_summary_text.delta\",\"delta\":{JsonSerializer.Serialize(reasoning)}}}");

    private static string ResponsesReasoningSse(string text) =>
        ResponsesReasoningEvent("hidden") +
        ResponsesSse(text);

    private static string ResponsesReasoningOnlySse() =>
        ResponsesReasoningEvent("hidden") +
        ResponsesCompletedEvent();

    private static string AnthropicSse(
        string text,
        string stopReason = "end_turn")
    {
        return
            "event: message_start\n" +
            "data: {\"type\":\"message_start\",\"message\":{\"type\":\"message\",\"role\":\"assistant\",\"content\":[]}}\n\n" +
            "event: content_block_start\n" +
            "data: {\"type\":\"content_block_start\",\"index\":0,\"content_block\":{\"type\":\"text\",\"text\":\"\"}}\n\n" +
            "event: content_block_delta\n" +
            $"data: {{\"type\":\"content_block_delta\",\"index\":0,\"delta\":{{\"type\":\"text_delta\",\"text\":{JsonSerializer.Serialize(text)}}}}}\n\n" +
            "event: content_block_stop\n" +
            "data: {\"type\":\"content_block_stop\",\"index\":0}\n\n" +
            "event: message_delta\n" +
            $"data: {{\"type\":\"message_delta\",\"delta\":{{\"stop_reason\":{JsonSerializer.Serialize(stopReason)},\"stop_sequence\":null}}}}\n\n" +
            "event: message_stop\n" +
            "data: {\"type\":\"message_stop\"}\n\n";
    }

    private static string AnthropicReasoningSse(
        string text,
        string reasoning = "hidden")
    {
        return
            "event: message_start\n" +
            "data: {\"type\":\"message_start\",\"message\":{\"type\":\"message\",\"role\":\"assistant\",\"content\":[]}}\n\n" +
            "event: content_block_start\n" +
            "data: {\"type\":\"content_block_start\",\"index\":0,\"content_block\":{\"type\":\"thinking\",\"thinking\":\"\"}}\n\n" +
            "event: content_block_delta\n" +
            $"data: {{\"type\":\"content_block_delta\",\"index\":0,\"delta\":{{\"type\":\"thinking_delta\",\"thinking\":{JsonSerializer.Serialize(reasoning)}}}}}\n\n" +
            "event: content_block_delta\n" +
            "data: {\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"signature_delta\",\"signature\":\"synthetic-signature\"}}\n\n" +
            "event: content_block_stop\n" +
            "data: {\"type\":\"content_block_stop\",\"index\":0}\n\n" +
            "event: content_block_start\n" +
            "data: {\"type\":\"content_block_start\",\"index\":1,\"content_block\":{\"type\":\"text\",\"text\":\"\"}}\n\n" +
            "event: content_block_delta\n" +
            $"data: {{\"type\":\"content_block_delta\",\"index\":1,\"delta\":{{\"type\":\"text_delta\",\"text\":{JsonSerializer.Serialize(text)}}}}}\n\n" +
            "event: content_block_stop\n" +
            "data: {\"type\":\"content_block_stop\",\"index\":1}\n\n" +
            "event: message_delta\n" +
            "data: {\"type\":\"message_delta\",\"delta\":{\"stop_reason\":\"end_turn\",\"stop_sequence\":null}}\n\n" +
            "event: message_stop\n" +
            "data: {\"type\":\"message_stop\"}\n\n";
    }

    private static string AnthropicReasoningOnlySse()
    {
        return
            "event: message_start\n" +
            "data: {\"type\":\"message_start\",\"message\":{\"type\":\"message\",\"role\":\"assistant\",\"content\":[]}}\n\n" +
            "event: content_block_start\n" +
            "data: {\"type\":\"content_block_start\",\"index\":0,\"content_block\":{\"type\":\"thinking\",\"thinking\":\"\"}}\n\n" +
            "event: content_block_delta\n" +
            "data: {\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"thinking_delta\",\"thinking\":\"hidden\"}}\n\n" +
            "event: content_block_stop\n" +
            "data: {\"type\":\"content_block_stop\",\"index\":0}\n\n" +
            "event: message_delta\n" +
            "data: {\"type\":\"message_delta\",\"delta\":{\"stop_reason\":\"end_turn\",\"stop_sequence\":null}}\n\n" +
            "event: message_stop\n" +
            "data: {\"type\":\"message_stop\"}\n\n";
    }

    private static string ChatRefusalSse(string refusal)
    {
        return SseBody(
            $"{{\"choices\":[{{\"delta\":{{\"refusal\":{JsonSerializer.Serialize(refusal)}}},\"finish_reason\":null}}]}}",
            "{\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}]}");
    }

    private static string ChatJson(
        string? content,
        string? refusal = null,
        string? reasoning = null)
    {
        var reasoningProperty = reasoning is null
            ? string.Empty
            : $",\"reasoning_content\":{JsonSerializer.Serialize(reasoning)}";
        return
            "{\"object\":\"chat.completion\",\"choices\":[{\"index\":0," +
            "\"message\":{\"role\":\"assistant\"," +
            $"\"content\":{JsonStringOrNull(content)}," +
            $"\"refusal\":{JsonStringOrNull(refusal)}{reasoningProperty}}}," +
            "\"finish_reason\":\"stop\"}]}";
    }

    private static string ResponsesJson(
        string? text,
        string? refusal = null,
        bool includeReasoning = false)
    {
        var parts = new List<string>();
        if (text is not null)
        {
            parts.Add(
                $"{{\"type\":\"output_text\",\"text\":{JsonSerializer.Serialize(text)}}}");
        }

        if (refusal is not null)
        {
            parts.Add(
                $"{{\"type\":\"refusal\",\"refusal\":{JsonSerializer.Serialize(refusal)}}}");
        }

        var output = new List<string>();
        if (includeReasoning)
        {
            output.Add("{\"type\":\"reasoning\",\"summary\":[]}");
        }

        if (parts.Count > 0)
        {
            output.Add(
                "{\"type\":\"message\",\"role\":\"assistant\",\"content\":[" +
                string.Join(",", parts) +
                "]}");
        }

        return
            "{\"object\":\"response\",\"status\":\"completed\",\"error\":null," +
            $"\"output\":[{string.Join(",", output)}]," +
            "\"tools\":[],\"tool_choice\":\"auto\"," +
            "\"parallel_tool_calls\":true}";
    }

    private static string ResponsesReasoningOnlyJson() =>
        ResponsesJson(null, includeReasoning: true);

    private static string AnthropicJson(
        string? text,
        string stopReason = "end_turn",
        bool includeThinking = false)
    {
        var blocks = new List<string>();
        if (includeThinking)
        {
            blocks.Add(
                "{\"type\":\"thinking\",\"thinking\":\"hidden\",\"signature\":\"synthetic-signature\"}");
        }

        if (text is not null)
        {
            blocks.Add(
                $"{{\"type\":\"text\",\"text\":{JsonSerializer.Serialize(text)}}}");
        }

        return
            "{\"type\":\"message\",\"role\":\"assistant\"," +
            $"\"content\":[{string.Join(",", blocks)}]," +
            $"\"stop_reason\":{JsonSerializer.Serialize(stopReason)}}}";
    }

    private static string JsonStringOrNull(string? value) =>
        value is null ? "null" : JsonSerializer.Serialize(value);

    private static string? GetHeaderValue(
        CapturedHttpRequest request,
        string headerName)
    {
        var prefix = headerName + ":";
        foreach (var header in request.HeaderValues)
        {
            if (header.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return header[prefix.Length..].Trim();
            }
        }

        return null;
    }

    private static string CreateLineBody(int lineBytes)
    {
        var prefix = $"data: {ChunkJson("ok")}";
        Assert.IsTrue(lineBytes >= prefix.Length);
        var line = prefix + new string(' ', lineBytes - prefix.Length);
        return line + "\n\n" + SseDone();
    }

    private static string CreateEventBody(int eventBytes)
    {
        const int lineCount = 4;
        const int fullLineBytes = OpenAiChatCompletionsClient.MaximumLineBytes - 1;
        var contentBytes = eventBytes - lineCount;
        Assert.IsTrue(contentBytes >= fullLineBytes * 3);

        var lineLengths = new[]
        {
            fullLineBytes,
            fullLineBytes,
            fullLineBytes,
            contentBytes - (fullLineBytes * 3),
        };
        Assert.IsTrue(
            lineLengths[^1] <= OpenAiChatCompletionsClient.MaximumLineBytes);

        var firstPrefix = $"data: {ChunkJson("ok")}";
        var builder = new StringBuilder(eventBytes + 32);
        for (var index = 0; index < lineLengths.Length; index++)
        {
            var prefix = index == 0 ? firstPrefix : "data:";
            var line = prefix + new string(' ', lineLengths[index] - prefix.Length);
            builder.Append(line).Append('\n');
        }

        builder.Append('\n').Append(SseDone());
        return builder.ToString();
    }

    private static string CreateResponseBody(int totalBytes)
    {
        var tail = SseBody(ChunkJson("ok"));
        var prefixBytes = totalBytes - Encoding.UTF8.GetByteCount(tail);
        Assert.IsTrue(prefixBytes >= 3);

        var remaining = prefixBytes;
        var lineLengths = new List<int>();
        while (remaining >= 65536)
        {
            lineLengths.Add(65534);
            remaining -= 65536;
        }

        if (remaining >= 3)
        {
            lineLengths.Add(remaining - 2);
        }
        else if (remaining > 0)
        {
            lineLengths[^1] += remaining;
        }

        var builder = new StringBuilder(totalBytes);
        foreach (var lineLength in lineLengths)
        {
            builder
                .Append(':')
                .Append('c', lineLength - 1)
                .Append('\n')
                .Append('\n');
        }

        builder.Append(tail);
        var body = builder.ToString();
        Assert.AreEqual(totalBytes, Encoding.UTF8.GetByteCount(body));
        return body;
    }

    private static byte[] Concat(params byte[][] parts)
    {
        var result = new byte[parts.Sum(static part => part.Length)];
        var offset = 0;
        foreach (var part in parts)
        {
            part.CopyTo(result, offset);
            offset += part.Length;
        }

        return result;
    }

    private static void AssertNoKeyOutsideAuthorization(
        CapturedHttpRequest request,
        string key)
    {
        AssertNoKeyOutsideExpectedAuthHeader(
            request,
            key,
            "Authorization");
    }

    private static void AssertNoKeyOutsideExpectedAuthHeader(
        CapturedHttpRequest request,
        string key,
        string expectedHeader)
    {
        Assert.IsFalse(request.RequestUri.Contains(key, StringComparison.Ordinal));
        Assert.IsFalse(
            Encoding.UTF8.GetString(request.Body).Contains(key, StringComparison.Ordinal));
        foreach (var header in request.HeaderValues)
        {
            if (!header.StartsWith(
                    expectedHeader + ":",
                    StringComparison.OrdinalIgnoreCase))
            {
                Assert.IsFalse(header.Contains(key, StringComparison.Ordinal));
            }
        }
    }
}
