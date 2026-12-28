using System.Collections.ObjectModel;
using System.ComponentModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NestDeck.Core.Connections;
using NestDeck.Core.Hosts;
using NestDeck.Services.Ai;
using NestDeck.Services.Files;
using NestDeck.Services.Importing;
using NestDeck.Services.Hosts;
using NestDeck.Services.Sessions;
using NestDeck.Services.Transfers;
using NestDeck.Models.Sessions;
using NestDeck.Models.Sftp;
using NestDeck.Models.Settings;
using NestDeck.Resources;
using NestDeck.Styles;
using NestDeck.ViewModels.Ai;
using NestDeck.ViewModels.EventLogs;
using NestDeck.ViewModels.Hosts;
using NestDeck.ViewModels.Launcher;
using NestDeck.ViewModels.Settings;
using NestDeck.ViewModels.Sessions;
using NestDeck.ViewModels.Sftp;
using NestDeck.ViewModels.Transfers;
using NestDeck.Transfers;

namespace NestDeck.ViewModels.Workspace;

public sealed partial class WorkspaceViewModel : LocalizedObservableObject, IDisposable, IAsyncDisposable
{
    private readonly HostLibraryService _hostLibraryService;
    private readonly ISshConnectionFactory _connectionFactory;
    private readonly IRdpSessionConnectionFactory? _rdpFactory;
    private readonly ITerminalConnectionFactory? _terminalFactory;
    private readonly IVncSessionFactory? _vncFactory;
    private readonly ISftpConnectionFactory? _filesFactory;
    private readonly ITransferQueue? _transferQueue;
    private readonly LocalUploadBatchPlanner? _uploadPlanner;
    private readonly RemoteFileBatchPlanner? _remoteBatchPlanner;
    private readonly SftpFileOperations? _fileOperations;
    private readonly TimeProvider _timeProvider;
    private readonly AppearanceSettingsViewModel? _appearanceSettings;
    private readonly AiSettingsViewModel? _aiSettings;
    private readonly ObservableCollection<SessionTabViewModel> _tabs = [];
    private readonly ReadOnlyObservableCollection<SessionTabViewModel>
        _tabsView;
    private readonly Dictionary<SessionTabViewModel, long> _sessionUseOrder = [];
    private readonly object _disposeLock = new();
    private IDisposable? _pendingMemoryCollection;
    private bool _tabClosedSinceCollection;
    private Task? _disposeTask;
    private Task? _sftpSuspension;
    private SessionTabViewModel? _assistantSession;
    private int _navigationVersion;
    private long _sessionUseSequence;
    private bool _isAssistantOpen;
    private int _disposed;

    internal WorkspaceViewModel(
        HostLibraryService hostLibrary,
        ISshConnectionFactory connectionFactory,
        TimeProvider? timeProvider = null,
        SftpBrowserViewModel? sftpBrowser = null,
        EventLogViewModel? eventLog = null,
        ISftpConnectionFactory? filesFactory = null,
        AppearanceSettingsViewModel? appearanceSettings = null,
        ITransferQueue? transferQueue = null,
        IRdpSessionConnectionFactory? rdpFactory = null,
        LocalUploadBatchPlanner? uploadPlanner = null,
        SftpFileOperations? fileOperations = null,
        IAiChatService? aiChatService = null,
        IAiConversationHistoryService? aiHistoryService = null,
        RemoteFileBatchPlanner? remotePlanner = null,
        ITerminalConnectionFactory? terminalFactory = null,
        IVncSessionFactory? vncFactory = null)
        : this(
            hostLibrary,
            connectionFactory,
            timeProvider,
            null,
            sftpBrowser,
            eventLog,
            filesFactory,
            appearanceSettings,
            transferQueue,
            rdpFactory,
            uploadPlanner,
            fileOperations,
            aiChatService,
            aiHistoryService,
            remotePlanner,
            terminalFactory,
            vncFactory)
    {
    }

    public WorkspaceViewModel(
        HostLibraryService hostLibrary,
        ISshConnectionFactory connectionFactory,
        HostImportService importService,
        TimeProvider? timeProvider = null,
        ISftpConnectionFactory? filesFactory = null,
        AppearanceSettingsViewModel? appearanceSettings = null,
        ITransferQueue? transferQueue = null,
        IRdpSessionConnectionFactory? rdpFactory = null,
        LocalUploadBatchPlanner? uploadPlanner = null,
        SftpFileOperations? fileOperations = null,
        IAiChatService? aiChatService = null,
        IAiConversationHistoryService? aiHistoryService = null,
        RemoteFileBatchPlanner? remotePlanner = null,
        ITerminalConnectionFactory? terminalFactory = null,
        IVncSessionFactory? vncFactory = null)
        : this(
            hostLibrary,
            connectionFactory,
            timeProvider,
            importService,
            null,
            null,
            filesFactory,
            appearanceSettings,
            transferQueue,
            rdpFactory,
            uploadPlanner,
            fileOperations,
            aiChatService,
            aiHistoryService,
            remotePlanner,
            terminalFactory,
            vncFactory)
    {
        ArgumentNullException.ThrowIfNull(importService);
    }

    public WorkspaceViewModel(
        HostLibraryService hostLibrary,
        ISshConnectionFactory connectionFactory,
        HostImportService importService,
        SftpBrowserViewModel sftpBrowser,
        TimeProvider? timeProvider = null,
        ISftpConnectionFactory? filesFactory = null,
        AppearanceSettingsViewModel? appearanceSettings = null,
        ITransferQueue? transferQueue = null,
        IRdpSessionConnectionFactory? rdpFactory = null,
        LocalUploadBatchPlanner? uploadPlanner = null,
        SftpFileOperations? fileOperations = null,
        IAiChatService? aiChatService = null,
        IAiConversationHistoryService? aiHistoryService = null,
        RemoteFileBatchPlanner? remotePlanner = null,
        ITerminalConnectionFactory? terminalFactory = null,
        IVncSessionFactory? vncFactory = null)
        : this(
            hostLibrary,
            connectionFactory,
            timeProvider,
            importService,
            sftpBrowser,
            null,
            filesFactory,
            appearanceSettings,
            transferQueue,
            rdpFactory,
            uploadPlanner,
            fileOperations,
            aiChatService,
            aiHistoryService,
            remotePlanner,
            terminalFactory,
            vncFactory)
    {
        ArgumentNullException.ThrowIfNull(importService);
    }

    public WorkspaceViewModel(
        HostLibraryService hostLibrary,
        ISshConnectionFactory connectionFactory,
        HostImportService importService,
        SftpBrowserViewModel sftpBrowser,
        TimeProvider? timeProvider = null,
        EventLogViewModel? eventLog = null,
        ISftpConnectionFactory? filesFactory = null,
        AppearanceSettingsViewModel? appearanceSettings = null,
        ITransferQueue? transferQueue = null,
        IRdpSessionConnectionFactory? rdpFactory = null,
        LocalUploadBatchPlanner? uploadPlanner = null,
        SftpFileOperations? fileOperations = null,
        IAiChatService? aiChatService = null,
        IAiConversationHistoryService? aiHistoryService = null,
        RemoteFileBatchPlanner? remotePlanner = null,
        ITerminalConnectionFactory? terminalFactory = null,
        IVncSessionFactory? vncFactory = null)
        : this(
            hostLibrary,
            connectionFactory,
            timeProvider,
            importService,
            sftpBrowser,
            eventLog,
            filesFactory,
            appearanceSettings,
            transferQueue,
            rdpFactory,
            uploadPlanner,
            fileOperations,
            aiChatService,
            aiHistoryService,
            remotePlanner,
            terminalFactory,
            vncFactory)
    {
        ArgumentNullException.ThrowIfNull(importService);
    }

    private WorkspaceViewModel(
        HostLibraryService hostLibrary,
        ISshConnectionFactory connectionFactory,
        TimeProvider? timeProvider,
        HostImportService? importService,
        SftpBrowserViewModel? sftpBrowser,
        EventLogViewModel? eventLog,
        ISftpConnectionFactory? filesFactory,
        AppearanceSettingsViewModel? appearanceSettings,
        ITransferQueue? transferQueue,
        IRdpSessionConnectionFactory? rdpFactory,
        LocalUploadBatchPlanner? uploadPlanner,
        SftpFileOperations? fileOperations,
        IAiChatService? aiChatService,
        IAiConversationHistoryService? aiHistoryService,
        RemoteFileBatchPlanner? remotePlanner,
        ITerminalConnectionFactory? terminalFactory,
        IVncSessionFactory? vncFactory)
    {
        ArgumentNullException.ThrowIfNull(hostLibrary);
        ArgumentNullException.ThrowIfNull(connectionFactory);
        _tabsView = new ReadOnlyObservableCollection<SessionTabViewModel>(_tabs);
        _hostLibraryService = hostLibrary;
        _connectionFactory = connectionFactory;
        _rdpFactory = rdpFactory;
        _terminalFactory = terminalFactory;
        _vncFactory = vncFactory;
        _filesFactory = filesFactory;
        _transferQueue = transferQueue;
        _uploadPlanner = uploadPlanner;
        _remoteBatchPlanner = remotePlanner;
        _fileOperations = fileOperations;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _appearanceSettings = appearanceSettings;
        _aiSettings = appearanceSettings?.Ai;
        InlineCompletionService = aiChatService as AiChatService;
        Assistant = new AiAssistantViewModel(
            aiChatService,
            _timeProvider,
            aiHistoryService);
        Assistant.CloseRequested += OnAssistantCloseRequested;
        Assistant.SettingsRequested += OnAssistantSettingsRequested;
        if (_aiSettings is not null)
        {
            _aiSettings.SettingsSaved += OnAiSettingsSaved;
        }
        if (_appearanceSettings is not null)
        {
            _appearanceSettings.AppearanceSaved += OnAppearanceSaved;
        }

        TransferInteraction = new SshConnectionInteractionViewModel();
        try
        {
            (transferQueue as IRecoverableTransferQueue)?.RestoreTransfers(TransferInteraction);
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or System.Text.Json.JsonException)
        {
            ReportCloseError(Strings.Get("TransferFailureCheckpointStore"));
        }
        Transfers = new TransferListViewModel(transferQueue);
        Transfers.TaskAdded += OnTransferTaskAdded;
        EventLog = eventLog;
        QuickLauncher = new QuickLauncherViewModel(hostLibrary);
        if (EventLog is not null)
        {
            EventLog.PropertyChanged += OnEventLogPropertyChanged;
        }

        SftpBrowser = sftpBrowser;
        if (SftpBrowser is not null)
        {
            SftpBrowser.RemoteSessionOpenedAsync = RecordSuccessfulConnectionAsync;
            if (_transferQueue is not null)
            {
                SftpBrowser.ConfigureTransfers(
                    _transferQueue,
                    TransferInteraction,
                    _uploadPlanner,
                    _remoteBatchPlanner);
            }
        }

        HostLibrary = new HostLibraryViewModel(
            hostLibrary,
            host => OpenResolvedHostAsync(host, reuseSession: true),
            CountHostSessions,
            CloseHostSessionsForDeleteAsync,
            importService,
            FindConnectedSession,
            SyncSshTunnelsAsync);
        ApplyConnectionDefaults();
        HostLibrary.QuickLauncherRequested += OnQuickLauncherRequested;
        ShowHostsCommand = new RelayCommand(ShowHosts);
        ShowSftpCommand = new AsyncRelayCommand(
            ShowSftpAsync,
            () => SftpBrowser is not null);
        ShowLogsCommand = new AsyncRelayCommand(
            ShowLogsAsync,
            () => EventLog is not null);
        ShowSettingsCommand = new RelayCommand(
            ShowSettings,
            () => Appearance is not null);
        Palette.ThemeChanged += OnThemeChanged;
    }

    public event EventHandler? QuickLauncherRequested;

    public event EventHandler? TransferTaskAdded;

    public event EventHandler? AiSettingsRequested;

    public string VersionLabel => $"{Strings.Get("AppTitle")} {Platform.ApplicationInfo.Version}";

    protected override void RefreshLocalizedProperties()
    {
        OnPropertyChanged(nameof(LanguageName));
    }

    public string LanguageName => SupportedLanguages.MatchSystemLanguage(Strings.Culture.Name).NativeName;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsHostLibraryVisible))]
    private bool _isToolsVisible;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasToolSession))]
    private SshSessionTabViewModel? _toolSession;

    public bool HasToolSession => ToolSession is not null;

    [RelayCommand]
    private async Task ShowToolsAsync()
    {
        if (IsToolsVisible)
        {
            ShowHosts();
            return;
        }

        var session = Sessions.Where(item => item.IsConnected && item.CanOpenDocker)
            .MaxBy(item => _sessionUseOrder.GetValueOrDefault(item));
        Interlocked.Increment(ref _navigationVersion);
        LeaveSettings();
        LeaveSftp();
        LeaveLogs();
        SelectedTab = null;
        IsToolsVisible = true;
        ToolSession = session;
        if (session is not null)
        {
            session.Docker.PageIndex = 0;
            await session.Docker.OpenWindowAsync();
        }
    }

    private void LeaveTools()
    {
        if (!IsToolsVisible)
        {
            return;
        }

        ToolSession?.Docker.CloseWindow();
        ToolSession = null;
        IsToolsVisible = false;
    }

    [RelayCommand]
    private void ShowProtocolHosts(ConnectionProtocol protocol)
    {
        ShowHosts();
        HostLibrary.SelectProtocol(protocol);
    }

    [RelayCommand]
    private void CreateToolHost()
    {
        ShowHosts();
        HostLibrary.NewHostCommand.Execute(null);
    }

    public HostLibraryViewModel HostLibrary { get; }

    public QuickLauncherViewModel QuickLauncher { get; }

    public SftpBrowserViewModel? SftpBrowser { get; }

    public TransferListViewModel Transfers { get; }

    public SshConnectionInteractionViewModel TransferInteraction { get; }

    public bool CanOpenTransfers => _transferQueue is not null;

    public EventLogViewModel? EventLog { get; }

    public AppearanceSettingsViewModel? Appearance => _appearanceSettings;

    public bool HasAppearance => Appearance is not null;

    internal PublicDescriptionTranslationService? PublicTranslations { get; init; }

    internal AiSettingsService? AiRuntimeSettingsService { get; init; }

    internal AiChatService? InlineCompletionService { get; }

    public AiAssistantViewModel Assistant { get; }

    public bool IsAssistantOpen
    {
        get => _isAssistantOpen;
        private set => SetProperty(ref _isAssistantOpen, value);
    }

    public ReadOnlyObservableCollection<SessionTabViewModel> Tabs => _tabsView;

    public IReadOnlyList<SshSessionTabViewModel> Sessions =>
        _tabs.OfType<SshSessionTabViewModel>().ToArray();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSessionVisible))]
    [NotifyPropertyChangedFor(nameof(IsSshSessionVisible))]
    [NotifyPropertyChangedFor(nameof(IsRdpSessionVisible))]
    [NotifyPropertyChangedFor(nameof(IsTerminalSessionVisible))]
    [NotifyPropertyChangedFor(nameof(IsVncSessionVisible))]
    [NotifyPropertyChangedFor(nameof(IsHostLibraryVisible))]
    [NotifyPropertyChangedFor(nameof(AreTitleActionsVisible))]
    private SessionTabViewModel? _selectedTab;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSessionVisible))]
    [NotifyPropertyChangedFor(nameof(IsSshSessionVisible))]
    [NotifyPropertyChangedFor(nameof(IsRdpSessionVisible))]
    [NotifyPropertyChangedFor(nameof(IsTerminalSessionVisible))]
    [NotifyPropertyChangedFor(nameof(IsVncSessionVisible))]
    [NotifyPropertyChangedFor(nameof(IsHostLibraryVisible))]
    [NotifyPropertyChangedFor(nameof(AreTitleActionsVisible))]
    private bool _isSftpVisible;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSessionVisible))]
    [NotifyPropertyChangedFor(nameof(IsSshSessionVisible))]
    [NotifyPropertyChangedFor(nameof(IsRdpSessionVisible))]
    [NotifyPropertyChangedFor(nameof(IsTerminalSessionVisible))]
    [NotifyPropertyChangedFor(nameof(IsVncSessionVisible))]
    [NotifyPropertyChangedFor(nameof(IsHostLibraryVisible))]
    private bool _isLogsVisible;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSessionVisible))]
    [NotifyPropertyChangedFor(nameof(IsSshSessionVisible))]
    [NotifyPropertyChangedFor(nameof(IsRdpSessionVisible))]
    [NotifyPropertyChangedFor(nameof(IsTerminalSessionVisible))]
    [NotifyPropertyChangedFor(nameof(IsVncSessionVisible))]
    [NotifyPropertyChangedFor(nameof(IsHostLibraryVisible))]
    private bool _isSettingsVisible;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCloseError))]
    private string? _closeError;

    public SshSessionTabViewModel? SelectedSession
    {
        get => SelectedTab as SshSessionTabViewModel;
        set
        {
            if (!ReferenceEquals(SelectedTab, value))
            {
                SelectedTab = value;
            }
        }
    }

    public RdpSessionTabViewModel? SelectedRdpSession =>
        SelectedTab as RdpSessionTabViewModel;

    public TerminalSessionTabViewModel? SelectedTerminalSession =>
        SelectedTab as TerminalSessionTabViewModel;

    public VncSessionTabViewModel? SelectedVncSession =>
        SelectedTab as VncSessionTabViewModel;

    public bool IsSessionVisible =>
        SelectedTab is not null &&
        !IsSftpVisible &&
        !IsLogsVisible &&
        !IsSettingsVisible;

    public bool IsSshSessionVisible =>
        IsSessionVisible && SelectedSession is not null;

    public bool IsRdpSessionVisible =>
        IsSessionVisible && SelectedRdpSession is not null;

    public bool IsTerminalSessionVisible =>
        IsSessionVisible && SelectedTerminalSession is not null;

    public bool IsVncSessionVisible =>
        IsSessionVisible && SelectedVncSession is not null;

    public bool IsHostLibraryVisible =>
        SelectedTab is null &&
        !IsToolsVisible &&
        !IsSftpVisible &&
        !IsLogsVisible &&
        !IsSettingsVisible;

    public bool AreTitleActionsVisible =>
        IsSessionVisible ||
        IsSftpVisible;

    public bool HasCloseError => !string.IsNullOrWhiteSpace(CloseError);

    public bool HasEventLogWriteFailure
    {
        get => EventLog?.HasWriteFailure == true;
        set
        {
            if (EventLog is not null &&
                EventLog.HasWriteFailure != value)
            {
                EventLog.HasWriteFailure = value;
            }
        }
    }

    public IRelayCommand ShowHostsCommand { get; }

    public IAsyncRelayCommand ShowSftpCommand { get; }

    public IAsyncRelayCommand ShowLogsCommand { get; }

    public IRelayCommand ShowSettingsCommand { get; }

    [RelayCommand]
    private async Task ToggleAssistantAsync()
    {
        if (IsAssistantOpen)
        {
            CloseAssistant();
            return;
        }

        await OpenAssistantAsync();
    }

    private async Task OpenAssistantAsync()
    {
        IsAssistantOpen = true;
        RefreshAssistantLiveSessions();
        await Assistant.OpenAsync();
        if (!IsAssistantOpen)
        {
            Assistant.Close();
        }
    }

    internal async Task TranslateTerminalSelectionAsync(SshTerminalPaneViewModel pane)
    {
        if (!ReferenceEquals(SelectedTab, pane.Session) ||
            !ReferenceEquals(pane.Session.ActivePane, pane) || !pane.IsConnected ||
            pane.GetSelectedText() is not { } selection || string.IsNullOrWhiteSpace(selection))
        {
            return;
        }

        var revision = pane.SelectionRevision;
        var generation = pane.Session.Generation;
        if (!IsAssistantOpen)
        {
            await OpenAssistantAsync();
        }

        if (IsAssistantOpen && generation == pane.Session.Generation)
        {
            await Assistant.PreviewSelectionTranslationAsync(pane, revision, selection);
        }
    }

    [RelayCommand]
    private void CloseAssistant()
    {
        IsAssistantOpen = false;
        Assistant.Close();
    }

    [RelayCommand]
    private void OpenAiSettings()
    {
        AiSettingsRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void DismissCloseError()
    {
        CloseError = null;
    }

    public async Task ConnectHostAsync(HostProfile host)
    {
        ArgumentNullException.ThrowIfNull(host);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var latest = await GetLatestHostAsync(host.Id).ConfigureAwait(true);
        await OpenResolvedHostAsync(latest, reuseSession: false).ConfigureAwait(true);
    }

    private async Task OpenResolvedHostAsync(
        HostProfile latest,
        bool reuseSession)
    {
        if (reuseSession && FindReusableSession(latest) is { } reusable)
        {
            SelectedTab = reusable;
            return;
        }

        if (latest.Protocol == ConnectionProtocol.Rdp)
        {
            var rdp = new RdpSessionTabViewModel(
                latest,
                _rdpFactory,
                RecordSuccessfulConnectionAsync)
            {
                ConnectionReleased = ScheduleMemoryRelease
            };
            AddSession(rdp);
            SelectedTab = rdp;
            await rdp.ConnectAsync().ConfigureAwait(true);
            return;
        }

        if (latest.Protocol == ConnectionProtocol.Vnc)
        {
            if (_vncFactory is null)
            {
                throw new HostConnectionException(
                    HostConnectionError.Configuration,
                    "The VNC session is not configured.");
            }

            var vnc = new VncSessionTabViewModel(
                latest,
                _vncFactory,
                RecordSuccessfulConnectionAsync,
                _hostLibraryService.GetAsync);
            AddSession(vnc);
            SelectedTab = vnc;
            await vnc.ConnectAsync().ConfigureAwait(true);
            return;
        }

        if (latest.Protocol is ConnectionProtocol.Telnet or ConnectionProtocol.Serial or ConnectionProtocol.Local)
        {
            if (_terminalFactory is null)
            {
                throw new HostConnectionException(
                    HostConnectionError.Configuration,
                    "The terminal connection is not configured.");
            }

            var terminal = new TerminalSessionTabViewModel(
                latest,
                _terminalFactory,
                RecordSuccessfulConnectionAsync,
                _hostLibraryService.GetAsync);
            AddSession(terminal);
            SelectedTab = terminal;
            await terminal.ConnectAsync().ConfigureAwait(true);
            return;
        }

        if (latest.Protocol != ConnectionProtocol.Ssh)
        {
            throw new HostConnectionException(
                HostConnectionError.Configuration,
                "The host protocol is not supported.");
        }

        if ((latest.SshOptions ?? new SshOptions()).DefaultEntry != SshDefaultEntry.Terminal)
        {
            if (SftpBrowser is null)
            {
                throw new HostConnectionException(
                    HostConnectionError.Configuration,
                    "The SFTP browser is not configured.");
            }

            if (!await ShowSftpCoreAsync().ConfigureAwait(true))
            {
                return;
            }

            if (!await SftpBrowser.OpenHostAsync(latest).ConfigureAwait(true))
            {
                throw new HostNotFoundException(latest.Id);
            }

            return;
        }

        var session = new SshSessionTabViewModel(
            latest,
            _connectionFactory,
            RecordSuccessfulConnectionAsync,
            filesFactory: _filesFactory,
            transferQueue: _transferQueue,
            transferInteraction: TransferInteraction,
            uploadPlanner: _uploadPlanner,
            fileOperations: _fileOperations,
            remotePlanner: _remoteBatchPlanner,
            promptThemes: _appearanceSettings?.PromptThemes,
            promptTheme: _appearanceSettings?.SavedSshPromptTheme ??
                AppearancePreferences.NativePromptTheme,
            reloadHost: _hostLibraryService.GetAsync,
            addTunnel: HostLibrary.AddSshTunnelAsync);
        AddSession(session);
        SelectedTab = session;
        await session.ConnectAsync();
    }

    internal void AddSession(SessionTabViewModel session)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (_tabs.Contains(session))
        {
            return;
        }

        session.CloseRequested += OnSessionCloseRequested;
        session.PropertyChanged += OnSessionStatusChanged;
        _tabs.Add(session);
        HostLibrary.NotifySessionChanged(session.Host.Id);
        RefreshAssistantLiveSessions();
    }

    internal void MoveTab(SessionTabViewModel tab, int destination)
    {
        var index = _tabs.IndexOf(tab);
        if (index < 0 || index == destination || destination < 0 || destination >= _tabs.Count)
        {
            return;
        }

        if (ReferenceEquals(SelectedTab, tab))
        {
            // Avalonia treats Move as remove/insert. Shift neighbours to keep the active pane attached.
            var step = Math.Sign(destination - index);
            for (; index != destination; index += step)
            {
                _tabs.Move(index + step, index);
            }
        }
        else
        {
            _tabs.Move(index, destination);
        }
    }

    private void ScheduleMemoryRelease()
    {
        // Allow the tab removal, render queue and completed connection tasks to drop their references.
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(
                ScheduleMemoryRelease,
                DispatcherPriority.Background);
            return;
        }

        _pendingMemoryCollection?.Dispose();
        _pendingMemoryCollection = DispatcherTimer.RunOnce(() =>
        {
            _pendingMemoryCollection = null;
            var tabClosed = _tabClosedSinceCollection;
            _tabClosedSinceCollection = false;
            if (!_tabs.Any(tab => tab.IsConnected) &&
                !Transfers.Tasks.Any(task => task.IsActive))
            {
                _ = Task.Run(() =>
                    GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true));
            }
            else if (tabClosed)
            {
                // Reclaim large frame buffers without requesting a blocking compaction during other sessions.
                _ = Task.Run(static () => GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: false));
            }
        }, TimeSpan.FromMilliseconds(_tabClosedSinceCollection ? 250 : 1000), DispatcherPriority.Background);
    }

    private void OnSessionStatusChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(SessionTabViewModel.IsConnected) && sender is SessionTabViewModel session)
        {
            HostLibrary.NotifySessionChanged(session.Host.Id);
            if (!session.IsConnected)
            {
                ScheduleMemoryRelease();
            }
        }
    }

    internal Task<AiSettingsSnapshot> LoadAiSettingsAsync(
        CancellationToken cancellationToken = default) =>
        AiRuntimeSettingsService?.LoadAsync(cancellationToken) ??
        Task.FromResult(AiSettingsSnapshot.Empty);

    public async Task OpenHostFromLauncherAsync(Guid hostId)
    {
        if (hostId == Guid.Empty)
        {
            throw new ArgumentException("Host id is required.", nameof(hostId));
        }

        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        try
        {
            var latest = await GetLatestHostAsync(hostId).ConfigureAwait(true);
            await OpenResolvedHostAsync(latest, reuseSession: true).ConfigureAwait(true);
        }
        catch (ObjectDisposedException)
        {
            throw;
        }
        catch (HostNotFoundException)
        {
            ShowHosts();
            await HostLibrary.ReportDeletedHostAsync().ConfigureAwait(true);
        }
        catch (Exception exception)
        {
            ShowHosts();
            HostLibrary.ReportOperationError(exception);
        }
    }

    public Task CloseSessionAsync(SessionTabViewModel session)
    {
        return CloseSessionAsync(session, reportErrors: true);
    }

    private async Task CloseSessionAsync(
        SessionTabViewModel session,
        bool reportErrors)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        var index = Tabs.IndexOf(session);
        if (index < 0)
        {
            return;
        }

        try
        {
            await session.CloseByUserAsync();
        }
        catch (Exception exception)
        {
            if (reportErrors)
            {
                ReportCloseError(session is RdpSessionTabViewModel
                    ? Strings.Get("RdpCleanupError")
                    : Strings.Format("SessionCloseError", exception.Message));
                return;
            }

            throw;
        }

        Assistant.ArchiveSession(session.SessionId);
        var currentIndex = Tabs.IndexOf(session);
        if (currentIndex < 0)
        {
            return;
        }

        session.CloseRequested -= OnSessionCloseRequested;
        session.PropertyChanged -= OnSessionStatusChanged;
        if (ReferenceEquals(session, ToolSession))
        {
            ToolSession = null;
        }
        _tabs.RemoveAt(currentIndex);
        _tabClosedSinceCollection = true;
        ScheduleMemoryRelease();
        HostLibrary.NotifySessionChanged(session.Host.Id);

        _sessionUseOrder.Remove(session);
        RefreshAssistantLiveSessions();
        if (ReferenceEquals(SelectedTab, session))
        {
            SelectedTab = Tabs.Count == 0
                ? null
                : Tabs[Math.Min(currentIndex, Tabs.Count - 1)];
        }
    }

    public void Dispose()
    {
        var task = GetOrStartDispose();
        if (!task.IsCompletedSuccessfully)
        {
            _ = ObserveDisposeFailureAsync(task);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await GetOrStartDispose().ConfigureAwait(false);
    }

    private Task GetOrStartDispose()
    {
        lock (_disposeLock)
        {
            return _disposeTask ??= DisposeCoreAsync();
        }
    }

    private async Task DisposeCoreAsync()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            await Dispatcher.UIThread.InvokeAsync(DisposeCoreOnUiThreadAsync).ConfigureAwait(false);
            return;
        }

        await DisposeCoreOnUiThreadAsync().ConfigureAwait(true);
    }

    private async Task DisposeCoreOnUiThreadAsync()
    {
        Interlocked.Exchange(ref _disposed, 1);
        _pendingMemoryCollection?.Dispose();
        _pendingMemoryCollection = null;
        Assistant.Close();
        Assistant.CloseRequested -= OnAssistantCloseRequested;
        Assistant.SettingsRequested -= OnAssistantSettingsRequested;
        if (_assistantSession is not null)
        {
            _assistantSession.PropertyChanged -=
                OnAssistantSessionPropertyChanged;
            _assistantSession = null;
        }

        if (_aiSettings is not null)
        {
            _aiSettings.SettingsSaved -= OnAiSettingsSaved;
        }
        if (_appearanceSettings is not null)
        {
            _appearanceSettings.AppearanceSaved -= OnAppearanceSaved;
        }

        Palette.ThemeChanged -= OnThemeChanged;
        HostLibrary.QuickLauncherRequested -= OnQuickLauncherRequested;
        LeaveSettings();

        Exception? failure = null;
        try
        {
            await StopTransfersAsync().ConfigureAwait(true);
        }
        catch (Exception exception)
        {
            failure = exception;
        }

        if (_sftpSuspension is { } suspension)
        {
            try
            {
                await suspension.ConfigureAwait(true);
            }
            catch (Exception exception)
            {
                failure ??= exception;
            }
        }

        foreach (var session in _tabs.ToArray())
        {
            session.CloseRequested -= OnSessionCloseRequested;
            session.PropertyChanged -= OnSessionStatusChanged;
            try
            {
                await session.DisposeAsync();
            }
            catch (Exception exception)
            {
                failure ??= exception;
            }
        }

        _tabs.Clear();

        _sessionUseOrder.Clear();
        SelectedTab = null;
        List<Exception>? failures = null;
        if (SftpBrowser is not null)
        {
            try
            {
                await SftpBrowser.DisposeAsync().ConfigureAwait(true);
            }
            catch (Exception exception)
            {
                (failures ??= []).Add(exception);
            }
        }

        if (EventLog is not null)
        {
            EventLog.PropertyChanged -= OnEventLogPropertyChanged;
        }

        EventLog?.CancelPending();
        Transfers.TaskAdded -= OnTransferTaskAdded;
        Transfers.Dispose();
        TransferInteraction.Dispose();

        if (failure is not null)
        {
            (failures ??= []).Add(failure);
        }

        try
        {
            Assistant.Dispose();
        }
        catch (Exception exception)
        {
            (failures ??= []).Add(exception);
        }

        try
        {
            await HostLibrary.DisposeAsync().ConfigureAwait(true);
        }
        catch (Exception exception)
        {
            (failures ??= []).Add(exception);
        }

        if (failures is not null)
        {
            throw new AggregateException(
                "The workspace could not close all resources.",
                failures);
        }
    }

    private async Task StopTransfersAsync()
    {
        var queue = _transferQueue;
        if (queue is null)
        {
            return;
        }

        TransferInteraction.CancelPendingRequests();
        if (queue is IPausableTransferQueue pausable)
        {
            pausable.PauseAll();
        }
        else
        {
            foreach (var task in queue.GetTasks().Where(task => !task.IsFinished))
            {
                queue.Cancel(task.Id);
            }
        }

        using var timeout = new CancellationTokenSource(
            TimeSpan.FromSeconds(10));
        try
        {
            await queue.WaitForIdleAsync(timeout.Token).ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            throw new TimeoutException(
                "The transfer queue did not stop before the workspace closed.");
        }
    }

    private async Task ObserveDisposeFailureAsync(Task disposeTask)
    {
        try
        {
            await disposeTask.ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            ReportCloseError(Strings.Format("WorkspaceCloseError", exception.Message));
        }
    }

    private void OnTransferTaskAdded(object? sender, EventArgs e)
    {
        if (Volatile.Read(ref _disposed) == 0)
        {
            TransferTaskAdded?.Invoke(this, EventArgs.Empty);
        }
    }

    partial void OnSelectedTabChanged(
        SessionTabViewModel? oldValue,
        SessionTabViewModel? newValue)
    {
        oldValue?.SetSelected(false);
        newValue?.SetSelected(true);
        OnPropertyChanged(nameof(SelectedSession));
        OnPropertyChanged(nameof(SelectedRdpSession));
        OnPropertyChanged(nameof(SelectedTerminalSession));
        OnPropertyChanged(nameof(SelectedVncSession));
        if (newValue is not null)
        {
            _sessionUseOrder[newValue] = ++_sessionUseSequence;
            Interlocked.Increment(ref _navigationVersion);
            LeaveTools();
            LeaveSettings();
            LeaveSftp();
            IsSftpVisible = false;
            LeaveLogs();
        }

        UpdateAssistantSession();
    }

    private void ShowHosts()
    {
        Interlocked.Increment(ref _navigationVersion);
        LeaveTools();
        LeaveSettings();
        LeaveSftp();
        LeaveLogs();
        IsSftpVisible = false;
        SelectedTab = null;
        HostLibrary.RequestSearchFocus();
    }

    private void ShowSettings()
    {
        if (_appearanceSettings is null || IsSettingsVisible)
        {
            return;
        }

        Interlocked.Increment(ref _navigationVersion);
        LeaveTools();
        LeaveSftp();
        LeaveLogs();
        IsSftpVisible = false;
        SelectedTab = null;
        _appearanceSettings.BeginEdit();
        IsSettingsVisible = true;
    }

    private void LeaveSettings()
    {
        if (!IsSettingsVisible)
        {
            return;
        }

        IsSettingsVisible = false;
        _appearanceSettings?.LeavePreview();
    }

    public void ShowSelectedSession()
    {
        if (SelectedTab is not null)
        {
            Interlocked.Increment(ref _navigationVersion);
            LeaveSettings();
            LeaveSftp();
            IsSftpVisible = false;
            LeaveLogs();
        }
    }

    private async Task ShowSftpAsync()
    {
        await ShowSftpCoreAsync().ConfigureAwait(true);
    }

    private async Task<bool> ShowSftpCoreAsync()
    {
        var browser = SftpBrowser;
        if (browser is null)
        {
            return false;
        }

        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var navigationVersion = Volatile.Read(ref _navigationVersion);
        if (_sftpSuspension is { } suspension)
        {
            await suspension.ConfigureAwait(true);
        }

        if (Volatile.Read(ref _disposed) != 0 ||
            navigationVersion != Volatile.Read(ref _navigationVersion))
        {
            return false;
        }

        LeaveTools();
        LeaveLogs();
        LeaveSettings();
        IsSftpVisible = true;
        SelectedTab = null;
        try
        {
            await browser.InitializeAsync().ConfigureAwait(true);
            await browser.RefreshEndpointsAsync().ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
            browser.ReportNotice(SftpText.ReadDirectoryFailed, null);
        }

        return IsSftpVisible &&
               navigationVersion == Volatile.Read(ref _navigationVersion);
    }

    private void LeaveSftp()
    {
        if (!IsSftpVisible)
        {
            return;
        }

        Interlocked.Increment(ref _navigationVersion);
        IsSftpVisible = false;
        if (SftpBrowser is not null)
        {
            var previous = _sftpSuspension ?? Task.CompletedTask;
            _sftpSuspension = SuspendSftpAfterAsync(previous);
        }
    }

    private void LeaveLogs()
    {
        if (!IsLogsVisible)
        {
            return;
        }

        IsLogsVisible = false;
        EventLog?.CancelPending();
    }

    private async Task ShowLogsAsync()
    {
        var eventLog = EventLog;
        if (eventLog is null)
        {
            return;
        }

        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        Interlocked.Increment(ref _navigationVersion);
        LeaveTools();
        LeaveSettings();
        LeaveSftp();
        IsSftpVisible = false;
        SelectedTab = null;
        IsLogsVisible = true;
        await eventLog.ActivateAsync().ConfigureAwait(true);
    }

    private async Task SuspendSftpAfterAsync(Task previous)
    {
        await previous.ConfigureAwait(true);
        await SuspendSftpObservedAsync().ConfigureAwait(true);
    }

    private async Task SuspendSftpObservedAsync()
    {
        try
        {
            await SftpBrowser!.SuspendAsync().ConfigureAwait(true);
        }
        catch (Exception)
        {
            ReportCloseError(SftpText.CloseSessionFailed);
        }
    }

    private async Task SyncSshTunnelsAsync()
    {
        foreach (var session in Sessions)
        {
            if (HostLibrary.FindHost(session.Host.Id) is { } host)
            {
                await session.Tunnels.ReloadRulesAsync(host);
            }
        }
    }

    private async Task RecordSuccessfulConnectionAsync(
        HostProfile host,
        CancellationToken cancellationToken)
    {
        var updated = await _hostLibraryService.RecordSuccessfulConnectionAsync(
            host,
            _timeProvider.GetUtcNow(),
            cancellationToken);
        if (updated is not null && Volatile.Read(ref _disposed) == 0)
        {
            await HostLibrary.RefreshCommand.ExecuteAsync(null);
        }
    }

    private void OnSessionCloseRequested(SessionTabViewModel session)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            _ = CloseSessionObservedAsync(session);
            return;
        }

        Dispatcher.UIThread.Post(() => _ = CloseSessionObservedAsync(session));
    }

    private void UpdateAssistantSession()
    {
        var session = SelectedTab;
        if (!ReferenceEquals(_assistantSession, session))
        {
            if (_assistantSession is not null)
            {
                _assistantSession.PropertyChanged -=
                    OnAssistantSessionPropertyChanged;
            }

            _assistantSession = session;
            if (_assistantSession is not null)
            {
                _assistantSession.PropertyChanged +=
                    OnAssistantSessionPropertyChanged;
            }
        }

        Assistant.BindSession(
            session?.SessionId,
            session?.Host,
            session?.IsConnected == true,
            session is SshSessionTabViewModel ssh
                ? ssh.ActivePane?.PaneId
                : null);
        Assistant.BindSshActionSession(session as SshSessionTabViewModel);
    }

    private void OnAssistantSessionPropertyChanged(
        object? sender,
        PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SshSessionTabViewModel.IsFileDockVisible))
        {
            Assistant.InvalidateChangedSshTargets(
                (sender as SessionTabViewModel)?.SessionId);
            return;
        }

        if (e.PropertyName is not ("State" or "Generation" or
            nameof(SshSessionTabViewModel.ActivePane)))
        {
            return;
        }

        Assistant.InvalidateSessionState();
        UpdateAssistantSession();
    }

    private void OnAssistantCloseRequested(object? sender, EventArgs e)
    {
        CloseAssistant();
    }

    private void RefreshAssistantLiveSessions()
    {
        Assistant.UpdateLiveSessions(
            _tabs.Select(static session => session.SessionId));
    }

    private void OnAssistantSettingsRequested(object? sender, EventArgs e)
    {
        AiSettingsRequested?.Invoke(this, EventArgs.Empty);
    }

    private void OnAiSettingsSaved(
        object? sender,
        EventArgs e)
    {
        _ = Assistant.NotifySettingsSavedAsync();
        if (_appearanceSettings?.TranslationProvider == PublicDescriptionTranslationService.CurrentAi)
        {
            _appearanceSettings.NotifyTranslationDestinationChanged();
        }
    }

    private void ApplyConnectionDefaults()
    {
        if (_appearanceSettings?.SavedPreferences is not { } preferences)
        {
            return;
        }

        HostLibrary.DefaultProtocolIndex = preferences.DefaultProtocolIndex;
        if (SftpBrowser is not null)
        {
            SftpBrowser.InitialLocalDirectory = preferences.InitialLocalDirectory;
        }
    }

    private void OnAppearanceSaved(object? sender, EventArgs e)
    {
        ApplyConnectionDefaults();
        var theme = _appearanceSettings?.SavedSshPromptTheme ??
            AppearancePreferences.NativePromptTheme;
        foreach (var session in _tabs.OfType<SshSessionTabViewModel>())
        {
            session.SetPromptTheme(theme);
        }
    }

    private async Task CloseSessionObservedAsync(SessionTabViewModel session)
    {
        try
        {
            await CloseSessionAsync(session).ConfigureAwait(true);
        }
        catch (Exception exception)
        {
            ReportCloseError(session is RdpSessionTabViewModel
                ? Strings.Get("RdpCleanupError")
                : Strings.Format("SessionCloseError", exception.Message));
        }
    }

    private int CountHostSessions(Guid hostId)
    {
        return Tabs.Count(session => session.Host.Id == hostId) +
               (SftpBrowser?.CountOpenPanes(hostId) ?? 0);
    }

    private async Task CloseHostSessionsForDeleteAsync(Guid hostId)
    {
        List<Exception>? failures = null;
        if (SftpBrowser is not null)
        {
            try
            {
                await SftpBrowser.CloseHostForDeleteAsync(hostId).ConfigureAwait(true);
            }
            catch (Exception exception)
            {
                (failures ??= []).Add(exception);
            }
        }

        foreach (var session in Tabs
                     .Where(candidate => candidate.Host.Id == hostId)
                     .ToArray())
        {
            try
            {
                await CloseSessionAsync(session, reportErrors: false);
            }
            catch (Exception exception)
            {
                (failures ??= []).Add(exception);
            }
        }

        if (failures is not null)
        {
            throw new InvalidOperationException(
                "One or more host resources could not be closed.",
                new AggregateException(failures));
        }
    }

    private void OnThemeChanged(object? sender, EventArgs e)
    {
        foreach (var session in Tabs.OfType<SshSessionTabViewModel>())
        {
            session.ApplyTheme();
        }

        foreach (var session in Tabs.OfType<TerminalSessionTabViewModel>())
        {
            session.ApplyTheme();
        }
    }

    private void OnEventLogPropertyChanged(
        object? sender,
        PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(EventLogViewModel.HasWriteFailure))
        {
            OnPropertyChanged(nameof(HasEventLogWriteFailure));
        }
    }

    internal void ReportCloseError(string message)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            CloseError = message;
            return;
        }

        Dispatcher.UIThread.Post(() => CloseError = message);
    }

    private SessionTabViewModel? FindReusableSession(HostProfile latest)
    {
        return Tabs
            .Where(candidate =>
                candidate.Host.Id == latest.Id &&
                candidate.CanReuse &&
                HostIdentityComparer.AreSameEndpoint(candidate.Host, latest))
            .OrderByDescending(candidate => candidate.IsConnected)
            .ThenByDescending(candidate => _sessionUseOrder.GetValueOrDefault(candidate))
            .FirstOrDefault();
    }

    private SessionTabViewModel? FindConnectedSession(HostProfile host)
    {
        return Tabs.FirstOrDefault(candidate =>
            candidate.Host.Id == host.Id &&
            candidate.IsConnected &&
            HostIdentityComparer.AreSameEndpoint(candidate.Host, host));
    }

    private async Task<HostProfile> GetLatestHostAsync(Guid hostId)
    {
        return await _hostLibraryService.GetAsync(hostId).ConfigureAwait(true)
            ?? throw new HostNotFoundException(hostId);
    }

    private void OnQuickLauncherRequested(object? sender, EventArgs e)
    {
        if (Volatile.Read(ref _disposed) == 0)
        {
            QuickLauncherRequested?.Invoke(this, EventArgs.Empty);
        }
    }
}
