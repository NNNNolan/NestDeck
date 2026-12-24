using System.Text;
using System.Threading.Channels;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NestDeck.Core.AI;
using NestDeck.Core.Connections;
using NestDeck.Core.Hosts;
using NestDeck.Services.Ai;
using NestDeck.Services.Files;
using NestDeck.Services.Sessions;
using NestDeck.Services.Transfers;
using NestDeck.Ssh.OhMyPosh;
using NestDeck.Models.Sessions;
using NestDeck.Resources;
using NestDeck.Transfers;
using TKCode.Terminal.Core;

namespace NestDeck.ViewModels.Sessions;

public sealed partial class SshSessionTabViewModel : SessionTabViewModel
{
    private readonly List<AiMessage> _inlineHistory = [];
    private readonly Guid _inlineConversationId = Guid.NewGuid();
    private AiChatService? _inlineService;
    private AiChatPreview? _lastInlinePreview;

    internal async Task<AiChatPreview> PrepareInlineAsync(
        AiChatService service, string payload, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        _inlineService = service;
        var preview = await service.PrepareInlineTaskAsync(_inlineConversationId, Host, payload, cancellationToken);
        if (!preview.SharesConfiguration(_lastInlinePreview))
        {
            _inlineHistory.Clear();
        }

        return preview;
    }

    internal IReadOnlyList<AiMessage> InlineHistory => _inlineHistory.ToArray();

    internal void RememberInlineTurn(AiChatPreview preview, string response)
    {
        _lastInlinePreview = preview;
        _inlineHistory.Add(new AiMessage(AiRole.User, preview.LocalText));
        _inlineHistory.Add(new AiMessage(AiRole.Assistant, response));
        while (_inlineHistory.Count > AiChatService.MaximumEarlierMessages ||
               _inlineHistory.Sum(message => message.Content.Length) > AiChatService.MaximumHistoryCharacters)
        {
            _inlineHistory.RemoveRange(0, 2);
        }
    }

    private readonly ISshConnectionFactory _factory;
    private readonly IPausableTransferQueue? _pausableTransfers;
    private readonly Func<HostProfile, CancellationToken, Task>? _connected;
    private readonly SshSessionRuntime _runtime;
    private readonly OhMyPoshThemeStore? _promptThemes;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Task _changeTask;
    private readonly object _disposeLock = new();
    private SessionLayoutNode _rootLayout;
    private SshTerminalPaneViewModel? _activePane;
    private HostConnectionError? _lastConnectionError;
    private CancellationTokenSource? _attempt;
    private Task? _disposeTask;
    private long? _autoOpenedFileGeneration;
    private int _operationVersion;
    private long _inputEpoch;
    private int _closeNotified;
    private int _disposed;
    private bool _hasConnected;
    private bool _isSplitting;

    public SshSessionTabViewModel(
        HostProfile host,
        ISshConnectionFactory factory,
        Func<HostProfile, CancellationToken, Task>? connected = null,
        ISftpConnectionFactory? filesFactory = null,
        ITransferQueue? transferQueue = null,
        ISshConnectionInteraction? transferInteraction = null,
        LocalUploadBatchPlanner? uploadPlanner = null,
        SftpFileOperations? fileOperations = null,
        RemoteFileBatchPlanner? remotePlanner = null,
        OhMyPoshThemeStore? promptThemes = null,
        string promptTheme = "native",
        Func<Guid, CancellationToken, Task<HostProfile?>>? reloadHost = null,
        Func<HostProfile, SshTunnel, CancellationToken, Task<HostProfile>>? addTunnel = null)
        : base(host, reloadHost)
    {
        _factory = factory ?? throw new ArgumentNullException(nameof(factory));
        _pausableTransfers = transferQueue as IPausableTransferQueue;
        _connected = connected;
        _promptThemes = promptThemes;
        _promptTheme = promptTheme;
        if (filesFactory is not null)
        {
            var files = new SshFileDockViewModel(
                host,
                filesFactory,
                transferQueue,
                transferInteraction,
                uploadPlanner,
                fileOperations,
                remotePlanner,
                reloadHost);
            files.CloseRequested += OnFileDockCloseRequested;
            Files = files;
        }

        Interaction = new SshConnectionInteractionViewModel { FileInteraction = Files?.Pane.Interaction };
        _runtime = new SshSessionRuntime(host, factory, Interaction);
        Tunnels = new SshTunnelsViewModel(_runtime, SetNotice, addTunnel);
        Monitor = new SshMonitorViewModel(_runtime, host, Endpoint);
        Monitor.SetSelected(IsSelected);
        Monitor.SyncSession(State, Generation, _runtime.CanSampleMonitor);
        Docker = new SshDockerListViewModel(_runtime, host);
        Docker.SyncSession(State, Generation);

        var pane = new SshTerminalPaneViewModel(this);
        _rootLayout = new SessionPaneNode(pane);
        _activePane = pane;
        pane.IsActive = true;
        _changeTask = Task.Run(ReadChangesAsync);
        RefreshLayoutState();
    }

    public override Guid SessionId => _runtime.Id;

    public string Endpoint
    {
        get
        {
            var address = Host.Address.Contains(':', StringComparison.Ordinal) &&
                          !Host.Address.StartsWith("[", StringComparison.Ordinal)
                ? $"[{Host.Address}]"
                : Host.Address;
            var endpoint = $"{Host.Username}@{address}";
            return Host.Port == 22 ? endpoint : $"{endpoint}:{Host.Port}";
        }
    }

    public SshConnectionInteractionViewModel Interaction { get; }

    public SshFileDockViewModel? Files { get; }

    public SshMonitorViewModel Monitor { get; }

    public SshTunnelsViewModel Tunnels { get; }

    public SshDockerListViewModel Docker { get; }

    public SessionLayoutNode RootLayout => _rootLayout;

    public IReadOnlyList<SshTerminalPaneViewModel> Panes => _rootLayout.Panes.ToArray();

    public int PaneCount => Panes.Count;

    public string PaneCountLabel => Strings.Format(PaneCount == 1 ? "TerminalOnePane" : "TerminalPaneCount", PaneCount);

    public override string TabTitle => PaneCount == 1
        ? Host.Name
        : Strings.Format("SessionTabTitle", Host.Name, PaneCount);

    public override string TabAccessibleName => Strings.Format(
        "SessionTabAccessible",
        Host.Name,
        Endpoint,
        PaneStateLabel,
        PaneCount);

    public long Generation => _runtime.Generation;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ReconnectCommand))]
    [NotifyCanExecuteChangedFor(nameof(SplitRightCommand))]
    [NotifyCanExecuteChangedFor(nameof(SplitDownCommand))]
    [NotifyCanExecuteChangedFor(nameof(ToggleFilesCommand))]
    [NotifyCanExecuteChangedFor(nameof(ToggleMonitorCommand))]
    [NotifyPropertyChangedFor(nameof(CanToggleFiles))]
    [NotifyPropertyChangedFor(nameof(CanToggleMonitor))]
    [NotifyPropertyChangedFor(nameof(CanOpenDocker))]
    private SshSessionState _state = SshSessionState.Created;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ReconnectCommand))]
    [NotifyCanExecuteChangedFor(nameof(SplitRightCommand))]
    [NotifyCanExecuteChangedFor(nameof(SplitDownCommand))]
    private bool _isBusy;

    [ObservableProperty]
    private bool _isStatusVisible = true;

    [ObservableProperty]
    private bool _isSelected = true;

    [ObservableProperty]
    private string _statusTitle = Strings.Get("SessionCreated");

    [ObservableProperty]
    private string _statusDescription = Strings.Get("SessionCreatedDescription");

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ReconnectCommand))]
    private bool _canReconnect;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CancelConnectionCommand))]
    private bool _canCancel;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SplitRightCommand))]
    [NotifyCanExecuteChangedFor(nameof(SplitDownCommand))]
    private bool _canSplit;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNotice))]
    private string? _notice;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CloseFileDockCommand))]
    private bool _isFileDockVisible;

    [ObservableProperty]
    private bool _isMonitorVisible;

    public override bool IsConnected => State == SshSessionState.Connected;

    // SSH connections can run independently in parallel tabs.
    internal override bool CanReuse => false;

    public bool CanToggleFiles => Files is not null && IsConnected;

    public bool CanToggleMonitor =>
        Volatile.Read(ref _disposed) == 0 &&
        State != SshSessionState.Closed;

    public bool CanOpenDocker =>
        Volatile.Read(ref _disposed) == 0 &&
        State != SshSessionState.Closed;

    private bool CanCloseFileDock => Files is not null && IsFileDockVisible;

    public bool HasNotice => !string.IsNullOrWhiteSpace(Notice);

    public string PaneStateLabel => DescribeStateLabel(State);

    public SshTerminalPaneViewModel? ActivePane => _activePane;

    public Task ConnectAsync() => RunConnectionAsync();

    public void ActivatePane(SshTerminalPaneViewModel pane)
    {
        ArgumentNullException.ThrowIfNull(pane);
        if (Volatile.Read(ref _disposed) != 0 ||
            _activePane == pane ||
            !Panes.Contains(pane))
        {
            return;
        }

        if (_activePane is not null)
        {
            _activePane.IsActive = false;
        }

        Interlocked.Increment(ref _inputEpoch);
        _activePane = pane;
        pane.IsActive = true;
        OnPropertyChanged(nameof(ActivePane));
    }

    public Task SendKeyInputAsync(SshTerminalPaneViewModel source, byte[] data)
    {
        return SendToActivePaneAsync(source, data);
    }

    public Task SendMouseInputAsync(SshTerminalPaneViewModel source, byte[] data)
    {
        return SendToActivePaneAsync(source, data);
    }

    public Task SendTextInputAsync(SshTerminalPaneViewModel source, string text)
    {
        return text.Length == 0
            ? Task.CompletedTask
            : SendToActivePaneAsync(source, Encoding.UTF8.GetBytes(text));
    }

    public async Task SendFocusAsync(SshTerminalPaneViewModel source, bool focused)
    {
        if (source != _activePane)
        {
            return;
        }

        if (focused && !IsSelected)
        {
            return;
        }

        var data = source.EncodeFocus(focused);
        if (data.Length == 0)
        {
            return;
        }

        CancellationToken token;
        try
        {
            token = _lifetime.Token;
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        var epoch = focused ? Volatile.Read(ref _inputEpoch) : (long?)null;
        await source.WriteAsync(data, token, epoch).ConfigureAwait(false);
    }

    internal override void SetSelected(bool selected)
    {
        IsSelected = selected;
    }

    public async Task ClosePaneAsync(SshTerminalPaneViewModel pane)
    {
        ArgumentNullException.ThrowIfNull(pane);
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        CancellationToken token;
        try
        {
            token = _lifetime.Token;
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        var runtimePaneId = pane.RuntimePaneId;
        if (runtimePaneId is { } id)
        {
            try
            {
                await _runtime.ClosePaneAsync(id).ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (InvalidOperationException exception)
            {
                SetNotice(Strings.Format("ClosePaneError", exception.Message));
                return;
            }
            catch (Exception exception)
            {
                SetNotice(Strings.Format("ClosePaneError", exception.Message));
                if (_runtime.Panes.Any(candidate => candidate.Id == id))
                {
                    return;
                }
            }
        }

        await ApplyPaneClosureAsync(pane).ConfigureAwait(false);
    }

    public void ApplyTheme()
    {
        foreach (var pane in Panes)
        {
            pane.ApplyTheme();
        }
    }

    public override async ValueTask DisposeAsync()
    {
        var task = GetOrStartDispose();
        await task.ConfigureAwait(false);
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
        Interlocked.Exchange(ref _disposed, 1);
        Interlocked.Increment(ref _operationVersion);
        CancelAttempt();
        _inlineService?.ForgetConversation(_inlineConversationId);
        Monitor.Dispose();
        Docker.Dispose();
        try
        {
            _lifetime.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        var errors = new List<Exception>();
        try
        {
            await DisposeInteractionAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            errors.Add(exception);
        }

        try
        {
            await _runtime.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            errors.Add(exception);
        }
        finally
        {
            _lifetime.Dispose();
            try
            {
                await _changeTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }

        try
        {
            await RunOnUiThreadAsync(() => Tunnels.DisposeAsync().AsTask()).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            errors.Add(exception);
        }

        try
        {
            await DisposePanesAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            errors.Add(exception);
        }

        try
        {
            await DisposeFilesAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            errors.Add(exception);
        }

        if (errors.Count > 0)
        {
            throw new AggregateException("The SSH session could not be fully closed.", errors);
        }
    }

    private async Task DisposeInteractionAsync()
    {
        await RunOnUiThreadAsync(() =>
        {
            Interaction.Dispose();
            return Task.CompletedTask;
        }).ConfigureAwait(false);
    }

    private async Task DisposePanesAsync()
    {
        await RunOnUiThreadAsync(DisposePanesOnUiThreadAsync).ConfigureAwait(false);
    }

    private async Task DisposeFilesAsync()
    {
        await RunOnUiThreadAsync(async () =>
        {
            if (Files is not { } files)
            {
                return;
            }

            files.CloseRequested -= OnFileDockCloseRequested;
            IsFileDockVisible = false;
            await files.DisposeAsync();
        }).ConfigureAwait(false);
    }

    private async Task DisposePanesOnUiThreadAsync()
    {
        _inlineHistory.Clear();
        _lastInlinePreview = null;
        Exception? failure = null;
        foreach (var pane in Panes)
        {
            try
            {
                await pane.DisposeAsync().ConfigureAwait(true);
            }
            catch (Exception exception)
            {
                failure ??= exception;
            }
        }

        if (failure is not null)
        {
            throw failure;
        }
    }

    internal void PaneExited(SshTerminalPaneViewModel pane, long generation)
    {
        if (State != SshSessionState.Connected ||
            _runtime.Generation != generation ||
            pane.CurrentHandleGeneration != generation)
        {
            return;
        }

        _ = CloseExitedPaneAsync(pane, generation);
    }

    private async Task CloseExitedPaneAsync(
        SshTerminalPaneViewModel pane,
        long generation)
    {
        if (_runtime.Generation != generation ||
            pane.CurrentHandleGeneration != generation)
        {
            return;
        }

        try
        {
            await ClosePaneAsync(pane).ConfigureAwait(true);
        }
        catch (Exception exception)
        {
            if (Volatile.Read(ref _disposed) == 0)
            {
                SetNotice(Strings.Format("ClosePaneError", exception.Message));
            }
        }
    }

    internal void ReportPaneFailure(SshTerminalPaneViewModel pane, Exception exception)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (Dispatcher.UIThread.CheckAccess())
        {
            SetNotice(Strings.Format("TerminalOperationError", exception.Message));
            return;
        }

        Dispatcher.UIThread.Post(
            () => ReportPaneFailure(pane, exception),
            DispatcherPriority.Background);
    }

    internal long InputEpoch => Volatile.Read(ref _inputEpoch);

    internal bool IsInputAllowed(long epoch)
    {
        return Volatile.Read(ref _disposed) == 0 &&
               IsSelected &&
               epoch == Volatile.Read(ref _inputEpoch);
    }

    [RelayCommand(CanExecute = nameof(CanReconnect))]
    private Task ReconnectAsync() => RunConnectionAsync();

    private bool CanDisconnect() => IsConnected;

    [RelayCommand(CanExecute = nameof(CanDisconnect))]
    private async Task DisconnectAsync()
    {
        _pausableTransfers?.PauseForHost(Host.Id);
        try
        {
            await _runtime.DisconnectAsync().ConfigureAwait(true);
        }
        catch (Exception exception)
        {
            SetNotice(Strings.Format("TerminalOperationError", exception.Message));
        }
    }

    [RelayCommand(CanExecute = nameof(CanCancel))]
    private void CancelConnection()
    {
        CancelAttempt();
    }

    [RelayCommand(CanExecute = nameof(CanSplit))]
    private Task SplitRightAsync() => SplitAsync(SessionSplitDirection.Right);

    [RelayCommand(CanExecute = nameof(CanSplit))]
    private Task SplitDownAsync() => SplitAsync(SessionSplitDirection.Down);

    [RelayCommand]
    private void DismissNotice() => Notice = null;

    [RelayCommand(CanExecute = nameof(CanToggleFiles))]
    private Task ToggleFilesAsync()
    {
        if (Files is not { } files || !CanToggleFiles)
        {
            return Task.CompletedTask;
        }

        if (IsFileDockVisible)
        {
            return CloseFileDockAsync();
        }

        IsFileDockVisible = true;
        return OpenFileDockAsync(files, Generation);
    }

    [RelayCommand(CanExecute = nameof(CanToggleMonitor))]
    private void ToggleMonitor() => IsMonitorVisible = !IsMonitorVisible;

    [RelayCommand(CanExecute = nameof(CanCloseFileDock))]
    private async Task CloseFileDockAsync()
    {
        IsFileDockVisible = false;
        if (Files is not { } files)
        {
            return;
        }

        try
        {
            await files.CancelIncompleteOpenAsync().ConfigureAwait(true);
        }
        catch (Exception exception)
        {
            if (Volatile.Read(ref _disposed) == 0)
            {
                files.ReportUnexpected(exception);
            }
        }
    }

    internal void EnsureFileDockForConnectedGeneration(long generation)
    {
        if (Volatile.Read(ref _disposed) != 0 ||
            Files is not { } files ||
            !IsConnected ||
            generation != Generation ||
            _autoOpenedFileGeneration == generation ||
            !(Host.SshOptions ?? new SshOptions()).OpenSftpOnConnected)
        {
            return;
        }

        _autoOpenedFileGeneration = generation;
        IsFileDockVisible = true;
        _ = OpenFileDockAsync(files, generation);
    }

    partial void OnIsSelectedChanged(bool value)
    {
        Interlocked.Increment(ref _inputEpoch);
        Monitor.SetSelected(value);
        if (!value)
        {
            if (_activePane is not null)
            {
                _ = SendFocusAsync(_activePane, focused: false);
            }
        }

        RefreshLayoutState();
    }

    partial void OnIsMonitorVisibleChanged(bool value) =>
        Monitor.SetVisible(value);

    private async Task RunConnectionAsync()
    {
        if (Volatile.Read(ref _disposed) != 0 || IsBusy || State == SshSessionState.Connected)
        {
            return;
        }

        StartFileDockReset(Generation);
        var retry = State != SshSessionState.Created;
        var needsStart = !_hasConnected && _runtime.Panes.Count == 0;
        var version = Interlocked.Increment(ref _operationVersion);
        Interlocked.Increment(ref _inputEpoch);
        var attempt = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _attempt = attempt;
        IsBusy = true;
        CanCancel = true;
        CanReconnect = false;
        CanSplit = false;
        Notice = null;
        SetState(
            needsStart
                ? SshSessionState.Connecting
                : SshSessionState.Reconnecting,
            error: null);

        try
        {
            if (retry)
            {
                if (!await RefreshHostForReconnectAsync(attempt.Token))
                {
                    SetState(SshSessionState.Failed, HostConnectionError.Configuration);
                    return;
                }

                _runtime.UpdateHostForReconnect(Host);
                await Tunnels.ReloadRulesAsync(Host);
            }

            if (needsStart)
            {
                var handles = await _runtime
                    .StartAsync(_activePane?.PtySize ?? new PtySize(), attempt.Token)
                    .ConfigureAwait(true);
                if (version != Volatile.Read(ref _operationVersion))
                {
                    return;
                }

                await AttachHandlesAsync(handles, initial: true).ConfigureAwait(true);
            }
            else
            {
                var handles = await _runtime
                    .ReconnectAsync(attempt.Token)
                    .ConfigureAwait(true);
                if (version != Volatile.Read(ref _operationVersion))
                {
                    return;
                }

                await AttachHandlesAsync(handles, initial: false).ConfigureAwait(true);
            }

            _hasConnected = true;
            SetState(SshSessionState.Connected, error: null);
            EnsureFileDockForConnectedGeneration(_runtime.Generation);
            if (_connected is not null)
            {
                try
                {
                    await _connected(Host, attempt.Token).ConfigureAwait(true);
                }
                catch (OperationCanceledException) when (attempt.IsCancellationRequested)
                {
                }
                catch (Exception exception)
                {
                    SetNotice(Strings.Format("ConnectionRecordError", exception.Message));
                }
            }
        }
        catch (OperationCanceledException) when (attempt.IsCancellationRequested)
        {
            if (version == Volatile.Read(ref _operationVersion))
            {
                SetState(SshSessionState.Canceled, error: _runtime.Panes.Count == 0
                    ? null
                    : HostConnectionError.Disconnected);
            }
        }
        catch (Exception exception)
        {
            if (version != Volatile.Read(ref _operationVersion))
            {
                return;
            }

            var hostError = FindHostError(exception);
            SetState(
                SshSessionState.Failed,
                hostError?.Error ?? HostConnectionError.Network);
        }
        finally
        {
            if (ReferenceEquals(_attempt, attempt))
            {
                _attempt = null;
            }

            attempt.Dispose();
            if (version == Volatile.Read(ref _operationVersion))
            {
                IsBusy = false;
                CanCancel = false;
                RefreshConnectionCapabilities();
            }
        }
    }

    private async Task SplitAsync(SessionSplitDirection direction)
    {
        var active = _activePane;
        if (active is null ||
            !CanSplit ||
            Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        _isSplitting = true;
        CanSplit = false;
        var token = _lifetime.Token;
        SshPaneHandle? handle = null;
        SshTerminalPaneViewModel? pane = null;
        var added = false;
        try
        {
            handle = await _runtime
                .OpenPaneAsync(active.PtySize, token)
                .ConfigureAwait(true);
            if (Volatile.Read(ref _disposed) != 0)
            {
                await _runtime.ClosePaneAsync(handle.Id).ConfigureAwait(false);
                return;
            }

            pane = new SshTerminalPaneViewModel(this);
            await pane.AttachAsync(handle).ConfigureAwait(true);
            var split = new SessionSplitNode(
                direction,
                new SessionPaneNode(active),
                new SessionPaneNode(pane));
            _rootLayout = ReplacePane(_rootLayout, active, split);
            added = true;
            OnPropertyChanged(nameof(RootLayout));
            ActivatePane(pane);
            RefreshLayoutState();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            SetNotice(Strings.Format("SplitPaneError", exception.Message));
            if (handle is not null)
            {
                try
                {
                    await _runtime.ClosePaneAsync(handle.Id).ConfigureAwait(false);
                }
                catch (Exception cleanupException)
                {
                    SetNotice(Strings.Format("SplitPaneError", cleanupException.Message));
                }
            }

            if (pane is not null && !added)
            {
                try
                {
                    await pane.DisposeAsync().ConfigureAwait(true);
                }
                catch (Exception cleanupException)
                {
                    SetNotice(Strings.Format("SplitPaneError", cleanupException.Message));
                }
            }
        }
        finally
        {
            _isSplitting = false;
            RefreshConnectionCapabilities();
        }
    }

    private async Task AttachHandlesAsync(IReadOnlyList<SshPaneHandle> handles, bool initial)
    {
        if (initial)
        {
            if (handles.Count != 1)
            {
                throw new InvalidOperationException("The initial SSH connection returned an unexpected pane count.");
            }

            var pane = _activePane ?? Panes.First();
            await pane.AttachAsync(handles[0]).ConfigureAwait(true);
            return;
        }

        var byId = handles.ToDictionary(handle => handle.Id);
        foreach (var pane in Panes)
        {
            if (pane.RuntimePaneId is not { } id ||
                !byId.TryGetValue(id, out var handle))
            {
                throw new InvalidOperationException("The SSH reconnect did not preserve the pane layout.");
            }

            await pane.AttachAsync(handle).ConfigureAwait(true);
        }
    }

    private async Task DetachPanesAsync()
    {
        Exception? failure = null;
        foreach (var pane in Panes)
        {
            try
            {
                await pane.DetachAsync().ConfigureAwait(true);
            }
            catch (Exception exception)
            {
                failure ??= exception;
            }
        }

        if (failure is not null)
        {
            SetNotice(Strings.Format("TerminalOperationError", failure.Message));
        }
    }

    private async Task ReadChangesAsync()
    {
        try
        {
            await foreach (var change in _runtime.Changes
                               .ReadAllAsync(_lifetime.Token)
                               .ConfigureAwait(false))
            {
                Dispatcher.UIThread.Post(
                    () => _ = ApplyRuntimeChangeObservedAsync(change),
                    DispatcherPriority.Background);
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private async Task ApplyRuntimeChangeObservedAsync(SshSessionChange change)
    {
        try
        {
            await ApplyRuntimeChangeAsync(change).ConfigureAwait(true);
        }
        catch (Exception exception)
        {
            if (Volatile.Read(ref _disposed) == 0)
            {
                SetNotice(Strings.Format("TerminalOperationError", exception.Message));
            }
        }
    }

    private async Task ApplyRuntimeChangeAsync(SshSessionChange change)
    {
        if (Volatile.Read(ref _disposed) != 0 ||
            change.Generation != _runtime.Generation ||
            change.State != _runtime.State)
        {
            return;
        }

        SetState(change.State, change.Error);
        if (change.State != SshSessionState.Connected)
        {
            Interlocked.Increment(ref _inputEpoch);
            HideFileDock();
            if (change.State is
                SshSessionState.Disconnected or SshSessionState.Closed)
            {
                StartFileDockReset(change.Generation);
            }
        }

        if (change.State is SshSessionState.Disconnected or SshSessionState.Closed)
        {
            await DetachPanesAsync().ConfigureAwait(true);
        }
    }

    private void SetState(SshSessionState state, HostConnectionError? error)
    {
        if (State == state && error is null)
        {
            RefreshStateProperties();
            return;
        }

        if (state != SshSessionState.Connected && !IsConnectingState(state))
        {
            Files?.Pane.Interaction.ClearSessionPassphrase();
        }

        _lastConnectionError = error;
        State = state;
        RefreshStateProperties(error);
    }

    protected override void RefreshLocalizedProperties()
    {
        base.RefreshLocalizedProperties();
        OnPropertyChanged(nameof(PaneCountLabel));
        StatusTitle = DescribeStateTitle(State);
        StatusDescription = DescribeStateDescription(
            State,
            _lastConnectionError);
    }

    private void RefreshStateProperties(HostConnectionError? error = null)
    {
        IsBusy = IsConnectingState(State);
        IsStatusVisible = State != SshSessionState.Connected;
        StatusTitle = DescribeStateTitle(State);
        StatusDescription = DescribeStateDescription(State, error);
        RefreshConnectionCapabilities();
        foreach (var pane in Panes)
        {
            pane.RefreshSessionState();
        }
    }

    private void RefreshConnectionCapabilities()
    {
        CanSplit = !_isSplitting && State == SshSessionState.Connected;
        CanReconnect =
            !IsBusy &&
            State is SshSessionState.Disconnected or
                SshSessionState.Failed or
                SshSessionState.Canceled;
        CanCancel = IsBusy && _attempt is not null;
        OnPropertyChanged(nameof(IsConnected));
        DisconnectCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanToggleFiles));
        OnPropertyChanged(nameof(CanToggleMonitor));
        OnPropertyChanged(nameof(CanOpenDocker));
        OnPropertyChanged(nameof(PaneStateLabel));
        OnPropertyChanged(nameof(TabAccessibleName));
        ReconnectCommand.NotifyCanExecuteChanged();
        CancelConnectionCommand.NotifyCanExecuteChanged();
        SplitRightCommand.NotifyCanExecuteChanged();
        SplitDownCommand.NotifyCanExecuteChanged();
        ToggleFilesCommand.NotifyCanExecuteChanged();
        ToggleMonitorCommand.NotifyCanExecuteChanged();
        CloseFileDockCommand.NotifyCanExecuteChanged();
        Tunnels.SyncSession(State, Generation);
        Monitor.SyncSession(State, Generation, _runtime.CanSampleMonitor);
        Docker.SyncSession(State, Generation);
    }

    private void RefreshLayoutState()
    {
        var panes = Panes;
        var multiple = panes.Count > 1;
        foreach (var pane in panes)
        {
            pane.IsHeaderVisible = multiple;
            pane.IsActive = IsSelected && pane == _activePane;
            pane.RefreshSessionState();
        }

        OnPropertyChanged(nameof(RootLayout));
        OnPropertyChanged(nameof(Panes));
        OnPropertyChanged(nameof(PaneCount));
        OnPropertyChanged(nameof(PaneCountLabel));
        OnPropertyChanged(nameof(TabTitle));
        OnPropertyChanged(nameof(TabAccessibleName));
        OnPropertyChanged(nameof(ActivePane));
        RefreshConnectionCapabilities();
    }

    private void NotifyCloseRequestedOnce()
    {
        if (Interlocked.Exchange(ref _closeNotified, 1) == 0)
        {
            base.NotifyCloseRequested();
        }
    }

    private void SetNotice(string message)
    {
        Notice = message;
    }

    private async Task OpenFileDockAsync(
        SshFileDockViewModel files,
        long generation)
    {
        try
        {
            await files
                .EnsureOpenAsync(generation, _lifetime.Token)
                .ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            if (Volatile.Read(ref _disposed) == 0)
            {
                files.ReportUnexpected(exception);
            }
        }
    }

    private void StartFileDockReset(long? expectedGeneration)
    {
        HideFileDock();
        if (Files is { } files)
        {
            _ = ResetFileDockCoreAsync(files, expectedGeneration);
        }
    }

    private void HideFileDock()
    {
        IsFileDockVisible = false;
        _autoOpenedFileGeneration = null;
    }

    private async Task ResetFileDockCoreAsync(
        SshFileDockViewModel files,
        long? expectedGeneration)
    {
        try
        {
            await files
                .ResetAsync(expectedGeneration)
                .ConfigureAwait(true);
        }
        catch (Exception exception)
        {
            if (Volatile.Read(ref _disposed) == 0)
            {
                files.ReportUnexpected(exception);
            }
        }
    }

    private void OnFileDockCloseRequested(object? sender, EventArgs e)
    {
        _ = CloseFileDockAsync();
    }

    private void CancelAttempt()
    {
        var attempt = _attempt;
        if (attempt is null)
        {
            return;
        }

        try
        {
            attempt.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private Task SendToActivePaneAsync(
        SshTerminalPaneViewModel source,
        ReadOnlyMemory<byte> data)
    {
        if (Volatile.Read(ref _disposed) != 0 ||
            source != _activePane ||
            !IsSelected ||
            !IsConnected ||
            data.IsEmpty)
        {
            return Task.CompletedTask;
        }

        var epoch = Volatile.Read(ref _inputEpoch);
        try
        {
            return source.WriteAsync(data, _lifetime.Token, epoch);
        }
        catch (ObjectDisposedException)
        {
            return Task.CompletedTask;
        }
    }

    private async Task ApplyPaneClosureAsync(SshTerminalPaneViewModel pane)
    {
        await RunOnUiThreadAsync(() => ApplyPaneClosureOnUiThreadAsync(pane)).ConfigureAwait(false);
    }

    private async Task ApplyPaneClosureOnUiThreadAsync(SshTerminalPaneViewModel pane)
    {
        var next = RemovePane(_rootLayout, pane);
        if (next is null)
        {
            await pane.DisposeAsync().ConfigureAwait(true);
            NotifyCloseRequestedOnce();
            return;
        }

        _rootLayout = next;
        if (_activePane == pane)
        {
            var promoted = _rootLayout.Panes.FirstOrDefault();
            if (promoted is not null)
            {
                _activePane = promoted;
            }
        }

        OnPropertyChanged(nameof(RootLayout));
        await pane.DisposeAsync().ConfigureAwait(true);
        RefreshLayoutState();
    }

    private static SessionLayoutNode? RemovePane(
        SessionLayoutNode node,
        SshTerminalPaneViewModel pane)
    {
        if (node is SessionPaneNode leaf)
        {
            return ReferenceEquals(leaf.Pane, pane) ? null : node;
        }

        if (node is not SessionSplitNode split)
        {
            return node;
        }

        var first = RemovePane(split.First, pane);
        if (first is null)
        {
            return split.Second;
        }

        var second = RemovePane(split.Second, pane);
        if (second is null)
        {
            return split.First;
        }

        return first == split.First && second == split.Second
            ? split
            : new SessionSplitNode(split.Direction, first, second);
    }

    private static SessionLayoutNode ReplacePane(
        SessionLayoutNode node,
        SshTerminalPaneViewModel pane,
        SessionLayoutNode replacement)
    {
        if (node is SessionPaneNode leaf && ReferenceEquals(leaf.Pane, pane))
        {
            return replacement;
        }

        if (node is not SessionSplitNode split)
        {
            return node;
        }

        return new SessionSplitNode(
            split.Direction,
            ReplacePane(split.First, pane, replacement),
            ReplacePane(split.Second, pane, replacement));
    }

    private static bool IsConnectingState(SshSessionState state)
    {
        return state is SshSessionState.Created or
            SshSessionState.AwaitingCredentials or
            SshSessionState.Connecting or
            SshSessionState.Reconnecting or
            SshSessionState.VerifyingHostKey or
            SshSessionState.AwaitingHostKey or
            SshSessionState.Authenticating;
    }

    private static string DescribeStateTitle(SshSessionState state)
    {
        return Strings.Get(state switch
        {
            SshSessionState.Created => "SessionCreated",
            SshSessionState.AwaitingCredentials => "SessionAwaitingCredentials",
            SshSessionState.Connecting => "SessionConnecting",
            SshSessionState.Reconnecting => "SessionReconnecting",
            SshSessionState.VerifyingHostKey => "SessionVerifyingHostKey",
            SshSessionState.AwaitingHostKey => "SessionAwaitingHostKey",
            SshSessionState.Authenticating => "SessionAuthenticating",
            SshSessionState.Connected => "SessionConnected",
            SshSessionState.Disconnected => "SessionDisconnected",
            SshSessionState.Failed => "SessionFailed",
            SshSessionState.Canceled => "SessionCanceled",
            SshSessionState.Closed => "SessionClosed",
            _ => "SessionFailed"
        });
    }

    private static string DescribeStateLabel(SshSessionState state)
    {
        return Strings.Get(state switch
        {
            SshSessionState.Connected => "PaneConnected",
            SshSessionState.Disconnected => "PaneDisconnected",
            SshSessionState.Failed => "PaneFailed",
            SshSessionState.Canceled => "PaneCanceled",
            SshSessionState.Closed => "PaneClosed",
            _ => "PaneConnecting"
        });
    }

    private string DescribeStateDescription(
        SshSessionState state,
        HostConnectionError? error)
    {
        if (state == SshSessionState.Failed && error is { } failure)
        {
            if (failure == HostConnectionError.Configuration && ReloadError is not null)
            {
                return ReloadError.Text;
            }

            return Strings.Get(failure switch
            {
                HostConnectionError.Authentication => "ConnectionAuthenticationFailed",
                HostConnectionError.ProxyCredentials => "SshProxyCredentialUnavailable",
                HostConnectionError.HostKeyRejected => "ConnectionHostKeyRejected",
                HostConnectionError.HostKeyVerificationUnavailable => "ConnectionHostKeyUnavailable",
                HostConnectionError.PrivateKey => "ConnectionPrivateKeyFailed",
                HostConnectionError.Timeout => "ConnectionTimedOut",
                HostConnectionError.Protocol => "ConnectionProtocolFailed",
                HostConnectionError.Configuration => "ConnectionConfigurationFailed",
                HostConnectionError.Disconnected => "ConnectionDisconnected",
                _ => "ConnectionNetworkFailed"
            });
        }

        return Strings.Get(state switch
        {
            SshSessionState.AwaitingCredentials => "SessionAwaitingCredentialsDescription",
            SshSessionState.Connecting => "SessionConnectingDescription",
            SshSessionState.Reconnecting => "SessionReconnectingDescription",
            SshSessionState.VerifyingHostKey => "SessionVerifyingHostKeyDescription",
            SshSessionState.AwaitingHostKey => "SessionAwaitingHostKeyDescription",
            SshSessionState.Authenticating => "SessionAuthenticatingDescription",
            SshSessionState.Disconnected => "SessionDisconnectedDescription",
            SshSessionState.Canceled => "SessionCanceledDescription",
            SshSessionState.Closed => "SessionClosedDescription",
            _ => "SessionCreatedDescription"
        });
    }

    private static Task RunOnUiThreadAsync(Func<Task> action)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            return action();
        }

        var completion = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        Dispatcher.UIThread.Post(async () =>
        {
            try
            {
                await action().ConfigureAwait(true);
                completion.TrySetResult();
            }
            catch (Exception exception)
            {
                completion.TrySetException(exception);
            }
        });
        return completion.Task;
    }
}
