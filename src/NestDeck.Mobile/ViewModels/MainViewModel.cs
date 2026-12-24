using System.Diagnostics;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using NestDeck.Core.Connections;
using NestDeck.Core.Hosts;
using NestDeck.Core.Security;
using NestDeck.Mobile.Platform;
using NestDeck.Mobile.Services;
using NestDeck.Rdp;
using NestDeck.Services.Ai;
using NestDeck.Services.Hosts;
using NestDeck.Services.Sessions;

namespace NestDeck.Mobile.ViewModels;

public sealed partial class MainViewModel : ObservableObject, IMobileDialogHost
{
    private enum DialogKind
    {
        None,
        SshCredential,
        RdpCredential,
        HostKey,
        RdpCertificate,
        Confirm,
    }

    private readonly MobileSessionManager _sessions;
    private readonly IMobilePlatform _platform;
    private readonly MobilePreferencesService _preferences;
    private readonly ISshConnectionFactory _sshFactory;
    private readonly MobileRdpLauncher _rdpLauncher;
    private readonly DispatcherTimer _timer;
    private TaskCompletionSource<object?>? _dialogCompletion;
    private DialogKind _dialogKind;
    private HostKeyChallenge? _hostKeyChallenge;
    private MobileSessionRecord? _capsuleRecord;

    public MainViewModel(
        HostLibraryService hostLibrary,
        ISshConnectionFactory sshFactory,
        MobileRdpLauncher rdpLauncher,
        MobileSessionManager sessions,
        MobilePreferencesService preferences,
        IMobilePlatform platform,
        IAiChatService aiChatService,
        AiSettingsService aiSettings,
        IAiConversationHistoryService aiHistory)
    {
        _sessions = sessions;
        _preferences = preferences;
        _platform = platform;
        _sshFactory = sshFactory;
        _rdpLauncher = rdpLauncher;
        Hosts = new HostsViewModel(hostLibrary);
        Hosts.ConnectRequested = ConnectHostAsync;
        Sessions = new SessionsViewModel(sessions);
        Sessions.OpenRequested = OpenRecordAsync;
        Sessions.CloseRequested = CloseRecordAsync;
        Sessions.ReconnectRequested = host => ConnectHostAsync(host, null, false);
        Ai = new AiViewModel(aiChatService, aiSettings, aiHistory, sessions, platform);
        Ai.OpenSessionRequested = OpenRecordAsync;
        Ai.OpenHostsRequested = async () =>
        {
            BackToRoot();
            SelectTab(0);
            await Task.CompletedTask;
        };
        Settings = new SettingsViewModel(preferences, platform);
        Hosts.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName is
                nameof(HostsViewModel.IsEditorOpen) or
                nameof(HostsViewModel.IsQuickConnectOpen) or
                nameof(HostsViewModel.IsDetailOpen))
            {
                OnPropertyChanged(nameof(HasCapsule));
            }
        };
        Ai.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName is
                nameof(AiViewModel.IsConfigOpen) or
                nameof(AiViewModel.IsHistoryOpen))
            {
                OnPropertyChanged(nameof(HasCapsule));
            }
        };
        Settings.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(SettingsViewModel.IsAppearanceOpen))
            {
                OnPropertyChanged(nameof(HasCapsule));
            }
        };
        _currentPage = Hosts;
        _isHostsTab = true;
        _sessions.Active.CollectionChanged += (_, _) => RefreshSessionUi();
        MobileHost.ConfirmHandler = ConfirmAsync;
        _timer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(1),
        };
        _timer.Tick += (_, _) =>
        {
            if (_sessions.Active.Count == 0)
            {
                return;
            }

            UpdateCapsule();
            if (IsSessionsTab && !IsWorkspaceOpen)
            {
                Sessions.RefreshLive();
            }
        };
        _timer.Start();
    }

    public HostsViewModel Hosts { get; }

    public SessionsViewModel Sessions { get; }

    public AiViewModel Ai { get; }

    public SettingsViewModel Settings { get; }

    [ObservableProperty]
    private object _currentPage;

    [ObservableProperty]
    private bool _isHostsTab;

    [ObservableProperty]
    private bool _isSessionsTab;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCapsule))]
    private bool _isAiTab;

    [ObservableProperty]
    private bool _isSettingsTab;

    [ObservableProperty]
    private bool _isTablet;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCapsule))]
    [NotifyPropertyChangedFor(nameof(IsRootNavigationVisible))]
    [NotifyPropertyChangedFor(nameof(IsRdpFullscreen))]
    private bool _isWorkspaceOpen;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRdpFullscreen))]
    private object? _currentWorkspace;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCapsule))]
    private bool _hasActiveSession;

    [ObservableProperty]
    private string _capsuleName = string.Empty;

    [ObservableProperty]
    private string _capsuleMeta = string.Empty;

    [ObservableProperty]
    private bool _isDialogOpen;

    [ObservableProperty]
    private bool _isHostKeyDialog;

    [ObservableProperty]
    private string _dialogTitle = string.Empty;

    [ObservableProperty]
    private string _dialogMessage = string.Empty;

    [ObservableProperty]
    private string _dialogFingerprint = string.Empty;

    [ObservableProperty]
    private string _dialogInput = string.Empty;

    [ObservableProperty]
    private string _dialogInputLabel = string.Empty;

    [ObservableProperty]
    private bool _isDialogInputSecret = true;

    [ObservableProperty]
    private string _dialogPrimaryText = "确定";

    [ObservableProperty]
    private bool _hasDialogInput;

    private bool IsPageSheetOpen =>
        Settings.IsAppearanceOpen ||
        Hosts.IsEditorOpen ||
        Hosts.IsQuickConnectOpen ||
        Hosts.IsDetailOpen ||
        Ai.IsConfigOpen ||
        Ai.IsHistoryOpen;

    public bool HasCapsule =>
        HasActiveSession &&
        !IsWorkspaceOpen &&
        !IsAiTab &&
        !IsPageSheetOpen;

    public bool IsRootNavigationVisible => !IsWorkspaceOpen;

    public bool IsRdpFullscreen => IsWorkspaceOpen && CurrentWorkspace is RdpWorkspaceViewModel;

    public bool CanNavigateBack =>
        IsDialogOpen ||
        IsPageSheetOpen ||
        IsWorkspaceOpen;

    public void SelectTab(int index)
    {
        if (IsWorkspaceOpen)
        {
            return;
        }

        switch (index)
        {
            case 0:
                CurrentPage = Hosts;
                break;
            case 1:
                Sessions.Refresh();
                CurrentPage = Sessions;
                break;
            case 2:
                _ = Ai.LoadAsync();
                CurrentPage = Ai;
                break;
            case 3:
                CurrentPage = Settings;
                break;
        }

        IsHostsTab = index == 0;
        IsSessionsTab = index == 1;
        IsAiTab = index == 2;
        IsSettingsTab = index == 3;
    }

    public void UpdateWidth(double width)
    {
        IsTablet = width >= 600;
    }

    public async Task BackAsync()
    {
        if (IsDialogOpen)
        {
            await CancelDialogAsync();
            return;
        }

        if (Settings.IsAppearanceOpen)
        {
            Settings.CloseAppearance();
            return;
        }

        if (Hosts.IsEditorOpen)
        {
            Hosts.CloseEditor();
            return;
        }

        if (Hosts.IsQuickConnectOpen)
        {
            Hosts.CloseQuickConnect();
            return;
        }

        if (Hosts.IsDetailOpen)
        {
            Hosts.CloseDetail();
            return;
        }

        if (Ai.IsConfigOpen)
        {
            Ai.CloseConfig();
            return;
        }

        if (Ai.IsHistoryOpen)
        {
            Ai.CloseHistory();
            return;
        }

        if (IsWorkspaceOpen)
        {
            await HideWorkspaceAsync();
            return;
        }

    }

    public void BackToRoot()
    {
        if (!IsWorkspaceOpen)
        {
            return;
        }

        _ = HideWorkspaceAsync();
    }

    public async Task OpenRecordAsync(MobileSessionRecord record)
    {
        if (record.Workspace is not { } workspace || !_sessions.Active.Contains(record))
        {
            return;
        }

        CurrentWorkspace = workspace;
        IsWorkspaceOpen = true;
        _capsuleRecord = record;
        OnPropertyChanged(nameof(HasCapsule));
        OnPropertyChanged(nameof(IsRootNavigationVisible));
        if (workspace is RdpWorkspaceViewModel rdp)
        {
            await rdp.EnterAsync();
        }
        else if (_preferences.Current.KeepAwake)
        {
            await _platform.SetKeepAwakeAsync(true);
        }
    }

    public async Task CloseRecordAsync(MobileSessionRecord record)
    {
        var confirmed = await ConfirmAsync(
                "关闭会话",
                $"将断开 {record.Host.Name} 并释放当前连接")
            .ConfigureAwait(true);
        if (!confirmed)
        {
            return;
        }

        if (record.Workspace is { } workspace && ReferenceEquals(CurrentWorkspace, workspace))
        {
            IsWorkspaceOpen = false;
            CurrentWorkspace = null;
            OnPropertyChanged(nameof(HasCapsule));
            OnPropertyChanged(nameof(IsRootNavigationVisible));
        }

        if (record.Workspace is IAsyncDisposable disposable)
        {
            await disposable.DisposeAsync().ConfigureAwait(true);
        }

        await _sessions.CloseAsync(record).ConfigureAwait(true);
        if (ReferenceEquals(_capsuleRecord, record))
        {
            _capsuleRecord = _sessions.Active.FirstOrDefault();
        }

        RefreshSessionUi();
    }

    public async Task CloseRecordCommandAsync()
    {
        if (_capsuleRecord is { } record)
        {
            await CloseRecordAsync(record);
        }
    }

    public async Task OpenCapsuleAsync()
    {
        if (_capsuleRecord is { } record)
        {
            await OpenRecordAsync(record).ConfigureAwait(true);
        }
    }

    public async Task CloseCurrentWorkspaceAsync()
    {
        if (_capsuleRecord is { } record)
        {
            await CloseRecordAsync(record);
        }
    }

    public async Task SubmitDialogAsync()
    {
        if (_dialogCompletion is null)
        {
            return;
        }

        switch (_dialogKind)
        {
            case DialogKind.SshCredential:
            case DialogKind.RdpCredential:
                var credential = MobileInputSanitizer.StripNulls(DialogInput);
                if (string.IsNullOrEmpty(credential))
                {
                    DialogMessage = "请输入凭据";
                    return;
                }

                CompleteDialog(SecretMaterial.FromString(credential));
                DialogInput = string.Empty;
                break;
            case DialogKind.HostKey:
                var decision = _hostKeyChallenge?.State == HostKeyTrustState.Changed
                    ? HostKeyDecision.Replace
                    : HostKeyDecision.Trust;
                CompleteDialog(decision);
                break;
            case DialogKind.RdpCertificate:
                CompleteDialog(RdpCertificateDecision.AcceptAndRemember);
                break;
            case DialogKind.Confirm:
                CompleteDialog(true);
                break;
        }

        await Task.CompletedTask;
    }

    public async Task TrustHostKeyOnceAsync()
    {
        if (_dialogKind == DialogKind.RdpCertificate)
        {
            CompleteDialog(RdpCertificateDecision.AcceptOnce);
        }
        else
        {
            CompleteDialog(HostKeyDecision.TrustOnce);
        }

        await Task.CompletedTask;
    }

    public async Task CancelDialogAsync()
    {
        if (_dialogCompletion is null)
        {
            return;
        }

        object? result = _dialogKind switch
        {
            DialogKind.HostKey => HostKeyDecision.Reject,
            DialogKind.RdpCertificate => RdpCertificateDecision.Reject,
            DialogKind.Confirm => false,
            _ => null,
        };
        CompleteDialog(result);
        DialogInput = string.Empty;
        await Task.CompletedTask;
    }

    public ValueTask<SecretMaterial?> RequestSshCredentialAsync(
        SshCredentialRequest request,
        CancellationToken cancellationToken)
    {
        var title = request.Kind == SshCredentialKind.PrivateKeyPassphrase
            ? "输入私钥口令"
            : "输入 SSH 密码";
        var message = $"{request.Host.Name}  {request.Host.Username}@{request.Host.Address}";
        return RequestCredentialAsync(DialogKind.SshCredential, title, message, cancellationToken);
    }

    public ValueTask<SecretMaterial?> RequestRdpCredentialAsync(
        RdpCredentialRequest request,
        CancellationToken cancellationToken)
    {
        var title = request.Kind == RdpCredentialKind.Gateway
            ? "输入网关密码"
            : "输入远程桌面密码";
        var message = $"{request.Host.Name}  {request.Host.Username}@{request.Host.Address}";
        return RequestCredentialAsync(DialogKind.RdpCredential, title, message, cancellationToken);
    }

    public async ValueTask<HostKeyDecision> ApproveHostKeyAsync(
        HostKeyChallenge challenge,
        CancellationToken cancellationToken)
    {
        _hostKeyChallenge = challenge;
        var title = challenge.State == HostKeyTrustState.Changed
            ? "主机密钥已变化"
            : "确认主机密钥";
        var message = challenge.State == HostKeyTrustState.Changed
            ? "继续连接将替换已信任的密钥"
            : "首次连接此主机，请核对指纹";
        var dialog = await ShowDialogAsync(
                DialogKind.HostKey,
                title,
                message,
                inputLabel: null,
                secret: false,
                primaryText: challenge.State == HostKeyTrustState.Changed ? "替换并继续" : "信任并继续",
                cancellationToken,
                extra: challenge)
            .ConfigureAwait(false);
        _hostKeyChallenge = null;
        return dialog is HostKeyDecision decision ? decision : HostKeyDecision.Reject;
    }

    public async ValueTask<RdpCertificateDecision> ApproveRdpCertificateAsync(
        RdpCertificateRequest request,
        CancellationToken cancellationToken)
    {
        var changed = request.SourceKind == RdpCertificateKind.Changed ||
                      request.Flags.HasFlag(RdpCertificateFlags.Changed);
        var target = request.Purpose == RdpCertificatePurpose.Gateway ? "网关" : "远程桌面";
        var title = changed ? $"{target}证书已变化" : $"确认{target}证书";
        var endpoint = NetworkEndpoint.Create(request.Host, request.Port);
        var message = changed
            ? $"{endpoint} 继续连接将替换已信任证书"
            : $"{endpoint} 首次连接请核对指纹";
        var dialog = await ShowDialogAsync(
                DialogKind.RdpCertificate,
                title,
                message,
                inputLabel: null,
                secret: false,
                primaryText: changed ? "替换并继续" : "信任并继续",
                cancellationToken,
                extra: request)
            .ConfigureAwait(false);
        return dialog is RdpCertificateDecision decision
            ? decision
            : RdpCertificateDecision.Reject;
    }

    public async ValueTask<bool> ConfirmAsync(string title, string message)
    {
        var result = await ShowDialogAsync(
                DialogKind.Confirm,
                title,
                message,
                inputLabel: null,
                secret: false,
                primaryText: "确定",
                CancellationToken.None,
                extra: null)
            .ConfigureAwait(false);
        return result is true;
    }

    private async Task ConnectHostAsync(
        HostProfile host,
        string? quickPassword,
        bool files)
    {
        if (host.Protocol == ConnectionProtocol.Rdp)
        {
            var runtime = new MobileRdpSession(host, _rdpLauncher, _platform);
            var record = _sessions.Track(runtime);
            var workspace = new RdpWorkspaceViewModel(runtime, _platform, _preferences);
            record.Workspace = workspace;
            workspace.CloseRequested = () => { _ = CloseRecordAsync(record); };
            workspace.BackRequested = () => { _ = HideWorkspaceAsync(); };
            _capsuleRecord = record;
            CurrentWorkspace = workspace;
            IsWorkspaceOpen = true;
            OnPropertyChanged(nameof(HasCapsule));
            OnPropertyChanged(nameof(IsRootNavigationVisible));
            RefreshSessionUi();
            await workspace.ConnectAsync(quickPassword).ConfigureAwait(true);
            RefreshSessionUi();
            return;
        }

        var sshRuntime = new MobileSshSession(host, _sshFactory, quickPassword);
        var sshRecord = _sessions.Track(sshRuntime);
        var sshWorkspace = new SshWorkspaceViewModel(
            sshRuntime,
            _preferences,
            _platform);
        sshRecord.Workspace = sshWorkspace;
        sshWorkspace.CloseRequested = () => { _ = CloseRecordAsync(sshRecord); };
        sshWorkspace.BackRequested = () => { _ = HideWorkspaceAsync(); };
        sshWorkspace.OpenAiRequested = () => { _ = OpenAiForHostAsync(sshRecord.Host); };
        _capsuleRecord = sshRecord;
        CurrentWorkspace = sshWorkspace;
        IsWorkspaceOpen = true;
        OnPropertyChanged(nameof(HasCapsule));
        OnPropertyChanged(nameof(IsRootNavigationVisible));
        RefreshSessionUi();
        await sshWorkspace.ConnectAsync(files).ConfigureAwait(true);
        RefreshSessionUi();
    }

    private async Task OpenAiForHostAsync(HostProfile host)
    {
        await HideWorkspaceAsync().ConfigureAwait(true);
        Ai.SelectContextHost(host);
        SelectTab(2);
    }

    private async ValueTask<SecretMaterial?> RequestCredentialAsync(
        DialogKind kind,
        string title,
        string message,
        CancellationToken cancellationToken)
    {
        var result = await ShowDialogAsync(
                kind,
                title,
                message,
                inputLabel: title,
                secret: true,
                primaryText: "连接",
                cancellationToken,
                extra: null)
            .ConfigureAwait(false);
        return result as SecretMaterial;
    }

    private async Task<object?> ShowDialogAsync(
        DialogKind kind,
        string title,
        string message,
        string? inputLabel,
        bool secret,
        string primaryText,
        CancellationToken cancellationToken,
        object? extra)
    {
        if (_dialogCompletion is { } previous)
        {
            previous.TrySetResult(null);
        }

        _dialogKind = kind;
        _dialogCompletion = new TaskCompletionSource<object?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            DialogTitle = title;
            DialogMessage = message;
            DialogInput = string.Empty;
            DialogInputLabel = inputLabel ?? string.Empty;
            IsDialogInputSecret = secret;
            HasDialogInput = inputLabel is not null;
            IsHostKeyDialog = kind is DialogKind.HostKey or DialogKind.RdpCertificate;
            DialogPrimaryText = primaryText;
            DialogFingerprint = extra switch
            {
                HostKeyChallenge challenge => $"{challenge.Algorithm}  {challenge.Sha256Fingerprint}",
                RdpCertificateRequest certificate => $"SHA256  {certificate.Evidence.Fingerprint}",
                _ => string.Empty,
            };
            IsDialogOpen = true;
        });
        using var registration = cancellationToken.Register(() =>
            Dispatcher.UIThread.Post(async () => await CancelDialogAsync()));
        var completion = _dialogCompletion;
        return await completion.Task.ConfigureAwait(false);
    }

    private void CompleteDialog(object? result)
    {
        var completion = _dialogCompletion;
        _dialogCompletion = null;
        _dialogKind = DialogKind.None;
        IsDialogOpen = false;
        DialogInput = string.Empty;
        IsHostKeyDialog = false;
        HasDialogInput = false;
        completion?.TrySetResult(result);
    }

    private async Task HideWorkspaceAsync()
    {
        if (CurrentWorkspace is RdpWorkspaceViewModel rdp)
        {
            await rdp.OnHiddenAsync().ConfigureAwait(true);
        }
        else if (CurrentWorkspace is SshWorkspaceViewModel ssh)
        {
            await ssh.OnHiddenAsync().ConfigureAwait(true);
        }

        IsWorkspaceOpen = false;
        CurrentWorkspace = null;
        OnPropertyChanged(nameof(HasCapsule));
        OnPropertyChanged(nameof(IsRootNavigationVisible));
        RefreshSessionUi();
    }

    private void RefreshSessionUi()
    {
        Sessions.Refresh();
        if (_capsuleRecord is not null && !_sessions.Active.Contains(_capsuleRecord))
        {
            _capsuleRecord = _sessions.Active.FirstOrDefault();
        }
        else if (_capsuleRecord is null)
        {
            _capsuleRecord = _sessions.Active.FirstOrDefault();
        }

        HasActiveSession = _sessions.Active.Count > 0;
        UpdateCapsule();
        OnPropertyChanged(nameof(HasCapsule));
    }

    private void UpdateCapsule()
    {
        if (_capsuleRecord is null)
        {
            CapsuleName = string.Empty;
            CapsuleMeta = string.Empty;
            return;
        }

        CapsuleName = _capsuleRecord.Host.Name;
        var elapsed = DateTimeOffset.UtcNow - _capsuleRecord.StartedUtc;
        CapsuleMeta = $"{_capsuleRecord.ProtocolLabel} {_capsuleRecord.Runtime.StatusText} {elapsed:mm\\:ss}";
    }
}
