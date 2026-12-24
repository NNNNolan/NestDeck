using System.Net;
using System.Text;
using NestDeck.Core.AI;
using NestDeck.Core.Security;
using NestDeck.Security;

namespace NestDeck.AI.Tests;

[TestClass]
public sealed class LoopbackAiAuthenticationTests
{
    private const string LoopbackEndpoint =
        "http://127.0.0.1:11434/v1/chat/completions";

    [TestMethod]
    public void AiRequest_AllowsMissingKeyForEveryAllowedEndpoint()
    {
        var loopbackRequest = CreateRequest(null, LoopbackEndpoint);
        var remoteRequest = CreateRequest(
            null,
            "https://ai.example.test/v1/chat/completions");

        Assert.IsNull(loopbackRequest.ApiKey);
        Assert.IsNull(remoteRequest.ApiKey);
        Assert.ThrowsExactly<ArgumentException>(
            () => CreateRequest(
                null,
                "http://ai.example.test/v1/chat/completions"));
    }

    [TestMethod]
    [DataRow(AiProtocol.OpenAiChatCompletions)]
    [DataRow(AiProtocol.OpenAiResponses)]
    [DataRow(AiProtocol.AnthropicMessages)]
    public async Task StreamAsync_LoopbackWithoutKey_SendsNoAuthenticationForEveryProtocol(
        AiProtocol protocol)
    {
        var endpoint = EndpointFor(protocol, loopback: true);
        var handler = new RecordingHttpMessageHandler(
            (_, _) => Task.FromResult(SseResponse(protocol)));
        var provider = TestSecretProvider.ForKey("unused-key");
        using var client = new OpenAiChatCompletionsClient(
            handler,
            provider,
            new SensitiveTextRedactor(),
            new ConversationAliasRegistry());

        var result = new List<string>();
        await foreach (var chunk in client.StreamAsync(
                           CreateRequest(null, endpoint, protocol)))
        {
            result.Add(chunk);
        }

        CollectionAssert.AreEqual(new[] { "local answer" }, result);
        Assert.AreEqual(1, handler.SendCount);
        Assert.AreEqual(0, provider.ResolveCount);
        Assert.IsNull(handler.LastRequest.AuthorizationScheme);
        Assert.IsNull(handler.LastRequest.AuthorizationParameter);
        Assert.IsFalse(
            handler.LastRequest.HeaderValues.Any(
                static value => value.StartsWith(
                    "x-api-key:",
                    StringComparison.OrdinalIgnoreCase)));
        if (protocol == AiProtocol.AnthropicMessages)
        {
            Assert.IsTrue(
                handler.LastRequest.HeaderValues.Any(
                    static value => value.StartsWith(
                        $"anthropic-version: {AiModelCatalogClient.AnthropicVersion}",
                        StringComparison.OrdinalIgnoreCase)));
        }
    }

    [TestMethod]
    [DataRow(AiProtocol.OpenAiChatCompletions)]
    [DataRow(AiProtocol.OpenAiResponses)]
    [DataRow(AiProtocol.AnthropicMessages)]
    public async Task StreamAsync_RemoteWithoutKey_SendsNoAuthenticationForEveryProtocol(
        AiProtocol protocol)
    {
        var endpoint = EndpointFor(protocol, loopback: false);
        var handler = new RecordingHttpMessageHandler(
            (_, _) => Task.FromResult(SseResponse(protocol)));
        var provider = TestSecretProvider.ForKey("unused-key");
        using var client = new OpenAiChatCompletionsClient(
            handler,
            provider,
            new SensitiveTextRedactor(),
            new ConversationAliasRegistry());

        var result = new List<string>();
        await foreach (var chunk in client.StreamAsync(
                           CreateRequest(null, endpoint, protocol)))
        {
            result.Add(chunk);
        }

        CollectionAssert.AreEqual(new[] { "local answer" }, result);
        Assert.AreEqual(1, handler.SendCount);
        Assert.AreEqual(0, provider.ResolveCount);
        Assert.IsNull(handler.LastRequest.AuthorizationScheme);
        Assert.IsNull(handler.LastRequest.AuthorizationParameter);
        Assert.IsFalse(
            handler.LastRequest.HeaderValues.Any(
                static value => value.StartsWith(
                    "x-api-key:",
                    StringComparison.OrdinalIgnoreCase)));
        if (protocol == AiProtocol.AnthropicMessages)
        {
            Assert.IsTrue(
                handler.LastRequest.HeaderValues.Any(
                    static value => value.StartsWith(
                        $"anthropic-version: {AiModelCatalogClient.AnthropicVersion}",
                        StringComparison.OrdinalIgnoreCase)));
        }
    }

    private static AiRequest CreateRequest(
        SecretReference? apiKey,
        string endpoint,
        AiProtocol protocol = AiProtocol.OpenAiChatCompletions) =>
        new(
            protocol,
            new Uri(endpoint),
            apiKey,
            "model-one",
            [new AiMessage(AiRole.User, "hello")],
            "conversation-one");

    private static string EndpointFor(
        AiProtocol protocol,
        bool loopback) =>
        protocol switch
        {
            AiProtocol.OpenAiChatCompletions =>
                (loopback
                    ? "http://127.0.0.1:11434"
                    : "https://ai.example.test") +
                "/v1/chat/completions",
            AiProtocol.OpenAiResponses =>
                (loopback
                    ? "http://127.0.0.1:11434"
                    : "https://ai.example.test") +
                "/v1/responses",
            AiProtocol.AnthropicMessages =>
                (loopback
                    ? "http://127.0.0.1:11434"
                    : "https://ai.example.test") +
                "/v1/messages",
            _ => throw new InvalidOperationException(),
        };

    private static HttpResponseMessage SseResponse(AiProtocol protocol)
    {
        var body = protocol switch
        {
            AiProtocol.OpenAiChatCompletions =>
                """
                data: {"choices":[{"delta":{"content":"local answer"},"finish_reason":null}]}

                data: {"choices":[{"delta":{},"finish_reason":"stop"}]}

                data: [DONE]


                """,
            AiProtocol.OpenAiResponses =>
                """
                event: response.output_text.delta
                data: {"type":"response.output_text.delta","delta":"local answer"}

                event: response.completed
                data: {"type":"response.completed","response":{"object":"response","status":"completed","error":null,"output":[],"tools":[],"tool_choice":"auto","parallel_tool_calls":true}}


                """,
            AiProtocol.AnthropicMessages =>
                """
                event: message_start
                data: {"type":"message_start","message":{"type":"message","role":"assistant","content":[]}}

                event: content_block_start
                data: {"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}

                event: content_block_delta
                data: {"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"local answer"}}

                event: content_block_stop
                data: {"type":"content_block_stop","index":0}

                event: message_delta
                data: {"type":"message_delta","delta":{"stop_reason":"end_turn","stop_sequence":null}}

                event: message_stop
                data: {"type":"message_stop"}


                """,
            _ => throw new InvalidOperationException(),
        };
        var content = new StringContent(
            body,
            Encoding.UTF8,
            "text/event-stream");
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = content,
        };
    }
}
