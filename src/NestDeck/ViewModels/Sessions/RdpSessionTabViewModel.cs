using System.Runtime.ExceptionServices;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NestDeck.Core.Connections;
using NestDeck.Core.Hosts;
using NestDeck.Core.Security;
using NestDeck.Rdp;
using NestDeck.Services.Sessions;
using NestDeck.Models.Sessions;
using NestDeck.Resources;

namespace NestDeck.ViewModels.Sessions;

public sealed partial class RdpSessionTabViewModel : SessionTabViewModel
{
    private const int MaximumInputReleaseAttempts = 11;
    private static readonly TimeSpan InputReleaseRetryDelay =
        TimeSpan.FromMilliseconds(20);
    private readonly IRdpSessionConnectionFactory? _factory;
    private readonly Func<HostProfile, CancellationToken, Task>? _connected;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly object _frameGate = new();
    private readonly object _disposeLock = new();
    private readonly object _inputReleaseGate = new();
    private readonly SemaphoreSlim _connectionDisposeGate = new(1, 1);
    private readonly Dictionary<PendingInputReleaseKey, PendingInputRelease>
        _pendingInputReleases = [];
    private Action<RdpSessionStatus>? _statusHandler;
    private Action<RdpFrameInfo>? _frameHandler;
    private Action<RdpSessionFault>? _faultHandler;
    private IRdpSessionConnection? _connection;
    private CancellationTokenSource? _attempt;
    private RdpFrameInfo? _pendingFrame;
    private RdpErrorInfo? _presentationError;
    private Task? _connectTask;
    private Task? _recordTask;
    private Task? _disposeTask;
    private Task? _inputReleaseRetryTask;
    private int _certificateRejected;
    private int _recordedConnected;
    private int _connecting;
    private int _disposed;
    private long _inputGeneration;
    private bool _inputFaulted;

    public RdpSessionTabViewModel(
        HostProfile host,
        IRdpSessionConnectionFactory? factory,
        Func<HostProfile, CancellationToken, Task>? connected = null)
        : base(host)
    {
        _factory = factory;
        _connected = connected;
        _isKeyboardCaptureEnabled = IsKeyboardCaptureSupported;
        Interaction = new RdpConnectionInteractionViewModel();
        (StatusTitle, StatusDescription) = DescribeState(State);
    }

    public event EventHandler? FrameAvailable;

    public event EventHandler? FrameCleared;

    public override Guid SessionId { get; } = Guid.NewGuid();

    public override string TabTitle => Host.Name;

    public override string TabAccessibleName => Strings.Format(
        "RdpTabAccessible",
        Host.Name,
        Endpoint,
        StateLabel);

    public string Endpoint
    {
        get
        {
            var address = Host.Address.Contains(':', StringComparison.Ordinal) &&
                          !Host.Address.StartsWith("[", StringComparison.Ordinal)
                ? $"[{Host.Address}]"
                : Host.Address;
            var endpoint = $"{Host.Username}@{address}";
            return endpoint;
        }
    }

    internal Action? ConnectionReleased { get; init; }

    public RdpConnectionInteractionViewModel Interaction { get; }

    public RdpFrameInfo? LatestFrame => _connection?.LatestFrame;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsConnected))]
    [NotifyPropertyChangedFor(nameof(IsBusy))]
    [NotifyPropertyChangedFor(nameof(CanSendInput))]
    [NotifyPropertyChangedFor(nameof(CanToggleKeyboardCapture))]
    [NotifyPropertyChangedFor(nameof(CanCancel))]
    [NotifyPropertyChangedFor(nameof(CanReconnect))]
    [NotifyPropertyChangedFor(nameof(StateLabel))]
    [NotifyPropertyChangedFor(nameof(CanUseRdpCopy))]
    [NotifyPropertyChangedFor(nameof(CanUseRdpAutotype))]
    [NotifyPropertyChangedFor(nameof(CanUseRdpSaveFiles))]
    [NotifyPropertyChangedFor(nameof(RdpAutotypeToolTip))]
    [NotifyPropertyChangedFor(nameof(ClipboardPasteToolTip))]
    [NotifyCanExecuteChangedFor(nameof(CancelConnectionCommand))]
    [NotifyCanExecuteChangedFor(nameof(ReconnectCommand))]
    private RdpSessionState _state = RdpSessionState.Created;

    [ObservableProperty]
    private string _statusTitle;

    [ObservableProperty]
    private string _statusDescription;

    [ObservableProperty]
    private bool _isStatusVisible = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSendInput))]
    [NotifyPropertyChangedFor(nameof(CanToggleKeyboardCapture))]
    [NotifyPropertyChangedFor(nameof(CanUseRdpCopy))]
    [NotifyPropertyChangedFor(nameof(CanUseRdpAutotype))]
    [NotifyPropertyChangedFor(nameof(CanUseRdpSaveFiles))]
    [NotifyPropertyChangedFor(nameof(RdpAutotypeToolTip))]
    [NotifyPropertyChangedFor(nameof(ClipboardPasteToolTip))]
    private bool _hasRemoteFrame;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSendInput))]
    [NotifyPropertyChangedFor(nameof(CanToggleKeyboardCapture))]
    [NotifyPropertyChangedFor(nameof(CanUseRdpCopy))]
    [NotifyPropertyChangedFor(nameof(CanUseRdpAutotype))]
    [NotifyPropertyChangedFor(nameof(CanUseRdpSaveFiles))]
    [NotifyPropertyChangedFor(nameof(RdpAutotypeToolTip))]
    [NotifyPropertyChangedFor(nameof(ClipboardPasteToolTip))]
    private bool _isSelected = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNotice))]
    private string? _notice;

    [ObservableProperty]
    private int _frameWidth;

    [ObservableProperty]
    private int _frameHeight;

    [ObservableProperty]
    private bool _isKeyboardCaptureEnabled;

    public override bool IsConnected => State == RdpSessionState.Connected;

    internal override bool CanReuse => IsConnected || IsBusy;

    public bool CanSendInput =>
        Volatile.Read(ref _disposed) == 0 &&
        !_inputFaulted &&
        IsSelected &&
        IsConnected &&
        HasRemoteFrame;

    public bool IsKeyboardCaptureSupported => OperatingSystem.IsWindows();

    public bool CanToggleKeyboardCapture =>
        IsKeyboardCaptureSupported &&
        CanSendInput;

    public string KeyboardCaptureToolTip => Strings.Get(
        IsKeyboardCaptureSupported
            ? "RdpCaptureShortcutsHint"
            : "RdpKeyboardCaptureUnsupported");

    public bool HasNotice => !string.IsNullOrWhiteSpace(Notice);

    public bool IsBusy =>
        State is RdpSessionState.Connecting or RdpSessionState.Disconnecting;

    public bool CanCancel => State is RdpSessionState.Connecting;

    public bool CanReconnect =>
        Volatile.Read(ref _disposed) == 0 &&
        State is RdpSessionState.Disconnected or
            RdpSessionState.Failed or
            RdpSessionState.Cancelled;

    public string StateLabel => Strings.Get(State switch
    {
        RdpSessionState.Created => "RdpReady",
        RdpSessionState.Connecting => "RdpConnecting",
        RdpSessionState.Connected => "RdpConnected",
        RdpSessionState.Disconnecting => "RdpDisconnecting",
        RdpSessionState.Disconnected => "RdpDisconnected",
        RdpSessionState.Failed => "RdpFailed",
        RdpSessionState.Cancelled => "RdpCancelled",
        _ => "RdpSessionFailed",
    });

    public Task ConnectAsync()
    {
        if (_connectTask is { IsCompleted: false })
        {
            return _connectTask;
        }

        return _connectTask = ConnectCoreAsync();
    }

    public void RequestFrameRedraw()
    {
        var presentationGeneration = Volatile.Read(
            ref _framePresentationGeneration);
        var frame = LatestFrame;
        if (frame is null ||
            !IsSelected ||
            State != RdpSessionState.Connected)
        {
            return;
        }

        QueueFrameForPresentation(
            frame.Value,
            presentationGeneration);
    }

    public RdpFrameReadResult CopyFrame(
        Span<byte> destination,
        int destinationStride,
        RdpFrameInfo expectedFrame)
    {
        var connection = _connection;
        if (connection is null ||
            !IsSelected ||
            State != RdpSessionState.Connected)
        {
            return new RdpFrameReadResult(
                RdpOperationStatus.NotConnected,
                connection?.LatestFrame);
        }

        return connection.CopyFrame(
            destination,
            destinationStride,
            expectedFrame: expectedFrame);
    }

    public void MarkFramePresented(RdpFrameInfo frame)
    {
        if (State != RdpSessionState.Connected)
        {
            return;
        }

        FrameWidth = frame.Width;
        FrameHeight = frame.Height;
        HasRemoteFrame = true;
        IsStatusVisible = false;
    }

    public RdpOperationStatus QueueInput(RdpInputEvent input)
    {
        return QueueInputCore(input, requireSelected: true);
    }

    internal RdpHeldInputResult QueueHeldInput(RdpInputEvent input)
    {
        var connection = _connection;
        var generation = Volatile.Read(ref _inputGeneration);
        if (Volatile.Read(ref _disposed) != 0)
        {
            return new(RdpOperationStatus.Disposed, 0);
        }

        if (_inputFaulted ||
            connection is null ||
            generation == 0 ||
            !IsSelected ||
            !IsConnected ||
            !HasRemoteFrame)
        {
            return new(RdpOperationStatus.NotConnected, 0);
        }

        var pendingKey = CreatePendingInputReleaseKey(
            connection,
            generation,
            input);
        lock (_inputReleaseGate)
        {
            if (_pendingInputReleases.ContainsKey(pendingKey))
            {
                return new(RdpOperationStatus.QueueFull, 0);
            }
        }

        var status = connection.QueueInput(input);
        return new(
            status,
            status == RdpOperationStatus.Ok ? generation : 0);
    }

    internal void QueueInputRelease(
        RdpInputEvent input,
        long generation)
    {
        var connection = _connection;
        if (Volatile.Read(ref _disposed) != 0 ||
            _inputFaulted ||
            connection is null ||
            generation == 0 ||
            generation != Volatile.Read(ref _inputGeneration) ||
            !IsConnected)
        {
            return;
        }

        var key = CreatePendingInputReleaseKey(
            connection,
            generation,
            input);
        lock (_inputReleaseGate)
        {
            if (_pendingInputReleases.ContainsKey(key))
            {
                return;
            }

            _pendingInputReleases.Add(
                key,
                new PendingInputRelease(input));
        }

        RdpOperationStatus status;
        try
        {
            status = connection.QueueInput(input);
        }
        catch (Exception)
        {
            RemovePendingInputRelease(key);
            PresentInputFailure();
            return;
        }

        if (status == RdpOperationStatus.Ok)
        {
            RemovePendingInputRelease(key);
            return;
        }

        if (status == RdpOperationStatus.QueueFull)
        {
            ScheduleInputReleaseRetry();
            return;
        }

        RemovePendingInputRelease(key);
        if (IsStaleInputReleaseStatus(status))
        {
            return;
        }

        PresentInputFailure();
    }

    internal long CaptureInputGeneration()
    {
        var generation = Volatile.Read(ref _inputGeneration);
        return generation > 0 && CanSendInput
            ? generation
            : 0;
    }

    internal bool TrySendShortcut(long generation, RdpShortcut shortcut)
    {
        if (generation == 0 ||
            generation != Volatile.Read(ref _inputGeneration) ||
            !CanSendInput)
        {
            return false;
        }

        var sequence = RdpInputMapping.CreateShortcut(shortcut);
        var held = 0;
        try
        {
            while (held < sequence.Length / 2)
            {
                var press = QueueHeldInput(sequence[held]);
                if (press.Status != RdpOperationStatus.Ok || press.Generation != generation)
                {
                    return false;
                }
                held++;
            }
            return true;
        }
        finally
        {
            while (held > 0)
            {
                QueueInputRelease(sequence[^held], generation);
                held--;
            }
        }
    }

    private RdpOperationStatus QueueInputCore(
        RdpInputEvent input,
        bool requireSelected)
    {
        var connection = _connection;
        if (Volatile.Read(ref _disposed) != 0)
        {
            return RdpOperationStatus.Disposed;
        }

        return _inputFaulted ||
               connection is null ||
               !IsConnected ||
               !HasRemoteFrame ||
               (requireSelected && !IsSelected)
            ? RdpOperationStatus.NotConnected
            : connection.QueueInput(input);
    }

    private void ScheduleInputReleaseRetry()
    {
        lock (_inputReleaseGate)
        {
            if (_inputReleaseRetryTask is { IsCompleted: false } ||
                Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            _inputReleaseRetryTask = RetryInputReleasesAsync();
        }
    }

    private async Task RetryInputReleasesAsync()
    {
        var token = _lifetime.Token;
        try
        {
            while (true)
            {
                await Task.Delay(InputReleaseRetryDelay, token)
                    .ConfigureAwait(false);
                if (!await Dispatcher.UIThread
                        .InvokeAsync(DrainPendingInputReleases))
                {
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception) when (!token.IsCancellationRequested)
        {
            await Dispatcher.UIThread.InvokeAsync(PresentInputFailure);
        }
        finally
        {
            bool retry;
            lock (_inputReleaseGate)
            {
                _inputReleaseRetryTask = null;
                retry = _pendingInputReleases.Count > 0 &&
                        Volatile.Read(ref _disposed) == 0;
            }

            if (retry)
            {
                ScheduleInputReleaseRetry();
            }
        }
    }

    private bool DrainPendingInputReleases()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            ClearPendingInputReleases();
            return false;
        }

        KeyValuePair<PendingInputReleaseKey, PendingInputRelease>[] pending;
        lock (_inputReleaseGate)
        {
            pending = _pendingInputReleases.ToArray();
        }

        if (pending.Length == 0)
        {
            return false;
        }

        var connection = _connection;
        var generation = Volatile.Read(ref _inputGeneration);
        var failed = false;
        foreach (var (key, release) in pending)
        {
            if (connection is null ||
                !ReferenceEquals(connection, key.Connection) ||
                generation != key.Generation ||
                !IsConnected)
            {
                RemovePendingInputRelease(key);
                continue;
            }

            RdpOperationStatus status;
            try
            {
                status = key.Connection.QueueInput(release.Input);
            }
            catch (Exception)
            {
                status = RdpOperationStatus.NativeFailure;
            }

            if (status == RdpOperationStatus.Ok)
            {
                RemovePendingInputRelease(key);
                continue;
            }

            if (status == RdpOperationStatus.QueueFull)
            {
                release.Attempts++;
                if (release.Attempts >= MaximumInputReleaseAttempts)
                {
                    RemovePendingInputRelease(key);
                    failed = true;
                }

                continue;
            }

            RemovePendingInputRelease(key);
            if (!IsStaleInputReleaseStatus(status))
            {
                failed = true;
            }
        }

        if (failed)
        {
            PresentInputFailure();
        }

        lock (_inputReleaseGate)
        {
            return _pendingInputReleases.Count > 0;
        }
    }

    private void RemovePendingInputRelease(
        PendingInputReleaseKey key)
    {
        lock (_inputReleaseGate)
        {
            _pendingInputReleases.Remove(key);
        }
    }

    private void ClearPendingInputReleases()
    {
        lock (_inputReleaseGate)
        {
            _pendingInputReleases.Clear();
        }
    }

    private static bool IsStaleInputReleaseStatus(
        RdpOperationStatus status)
    {
        return status is RdpOperationStatus.NotStarted or
            RdpOperationStatus.NotConnected or
            RdpOperationStatus.Cancelled or
            RdpOperationStatus.Disposed;
    }

    private static PendingInputReleaseKey CreatePendingInputReleaseKey(
        IRdpSessionConnection connection,
        long generation,
        RdpInputEvent input)
    {
        var flags = input.Type switch
        {
            RdpInputType.Keyboard or RdpInputType.Unicode =>
                (ushort)(input.Flags &
                    (ushort)(RdpKeyboardFlags.Extended |
                        RdpKeyboardFlags.Extended1)),
            RdpInputType.Mouse =>
                (ushort)(input.Flags &
                    (ushort)(RdpMouseFlags.Button1 |
                        RdpMouseFlags.Button2 |
                        RdpMouseFlags.Button3)),
            RdpInputType.ExtendedMouse =>
                (ushort)(input.Flags &
                    (ushort)(RdpExtendedMouseFlags.Button1 |
                        RdpExtendedMouseFlags.Button2)),
            _ => input.Flags,
        };
        return new PendingInputReleaseKey(
            connection,
            generation,
            input.Type,
            flags,
            input.Code);
    }

    private void PresentInputFailure()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        ClearPendingInputReleases();
        SetInputFaulted(true);
        _presentationError = new RdpErrorInfo(
            "RdpInputReleaseFailed",
            "RdpInputReleaseFailedDescription");
        State = RdpSessionState.Cancelled;
        ClearRemoteFrame();
        RefreshStatusPresentation();

        var connection = _connection;
        if (connection is null)
        {
            return;
        }

        try
        {
            connection.Cancel(RdpCancelReason.User);
        }
        catch (Exception exception)
        {
            PresentFailure(exception);
        }
    }

    private void SetInputFaulted(bool value)
    {
        if (_inputFaulted == value)
        {
            return;
        }

        _inputFaulted = value;
        OnPropertyChanged(nameof(CanSendInput));
        OnPropertyChanged(nameof(CanToggleKeyboardCapture));
        OnPropertyChanged(nameof(CanUseRdpCopy));
        OnPropertyChanged(nameof(CanUseRdpAutotype));
        OnPropertyChanged(nameof(CanUseRdpSaveFiles));
        OnPropertyChanged(nameof(RdpAutotypeToolTip));
        OnPropertyChanged(nameof(ClipboardPasteToolTip));
    }

    public void ReportFrameReadFailure()
    {
        RunOnUiThread(() =>
        {
            _presentationError = new RdpErrorInfo(
                "RdpFrameUnavailable",
                "RdpFrameUnavailableDescription");
            State = RdpSessionState.Failed;
            ClearRemoteFrame();
        });
    }

    [RelayCommand]
    private void DismissNotice() => Notice = null;

    internal override void SetSelected(bool selected)
    {
        var changed = IsSelected != selected;
        IsSelected = selected;
        if (changed)
        {
            InvalidateFramePresentation();
            UpdateDisplayUpdates();
        }

        if (!selected)
        {
            CancelClipboardPaste();
            RefreshFramePresentation();
        }
        else
        {
            RefreshFramePresentation();
            RequestFrameRedraw();
        }
    }

    internal override ValueTask CloseByUserAsync() => new(GetOrStartDispose(RdpCancelReason.User));

    public override ValueTask DisposeAsync() => new(GetOrStartDispose(RdpCancelReason.Shutdown));

    protected override void RefreshLocalizedProperties()
    {
        OnPropertyChanged(nameof(TabAccessibleName));
        OnPropertyChanged(nameof(StateLabel));
        OnPropertyChanged(nameof(KeyboardCaptureToolTip));
        OnPropertyChanged(nameof(ClipboardPasteToolTip));
        RefreshStatusPresentation();
    }

    [RelayCommand(CanExecute = nameof(CanCancel))]
    private void CancelConnection()
    {
        var attempt = _attempt;
        attempt?.Cancel();
        Interaction.CancelPendingRequests();
        try
        {
            if (State is RdpSessionState.Connecting or RdpSessionState.Connected)
            {
                _connection?.Cancel(RdpCancelReason.User);
            }
        }
        catch (Exception exception)
        {
            PresentFailure(exception);
        }
    }

    [RelayCommand(CanExecute = nameof(CanReconnect))]
    private async Task ReconnectAsync()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (!await TryDisposeConnectionAsync())
        {
            return;
        }

        ClearRemoteFrame();
        await ConnectAsync().ConfigureAwait(true);
    }

    private async Task ConnectCoreAsync()
    {
        if (Volatile.Read(ref _disposed) != 0 ||
            (!CanReconnect && State is not RdpSessionState.Created) ||
            Interlocked.Exchange(ref _connecting, 1) != 0)
        {
            return;
        }

        Interaction.CancelPendingRequests();
        ClearPendingInputReleases();
        SetInputFaulted(false);
        var attempt = CancellationTokenSource.CreateLinkedTokenSource(
            _lifetime.Token);
        _attempt = attempt;
        Interlocked.Exchange(ref _certificateRejected, 0);
        Interlocked.Exchange(ref _recordedConnected, 0);
        _presentationError = null;
        ClearRemoteFrame();
        State = RdpSessionState.Connecting;

        IRdpSessionConnection? connection = null;
        var started = false;
        try
        {
            if (_factory is null)
            {
                throw new HostConnectionException(
                    NestDeck.Core.Connections.HostConnectionError.Configuration,
                    "RDP is not configured.");
            }

            connection = await _factory.CreateAsync(
                    Host,
                    SessionId,
                    new AttemptInteraction(this, Interaction, attempt),
                    (request, token) => VerifyCertificateAsync(
                        attempt,
                        request,
                        token),
                    attempt.Token)
                .ConfigureAwait(true);
            if (IsAttemptFinished(attempt))
            {
                _connection = connection;
                return;
            }

            _connection = connection;
            Attach(connection);
            await QueueViewportResize().ConfigureAwait(true);
            await Task.Run(connection.Start).ConfigureAwait(true);
            started = true;
        }
        catch (OperationCanceledException) when (attempt.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            if (!IsAttemptFinished(attempt))
            {
                PresentFailure(exception);
            }
        }
        finally
        {
            var wasCurrentAttempt = ReferenceEquals(_attempt, attempt);
            var cancelled = attempt.IsCancellationRequested;
            Exception? cleanupFailure = null;

            if (!started &&
                connection is not null &&
                ReferenceEquals(_connection, connection) &&
                Volatile.Read(ref _disposed) == 0)
            {
                try
                {
                    await DisposeConnectionAsync().ConfigureAwait(true);
                }
                catch (Exception exception)
                {
                    cleanupFailure = exception;
                }
            }

            var connectionRetained =
                connection is not null &&
                ReferenceEquals(_connection, connection);
            if (wasCurrentAttempt &&
                !started &&
                !connectionRetained &&
                ReferenceEquals(_attempt, attempt))
            {
                _attempt = null;
                attempt.Dispose();
            }

            Interlocked.Exchange(ref _connecting, 0);
            if (wasCurrentAttempt &&
                !started &&
                Volatile.Read(ref _disposed) == 0 &&
                cancelled &&
                State is RdpSessionState.Created or RdpSessionState.Connecting)
            {
                State = RdpSessionState.Cancelled;
            }

            if (cleanupFailure is not null)
            {
                ExceptionDispatchInfo.Capture(cleanupFailure).Throw();
            }
        }
    }

    private void Attach(IRdpSessionConnection connection)
    {
        Interlocked.Increment(ref _inputGeneration);
        ClearPendingInputReleases();
        _statusHandler = status => OnStatusChanged(connection, status);
        _frameHandler = frame => OnFrameUpdated(connection, frame);
        _faultHandler = fault => OnFaulted(connection, fault);
        _clipboardStateHandler =
            status => OnClipboardStateChanged(connection);
        _remoteClipboardTextHandler =
            text => OnConnectionClipboardTextReceived(connection, text);
        _remoteClipboardFilesHandler =
            _ => OnConnectionClipboardFilesReceived(connection);
        connection.StatusChanged += _statusHandler;
        connection.FrameUpdated += _frameHandler;
        connection.Faulted += _faultHandler;
        connection.ClipboardStateChanged += _clipboardStateHandler;
        connection.ClipboardTextReceived += _remoteClipboardTextHandler;
        connection.ClipboardFilesReceived += _remoteClipboardFilesHandler;
    }

    private void Detach(IRdpSessionConnection connection)
    {
        if (_statusHandler is not null)
        {
            connection.StatusChanged -= _statusHandler;
        }

        if (_frameHandler is not null)
        {
            connection.FrameUpdated -= _frameHandler;
        }

        if (_faultHandler is not null)
        {
            connection.Faulted -= _faultHandler;
        }

        if (_clipboardStateHandler is not null)
        {
            connection.ClipboardStateChanged -= _clipboardStateHandler;
        }

        if (_remoteClipboardTextHandler is not null)
        {
            connection.ClipboardTextReceived -= _remoteClipboardTextHandler;
        }

        if (_remoteClipboardFilesHandler is not null)
        {
            connection.ClipboardFilesReceived -= _remoteClipboardFilesHandler;
        }

        _statusHandler = null;
        _frameHandler = null;
        _faultHandler = null;
        _clipboardStateHandler = null;
        _remoteClipboardTextHandler = null;
        _remoteClipboardFilesHandler = null;
    }

    private void OnStatusChanged(
        IRdpSessionConnection connection,
        RdpSessionStatus status)
    {
        if (ReferenceEquals(_connection, connection))
        {
            RunOnUiThread(() => ApplyStatus(connection, status));
        }
    }

    private void ApplyStatus(
        IRdpSessionConnection connection,
        RdpSessionStatus status)
    {
        if (Volatile.Read(ref _disposed) != 0 ||
            !ReferenceEquals(_connection, connection) ||
            _inputFaulted)
        {
            return;
        }

        _presentationError = status.State switch
        {
            RdpSessionState.Disconnected or RdpSessionState.Failed or
                RdpSessionState.Cancelled => RdpErrorPresenter.ForStatus(
                    status,
                    Volatile.Read(ref _certificateRejected) != 0),
            _ => null,
        };
        State = status.State;
        if (status.State == RdpSessionState.Connected)
        {
            UpdateDisplayUpdates();
            _ = QueueViewportResize();
            if (Interlocked.CompareExchange(ref _recordedConnected, 1, 0) == 0)
            {
                _recordTask = RecordConnectedAsync();
            }

            RequestFrameRedraw();
        }
        else if (status.State is RdpSessionState.Disconnected or
                 RdpSessionState.Failed or
                 RdpSessionState.Cancelled)
        {
            ClearRemoteFrame();
            _ = TryDisposeConnectionAsync();
        }
    }

    private void OnFrameUpdated(
        IRdpSessionConnection connection,
        RdpFrameInfo frame)
    {
        var presentationGeneration = Volatile.Read(
            ref _framePresentationGeneration);
        if (!ReferenceEquals(_connection, connection) ||
            State != RdpSessionState.Connected)
        {
            return;
        }

        QueueFrameForPresentation(
            frame,
            presentationGeneration);
    }

    private void OnFaulted(
        IRdpSessionConnection connection,
        RdpSessionFault fault)
    {
        if (!ReferenceEquals(_connection, connection))
        {
            return;
        }

        RunOnUiThread(() =>
        {
            if (ReferenceEquals(_connection, connection) &&
                Volatile.Read(ref _disposed) == 0)
            {
                if (fault.IsClipboard)
                {
                    SetNotice(Strings.Get("RdpClipboardFailed"));
                    return;
                }

                PresentFailure(fault.Exception);
            }
        });
    }

    private async Task<RdpCertificateDecision> VerifyCertificateAsync(
        CancellationTokenSource attempt,
        RdpCertificateRequest request,
        CancellationToken cancellationToken)
    {
        if (!IsAttemptCurrent(attempt))
        {
            return RdpCertificateDecision.Reject;
        }

        var decision = await Interaction
            .VerifyCertificateAsync(request, cancellationToken)
            .ConfigureAwait(false);
        if (!IsAttemptCurrent(attempt))
        {
            return RdpCertificateDecision.Reject;
        }

        if (decision == RdpCertificateDecision.Reject)
        {
            Interlocked.Exchange(ref _certificateRejected, 1);
        }

        return decision;
    }

    private bool IsAttemptCurrent(CancellationTokenSource attempt)
    {
        return Volatile.Read(ref _disposed) == 0 &&
               ReferenceEquals(_attempt, attempt) &&
               !attempt.IsCancellationRequested;
    }

    private void PresentFailure(Exception exception)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        _presentationError = RdpErrorPresenter.ForException(exception);
        State = RdpSessionState.Failed;
        ClearRemoteFrame();
        RunOnUiThread(RefreshStatusPresentation);
    }

    private void ClearRemoteFrame()
    {
        CancelClipboardPaste();
        ClearPendingFrame();
        ReleaseCachedFrameBitmap();
        HasRemoteFrame = false;
        IsStatusVisible = true;
        FrameWidth = 0;
        FrameHeight = 0;
        FrameCleared?.Invoke(this, EventArgs.Empty);
    }

    private void ClearPendingFrame()
    {
        lock (_frameGate)
        {
            _pendingFrame = null;
        }
    }

    private void RefreshStatusPresentation()
    {
        var (title, description) = _presentationError is { } error
            ? (error.Title, error.Message)
            : DescribeState(State);
        StatusTitle = title;
        StatusDescription = description;
        IsStatusVisible = State != RdpSessionState.Connected ||
                          !HasRemoteFrame;
        OnPropertyChanged(nameof(TabAccessibleName));
        OnPropertyChanged(nameof(StateLabel));
    }

    partial void OnStateChanged(RdpSessionState value)
    {
        InvalidateFramePresentation();
        if (value != RdpSessionState.Connected)
        {
            CancelClipboardPaste();
        }

        if (value is RdpSessionState.Disconnected or
            RdpSessionState.Failed or
            RdpSessionState.Cancelled)
        {
            _attempt?.Cancel();
            ClearPendingInputReleases();
        }

        RefreshFramePresentation();
        RefreshStatusPresentation();
    }

    private static (string Title, string Description) DescribeState(
        RdpSessionState state)
    {
        return state switch
        {
            RdpSessionState.Created => (
                Strings.Get("RdpReady"),
                Strings.Get("RdpReadyDescription")),
            RdpSessionState.Connecting => (
                Strings.Get("RdpConnecting"),
                Strings.Get("RdpConnectingDescription")),
            RdpSessionState.Connected => (
                Strings.Get("RdpConnected"),
                Strings.Get("RdpWaitingForFrame")),
            RdpSessionState.Disconnecting => (
                Strings.Get("RdpDisconnecting"),
                Strings.Get("RdpDisconnectingDescription")),
            RdpSessionState.Disconnected => (
                Strings.Get("RdpDisconnected"),
                Strings.Get("RdpDisconnectedDescription")),
            RdpSessionState.Failed => (
                Strings.Get("RdpSessionFailed"),
                Strings.Get("RdpSessionFailedDescription")),
            RdpSessionState.Cancelled => (
                Strings.Get("RdpCancelled"),
                Strings.Get("RdpCancelledDescription")),
            _ => (
                Strings.Get("RdpSessionFailed"),
                Strings.Get("RdpSessionFailedDescription")),
        };
    }

    private async Task RecordConnectedAsync()
    {
        var connected = _connected;
        if (connected is null)
        {
            return;
        }

        try
        {
            await connected(Host, _lifetime.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception)
        {
            SetNotice(Strings.Get("RdpConnectionRecordError"));
        }
    }

    private void PresentCleanupNotice() =>
        SetNotice(Strings.Get("RdpCleanupError"));

    private void SetNotice(string message)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (Dispatcher.UIThread.CheckAccess())
        {
            Notice = message;
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            if (Volatile.Read(ref _disposed) == 0)
            {
                Notice = message;
            }
        });
    }

    private async Task<bool> TryDisposeConnectionAsync()
    {
        try
        {
            await DisposeConnectionAsync().ConfigureAwait(true);
            return true;
        }
        catch (Exception)
        {
            PresentCleanupNotice();
            return false;
        }
    }

    private async Task DisposeConnectionAsync(RdpCancelReason reason = RdpCancelReason.Shutdown)
    {
        await _connectionDisposeGate.WaitAsync().ConfigureAwait(false);
        try
        {
            var connection = _connection;
            if (connection is null)
            {
                return;
            }

            var attempt = _attempt;
            attempt?.Cancel();
            Interaction.CancelPendingRequests();
            CancelClipboardPaste();
            Detach(connection);
            if (connection.State is RdpSessionState.Connecting or
                RdpSessionState.Connected)
            {
                try
                {
                    connection.Cancel(reason);
                }
                catch (Exception)
                {
                }
            }

            await connection.DisposeAsync().ConfigureAwait(false);
            if (ReferenceEquals(_connection, connection))
            {
                _connection = null;
                Interlocked.Increment(ref _inputGeneration);
                ClearPendingInputReleases();
                if (attempt is not null &&
                    ReferenceEquals(_attempt, attempt))
                {
                    _attempt = null;
                    attempt.Dispose();
                }

                if (Volatile.Read(ref _recordedConnected) != 0 && ConnectionReleased is { } released)
                {
                    Dispatcher.UIThread.Post(released, DispatcherPriority.Background);
                }
            }
        }
        finally
        {
            _connectionDisposeGate.Release();
        }
    }

    private bool IsAttemptFinished(CancellationTokenSource attempt)
    {
        return Volatile.Read(ref _disposed) != 0 ||
               attempt.IsCancellationRequested ||
               !ReferenceEquals(_attempt, attempt);
    }

    private Task GetOrStartDispose(RdpCancelReason reason)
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

            return _disposeTask ??= DisposeCoreAsync(reason);
        }
    }

    private async Task DisposeCoreAsync(RdpCancelReason reason)
    {
        Interlocked.Exchange(ref _disposed, 1);
        Volatile.Write(ref _framePresentationEnabled, 0);
        Interlocked.Increment(ref _framePresentationGeneration);
        CancelClipboardPaste();
        _attempt?.Cancel();
        ClearPendingInputReleases();
        SetInputFaulted(true);
        try
        {
            _lifetime.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        List<Exception>? failures = null;
        try
        {
            await RunOnUiThreadAsync(() =>
            {
                StopFramePresentation();
                ClearRemoteFrame();
            }).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            (failures ??= []).Add(exception);
        }

        var connectTask = _connectTask;
        _connectTask = null;
        if (connectTask is not null)
        {
            try
            {
                await connectTask.ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                (failures ??= []).Add(exception);
            }
        }

        if (_recordTask is { } recordTask)
        {
            try
            {
                await recordTask.ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                (failures ??= []).Add(exception);
            }
        }

        try
        {
            await DisposeConnectionAsync(reason).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            (failures ??= []).Add(exception);
        }

        await RunOnUiThreadAsync(() =>
        {
            Interaction.CancelPendingRequests();
            Interaction.Dispose();
        }).ConfigureAwait(false);

        if (failures is not null)
        {
            throw new AggregateException(
                "The RDP session could not be fully closed.",
                failures);
        }

        _lifetime.Dispose();
    }

    private void RunOnUiThread(Action action)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (Dispatcher.UIThread.CheckAccess())
        {
            action();
        }
        else
        {
            Dispatcher.UIThread.Post(action);
        }
    }

    private static async Task RunOnUiThreadAsync(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            action();
            return;
        }

        await Dispatcher.UIThread.InvokeAsync(action);
    }

    private readonly record struct PendingInputReleaseKey(
        IRdpSessionConnection Connection,
        long Generation,
        RdpInputType Type,
        ushort Flags,
        int Code);

    private sealed class PendingInputRelease(RdpInputEvent input)
    {
        public RdpInputEvent Input { get; } = input;

        public int Attempts { get; set; } = 1;
    }

    private sealed class AttemptInteraction(
        RdpSessionTabViewModel owner,
        IRdpConnectionInteraction inner,
        CancellationTokenSource attempt) : IRdpConnectionInteraction
    {
        public async ValueTask<SecretMaterial?> RequestCredentialAsync(
            RdpCredentialRequest request,
            CancellationToken token)
        {
            if (!owner.IsAttemptCurrent(attempt))
            {
                return null;
            }

            var secret = await inner
                .RequestCredentialAsync(request, token)
                .ConfigureAwait(false);
            if (secret is null)
            {
                return null;
            }

            if (owner.IsAttemptCurrent(attempt))
            {
                return secret;
            }

            secret.Dispose();
            return null;
        }
    }
}

internal readonly record struct RdpHeldInputResult(
    RdpOperationStatus Status,
    long Generation);
