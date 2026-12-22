using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Remote.Core.AI;
using Remote.UI.Resources;

namespace Remote.UI.ViewModels.Ai;

public enum AssistantStatusKind
{
    Unavailable,
    MissingConfiguration,
    UnsupportedProtocol,
    Ready,
    Preparing,
    Sending,
    Cancelled,
    Failed,
    ImageUnavailable,
}

public enum AiSuggestionKind
{
    SshExplainCommand,
    SshServerStatus,
    RdpDesktopScale,
    RdpConnection,
    StandaloneTriage,
    StandaloneSummary,
}

public sealed class AiSuggestionViewModel : LocalizedObservableObject
{
    private readonly string _resourceKey;

    internal AiSuggestionViewModel(
        AiSuggestionKind kind,
        string resourceKey,
        Action<AiSuggestionViewModel> use)
    {
        ArgumentNullException.ThrowIfNull(use);
        Kind = kind;
        _resourceKey = resourceKey ?? throw new ArgumentNullException(nameof(resourceKey));
        UseCommand = new RelayCommand(() => use(this));
    }

    public AiSuggestionKind Kind { get; }

    public string Text => Strings.Get(_resourceKey);

    public IRelayCommand UseCommand { get; }

    protected override void RefreshLocalizedProperties()
    {
        OnPropertyChanged(nameof(Text));
    }
}

public sealed class AiChatMessageViewModel : LocalizedObservableObject
{
    private string _text;
    private bool _isActionPlaceholder;

    internal AiChatMessageViewModel(
        AiRole role,
        string text,
        bool isStreaming = false,
        Guid? id = null,
        DateTimeOffset? sentAt = null,
        bool isActionPlaceholder = false)
    {
        _isActionPlaceholder = isActionPlaceholder;
        Id = id ?? Guid.NewGuid();
        Role = role;
        _text = text ?? throw new ArgumentNullException(nameof(text));
        IsStreaming = isStreaming;
        LocalTime = sentAt?.ToLocalTime().ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture);
    }

    public Guid Id { get; }

    public AiRole Role { get; }

    public string? LocalTime { get; }

    public string Text
    {
        get => _text;
        private set => SetProperty(ref _text, value);
    }

    public bool IsUser => Role == AiRole.User;

    public bool IsAssistant => Role == AiRole.Assistant;

    public bool IsStreaming { get; }

    public string RoleLabel => Strings.Get(
        IsUser ? "AssistantRoleUser" : "AssistantRoleAssistant");

    internal void AppendText(string text)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        Text = _isActionPlaceholder || string.IsNullOrWhiteSpace(Text)
            ? text
            : Text.TrimEnd() + "\n\n" + text.Trim();
        _isActionPlaceholder = false;
    }

    protected override void RefreshLocalizedProperties()
    {
        OnPropertyChanged(nameof(RoleLabel));
    }
}

public sealed class AiConversationSummaryViewModel : LocalizedObservableObject
{
    private readonly AsyncRelayCommand _openCommand;
    private readonly AsyncRelayCommand _deleteCommand;
    private string _title = string.Empty;
    private DateTimeOffset _lastActivityUtc;
    private string _lastActivityLocalText = string.Empty;
    private bool _isCurrent;
    private bool _isReadOnly;

    internal AiConversationSummaryViewModel(
        Guid conversationId,
        Func<AiConversationSummaryViewModel, Task> open,
        Func<AiConversationSummaryViewModel, Task> delete)
    {
        ArgumentNullException.ThrowIfNull(open);
        ArgumentNullException.ThrowIfNull(delete);
        ConversationId = conversationId;
        _openCommand = new AsyncRelayCommand(() => open(this));
        _deleteCommand = new AsyncRelayCommand(() => delete(this));
    }

    public Guid ConversationId { get; }

    public string Title
    {
        get => _title;
        private set => SetProperty(ref _title, value);
    }

    public DateTimeOffset LastActivityUtc
    {
        get => _lastActivityUtc;
        private set
        {
            if (SetProperty(ref _lastActivityUtc, value))
            {
                UpdateLocalTime();
            }
        }
    }

    public string LastActivityLocalText
    {
        get => _lastActivityLocalText;
        private set => SetProperty(ref _lastActivityLocalText, value);
    }

    public bool IsCurrent
    {
        get => _isCurrent;
        private set => SetProperty(ref _isCurrent, value);
    }

    public bool IsReadOnly
    {
        get => _isReadOnly;
        private set => SetProperty(ref _isReadOnly, value);
    }

    public string CurrentLabel => Strings.Get("AssistantHistoryCurrent");

    public string CurrentBadge => Strings.Get("AssistantCurrent");

    public string ArchivedLabel => Strings.Get("AssistantArchived");

    public string DeleteLabel => Strings.Get("AssistantHistoryDelete");

    public IAsyncRelayCommand OpenCommand => _openCommand;

    public IAsyncRelayCommand DeleteCommand => _deleteCommand;

    internal void Apply(
        string title,
        DateTimeOffset lastActivityUtc,
        bool isCurrent,
        bool isReadOnly)
    {
        Title = title;
        LastActivityUtc = lastActivityUtc;
        IsCurrent = isCurrent;
        IsReadOnly = isReadOnly;
    }

    protected override void RefreshLocalizedProperties()
    {
        UpdateLocalTime();
        OnPropertyChanged(nameof(CurrentLabel));
        OnPropertyChanged(nameof(CurrentBadge));
        OnPropertyChanged(nameof(ArchivedLabel));
        OnPropertyChanged(nameof(DeleteLabel));
    }

    private void UpdateLocalTime()
    {
        LastActivityLocalText = LastActivityUtc
            .ToLocalTime()
            .ToString("g", Strings.Culture);
    }
}
