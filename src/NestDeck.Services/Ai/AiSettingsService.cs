using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using NestDeck.AI;
using NestDeck.Core.AI;
using NestDeck.Core.Security;
using NestDeck.Security;

namespace NestDeck.Services.Ai;

public sealed record AiSettingsSnapshot(
    string BaseAddress,
    string Model,
    AiProtocol Protocol,
    bool HasApiKey,
    bool EnableSshInlineCompletion = false,
    bool Enabled = true,
    string? ReviewModel = null,
    string? InlineTaskModel = null,
    string? CompletionModel = null,
    AiReasoningEffort ReasoningEffort = AiReasoningEffort.ModelDefault,
    int ContextWindow = 1_000_000,
    int MaxOutputTokens = 4096,
    bool EnableInlineTask = true,
    bool EnablePredictNext = false,
    string? Rules = null,
    int PauseEverySteps = 0,
    int MaxToolsPerReply = 25,
    IReadOnlyList<Guid>? InlineExcludedHostIds = null,
    IReadOnlyList<Guid>? CompletionExcludedHostIds = null)
{
    public static AiSettingsSnapshot Empty { get; } = new(
        string.Empty,
        string.Empty,
        AiProtocol.OpenAiChatCompletions,
        false,
        Enabled: false);

    public IReadOnlyList<Guid> InlineExcludedHosts =>
        InlineExcludedHostIds ?? [];

    public IReadOnlyList<Guid> CompletionExcludedHosts =>
        CompletionExcludedHostIds ?? [];
}

public enum AiKeyChange
{
    Keep,
    Replace,
    Clear,
}

public sealed record AiSettingsSaveResult(
    AiSettingsSnapshot Settings,
    bool KeyCleanupFailed);

public sealed partial class AiSettingsService
{
    internal const int MaximumBaseAddressCharacters = 8192;
    internal const int MaximumModelCharacters = 256;

    private const int MetadataVersion = 2;
    private const int MinimumMetadataVersion = 1;
    private const int MaximumMetadataBytes = 64 * 1024;
    private static readonly string[] ServiceTerminalRoutes =
    [
        "/chat/completions",
        "/responses",
        "/messages",
        "/models",
    ];
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        AllowTrailingCommas = false,
        ReadCommentHandling = JsonCommentHandling.Disallow,
        MaxDepth = 8,
        Converters =
        {
            new JsonStringEnumConverter<AiProtocol>(JsonNamingPolicy.CamelCase, allowIntegerValues: false),
            new JsonStringEnumConverter<AiReasoningEffort>(JsonNamingPolicy.CamelCase, allowIntegerValues: false),
        },
    };
    private static readonly AiSettingsJsonContext JsonContext = new(JsonOptions);

    private readonly ISecretStore _secretStore;
    private readonly AiModelCatalogClient _modelCatalog;
    private readonly SensitiveTextRedactor _redactor;
    private readonly SemaphoreSlim _saveGate = new(1, 1);
    private readonly Lock _revisionGate = new();
    private readonly Func<string, string, CancellationToken, Task> _metadataWriter;
    private CancellationTokenSource _configurationRevision = new();

    public AiSettingsService(
        string databasePath,
        ISecretStore secretStore,
        AiModelCatalogClient modelCatalog,
        SensitiveTextRedactor redactor)
        : this(
            databasePath,
            secretStore,
            modelCatalog,
            redactor,
            WriteMetadataFileAsync)
    {
    }

    internal AiSettingsService(
        string databasePath,
        ISecretStore secretStore,
        AiModelCatalogClient modelCatalog,
        SensitiveTextRedactor redactor,
        Func<string, string, CancellationToken, Task> metadataWriter)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        _secretStore = secretStore ?? throw new ArgumentNullException(nameof(secretStore));
        _modelCatalog = modelCatalog ?? throw new ArgumentNullException(nameof(modelCatalog));
        _redactor = redactor ?? throw new ArgumentNullException(nameof(redactor));
        _metadataWriter = metadataWriter ?? throw new ArgumentNullException(nameof(metadataWriter));
        var fullDatabasePath = Path.GetFullPath(databasePath);
        var directory = Path.GetDirectoryName(fullDatabasePath)
            ?? throw new ArgumentException(
                "The AI settings directory is unavailable.",
                nameof(databasePath));
        MetadataFilePath = Path.Combine(directory, "ai-settings.json");
    }

    internal string MetadataFilePath { get; }

    public async Task<AiSettingsSnapshot> LoadAsync(
        CancellationToken cancellationToken = default)
    {
        await _saveGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var loaded = await LoadStateAsync(cancellationToken).ConfigureAwait(false);
            return loaded.Snapshot;
        }
        finally
        {
            _saveGate.Release();
        }
    }

    internal async Task<AiChatSettingsBinding> GetChatSettingsAsync(
        AiRequestPurpose purpose,
        Guid? hostId,
        CancellationToken cancellationToken = default)
    {
        await _saveGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var loaded = await LoadStateAsync(cancellationToken).ConfigureAwait(false);
            if (!loaded.Snapshot.Enabled)
            {
                throw new AiServiceException(
                    AiErrorCategory.Cancelled,
                    "AI is disabled in settings.");
            }

            if (purpose == AiRequestPurpose.Completion &&
                !loaded.Snapshot.EnableSshInlineCompletion)
            {
                throw new AiServiceException(AiErrorCategory.Cancelled, "SSH inline completion is disabled.");
            }

            if (purpose == AiRequestPurpose.Prediction &&
                !loaded.Snapshot.EnablePredictNext)
            {
                throw new AiServiceException(AiErrorCategory.Cancelled, "Next command prediction is disabled.");
            }

            if (purpose == AiRequestPurpose.InlineTask &&
                !loaded.Snapshot.EnableInlineTask)
            {
                throw new AiServiceException(AiErrorCategory.Cancelled, "Inline AI tasks are disabled.");
            }

            if (hostId is { } excludedHost &&
                (purpose == AiRequestPurpose.InlineTask &&
                 loaded.Snapshot.InlineExcludedHosts.Contains(excludedHost) ||
                 purpose is AiRequestPurpose.Completion or AiRequestPurpose.Prediction &&
                 loaded.Snapshot.CompletionExcludedHosts.Contains(excludedHost)))
            {
                throw new AiServiceException(
                    AiErrorCategory.Cancelled,
                    "AI assistance is disabled for this host.");
            }
            if (!Enum.IsDefined(loaded.Snapshot.Protocol))
            {
                throw new AiServiceException(
                    AiErrorCategory.UnsupportedProtocol,
                    "The saved AI protocol does not support chat.");
            }

            var endpoint = ResolveProtocolEndpoint(
                loaded.Snapshot.BaseAddress,
                loaded.Snapshot.Protocol);
            if (loaded.KeyReference is not null &&
                !loaded.Snapshot.HasApiKey)
            {
                throw Authentication("The saved AI API key is unavailable.");
            }

            var keyReference = loaded.Snapshot.HasApiKey
                ? loaded.KeyReference
                : null;
            var model = ResolveRequestModel(
                loaded.Snapshot,
                purpose);
            lock (_revisionGate)
            {
                return new AiChatSettingsBinding(
                    loaded.Snapshot,
                    endpoint,
                    keyReference,
                    _configurationRevision,
                    _configurationRevision.Token,
                    purpose,
                    model,
                    hostId);
            }
        }
        finally
        {
            _saveGate.Release();
        }
    }

    internal async Task<AiChatConfigurationIdentity?> GetChatConfigurationIdentityAsync(
        AiRequestPurpose purpose,
        CancellationToken cancellationToken = default)
    {
        await _saveGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var loaded = await LoadStateAsync(cancellationToken)
                .ConfigureAwait(false);
            if (loaded.Snapshot.BaseAddress.Length == 0 ||
                loaded.Snapshot.Model.Length == 0)
            {
                return null;
            }

            return new AiChatConfigurationIdentity(
                ResolveProtocolEndpoint(
                    loaded.Snapshot.BaseAddress,
                    loaded.Snapshot.Protocol),
                loaded.Snapshot.Protocol,
                ResolveRequestModel(
                    loaded.Snapshot,
                    purpose));
        }
        finally
        {
            _saveGate.Release();
        }
    }

    internal bool IsCurrentChatSettings(AiChatSettingsBinding binding)
    {
        ArgumentNullException.ThrowIfNull(binding);
        lock (_revisionGate)
        {
            return ReferenceEquals(
                       binding.RevisionIdentity,
                       _configurationRevision) &&
                   !binding.RevisionToken.IsCancellationRequested;
        }
    }

    internal async ValueTask<bool> ApiKeyAppearsInAsync(
        SecretReference? reference,
        IEnumerable<string> texts,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(texts);
        if (reference is null)
        {
            return false;
        }

        try
        {
            var keyBytes = await ReadKeyBytesAsync(reference.Value, cancellationToken)
                .ConfigureAwait(false);
            if (keyBytes is null)
            {
                throw Authentication("The saved AI API key is unavailable.");
            }

            try
            {
                foreach (var text in texts)
                {
                    if (ContainsSecret(text, keyBytes))
                    {
                        return true;
                    }

                    string decoded;
                    try
                    {
                        decoded = DecodeForSecretCheck(text);
                    }
                    catch (ArgumentException)
                    {
                        continue;
                    }

                    if (!string.Equals(decoded, text, StringComparison.Ordinal) &&
                        ContainsSecret(decoded, keyBytes))
                    {
                        return true;
                    }
                }

                return false;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(keyBytes);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (AiServiceException)
        {
            throw;
        }
        catch (Exception)
        {
            throw Authentication("The saved AI API key could not be checked.");
        }
    }

    public async Task<AiSettingsSaveResult> SaveAsync(
        string baseAddress,
        string model,
        AiProtocol protocol,
        AiKeyChange keyChange,
        SecretMaterial? replacementKey,
        CancellationToken cancellationToken = default,
        bool? enableSshInlineCompletion = null,
        bool? enablePredictNext = null)
    {
        await _saveGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var current = await LoadStateAsync(cancellationToken).ConfigureAwait(false);
            var edit = new AiSettingsEdit(
                baseAddress,
                model,
                protocol,
                enabled: current.Snapshot.BaseAddress.Length == 0
                    ? true
                    : current.Snapshot.Enabled,
                reviewModel: current.Snapshot.ReviewModel,
                inlineTaskModel: current.Snapshot.InlineTaskModel,
                completionModel: current.Snapshot.CompletionModel,
                reasoningEffort: current.Snapshot.ReasoningEffort,
                contextWindow: current.Snapshot.ContextWindow,
                maxOutputTokens: current.Snapshot.MaxOutputTokens,
                enableInlineTask: current.Snapshot.EnableInlineTask,
                enableSshInlineCompletion: enableSshInlineCompletion ??
                    current.Snapshot.EnableSshInlineCompletion,
                enablePredictNext: enablePredictNext ??
                    current.Snapshot.EnablePredictNext,
                rules: current.Snapshot.Rules,
                pauseEverySteps: current.Snapshot.PauseEverySteps,
                maxToolsPerReply: current.Snapshot.MaxToolsPerReply,
                inlineExcludedHostIds: current.Snapshot.InlineExcludedHosts,
                completionExcludedHostIds: current.Snapshot.CompletionExcludedHosts);
            return await SaveCoreAsync(
                    edit,
                    keyChange,
                    replacementKey,
                    current,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _saveGate.Release();
        }
    }

    public async Task<AiSettingsSaveResult> SaveAsync(
        AiSettingsEdit edit,
        AiKeyChange keyChange,
        SecretMaterial? replacementKey,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(edit);
        await _saveGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var current = await LoadStateAsync(cancellationToken).ConfigureAwait(false);
            return await SaveCoreAsync(
                    edit,
                    keyChange,
                    replacementKey,
                    current,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _saveGate.Release();
        }
    }

    private async Task<AiSettingsSaveResult> SaveCoreAsync(
        AiSettingsEdit edit,
        AiKeyChange keyChange,
        SecretMaterial? replacementKey,
        LoadedSettings current,
        CancellationToken cancellationToken)
    {
        var addDefaultVersion =
            current.Snapshot.BaseAddress.Length == 0 ||
            !string.Equals(
                NormalizeBaseAddress(
                    edit.BaseAddress,
                    addDefaultVersion: false),
                current.Snapshot.BaseAddress,
                StringComparison.Ordinal);
        var draft = ValidateDraft(
            edit.BaseAddress,
            edit.Model,
            edit.Protocol,
            keyChange,
            replacementKey,
            addDefaultVersion);
        await ValidateSecretsAgainstTextAsync(
                    current,
                    draft.BaseAddress,
                    draft.Model,
                    cancellationToken)
                .ConfigureAwait(false);

        if (keyChange == AiKeyChange.Replace)
            {
                ValidateApiKeyNotInText(
                    replacementKey!,
                    draft.BaseAddress,
                    draft.Model);
            }

            Guid? nextKeyId = null;
            SecretReference? nextKeyReference = null;
            if (keyChange == AiKeyChange.Replace)
            {
                nextKeyId = Guid.NewGuid();
                nextKeyReference = CreateKeyReference(
                    draft.KeyBinding,
                    nextKeyId.Value);
            }
            else if (keyChange == AiKeyChange.Keep &&
                     current.Snapshot.HasApiKey &&
                     current.KeyId is Guid existingKeyId &&
                     CanPreserveBinding(current, draft))
            {
                nextKeyId = existingKeyId;
                nextKeyReference = CreateKeyReference(
                    draft.KeyBinding,
                    existingKeyId);
            }

            var stagedKey = false;
            if (keyChange == AiKeyChange.Replace &&
                nextKeyReference is SecretReference stagedReference)
            {
                await StageKeyAsync(
                        stagedReference,
                        replacementKey,
                        cancellationToken)
                    .ConfigureAwait(false);
                stagedKey = true;
            }

            var metadata = new MetadataDocument
            {
                Version = MetadataVersion,
                BaseAddress = draft.BaseAddress,
                Model = draft.Model,
                Protocol = edit.Protocol,
                KeyId = nextKeyId,
                Enabled = edit.Enabled,
                ReviewModel = edit.ReviewModel,
                InlineTaskModel = edit.InlineTaskModel,
                CompletionModel = edit.CompletionModel,
                ReasoningEffort = edit.ReasoningEffort,
                ContextWindow = edit.ContextWindow,
                MaxOutputTokens = edit.MaxOutputTokens,
                EnableInlineTask = edit.EnableInlineTask,
                EnableSshInlineCompletion = edit.EnableSshInlineCompletion,
                EnablePredictNext = edit.EnablePredictNext,
                Rules = edit.Rules,
                PauseEverySteps = edit.PauseEverySteps,
                MaxToolsPerReply = edit.MaxToolsPerReply,
                InlineExcludedHostIds = edit.InlineExcludedHostIds.ToArray(),
                CompletionExcludedHostIds = edit.CompletionExcludedHostIds.ToArray(),
            };

            try
            {
                var json = JsonSerializer.Serialize(metadata, JsonContext.MetadataDocument);
                await _metadataWriter(MetadataFilePath, json, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                var rolledBack = await RollBackStagedKeyAsync(nextKeyReference, stagedKey)
                    .ConfigureAwait(false);
                if (!rolledBack)
                {
                    throw Unavailable(
                        "AI settings could not be saved and the staged key could not be removed.");
                }

                if (exception is OperationCanceledException &&
                    cancellationToken.IsCancellationRequested)
                {
                    ExceptionDispatchInfo.Capture(exception).Throw();
                }

                throw Unavailable("AI settings could not be saved.");
            }

            AdvanceConfigurationRevision();
            var cleanupFailed = false;
            if (current.KeyReference is SecretReference previous &&
                current.Snapshot.HasApiKey &&
                !string.Equals(
                    previous.Value,
                    nextKeyReference?.Value,
                    StringComparison.Ordinal))
            {
                cleanupFailed = !await TryDeleteKeyAsync(previous).ConfigureAwait(false);
            }

            return new AiSettingsSaveResult(
                new AiSettingsSnapshot(
                    draft.BaseAddress,
                    draft.Model,
                    edit.Protocol,
                    nextKeyId is not null,
                    edit.EnableSshInlineCompletion,
                    edit.Enabled,
                    edit.ReviewModel,
                    edit.InlineTaskModel,
                    edit.CompletionModel,
                    edit.ReasoningEffort,
                    edit.ContextWindow,
                    edit.MaxOutputTokens,
                    edit.EnableInlineTask,
                    edit.EnablePredictNext,
                    edit.Rules,
                    edit.PauseEverySteps,
                    edit.MaxToolsPerReply,
                    edit.InlineExcludedHostIds,
                    edit.CompletionExcludedHostIds),
                cleanupFailed);
    }

    public async Task<IReadOnlyList<string>> GetModelsAsync(
        string baseAddress,
        AiProtocol protocol,
        SecretMaterial? draftKey = null,
        CancellationToken cancellationToken = default)
    {
        if (!Enum.IsDefined(protocol))
        {
            throw new ArgumentException("The AI protocol is invalid.", nameof(protocol));
        }

        var rawBaseAddress = NormalizeBaseAddress(
            baseAddress,
            addDefaultVersion: false);
        if (!_redactor.Validate(rawBaseAddress).CanSend)
        {
            throw new ArgumentException(
                "The AI base address contains a secret.",
                nameof(baseAddress));
        }

        Uri modelsEndpoint;
        SecretMaterial? apiKey = null;
        CancellationTokenSource? revisionCancellation = null;
        try
        {
            if (draftKey is not null)
            {
                ValidateApiKey(draftKey);
                ValidateApiKeyNotInText(draftKey, rawBaseAddress, string.Empty);
                try
                {
                    apiKey = draftKey.Copy();
                }
                catch (ObjectDisposedException)
                {
                    throw new ArgumentException(
                        "The draft API key is invalid.",
                        nameof(draftKey));
                }

                await _saveGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    var current = await LoadStateAsync(cancellationToken)
                        .ConfigureAwait(false);
                    var preserveSavedDestination = string.Equals(
                        current.Snapshot.BaseAddress,
                        rawBaseAddress,
                        StringComparison.Ordinal);
                    var normalizedBaseAddress = NormalizeBaseAddress(
                        baseAddress,
                        addDefaultVersion: !preserveSavedDestination);
                    modelsEndpoint = ResolveModelsEndpoint(normalizedBaseAddress);
                }
                finally
                {
                    _saveGate.Release();
                }
            }
            else
            {
                await _saveGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    CancellationToken revisionToken;
                    lock (_revisionGate)
                    {
                        revisionToken = _configurationRevision.Token;
                    }

                    var current = await LoadStateAsync(cancellationToken)
                        .ConfigureAwait(false);
                    var preserveSavedDestination = string.Equals(
                        current.Snapshot.BaseAddress,
                        rawBaseAddress,
                        StringComparison.Ordinal);
                    var normalizedBaseAddress = NormalizeBaseAddress(
                        baseAddress,
                        addDefaultVersion: !preserveSavedDestination);
                    var serviceEndpoint = ResolveProtocolEndpoint(
                        normalizedBaseAddress,
                        protocol);
                    modelsEndpoint = ResolveModelsEndpoint(normalizedBaseAddress);
                    var requestedBinding = CreateBinding(serviceEndpoint, protocol);
                    if (current.KeyReference is not null &&
                        !current.Snapshot.HasApiKey)
                    {
                        throw Authentication(
                            "The saved AI API key is unavailable.");
                    }

                    if (current.KeyReference is SecretReference reference &&
                        string.Equals(
                            current.KeyBinding,
                            requestedBinding,
                            StringComparison.Ordinal))
                    {
                        var keyBytes = await ReadKeyBytesAsync(
                                reference,
                                cancellationToken)
                            .ConfigureAwait(false);
                        if (keyBytes is null)
                        {
                            throw Authentication(
                                "The saved AI API key is unavailable.");
                        }

                        try
                        {
                            EnsureSecretNotInText(
                                keyBytes,
                                rawBaseAddress,
                                string.Empty);
                            apiKey = SecretMaterial.FromUtf8Bytes(keyBytes);
                        }
                        finally
                        {
                            CryptographicOperations.ZeroMemory(keyBytes);
                        }
                    }

                    revisionCancellation = CancellationTokenSource.CreateLinkedTokenSource(
                        cancellationToken,
                        revisionToken);
                }
                finally
                {
                    _saveGate.Release();
                }
            }

            using (revisionCancellation)
            {
                var requestToken = revisionCancellation?.Token ?? cancellationToken;
                try
                {
                    requestToken.ThrowIfCancellationRequested();
                    var models = await _modelCatalog
                        .GetModelsAsync(modelsEndpoint, protocol, apiKey, requestToken)
                        .ConfigureAwait(false);
                    requestToken.ThrowIfCancellationRequested();
                    return models;
                }
                catch (OperationCanceledException)
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }

                    if (revisionCancellation?.IsCancellationRequested == true)
                    {
                        throw new AiServiceException(
                            AiErrorCategory.Cancelled,
                            "The AI configuration changed during model discovery.");
                    }

                    throw;
                }
            }
        }
        finally
        {
            revisionCancellation?.Dispose();
            apiKey?.Dispose();
        }
    }

    private async Task<LoadedSettings> LoadStateAsync(CancellationToken cancellationToken)
    {
        var metadata = await ReadMetadataAsync(cancellationToken).ConfigureAwait(false);
        if (metadata is null)
        {
            return new LoadedSettings(
                AiSettingsSnapshot.Empty,
                null,
                null,
                string.Empty);
        }

        ValidatedSettings settings;
        AiSettingsEdit loadedEdit;
        try
        {
            var protocol = metadata.Protocol
                ?? throw new ArgumentException("The AI protocol is missing.");
            var edit = new AiSettingsEdit(
                metadata.BaseAddress!,
                metadata.Model!,
                protocol,
                enabled: metadata.Enabled,
                reviewModel: metadata.ReviewModel,
                inlineTaskModel: metadata.InlineTaskModel,
                completionModel: metadata.CompletionModel,
                reasoningEffort: metadata.ReasoningEffort,
                contextWindow: metadata.ContextWindow,
                maxOutputTokens: metadata.MaxOutputTokens,
                enableInlineTask: metadata.EnableInlineTask,
                enableSshInlineCompletion: metadata.EnableSshInlineCompletion,
                enablePredictNext: metadata.EnablePredictNext,
                rules: metadata.Rules,
                pauseEverySteps: metadata.PauseEverySteps,
                maxToolsPerReply: metadata.MaxToolsPerReply,
                inlineExcludedHostIds: metadata.InlineExcludedHostIds,
                completionExcludedHostIds: metadata.CompletionExcludedHostIds);
            settings = ValidateAndResolveSettings(
                edit.BaseAddress,
                edit.Model,
                edit.Protocol,
                addDefaultVersion: false);
            loadedEdit = edit;
        }
        catch (ArgumentException)
        {
            throw InvalidMetadata();
        }

        if (metadata.KeyId == Guid.Empty)
        {
            throw InvalidMetadata();
        }

        SecretReference? keyReference = metadata.KeyId is Guid keyId
            ? CreateKeyReference(settings.KeyBinding, keyId)
            : null;
        var hasApiKey = false;
        if (keyReference is SecretReference reference)
        {
            hasApiKey = await ExistsAsync(reference, cancellationToken).ConfigureAwait(false);
            if (hasApiKey)
            {
                var keyBytes = await ReadKeyBytesAsync(reference, cancellationToken)
                    .ConfigureAwait(false);
                if (keyBytes is null)
                {
                    hasApiKey = false;
                }
                else
                {
                    try
                    {
                        try
                        {
                            EnsureSecretNotInText(
                                keyBytes,
                                settings.BaseAddress,
                                settings.Model);
                        }
                        catch (ArgumentException)
                        {
                            throw InvalidMetadata();
                        }
                    }
                    finally
                    {
                        CryptographicOperations.ZeroMemory(keyBytes);
                    }
                }
            }
        }

        return new LoadedSettings(
            new AiSettingsSnapshot(
                settings.BaseAddress,
                settings.Model,
                settings.Protocol,
                hasApiKey,
                loadedEdit.EnableSshInlineCompletion,
                loadedEdit.Enabled,
                loadedEdit.ReviewModel,
                loadedEdit.InlineTaskModel,
                loadedEdit.CompletionModel,
                loadedEdit.ReasoningEffort,
                loadedEdit.ContextWindow,
                loadedEdit.MaxOutputTokens,
                loadedEdit.EnableInlineTask,
                loadedEdit.EnablePredictNext,
                loadedEdit.Rules,
                loadedEdit.PauseEverySteps,
                loadedEdit.MaxToolsPerReply,
                loadedEdit.InlineExcludedHostIds,
                loadedEdit.CompletionExcludedHostIds),
            keyReference,
            metadata.KeyId,
            settings.KeyBinding);
    }

    private async Task<MetadataDocument?> ReadMetadataAsync(
        CancellationToken cancellationToken)
    {
        if (!File.Exists(MetadataFilePath))
        {
            return null;
        }

        try
        {
            var length = new FileInfo(MetadataFilePath).Length;
            if (length is <= 0 or > MaximumMetadataBytes)
            {
                throw InvalidMetadata();
            }

            await using var stream = new FileStream(
                MetadataFilePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 4096,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            var metadata = await JsonSerializer
                .DeserializeAsync(
                    stream,
                    JsonContext.MetadataDocument,
                    cancellationToken)
                .ConfigureAwait(false);
            if (metadata is null ||
                metadata.Version is < MinimumMetadataVersion or > MetadataVersion ||
                string.IsNullOrWhiteSpace(metadata.BaseAddress) ||
                string.IsNullOrWhiteSpace(metadata.Model))
            {
                throw InvalidMetadata();
            }

            return metadata;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (AiServiceException)
        {
            throw;
        }
        catch (Exception)
        {
            throw InvalidMetadata();
        }
    }

    private static async Task WriteMetadataFileAsync(
        string filePath,
        string json,
        CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(filePath)
            ?? throw new InvalidOperationException("The AI settings directory is unavailable.");
        Directory.CreateDirectory(directory);
        var temporaryPath = Path.Combine(
            directory,
            $".{Path.GetFileName(filePath)}.{Guid.NewGuid():N}.tmp");
        var temporaryCreated = false;
        Exception? failure = null;
        try
        {
            await using (var stream = new FileStream(
                             temporaryPath,
                             FileMode.CreateNew,
                             FileAccess.Write,
                             FileShare.None,
                             bufferSize: 4096,
                             FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                temporaryCreated = true;
                var bytes = Encoding.UTF8.GetBytes(json);
                await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temporaryPath, filePath, overwrite: true);
            temporaryCreated = false;
        }
        catch (Exception exception)
        {
            failure = exception;
        }

        if (temporaryCreated)
        {
            try
            {
                File.Delete(temporaryPath);
            }
            catch (Exception cleanupFailure)
            {
                if (failure is null)
                {
                    throw;
                }

                throw new AggregateException(
                    "AI settings could not be saved or cleaned up.",
                    failure,
                    cleanupFailure);
            }
        }

        if (failure is not null)
        {
            ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }

    private async Task ValidateSecretsAgainstTextAsync(
        LoadedSettings current,
        string baseAddress,
        string model,
        CancellationToken cancellationToken)
    {
        if (!current.Snapshot.HasApiKey ||
            current.KeyReference is not SecretReference reference)
        {
            return;
        }

        var previousKey = await ReadKeyBytesAsync(reference, cancellationToken)
            .ConfigureAwait(false);
        if (previousKey is null)
        {
            return;
        }

        try
        {
            EnsureSecretNotInText(previousKey, baseAddress, model);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(previousKey);
        }
    }

    private static void ValidateApiKeyNotInText(
        SecretMaterial replacementKey,
        string baseAddress,
        string model)
    {
        byte[] bytes;
        try
        {
            bytes = replacementKey.CopyBytes();
        }
        catch (ObjectDisposedException)
        {
            throw new ArgumentException(
                "The replacement API key is invalid.",
                nameof(replacementKey));
        }

        try
        {
            EnsureSecretNotInText(bytes, baseAddress, model);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private static void EnsureSecretNotInText(
        ReadOnlySpan<byte> secret,
        string baseAddress,
        string model)
    {
        if (secret.IsEmpty)
        {
            return;
        }

        if (ContainsSecret(baseAddress, secret) ||
            ContainsSecret(DecodeForSecretCheck(baseAddress), secret) ||
            ContainsSecret(model, secret) ||
            ContainsSecret(DecodeForSecretCheck(model), secret))
        {
            throw new ArgumentException(
                "The AI settings must not contain the API key.",
                "baseAddress");
        }
    }

    private static bool ContainsSecret(string text, ReadOnlySpan<byte> secret)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        return bytes.AsSpan().IndexOf(secret) >= 0;
    }

    private static string DecodeForSecretCheck(string value)
    {
        try
        {
            var decoded = value;
            for (var index = 0; index < 2; index++)
            {
                var next = Uri.UnescapeDataString(decoded);
                if (string.Equals(next, decoded, StringComparison.Ordinal))
                {
                    break;
                }

                decoded = next;
            }

            return decoded;
        }
        catch (Exception)
        {
            throw new ArgumentException("The AI settings contain invalid escaping.");
        }
    }

    private ValidatedSettings ValidateDraft(
        string baseAddress,
        string model,
        AiProtocol protocol,
        AiKeyChange keyChange,
        SecretMaterial? replacementKey,
        bool addDefaultVersion)
    {
        if (!Enum.IsDefined(keyChange))
        {
            throw new ArgumentException("The API key change is invalid.", nameof(keyChange));
        }

        if (keyChange == AiKeyChange.Replace)
        {
            if (replacementKey is null)
            {
                throw new ArgumentException(
                    "A replacement API key is required.",
                    nameof(replacementKey));
            }

            ValidateApiKey(replacementKey);
        }
        else if (replacementKey is not null)
        {
            throw new ArgumentException(
                "A replacement key is only valid when replacing the current key.",
                nameof(replacementKey));
        }

        return ValidateAndResolveSettings(
            baseAddress,
            model,
            protocol,
            addDefaultVersion);
    }

    private ValidatedSettings ValidateAndResolveSettings(
        string baseAddress,
        string model,
        AiProtocol protocol,
        bool addDefaultVersion)
    {
        if (!Enum.IsDefined(protocol))
        {
            throw new ArgumentException("The AI protocol is invalid.", nameof(protocol));
        }

        var normalizedBaseAddress = NormalizeBaseAddress(
            baseAddress,
            addDefaultVersion);
        if (!_redactor.Validate(normalizedBaseAddress).CanSend)
        {
            throw new ArgumentException(
                "The AI base address contains a secret.",
                nameof(baseAddress));
        }

        var validatedModel = ValidateModel(model);
        var requestEndpoint = ResolveProtocolEndpoint(normalizedBaseAddress, protocol);
        return new ValidatedSettings(
            normalizedBaseAddress,
            validatedModel,
            protocol,
            CreateBinding(requestEndpoint, protocol));
    }

    public static bool RequiresHttpConfirmation(string baseAddress, string savedBaseAddress)
    {
        var address = NormalizeBaseAddress(baseAddress, addDefaultVersion: false);
        if (address == savedBaseAddress)
        {
            return false;
        }

        var uri = new Uri(address);
        return uri.Scheme == Uri.UriSchemeHttp && !uri.IsLoopback &&
               NormalizeBaseAddress(baseAddress, addDefaultVersion: true) != savedBaseAddress;
    }

    private static string NormalizeBaseAddress(
        string value,
        bool addDefaultVersion)
    {
        if (string.IsNullOrWhiteSpace(value) ||
            value.Length > MaximumBaseAddressCharacters ||
            value.Any(static character => char.IsControl(character) || char.IsWhiteSpace(character)) ||
            value.Contains('?') ||
            value.Contains('#') ||
            ContainsUserInfo(value) ||
            !Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https") ||
            string.IsNullOrWhiteSpace(uri.Host) ||
            uri.UserInfo.Length != 0 ||
            uri.Query.Length != 0 ||
            uri.Fragment.Length != 0)
        {
            throw new ArgumentException(
                "The AI base address is invalid.",
                nameof(value));
        }

        var path = uri.AbsolutePath.TrimEnd('/');
        if (addDefaultVersion &&
            !HasVersionSegment(uri) &&
            !HasTerminalRoute(path))
        {
            path += "/v1";
        }

        var normalizedUri = new UriBuilder(uri)
        {
            Path = path.Length == 0 ? "/" : path,
        }.Uri;
        var baseAddress = normalizedUri.AbsoluteUri.TrimEnd('/');
        if (baseAddress.Length == 0 ||
            baseAddress.Length > MaximumBaseAddressCharacters)
        {
            throw new ArgumentException(
                "The AI base address is invalid.",
                nameof(value));
        }

        return baseAddress;
    }

    private static bool HasVersionSegment(Uri uri)
    {
        foreach (var segment in uri.Segments)
        {
            var value = Uri.UnescapeDataString(segment).Trim('/');
            if (value.Length >= 2 &&
                value[0] == 'v' &&
                value[1] is >= '0' and <= '9')
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasTerminalRoute(string path) =>
        ServiceTerminalRoutes.Any(
            route => path.EndsWith(route, StringComparison.OrdinalIgnoreCase));

    private static Uri ResolveProtocolEndpoint(string baseAddress, AiProtocol protocol)
    {
        var route = protocol switch
        {
            AiProtocol.OpenAiChatCompletions => "/chat/completions",
            AiProtocol.OpenAiResponses => "/responses",
            AiProtocol.AnthropicMessages => "/messages",
            _ => throw new ArgumentException("The AI protocol is invalid.", nameof(protocol)),
        };
        var (prefix, terminalRoute) = SplitTerminalRoute(baseAddress);
        var endpoint = string.Equals(
            terminalRoute,
            route,
            StringComparison.OrdinalIgnoreCase)
            ? baseAddress
            : prefix + route;
        return CreateServiceUri(endpoint);
    }

    private static Uri ResolveModelsEndpoint(string baseAddress)
    {
        var (prefix, terminalRoute) = SplitTerminalRoute(baseAddress);
        var endpoint = string.Equals(
            terminalRoute,
            "/models",
            StringComparison.OrdinalIgnoreCase)
            ? baseAddress
            : prefix + "/models";
        return CreateServiceUri(endpoint);
    }

    private static (string Prefix, string? TerminalRoute) SplitTerminalRoute(
        string baseAddress)
    {
        var uri = new Uri(baseAddress, UriKind.Absolute);
        var path = uri.AbsolutePath.TrimEnd('/');
        foreach (var route in ServiceTerminalRoutes)
        {
            if (!path.EndsWith(route, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            return (baseAddress[..^route.Length].TrimEnd('/'), route);
        }

        return (baseAddress, null);
    }

    private static Uri CreateServiceUri(string value)
    {
        if (value.Length > MaximumBaseAddressCharacters ||
            !Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https") ||
            string.IsNullOrWhiteSpace(uri.Host) ||
            uri.UserInfo.Length != 0 ||
            uri.Query.Length != 0 ||
            uri.Fragment.Length != 0)
        {
            throw new ArgumentException("The AI service address is invalid.");
        }

        return uri;
    }

    private string ValidateModel(string model)
    {
        if (string.IsNullOrWhiteSpace(model) ||
            model.Length > MaximumModelCharacters ||
            model.Any(char.IsControl))
        {
            throw new ArgumentException("The AI model is invalid.", nameof(model));
        }

        var redacted = _redactor.Validate(model);
        if (!redacted.CanSend)
        {
            throw new ArgumentException("The AI model contains a secret.", nameof(model));
        }

        return model;
    }

    private static bool ContainsUserInfo(string value)
    {
        var schemeIndex = value.IndexOf("://", StringComparison.Ordinal);
        if (schemeIndex < 0)
        {
            return false;
        }

        var start = schemeIndex + 3;
        var end = value.IndexOfAny(['/', '\\', '?', '#'], start);
        if (end < 0)
        {
            end = value.Length;
        }

        return value.AsSpan(start, end - start).Contains('@');
    }

    private static void ValidateApiKey(SecretMaterial material)
    {
        var bytes = AiApiKeyFormat.CopyValidated(material, nameof(material));
        CryptographicOperations.ZeroMemory(bytes);
    }

    private static bool CanPreserveBinding(
        LoadedSettings current,
        ValidatedSettings draft) =>
        string.Equals(current.KeyBinding, draft.KeyBinding, StringComparison.Ordinal);

    private static string ResolveRequestModel(
        AiSettingsSnapshot snapshot,
        AiRequestPurpose purpose) =>
        purpose switch
        {
            AiRequestPurpose.Review =>
                snapshot.ReviewModel ?? snapshot.Model,
            AiRequestPurpose.InlineTask =>
                snapshot.InlineTaskModel ?? snapshot.Model,
            AiRequestPurpose.Completion or AiRequestPurpose.Prediction =>
                snapshot.CompletionModel ?? snapshot.Model,
            _ => snapshot.Model,
        };

    private string CreateBinding(
        Uri requestEndpoint,
        AiProtocol protocol) =>
        string.Join(
            '\n',
            MetadataFilePath,
            requestEndpoint.AbsoluteUri,
            ((int)protocol).ToString(System.Globalization.CultureInfo.InvariantCulture));

    private static SecretReference CreateKeyReference(
        string binding,
        Guid keyId)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(binding));
        return new SecretReference(
            $"ai/settings/{Convert.ToHexString(hash).ToLowerInvariant()}/key/{keyId:N}");
    }

    private async Task StageKeyAsync(
        SecretReference reference,
        SecretMaterial? replacementKey,
        CancellationToken cancellationToken)
    {
        try
        {
            var bytes = replacementKey!.CopyBytes();
            try
            {
                using var material = SecretMaterial.FromUtf8Bytes(bytes);
                await _secretStore.SaveAsync(reference, material, cancellationToken)
                    .ConfigureAwait(false);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(bytes);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (!await TryDeleteKeyAsync(reference).ConfigureAwait(false))
            {
                throw SafeSecretStoreException(
                    SecretStoreError.Delete,
                    "The staged AI API key could not be removed.");
            }

            throw;
        }
        catch (Exception exception)
        {
            if (!await TryDeleteKeyAsync(reference).ConfigureAwait(false))
            {
                throw SafeSecretStoreException(
                    SecretStoreError.Delete,
                    "The staged AI API key could not be removed.");
            }

            if (exception is SecretStoreException secretStoreException)
            {
                throw SafeSecretStoreException(
                    secretStoreException.Error,
                    "The AI API key could not be saved.");
            }

            throw SafeSecretStoreException(
                SecretStoreError.Write,
                "The AI API key could not be saved.");
        }
    }

    private async ValueTask<bool> ExistsAsync(
        SecretReference reference,
        CancellationToken cancellationToken)
    {
        try
        {
            return await _secretStore.ExistsAsync(reference, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (SecretStoreException exception)
        {
            throw SafeSecretStoreException(
                exception.Error,
                "The AI API key could not be read.");
        }
        catch (Exception)
        {
            throw SafeSecretStoreException(
                SecretStoreError.Read,
                "The AI API key could not be read.");
        }
    }

    private async ValueTask<byte[]?> ReadKeyBytesAsync(
        SecretReference reference,
        CancellationToken cancellationToken)
    {
        SecretMaterial? material = null;
        try
        {
            material = await _secretStore.ResolveAsync(reference, cancellationToken)
                .ConfigureAwait(false);
            return material?.CopyBytes();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (SecretStoreException exception)
        {
            throw SafeSecretStoreException(
                exception.Error,
                "The AI API key could not be read.");
        }
        catch (Exception)
        {
            throw SafeSecretStoreException(
                SecretStoreError.Read,
                "The AI API key could not be read.");
        }
        finally
        {
            material?.Dispose();
        }
    }

    private async Task<bool> RollBackStagedKeyAsync(
        SecretReference? reference,
        bool staged)
    {
        if (!staged)
        {
            return true;
        }

        return reference is SecretReference value &&
               await TryDeleteKeyAsync(value).ConfigureAwait(false);
    }

    private async Task<bool> TryDeleteKeyAsync(SecretReference reference)
    {
        try
        {
            await _secretStore.DeleteAsync(reference, CancellationToken.None)
                .ConfigureAwait(false);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private void AdvanceConfigurationRevision()
    {
        CancellationTokenSource previous;
        lock (_revisionGate)
        {
            previous = _configurationRevision;
            _configurationRevision = new CancellationTokenSource();
        }

        previous.Cancel();
        previous.Dispose();
    }

    private static SecretStoreException SafeSecretStoreException(
        SecretStoreError error,
        string message) =>
        new(error, message);

    private static AiServiceException InvalidMetadata() =>
        Unavailable("AI settings are invalid.");

    private static AiServiceException Authentication(string message) =>
        new(AiErrorCategory.Authentication, message);

    private static AiServiceException Unavailable(string message) =>
        new(AiErrorCategory.BlockedByLocalPolicy, message);

    private sealed class MetadataDocument
    {
        public int Version { get; init; }

        public string? BaseAddress { get; init; }

        public string? Model { get; init; }

        public AiProtocol? Protocol { get; init; }

        public Guid? KeyId { get; init; }

        public bool EnableSshInlineCompletion { get; init; }

        public bool Enabled { get; init; }

        public string? ReviewModel { get; init; }

        public string? InlineTaskModel { get; init; }

        public string? CompletionModel { get; init; }

        public AiReasoningEffort ReasoningEffort { get; init; } =
            AiReasoningEffort.ModelDefault;

        public int ContextWindow { get; init; } = 1_000_000;

        public int MaxOutputTokens { get; init; } = 4096;

        public bool EnableInlineTask { get; init; } = true;

        public bool EnablePredictNext { get; init; }

        public string? Rules { get; init; }

        public int PauseEverySteps { get; init; }

        public int MaxToolsPerReply { get; init; } = 25;

        public IReadOnlyList<Guid>? InlineExcludedHostIds { get; init; }

        public IReadOnlyList<Guid>? CompletionExcludedHostIds { get; init; }
    }

    private sealed record ValidatedSettings(
        string BaseAddress,
        string Model,
        AiProtocol Protocol,
        string KeyBinding);

    private sealed record LoadedSettings(
        AiSettingsSnapshot Snapshot,
        SecretReference? KeyReference,
        Guid? KeyId,
        string KeyBinding);

    internal sealed record AiChatSettingsBinding(
        AiSettingsSnapshot Snapshot,
        Uri Endpoint,
        SecretReference? ApiKey,
        object RevisionIdentity,
        CancellationToken RevisionToken,
        AiRequestPurpose Purpose,
        string Model,
        Guid? HostId);

    internal sealed record AiChatConfigurationIdentity(
        Uri Endpoint,
        AiProtocol Protocol,
        string Model);
}
