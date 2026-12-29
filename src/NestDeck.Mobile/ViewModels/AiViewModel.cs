using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using NestDeck.Core.AI;
using NestDeck.Core.Hosts;
using NestDeck.Core.Security;
using NestDeck.Mobile.Platform;
using NestDeck.Mobile.Services;
using NestDeck.Services.Ai;

namespace NestDeck.Mobile.ViewModels;

public sealed partial class AiViewModel : ObservableObject
{
    private readonly IAiChatService _chat;
    private readonly AiSettingsService _settings;
    private readonly IAiConversationHistoryService _history;
    private readonly MobileSessionManager _sessions;
    private readonly IMobilePlatform _platform;
    private readonly List<AiMessage> _conversation = [];
    private readonly List<AiHistoryItem> _allHistoryItems = [];
    private AiSettingsSnapshot _snapshot = AiSettingsSnapshot.Empty;
    private CancellationTokenSource? _sendCancellation;
    private CancellationTokenSource? _modelsCancellation;
    private bool _isApplyingConfig;
    private Guid _conversationId = Guid.NewGuid();
    private int _contextIndex = -1;

    public AiViewModel(
        IAiChatService chat,
        AiSettingsService settings,
        IAiConversationHistoryService history,
        MobileSessionManager sessions,
        IMobilePlatform platform)
    {
        _chat = chat;
        _settings = settings;
        _history = history;
        _sessions = sessions;
        _platform = platform;
        _sessions.Active.CollectionChanged += (_, _) => RefreshContext();
    }

    public ObservableCollection<AiMessageItem> Messages { get; } = [];

    public ObservableCollection<AiHistoryItem> HistoryItems { get; } = [];

    public IReadOnlyList<string> QuickPrompts { get; } =
    [
        "检查服务状态",
        "分析最近日志",
        "给出排查命令",
    ];

    public Func<Task>? OpenHostsRequested { get; set; }

    public Func<MobileSessionRecord, Task>? OpenSessionRequested { get; set; }

    public HostProfile? ContextHost { get; private set; }

    [ObservableProperty]
    private string _contextName = "未选择主机";

    [ObservableProperty]
    private string _contextDetail = "连接 SSH 或 RDP 后自动带入上下文";

    [ObservableProperty]
    private string _draft = string.Empty;

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    private string _errorText = string.Empty;

    [ObservableProperty]
    private bool _hasMessages;

    [ObservableProperty]
    private bool _isHistoryOpen;

    [ObservableProperty]
    private bool _isConfigOpen;

    [ObservableProperty]
    private string _configBaseAddress = string.Empty;

    [ObservableProperty]
    private IReadOnlyList<string> _availableModels = [];

    [ObservableProperty]
    private string? _configModel;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSelectModel))]
    [NotifyPropertyChangedFor(nameof(CanFetchModels))]
    [NotifyPropertyChangedFor(nameof(FetchModelsButtonText))]
    [NotifyPropertyChangedFor(nameof(ConfigModelPlaceholder))]
    private bool _isFetchingModels;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasConfigModelStatus))]
    private string _configModelStatus = string.Empty;

    [ObservableProperty]
    private bool _isConfigModelError;

    [ObservableProperty]
    private int _configProtocolIndex;

    [ObservableProperty]
    private string _configApiKey = string.Empty;

    [ObservableProperty]
    private string _configStatus = "尚未配置";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasConfigError))]
    private string _configError = string.Empty;

    [ObservableProperty]
    private string _historyTitle = "对话历史";

    [ObservableProperty]
    private int _historyFilterIndex;

    partial void OnHistoryFilterIndexChanged(int value)
    {
        ApplyHistoryFilter();
    }

    partial void OnConfigBaseAddressChanged(string value)
    {
        if (_isApplyingConfig)
        {
            return;
        }

        InvalidateConfigModels();
    }

    partial void OnConfigProtocolIndexChanged(int value)
    {
        if (_isApplyingConfig)
        {
            return;
        }

        InvalidateConfigModels();
    }

    partial void OnConfigApiKeyChanged(string value)
    {
        if (_isApplyingConfig)
        {
            return;
        }

        InvalidateConfigModels();
    }

    partial void OnConfigModelChanged(string? value)
    {
        if (_isApplyingConfig)
        {
            return;
        }

        ConfigError = string.Empty;
    }

    public bool HasError => !string.IsNullOrWhiteSpace(ErrorText);

    public bool HasHistory => HistoryItems.Count > 0;

    public bool HasConfigError => !string.IsNullOrWhiteSpace(ConfigError);

    public bool HasConfigModelStatus => !string.IsNullOrWhiteSpace(ConfigModelStatus);

    public bool CanSelectModel => !IsFetchingModels && AvailableModels.Count > 0;

    public bool CanFetchModels =>
        !IsFetchingModels &&
        !string.IsNullOrWhiteSpace(MobileInputSanitizer.StripNulls(ConfigBaseAddress).Trim());

    public string FetchModelsButtonText => IsFetchingModels ? "获取中" : "获取模型";

    public string ConfigModelPlaceholder
    {
        get
        {
            if (IsFetchingModels)
            {
                return "正在获取模型";
            }

            if (!HasConfigDestinationChanges && !string.IsNullOrWhiteSpace(_snapshot.Model))
            {
                return _snapshot.Model;
            }

            return AvailableModels.Count > 0 ? "选择模型" : "请先获取模型";
        }
    }

    public bool HasNoHistory => !HasHistory;

    public bool IsContextBound => ContextHost is not null;

    public async Task LoadAsync()
    {
        try
        {
            _snapshot = await Task.Run(() => _settings.LoadAsync()).ConfigureAwait(true);
            ApplySnapshot();
            RefreshContext();
        }
        catch (Exception exception)
        {
            ErrorText = exception.Message;
        }
    }

    public async Task SendAsync()
    {
        var draft = MobileInputSanitizer.StripNulls(Draft).Trim();
        if (draft.Length == 0 || IsBusy)
        {
            return;
        }

        if (!IsConfigured())
        {
            ErrorText = "请先配置 AI 模型和接口地址";
            OpenConfig();
            return;
        }

        ErrorText = string.Empty;
        IsBusy = true;
        Draft = string.Empty;
        _sendCancellation?.Dispose();
        var turnCancellation = new CancellationTokenSource();
        _sendCancellation = turnCancellation;
        var cancellationToken = turnCancellation.Token;
        var turnConversationId = _conversationId;
        AiMessageItem? assistant = null;
        try
        {
            var preview = await _chat
                .PrepareAsync(turnConversationId, ContextHost, draft, cancellationToken)
                .ConfigureAwait(true);
            var user = new AiMessageItem("你", preview.LocalText, isUser: true);
            Messages.Add(user);
            assistant = new AiMessageItem("NestDeck AI", string.Empty, isUser: false)
            {
                IsStreaming = true,
            };
            Messages.Add(assistant);
            HasMessages = true;
            var earlier = _conversation.ToArray();
            string? pendingPreview = null;
            var previewScheduled = 0;
            void PublishPreview(string text)
            {
                Interlocked.Exchange(ref pendingPreview, text);
                if (Interlocked.CompareExchange(ref previewScheduled, 1, 0) != 0)
                {
                    return;
                }

                Dispatcher.UIThread.Post(() =>
                {
                    try
                    {
                        if (!cancellationToken.IsCancellationRequested &&
                            Interlocked.Exchange(ref pendingPreview, null) is { } latest &&
                            assistant is { IsStreaming: true })
                        {
                            assistant.Text = latest;
                        }
                    }
                    finally
                    {
                        Interlocked.Exchange(ref previewScheduled, 0);
                    }
                }, DispatcherPriority.Background);
            }

            var response = await _chat
                .SendWithPreviewAsync(
                    preview,
                    earlier,
                    PublishPreview,
                    cancellationToken)
                .ConfigureAwait(true);
            cancellationToken.ThrowIfCancellationRequested();
            if (_conversationId != turnConversationId)
            {
                return;
            }

            if (string.IsNullOrWhiteSpace(response))
            {
                throw new AiServiceException(AiErrorCategory.InvalidResponse, "AI 返回内容为空");
            }

            assistant.Text = response;
            assistant.IsStreaming = false;
            _conversation.Add(new AiMessage(AiRole.User, preview.LocalText));
            _conversation.Add(new AiMessage(AiRole.Assistant, response));
            await SaveHistoryAsync(preview.LocalText).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            if (assistant is not null)
            {
                assistant.IsStreaming = false;
                if (string.IsNullOrEmpty(assistant.Text))
                {
                    assistant.Text = "已停止生成";
                }
            }
        }
        catch (AiServiceException cancelledException) when (
            cancelledException.Category == AiErrorCategory.Cancelled &&
            cancellationToken.IsCancellationRequested)
        {
            if (assistant is not null)
            {
                assistant.IsStreaming = false;
                if (string.IsNullOrEmpty(assistant.Text))
                {
                    assistant.Text = "已停止生成";
                }
            }
        }
        catch (Exception exception)
        {
            var message = FormatAiError(exception);
            ErrorText = message;
            if (assistant is not null)
            {
                assistant.IsStreaming = false;
                if (string.IsNullOrEmpty(assistant.Text))
                {
                    assistant.Text = message;
                }
            }
        }
        finally
        {
            if (ReferenceEquals(_sendCancellation, turnCancellation))
            {
                IsBusy = false;
            }
        }
    }

    public async Task SendQuickAsync(string prompt)
    {
        Draft = prompt;
        await SendAsync();
    }

    public void Stop()
    {
        _sendCancellation?.Cancel();
    }

    public void NewConversation()
    {
        _sendCancellation?.Cancel();
        _chat.ForgetConversation(_conversationId);
        _conversation.Clear();
        Messages.Clear();
        HasMessages = false;
        ErrorText = string.Empty;
        _conversationId = Guid.NewGuid();
    }

    public async Task OpenHistoryAsync()
    {
        try
        {
            var summaries = await _history.ListAsync().ConfigureAwait(true);
            _allHistoryItems.Clear();
            HistoryItems.Clear();
            foreach (var summary in summaries)
            {
                _allHistoryItems.Add(new AiHistoryItem(summary));
            }

            ApplyHistoryFilter();
            IsHistoryOpen = true;
        }
        catch (Exception exception)
        {
            ErrorText = exception.Message;
        }
    }

    public void CloseHistory()
    {
        IsHistoryOpen = false;
    }

    public async Task OpenConversationAsync(AiHistoryItem item)
    {
        try
        {
            var transcript = await _history.GetAsync(item.Id).ConfigureAwait(true);
            if (transcript is null)
            {
                return;
            }

            _sendCancellation?.Cancel();
            if (_conversationId != item.Id)
            {
                _chat.ForgetConversation(_conversationId);
            }

            _conversation.Clear();
            _conversation.AddRange(transcript.Messages);
            Messages.Clear();
            foreach (var message in transcript.Messages)
            {
                Messages.Add(new AiMessageItem(
                    message.Role == AiRole.User ? "你" : "NestDeck AI",
                    message.Content,
                    message.Role == AiRole.User));
            }

            _conversationId = item.Id;
            HasMessages = Messages.Count > 0;
            IsHistoryOpen = false;
            OnPropertyChanged(nameof(HasHistory));
        }
        catch (Exception exception)
        {
            ErrorText = exception.Message;
        }
    }

    public async Task DeleteHistoryAsync(AiHistoryItem item)
    {
        var confirmed = await MobileHost
            .ConfirmAsync("删除对话", $"将删除 {item.Title}")
            .ConfigureAwait(true);
        if (!confirmed)
        {
            return;
        }

        try
        {
            await _history.DeleteAsync(item.Id).ConfigureAwait(true);
            _chat.ForgetConversation(item.Id);
            _allHistoryItems.Remove(item);
            HistoryItems.Remove(item);
            HistoryTitle = $"对话历史 {HistoryItems.Count}";
            OnPropertyChanged(nameof(HasHistory));
            OnPropertyChanged(nameof(HasNoHistory));
            if (item.Id == _conversationId)
            {
                NewConversation();
            }
        }
        catch (Exception exception)
        {
            ErrorText = exception.Message;
        }
    }

    public void OpenConfig()
    {
        CancelModelFetch();
        _isApplyingConfig = true;
        try
        {
            ConfigBaseAddress = _snapshot.BaseAddress;
            ConfigProtocolIndex = _snapshot.Protocol switch
            {
                AiProtocol.OpenAiResponses => 1,
                AiProtocol.AnthropicMessages => 2,
                _ => 0,
            };
            ConfigApiKey = string.Empty;
            AvailableModels = [];
            ConfigModel = null;
            ConfigModelStatus = string.Empty;
            IsConfigModelError = false;
            ConfigError = string.Empty;
            ConfigStatus = _snapshot.HasApiKey ? "API 密钥已安全保存" : "尚未保存 API 密钥";
        }
        finally
        {
            _isApplyingConfig = false;
        }

        NotifyConfigModelStateChanged();
        IsConfigOpen = true;
    }

    public void CloseConfig()
    {
        CancelModelFetch();
        _isApplyingConfig = true;
        try
        {
            ConfigApiKey = string.Empty;
            AvailableModels = [];
            ConfigModel = null;
            ConfigModelStatus = string.Empty;
            IsConfigModelError = false;
            ConfigError = string.Empty;
        }
        finally
        {
            _isApplyingConfig = false;
        }

        NotifyConfigModelStateChanged();
        IsConfigOpen = false;
    }

    public async Task FetchModelsAsync()
    {
        if (IsFetchingModels)
        {
            return;
        }

        ConfigError = string.Empty;
        var baseAddress = MobileInputSanitizer.StripNulls(ConfigBaseAddress).Trim();
        var apiKey = MobileInputSanitizer.StripNulls(ConfigApiKey).Trim();
        if (!TryValidateConfigEndpoint(baseAddress, out var uri, out var endpointError))
        {
            SetModelStatus(endpointError, isError: true);
            return;
        }

        var protocol = SelectedConfigProtocol;
        var providerChanged = IsConfigProviderChanged(baseAddress, protocol);
        var hasReplacement = !string.IsNullOrWhiteSpace(apiKey);
        if (!hasReplacement && _snapshot.HasApiKey && providerChanged && !uri.IsLoopback)
        {
            SetModelStatus("切换接口地址或协议后请重新填写 API 密钥", isError: true);
            return;
        }

        CancelModelFetch();
        _isApplyingConfig = true;
        try
        {
            AvailableModels = [];
            ConfigModel = null;
        }
        finally
        {
            _isApplyingConfig = false;
        }

        ConfigModelStatus = string.Empty;
        IsConfigModelError = false;
        var fetchCancellation = new CancellationTokenSource();
        _modelsCancellation = fetchCancellation;
        IsFetchingModels = true;
        NotifyConfigModelStateChanged();
        SecretMaterial? draftSecret = null;
        try
        {
            if (hasReplacement)
            {
                draftSecret = SecretMaterial.FromString(apiKey);
            }

            var models = await _settings
                .GetModelsAsync(baseAddress, protocol, draftSecret, fetchCancellation.Token)
                .ConfigureAwait(true);
            if (!ReferenceEquals(_modelsCancellation, fetchCancellation) ||
                fetchCancellation.IsCancellationRequested)
            {
                return;
            }

            _isApplyingConfig = true;
            try
            {
                AvailableModels = models.ToArray();
                if (!HasConfigDestinationChanges &&
                    !string.IsNullOrWhiteSpace(_snapshot.Model) &&
                    AvailableModels.Contains(_snapshot.Model, StringComparer.Ordinal))
                {
                    ConfigModel = _snapshot.Model;
                }
                else if (AvailableModels.Count == 1)
                {
                    ConfigModel = AvailableModels[0];
                }
                else
                {
                    ConfigModel = null;
                }
            }
            finally
            {
                _isApplyingConfig = false;
            }

            if (AvailableModels.Count == 0)
            {
                SetModelStatus("接口未返回可用模型", isError: true);
            }
            else
            {
                SetModelStatus($"已获取 {AvailableModels.Count} 个模型", isError: false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (AiServiceException cancelled) when (
            cancelled.Category == AiErrorCategory.Cancelled &&
            fetchCancellation.IsCancellationRequested)
        {
        }
        catch (AiServiceException authException) when (
            authException.Category == AiErrorCategory.Authentication &&
            !hasReplacement &&
            !_snapshot.HasApiKey)
        {
            if (ReferenceEquals(_modelsCancellation, fetchCancellation))
            {
                SetModelStatus("请填写有效的 API 密钥", isError: true);
            }
        }
        catch (Exception exception)
        {
            if (ReferenceEquals(_modelsCancellation, fetchCancellation))
            {
                SetModelStatus(FormatAiError(exception), isError: true);
            }
        }
        finally
        {
            draftSecret?.Dispose();
            if (ReferenceEquals(_modelsCancellation, fetchCancellation))
            {
                _modelsCancellation = null;
                IsFetchingModels = false;
            }

            fetchCancellation.Dispose();
            NotifyConfigModelStateChanged();
        }
    }

    public async Task SaveConfigAsync()
    {
        if (IsFetchingModels)
        {
            return;
        }

        ConfigError = string.Empty;
        var baseAddress = MobileInputSanitizer.StripNulls(ConfigBaseAddress).Trim();
        var apiKey = MobileInputSanitizer.StripNulls(ConfigApiKey).Trim();
        if (!TryValidateConfigEndpoint(baseAddress, out var uri, out var endpointError))
        {
            ConfigError = endpointError;
            return;
        }

        var protocol = SelectedConfigProtocol;
        var providerChanged = IsConfigProviderChanged(baseAddress, protocol);
        var hasReplacement = !string.IsNullOrWhiteSpace(apiKey);
        if (!hasReplacement && _snapshot.HasApiKey && providerChanged && !uri.IsLoopback)
        {
            ConfigError = "切换接口地址或协议后请重新填写 API 密钥";
            return;
        }

        var selectedModel = MobileInputSanitizer.StripNulls(ConfigModel ?? string.Empty).Trim();
        var hasValidChoice = selectedModel.Length > 0 &&
                             AvailableModels.Contains(selectedModel, StringComparer.Ordinal);
        var model = hasValidChoice
            ? selectedModel
            : !HasConfigDestinationChanges && !string.IsNullOrWhiteSpace(_snapshot.Model)
                ? _snapshot.Model
                : string.Empty;
        if (string.IsNullOrWhiteSpace(model))
        {
            ConfigError = AvailableModels.Count == 0
                ? "请先获取并选择模型"
                : "请选择模型";
            return;
        }

        SecretMaterial? secret = null;
        try
        {
            if (AiSettingsService.RequiresHttpConfirmation(baseAddress, _snapshot.BaseAddress) &&
                !await MobileHost.ConfirmAsync("使用未加密的 HTTP 连接？", "API 密钥和对话内容将通过网络明文传输。确定保存吗？"))
            {
                return;
            }

            if (hasReplacement)
            {
                secret = SecretMaterial.FromString(apiKey);
            }

            var edit = new AiSettingsEdit(
                baseAddress,
                model,
                protocol,
                enabled: true,
                providerChanged ? null : _snapshot.ReviewModel,
                providerChanged ? null : _snapshot.InlineTaskModel,
                providerChanged ? null : _snapshot.CompletionModel,
                _snapshot.ReasoningEffort,
                _snapshot.ContextWindow,
                _snapshot.MaxOutputTokens,
                _snapshot.EnableInlineTask,
                _snapshot.EnableSshInlineCompletion,
                _snapshot.EnablePredictNext,
                _snapshot.Rules,
                _snapshot.PauseEverySteps,
                _snapshot.MaxToolsPerReply,
                _snapshot.InlineExcludedHostIds,
                _snapshot.CompletionExcludedHostIds);
            var result = await _settings
                .SaveAsync(
                    edit,
                    hasReplacement ? AiKeyChange.Replace : AiKeyChange.Keep,
                    secret)
                .ConfigureAwait(true);
            _sendCancellation?.Cancel();
            _chat.ForgetConversation(_conversationId);
            _snapshot = result.Settings;
            ApplySnapshot();
            ErrorText = string.Empty;
            CloseConfig();
        }
        catch (Exception exception)
        {
            ConfigError = FormatAiError(exception);
        }
        finally
        {
            secret?.Dispose();
        }
    }

    private AiProtocol SelectedConfigProtocol => ConfigProtocolIndex switch
    {
        1 => AiProtocol.OpenAiResponses,
        2 => AiProtocol.AnthropicMessages,
        _ => AiProtocol.OpenAiChatCompletions,
    };

    private bool HasConfigDestinationChanges =>
        IsConfigProviderChanged(
            MobileInputSanitizer.StripNulls(ConfigBaseAddress).Trim(),
            SelectedConfigProtocol) ||
        !string.IsNullOrWhiteSpace(MobileInputSanitizer.StripNulls(ConfigApiKey).Trim());

    private bool IsConfigProviderChanged(string baseAddress, AiProtocol protocol) =>
        protocol != _snapshot.Protocol ||
        !string.Equals(
            baseAddress.TrimEnd('/'),
            _snapshot.BaseAddress.TrimEnd('/'),
            StringComparison.OrdinalIgnoreCase);

    private static bool TryValidateConfigEndpoint(
        string baseAddress,
        out Uri uri,
        out string error)
    {
        if (!Uri.TryCreate(baseAddress, UriKind.Absolute, out var parsed) ||
            parsed.Scheme is not ("http" or "https") ||
            string.IsNullOrWhiteSpace(parsed.Host) ||
            parsed.UserInfo.Length != 0 ||
            parsed.Query.Length != 0 ||
            parsed.Fragment.Length != 0)
        {
            uri = null!;
            error = "请填写有效的接口地址";
            return false;
        }

        uri = parsed;
        error = string.Empty;
        return true;
    }

    private void InvalidateConfigModels()
    {
        CancelModelFetch();
        _isApplyingConfig = true;
        try
        {
            AvailableModels = [];
            ConfigModel = null;
            ConfigModelStatus = string.Empty;
            IsConfigModelError = false;
            ConfigError = string.Empty;
        }
        finally
        {
            _isApplyingConfig = false;
        }

        NotifyConfigModelStateChanged();
    }

    private void CancelModelFetch()
    {
        var current = _modelsCancellation;
        if (current is null)
        {
            return;
        }

        _modelsCancellation = null;
        IsFetchingModels = false;
        try
        {
            current.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void SetModelStatus(string message, bool isError)
    {
        IsConfigModelError = isError;
        ConfigModelStatus = message;
    }

    private void NotifyConfigModelStateChanged()
    {
        OnPropertyChanged(nameof(CanFetchModels));
        OnPropertyChanged(nameof(CanSelectModel));
        OnPropertyChanged(nameof(ConfigModelPlaceholder));
        OnPropertyChanged(nameof(FetchModelsButtonText));
    }

    public void SelectContextHost(HostProfile host)
    {
        ArgumentNullException.ThrowIfNull(host);
        for (var index = 0; index < _sessions.Active.Count; index++)
        {
            if (_sessions.Active[index].Host.Id == host.Id)
            {
                _contextIndex = index;
                RefreshContext();
                return;
            }
        }

        RefreshContext();
    }

    public async Task ReturnToContextSessionAsync()
    {
        if (ContextHost is not { } host || OpenSessionRequested is not { } openSession)
        {
            return;
        }

        var record = _sessions.Active.FirstOrDefault(item => item.Host.Id == host.Id)
            ?? _sessions.Active.FirstOrDefault();
        if (record is not null)
        {
            await openSession(record).ConfigureAwait(true);
        }
    }

    public async Task SwitchContextAsync()
    {
        if (_sessions.Active.Count == 0)
        {
            ErrorText = "先连接一个 SSH 或 RDP 会话";
            if (OpenHostsRequested is { } openHosts)
            {
                await openHosts().ConfigureAwait(true);
            }

            return;
        }

        _contextIndex = (_contextIndex + 1) % _sessions.Active.Count;
        RefreshContext();
    }

    private void RefreshContext()
    {
        if (_sessions.Active.Count == 0)
        {
            _contextIndex = -1;
            ContextHost = null;
            ContextName = "未选择主机";
            ContextDetail = "连接 SSH 或 RDP 后自动带入上下文";
            OnPropertyChanged(nameof(IsContextBound));
            return;
        }

        if (_contextIndex < 0 || _contextIndex >= _sessions.Active.Count)
        {
            _contextIndex = 0;
        }

        var record = _sessions.Active[_contextIndex];
        ContextHost = record.Host;
        ContextName = record.Host.Name;
        ContextDetail = $"{record.ProtocolLabel} 当前会话";
        OnPropertyChanged(nameof(IsContextBound));
    }

    private async Task SaveHistoryAsync(string firstMessage)
    {
        try
        {
            var title = firstMessage.Length > 40
                ? firstMessage[..40]
                : firstMessage;
            var activeRecord = ContextHost is null
                ? null
                : _sessions.Active.FirstOrDefault(item => item.Host.Id == ContextHost.Id);
            var summary = new AiHistorySummary(
                _conversationId,
                activeRecord?.Id,
                ContextHost?.Id,
                ContextHost?.Protocol,
                string.IsNullOrWhiteSpace(title) ? "新对话" : title,
                DateTimeOffset.UtcNow);
            await _history
                .SaveAsync(new AiHistoryTranscript(summary, _conversation.ToArray()))
                .ConfigureAwait(true);
        }
        catch (Exception exception)
        {
            ErrorText = $"对话已发送，历史保存失败 {exception.Message}";
        }
    }

    private void ApplySnapshot()
    {
        ConfigStatus = _snapshot.Enabled && !string.IsNullOrWhiteSpace(_snapshot.Model)
            ? $"{_snapshot.Model}"
            : "尚未配置";
    }

    private bool IsConfigured()
    {
        return _snapshot.Enabled &&
               !string.IsNullOrWhiteSpace(_snapshot.BaseAddress) &&
               !string.IsNullOrWhiteSpace(_snapshot.Model);
    }

    private void ApplyHistoryFilter()
    {
        HistoryItems.Clear();
        foreach (var item in _allHistoryItems)
        {
            if (HistoryFilterIndex == 1 &&
                (ContextHost is null || item.Summary.HostId != ContextHost.Id))
            {
                continue;
            }

            HistoryItems.Add(item);
        }

        HistoryTitle = $"对话历史 {HistoryItems.Count}";
        OnPropertyChanged(nameof(HasHistory));
        OnPropertyChanged(nameof(HasNoHistory));
    }

    private static string FormatAiError(Exception exception)
    {
        return exception switch
        {
            AiServiceException { Category: AiErrorCategory.Authentication } => "API 密钥验证失败",
            AiServiceException { Category: AiErrorCategory.RateLimited } => "请求过于频繁，请稍后再试",
            AiServiceException { Category: AiErrorCategory.RequestRejected } => "服务商拒绝了本次请求，请检查模型与协议",
            AiServiceException { Category: AiErrorCategory.UnsupportedProtocol } => "当前接口不支持所选协议",
            AiServiceException { Category: AiErrorCategory.InvalidResponse } => "接口返回格式无效或内容为空",
            AiServiceException { Category: AiErrorCategory.Network } => "网络连接失败或请求超时",
            AiServiceException { Category: AiErrorCategory.BlockedByLocalPolicy } => "请求因安全策略被拦截",
            ArgumentException { Message: var msg } when msg.Contains("API key", StringComparison.OrdinalIgnoreCase) =>
                "API 密钥格式无效",
            ArgumentException { Message: var msg } when msg.Contains("address", StringComparison.OrdinalIgnoreCase) =>
                "接口地址格式无效",
            ArgumentException { Message: var msg } when msg.Contains("model", StringComparison.OrdinalIgnoreCase) =>
                "模型名称格式无效",
            _ => string.IsNullOrWhiteSpace(exception.Message) ? "AI 请求失败" : exception.Message,
        };
    }
}
