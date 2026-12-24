using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using NestDeck.Core.AI;
using NestDeck.Data.Hosts;
using NestDeck.Ssh.Completion;

namespace NestDeck.Services.Ai;

public sealed class PublicDescriptionTranslationService : IDisposable
{
    public const string MyMemory = "mymemory";
    public const string CurrentAi = "ai";
    private const int MaximumTranslationLength = 2048;
    private readonly SqliteHostStore _store;
    private readonly AiChatService _chat;
    private readonly AiSettingsService _settings;
    private readonly HttpClient _web;
    private readonly SemaphoreSlim _requestGate = new(1, 1);

    public PublicDescriptionTranslationService(
        SqliteHostStore store, AiChatService chat, AiSettingsService settings, HttpMessageHandler? handler = null)
    {
        _store = store;
        _chat = chat;
        _settings = settings;
        _web = new HttpClient(handler ?? new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        {
            Timeout = TimeSpan.FromSeconds(10),
            MaxResponseContentBufferSize = 32 * 1024
        };
    }

    public async Task<string?> TranslateAsync(
        PublicDescriptionSourceId sourceId, string provider, bool allowRequest, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (PosixCompletionCatalog.FindPublicDescription(sourceId) is not { } description)
        {
            return null;
        }

        AiSettingsService.AiChatConfigurationIdentity? identity = null;
        switch (provider)
        {
            case MyMemory:
                break;
            case CurrentAi:
                identity = await _settings
                    .GetChatConfigurationIdentityAsync(
                        AiRequestPurpose.Translation,
                        cancellationToken)
                    .ConfigureAwait(false);
                if (identity is null)
                {
                    return null;
                }

                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(provider));
        }

        var key = CreateTranslationCacheKey(description.SourceId.Value, identity);
        await _requestGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var cached = await _store.GetPublicTranslationAsync(
                    key,
                    cancellationToken)
                .ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (IsValidTranslation(cached))
            {
                return cached;
            }

            if (!allowRequest)
            {
                return null;
            }

            AiSettingsService.AiChatSettingsBinding? configuration = null;
            if (provider == CurrentAi)
            {
                configuration = await _settings
                    .GetChatSettingsAsync(
                        AiRequestPurpose.Translation,
                        null,
                        cancellationToken)
                    .ConfigureAwait(false);
                var requestIdentity = new AiSettingsService.AiChatConfigurationIdentity(
                    configuration.Endpoint,
                    configuration.Snapshot.Protocol,
                    configuration.Snapshot.Model);
                if (requestIdentity != identity)
                {
                    identity = requestIdentity;
                    key = CreateTranslationCacheKey(
                        description.SourceId.Value,
                        identity);
                    cached = await _store.GetPublicTranslationAsync(
                            key,
                            cancellationToken)
                        .ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                    if (IsValidTranslation(cached))
                    {
                        return cached;
                    }
                }
            }

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                configuration?.RevisionToken ?? default);
            var token = linked.Token;
            var translation = configuration is null
                ? await TranslateWithMyMemoryAsync(description.EnglishText, token).ConfigureAwait(false)
                : await TranslateWithAiAsync(description.EnglishText, configuration, token).ConfigureAwait(false);
            if (!IsValidTranslation(translation))
            {
                throw new AiServiceException(AiErrorCategory.InvalidResponse, "The translation was invalid.");
            }

            token.ThrowIfCancellationRequested();
            await _store.SavePublicTranslationAsync(key, translation, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return translation;
        }
        finally
        {
            _requestGate.Release();
        }
    }

    public void Dispose() => _web.Dispose();

    private async Task<string> TranslateWithAiAsync(
        string text, AiSettingsService.AiChatSettingsBinding configuration, CancellationToken cancellationToken)
    {
        var id = Guid.NewGuid();
        try
        {
            var preview = await _chat.PrepareTranslationAsync(id, null, text, cancellationToken).ConfigureAwait(false);
            if (!preview.IsBoundTo(configuration))
            {
                throw new AiServiceException(AiErrorCategory.Cancelled, "The AI configuration changed before translation.");
            }

            return (await _chat.SendAsync(preview, [], cancellationToken).ConfigureAwait(false)).Trim();
        }
        finally
        {
            _chat.ForgetConversation(id);
        }
    }

    private async Task<string> TranslateWithMyMemoryAsync(string text, CancellationToken cancellationToken)
    {
        if (Encoding.UTF8.GetByteCount(text) > PublicDescription.MaximumTextLength)
        {
            throw new AiServiceException(AiErrorCategory.RequestRejected, "The public description is too long for MyMemory.");
        }

        var uri = new Uri($"https://api.mymemory.translated.net/get?q={Uri.EscapeDataString(text)}&langpair=en%7Czh-CN&mt=1");
        using var response = await _web.GetAsync(uri, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            throw RateLimited();
        }

        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var json = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
        var body = json.RootElement;
        var status = body.ValueKind == JsonValueKind.Object && body.TryGetProperty("responseStatus", out var statusValue)
            ? statusValue.ToString()
            : string.Empty;
        if (status == "429" || body.ValueKind == JsonValueKind.Object &&
            body.TryGetProperty("quotaExceeded", out var quota) && quota.ValueKind == JsonValueKind.True)
        {
            throw RateLimited();
        }

        if (status != "200" || !body.TryGetProperty("responseData", out var data) ||
            data.ValueKind != JsonValueKind.Object || !data.TryGetProperty("translatedText", out var translation) ||
            translation.ValueKind != JsonValueKind.String)
        {
            throw new AiServiceException(AiErrorCategory.InvalidResponse, "MyMemory returned an invalid translation.");
        }

        return WebUtility.HtmlDecode(translation.GetString())!.Trim();
    }

    private static AiServiceException RateLimited() => new(AiErrorCategory.RateLimited, "Translation quota reached.");

    private static string CreateTranslationCacheKey(
        string sourceId,
        AiSettingsService.AiChatConfigurationIdentity? identity)
    {
        var destination = identity is null
            ? MyMemory
            : $"{CurrentAi}\0{identity.Endpoint.AbsoluteUri}\0{identity.Protocol}\0{identity.Model}";
        return Convert.ToHexString(
            SHA256.HashData(
                Encoding.UTF8.GetBytes(
                    $"zh-CN\0{sourceId}\0{destination}")));
    }

    private static bool IsValidTranslation(string? value) => !string.IsNullOrWhiteSpace(value) &&
        value.Length <= MaximumTranslationLength && !value.Any(char.IsControl);
}
