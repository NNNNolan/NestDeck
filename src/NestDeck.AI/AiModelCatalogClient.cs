using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using NestDeck.Core.AI;
using NestDeck.Core.Security;
using NestDeck.Security;

namespace NestDeck.AI;

/// <summary>
/// Reads model IDs from a provider's /models endpoint. OpenAI uses one page;
/// Anthropic follows has_more/last_id up to the documented hard page bound.
/// </summary>
public sealed class AiModelCatalogClient : IDisposable
{
    public const int MaximumModelIdCharacters = 256;
    public const int MaximumModelCount = 500;
    public const int MaximumPages = 5;
    public const int MaximumPageBytes = 1024 * 1024;
    public const string AnthropicVersion = "2023-06-01";

    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly JsonDocumentOptions JsonOptions = new()
    {
        AllowTrailingCommas = false,
        CommentHandling = JsonCommentHandling.Disallow,
        MaxDepth = 16,
    };
    private static readonly SensitiveTextRedactor ModelIdRedactor = new();

    private readonly HttpClient _httpClient;
    private int _disposed;

    public AiModelCatalogClient()
        : this(CreateDefaultHttpClient())
    {
    }

    public AiModelCatalogClient(HttpMessageHandler handler)
        : this(
            new HttpClient(
                handler ?? throw new ArgumentNullException(nameof(handler)),
                disposeHandler: true))
    {
    }

    private AiModelCatalogClient(HttpClient httpClient)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _httpClient.Timeout = Timeout.InfiniteTimeSpan;
    }

    public async Task<IReadOnlyList<string>> GetModelsAsync(
        Uri modelsEndpoint,
        AiProtocol protocol,
        SecretMaterial? apiKey,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ValidateEndpoint(modelsEndpoint);
        if (!Enum.IsDefined(protocol))
        {
            throw new ArgumentException("The AI protocol is invalid.", nameof(protocol));
        }

        var keyBytes = apiKey is null
            ? []
            : AiApiKeyFormat.CopyValidated(apiKey, nameof(apiKey));
        var key = keyBytes.Length == 0
            ? null
            : Encoding.ASCII.GetString(keyBytes);
        try
        {
            if (key is not null &&
                modelsEndpoint.AbsoluteUri.Contains(key, StringComparison.Ordinal))
            {
                throw new ArgumentException(
                    "The model catalog endpoint must not contain the API key.",
                    nameof(modelsEndpoint));
            }

            using var timeout = new CancellationTokenSource(RequestTimeout);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                timeout.Token);
            try
            {
                return await ReadCatalogAsync(
                        modelsEndpoint,
                        protocol,
                        key,
                        keyBytes,
                        linked.Token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }

                if (timeout.IsCancellationRequested)
                {
                    throw Error(
                        AiErrorCategory.Network,
                        "The AI model catalog request timed out.");
                }

                throw Error(
                    AiErrorCategory.Network,
                    "The AI model catalog request was cancelled.");
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(keyBytes);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _httpClient.Dispose();
        }
    }

    private async Task<IReadOnlyList<string>> ReadCatalogAsync(
        Uri modelsEndpoint,
        AiProtocol protocol,
        string? key,
        byte[] keyBytes,
        CancellationToken cancellationToken)
    {
        var models = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? afterId = null;

        for (var page = 0; page < MaximumPages; page++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var pageEndpoint = protocol == AiProtocol.AnthropicMessages
                ? CreateAnthropicPageEndpoint(modelsEndpoint, afterId)
                : modelsEndpoint;
            using var request = CreateRequest(pageEndpoint, protocol, key);
            using var response = await SendAsync(request, cancellationToken)
                .ConfigureAwait(false);
            EnsureSuccessStatus(response.StatusCode);
            var content = response.Content
                ?? throw Error(
                    AiErrorCategory.InvalidResponse,
                    "The AI model catalog response was invalid.");
            var body = await ReadBoundedBodyAsync(content, cancellationToken)
                .ConfigureAwait(false);
            var pageResult = ParsePage(body, protocol, keyBytes);
            foreach (var model in pageResult.Models)
            {
                if (seen.Add(model))
                {
                    if (models.Count == MaximumModelCount)
                    {
                        throw Error(
                            AiErrorCategory.InvalidResponse,
                            "The AI model catalog exceeded its item limit.");
                    }

                    models.Add(model);
                }
            }

            if (protocol != AiProtocol.AnthropicMessages ||
                !pageResult.HasMore)
            {
                break;
            }

            if (page == MaximumPages - 1 ||
                string.IsNullOrWhiteSpace(pageResult.LastId) ||
                string.Equals(pageResult.LastId, afterId, StringComparison.Ordinal))
            {
                throw Error(
                    AiErrorCategory.InvalidResponse,
                    "The AI model catalog pagination was invalid.");
            }

            afterId = pageResult.LastId;
        }

        return models.ToArray();
    }

    private static HttpRequestMessage CreateRequest(
        Uri endpoint,
        AiProtocol protocol,
        string? key)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (protocol == AiProtocol.AnthropicMessages)
        {
            if (key is not null)
            {
                request.Headers.TryAddWithoutValidation("x-api-key", key);
            }

            request.Headers.TryAddWithoutValidation("anthropic-version", AnthropicVersion);
        }
        else if (key is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        }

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
            throw;
        }
        catch (OperationCanceledException)
        {
            throw Error(
                AiErrorCategory.Network,
                "The AI model catalog request failed.");
        }
        catch (Exception)
        {
            throw Error(
                AiErrorCategory.Network,
                "The AI model catalog request failed.");
        }
    }

    private static async Task<byte[]> ReadBoundedBodyAsync(
        HttpContent content,
        CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength is long length &&
            length > MaximumPageBytes)
        {
            throw Error(
                AiErrorCategory.InvalidResponse,
                "The AI model catalog response was too large.");
        }

        var mediaType = content.Headers.ContentType?.MediaType;
        if (string.IsNullOrWhiteSpace(mediaType) ||
            (!string.Equals(mediaType, "application/json", StringComparison.OrdinalIgnoreCase) &&
             !mediaType.EndsWith("+json", StringComparison.OrdinalIgnoreCase)))
        {
            throw Error(
                AiErrorCategory.InvalidResponse,
                "The AI model catalog response was invalid.");
        }

        try
        {
            await content
                .LoadIntoBufferAsync(MaximumPageBytes, cancellationToken)
                .ConfigureAwait(false);
            return await content
                .ReadAsByteArrayAsync(cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (HttpRequestException)
        {
            throw Error(
                AiErrorCategory.InvalidResponse,
                "The AI model catalog response was too large.");
        }
        catch (Exception)
        {
            throw Error(
                AiErrorCategory.InvalidResponse,
                "The AI model catalog response was invalid.");
        }
    }

    private static PageResult ParsePage(
        ReadOnlyMemory<byte> body,
        AiProtocol protocol,
        byte[] keyBytes)
    {
        try
        {
            _ = StrictUtf8.GetCharCount(body.Span);
            using var document = JsonDocument.Parse(body, JsonOptions);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("data", out var data) ||
                data.ValueKind != JsonValueKind.Array)
            {
                throw Error(
                    AiErrorCategory.InvalidResponse,
                    "The AI model catalog response was invalid.");
            }

            var models = new List<string>();
            foreach (var item in data.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object ||
                    !item.TryGetProperty("id", out var idElement) ||
                    idElement.ValueKind != JsonValueKind.String)
                {
                    throw Error(
                        AiErrorCategory.InvalidResponse,
                        "The AI model catalog response was invalid.");
                }

                var id = idElement.GetString();
                if (!IsValidModelId(id, keyBytes))
                {
                    throw Error(
                        AiErrorCategory.InvalidResponse,
                        "The AI model catalog returned an invalid model ID.");
                }

                models.Add(id!);
            }

            var hasMore = false;
            string? lastId = null;
            if (protocol == AiProtocol.AnthropicMessages &&
                root.TryGetProperty("has_more", out var hasMoreElement))
            {
                if (hasMoreElement.ValueKind is not (
                        JsonValueKind.True or
                        JsonValueKind.False))
                {
                    throw Error(
                        AiErrorCategory.InvalidResponse,
                        "The AI model catalog pagination was invalid.");
                }

                hasMore = hasMoreElement.GetBoolean();
                if (hasMore)
                {
                    if (!root.TryGetProperty("last_id", out var lastIdElement) ||
                        lastIdElement.ValueKind != JsonValueKind.String ||
                        !IsValidModelId(lastIdElement.GetString(), keyBytes))
                    {
                        throw Error(
                            AiErrorCategory.InvalidResponse,
                            "The AI model catalog pagination was invalid.");
                    }

                    lastId = lastIdElement.GetString();
                }
            }

            return new PageResult(models, hasMore, lastId);
        }
        catch (AiServiceException)
        {
            throw;
        }
        catch (Exception)
        {
            throw Error(
                AiErrorCategory.InvalidResponse,
                "The AI model catalog response was invalid.");
        }
    }

    private static bool IsValidModelId(string? value, ReadOnlySpan<byte> keyBytes)
    {
        if (string.IsNullOrWhiteSpace(value) ||
            value.Length > MaximumModelIdCharacters ||
            !string.Equals(value, value.Trim(), StringComparison.Ordinal))
        {
            return false;
        }

        foreach (var character in value)
        {
            if (!char.IsAsciiLetterOrDigit(character) &&
                character is not ('.' or '_' or '-' or ':' or '/' or '@' or '+' or '~'))
            {
                return false;
            }
        }

        var idBytes = Encoding.UTF8.GetBytes(value);
        return (keyBytes.IsEmpty || idBytes.AsSpan().IndexOf(keyBytes) < 0) &&
               ModelIdRedactor.Validate(value).CanSend;
    }

    private static Uri CreateAnthropicPageEndpoint(Uri modelsEndpoint, string? afterId)
    {
        var query = "limit=100";
        if (!string.IsNullOrEmpty(afterId))
        {
            query += "&after_id=" + Uri.EscapeDataString(afterId);
        }

        var builder = new UriBuilder(modelsEndpoint)
        {
            Query = query,
        };
        return builder.Uri;
    }

    private static void ValidateEndpoint(Uri endpoint)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        if (!endpoint.IsAbsoluteUri ||
            endpoint.Scheme is not ("http" or "https") ||
            string.IsNullOrWhiteSpace(endpoint.Host) ||
            endpoint.UserInfo.Length != 0 ||
            endpoint.Query.Length != 0 ||
            endpoint.Fragment.Length != 0 ||
            endpoint.OriginalString.Contains('?') ||
            endpoint.OriginalString.Contains('#') ||
            endpoint.OriginalString.Any(
                static character => char.IsControl(character) || char.IsWhiteSpace(character)) ||
            (endpoint.Scheme == Uri.UriSchemeHttp && !endpoint.IsLoopback))
        {
            throw new ArgumentException(
                "The model catalog endpoint is invalid.",
                nameof(endpoint));
        }
    }

    private static void EnsureSuccessStatus(HttpStatusCode statusCode)
    {
        var numericStatus = (int)statusCode;
        if (numericStatus is >= 200 and <= 299)
        {
            return;
        }

        if (statusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            throw Error(
                AiErrorCategory.Authentication,
                "AI model catalog authentication failed.");
        }

        if (statusCode == HttpStatusCode.TooManyRequests)
        {
            throw Error(
                AiErrorCategory.RateLimited,
                "The AI model catalog rate limit was exceeded.");
        }

        if (numericStatus >= 500)
        {
            throw Error(
                AiErrorCategory.Network,
                "The AI model catalog request failed.");
        }

        throw Error(
            AiErrorCategory.RequestRejected,
            "The AI model catalog request was rejected.");
    }

    private static AiServiceException Error(
        AiErrorCategory category,
        string message) =>
        new(category, message);

    private static HttpClient CreateDefaultHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.None,
        };
        return new HttpClient(handler, disposeHandler: true);
    }

    private sealed record PageResult(
        IReadOnlyList<string> Models,
        bool HasMore,
        string? LastId);
}
