using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NestDeck.Core.Connections;
using NestDeck.Core.Hosts;
using NestDeck.Services.Sessions;
using NestDeck.Resources;

namespace NestDeck.ViewModels.Sessions;

public enum TerminalSessionUiState
{
    Created,
    Connecting,
    Connected,
    Disconnected,
    Failed,
    Canceled,
    Closed
}

public sealed partial class TerminalSessionTabViewModel : SessionTabViewModel
{
    private readonly ITerminalConnectionFactory _factory;
    private readonly Func<HostProfile, CancellationToken, Task>? _connected;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly object _disposeLock = new();
    private readonly List<TerminalPaneViewModel> _pendingPaneDisposals = [];
    private readonly List<ITerminalSession> _pendingSessionDisposals = [];
    private CancellationTokenSource? _attempt;
    private ITerminalSession? _session;
    private Task? _disposeTask;
    private Task? _connectionTask;
    private HostConnectionError? _lastConnectionError;
    private int _operationVersion;
    private int _disposed;

    public TerminalSessionTabViewModel(
        HostProfile host,
        ITerminalConnectionFactory factory,
        Func<HostProfile, CancellationToken, Task>? connected = null,
        Func<Guid, CancellationToken, Task<HostProfile?>>? reloadHost = null)
        : base(host, reloadHost)
    {
        _factory = factory ?? throw new ArgumentNullException(nameof(factory));
        _connected = connected;
    }

    public override Guid SessionId { get; } = Guid.NewGuid();

    public override string TabTitle => Host.Name;

    public override string TabAccessibleName => Strings.Format(
        "SessionTabAccessible",
        Host.Name,
        Endpoint,
        PaneStateLabel,
        1);

    public string ProtocolLabel => IsSerial ? "SERIAL" : "TELNET";

    public string Endpoint
    {
        get
        {
            if (IsSerial)
            {
                return Host.Address;
            }

            var address = Host.Address.Contains(':', StringComparison.Ordinal) &&
                          !Host.Address.StartsWith("[", StringComparison.Ordinal)
                ? $"[{Host.Address}]"
                : Host.Address;
            return Host.Port == 23
                ? address
                : $"{address}:{Host.Port}";
        }
    }

    public string ConnectionDetail
    {
        get
        {
            if (!IsSerial)
            {
                return "UTF-8";
            }

            var options = Host.SerialOptions ?? new SerialOptions();
            var parity = options.Parity switch
            {
                SerialParity.Even => "E",
                SerialParity.Odd => "O",
                SerialParity.Mark => "M",
                SerialParity.Space => "S",
                _ => "N"
            };
            var stopBits = options.StopBits switch
            {
                SerialStopBits.OnePointFive => "1.5",
                SerialStopBits.Two => "2",
                _ => "1"
            };
            return $"{options.BaudRate} {options.DataBits}{parity}{stopBits}";
        }
    }

    [ObservableProperty]
    private TerminalPaneViewModel? _pane;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsConnected))]
    [NotifyPropertyChangedFor(nameof(StatusTitle))]
    [NotifyPropertyChangedFor(nameof(StatusDescription))]
    [NotifyPropertyChangedFor(nameof(PaneStateLabel))]
    [NotifyCanExecuteChangedFor(nameof(ReconnectCommand))]
    [NotifyCanExecuteChangedFor(nameof(CancelConnectionCommand))]
    [NotifyCanExecuteChangedFor(nameof(DisconnectCommand))]
    [NotifyCanExecuteChangedFor(nameof(SendBreakCommand))]
    [NotifyCanExecuteChangedFor(nameof(PulseDtrCommand))]
    [NotifyCanExecuteChangedFor(nameof(ToggleDtrCommand))]
    [NotifyCanExecuteChangedFor(nameof(PulseRtsCommand))]
    [NotifyCanExecuteChangedFor(nameof(ToggleRtsCommand))]
    private TerminalSessionUiState _state = TerminalSessionUiState.Created;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ReconnectCommand))]
    [NotifyCanExecuteChangedFor(nameof(CancelConnectionCommand))]
    [NotifyCanExecuteChangedFor(nameof(DisconnectCommand))]
    private bool _isBusy;

    [ObservableProperty]
    private bool _isSelected = true;

    [ObservableProperty]
    private bool _isStatusVisible = true;

    public string StatusTitle => DescribeStateTitle(State);

    public string StatusDescription => State == TerminalSessionUiState.Failed
        ? DescribeConnectionFailure(_lastConnectionError, Endpoint)
        : Endpoint;

    [ObservableProperty]
    private bool _canReconnect;

    [ObservableProperty]
    private bool _canCancel;

    [ObservableProperty]
    private bool _canDisconnect;

    [ObservableProperty]
    private bool _canControlRts = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNotice))]
    private string? _notice;

    public override bool IsConnected => State == TerminalSessionUiState.Connected;

    internal override bool CanReuse => IsConnected || IsBusy;

    public bool HasNotice => !string.IsNullOrWhiteSpace(Notice);

    public bool CanUseSerialSignals => IsConnected && IsSerial;

    public string PaneStateLabel => DescribeStateLabel(State);

    public Task ConnectAsync()
    {
        return StartConnection();
    }

    internal override void SetSelected(bool selected) => IsSelected = selected;

    public Task SendTextAsync(string text)
    {
        if (!IsSelected || !IsConnected || Pane is not { } pane)
        {
            return Task.CompletedTask;
        }

        pane.WriteText(text);
        return Task.CompletedTask;
    }

    public void ApplyTheme()
    {
        Pane?.ApplyTheme();
    }

    public override async ValueTask DisposeAsync()
    {
        var task = GetOrStartDispose();
        await task.ConfigureAwait(false);
    }

    [RelayCommand(CanExecute = nameof(CanReconnect))]
    private Task ReconnectAsync() => StartConnection();

    [RelayCommand(CanExecute = nameof(CanCancel))]
    private void CancelConnection() => CancelAttempt();

    [RelayCommand(CanExecute = nameof(CanDisconnect))]
    private Task DisconnectAsync() => DisconnectCoreAsync(error: null);

    [RelayCommand]
    private void DismissNotice() => Notice = null;

    [RelayCommand(CanExecute = nameof(CanUseSerialSignals))]
    private Task SendBreakAsync() =>
        RunSerialSignalAsync(static (serial, token) =>
            serial.SendBreakAsync(token));

    [RelayCommand(CanExecute = nameof(CanUseSerialSignals))]
    private Task PulseDtrAsync() =>
        RunSerialSignalAsync(static (serial, token) =>
            serial.PulseAsync(SerialControlLine.Dtr, token));

    [RelayCommand(CanExecute = nameof(CanUseSerialSignals))]
    private Task ToggleDtrAsync() =>
        RunSerialSignalAsync(static (serial, token) =>
            serial.ToggleAsync(SerialControlLine.Dtr, token));

    [RelayCommand(CanExecute = nameof(CanUseSerialSignals))]
    private Task PulseRtsAsync() =>
        RunSerialSignalAsync(static (serial, token) =>
            serial.PulseAsync(SerialControlLine.Rts, token));

    [RelayCommand(CanExecute = nameof(CanUseSerialSignals))]
    private Task ToggleRtsAsync() =>
        RunSerialSignalAsync(static (serial, token) =>
            serial.ToggleAsync(SerialControlLine.Rts, token));

    partial void OnIsSelectedChanged(bool value)
    {
        if (Pane is { } pane)
        {
            pane.IsSelected = value;
        }
    }

    private async Task RunConnectionAsync()
    {
        if (Volatile.Read(ref _disposed) != 0 ||
            IsBusy ||
            State == TerminalSessionUiState.Connected)
        {
            return;
        }

        var reconnecting = State != TerminalSessionUiState.Created;
        var version = Interlocked.Increment(ref _operationVersion);
        var attempt = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _attempt = attempt;
        IsBusy = true;
        CanCancel = true;
        CanReconnect = false;
        Notice = null;
        SetState(
            TerminalSessionUiState.Connecting,
            HostConnectionError.Disconnected);

        try
        {
            await DisposeRuntimeAsync().ConfigureAwait(true);
            if (IsAttemptObsolete(version, attempt))
            {
                return;
            }

            if (reconnecting)
            {
                if (!await RefreshHostForReconnectAsync(attempt.Token))
                {
                    SetState(TerminalSessionUiState.Failed, HostConnectionError.Configuration);
                    return;
                }

                OnPropertyChanged(nameof(Endpoint));
                OnPropertyChanged(nameof(ConnectionDetail));
            }

            var session = await _factory
                .ConnectAsync(Host, attempt.Token)
                .ConfigureAwait(true);
            if (IsAttemptObsolete(version, attempt))
            {
                StagePendingResources(pane: null, session);
                var cleanup = await DisposePendingResourcesAsync()
                    .ConfigureAwait(true);
                if (cleanup is not null)
                {
                    if (Volatile.Read(ref _disposed) != 0)
                    {
                        throw cleanup;
                    }

                    Notice = Strings.Format("SessionCloseError", cleanup.Message);
                }

                return;
            }

            var pane = new TerminalPaneViewModel { IsSelected = IsSelected };
            try
            {
                await pane.AttachAsync(session).ConfigureAwait(true);
            }
            catch (Exception attachException)
            {
                StagePendingResources(pane, session);
                var cleanup = await DisposePendingResourcesAsync()
                    .ConfigureAwait(true);
                if (Volatile.Read(ref _disposed) != 0)
                {
                    if (cleanup is not null)
                    {
                        throw cleanup;
                    }

                    return;
                }

                if (version != Volatile.Read(ref _operationVersion) ||
                    attempt.IsCancellationRequested)
                {
                    if (cleanup is not null)
                    {
                        Notice = Strings.Format("SessionCloseError", cleanup.Message);
                    }

                    return;
                }

                if (cleanup is not null)
                {
                    Notice = Strings.Format("SessionCloseError", cleanup.Message);
                }

                SetState(
                    TerminalSessionUiState.Failed,
                    FindHostError(attachException)?.Error ?? HostConnectionError.Network);
                return;
            }

            if (IsAttemptObsolete(version, attempt))
            {
                StagePendingResources(pane, session);
                var cleanup = await DisposePendingResourcesAsync()
                    .ConfigureAwait(true);
                if (cleanup is not null)
                {
                    if (Volatile.Read(ref _disposed) != 0)
                    {
                        throw cleanup;
                    }

                    Notice = Strings.Format("SessionCloseError", cleanup.Message);
                }

                return;
            }

            _session = session;
            pane.Closed += OnPaneClosed;
            Pane = pane;
            CanControlRts = session is not ISerialTerminalSession serial ||
                            serial.CanControlRts;
            SetState(TerminalSessionUiState.Connected, error: null);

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
                    Notice = Strings.Format("ConnectionRecordError", exception.Message);
                }
            }
        }
        catch (OperationCanceledException) when (attempt.IsCancellationRequested)
        {
            if (version == Volatile.Read(ref _operationVersion) &&
                Volatile.Read(ref _disposed) == 0)
            {
                SetState(
                    TerminalSessionUiState.Canceled,
                    HostConnectionError.Disconnected);
            }
        }
        catch (Exception exception)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                throw;
            }

            if (version != Volatile.Read(ref _operationVersion) ||
                attempt.IsCancellationRequested)
            {
                return;
            }

            if (exception is AggregateException)
            {
                Notice = Strings.Format("SessionCloseError", exception.Message);
            }

            var error = FindHostError(exception)?.Error ?? HostConnectionError.Network;
            SetState(TerminalSessionUiState.Failed, error);
        }
        finally
        {
            if (ReferenceEquals(_attempt, attempt))
            {
                _attempt = null;
            }

            attempt.Dispose();
            if (version == Volatile.Read(ref _operationVersion) &&
                Volatile.Read(ref _disposed) == 0)
            {
                IsBusy = false;
                RefreshCapabilities();
            }
        }
    }

    private void OnPaneClosed(TerminalPaneViewModel pane, Exception? exception)
    {
        if (!ReferenceEquals(pane, Pane) ||
            Volatile.Read(ref _disposed) != 0 ||
            State != TerminalSessionUiState.Connected)
        {
            return;
        }

        var error = exception is null
            ? HostConnectionError.Disconnected
            : FindHostError(exception)?.Error ?? HostConnectionError.Network;
        _ = DisconnectCoreAsync(error, failed: exception is not null);
    }

    private async Task DisconnectCoreAsync(
        HostConnectionError? error,
        bool failed = false)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        Interlocked.Increment(ref _operationVersion);
        CancelAttempt();
        Exception? cleanupFailure = null;
        try
        {
            await DisposeRuntimeAsync().ConfigureAwait(true);
        }
        catch (Exception exception)
        {
            cleanupFailure = exception;
        }

        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        IsBusy = false;
        SetState(
            failed ? TerminalSessionUiState.Failed : TerminalSessionUiState.Disconnected,
            error ?? HostConnectionError.Disconnected);
        if (cleanupFailure is not null)
        {
            Notice = Strings.Format("SessionCloseError", cleanupFailure.Message);
        }
    }

    private async Task DisposeRuntimeAsync()
    {
        var pane = Pane;
        Pane = null;
        var session = _session;
        _session = null;
        CanControlRts = true;
        StagePendingResources(pane, session);
        var failure = await DisposePendingResourcesAsync()
            .ConfigureAwait(true);
        if (failure is not null)
        {
            throw failure;
        }
    }

    private void StagePendingResources(
        TerminalPaneViewModel? pane,
        ITerminalSession? session)
    {
        if (pane is not null)
        {
            pane.Closed -= OnPaneClosed;
            if (!_pendingPaneDisposals.Contains(pane))
            {
                _pendingPaneDisposals.Add(pane);
            }
        }

        if (session is not null && !_pendingSessionDisposals.Contains(session))
        {
            _pendingSessionDisposals.Add(session);
        }
    }

    private async Task<AggregateException?> DisposePendingResourcesAsync()
    {
        List<Exception>? failures = null;
        for (var index = 0; index < _pendingPaneDisposals.Count;)
        {
            var pane = _pendingPaneDisposals[index];
            try
            {
                await pane.DetachAsync().ConfigureAwait(true);
            }
            catch (Exception exception)
            {
                (failures ??= []).Add(exception);
            }

            try
            {
                await pane.DisposeAsync().ConfigureAwait(true);
            }
            catch (Exception exception)
            {
                (failures ??= []).Add(exception);
                index++;
                continue;
            }

            _pendingPaneDisposals.RemoveAt(index);
        }

        for (var index = 0; index < _pendingSessionDisposals.Count;)
        {
            var session = _pendingSessionDisposals[index];
            try
            {
                await session.DisposeAsync().ConfigureAwait(true);
            }
            catch (Exception exception)
            {
                (failures ??= []).Add(exception);
                index++;
                continue;
            }

            _pendingSessionDisposals.RemoveAt(index);
        }

        return failures is null
            ? null
            : new AggregateException(
                "The terminal session could not be fully closed.",
                failures);
    }

    private async Task RunSerialSignalAsync(
        Func<ISerialTerminalSession, CancellationToken, Task<bool>> action)
    {
        if (_session is not ISerialTerminalSession serial ||
            !IsConnected ||
            Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        string failure;
        try
        {
            if (await action(serial, _lifetime.Token).ConfigureAwait(true))
            {
                return;
            }

            failure = Strings.Get("SerialSignalFailed");
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
            return;
        }
        catch (Exception exception)
        {
            failure = Strings.Format("TerminalOperationError", exception.Message);
        }

        if (ReferenceEquals(serial, _session) && Volatile.Read(ref _disposed) == 0)
        {
            Notice = failure;
        }
    }

    private void SetState(
        TerminalSessionUiState state,
        HostConnectionError? error)
    {
        _lastConnectionError = error;
        State = state;
        IsBusy = State == TerminalSessionUiState.Connecting;
        IsStatusVisible = State != TerminalSessionUiState.Connected;
        if (Pane is { } pane)
        {
            pane.IsSelected = IsSelected && State == TerminalSessionUiState.Connected;
        }

        RefreshCapabilities();
    }

    private void RefreshCapabilities()
    {
        CanReconnect =
            !IsBusy &&
            State is TerminalSessionUiState.Disconnected or
                TerminalSessionUiState.Failed or
                TerminalSessionUiState.Canceled;
        CanCancel = IsBusy && _attempt is not null;
        CanDisconnect = State == TerminalSessionUiState.Connected;
        ReconnectCommand.NotifyCanExecuteChanged();
        CancelConnectionCommand.NotifyCanExecuteChanged();
        DisconnectCommand.NotifyCanExecuteChanged();
        SendBreakCommand.NotifyCanExecuteChanged();
        PulseDtrCommand.NotifyCanExecuteChanged();
        ToggleDtrCommand.NotifyCanExecuteChanged();
        PulseRtsCommand.NotifyCanExecuteChanged();
        ToggleRtsCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanUseSerialSignals));
        OnPropertyChanged(nameof(TabAccessibleName));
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

    private Task GetOrStartDispose()
    {
        lock (_disposeLock)
        {
            if (_disposeTask is
                {
                    IsCompleted: true,
                    IsCompletedSuccessfully: false,
                })
            {
                _disposeTask = null;
            }

            return _disposeTask ??= DisposeCoreAsync();
        }
    }

    private async Task DisposeCoreAsync()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            await DispatchDisposeOnUiThreadAsync().ConfigureAwait(false);
            return;
        }

        await DisposeCoreOnUiThreadAsync().ConfigureAwait(true);
    }

    private Task DispatchDisposeOnUiThreadAsync()
    {
        var completion = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        Dispatcher.UIThread.Post(async () =>
        {
            try
            {
                await DisposeCoreOnUiThreadAsync().ConfigureAwait(true);
                completion.TrySetResult();
            }
            catch (Exception exception)
            {
                completion.TrySetException(exception);
            }
        });
        return completion.Task;
    }

    private async Task DisposeCoreOnUiThreadAsync()
    {
        Interlocked.Exchange(ref _disposed, 1);
        Interlocked.Increment(ref _operationVersion);
        CancelAttempt();
        try
        {
            _lifetime.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        List<Exception>? failures = null;
        var connection = _connectionTask;
        _connectionTask = null;
        if (connection is not null)
        {
            try
            {
                await connection.ConfigureAwait(true);
            }
            catch (Exception exception)
            {
                (failures ??= []).Add(exception);
            }
        }

        try
        {
            await DisposeRuntimeAsync().ConfigureAwait(true);
        }
        catch (Exception exception)
        {
            (failures ??= []).Add(exception);
        }

        try
        {
            if (failures is not null)
            {
                throw new AggregateException(
                    "The terminal session could not be fully closed.",
                    failures);
            }
        }
        finally
        {
            _lifetime.Dispose();
        }
    }

    private Task StartConnection()
    {
        var task = RunConnectionAsync();
        _connectionTask = task;
        return task;
    }

    private bool IsAttemptObsolete(
        int version,
        CancellationTokenSource attempt)
    {
        return Volatile.Read(ref _disposed) != 0 ||
               attempt.IsCancellationRequested ||
               !ReferenceEquals(_attempt, attempt) ||
               version != Volatile.Read(ref _operationVersion);
    }

    private static string DescribeStateTitle(TerminalSessionUiState state) =>
        Strings.Get(state switch
        {
            TerminalSessionUiState.Connected => "SessionConnected",
            TerminalSessionUiState.Disconnected => "SessionDisconnected",
            TerminalSessionUiState.Failed => "SessionFailed",
            TerminalSessionUiState.Canceled => "SessionCanceled",
            TerminalSessionUiState.Closed => "SessionClosed",
            TerminalSessionUiState.Connecting => "SessionConnecting",
            _ => "SessionCreated"
        });

    private static string DescribeStateLabel(TerminalSessionUiState state) =>
        Strings.Get(state switch
        {
            TerminalSessionUiState.Connected => "PaneConnected",
            TerminalSessionUiState.Disconnected => "PaneDisconnected",
            TerminalSessionUiState.Failed => "PaneFailed",
            TerminalSessionUiState.Canceled => "PaneCanceled",
            TerminalSessionUiState.Closed => "PaneClosed",
            _ => "PaneConnecting"
        });

}
