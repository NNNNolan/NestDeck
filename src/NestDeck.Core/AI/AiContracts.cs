using NestDeck.Core.Security;

namespace NestDeck.Core.AI;

public enum AiProtocol
{
    OpenAiChatCompletions,
    OpenAiResponses,
    AnthropicMessages,
}

public enum AiRole
{
    User,
    Assistant,
}

public enum AiReasoningEffort
{
    ModelDefault,
    Off,
    Low,
    Medium,
    High,
}

public enum AiRequestPurpose
{
    Chat,
    Review,
    InlineTask,
    Completion,
    Prediction,
    Translation,
}

public sealed record AiRequestProfile
{
    public AiRequestProfile(
        string model,
        bool tools = true,
        int contextWindow = 1_000_000,
        int maxOutputTokens = 4096,
        AiReasoningEffort reasoningEffort = AiReasoningEffort.ModelDefault)
    {
        if (string.IsNullOrWhiteSpace(model) ||
            model.Length > 256 ||
            model.Any(char.IsControl))
        {
            throw new ArgumentException("The AI model is invalid.", nameof(model));
        }

        if (contextWindow is < 1024 or > 2_000_000)
        {
            throw new ArgumentOutOfRangeException(nameof(contextWindow));
        }

        if (maxOutputTokens is < 1 or > 65536 ||
            maxOutputTokens >= contextWindow)
        {
            throw new ArgumentOutOfRangeException(nameof(maxOutputTokens));
        }

        if (!Enum.IsDefined(reasoningEffort))
        {
            throw new ArgumentOutOfRangeException(nameof(reasoningEffort));
        }

        Model = model;
        Tools = tools;
        ContextWindow = contextWindow;
        MaxOutputTokens = maxOutputTokens;
        ReasoningEffort = reasoningEffort;
    }

    public string Model { get; }

    public bool Tools { get; }

    public int ContextWindow { get; }

    public int MaxOutputTokens { get; }

    public AiReasoningEffort ReasoningEffort { get; }
}

public sealed record AiRequestOptions
{
    public const int MaximumRulesCharacters = 2048;

    public AiRequestOptions(
        AiRequestPurpose purpose,
        AiRequestProfile profile,
        string? rules = null)
    {
        if (!Enum.IsDefined(purpose))
        {
            throw new ArgumentOutOfRangeException(nameof(purpose));
        }

        ArgumentNullException.ThrowIfNull(profile);
        if (rules is not null &&
            (rules.Length > MaximumRulesCharacters ||
             rules.Any(static character =>
                 char.IsControl(character) &&
                 character is not ('\r' or '\n' or '\t'))))
        {
            throw new ArgumentException("The AI rules are invalid.", nameof(rules));
        }

        Purpose = purpose;
        Profile = profile;
        Rules = string.IsNullOrWhiteSpace(rules) ? null : rules.Trim();
    }

    public AiRequestPurpose Purpose { get; }

    public AiRequestProfile Profile { get; }

    public string? Rules { get; }
}

public sealed record AiSettingsEdit
{
    public AiSettingsEdit(
        string baseAddress,
        string model,
        AiProtocol protocol,
        bool enabled = true,
        string? reviewModel = null,
        string? inlineTaskModel = null,
        string? completionModel = null,
        AiReasoningEffort reasoningEffort = AiReasoningEffort.ModelDefault,
        int contextWindow = 1_000_000,
        int maxOutputTokens = 4096,
        bool enableInlineTask = true,
        bool enableSshInlineCompletion = false,
        bool enablePredictNext = false,
        string? rules = null,
        int pauseEverySteps = 0,
        int maxToolsPerReply = 25,
        IReadOnlyList<Guid>? inlineExcludedHostIds = null,
        IReadOnlyList<Guid>? completionExcludedHostIds = null)
    {
        ArgumentNullException.ThrowIfNull(baseAddress);
        ArgumentNullException.ThrowIfNull(model);
        if (!Enum.IsDefined(protocol))
        {
            throw new ArgumentOutOfRangeException(nameof(protocol));
        }

        if (pauseEverySteps is < 0 or > 1000)
        {
            throw new ArgumentOutOfRangeException(nameof(pauseEverySteps));
        }

        if (maxToolsPerReply is < 1 or > 100)
        {
            throw new ArgumentOutOfRangeException(nameof(maxToolsPerReply));
        }

        BaseAddress = baseAddress;
        Model = model;
        Protocol = protocol;
        Enabled = enabled;
        ReviewModel = NormalizeOptionalModel(reviewModel);
        InlineTaskModel = NormalizeOptionalModel(inlineTaskModel);
        CompletionModel = NormalizeOptionalModel(completionModel);
        _ = new AiRequestProfile(model, tools: true, contextWindow, maxOutputTokens, reasoningEffort);
        ReasoningEffort = reasoningEffort;
        ContextWindow = contextWindow;
        MaxOutputTokens = maxOutputTokens;
        EnableInlineTask = enableInlineTask;
        EnableSshInlineCompletion = enableSshInlineCompletion;
        EnablePredictNext = enablePredictNext;
        Rules = string.IsNullOrWhiteSpace(rules) ? null : rules.Trim();
        if (Rules is { Length: > AiRequestOptions.MaximumRulesCharacters })
        {
            throw new ArgumentException("The AI rules are too long.", nameof(rules));
        }

        PauseEverySteps = pauseEverySteps;
        MaxToolsPerReply = maxToolsPerReply;
        InlineExcludedHostIds = NormalizeHostIds(inlineExcludedHostIds);
        CompletionExcludedHostIds = NormalizeHostIds(completionExcludedHostIds);
    }

    public string BaseAddress { get; }

    public string Model { get; }

    public AiProtocol Protocol { get; }

    public bool Enabled { get; }

    public string? ReviewModel { get; }

    public string? InlineTaskModel { get; }

    public string? CompletionModel { get; }

    public AiReasoningEffort ReasoningEffort { get; }

    public int ContextWindow { get; }

    public int MaxOutputTokens { get; }

    public bool EnableInlineTask { get; }

    public bool EnableSshInlineCompletion { get; }

    public bool EnablePredictNext { get; }

    public string? Rules { get; }

    public int PauseEverySteps { get; }

    public int MaxToolsPerReply { get; }

    public IReadOnlyList<Guid> InlineExcludedHostIds { get; }

    public IReadOnlyList<Guid> CompletionExcludedHostIds { get; }

    private static string? NormalizeOptionalModel(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return new AiRequestProfile(value, tools: false).Model;
    }

    private static IReadOnlyList<Guid> NormalizeHostIds(
        IReadOnlyList<Guid>? values)
    {
        if (values is null || values.Count == 0)
        {
            return [];
        }

        if (values.Count > 10_000 ||
            values.Any(static id => id == Guid.Empty) ||
            values.Distinct().Count() != values.Count)
        {
            throw new ArgumentException("The AI host exclusions are invalid.");
        }

        return values.ToArray();
    }
}

public sealed record AiMessage(AiRole Role, string Content)
{
    public AiRole Role { get; } = Role;

    public string Content { get; } = string.IsNullOrWhiteSpace(Content)
        ? throw new ArgumentException("Message content is empty.", nameof(Content))
        : Content;
}

public sealed class AiImageAttachment
{
    public const int MaximumBytes = 4 * 1024 * 1024;
    private readonly byte[] _bytes;

    private AiImageAttachment(string mediaType, ReadOnlySpan<byte> bytes)
    {
        MediaType = mediaType;
        _bytes = bytes.ToArray();
    }

    public string MediaType { get; }
    public ReadOnlySpan<byte> Bytes => _bytes;

    public static AiImageAttachment FromBytes(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length > MaximumBytes)
        {
            throw new ArgumentException("The image exceeds 4 MiB.", nameof(bytes));
        }

        ReadOnlySpan<byte> png = [0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a];
        ReadOnlySpan<byte> jpeg = [0xff, 0xd8, 0xff];
        if (bytes.StartsWith(png))
        {
            return new AiImageAttachment("image/png", bytes);
        }

        if (bytes.StartsWith(jpeg))
        {
            return new AiImageAttachment("image/jpeg", bytes);
        }

        throw new ArgumentException("Select a PNG or JPEG image.", nameof(bytes));
    }
}

public sealed record AiRequest
{
    public AiRequest(
        AiProtocol protocol,
        Uri endpoint,
        SecretReference? apiKey,
        string model,
        IReadOnlyList<AiMessage> messages,
        string conversationId,
        string? systemPrompt = null,
        bool strictPreparedMessages = false,
        AiRequestOptions? options = null,
        AiImageAttachment? image = null)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        if (!endpoint.IsAbsoluteUri ||
            endpoint.Scheme is not ("https" or "http") ||
            endpoint.UserInfo.Length != 0 ||
            endpoint.Fragment.Length != 0 ||
            endpoint.OriginalString.Contains('#'))
        {
            throw new ArgumentException(
                "AI endpoint must be an absolute HTTP endpoint without embedded credentials or a fragment.",
                nameof(endpoint));
        }

        if (endpoint.Scheme == Uri.UriSchemeHttp && !endpoint.IsLoopback)
        {
            throw new ArgumentException("Plain HTTP is only allowed for a loopback AI endpoint.", nameof(endpoint));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentException.ThrowIfNullOrEmpty(conversationId);
        if (messages.Count == 0 || messages.Any(static message => message is null))
        {
            throw new ArgumentException("At least one message is required.", nameof(messages));
        }

        Protocol = protocol;
        Endpoint = endpoint;
        ApiKey = apiKey;
        Model = model;
        Messages = messages.ToArray();
        ConversationId = conversationId;
        SystemPrompt = string.IsNullOrWhiteSpace(systemPrompt) ? null : systemPrompt;
        StrictPreparedMessages = strictPreparedMessages;
        Options = options ?? new AiRequestOptions(
            AiRequestPurpose.Chat,
            new AiRequestProfile(model, tools: false));
        if (image is not null && (Options.Purpose != AiRequestPurpose.Chat || Messages[^1].Role != AiRole.User))
        {
            throw new ArgumentException("An image requires a current user chat message.", nameof(image));
        }

        Image = image;
    }

    public AiProtocol Protocol { get; }

    public Uri Endpoint { get; }

    public SecretReference? ApiKey { get; }

    public string Model { get; }

    public IReadOnlyList<AiMessage> Messages { get; }

    public string ConversationId { get; }

    public string? SystemPrompt { get; }

    public bool StrictPreparedMessages { get; }

    public AiRequestOptions Options { get; }

    public AiImageAttachment? Image { get; }
}

public enum AiErrorCategory
{
    Authentication,
    RateLimited,
    RequestRejected,
    UnsupportedProtocol,
    InvalidResponse,
    Network,
    Cancelled,
    BlockedByLocalPolicy,
    ToolsUnsupported,
}

public sealed class AiServiceException : Exception
{
    public AiServiceException(AiErrorCategory category, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Category = category;
    }

    public AiErrorCategory Category { get; }
}

public interface IAiChatStreamer
{
    IAsyncEnumerable<string> StreamAsync(AiRequest request, CancellationToken cancellationToken);
}

public interface IAiChatPreviewStreamer
{
    // Preview snapshots are provisional. Only a successful return validates the response.
    Task<string> CompleteWithPreviewAsync(
        AiRequest request,
        Action<string> publishPreview,
        CancellationToken cancellationToken);
}
