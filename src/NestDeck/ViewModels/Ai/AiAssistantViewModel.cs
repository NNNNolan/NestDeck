using System.Collections.ObjectModel;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NestDeck.Core.AI;
using NestDeck.Core.Hosts;
using NestDeck.Services.Ai;
using NestDeck.Resources;
using NestDeck.ViewModels.Sessions;

namespace NestDeck.ViewModels.Ai;

public sealed partial class AiAssistantViewModel : LocalizedObservableObject, IDisposable
{
    private const int MaximumEarlierMessages = 63;

    private readonly IAiChatService? _service;
    private readonly IAiConversationHistoryService? _historyService;
    private readonly TimeProvider _timeProvider;
    private readonly SemaphoreSlim _historyGate = new(1, 1);
    private readonly ObservableCollection<AiChatMessageViewModel> _messages = [];
    private readonly ObservableCollection<AiConversationSummaryViewModel> _conversations = [];
    private readonly Dictionary<Guid, ScopeState> _sessionScopes = [];
    private readonly HashSet<Guid> _liveSessionIds = [];
    private readonly IReadOnlyList<AiSuggestionViewModel> _sshSuggestions;
    private readonly IReadOnlyList<AiSuggestionViewModel> _rdpSuggestions;
    private readonly IReadOnlyList<AiSuggestionViewModel> _standaloneSuggestions;
    private readonly AsyncRelayCommand _submitDraftCommand;
    private readonly RelayCommand _stopCommand;
    private readonly RelayCommand _newConversationCommand;
    private readonly RelayCommand _openHistoryCommand;
    private readonly RelayCommand _openSettingsCommand;
    private readonly RelayCommand _requestCloseCommand;
    private readonly ScopeState _standalone;
    private ScopeState? _standaloneArchive;
    private ScopeState _active;
    private ScopeState _environmentScope;
    private AiSettingsSnapshot? _settings;
    private AiOperation? _operation;
    private CancellationTokenSource? _settingsCancellation;
    private IReadOnlyList<AiSuggestionViewModel> _suggestions = [];
    private string _draft = string.Empty;
    private string _contextTitle = string.Empty;
    private string _protocolLabel = string.Empty;
    private string _modelName = string.Empty;
    private HistoryNotice _historyNotice;
    private AssistantStatusKind _statusKind;
    private AiErrorCategory? _errorCategory;
    private Guid? _boundSessionId;
    private Guid? _boundPaneId;
    private HostProfile? _boundSessionHost;
    private bool _boundSessionConnected;
    private bool _canUseChat;
    private bool _isOpen;
    private bool _isHistoryLoading;
    private bool _historyLoaded;
    private int _settingsVersion;
    private int _disposed;

    public AiAssistantViewModel(
        IAiChatService? service,
        TimeProvider? timeProvider = null,
        IAiConversationHistoryService? historyService = null)
    {
        _service = service;
        _historyService = historyService;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _submitDraftCommand = new AsyncRelayCommand(
            () => SubmitDraftAsync(),
            () => CanSubmitDraft);
        _stopCommand = new RelayCommand(Stop, () => CanStop);
        _newConversationCommand = new RelayCommand(
            StartNewConversation,
            () => CanStartConversation);
        _openHistoryCommand = new RelayCommand(
            () => HistoryRequested?.Invoke(this, EventArgs.Empty));
        _openSettingsCommand = new RelayCommand(
            () => SettingsRequested?.Invoke(this, EventArgs.Empty));
        _requestCloseCommand = new RelayCommand(
            () => CloseRequested?.Invoke(this, EventArgs.Empty));
        _sshSuggestions = CreateSuggestions(
            (AiSuggestionKind.SshServerStatus, "AssistantSuggestionSshStatus"),
            (AiSuggestionKind.SshExplainCommand, "AssistantSuggestionSshExplain"));
        _rdpSuggestions = CreateSuggestions(
            (AiSuggestionKind.RdpDesktopScale, "AssistantSuggestionRdpScale"),
            (AiSuggestionKind.RdpConnection, "AssistantSuggestionRdpConnection"));
        _standaloneSuggestions = CreateSuggestions(
            (AiSuggestionKind.StandaloneTriage, "AssistantSuggestionStandaloneTriage"),
            (AiSuggestionKind.StandaloneSummary, "AssistantSuggestionStandaloneSummary"));
        _standalone = CreateScope(sessionId: null, paneId: null, host: null);
        _active = _standalone;
        _environmentScope = _standalone;
        SetStatus(
            service is null
                ? AssistantStatusKind.Unavailable
                : AssistantStatusKind.MissingConfiguration);
        ApplyScope();
    }

    public event EventHandler? CloseRequested;

    public event EventHandler? SettingsRequested;

    public event EventHandler? HistoryRequested;

    public ObservableCollection<AiChatMessageViewModel> Messages => _messages;

    public ObservableCollection<AiConversationSummaryViewModel> Conversations =>
        _conversations;

    public IReadOnlyList<AiSuggestionViewModel> Suggestions => _suggestions;

    public AssistantStatusKind StatusKind => _statusKind;

    public AiErrorCategory? ErrorCategory => _errorCategory;

    public string ContextTitle => _contextTitle;

    public string ProtocolLabel => _protocolLabel;

    public string ModelName => _modelName;

    public bool HasSessionContext => !IsStandalone && !IsArchived;

    public string MessagePlaceholder => Strings.Get(
        HasSessionContext ? "AssistantSessionPlaceholder" : "AssistantMessagePlaceholder");

    public bool IsStandalone =>
        _active.Host is null &&
        _active.Protocol is null;

    public bool IsArchived => _active.IsArchived;

    internal Guid ActiveConversationId => _active.Current.Id;

    internal bool IsMovingNativePrompt { get; private set; }

    public bool IsEmpty => _messages.Count == 0;

    public bool IsBusy =>
        _statusKind is AssistantStatusKind.Preparing or
            AssistantStatusKind.Sending;

    public bool IsSending => _statusKind == AssistantStatusKind.Sending;

    public bool IsHistoryLoading
    {
        get => _isHistoryLoading;
        private set => SetProperty(ref _isHistoryLoading, value);
    }

    public string HistoryCountText => Strings.Format(
        "AssistantHistoryCount",
        Conversations.Count,
        Strings.Get(Conversations.Count == 1 ? "AssistantConversationOne" : "AssistantConversationOther"));

    public string? HistoryStatusText => _historyNotice switch
    {
        HistoryNotice.LoadFailed => Strings.Get("AssistantHistoryLoadFailed"),
        HistoryNotice.SaveFailed => Strings.Get("AssistantHistorySaveFailed"),
        HistoryNotice.DeleteFailed => Strings.Get("AssistantHistoryDeleteFailed"),
        _ => null,
    };

    public bool IsHistoryStatusError => _historyNotice != HistoryNotice.None;

    public bool HasError =>
        _statusKind is AssistantStatusKind.Unavailable or
            AssistantStatusKind.MissingConfiguration or
            AssistantStatusKind.UnsupportedProtocol or
            AssistantStatusKind.ImageUnavailable or
            AssistantStatusKind.Failed;

    public bool CanEditDraft => !IsArchived;

    public bool CanChooseSshApproval =>
        _service is AiChatService { SupportsSshActions: true } && !IsArchived && _boundSessionConnected &&
        ReferenceEquals(_active, _environmentScope) && _active.Protocol == ConnectionProtocol.Ssh;

    public bool CanAttachImage =>
        _service is AiChatService && !IsArchived && _boundSessionConnected &&
        ReferenceEquals(_active, _environmentScope) && _active.Protocol == ConnectionProtocol.Rdp;

    internal void ReportImageUnavailable() => SetStatus(AssistantStatusKind.ImageUnavailable);

    public bool CanSubmitDraft =>
        !IsArchived &&
        _canUseChat &&
        !IsBusy &&
        !string.IsNullOrWhiteSpace(Draft);

    public bool CanStop => IsSending;

    public bool CanStartConversation =>
        !IsBusy;

    public string Draft
    {
        get => _draft;
        set
        {
            var next = value ?? string.Empty;
            if (!SetProperty(ref _draft, next))
            {
                return;
            }

            if (_active.Current is { } conversation)
            {
                conversation.Draft = next;
            }

            UpdateCommandStates();
        }
    }

    public IAsyncRelayCommand SubmitDraftCommand => _submitDraftCommand;

    public IRelayCommand StopCommand => _stopCommand;

    public IRelayCommand NewConversationCommand => _newConversationCommand;

    public IRelayCommand OpenHistoryCommand => _openHistoryCommand;

    public IRelayCommand OpenSettingsCommand => _openSettingsCommand;

    public IRelayCommand RequestCloseCommand => _requestCloseCommand;

    public async Task OpenAsync()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        _isOpen = true;
        if (_service is null)
        {
            SetStatus(AssistantStatusKind.Unavailable);
        }
        else
        {
            await RefreshSettingsAsync().ConfigureAwait(true);
        }

        await LoadHistoryAsync().ConfigureAwait(true);
    }

    public void Close()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        _isOpen = false;
        Approval = SshApprovalMode.Ask;
        _settingsVersion++;
        CancelSettingsLoad();
        var wasSending = _operation is not null;
        CancelActiveOperation();
        SetStatus(
            wasSending
                ? AssistantStatusKind.Cancelled
                : ResolveBaseStatus(),
            wasSending ? AiErrorCategory.Cancelled : null);
    }

    internal async Task NotifySettingsSavedAsync()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        InvalidateSshActions();
        CancelActiveOperation();
        _settings = null;
        _canUseChat = false;
        _modelName = string.Empty;
        OnPropertyChanged(nameof(ModelName));
        SetStatus(ResolveBaseStatus());
        if (!_isOpen)
        {
            return;
        }

        await RefreshSettingsAsync().ConfigureAwait(true);
    }

    internal void InvalidateSessionState()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        Approval = SshApprovalMode.Ask;
        CancelActiveOperation();
        SetStatus(ResolveBaseStatus());
    }

    internal void BindSession(
        Guid? sessionId,
        HostProfile? host,
        bool isConnected,
        Guid? paneId = null)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        var changed =
            _boundSessionId != sessionId ||
            _boundPaneId != paneId ||
            _boundSessionConnected != isConnected ||
            !ReferenceEquals(_boundSessionHost, host);
        if (!changed)
        {
            return;
        }

        Approval = SshApprovalMode.Ask;
        var previousSessionId = _boundSessionId;
        var paneChanged = _boundPaneId != paneId;
        CancelActiveOperation();
        _boundSessionId = sessionId;
        _boundPaneId = paneId;
        _boundSessionHost = host;
        _boundSessionConnected = isConnected;

        if (paneChanged &&
            previousSessionId == sessionId &&
            sessionId is { } affectedSessionId)
        {
            InvalidateChangedSshTargets(affectedSessionId);
        }

        ScopeState next;
        if (sessionId is { } id &&
            isConnected &&
            host is not null)
        {
            if (!_sessionScopes.TryGetValue(id, out var scope))
            {
                scope = CreateScope(id, paneId, host);
                _sessionScopes.Add(id, scope);
            }
            else
            {
                scope.Host = host;
                scope.Protocol = host.Protocol;
                scope.HostId = host.Id;
                scope.IsArchived = false;
                SelectPane(scope, paneId);
            }

            next = scope;
        }
        else
        {
            next = _standalone;
        }

        _environmentScope = next;
        if (ReferenceEquals(_active, next))
        {
            ApplyScope();
        }
        else
        {
            ActivateScope(next);
        }
    }

    internal void UpdateLiveSessions(IEnumerable<Guid> sessionIds)
    {
        ArgumentNullException.ThrowIfNull(sessionIds);
        var next = sessionIds.ToHashSet();
        if (_liveSessionIds.SetEquals(next))
        {
            return;
        }

        _liveSessionIds.Clear();
        _liveSessionIds.UnionWith(next);
    }

    internal void ArchiveSession(Guid sessionId)
    {
        if (Volatile.Read(ref _disposed) != 0 ||
            !_sessionScopes.TryGetValue(sessionId, out var scope) ||
            scope.IsArchived)
        {
            return;
        }

        if (ReferenceEquals(_active, scope))
        {
            CancelActiveOperation();
        }

        InvalidateSshSession(sessionId);
        scope.IsArchived = true;
        if (ReferenceEquals(_environmentScope, scope))
        {
            _environmentScope = _standalone;
        }

        foreach (var conversation in scope.Conversations)
        {
            conversation.Draft = string.Empty;
            _service?.ForgetConversation(conversation.Id);
        }

        if (ReferenceEquals(_active, scope))
        {
            _boundSessionId = null;
            _boundPaneId = null;
            _boundSessionHost = null;
            _boundSessionConnected = false;
            _environmentScope = _standalone;
            ActivateScope(_standalone);
        }

        RefreshConversations();
    }

    internal IReadOnlyList<AiChatMessageViewModel> GetRetainedMessages(
        Guid sessionId)
    {
        return _sessionScopes.TryGetValue(sessionId, out var scope)
            ? scope.Conversations
                .SelectMany(static conversation => conversation.Messages)
                .ToArray()
            : [];
    }

    internal bool IsSessionArchived(Guid sessionId)
    {
        return _sessionScopes.TryGetValue(sessionId, out var scope) &&
               scope.IsArchived;
    }

    private async Task SendPreparedAsync(
        AiOperation operation,
        PreparedResult prepared,
        string displayedText,
        string? sourceDraft,
        AiImageAttachment? image = null)
    {
        var scope = _active;
        _modelName = prepared.Preview.Model;
        OnPropertyChanged(nameof(ModelName));
        IReadOnlyList<AiMessage> earlierMessages = prepared.Preview.IsTranslation
            ? []
            : BuildEarlierMessages(prepared.Conversation, prepared.Preview);
        prepared.Conversation.IsLoaded = true;
        TouchConversation(prepared.Conversation);
        prepared.Conversation.Messages.Add(
            new AiChatMessageViewModel(AiRole.User, displayedText, sentAt: prepared.Conversation.LastActivityUtc));
        prepared.Conversation.ConfirmedMessages.Add(
            new AiMessage(AiRole.User, displayedText));
        RefreshMessages();
        RefreshConversations();
        SetStatus(AssistantStatusKind.Sending);
        var userSave = await PersistConversationAsync(
                scope,
                prepared.Conversation)
            .ConfigureAwait(true);
        if (userSave == HistoryWriteOutcome.Deleted)
        {
            HandleDeletedConversation(scope, prepared.Conversation);
            return;
        }

        if (!IsOperationCurrent(operation))
        {
            return;
        }

        var targets = operation.SshTargets;
        AiSshChatTurn? sshTurn = null;
        string answer;
        if ((targets.Count != 0 || image is not null) && _service is AiChatService chatService)
        {
            sshTurn = await chatService.SendTurnAsync(
                prepared.Preview, earlierMessages, targets.Select(target => target.Tool).ToArray(),
                operation.Token, operation.PublishPreview, image).ConfigureAwait(true);
            answer = sshTurn.Text;
        }
        else if (operation.PublishPreview is { } publishPreview)
        {
            answer = await _service!.SendWithPreviewAsync(
                prepared.Preview, earlierMessages, publishPreview, operation.Token)
                .ConfigureAwait(true);
        }
        else
        {
            answer = await _service!.SendAsync(
                    prepared.Preview, earlierMessages, operation.Token)
                .ConfigureAwait(true);
        }
        if (!IsOperationCurrent(operation) ||
            !ReferenceEquals(scope.Current, prepared.Conversation))
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(answer) && sshTurn?.Calls.Count is not > 0)
        {
            throw new AiServiceException(
                AiErrorCategory.InvalidResponse,
                "The AI response was empty.");
        }

        TouchConversation(prepared.Conversation);
        var displayedAnswer = answer;
        AiChatMessageViewModel? answerMessage = null;
        if (!string.IsNullOrWhiteSpace(answer) || sshTurn?.Calls.Count is > 0)
        {
            displayedAnswer = string.IsNullOrWhiteSpace(answer) &&
                sshTurn?.Calls.Count is > 0
                    ? Strings.Get("AssistantSshActionProposed")
                    : answer ?? string.Empty;
            prepared.Conversation.ConfirmedMessages.Add(
                new AiMessage(AiRole.Assistant, displayedAnswer));
            answerMessage = new AiChatMessageViewModel(
                AiRole.Assistant, displayedAnswer, sentAt: prepared.Conversation.LastActivityUtc,
                isActionPlaceholder: string.IsNullOrWhiteSpace(answer));
            prepared.Conversation.Messages.Add(answerMessage);
        }

        prepared.Conversation.LastExchangePreview = prepared.Preview;
        RefreshMessages();
        RefreshConversations();
        if (sourceDraft is not null && string.Equals(Draft, sourceDraft, StringComparison.Ordinal))
        {
            SetDraftFromCode(string.Empty);
        }

        SetStatus(AssistantStatusKind.Ready);
        var answerSave = await PersistConversationAsync(
                scope,
                prepared.Conversation)
            .ConfigureAwait(true);
        if (answerSave == HistoryWriteOutcome.Deleted)
        {
            HandleDeletedConversation(scope, prepared.Conversation);
            return;
        }

        if (IsOperationCurrent(operation))
        {
            if (sshTurn is not null)
            {
                if (sshTurn.ToolsUnsupported)
                {
                    SetSshActionResult(Strings.Get("AssistantSshToolsUnsupported"));
                }
                else
                {
                    await SetSshActionCardsAsync(
                            operation,
                            prepared.Preview,
                            sshTurn.Calls,
                            answerMessage)
                        .ConfigureAwait(true);
                }
            }

            operation.Answer = answerMessage?.Text ?? displayedAnswer;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _settingsVersion++;
        CancelSettingsLoad();
        CancelActiveOperation();
        BindSshActionSession(null);
        if (_service is not null)
        {
            foreach (var conversation in _sessionScopes.Values
                         .SelectMany(static scope => scope.Conversations)
                         .Concat(_standalone.Conversations)
                         .Concat(_standaloneArchive is null
                             ? Enumerable.Empty<ConversationState>()
                             : _standaloneArchive.Conversations))
            {
                _service.ForgetConversation(conversation.Id);
            }
        }

        _messages.Clear();
        _conversations.Clear();
        _sessionScopes.Clear();
        _standaloneArchive = null;
    }

    protected override void RefreshLocalizedProperties()
    {
        OnPropertyChanged(nameof(HistoryStatusText));
        OnPropertyChanged(nameof(IsHistoryStatusError));
        OnPropertyChanged(string.Empty);
    }

    private Task SubmitDraftAsync() => SubmitDraftAsync(CancellationToken.None);

    internal Task<string?> SubmitChatPromptAsync(
        string prompt,
        Action<string> publishPreview,
        CancellationToken cancellationToken,
        AiImageAttachment? image = null)
    {
        if (!CanEditDraft || IsBusy || cancellationToken.IsCancellationRequested ||
            image is not null && !CanAttachImage)
        {
            return Task.FromResult<string?>(null);
        }

        Draft = image is not null && string.IsNullOrWhiteSpace(prompt)
            ? Strings.Get("AssistantImagePrompt") : prompt;
        return SubmitDraftAsync(cancellationToken, publishPreview, image);
    }

    private async Task<string?> SubmitDraftAsync(
        CancellationToken cancellationToken,
        Action<string>? publishPreview = null,
        AiImageAttachment? image = null)
    {
        if (!CanSubmitDraft ||
            _service is null ||
            _active.Current is not { } conversation)
        {
            return null;
        }

        var draft = Draft;
        var operation = StartOperation(_active, cancellationToken);
        operation.PublishPreview = publishPreview;
        SetStatus(AssistantStatusKind.Preparing);
        try
        {
            var prepared = await PrepareForDestinationAsync(
                    _active,
                    conversation,
                    draft,
                    operation)
                .ConfigureAwait(true);
            if (prepared is null ||
                !IsOperationCurrent(operation) ||
                !ReferenceEquals(_active.Current, prepared.Conversation))
            {
                return null;
            }

            await SendPreparedAsync(
                    operation,
                    prepared,
                    prepared.Preview.LocalText,
                    draft,
                    image)
                .ConfigureAwait(true);
            return operation.Answer;
        }
        catch (Exception exception)
        {
            HandleFailure(exception, operation);
            return null;
        }
        finally
        {
            if (cancellationToken.IsCancellationRequested &&
                ReferenceEquals(_operation, operation))
            {
                SetStatus(AssistantStatusKind.Cancelled, AiErrorCategory.Cancelled);
            }

            EndOperation(operation);
        }
    }

    private async Task<PreparedResult?> PrepareForDestinationAsync(
        ScopeState scope,
        ConversationState conversation,
        string text,
        AiOperation operation,
        bool isTranslation = false)
    {
        var host = GetPrepareHost(scope);
        Task<AiChatPreview> PrepareAsync(Guid id) => isTranslation && _service is AiChatService translationService
            ? translationService.PrepareTranslationAsync(id, host, text, operation.Token)
            : _service!.PrepareAsync(id, host, text, operation.Token);

        var prepared = await PrepareAsync(conversation.Id).ConfigureAwait(true);
        if (!IsOperationCurrent(operation) ||
            !ReferenceEquals(_active, scope))
        {
            return null;
        }

        var destinationChanged =
            conversation.LastExchangePreview is { } previous &&
            !prepared.SharesConfiguration(previous);
        if (!destinationChanged)
        {
            return new PreparedResult(conversation, prepared);
        }

        ConversationState replacement;
        IsMovingNativePrompt = true;
        try
        {
            replacement = StartNewConversationCore(scope, conversation.Draft);
        }
        finally
        {
            IsMovingNativePrompt = false;
        }
        var rebound = await PrepareAsync(replacement.Id).ConfigureAwait(true);
        return IsOperationCurrent(operation) &&
               ReferenceEquals(_active, scope) &&
               ReferenceEquals(scope.Current, replacement)
            ? new PreparedResult(replacement, rebound)
            : null;
    }

    private void StartNewConversation()
    {
        if (!CanStartConversation)
        {
            return;
        }

        var scope = _active.IsArchived
            ? _environmentScope
            : _active;
        CancelActiveOperation();
        _active = scope;
        StartNewConversationCore(scope, string.Empty);
        ApplyScope();
        SetStatus(ResolveBaseStatus());
    }

    private ConversationState StartNewConversationCore(
        ScopeState scope,
        string draft)
    {
        var previous = scope.Current;
        InvalidateSshConversation(previous.Id);
        if (!previous.IsPersisted &&
            previous.Messages.Count == 0)
        {
            scope.Conversations.Remove(previous);
        }

        var conversation = CreateConversation(draft);
        scope.Conversations.Insert(0, conversation);
        scope.Current = conversation;
        RefreshMessages();
        RefreshConversations();
        return conversation;
    }

    private async Task OpenConversationAsync(
        AiConversationSummaryViewModel? summary)
    {
        if (summary is null || IsHistoryLoading)
        {
            return;
        }

        var found = FindConversation(summary.ConversationId);
        if (found is null || found.Value.Conversation.IsDeleted)
        {
            return;
        }

        var boundSessionId = _boundSessionId;
        var boundPaneId = _boundPaneId;
        var invalidationConversationId = _active.Current.Id;
        var openingScope = _active;
        var openingConversation = _active.Current;
        var switchingConversation =
            !ReferenceEquals(openingScope, found.Value.Scope) ||
            !ReferenceEquals(openingConversation, found.Value.Conversation);
        if (switchingConversation)
        {
            InvalidateSshConversation(invalidationConversationId);
        }

        IsHistoryLoading = true;
        try
        {
            var result = found.Value;
            if (!result.Conversation.IsLoaded)
            {
                var transcript = await GetTranscriptAsync(
                        summary.ConversationId)
                    .ConfigureAwait(true);
                if (transcript is null)
                {
                    RemoveMissingConversation(result.Scope, result.Conversation);
                    return;
                }

                ApplyTranscript(result.Conversation, transcript);
            }
        }
        catch (Exception)
        {
            SetHistoryNotice(HistoryNotice.LoadFailed);
            return;
        }
        finally
        {
            IsHistoryLoading = false;
        }

        if (_boundSessionId != boundSessionId ||
            _boundPaneId != boundPaneId ||
            !ReferenceEquals(_active, openingScope) ||
            !ReferenceEquals(_active.Current, openingConversation))
        {
            return;
        }

        ClearHistoryNotice(HistoryNotice.LoadFailed);
        found = FindConversation(summary.ConversationId);
        if (found is null || found.Value.Conversation.IsDeleted)
        {
            return;
        }

        var scope = found.Value.Scope;
        var conversation = found.Value.Conversation;
        if (ReferenceEquals(_active, scope) &&
            ReferenceEquals(scope.Current, conversation))
        {
            ApplyScope();
            return;
        }

        var currentConversationId = _active.Current.Id;
        CancelActiveOperation();
        InvalidateSshConversation(invalidationConversationId);
        InvalidateSshConversation(currentConversationId);
        _active = scope;
        scope.Current = conversation;
        ApplyScope();
        SetStatus(ResolveBaseStatus());
    }

    internal async Task<bool> DeleteConversationAsync(
        AiConversationSummaryViewModel? summary)
    {
        if (summary is null)
        {
            return false;
        }

        var found = FindConversation(summary.ConversationId);
        if (found is null || found.Value.Conversation.IsDeleted)
        {
            return false;
        }

        var scope = found.Value.Scope;
        var conversation = found.Value.Conversation;
        try
        {
            if (_historyService is not null)
            {
                await _historyGate.WaitAsync().ConfigureAwait(true);
                try
                {
                    await _historyService
                        .DeleteAsync(conversation.Id)
                        .ConfigureAwait(true);
                }
                finally
                {
                    _historyGate.Release();
                }
            }
        }
        catch (Exception)
        {
            SetHistoryNotice(HistoryNotice.DeleteFailed);
            return false;
        }

        if (conversation.IsDeleted)
        {
            return false;
        }

        conversation.IsDeleted = true;
        InvalidateSshConversation(conversation.Id);
        if (ReferenceEquals(_active, scope) &&
            ReferenceEquals(scope.Current, conversation))
        {
            CancelActiveOperation();
        }

        _service?.ForgetConversation(conversation.Id);
        if (!RemoveConversationCore(scope, conversation))
        {
            return false;
        }

        ClearHistoryNotice(HistoryNotice.DeleteFailed);
        return true;
    }

    internal Task<bool> DeleteHistoryByIdAsync(Guid conversationId)
    {
        var found = FindConversation(conversationId);
        return found is null
            ? Task.FromResult(false)
            : DeleteConversationAsync(found.Value.Conversation.Summary);
    }

    private bool RemoveConversationCore(
        ScopeState scope,
        ConversationState conversation)
    {
        var wasActive = ReferenceEquals(scope, _active);
        var wasCurrent = ReferenceEquals(scope.Current, conversation);
        if (!scope.Remove(conversation))
        {
            return false;
        }

        if (wasCurrent)
        {
            if (!scope.IsArchived)
            {
                var replacement = CreateConversation(string.Empty);
                scope.Conversations.Insert(0, replacement);
                scope.Current = replacement;
                if (wasActive)
                {
                    ApplyDraft(string.Empty);
                }
            }
            else
            {
                var replacement = scope.Conversations
                    .OrderByDescending(static item => item.LastActivityUtc)
                    .ThenBy(static item => item.Id)
                    .FirstOrDefault();
                if (replacement is null)
                {
                    if (scope.SessionId is { } sessionId)
                    {
                        _sessionScopes.Remove(sessionId);
                    }
                    else if (ReferenceEquals(scope, _standaloneArchive))
                    {
                        _standaloneArchive = null;
                    }
                }
                else
                {
                    scope.Current = replacement;
                }
            }
        }

        if (wasActive && wasCurrent && scope.IsArchived)
        {
            ActivateScope(_environmentScope);
        }
        else if (wasActive)
        {
            ApplyScope();
        }
        else
        {
            RefreshConversations();
        }

        return true;
    }

    private void Stop()
    {
        if (!CanStop)
        {
            return;
        }

        CancelActiveOperation();
        SetStatus(
            AssistantStatusKind.Cancelled,
            AiErrorCategory.Cancelled);
    }

    private void UseSuggestion(AiSuggestionViewModel suggestion)
    {
        if (IsArchived)
        {
            return;
        }

        Draft = suggestion.Text;
    }

    private void ApplyScope()
    {
        OnPropertyChanged(nameof(CanChooseSshApproval));
        ApplyDraft(_active.Current.Draft);
        RefreshMessages();
        RefreshConversations();
        RefreshSuggestions();
        _contextTitle = _active.Host?.Name ?? string.Empty;
        var protocol = _active.Host?.Protocol ?? _active.Protocol;
        _protocolLabel = protocol switch
        {
            ConnectionProtocol.Ssh => "SSH",
            ConnectionProtocol.Rdp => "RDP",
            _ => string.Empty,
        };
        OnPropertyChanged(nameof(ContextTitle));
        OnPropertyChanged(nameof(ProtocolLabel));
        OnPropertyChanged(nameof(IsStandalone));
        OnPropertyChanged(nameof(IsArchived));
        OnPropertyChanged(nameof(HasSessionContext));
        OnPropertyChanged(nameof(MessagePlaceholder));
        OnPropertyChanged(nameof(CanEditDraft));
        OnPropertyChanged(nameof(CanAttachImage));
        if (_operation is null)
        {
            SetStatus(ResolveBaseStatus());
        }

        UpdateCommandStates();
    }

    private void ActivateScope(ScopeState scope)
    {
        if (ReferenceEquals(_active, scope))
        {
            return;
        }

        _active = scope;
        ApplyScope();
    }

    private void ApplyDraft(string draft)
    {
        Draft = draft;
        _active.Current.Draft = draft;
    }

    private void SetDraftFromCode(string draft)
    {
        Draft = draft;
        _active.Current.Draft = draft;
    }

    private void RefreshMessages()
    {
        _messages.Clear();
        foreach (var message in _active.Current.Messages)
        {
            _messages.Add(message);
        }

        OnPropertyChanged(nameof(IsEmpty));
        UpdateCommandStates();
    }

    private void RefreshConversations()
    {
        _conversations.Clear();
        var items = EnumerateHistoryScopes()
            .SelectMany(scope => scope.Conversations
                .Where(conversation =>
                    conversation.IsPersisted ||
                    conversation.Messages.Count != 0)
                .Select(conversation => (Scope: scope, Conversation: conversation)))
            .DistinctBy(static item => item.Conversation.Id)
            .OrderByDescending(static item =>
                item.Conversation.LastActivityUtc)
            .ThenBy(static item => item.Conversation.Id)
            .ToArray();
        foreach (var item in items)
        {
            item.Conversation.Summary.Apply(
                BuildTitle(item.Conversation),
                item.Conversation.LastActivityUtc,
                ReferenceEquals(item.Scope, _active) &&
                ReferenceEquals(item.Conversation, _active.Current),
                item.Scope.IsArchived);
            _conversations.Add(item.Conversation.Summary);
        }

        OnPropertyChanged(nameof(HistoryCountText));
    }

    private IEnumerable<ScopeState> EnumerateHistoryScopes()
    {
        yield return _active;
        foreach (var scope in _sessionScopes.Values)
        {
            if (scope.IsArchived &&
                !ReferenceEquals(scope, _active))
            {
                yield return scope;
            }
        }

        if (_standaloneArchive is not null &&
            !ReferenceEquals(_standaloneArchive, _active))
        {
            yield return _standaloneArchive;
        }
    }

    private async Task LoadHistoryAsync()
    {
        if (_historyService is null ||
            _historyLoaded ||
            IsHistoryLoading)
        {
            return;
        }

        IsHistoryLoading = true;
        try
        {
            IReadOnlyList<AiHistorySummary> summaries;
            await _historyGate.WaitAsync().ConfigureAwait(true);
            try
            {
                summaries = await _historyService
                    .ListAsync()
                    .ConfigureAwait(true);
            }
            finally
            {
                _historyGate.Release();
            }

            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            MergeHistory(summaries);
            RefreshConversations();
            _historyLoaded = true;
            ClearHistoryNotice(HistoryNotice.LoadFailed);
        }
        catch (Exception)
        {
            SetHistoryNotice(HistoryNotice.LoadFailed);
        }
        finally
        {
            IsHistoryLoading = false;
        }
    }

    private void MergeHistory(IReadOnlyList<AiHistorySummary> summaries)
    {
        ArgumentNullException.ThrowIfNull(summaries);
        var known = _sessionScopes.Values
            .SelectMany(static scope => scope.Conversations)
            .Concat(_standalone.Conversations)
            .Concat(_standaloneArchive is null
                ? Enumerable.Empty<ConversationState>()
                : _standaloneArchive.Conversations)
            .Select(static conversation => conversation.Id)
            .ToHashSet();
        foreach (var summary in summaries)
        {
            if (summary.ConversationId == Guid.Empty ||
                !known.Add(summary.ConversationId))
            {
                continue;
            }

            var scope = ResolveHistoryScope(summary);
            AddHistoryConversation(scope, summary);
        }
    }

    private ScopeState ResolveHistoryScope(AiHistorySummary summary)
    {
        if (summary.SessionId is not { } sessionId)
        {
            return _standaloneArchive ??= new ScopeState(
                sessionId: null,
                host: null,
                protocol: null,
                isArchived: true);
        }

        if (_sessionScopes.TryGetValue(sessionId, out var existing))
        {
            return existing;
        }

        var scope = _liveSessionIds.Contains(sessionId)
            ? CreateScope(sessionId, paneId: null, host: null)
            : new ScopeState(
                sessionId: sessionId,
                host: null,
                protocol: summary.Protocol,
                isArchived: true);
        scope.Protocol = summary.Protocol;
        scope.HostId = summary.HostId;
        _sessionScopes.Add(sessionId, scope);
        return scope;
    }

    private void AddHistoryConversation(
        ScopeState scope,
        AiHistorySummary summary)
    {
        var conversation = new ConversationState(summary.ConversationId)
        {
            IsPersisted = true,
            IsLoaded = false,
            TitleOverride = summary.Title,
            LastActivityUtc = summary.LastActivityUtc,
        };
        conversation.Summary = new AiConversationSummaryViewModel(
            summary.ConversationId,
            OpenConversationAsync,
            DeleteConversationAsync);
        scope.Conversations.Add(conversation);
        if (scope.Conversations.Count == 1)
        {
            scope.Current = conversation;
        }
    }

    private async Task<AiHistoryTranscript?> GetTranscriptAsync(
        Guid conversationId)
    {
        if (_historyService is null)
        {
            return null;
        }

        await _historyGate.WaitAsync().ConfigureAwait(true);
        try
        {
            return await _historyService
                .GetAsync(conversationId)
                .ConfigureAwait(true);
        }
        finally
        {
            _historyGate.Release();
        }
    }

    private void ApplyTranscript(
        ConversationState conversation,
        AiHistoryTranscript transcript)
    {
        if (transcript.Summary.ConversationId != conversation.Id)
        {
            throw new InvalidOperationException(
                "The history transcript does not match the requested conversation.");
        }

        conversation.Messages.Clear();
        conversation.SshActions.Clear();
        foreach (var message in transcript.Messages)
        {
            conversation.Messages.Add(
                new AiChatMessageViewModel(message.Role, message.Content));
        }

        foreach (var action in transcript.SshActions)
        {
            var message = action.MessageSequence < conversation.Messages.Count
                ? conversation.Messages[action.MessageSequence]
                : conversation.Messages.LastOrDefault(
                    static message => message.IsAssistant);
            if (message is not { IsAssistant: true })
            {
                continue;
            }

            conversation.SshActions.Add(
                CreateRestoredSshActionActivity(
                    action,
                    conversation.Id,
                    message.Id));
        }

        conversation.ConfirmedMessages.Clear();
        conversation.ConfirmedMessages.AddRange(transcript.Messages);
        conversation.SshPermissionHashes.Clear();
        conversation.TitleOverride = transcript.Summary.Title;
        conversation.LastActivityUtc = transcript.Summary.LastActivityUtc;
        conversation.IsLoaded = true;
        conversation.IsPersisted = true;
    }

    private async Task<HistoryWriteOutcome> PersistConversationAsync(
        ScopeState scope,
        ConversationState conversation)
    {
        if (_historyService is null)
        {
            conversation.IsPersisted = true;
            return HistoryWriteOutcome.Saved;
        }

        try
        {
            await _historyGate.WaitAsync().ConfigureAwait(true);
            try
            {
                if (conversation.IsDeleted)
                {
                    return HistoryWriteOutcome.Deleted;
                }

                var status = await _historyService
                    .SaveAsync(BuildTranscript(scope, conversation))
                    .ConfigureAwait(true);
                if (status == AiHistoryWriteStatus.Deleted)
                {
                    conversation.IsDeleted = true;
                    return HistoryWriteOutcome.Deleted;
                }

                conversation.IsPersisted = true;
                ClearHistoryNotice(HistoryNotice.SaveFailed);
                return HistoryWriteOutcome.Saved;
            }
            finally
            {
                _historyGate.Release();
            }
        }
        catch (Exception)
        {
            SetHistoryNotice(HistoryNotice.SaveFailed);
            return HistoryWriteOutcome.Failed;
        }
    }

    private static AiHistoryTranscript BuildTranscript(
        ScopeState scope,
        ConversationState conversation)
    {
        var summary = new AiHistorySummary(
            conversation.Id,
            scope.SessionId,
            scope.Host?.Id ?? scope.HostId,
            scope.Host?.Protocol ?? scope.Protocol,
            BuildTitle(conversation),
            conversation.LastActivityUtc);
        var actions = new List<AiSshActionHistoryRecord>(
            conversation.SshActions.Count);
        foreach (var activity in conversation.SshActions)
        {
            var messageSequence = conversation.Messages.FindIndex(
                message => message.Id == activity.MessageId);
            if (messageSequence < 0)
            {
                continue;
            }

            actions.Add(new AiSshActionHistoryRecord(
                activity.Id,
                messageSequence,
                new AiSshActionTool(activity.Kind, activity.ToolTarget),
                activity.TargetIdentity,
                activity.Label,
                activity.Input,
                activity.SessionId,
                activity.HostId,
                activity.Generation,
                activity.PaneId,
                activity.Host,
                activity.Account,
                activity.WorkingDirectory,
                activity.Name,
                activity.Command,
                activity.TimeoutSeconds,
                activity.Purpose,
                activity.Impact,
                activity.CreatedAt,
                ToHistorySshActionStatus(activity.Status),
                activity.Summary,
                activity.Output,
                activity.CanUseResult));
        }

        return new AiHistoryTranscript(
            summary,
            conversation.ConfirmedMessages.ToArray(),
            actions);
    }

    private (ScopeState Scope, ConversationState Conversation)?
        FindConversation(Guid conversationId)
    {
        IEnumerable<ScopeState> scopes = _sessionScopes.Values
            .Prepend(_standalone);
        if (_standaloneArchive is not null)
        {
            scopes = scopes.Append(_standaloneArchive);
        }

        foreach (var scope in scopes)
        {
            var conversation = scope.Conversations.FirstOrDefault(
                candidate => candidate.Id == conversationId);
            if (conversation is not null)
            {
                return (scope, conversation);
            }
        }

        return null;
    }

    private void HandleDeletedConversation(
        ScopeState scope,
        ConversationState conversation)
    {
        conversation.IsDeleted = true;
        InvalidateSshConversation(conversation.Id);
        if (ReferenceEquals(_active, scope) &&
            ReferenceEquals(scope.Current, conversation))
        {
            CancelActiveOperation();
        }

        _service?.ForgetConversation(conversation.Id);
        RemoveConversationCore(scope, conversation);
    }

    private void RemoveMissingConversation(
        ScopeState scope,
        ConversationState conversation)
    {
        HandleDeletedConversation(scope, conversation);
    }

    private void SetHistoryNotice(HistoryNotice notice)
    {
        if (_historyNotice == notice)
        {
            return;
        }

        _historyNotice = notice;
        OnPropertyChanged(nameof(HistoryStatusText));
        OnPropertyChanged(nameof(IsHistoryStatusError));
    }

    private void ClearHistoryNotice(HistoryNotice notice)
    {
        if (_historyNotice == notice)
        {
            SetHistoryNotice(HistoryNotice.None);
        }
    }

    private void RefreshSuggestions()
    {
        _suggestions = _active switch
        {
            { IsArchived: true } => [],
            { Host.Protocol: ConnectionProtocol.Ssh } => _sshSuggestions,
            { Host.Protocol: ConnectionProtocol.Rdp } => _rdpSuggestions,
            _ => _standaloneSuggestions,
        };
        OnPropertyChanged(nameof(Suggestions));
    }

    private async Task RefreshSettingsAsync()
    {
        var version = ++_settingsVersion;
        CancelSettingsLoad();
        var cancellation = new CancellationTokenSource();
        _settingsCancellation = cancellation;
        try
        {
            var settings = await _service!
                .GetSettingsAsync(cancellation.Token)
                .ConfigureAwait(true);
            if (version != _settingsVersion ||
                Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            _settings = settings;
            _modelName = settings.Model;
            OnPropertyChanged(nameof(ModelName));
            SetStatus(ResolveBaseStatus());
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
        catch (AiServiceException exception)
        {
            if (version == _settingsVersion)
            {
                _settings = null;
                _canUseChat = false;
                SetStatus(AssistantStatusKind.Failed, exception.Category);
            }
        }
        catch (Exception)
        {
            if (version == _settingsVersion)
            {
                _settings = null;
                _canUseChat = false;
                SetStatus(AssistantStatusKind.Failed);
            }
        }
        finally
        {
            if (ReferenceEquals(_settingsCancellation, cancellation))
            {
                _settingsCancellation = null;
            }

            cancellation.Dispose();
        }
    }

    private void CancelSettingsLoad()
    {
        var cancellation = _settingsCancellation;
        _settingsCancellation = null;
        cancellation?.Cancel();
    }

    private AssistantStatusKind ResolveBaseStatus()
    {
        if (_service is null)
        {
            _canUseChat = false;
            return AssistantStatusKind.Unavailable;
        }

        var settings = _settings;
        if (settings is null ||
            string.IsNullOrWhiteSpace(settings.BaseAddress) ||
            string.IsNullOrWhiteSpace(settings.Model))
        {
            _canUseChat = false;
            return AssistantStatusKind.MissingConfiguration;
        }

        if (!Enum.IsDefined(settings.Protocol))
        {
            _canUseChat = false;
            return AssistantStatusKind.UnsupportedProtocol;
        }

        _canUseChat = true;
        return AssistantStatusKind.Ready;
    }

    private HostProfile? GetPrepareHost(ScopeState scope)
    {
        return scope.Host;
    }

    private static IReadOnlyList<AiMessage> BuildEarlierMessages(
        ConversationState conversation,
        AiChatPreview preview)
    {
        if (conversation.LastExchangePreview is { } previous &&
            !preview.SharesConfiguration(previous))
        {
            return [];
        }

        return conversation.ConfirmedMessages
            .TakeLast(MaximumEarlierMessages)
            .ToArray();
    }

    private AiOperation StartOperation(
        ScopeState scope,
        CancellationToken cancellationToken,
        bool isTranslation = false,
        bool preserveTranslationReview = false)
    {
        CancelActiveOperation(preserveTranslationReview);
        var operation = new AiOperation(
            scope,
            CancellationTokenSource.CreateLinkedTokenSource(cancellationToken),
            isTranslation);
        if (!isTranslation && _service is AiChatService { SupportsSshActions: true } &&
            !scope.IsArchived && scope.SessionId == _sshActionSession?.SessionId)
        {
            operation.ApprovalRevision = _approvalRevision;
            operation.SshSession = _sshActionSession;
            operation.SshTargets = _sshActionSession?.CaptureAiActionTargets() ?? [];
        }

        _operation = operation;
        return operation;
    }

    private void CancelActiveOperation(bool preserveTranslationReview = false)
    {
        if (!preserveTranslationReview)
        {
            SetTranslationReview(null);
        }

        var operation = _operation;
        if (operation is not null)
        {
            _operation = null;
            operation.Cancellation.Cancel();
        }

        UpdateCommandStates();
    }

    private void EndOperation(AiOperation operation)
    {
        if (ReferenceEquals(_operation, operation))
        {
            _operation = null;
            if (_statusKind is AssistantStatusKind.Preparing or
                AssistantStatusKind.Sending)
            {
                SetStatus(ResolveBaseStatus());
            }
        }

        operation.Cancellation.Dispose();
        UpdateCommandStates();
    }

    private bool IsOperationCurrent(AiOperation operation)
    {
        return Volatile.Read(ref _disposed) == 0 &&
               ReferenceEquals(_operation, operation) &&
               !operation.Token.IsCancellationRequested &&
               ReferenceEquals(_active, operation.Scope);
    }

    private void HandleFailure(Exception exception, AiOperation operation)
    {
        if (!ReferenceEquals(_operation, operation) ||
            !ReferenceEquals(_active, operation.Scope) ||
            operation.Token.IsCancellationRequested)
        {
            return;
        }

        switch (exception)
        {
            case OperationCanceledException:
                SetStatus(
                    AssistantStatusKind.Cancelled,
                    AiErrorCategory.Cancelled);
                break;
            case AiServiceException { Category: AiErrorCategory.Cancelled }:
                SetStatus(
                    AssistantStatusKind.Cancelled,
                    AiErrorCategory.Cancelled);
                break;
            case AiServiceException serviceException:
                SetStatus(
                    AssistantStatusKind.Failed,
                    serviceException.Category);
                break;
            case ArgumentException:
                SetStatus(
                    AssistantStatusKind.Failed,
                    AiErrorCategory.BlockedByLocalPolicy);
                break;
            default:
                SetStatus(AssistantStatusKind.Failed);
                break;
        }
    }

    private void SetStatus(
        AssistantStatusKind status,
        AiErrorCategory? errorCategory = null)
    {
        if (_statusKind == status &&
            _errorCategory == errorCategory)
        {
            return;
        }

        _statusKind = status;
        _errorCategory = errorCategory;
        OnPropertyChanged(nameof(StatusKind));
        OnPropertyChanged(nameof(ErrorCategory));
        OnPropertyChanged(nameof(IsBusy));
        OnPropertyChanged(nameof(IsSending));
        OnPropertyChanged(nameof(HasError));
        UpdateCommandStates();
    }

    private void UpdateCommandStates()
    {
        OnPropertyChanged(nameof(CanSubmitDraft));
        OnPropertyChanged(nameof(CanStop));
        OnPropertyChanged(nameof(IsTranslationSending));
        OnPropertyChanged(nameof(CanStartConversation));
        _submitDraftCommand.NotifyCanExecuteChanged();
        _stopCommand.NotifyCanExecuteChanged();
        _newConversationCommand.NotifyCanExecuteChanged();
    }

    private IReadOnlyList<AiSuggestionViewModel> CreateSuggestions(
        params (AiSuggestionKind Kind, string ResourceKey)[] items)
    {
        return items
            .Select(item => new AiSuggestionViewModel(
                item.Kind,
                item.ResourceKey,
                UseSuggestion))
            .ToArray();
    }

    private ScopeState CreateScope(
        Guid? sessionId,
        Guid? paneId,
        HostProfile? host)
    {
        var scope = new ScopeState(
            sessionId,
            host,
            host?.Protocol,
            isArchived: false,
            paneId)
        {
            HostId = host?.Id,
        };
        scope.Current = CreateConversation(string.Empty);
        scope.Conversations.Add(scope.Current);
        return scope;
    }

    private void SelectPane(ScopeState scope, Guid? paneId)
    {
        scope.PaneId = paneId;
        if (scope.HasCurrent(paneId))
        {
            return;
        }

        var conversation = CreateConversation(string.Empty);
        scope.Conversations.Insert(0, conversation);
        scope.Current = conversation;
    }

    private ConversationState CreateConversation(string draft)
    {
        var id = Guid.NewGuid();
        var conversation = new ConversationState(id)
        {
            Draft = draft,
        };
        TouchConversation(conversation);
        conversation.Summary = new AiConversationSummaryViewModel(
            id,
            OpenConversationAsync,
            DeleteConversationAsync);
        return conversation;
    }

    private void TouchConversation(ConversationState conversation)
    {
        conversation.LastActivityUtc =
            _timeProvider.GetUtcNow().ToUniversalTime();
    }

    private static string BuildTitle(ConversationState conversation)
    {
        if (!string.IsNullOrWhiteSpace(conversation.TitleOverride))
        {
            return conversation.TitleOverride;
        }

        var message = conversation.Messages.FirstOrDefault(
                          static item => item.IsUser)?.Text ??
                      conversation.Messages.FirstOrDefault()?.Text;
        if (string.IsNullOrWhiteSpace(message))
        {
            return Strings.Get("AssistantUntitledConversation");
        }

        var builder = new StringBuilder();
        var pendingSpace = false;
        foreach (var character in message.ReplaceLineEndings(" "))
        {
            if (char.IsWhiteSpace(character))
            {
                pendingSpace = builder.Length != 0;
                continue;
            }

            if (pendingSpace)
            {
                builder.Append(' ');
                pendingSpace = false;
            }

            builder.Append(character);
            if (builder.Length == 60)
            {
                builder.Append('\u2026');
                break;
            }
        }

        return builder.Length == 0
            ? Strings.Get("AssistantUntitledConversation")
            : builder.ToString();
    }

    private sealed class ScopeState(
        Guid? sessionId,
        HostProfile? host,
        ConnectionProtocol? protocol,
        bool isArchived,
        Guid? paneId = null)
    {
        private readonly Dictionary<Guid, ConversationState> _paneCurrent = [];
        private ConversationState? _sessionCurrent;

        public Guid? SessionId { get; } = sessionId;

        public HostProfile? Host { get; set; } = host;

        public ConnectionProtocol? Protocol { get; set; } = protocol;

        public Guid? HostId { get; set; }

        public bool IsArchived { get; set; } = isArchived;

        public Guid? PaneId { get; set; } = paneId;

        public List<ConversationState> Conversations { get; } = [];

        public ConversationState Current
        {
            get => PaneId is { } id &&
                   _paneCurrent.TryGetValue(id, out var conversation)
                ? conversation
                : _sessionCurrent!;
            set
            {
                if (PaneId is { } id)
                {
                    _paneCurrent[id] = value;
                }
                else
                {
                    _sessionCurrent = value;
                }
            }
        }

        public bool HasCurrent(Guid? currentPaneId)
        {
            return currentPaneId is { } id
                ? _paneCurrent.ContainsKey(id)
                : _sessionCurrent is not null;
        }

        public bool Remove(ConversationState conversation)
        {
            if (!Conversations.Remove(conversation))
            {
                return false;
            }

            if (ReferenceEquals(_sessionCurrent, conversation))
            {
                _sessionCurrent = null;
            }

            foreach (var paneId in _paneCurrent
                         .Where(pair => ReferenceEquals(pair.Value, conversation))
                         .Select(static pair => pair.Key)
                         .ToArray())
            {
                _paneCurrent.Remove(paneId);
            }

            return true;
        }
    }

    private sealed class ConversationState(Guid id)
    {
        public Guid Id { get; } = id;

        public string Draft { get; set; } = string.Empty;

        public bool IsLoaded { get; set; } = true;

        public bool IsPersisted { get; set; }

        public bool IsDeleted { get; set; }

        public string? TitleOverride { get; set; }

        public DateTimeOffset LastActivityUtc { get; set; }

        public List<AiChatMessageViewModel> Messages { get; } = [];

        public List<AiMessage> ConfirmedMessages { get; } = [];

        public List<AiSshActionActivity> SshActions { get; } = [];

        public List<string> SshPermissionHashes { get; } = [];

        public AiChatPreview? LastExchangePreview { get; set; }

        public AiConversationSummaryViewModel Summary { get; set; } = null!;
    }

    private sealed record PreparedResult(
        ConversationState Conversation,
        AiChatPreview Preview);

    private sealed class AiOperation(
        ScopeState scope,
        CancellationTokenSource cancellation,
        bool isTranslation)
    {
        public ScopeState Scope { get; } = scope;

        public CancellationTokenSource Cancellation { get; } = cancellation;

        public CancellationToken Token => Cancellation.Token;

        public bool IsTranslation { get; } = isTranslation;

        public long ApprovalRevision { get; set; }

        public SshSessionTabViewModel? SshSession { get; set; }

        public IReadOnlyList<SshAiActionTarget> SshTargets { get; set; } = [];

        public bool SshTargetsExpired { get; set; }

        public string? Answer { get; set; }

        public Action<string>? PublishPreview { get; set; }
    }

    private enum HistoryNotice
    {
        None,
        LoadFailed,
        SaveFailed,
        DeleteFailed,
    }

    private enum HistoryWriteOutcome
    {
        Saved,
        Deleted,
        Failed,
    }
}
