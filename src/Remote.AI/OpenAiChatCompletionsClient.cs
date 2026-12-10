using System.Buffers;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Remote.Core.AI;
using Remote.Core.Security;
using Remote.Security;

namespace Remote.AI;

public sealed partial class OpenAiChatCompletionsClient :
    IAiChatStreamer, IAiChatPreviewStreamer, IAiSshActionChatClient, IDisposable
{
    public const int MaximumRequestBytes = 1024 * 1024;
    public const int MaximumResponseBytes = 8 * 1024 * 1024;
    public const int MaximumLineBytes = 64 * 1024;
    public const int MaximumEventBytes = 256 * 1024;
    public const int MaximumJsonDepth = 64;
    public const int MaximumMessageCount = 128;
    public const int MaximumModelCharacters = 256;
    public const int MaximumEndpointCharacters = 8 * 1024;
    public const int MaximumApiKeyBytes = 4 * 1024;
    public const int AnthropicMaximumOutputTokens = 4096;
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromMinutes(2);

    private const int ResponseReadBufferBytes = 16 * 1024;
    private const int MaximumJsonWriterBytes = MaximumRequestBytes * 6 + 64;

    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly JsonDocumentOptions JsonOptions = new()
    {
        AllowTrailingCommas = false,
        CommentHandling = JsonCommentHandling.Disallow,
        MaxDepth = MaximumJsonDepth,
    };

    private readonly HttpClient _httpClient;
    private readonly ISecretProvider _secretProvider;
    private readonly SensitiveTextRedactor _redactor;
    private readonly IConversationAliasRegistry _aliasRegistry;
    private readonly TimeSpan _requestTimeout;
    private readonly object _gate = new();
    private CancellationTokenSource? _lifetime = new();
    private bool _disposed;

    public OpenAiChatCompletionsClient(
        ISecretProvider secretProvider,
        SensitiveTextRedactor redactor,
        IConversationAliasRegistry aliasRegistry)
        : this(
            CreateProductionHttpClient(),
            secretProvider,
            redactor,
            aliasRegistry,
            RequestTimeout)
    {
    }

    public OpenAiChatCompletionsClient(
        HttpMessageHandler handler,
        ISecretProvider secretProvider,
        SensitiveTextRedactor redactor,
        IConversationAliasRegistry aliasRegistry)
        : this(handler, secretProvider, redactor, aliasRegistry, RequestTimeout)
    {
    }

    internal OpenAiChatCompletionsClient(
        HttpMessageHandler handler,
        ISecretProvider secretProvider,
        SensitiveTextRedactor redactor,
        IConversationAliasRegistry aliasRegistry,
        TimeSpan requestTimeout)
        : this(
            new HttpClient(
                handler ?? throw new ArgumentNullException(nameof(handler)),
                disposeHandler: true),
            secretProvider,
            redactor,
            aliasRegistry,
            requestTimeout)
    {
    }

    private OpenAiChatCompletionsClient(
        HttpClient httpClient,
        ISecretProvider secretProvider,
        SensitiveTextRedactor redactor,
        IConversationAliasRegistry aliasRegistry,
        TimeSpan requestTimeout)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _secretProvider = secretProvider ?? throw new ArgumentNullException(nameof(secretProvider));
        _redactor = redactor ?? throw new ArgumentNullException(nameof(redactor));
        _aliasRegistry = aliasRegistry ?? throw new ArgumentNullException(nameof(aliasRegistry));
        if (requestTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(requestTimeout));
        }

        _requestTimeout = requestTimeout;
        _httpClient.Timeout = Timeout.InfiniteTimeSpan;
    }

    public async IAsyncEnumerable<string> StreamAsync(
        AiRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        yield return await CompleteTextAsync(request, null, cancellationToken)
            .ConfigureAwait(false);
    }

    public Task<string> CompleteWithPreviewAsync(
        AiRequest request,
        Action<string> publishPreview,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(publishPreview);
        return CompleteTextAsync(request, publishPreview, cancellationToken);
    }

    private async Task<string> CompleteTextAsync(
        AiRequest request,
        Action<string>? publishPreview,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        RequestCancellation requestCancellation;
        try
        {
            requestCancellation = CreateRequestCancellation(cancellationToken);
        }
        catch (ObjectDisposedException)
        {
            throw new ObjectDisposedException(nameof(OpenAiChatCompletionsClient));
        }

        string content;
        CancellationToken token;
        using (requestCancellation.Source)
        {
            token = requestCancellation.Source.Token;
            try
            {
                content = (await CompleteAsync(request, [], token, publishPreview)
                    .ConfigureAwait(false)).Text;
            }
            catch (AiServiceException)
            {
                throw;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                if (requestCancellation.CallerToken.IsCancellationRequested ||
                    requestCancellation.LifetimeToken.IsCancellationRequested)
                {
                    throw Cancelled(token);
                }

                throw Error(AiErrorCategory.Network);
            }
            catch (OperationCanceledException)
            {
                throw Error(AiErrorCategory.Network);
            }
            catch (Exception)
            {
                throw Error(AiErrorCategory.Network);
            }
        }

        if (token.IsCancellationRequested)
        {
            if (requestCancellation.CallerToken.IsCancellationRequested ||
                requestCancellation.LifetimeToken.IsCancellationRequested)
            {
                throw Cancelled(token);
            }

            throw Error(AiErrorCategory.Network);
        }

        return content;
    }

    public void Dispose()
    {
        CancellationTokenSource? lifetime;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            lifetime = _lifetime;
            _lifetime = null;
        }

        try
        {
            lifetime?.Cancel();
        }
        finally
        {
            lifetime?.Dispose();
            _httpClient.Dispose();
        }
    }

    private async Task<AiSshChatTurn> CompleteAsync(
        AiRequest request,
        IReadOnlyList<AiSshActionTool> tools,
        CancellationToken token,
        Action<string>? publishPreview = null)
    {
        token.ThrowIfCancellationRequested();
        ValidateRawRequest(request, token);

        string? systemPrompt;
        OutboundMessage[] messages;
        byte[] requestJson;
        try
        {
            var prompt = CombineSystemPrompt(
                request.SystemPrompt,
                request.Options.Rules);
            systemPrompt = prompt is null
                ? null
                : PrepareOutboundText(
                    request.ConversationId,
                    prompt,
                    strictPrepared: false);
            messages = new OutboundMessage[request.Messages.Count];
            for (var index = 0; index < request.Messages.Count; index++)
            {
                var message = request.Messages[index];
                messages[index] = new OutboundMessage(
                    message.Role,
                    PrepareOutboundText(
                        request.ConversationId,
                        message.Content,
                        request.StrictPreparedMessages));
                token.ThrowIfCancellationRequested();
            }

            requestJson = BuildRequestBody(request, systemPrompt, messages, tools);
        }
        catch (AiServiceException)
        {
            throw;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw Cancelled(token);
        }
        catch (Exception)
        {
            throw Error(AiErrorCategory.BlockedByLocalPolicy);
        }

        token.ThrowIfCancellationRequested();
        var resolvedKey = await ResolveKeyAsync(request.ApiKey, token).ConfigureAwait(false);
        var key = resolvedKey.Value;
        var keyBytes = resolvedKey.Bytes;
        try
        {
            if (key is not null && keyBytes is not null)
            {
                try
                {
                    EnsureKeyNotInRawRequest(request, key);
                    EnsureKeyNotInJson(requestJson, key, keyBytes);
                }
                catch (AiServiceException)
                {
                    throw;
                }
                catch (Exception)
                {
                    throw Error(AiErrorCategory.BlockedByLocalPolicy);
                }
            }

            using (var httpRequest = CreateHttpRequest(
                       request.Protocol,
                       request.Endpoint,
                       requestJson,
                       key,
                       acceptEventStream: tools.Count == 0))
            {
                try
                {
                    EnsureKeyOnlyInExpectedAuthHeader(
                        request.Protocol,
                        httpRequest,
                        key);
                }
                catch (AiServiceException)
                {
                    throw;
                }
                catch (Exception)
                {
                    throw Error(AiErrorCategory.BlockedByLocalPolicy);
                }

                using var response = await SendAsync(httpRequest, token).ConfigureAwait(false);
                if (tools.Count != 0 &&
                    response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity &&
                    await HasUnsupportedToolsErrorAsync(response.Content, token).ConfigureAwait(false))
                {
                    throw Error(AiErrorCategory.ToolsUnsupported);
                }

                EnsureSuccessStatus(response.StatusCode);
                var responseContent = response.Content
                    ?? throw Error(AiErrorCategory.InvalidResponse);
                var responseBodyKind = ReadResponseBodyKind(responseContent);

                return await ReadResponseAsync(
                        request,
                        responseContent,
                        responseBodyKind,
                        tools,
                        key,
                        keyBytes,
                        token,
                        publishPreview)
                    .ConfigureAwait(false);
            }
        }
        finally
        {
            if (keyBytes is not null)
            {
                CryptographicOperations.ZeroMemory(keyBytes);
            }
        }
    }

    private RequestCancellation CreateRequestCancellation(CancellationToken callerToken)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(
                _disposed || _lifetime is null,
                this);

            var lifetimeToken = _lifetime.Token;
            var source = CancellationTokenSource.CreateLinkedTokenSource(
                callerToken,
                lifetimeToken);
            source.CancelAfter(_requestTimeout);
            return new RequestCancellation(source, callerToken, lifetimeToken);
        }
    }

    private void ValidateRawRequest(AiRequest request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!Enum.IsDefined(request.Protocol))
        {
            throw Error(AiErrorCategory.UnsupportedProtocol);
        }

        var endpoint = request.Endpoint;
        if (!endpoint.IsAbsoluteUri ||
            endpoint.Scheme is not ("https" or "http") ||
            string.IsNullOrEmpty(endpoint.Host) ||
            endpoint.UserInfo.Length != 0 ||
            endpoint.Fragment.Length != 0 ||
            endpoint.OriginalString.Contains('#'))
        {
            throw Error(AiErrorCategory.BlockedByLocalPolicy);
        }

        if (endpoint.Scheme == Uri.UriSchemeHttp && !endpoint.IsLoopback)
        {
            throw Error(AiErrorCategory.BlockedByLocalPolicy);
        }

        if (endpoint.OriginalString.Length > MaximumEndpointCharacters ||
            endpoint.AbsoluteUri.Length > MaximumEndpointCharacters ||
            endpoint.OriginalString.Any(char.IsControl))
        {
            throw Error(AiErrorCategory.BlockedByLocalPolicy);
        }

        if (request.ApiKey is { } key && string.IsNullOrWhiteSpace(key.Value) ||
            string.IsNullOrWhiteSpace(request.Model) ||
            request.Model.Length > MaximumModelCharacters ||
            request.Model.Any(char.IsControl))
        {
            throw Error(AiErrorCategory.BlockedByLocalPolicy);
        }

        try
        {
            _ = _aliasRegistry.GetAssignments(request.ConversationId);
        }
        catch (Exception)
        {
            throw Error(AiErrorCategory.BlockedByLocalPolicy);
        }

        if (request.Messages.Count is 0 or > MaximumMessageCount)
        {
            throw Error(AiErrorCategory.BlockedByLocalPolicy);
        }

        long requestBytes = Encoding.UTF8.GetByteCount(request.Model);
        if (request.SystemPrompt is not null)
        {
            requestBytes += Encoding.UTF8.GetByteCount(request.SystemPrompt);
        }

        for (var index = 0; index < request.Messages.Count; index++)
        {
            var message = request.Messages[index];
            if (!Enum.IsDefined(message.Role) ||
                string.IsNullOrWhiteSpace(message.Content))
            {
                throw Error(AiErrorCategory.BlockedByLocalPolicy);
            }

            requestBytes += Encoding.UTF8.GetByteCount(message.Content);
            if (requestBytes > MaximumRequestBytes)
            {
                throw Error(AiErrorCategory.BlockedByLocalPolicy);
            }

            token.ThrowIfCancellationRequested();
        }
    }

    private async ValueTask<ResolvedKey> ResolveKeyAsync(
        SecretReference? reference,
        CancellationToken cancellationToken)
    {
        if (reference is null)
        {
            return new ResolvedKey(null, null);
        }

        SecretMaterial? material = null;
        byte[]? bytes = null;
        var transferred = false;
        try
        {
            try
            {
                material = await _secretProvider
                    .ResolveAsync(reference.Value, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw Cancelled(cancellationToken);
            }
            catch (Exception)
            {
                throw Error(AiErrorCategory.Authentication);
            }

            if (material is null)
            {
                throw Error(AiErrorCategory.Authentication);
            }

            try
            {
                bytes = material.CopyBytes();
            }
            catch (Exception)
            {
                throw Error(AiErrorCategory.Authentication);
            }

            if (bytes.Length == 0 || bytes.Length > MaximumApiKeyBytes)
            {
                throw Error(AiErrorCategory.Authentication);
            }

            string key;
            try
            {
                key = StrictUtf8.GetString(bytes);
            }
            catch (DecoderFallbackException)
            {
                throw Error(AiErrorCategory.Authentication);
            }

            if (!IsBearerToken(key))
            {
                throw Error(AiErrorCategory.Authentication);
            }

            cancellationToken.ThrowIfCancellationRequested();
            transferred = true;
            return new ResolvedKey(key, bytes);
        }
        finally
        {
            if (!transferred && bytes is not null)
            {
                CryptographicOperations.ZeroMemory(bytes);
            }

            material?.Dispose();
        }
    }

    private string PrepareOutboundText(
        string conversationId,
        string text,
        bool strictPrepared)
    {
        try
        {
            var redacted = _redactor.Redact(text);
            if (!redacted.CanSend)
            {
                throw Error(AiErrorCategory.BlockedByLocalPolicy);
            }

            if (strictPrepared &&
                !string.Equals(redacted.Text, text, StringComparison.Ordinal))
            {
                throw Error(AiErrorCategory.BlockedByLocalPolicy);
            }

            var aliased = _aliasRegistry.ApplyAliases(conversationId, redacted.Text);
            if (strictPrepared &&
                !string.Equals(aliased, text, StringComparison.Ordinal))
            {
                throw Error(AiErrorCategory.BlockedByLocalPolicy);
            }

            var validated = _redactor.Validate(aliased);
            if (!validated.CanSend)
            {
                throw Error(AiErrorCategory.BlockedByLocalPolicy);
            }

            return aliased;
        }
        catch (AiServiceException)
        {
            throw;
        }
        catch (Exception)
        {
            throw Error(AiErrorCategory.BlockedByLocalPolicy);
        }
    }

    private static byte[] BuildRequestBody(
        AiRequest request,
        string? systemPrompt,
        IReadOnlyList<OutboundMessage> messages,
        IReadOnlyList<AiSshActionTool> tools)
    {
        var imageBytes = request.Image is { } image
            ? System.Buffers.Text.Base64.GetMaxEncodedToUtf8Length(image.Bytes.Length)
            : 0;
        var capacity = MaximumJsonWriterBytes + imageBytes;
        var buffer = ArrayPool<byte>.Shared.Rent(capacity);
        try
        {
            var sink = new BoundedBufferWriter(buffer, capacity, MaximumRequestBytes + imageBytes);
            try
            {
                using var writer = new Utf8JsonWriter(sink);
                writer.WriteStartObject();
                writer.WriteString("model", request.Model);
                var maximumOutputTokens =
                    request.Options.Profile.MaxOutputTokens;
                switch (request.Protocol)
                {
                    case AiProtocol.OpenAiChatCompletions:
                        writer.WriteNumber(
                            "max_tokens",
                            maximumOutputTokens);
                        WriteReasoningEffort(writer, request);
                        WriteMessagesArray(writer, request, systemPrompt, messages);
                        break;
                    case AiProtocol.OpenAiResponses:
                        writer.WriteNumber(
                            "max_output_tokens",
                            maximumOutputTokens);
                        WriteResponsesReasoning(writer, request);
                        if (systemPrompt is not null)
                        {
                            writer.WriteString("instructions", systemPrompt);
                        }

                        WriteMessagesArray(writer, request, null, messages);
                        break;
                    case AiProtocol.AnthropicMessages:
                        writer.WriteNumber(
                            "max_tokens",
                            maximumOutputTokens);
                        if (systemPrompt is not null)
                        {
                            writer.WriteString("system", systemPrompt);
                        }

                        WriteMessagesArray(writer, request, null, messages);
                        break;
                    default:
                        throw Error(AiErrorCategory.UnsupportedProtocol);
                }

                writer.WriteBoolean("stream", tools.Count == 0);
                if (tools.Count != 0)
                {
                    WriteSshActionTools(writer, request.Protocol, tools);
                }

                writer.WriteEndObject();
                writer.Flush();
            }
            catch (AiServiceException)
            {
                throw;
            }
            catch (Exception)
            {
                throw Error(AiErrorCategory.BlockedByLocalPolicy);
            }

            return sink.WrittenSpan.ToArray();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(buffer);
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static string? CombineSystemPrompt(
        string? systemPrompt,
        string? rules)
    {
        if (string.IsNullOrWhiteSpace(rules))
        {
            return systemPrompt;
        }

        const string heading = "Additional rules from local settings:";
        return string.IsNullOrWhiteSpace(systemPrompt)
            ? heading + "\n" + rules
            : systemPrompt + "\n\n" + heading + "\n" + rules;
    }

    private static void WriteReasoningEffort(
        Utf8JsonWriter writer,
        AiRequest request)
    {
        var effort = request.Options.Profile.ReasoningEffort;
        if (effort is AiReasoningEffort.Low or
            AiReasoningEffort.Medium or
            AiReasoningEffort.High)
        {
            writer.WriteString(
                "reasoning_effort",
                effort.ToString().ToLowerInvariant());
        }
    }

    private static void WriteResponsesReasoning(
        Utf8JsonWriter writer,
        AiRequest request)
    {
        var effort = request.Options.Profile.ReasoningEffort;
        if (effort == AiReasoningEffort.ModelDefault)
        {
            return;
        }

        writer.WriteStartObject("reasoning");
        writer.WriteString(
            "effort",
            effort == AiReasoningEffort.Off
                ? "none"
                : effort.ToString().ToLowerInvariant());
        writer.WriteEndObject();
    }

    private static void WriteMessagesArray(
        Utf8JsonWriter writer,
        AiRequest request,
        string? systemPrompt,
        IReadOnlyList<OutboundMessage> messages)
    {
        writer.WriteStartArray(request.Protocol == AiProtocol.OpenAiResponses ? "input" : "messages");
        if (systemPrompt is not null)
        {
            WriteMessage(writer, "system", systemPrompt);
        }

        for (var index = 0; index < messages.Count; index++)
        {
            var message = messages[index];
            if (index == messages.Count - 1 && request.Image is { } image)
            {
                WriteImageMessage(writer, request.Protocol, message.Content, image);
            }
            else
            {
                WriteMessage(writer, message.Role == AiRole.User ? "user" : "assistant", message.Content);
            }
        }

        writer.WriteEndArray();
    }

    private static void WriteImageMessage(
        Utf8JsonWriter writer,
        AiProtocol protocol,
        string content,
        AiImageAttachment image)
    {
        writer.WriteStartObject();
        writer.WriteString("role", "user");
        writer.WriteStartArray("content");
        writer.WriteStartObject();
        writer.WriteString("type", protocol == AiProtocol.OpenAiResponses ? "input_text" : "text");
        writer.WriteString("text", content);
        writer.WriteEndObject();
        writer.WriteStartObject();
        if (protocol == AiProtocol.AnthropicMessages)
        {
            writer.WriteString("type", "image");
            writer.WriteStartObject("source");
            writer.WriteString("type", "base64");
            writer.WriteString("media_type", image.MediaType);
            writer.WriteBase64String("data", image.Bytes);
            writer.WriteEndObject();
        }
        else
        {
            var nested = protocol == AiProtocol.OpenAiChatCompletions;
            writer.WriteString("type", nested ? "image_url" : "input_image");
            if (nested)
            {
                writer.WriteStartObject("image_url");
            }

            writer.WritePropertyName(nested ? "url" : "image_url");
            var url = $"data:{image.MediaType};base64,{Convert.ToBase64String(image.Bytes)}";
            writer.WriteStringValue(JsonEncodedText.Encode(
                url, System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping));
            if (nested)
            {
                writer.WriteEndObject();
            }
        }

        writer.WriteEndObject();
        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    private static void WriteMessage(Utf8JsonWriter writer, string role, string content)
    {
        writer.WriteStartObject();
        writer.WriteString("role", role);
        writer.WriteString("content", content);
        writer.WriteEndObject();
    }

    private static HttpRequestMessage CreateHttpRequest(
        AiProtocol protocol,
        Uri endpoint,
        byte[] json,
        string? key,
        bool acceptEventStream)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
        if (protocol == AiProtocol.AnthropicMessages)
        {
            if (key is not null)
            {
                request.Headers.TryAddWithoutValidation("x-api-key", key);
            }

            request.Headers.TryAddWithoutValidation(
                "anthropic-version",
                AiModelCatalogClient.AnthropicVersion);
        }
        else if (protocol is
                 AiProtocol.OpenAiChatCompletions or
                 AiProtocol.OpenAiResponses)
        {
            if (key is not null)
            {
                request.Headers.Authorization =
                    new AuthenticationHeaderValue("Bearer", key);
            }
        }
        else
        {
            throw Error(AiErrorCategory.UnsupportedProtocol);
        }

        if (acceptEventStream)
        {
            request.Headers.Accept.Add(
                new MediaTypeWithQualityHeaderValue("text/event-stream"));
        }

        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Content = new ByteArrayContent(json);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json")
        {
            CharSet = "utf-8",
        };
        return request;
    }

    private async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        try
        {
            return await _httpClient
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw Cancelled(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw Error(AiErrorCategory.Network);
        }
        catch (ObjectDisposedException) when (cancellationToken.IsCancellationRequested)
        {
            throw Cancelled(cancellationToken);
        }
        catch (Exception)
        {
            throw Error(AiErrorCategory.Network);
        }
    }

    private static void EnsureSuccessStatus(HttpStatusCode statusCode)
    {
        var numericStatus = (int)statusCode;
        if (numericStatus is < 100 or > 599)
        {
            throw Error(AiErrorCategory.Network);
        }

        if (numericStatus is >= 200 and <= 299)
        {
            return;
        }

        if (statusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            throw Error(AiErrorCategory.Authentication);
        }

        if (statusCode == HttpStatusCode.TooManyRequests)
        {
            throw Error(AiErrorCategory.RateLimited);
        }

        if (numericStatus >= 500)
        {
            throw Error(AiErrorCategory.Network);
        }

        throw Error(AiErrorCategory.RequestRejected);
    }

    private static ResponseBodyKind ReadResponseBodyKind(HttpContent? content)
    {
        try
        {
            if (content is null)
            {
                throw Error(AiErrorCategory.InvalidResponse);
            }

            var contentType = content.Headers.ContentType;
            if (contentType is null)
            {
                throw Error(AiErrorCategory.InvalidResponse);
            }

            var kind = contentType.MediaType switch
            {
                var mediaType when string.Equals(
                    mediaType,
                    "text/event-stream",
                    StringComparison.OrdinalIgnoreCase) => ResponseBodyKind.Sse,
                var mediaType when string.Equals(
                    mediaType,
                    "application/json",
                    StringComparison.OrdinalIgnoreCase) => ResponseBodyKind.Json,
                _ => throw Error(AiErrorCategory.InvalidResponse),
            };

            if (!string.IsNullOrEmpty(contentType.CharSet) &&
                !string.Equals(
                    contentType.CharSet.Trim().Trim('"'),
                    "utf-8",
                    StringComparison.OrdinalIgnoreCase))
            {
                throw Error(AiErrorCategory.InvalidResponse);
            }

            if (content.Headers.ContentLength is long length &&
                length > MaximumResponseBytes)
            {
                throw Error(AiErrorCategory.InvalidResponse);
            }

            foreach (var encoding in content.Headers.ContentEncoding)
            {
                if (!string.Equals(encoding, "identity", StringComparison.OrdinalIgnoreCase))
                {
                    throw Error(AiErrorCategory.InvalidResponse);
                }
            }

            return kind;
        }
        catch (AiServiceException)
        {
            throw;
        }
        catch (Exception)
        {
            throw Error(AiErrorCategory.InvalidResponse);
        }
    }

    private async Task<AiSshChatTurn> ReadResponseAsync(
        AiRequest request,
        HttpContent content,
        ResponseBodyKind responseBodyKind,
        IReadOnlyList<AiSshActionTool> tools,
        string? key,
        byte[]? keyBytes,
        CancellationToken cancellationToken,
        Action<string>? publishPreview)
    {
        try
        {
            using var rawStream = await ReadResponseStreamAsync(content, cancellationToken)
                .ConfigureAwait(false);
            if (tools.Count != 0 && responseBodyKind == ResponseBodyKind.Sse)
            {
                throw Error(AiErrorCategory.InvalidResponse);
            }

            if (responseBodyKind == ResponseBodyKind.Sse && publishPreview is not null)
            {
                return await CompleteSseAsync(
                    request, rawStream, key, keyBytes, publishPreview, cancellationToken)
                    .ConfigureAwait(false);
            }

            var rawResponse = await ReadBoundedResponseAsync(rawStream, cancellationToken)
                .ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            if (keyBytes is not null &&
                rawResponse.Span.IndexOf(keyBytes) >= 0)
            {
                throw Error(AiErrorCategory.BlockedByLocalPolicy);
            }

            if (tools.Count != 0 && responseBodyKind == ResponseBodyKind.Json)
            {
                return ReadSshActionTurn(request, rawResponse, tools, key);
            }

            var fullContent = responseBodyKind switch
            {
                ResponseBodyKind.Sse => ParseSseResponse(request.Protocol, rawResponse, key),
                ResponseBodyKind.Json => ParseJsonResponse(request.Protocol, rawResponse, key),
                _ => throw Error(AiErrorCategory.InvalidResponse),
            };
            cancellationToken.ThrowIfCancellationRequested();
            return new AiSshChatTurn(
                FinalizeResponseContent(request.ConversationId, fullContent, key),
                []);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw Cancelled(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw Error(AiErrorCategory.Network);
        }
        catch (AiServiceException)
        {
            throw;
        }
        catch (ObjectDisposedException) when (cancellationToken.IsCancellationRequested)
        {
            throw Cancelled(cancellationToken);
        }
        catch (ObjectDisposedException)
        {
            throw Error(AiErrorCategory.Network);
        }
        catch (IOException)
        {
            throw Error(AiErrorCategory.Network);
        }
        catch (HttpRequestException)
        {
            throw Error(AiErrorCategory.Network);
        }
        catch (Exception)
        {
            throw Error(AiErrorCategory.InvalidResponse);
        }
    }

    private static async Task<Stream> ReadResponseStreamAsync(
        HttpContent content,
        CancellationToken cancellationToken)
    {
        try
        {
            return await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false)
                   ?? throw Error(AiErrorCategory.InvalidResponse);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw Cancelled(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw Error(AiErrorCategory.Network);
        }
        catch (ObjectDisposedException) when (cancellationToken.IsCancellationRequested)
        {
            throw Cancelled(cancellationToken);
        }
        catch (ObjectDisposedException)
        {
            throw Error(AiErrorCategory.Network);
        }
        catch (AiServiceException)
        {
            throw;
        }
        catch (Exception)
        {
            throw Error(AiErrorCategory.Network);
        }
    }

    private static async Task<ReadOnlyMemory<byte>> ReadBoundedResponseAsync(
        Stream stream,
        CancellationToken cancellationToken,
        int maximumBytes = MaximumResponseBytes)
    {
        var raw = new ArrayBufferWriter<byte>(ResponseReadBufferBytes);
        await ReadResponseChunksAsync(
            stream, chunk => raw.Write(chunk.Span), maximumBytes, cancellationToken)
            .ConfigureAwait(false);
        return raw.WrittenMemory;
    }

    private static async Task ReadResponseChunksAsync(
        Stream stream,
        Action<ReadOnlyMemory<byte>> consume,
        int maximumBytes,
        CancellationToken cancellationToken)
    {
        var scratch = ArrayPool<byte>.Shared.Rent(ResponseReadBufferBytes);
        long totalBytes = 0;
        try
        {
            while (true)
            {
                var remaining = maximumBytes + 1L - totalBytes;
                if (remaining <= 0)
                {
                    throw Error(AiErrorCategory.InvalidResponse);
                }

                var maximumRead = (int)Math.Min(scratch.Length, remaining);
                int read;
                try
                {
                    read = await stream
                        .ReadAsync(scratch.AsMemory(0, maximumRead), cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw Cancelled(cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    throw Error(AiErrorCategory.Network);
                }
                catch (ObjectDisposedException) when (cancellationToken.IsCancellationRequested)
                {
                    throw Cancelled(cancellationToken);
                }
                catch (ObjectDisposedException)
                {
                    throw Error(AiErrorCategory.Network);
                }
                catch (Exception)
                {
                    throw Error(AiErrorCategory.Network);
                }

                if (read == 0)
                {
                    break;
                }

                totalBytes += read;
                if (totalBytes > maximumBytes)
                {
                    throw Error(AiErrorCategory.InvalidResponse);
                }

                consume(scratch.AsMemory(0, read));
            }

            cancellationToken.ThrowIfCancellationRequested();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(scratch);
            ArrayPool<byte>.Shared.Return(scratch);
        }
    }

    private static string ParseSseResponse(
        AiProtocol protocol,
        ReadOnlyMemory<byte> rawMemory,
        string? key)
    {
        var raw = rawMemory.Span;
        try
        {
            _ = StrictUtf8.GetCharCount(raw);
        }
        catch (DecoderFallbackException)
        {
            throw Error(AiErrorCategory.InvalidResponse);
        }

        if (raw.Length >= 3 &&
            raw[0] == 0xEF &&
            raw[1] == 0xBB &&
            raw[2] == 0xBF)
        {
            raw = raw[3..];
        }

        var parser = new SseResponseParser(protocol, key);
        var offset = 0;
        while (offset < raw.Length)
        {
            var line = ReadSseLine(raw, ref offset, out var terminatorLength);
            parser.ReadLine(line, terminatorLength);
        }

        return parser.GetContent();
    }

    private static bool TryReadSseEvent(
        AiProtocol protocol,
        string eventType,
        ReadOnlyMemory<byte> payload,
        string? key,
        StringBuilder content,
        ref bool sawFinish,
        ref bool completed,
        AnthropicSseState? anthropicState)
    {
        return protocol switch
        {
            AiProtocol.OpenAiChatCompletions => TryReadChatSseEvent(
                eventType,
                payload,
                key,
                content,
                ref sawFinish,
                ref completed),
            AiProtocol.OpenAiResponses => TryReadResponsesSseEvent(
                eventType,
                payload,
                key,
                content,
                ref completed),
            AiProtocol.AnthropicMessages when anthropicState is not null =>
                TryReadAnthropicSseEvent(
                    eventType,
                    payload,
                    key,
                    content,
                    anthropicState,
                    ref completed),
            _ => false,
        };
    }

    private static bool TryReadChatSseEvent(
        string eventType,
        ReadOnlyMemory<byte> payload,
        string? key,
        StringBuilder content,
        ref bool sawFinish,
        ref bool completed)
    {
        if (!string.Equals(eventType, "message", StringComparison.Ordinal))
        {
            return false;
        }

        if (payload.Span.SequenceEqual("[DONE]"u8))
        {
            completed = true;
            return true;
        }

        return TryReadChatContentChunk(payload, key, content, ref sawFinish);
    }

    private static bool TryReadChatContentChunk(
        ReadOnlyMemory<byte> payload,
        string? key,
        StringBuilder content,
        ref bool sawFinish)
    {
        try
        {
            using var document = JsonDocument.Parse(payload, JsonOptions);
            var root = document.RootElement;
            if (!TryValidateResponseJson(root, key))
            {
                return false;
            }

            if (!root.TryGetProperty("choices", out var choices) ||
                choices.ValueKind != JsonValueKind.Array)
            {
                return false;
            }

            if (choices.GetArrayLength() == 0)
            {
                return true;
            }

            if (choices.GetArrayLength() != 1)
            {
                return false;
            }

            var choice = choices[0];
            if (choice.ValueKind != JsonValueKind.Object ||
                !choice.TryGetProperty("delta", out var delta) ||
                delta.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            var valid = true;
            if (delta.TryGetProperty("role", out var role))
            {
                if (role.ValueKind != JsonValueKind.Null &&
                    (role.ValueKind != JsonValueKind.String ||
                     !string.Equals(
                         role.GetString(),
                         "assistant",
                         StringComparison.Ordinal)))
                {
                    valid = false;
                }
            }

            if (delta.TryGetProperty("reasoning_content", out var reasoning) &&
                reasoning.ValueKind is not (
                    JsonValueKind.Null or JsonValueKind.String))
            {
                valid = false;
            }

            if (delta.TryGetProperty("content", out var chunkContent))
            {
                if (chunkContent.ValueKind is not (
                        JsonValueKind.Null or JsonValueKind.String))
                {
                    valid = false;
                }
                else if (chunkContent.ValueKind == JsonValueKind.String)
                {
                    var text = chunkContent.GetString();
                    if (text is null ||
                        sawFinish && text.Length != 0)
                    {
                        valid = false;
                    }
                    else
                    {
                        content.Append(text);
                    }
                }
            }

            if (delta.TryGetProperty("refusal", out var refusal))
            {
                if (refusal.ValueKind is not (
                        JsonValueKind.Null or JsonValueKind.String))
                {
                    valid = false;
                }
                else if (refusal.ValueKind == JsonValueKind.String)
                {
                    var text = refusal.GetString();
                    if (text is null ||
                        sawFinish && text.Length != 0)
                    {
                        valid = false;
                    }
                    else
                    {
                        content.Append(text);
                    }
                }
            }

            if (choice.TryGetProperty("finish_reason", out var finishReason) &&
                finishReason.ValueKind != JsonValueKind.Null)
            {
                if (finishReason.ValueKind != JsonValueKind.String ||
                    !IsAllowedFinishReason(finishReason.GetString()) ||
                    sawFinish)
                {
                    valid = false;
                }
                else
                {
                    sawFinish = true;
                }
            }

            return valid;
        }
        catch (AiServiceException)
        {
            throw;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static bool TryReadResponsesSseEvent(
        string eventType,
        ReadOnlyMemory<byte> payload,
        string? key,
        StringBuilder content,
        ref bool completed)
    {
        try
        {
            using var document = JsonDocument.Parse(payload, JsonOptions);
            var root = document.RootElement;
            if (!TryValidateResponseJson(root, key) ||
                !root.TryGetProperty("type", out var type) ||
                type.ValueKind != JsonValueKind.String ||
                !string.Equals(type.GetString(), eventType, StringComparison.Ordinal))
            {
                return false;
            }

            switch (eventType)
            {
                case "response.output_text.delta":
                case "response.refusal.delta":
                    if (!TryReadRequiredString(root, "delta", out var delta))
                    {
                        return false;
                    }

                    content.Append(delta);
                    return true;
                case "response.completed":
                    if (!root.TryGetProperty("response", out var response) ||
                        response.ValueKind != JsonValueKind.Object ||
                        !TryReadRequiredString(response, "status", out var status) ||
                        !string.Equals(status, "completed", StringComparison.Ordinal) ||
                        response.TryGetProperty("error", out var error) &&
                        error.ValueKind != JsonValueKind.Null)
                    {
                        return false;
                    }

                    completed = true;
                    return true;
                case "response.output_item.added":
                case "response.output_item.done":
                    return TryValidateResponsesOutputItem(root);
                case "response.content_part.added":
                case "response.content_part.done":
                    return TryValidateResponsesContentPart(root);
                case "response.output_text.done":
                    return TryReadRequiredString(root, "text", out _);
                case "response.refusal.done":
                    return TryReadRequiredString(root, "refusal", out _);
                case "response.reasoning_summary_part.added":
                case "response.reasoning_summary_part.done":
                    return root.TryGetProperty("part", out var part) &&
                           part.ValueKind == JsonValueKind.Object;
                case "response.reasoning_summary_text.delta":
                case "response.reasoning_text.delta":
                    return TryReadRequiredString(root, "delta", out _);
                case "response.reasoning_summary_text.done":
                case "response.reasoning_text.done":
                    return TryReadRequiredString(root, "text", out _);
                case "response.created":
                case "response.in_progress":
                case "response.queued":
                    return root.TryGetProperty("response", out var eventResponse) &&
                           eventResponse.ValueKind == JsonValueKind.Object;
                default:
                    return false;
            }
        }
        catch (AiServiceException)
        {
            throw;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static bool TryValidateResponsesOutputItem(JsonElement root)
    {
        if (!root.TryGetProperty("item", out var item) ||
            item.ValueKind != JsonValueKind.Object ||
            !TryReadRequiredString(item, "type", out var itemType))
        {
            return false;
        }

        return itemType is "message" or "reasoning";
    }

    private static bool TryValidateResponsesContentPart(JsonElement root)
    {
        if (!root.TryGetProperty("part", out var part) ||
            part.ValueKind != JsonValueKind.Object ||
            !TryReadRequiredString(part, "type", out var partType))
        {
            return false;
        }

        return partType switch
        {
            "output_text" => TryReadOptionalString(part, "text", out _),
            "refusal" => TryReadOptionalString(part, "refusal", out _),
            "reasoning_text" => TryReadOptionalString(part, "text", out _),
            _ => false,
        };
    }

    private static bool TryReadAnthropicSseEvent(
        string eventType,
        ReadOnlyMemory<byte> payload,
        string? key,
        StringBuilder content,
        AnthropicSseState state,
        ref bool completed)
    {
        try
        {
            using var document = JsonDocument.Parse(payload, JsonOptions);
            var root = document.RootElement;
            if (!TryValidateResponseJson(root, key) ||
                !root.TryGetProperty("type", out var type) ||
                type.ValueKind != JsonValueKind.String ||
                !string.Equals(type.GetString(), eventType, StringComparison.Ordinal))
            {
                return false;
            }

            switch (eventType)
            {
                case "message_start":
                    if (state.SawMessageStart ||
                        !root.TryGetProperty("message", out var message) ||
                        message.ValueKind != JsonValueKind.Object ||
                        !TryReadRequiredString(
                            message,
                            "type",
                            out var messageType) ||
                        !string.Equals(
                            messageType,
                            "message",
                            StringComparison.Ordinal) ||
                        !TryReadRequiredString(
                            message,
                            "role",
                            out var messageRole) ||
                        !string.Equals(
                            messageRole,
                            "assistant",
                            StringComparison.Ordinal) ||
                        !AppliesAnthropicContent(message))
                    {
                        return false;
                    }

                    state.SawMessageStart = true;
                    return true;
                case "content_block_start":
                    return state.SawMessageStart &&
                           !state.SawMessageDelta &&
                           TryStartAnthropicContentBlock(root, content, state);
                case "content_block_delta":
                    return TryApplyAnthropicContentDelta(root, content, state);
                case "content_block_stop":
                    return TryReadRequiredIndex(root, out var stopIndex) &&
                           state.OpenBlocks.Remove(stopIndex);
                case "message_delta":
                    if (!state.SawMessageStart ||
                        state.SawMessageDelta ||
                        state.OpenBlocks.Count != 0 ||
                        !root.TryGetProperty("delta", out var messageDelta) ||
                        messageDelta.ValueKind != JsonValueKind.Object ||
                        !TryReadRequiredString(
                            messageDelta,
                            "stop_reason",
                            out var stopReason) ||
                        !IsAllowedAnthropicStopReason(stopReason))
                    {
                        return false;
                    }

                    state.SawMessageDelta = true;
                    return true;
                case "message_stop":
                    if (!state.SawMessageStart ||
                        !state.SawMessageDelta ||
                        state.OpenBlocks.Count != 0)
                    {
                        return false;
                    }

                    completed = true;
                    return true;
                case "ping":
                    return true;
                case "error":
                    return false;
                default:
                    return false;
            }
        }
        catch (AiServiceException)
        {
            throw;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static bool AppliesAnthropicContent(JsonElement message)
    {
        if (!message.TryGetProperty("content", out var messageContent))
        {
            return true;
        }

        return messageContent.ValueKind == JsonValueKind.Array;
    }

    private static bool TryStartAnthropicContentBlock(
        JsonElement root,
        StringBuilder content,
        AnthropicSseState state)
    {
        if (!TryReadRequiredIndex(root, out var index) ||
            state.OpenBlocks.ContainsKey(index) ||
            !root.TryGetProperty("content_block", out var block) ||
            block.ValueKind != JsonValueKind.Object ||
            !TryReadRequiredString(block, "type", out var blockType))
        {
            return false;
        }

        switch (blockType)
        {
            case "text":
                if (!TryReadRequiredString(block, "text", out var text) ||
                    !state.OpenBlocks.TryAdd(index, AnthropicBlockKind.Text))
                {
                    return false;
                }

                content.Append(text);
                return true;
            case "thinking":
                if (!TryReadRequiredString(block, "thinking", out _) ||
                    !TryReadOptionalString(block, "signature", out _) ||
                    !state.OpenBlocks.TryAdd(index, AnthropicBlockKind.Thinking))
                {
                    return false;
                }

                return true;
            case "redacted_thinking":
                return TryReadRequiredString(block, "data", out _) &&
                       state.OpenBlocks.TryAdd(
                           index,
                           AnthropicBlockKind.Thinking);
            default:
                return false;
        }
    }

    private static bool TryApplyAnthropicContentDelta(
        JsonElement root,
        StringBuilder content,
        AnthropicSseState state)
    {
        if (!TryReadRequiredIndex(root, out var index) ||
            !state.OpenBlocks.TryGetValue(index, out var blockKind) ||
            !root.TryGetProperty("delta", out var delta) ||
            delta.ValueKind != JsonValueKind.Object ||
            !TryReadRequiredString(delta, "type", out var deltaType))
        {
            return false;
        }

        switch (deltaType)
        {
            case "text_delta":
                if (blockKind != AnthropicBlockKind.Text ||
                    !TryReadRequiredString(delta, "text", out var text))
                {
                    return false;
                }

                content.Append(text);
                return true;
            case "thinking_delta":
                return blockKind == AnthropicBlockKind.Thinking &&
                       TryReadRequiredString(delta, "thinking", out _);
            case "signature_delta":
                return blockKind == AnthropicBlockKind.Thinking &&
                       TryReadRequiredString(delta, "signature", out _);
            case "citations_delta":
                return blockKind == AnthropicBlockKind.Text &&
                       delta.TryGetProperty("citation", out var citation) &&
                       citation.ValueKind == JsonValueKind.Object;
            default:
                return false;
        }
    }

    private static string ParseJsonResponse(
        AiProtocol protocol,
        ReadOnlyMemory<byte> rawMemory,
        string? key)
    {
        var raw = rawMemory;
        try
        {
            _ = StrictUtf8.GetCharCount(raw.Span);
        }
        catch (DecoderFallbackException)
        {
            throw Error(AiErrorCategory.InvalidResponse);
        }

        if (raw.Length >= 3 &&
            raw.Span[0] == 0xEF &&
            raw.Span[1] == 0xBB &&
            raw.Span[2] == 0xBF)
        {
            raw = raw[3..];
        }

        try
        {
            using var document = JsonDocument.Parse(raw, JsonOptions);
            var root = document.RootElement;
            if (!TryValidateResponseJson(root, key))
            {
                throw Error(AiErrorCategory.InvalidResponse);
            }

            var content = new StringBuilder();
            var valid = protocol switch
            {
                AiProtocol.OpenAiChatCompletions => TryReadChatJson(root, content),
                AiProtocol.OpenAiResponses => TryReadResponsesJson(root, content),
                AiProtocol.AnthropicMessages => TryReadAnthropicJson(root, content),
                _ => throw Error(AiErrorCategory.UnsupportedProtocol),
            };
            if (!valid || content.Length == 0)
            {
                throw Error(AiErrorCategory.InvalidResponse);
            }

            return content.ToString();
        }
        catch (AiServiceException)
        {
            throw;
        }
        catch (Exception)
        {
            throw Error(AiErrorCategory.InvalidResponse);
        }
    }

    private static bool TryReadChatJson(
        JsonElement root,
        StringBuilder content,
        bool hasTools = false)
    {
        if (!root.TryGetProperty("choices", out var choices) ||
            choices.ValueKind != JsonValueKind.Array ||
            choices.GetArrayLength() != 1)
        {
            return false;
        }

        var choice = choices[0];
        if (choice.ValueKind != JsonValueKind.Object ||
            !choice.TryGetProperty("message", out var message) ||
            message.ValueKind != JsonValueKind.Object ||
            !TryReadRequiredString(message, "role", out var role) ||
            !string.Equals(role, "assistant", StringComparison.Ordinal) ||
            !TryReadRequiredString(choice, "finish_reason", out var finishReason) ||
            !(IsAllowedFinishReason(finishReason) ||
              hasTools && finishReason == "tool_calls") ||
            !TryReadOptionalString(message, "content", out var text) ||
            !TryReadOptionalString(message, "refusal", out var refusal))
        {
            return false;
        }

        if (message.TryGetProperty("reasoning_content", out var reasoning) &&
            reasoning.ValueKind is not (
                JsonValueKind.Null or JsonValueKind.String))
        {
            return false;
        }

        content.Append(text);
        content.Append(refusal);
        return true;
    }

    private static bool TryReadResponsesJson(
        JsonElement root,
        StringBuilder content,
        HashSet<JsonElement>? toolItems = null)
    {
        if (!TryReadRequiredString(root, "status", out var status) ||
            !string.Equals(status, "completed", StringComparison.Ordinal) ||
            root.TryGetProperty("error", out var error) &&
            error.ValueKind != JsonValueKind.Null ||
            !root.TryGetProperty("output", out var output) ||
            output.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        foreach (var item in output.EnumerateArray())
        {
            if (toolItems?.Contains(item) == true)
            {
                continue;
            }

            if (item.ValueKind != JsonValueKind.Object ||
                !TryReadRequiredString(item, "type", out var itemType))
            {
                return false;
            }

            if (string.Equals(itemType, "reasoning", StringComparison.Ordinal))
            {
                continue;
            }

            if (!string.Equals(itemType, "message", StringComparison.Ordinal) ||
                !TryReadRequiredString(item, "role", out var role) ||
                !string.Equals(role, "assistant", StringComparison.Ordinal) ||
                !item.TryGetProperty("content", out var parts) ||
                parts.ValueKind != JsonValueKind.Array)
            {
                return false;
            }

            foreach (var part in parts.EnumerateArray())
            {
                if (part.ValueKind != JsonValueKind.Object ||
                    !TryReadRequiredString(part, "type", out var partType))
                {
                    return false;
                }

                switch (partType)
                {
                    case "output_text":
                        if (!TryReadRequiredString(part, "text", out var text))
                        {
                            return false;
                        }

                        content.Append(text);
                        break;
                    case "refusal":
                        if (!TryReadRequiredString(
                                part,
                                "refusal",
                                out var refusal))
                        {
                            return false;
                        }

                        content.Append(refusal);
                        break;
                    case "reasoning_text":
                        if (!TryReadRequiredString(part, "text", out _))
                        {
                            return false;
                        }

                        break;
                    default:
                        return false;
                }
            }
        }

        return true;
    }

    private static bool TryReadAnthropicJson(
        JsonElement root,
        StringBuilder content,
        HashSet<JsonElement>? toolItems = null)
    {
        if (!TryReadRequiredString(root, "type", out var type) ||
            !string.Equals(type, "message", StringComparison.Ordinal) ||
            !TryReadRequiredString(root, "role", out var role) ||
            !string.Equals(role, "assistant", StringComparison.Ordinal) ||
            !TryReadRequiredString(root, "stop_reason", out var stopReason) ||
            !(IsAllowedAnthropicStopReason(stopReason) ||
              toolItems?.Count > 0 && stopReason == "tool_use") ||
            !root.TryGetProperty("content", out var blocks) ||
            blocks.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        foreach (var block in blocks.EnumerateArray())
        {
            if (toolItems?.Contains(block) == true)
            {
                continue;
            }

            if (block.ValueKind != JsonValueKind.Object ||
                !TryReadRequiredString(block, "type", out var blockType))
            {
                return false;
            }

            switch (blockType)
            {
                case "text":
                    if (!TryReadRequiredString(block, "text", out var text))
                    {
                        return false;
                    }

                    content.Append(text);
                    break;
                case "thinking":
                    if (!TryReadRequiredString(block, "thinking", out _) ||
                        !TryReadRequiredString(block, "signature", out _))
                    {
                        return false;
                    }

                    break;
                case "redacted_thinking":
                    if (!TryReadRequiredString(block, "data", out _))
                    {
                        return false;
                    }

                    break;
                default:
                    return false;
            }
        }

        return true;
    }

    private static bool TryReadRequiredIndex(
        JsonElement element,
        out int index)
    {
        index = 0;
        return element.TryGetProperty("index", out var property) &&
               property.ValueKind == JsonValueKind.Number &&
               property.TryGetInt32(out index) &&
               index >= 0;
    }

    private static bool TryReadRequiredString(
        JsonElement element,
        string propertyName,
        out string value)
    {
        if (element.TryGetProperty(propertyName, out var property) &&
            property.ValueKind == JsonValueKind.String &&
            property.GetString() is { } text)
        {
            value = text;
            return true;
        }

        value = string.Empty;
        return false;
    }

    private static bool TryReadOptionalString(
        JsonElement element,
        string propertyName,
        out string? value)
    {
        if (!element.TryGetProperty(propertyName, out var property) ||
            property.ValueKind == JsonValueKind.Null)
        {
            value = null;
            return true;
        }

        if (property.ValueKind == JsonValueKind.String)
        {
            value = property.GetString();
            return value is not null;
        }

        value = null;
        return false;
    }

    private static bool TryValidateResponseJson(JsonElement root, string? key)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        if (key is not null && ContainsKeyInJson(root, key))
        {
            throw Error(AiErrorCategory.BlockedByLocalPolicy);
        }

        return !ContainsInvalidJsonStructure(root);
    }

    private static ReadOnlySpan<byte> ReadSseLine(
        ReadOnlySpan<byte> raw,
        ref int offset,
        out int terminatorLength)
    {
        var start = offset;
        while (offset < raw.Length &&
               raw[offset] != '\r' &&
               raw[offset] != '\n')
        {
            offset++;
        }

        var line = raw[start..offset];
        terminatorLength = 0;
        if (offset >= raw.Length)
        {
            return line;
        }

        if (raw[offset] == '\r')
        {
            offset++;
            terminatorLength = 1;
            if (offset < raw.Length && raw[offset] == '\n')
            {
                offset++;
                terminatorLength = 2;
            }
        }
        else
        {
            offset++;
            terminatorLength = 1;
        }

        return line;
    }

    private static ReadOnlySpan<byte> ReadSseFieldValue(
        ReadOnlySpan<byte> line,
        int colonIndex)
    {
        if (colonIndex < 0 || colonIndex == line.Length - 1)
        {
            return ReadOnlySpan<byte>.Empty;
        }

        var value = line[(colonIndex + 1)..];
        return value[0] == (byte)' ' ? value[1..] : value;
    }

    private static bool ContainsInvalidJsonStructure(
        JsonElement element,
        HashSet<JsonElement>? recognizedTools = null,
        bool allowToolFields = false)
    {
        allowToolFields |= recognizedTools?.Contains(element) == true;
        if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var child in element.EnumerateArray())
            {
                if (ContainsInvalidJsonStructure(
                    child,
                    recognizedTools,
                    allowToolFields))
                {
                    return true;
                }
            }

            return false;
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        var propertyNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
        {
            if (!propertyNames.Add(property.Name))
            {
                return true;
            }

            if (allowToolFields ||
                recognizedTools?.Contains(property.Value) == true)
            {
                if (ContainsInvalidJsonStructure(property.Value, allowToolFields: true))
                {
                    return true;
                }

                continue;
            }

            if (IsForbiddenJsonProperty(property.Name) &&
                !IsAllowedToolSentinel(property.Name, property.Value))
            {
                return true;
            }

            if (property.Name == "tool_choice" &&
                !IsAllowedToolChoice(property.Value))
            {
                return true;
            }

            if (property.Name == "parallel_tool_calls" &&
                property.Value.ValueKind is not (
                    JsonValueKind.True or JsonValueKind.False))
            {
                return true;
            }

            if (property.Name == "role" &&
                property.Value.ValueKind == JsonValueKind.String &&
                IsToolRole(property.Value.GetString()))
            {
                return true;
            }

            if (property.Name == "finish_reason" &&
                property.Value.ValueKind == JsonValueKind.String &&
                IsToolFinishReason(property.Value.GetString()))
            {
                return true;
            }

            if (property.Name == "stop_reason" &&
                property.Value.ValueKind == JsonValueKind.String &&
                IsForbiddenActionType(property.Value.GetString()))
            {
                return true;
            }

            if (property.Name == "type" &&
                property.Value.ValueKind == JsonValueKind.String &&
                IsForbiddenActionType(property.Value.GetString()))
            {
                return true;
            }

            if (ContainsInvalidJsonStructure(property.Value, recognizedTools))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsAllowedToolSentinel(string name, JsonElement value)
    {
        return name is "tool_calls" or "tools" &&
               (value.ValueKind == JsonValueKind.Null ||
                value.ValueKind == JsonValueKind.Array &&
                value.GetArrayLength() == 0);
    }

    private static bool IsAllowedToolChoice(JsonElement value)
    {
        return value.ValueKind == JsonValueKind.Null ||
               value.ValueKind == JsonValueKind.String &&
               string.Equals(value.GetString(), "auto", StringComparison.Ordinal);
    }

    private static bool ContainsKeyInJson(JsonElement element, string key)
    {
        if (string.IsNullOrEmpty(key))
        {
            return false;
        }

        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                if (property.Name.Contains(key, StringComparison.Ordinal) ||
                    ContainsKeyInJson(property.Value, key))
                {
                    return true;
                }
            }

            return false;
        }

        if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var child in element.EnumerateArray())
            {
                if (ContainsKeyInJson(child, key))
                {
                    return true;
                }
            }

            return false;
        }

        return element.ValueKind == JsonValueKind.String &&
               (element.GetString()?.Contains(key, StringComparison.Ordinal) ?? false);
    }

    private static bool IsForbiddenJsonProperty(string name) =>
        name is
            "tool" or
            "tools" or
            "tool_call" or
            "tool_calls" or
            "function" or
            "functions" or
            "function_call" or
            "function_choice" or
            "tool_use" or
            "tool_result" or
            "partial_json" or
            "action";

    private static bool IsForbiddenActionType(string? value)
    {
        return value is not null &&
               (value.Contains("tool", StringComparison.OrdinalIgnoreCase) ||
                value.Contains("function", StringComparison.OrdinalIgnoreCase) ||
                value.EndsWith("_call", StringComparison.OrdinalIgnoreCase) ||
                value.EndsWith("_call_output", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(value, "input_json_delta", StringComparison.Ordinal) ||
                string.Equals(value, "action", StringComparison.Ordinal));
    }

    private static bool IsToolRole(string? role) =>
        role is "tool" or "function";

    private static bool IsToolFinishReason(string? reason) =>
        reason is "tool" or "function" or "tool_calls" or "function_call" or "tool_use";

    private static bool IsAllowedFinishReason(string? reason) =>
        reason is "stop" or "length" or "content_filter";

    private static bool IsAllowedAnthropicStopReason(string? reason) =>
        reason is
            "end_turn" or
            "max_tokens" or
            "stop_sequence" or
            "pause_turn" or
            "refusal" or
            "model_context_window_exceeded";

    private static void EnsureKeyNotInRawRequest(AiRequest request, string key)
    {
        if (request.Model.Contains(key, StringComparison.Ordinal) ||
            request.ConversationId.Contains(key, StringComparison.Ordinal) ||
            (request.SystemPrompt?.Contains(key, StringComparison.Ordinal) ?? false) ||
            ContainsKeyInUri(request.Endpoint, key))
        {
            throw Error(AiErrorCategory.BlockedByLocalPolicy);
        }

        foreach (var message in request.Messages)
        {
            if (message.Content.Contains(key, StringComparison.Ordinal))
            {
                throw Error(AiErrorCategory.BlockedByLocalPolicy);
            }
        }
    }

    private static void EnsureKeyNotInJson(byte[] json, string key, ReadOnlySpan<byte> keyBytes)
    {
        if (json.AsSpan().IndexOf(keyBytes) >= 0)
        {
            throw Error(AiErrorCategory.BlockedByLocalPolicy);
        }

        try
        {
            using var document = JsonDocument.Parse(json, JsonOptions);
            if (ContainsKeyInJson(document.RootElement, key))
            {
                throw Error(AiErrorCategory.BlockedByLocalPolicy);
            }
        }
        catch (AiServiceException)
        {
            throw;
        }
        catch (Exception)
        {
            throw Error(AiErrorCategory.BlockedByLocalPolicy);
        }
    }

    private static bool ContainsKeyInUri(Uri uri, string key)
    {
        try
        {
            if (uri.OriginalString.Contains(key, StringComparison.Ordinal) ||
                uri.AbsoluteUri.Contains(key, StringComparison.Ordinal))
            {
                return true;
            }

            return Uri.UnescapeDataString(uri.OriginalString)
                       .Contains(key, StringComparison.Ordinal) ||
                   Uri.UnescapeDataString(uri.AbsoluteUri)
                       .Contains(key, StringComparison.Ordinal);
        }
        catch (Exception)
        {
            throw Error(AiErrorCategory.BlockedByLocalPolicy);
        }
    }

    private static void EnsureKeyOnlyInExpectedAuthHeader(
        AiProtocol protocol,
        HttpRequestMessage request,
        string? key)
    {
        if (key is null)
        {
            if (request.RequestUri is null ||
                protocol is not (
                    AiProtocol.OpenAiChatCompletions or
                    AiProtocol.OpenAiResponses or
                    AiProtocol.AnthropicMessages) ||
                request.Headers.Authorization is not null ||
                request.Headers.Contains("x-api-key"))
            {
                throw Error(
                    protocol is
                        AiProtocol.OpenAiChatCompletions or
                        AiProtocol.OpenAiResponses or
                        AiProtocol.AnthropicMessages
                        ? AiErrorCategory.BlockedByLocalPolicy
                        : AiErrorCategory.UnsupportedProtocol);
            }

            return;
        }

        if (request.RequestUri is null ||
            ContainsKeyInUri(request.RequestUri, key))
        {
            throw Error(AiErrorCategory.BlockedByLocalPolicy);
        }

        var expectedHeader = protocol switch
        {
            AiProtocol.OpenAiChatCompletions or AiProtocol.OpenAiResponses =>
                "Authorization",
            AiProtocol.AnthropicMessages => "x-api-key",
            _ => throw Error(AiErrorCategory.UnsupportedProtocol),
        };
        var foundExpectedHeader = false;
        foreach (var header in request.Headers)
        {
            var containsKey = header.Value.Any(
                value => value.Contains(key, StringComparison.Ordinal));
            if (string.Equals(
                    header.Key,
                    expectedHeader,
                    StringComparison.OrdinalIgnoreCase))
            {
                foundExpectedHeader |= containsKey;
            }
            else if (containsKey)
            {
                throw Error(AiErrorCategory.BlockedByLocalPolicy);
            }
        }

        if (!foundExpectedHeader)
        {
            throw Error(AiErrorCategory.BlockedByLocalPolicy);
        }

        if (request.Content is not null)
        {
            foreach (var header in request.Content.Headers)
            {
                if (header.Value.Any(value => value.Contains(key, StringComparison.Ordinal)))
                {
                    throw Error(AiErrorCategory.BlockedByLocalPolicy);
                }
            }
        }
    }

    private static bool IsBearerToken(string value)
    {
        var index = 0;
        for (; index < value.Length && IsTokenCharacter(value[index]); index++)
        {
        }

        if (index == 0)
        {
            return false;
        }

        for (; index < value.Length && value[index] == '='; index++)
        {
        }

        return index == value.Length;
    }

    private static bool IsTokenCharacter(char value) =>
        char.IsAsciiLetterOrDigit(value) || value is '-' or '.' or '_' or '~' or '+' or '/';

    private string FinalizeResponseContent(
        string conversationId,
        string content,
        string? key)
    {
        try
        {
            if (key is not null &&
                content.Contains(key, StringComparison.Ordinal))
            {
                throw Error(AiErrorCategory.BlockedByLocalPolicy);
            }

            var redacted = _redactor.Redact(content);
            if (!redacted.CanSend ||
                key is not null &&
                redacted.Text.Contains(key, StringComparison.Ordinal))
            {
                throw Error(AiErrorCategory.BlockedByLocalPolicy);
            }

            var aliased = _aliasRegistry.ApplyAliases(conversationId, redacted.Text);
            if (key is not null &&
                aliased.Contains(key, StringComparison.Ordinal))
            {
                throw Error(AiErrorCategory.BlockedByLocalPolicy);
            }

            var validated = _redactor.Validate(aliased);
            if (!validated.CanSend)
            {
                throw Error(AiErrorCategory.BlockedByLocalPolicy);
            }

            return aliased;
        }
        catch (AiServiceException)
        {
            throw;
        }
        catch (Exception)
        {
            throw Error(AiErrorCategory.BlockedByLocalPolicy);
        }
    }

    private static HttpClient CreateProductionHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.None,
        };
        return new HttpClient(handler, disposeHandler: true);
    }

    private static AiServiceException Error(AiErrorCategory category) =>
        new(category, category switch
        {
            AiErrorCategory.Authentication => "AI provider authentication failed.",
            AiErrorCategory.RateLimited => "AI provider rate limit exceeded.",
            AiErrorCategory.RequestRejected => "AI provider rejected the request.",
            AiErrorCategory.UnsupportedProtocol => "The AI protocol is not supported.",
            AiErrorCategory.InvalidResponse => "The AI response was invalid.",
            AiErrorCategory.Network => "The AI provider request failed.",
            AiErrorCategory.Cancelled => "The AI request was cancelled.",
            AiErrorCategory.BlockedByLocalPolicy => "The AI request was blocked by local policy.",
            AiErrorCategory.ToolsUnsupported => "The AI provider does not support function tools.",
            _ => "The AI request failed.",
        });

    private static OperationCanceledException Cancelled(CancellationToken cancellationToken) =>
        new("The AI request was cancelled.", cancellationToken);

    private enum ResponseBodyKind
    {
        Sse,
        Json,
    }

    private enum AnthropicBlockKind
    {
        Text,
        Thinking,
    }

    private sealed class AnthropicSseState
    {
        public Dictionary<int, AnthropicBlockKind> OpenBlocks { get; } = new();

        public bool SawMessageStart { get; set; }

        public bool SawMessageDelta { get; set; }
    }

    private readonly record struct ResolvedKey(string? Value, byte[]? Bytes);

    private readonly record struct OutboundMessage(AiRole Role, string Content);

    private readonly record struct RequestCancellation(
        CancellationTokenSource Source,
        CancellationToken CallerToken,
        CancellationToken LifetimeToken);

    private sealed class BoundedBufferWriter : IBufferWriter<byte>
    {
        private readonly byte[] _buffer;
        private readonly int _capacity;
        private readonly int _maximumPayload;
        private int _written;

        public BoundedBufferWriter(byte[] buffer, int capacity, int maximumPayload)
        {
            _buffer = buffer;
            _capacity = Math.Min(capacity, buffer.Length);
            _maximumPayload = maximumPayload;
        }

        public ReadOnlySpan<byte> WrittenSpan => _buffer.AsSpan(0, _written);

        public void Advance(int count)
        {
            if (count < 0 || count > _capacity - _written)
            {
                throw new ArgumentOutOfRangeException(nameof(count));
            }

            _written += count;
            if (_written > _maximumPayload)
            {
                throw Error(AiErrorCategory.BlockedByLocalPolicy);
            }
        }

        public Memory<byte> GetMemory(int sizeHint = 0)
        {
            EnsureAvailable(sizeHint);
            return _buffer.AsMemory(_written, _capacity - _written);
        }

        public Span<byte> GetSpan(int sizeHint = 0)
        {
            EnsureAvailable(sizeHint);
            return _buffer.AsSpan(_written, _capacity - _written);
        }

        private void EnsureAvailable(int sizeHint)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(sizeHint);

            if (sizeHint == 0)
            {
                sizeHint = 1;
            }

            if (sizeHint > _capacity - _written)
            {
                throw Error(AiErrorCategory.BlockedByLocalPolicy);
            }
        }
    }
}
