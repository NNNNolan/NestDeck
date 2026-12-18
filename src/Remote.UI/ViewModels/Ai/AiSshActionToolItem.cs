using Avalonia;
using CommunityToolkit.Mvvm.Input;
using Remote.UI.Resources;
using Remote.UI.ViewModels.Sessions;
using Arc = TKCode.Arc;

namespace Remote.UI.ViewModels.Ai;

public sealed class AiSshActionToolItem : Arc.AiChatTool
{
    private string _hostText = string.Empty;
    private string _accountText = string.Empty;
    private string _workingDirectoryText = string.Empty;
    private string _commandText = string.Empty;
    private string _timeoutText = string.Empty;
    private string _purposeText = string.Empty;
    private string _impactText = string.Empty;
    private string _statusText = string.Empty;
    private string _resultText = string.Empty;
    private AiServerMetrics? _metrics;
    private bool _isPending;
    private bool _isRunning;
    private bool _hasTimeout;
    private bool _hasCommand;
    private bool _hasPurpose;
    private bool _hasResult;
    private bool _canUseResult;

    internal AiSshActionToolItem(
        AiSshActionActivity activity,
        Func<bool, Task> approve,
        Func<Task> reject,
        Action useResult)
    {
        ArgumentNullException.ThrowIfNull(activity);
        ArgumentNullException.ThrowIfNull(approve);
        ArgumentNullException.ThrowIfNull(reject);
        ArgumentNullException.ThrowIfNull(useResult);
        Activity = activity;
        Id = activity.Id.ToString("N");
        Kind = Arc.AiChatToolKind.Custom;
        ApproveOnceCommand = new AsyncRelayCommand(
            () => approve(false),
            () => IsPending);
        AllowSessionCommand = new AsyncRelayCommand(
            () => approve(true),
            () => IsPending);
        RejectCommand = new AsyncRelayCommand(
            reject,
            () => IsPending);
        UseResultCommand = new RelayCommand(
            useResult,
            () => CanUseResult);
        Update(activity);
    }

    public static readonly DirectProperty<AiSshActionToolItem, string> HostTextProperty =
        AvaloniaProperty.RegisterDirect<AiSshActionToolItem, string>(
            nameof(HostText),
            static item => item.HostText);

    public static readonly DirectProperty<AiSshActionToolItem, string> AccountTextProperty =
        AvaloniaProperty.RegisterDirect<AiSshActionToolItem, string>(
            nameof(AccountText),
            static item => item.AccountText);

    public static readonly DirectProperty<AiSshActionToolItem, string> WorkingDirectoryTextProperty =
        AvaloniaProperty.RegisterDirect<AiSshActionToolItem, string>(
            nameof(WorkingDirectoryText),
            static item => item.WorkingDirectoryText);

    public static readonly DirectProperty<AiSshActionToolItem, string> CommandTextProperty =
        AvaloniaProperty.RegisterDirect<AiSshActionToolItem, string>(
            nameof(CommandText),
            static item => item.CommandText);

    public static readonly DirectProperty<AiSshActionToolItem, string> TimeoutTextProperty =
        AvaloniaProperty.RegisterDirect<AiSshActionToolItem, string>(
            nameof(TimeoutText),
            static item => item.TimeoutText);

    public static readonly DirectProperty<AiSshActionToolItem, string> PurposeTextProperty =
        AvaloniaProperty.RegisterDirect<AiSshActionToolItem, string>(
            nameof(PurposeText),
            static item => item.PurposeText);

    public static readonly DirectProperty<AiSshActionToolItem, string> ImpactTextProperty =
        AvaloniaProperty.RegisterDirect<AiSshActionToolItem, string>(
            nameof(ImpactText),
            static item => item.ImpactText);

    public static readonly DirectProperty<AiSshActionToolItem, string> StatusTextProperty =
        AvaloniaProperty.RegisterDirect<AiSshActionToolItem, string>(
            nameof(StatusText),
            static item => item.StatusText);

    public static readonly DirectProperty<AiSshActionToolItem, string> ResultTextProperty =
        AvaloniaProperty.RegisterDirect<AiSshActionToolItem, string>(
            nameof(ResultText),
            static item => item.ResultText);

    public static readonly DirectProperty<AiSshActionToolItem, bool> IsPendingProperty =
        AvaloniaProperty.RegisterDirect<AiSshActionToolItem, bool>(
            nameof(IsPending),
            static item => item.IsPending);

    public static readonly DirectProperty<AiSshActionToolItem, bool> IsRunningProperty =
        AvaloniaProperty.RegisterDirect<AiSshActionToolItem, bool>(
            nameof(IsRunning),
            static item => item.IsRunning);

    public static readonly DirectProperty<AiSshActionToolItem, bool> HasTimeoutProperty =
        AvaloniaProperty.RegisterDirect<AiSshActionToolItem, bool>(
            nameof(HasTimeout),
            static item => item.HasTimeout);

    public static readonly DirectProperty<AiSshActionToolItem, bool> HasCommandProperty =
        AvaloniaProperty.RegisterDirect<AiSshActionToolItem, bool>(
            nameof(HasCommand),
            static item => item.HasCommand);

    public static readonly DirectProperty<AiSshActionToolItem, bool> HasPurposeProperty =
        AvaloniaProperty.RegisterDirect<AiSshActionToolItem, bool>(
            nameof(HasPurpose),
            static item => item.HasPurpose);

    public static readonly DirectProperty<AiSshActionToolItem, AiServerMetrics?> MetricsProperty =
        AvaloniaProperty.RegisterDirect<AiSshActionToolItem, AiServerMetrics?>(
            nameof(Metrics),
            static item => item.Metrics);

    public static readonly DirectProperty<AiSshActionToolItem, bool> HasResultProperty =
        AvaloniaProperty.RegisterDirect<AiSshActionToolItem, bool>(
            nameof(HasResult),
            static item => item.HasResult);

    public static readonly DirectProperty<AiSshActionToolItem, bool> CanUseResultProperty =
        AvaloniaProperty.RegisterDirect<AiSshActionToolItem, bool>(
            nameof(CanUseResult),
            static item => item.CanUseResult);

    public AiSshActionActivity Activity { get; }

    public IAsyncRelayCommand ApproveOnceCommand { get; }

    public IAsyncRelayCommand AllowSessionCommand { get; }

    public IAsyncRelayCommand RejectCommand { get; }

    public IRelayCommand UseResultCommand { get; }

    public string HostText
    {
        get => _hostText;
        private set => SetAndRaise(HostTextProperty, ref _hostText, value);
    }

    public string AccountText
    {
        get => _accountText;
        private set => SetAndRaise(AccountTextProperty, ref _accountText, value);
    }

    public string WorkingDirectoryText
    {
        get => _workingDirectoryText;
        private set => SetAndRaise(
            WorkingDirectoryTextProperty,
            ref _workingDirectoryText,
            value);
    }

    public string CommandText
    {
        get => _commandText;
        private set => SetAndRaise(CommandTextProperty, ref _commandText, value);
    }

    public string TimeoutText
    {
        get => _timeoutText;
        private set => SetAndRaise(TimeoutTextProperty, ref _timeoutText, value);
    }

    public string PurposeText
    {
        get => _purposeText;
        private set => SetAndRaise(PurposeTextProperty, ref _purposeText, value);
    }

    public string ImpactText
    {
        get => _impactText;
        private set => SetAndRaise(ImpactTextProperty, ref _impactText, value);
    }

    public string StatusText
    {
        get => _statusText;
        private set => SetAndRaise(StatusTextProperty, ref _statusText, value);
    }

    public string ResultText
    {
        get => _resultText;
        private set => SetAndRaise(ResultTextProperty, ref _resultText, value);
    }

    public bool IsPending
    {
        get => _isPending;
        private set => SetAndRaise(IsPendingProperty, ref _isPending, value);
    }

    public bool IsRunning
    {
        get => _isRunning;
        private set => SetAndRaise(IsRunningProperty, ref _isRunning, value);
    }

    public bool HasTimeout
    {
        get => _hasTimeout;
        private set => SetAndRaise(HasTimeoutProperty, ref _hasTimeout, value);
    }

    public bool HasCommand
    {
        get => _hasCommand;
        private set => SetAndRaise(HasCommandProperty, ref _hasCommand, value);
    }

    public bool HasPurpose
    {
        get => _hasPurpose;
        private set => SetAndRaise(HasPurposeProperty, ref _hasPurpose, value);
    }

    public AiServerMetrics? Metrics
    {
        get => _metrics;
        private set => SetAndRaise(MetricsProperty, ref _metrics, value);
    }

    public bool HasResult
    {
        get => _hasResult;
        private set => SetAndRaise(HasResultProperty, ref _hasResult, value);
    }

    public bool CanUseResult
    {
        get => _canUseResult;
        private set => SetAndRaise(CanUseResultProperty, ref _canUseResult, value);
    }

    internal void Update(AiSshActionActivity activity)
    {
        Status = activity.Status switch
        {
            AiSshActionActivityStatus.Running => Arc.AiChatToolStatus.Running,
            AiSshActionActivityStatus.Pending or
                AiSshActionActivityStatus.Succeeded => Arc.AiChatToolStatus.Done,
            _ => Arc.AiChatToolStatus.Error,
        };
        RunningLabel = activity.Label;
        DoneLabel = activity.Label;
        Summary = activity.Summary;
        Input = activity.Input;
        Output = activity.Output;
        OutputLabel = Strings.Get("AssistantSshActionResult");

        HostText = activity.Host;
        AccountText = activity.Account;
        WorkingDirectoryText = activity.WorkingDirectory;
        CommandText = activity.Command ?? string.Empty;
        TimeoutText = activity.TimeoutSeconds is { } seconds
            ? Strings.Format("AssistantSshActionTimeoutValue", seconds)
            : string.Empty;
        PurposeText = activity.Purpose ?? string.Empty;
        ImpactText = activity.Impact;
        StatusText = activity.Summary;
        ResultText = activity.Output ?? string.Empty;
        Metrics = activity.Metrics;
        IsPending =
            activity.Status == AiSshActionActivityStatus.Pending &&
            activity.CanApprove;
        IsRunning = activity.Status == AiSshActionActivityStatus.Running;
        HasTimeout = TimeoutText.Length != 0;
        HasCommand = CommandText.Length != 0;
        HasPurpose = PurposeText.Length != 0;
        HasResult = ResultText.Length != 0;
        CanUseResult =
            activity.CanUseResult &&
            HasResult &&
            !activity.UsesAutomaticAnalysis;
        ApproveOnceCommand.NotifyCanExecuteChanged();
        AllowSessionCommand.NotifyCanExecuteChanged();
        RejectCommand.NotifyCanExecuteChanged();
        UseResultCommand.NotifyCanExecuteChanged();
    }
}
