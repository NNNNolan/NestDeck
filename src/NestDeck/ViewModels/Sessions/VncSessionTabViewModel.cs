using System.Diagnostics;
using System.Text;
using System.Threading.Channels;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NestDeck.Core.Connections;
using NestDeck.Core.Hosts;
using NestDeck.Services.Sessions;
using NestDeck.Models.Sessions;
using NestDeck.Resources;
using NestDeck.Protocols.Vnc;

namespace NestDeck.ViewModels.Sessions;

public enum VncSessionUiState
{
    Created,
    Connecting,
    Connected,
    Disconnected,
    Failed,
    Canceled,
    Closed
}

public sealed partial class VncSessionTabViewModel : SessionTabViewModel
{
    private const int InputQueueCapacity = 256;
    private const int MaximumClipboardCharacters = 256 * 1024;
    private static readonly TimeSpan FrameInterval =
        TimeSpan.FromMilliseconds(1000d / 60d);

    private readonly IVncSessionFactory _factory;
    private readonly Func<HostProfile, CancellationToken, Task>? _connected;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly object _disposeLock = new();
    private readonly object _heldKeysLock = new();
    private readonly HashSet<(uint Keysym, uint ScanCode)> _heldKeys = [];
    private readonly List<IVncSession> _pendingSessionDisposals = [];
    private IVncSession? _session;
    private CancellationTokenSource? _sessionCancellation;
    private CancellationTokenSource? _attempt;
    private Channel<VncInputCommand>? _inputChannel;
    private Task _inputTask = Task.CompletedTask;
    private Task _displayUpdateTask = Task.CompletedTask;
    private Task? _disposeTask;
    private Task? _connectionTask;
    private HostConnectionError? _lastConnectionError;
    private string? _lastClipboardText;
    private long _clipboardRevision;
    private bool _isPresentationVisible;
    private int _displayUpdateGeneration;
    private int _inputOverflowed;
    private int _framePending;
    private int _frameScheduled;
    private int _operationVersion;
    private int _disposed;
    private long _lastFrameTimestamp;
    private int _lastPointerX;
    private int _lastPointerY;

    public VncSessionTabViewModel(
        HostProfile host,
        IVncSessionFactory factory,
        Func<HostProfile, CancellationToken, Task>? connected = null,
        Func<Guid, CancellationToken, Task<HostProfile?>>? reloadHost = null)
        : base(host, reloadHost)
    {
        _factory = factory ?? throw new ArgumentNullException(nameof(factory));
        _connected = connected;
        Interaction = new VncConnectionInteractionViewModel();
        Interaction.CredentialCancelRequested += CancelAttempt;
    }

    public override Guid SessionId { get; } = Guid.NewGuid();

    public override string TabTitle => Host.Name;

    public override string TabAccessibleName => Strings.Format(
        "SessionTabAccessible",
        Host.Name,
        Endpoint,
        PaneStateLabel,
        1);

    public string Endpoint
    {
        get
        {
            var address = Host.Address.Contains(':', StringComparison.Ordinal) &&
                          !Host.Address.StartsWith("[", StringComparison.Ordinal)
                ? $"[{Host.Address}]"
                : Host.Address;
            return $"{address}:{Host.Port}";
        }
    }

    public string ProtocolLabel => "VNC";

    public VncConnectionInteractionViewModel Interaction { get; }

    public bool IsTextClipboardEnabled => Host.VncOptions?.TextClipboardEnabled ?? true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsConnected))]
    [NotifyPropertyChangedFor(nameof(StatusTitle))]
    [NotifyPropertyChangedFor(nameof(StatusDescription))]
    [NotifyPropertyChangedFor(nameof(PaneStateLabel))]
    [NotifyPropertyChangedFor(nameof(CanSendInput))]
    [NotifyCanExecuteChangedFor(nameof(ReconnectCommand))]
    [NotifyCanExecuteChangedFor(nameof(CancelConnectionCommand))]
    [NotifyCanExecuteChangedFor(nameof(DisconnectCommand))]
    private VncSessionUiState _state = VncSessionUiState.Created;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ReconnectCommand))]
    [NotifyCanExecuteChangedFor(nameof(CancelConnectionCommand))]
    [NotifyCanExecuteChangedFor(nameof(DisconnectCommand))]
    private bool _isBusy;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSendInput))]
    private bool _isSelected = true;

    [ObservableProperty]
    private bool _isStatusVisible = true;

    public string StatusTitle => DescribeStateTitle(State);

    public string StatusDescription => State == VncSessionUiState.Failed
        ? DescribeConnectionFailure(_lastConnectionError, Endpoint)
        : Endpoint;

    [ObservableProperty]
    private bool _canReconnect;

    [ObservableProperty]
    private bool _canCancel;

    [ObservableProperty]
    private bool _canDisconnect;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNotice))]
    private string? _notice;

    [ObservableProperty]
    private string _desktopName = string.Empty;

    [ObservableProperty]
    private string _resolutionLabel = "0 × 0";

    [ObservableProperty]
    private string _encodingLabel = string.Empty;

    [ObservableProperty]
    private string _securityLabel = string.Empty;

    public override bool IsConnected => State == VncSessionUiState.Connected;

    internal override bool CanReuse => IsConnected || IsBusy;

    public bool HasNotice => !string.IsNullOrWhiteSpace(Notice);

    public bool CanSendInput => IsConnected && IsSelected;

    public string PaneStateLabel => DescribeStateLabel(State);

    public event Action<bool>? FrameReady;

    public event Action<VncPointer>? PointerUpdated;

    public event Action<string>? ClipboardTextReceived;

    internal event Func<Task<bool>>? ClipboardRequested;

    public Task ConnectAsync()
    {
        return StartConnection();
    }

    internal override void SetSelected(bool selected)
    {
        IsSelected = selected;
    }

    partial void OnIsSelectedChanged(bool value)
    {
        UpdateDisplayUpdates();
        RefreshFramePresentation(forceFull: value);
    }

    internal void SetPresentationVisible(bool visible)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            throw new InvalidOperationException(
                "The VNC presentation context must change on the UI thread.");
        }

        if (_isPresentationVisible == visible)
        {
            return;
        }

        _isPresentationVisible = visible;
        UpdateDisplayUpdates();
        RefreshFramePresentation(forceFull: visible);
    }

    internal VncFrameCopy? CopyFrame(
        Span<byte> pixels,
        int stride,
        int width,
        int height,
        bool full)
    {
        var session = _session;
        if (session is null || !session.IsConnected)
        {
            return null;
        }

        var result = session.CopyFrame(
            pixels,
            stride,
            width,
            height,
            full);
        if ((result.Width != width || result.Height != height) &&
            result.Width > 0 && result.Height > 0)
        {
            ResolutionLabel = $"{result.Width} × {result.Height}";
        }

        var encoding = session.LastEncoding;
        if (!string.IsNullOrEmpty(encoding) &&
            !string.Equals(EncodingLabel, encoding, StringComparison.Ordinal))
        {
            EncodingLabel = encoding;
        }

        return result;
    }

    internal bool HasSession => _session is not null;

    public void SendKey(uint keysym, uint scanCode, bool down, bool paste = false)
    {
        if (keysym == 0 ||
            !IsConnected ||
            down && !CanSendInput)
        {
            return;
        }

        EnqueueInput(new VncInputCommand(
            VncInputCommandKind.Key,
            KeySym: keysym,
            ScanCode: scanCode,
            Down: down,
            SyncClipboard: down && paste && IsTextClipboardEnabled));
    }

    public void SendPointer(VncButtons buttons, int x, int y)
    {
        if (!IsConnected ||
            buttons != VncButtons.None && !CanSendInput)
        {
            return;
        }

        _lastPointerX = x;
        _lastPointerY = y;
        EnqueueInput(new VncInputCommand(
            VncInputCommandKind.Pointer,
            Buttons: buttons,
            X: checked((ushort)x),
            Y: checked((ushort)y)));
    }

    internal void ReleasePointer() => SendPointer(VncButtons.None, _lastPointerX, _lastPointerY);

    public void SendWheel(VncButtons wheelButton, int x, int y, VncButtons heldButtons = VncButtons.None)
    {
        if (!CanSendInput ||
            wheelButton is not (VncButtons.WheelUp or VncButtons.WheelDown or
                VncButtons.WheelLeft or VncButtons.WheelRight))
        {
            return;
        }

        SendPointer(heldButtons | wheelButton, x, y);
        SendPointer(heldButtons, x, y);
    }

    public void SendText(string text)
    {
        if (!CanSendInput || string.IsNullOrEmpty(text))
        {
            return;
        }

        foreach (var rune in text.EnumerateRunes())
        {
            var keysym = VncInputMapping.ToTextKeysym(rune);
            SendKey(keysym, 0, down: true);
            SendKey(keysym, 0, down: false);
        }
    }

    public void SendCtrlAltDelete()
    {
        if (!CanSendInput)
        {
            return;
        }

        SendKey(VncInputMapping.ControlL, 0x1D, down: true);
        SendKey(VncInputMapping.AltL, 0x38, down: true);
        SendKey(0xFFFF, 0x153, down: true);
        SendKey(0xFFFF, 0x153, down: false);
        SendKey(VncInputMapping.AltL, 0x38, down: false);
        SendKey(VncInputMapping.ControlL, 0x1D, down: false);
    }

    public async Task<bool> SendLocalClipboardAsync(string text)
    {
        if (!IsTextClipboardEnabled ||
            !CanSendInput ||
            string.IsNullOrEmpty(text) ||
            _session is not { } session ||
            _sessionCancellation is not { } cancellation)
        {
            return false;
        }

        if (text.Length > MaximumClipboardCharacters)
        {
            Notice = Strings.Get("VncClipboardTooLarge");
            return false;
        }

        if (string.Equals(text, _lastClipboardText, StringComparison.Ordinal))
        {
            return true;
        }

        var clipboardRevision = Volatile.Read(ref _clipboardRevision);
        try
        {
            await session.SendClipboardAsync(text, cancellation.Token)
                .ConfigureAwait(true);
            if (ReferenceEquals(session, _session) &&
                clipboardRevision == Volatile.Read(ref _clipboardRevision))
            {
                _lastClipboardText = text;
            }

            return ReferenceEquals(session, _session) && CanSendInput;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
        catch (Exception)
        {
            if (ReferenceEquals(session, _session))
            {
                ReportClipboardFailure();
            }
        }

        return false;
    }

    internal void ReportClipboardFailure() => Notice = Strings.Get("VncClipboardFailed");

    private void ClearClipboardState()
    {
        _lastClipboardText = null;
        Interlocked.Increment(ref _clipboardRevision);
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
    private Task DisconnectAsync() =>
        DisconnectCoreAsync(error: null, failed: false);

    [RelayCommand]
    private void DismissNotice() => Notice = null;

    private async Task RunConnectionAsync()
    {
        if (Volatile.Read(ref _disposed) != 0 ||
            IsBusy ||
            State == VncSessionUiState.Connected)
        {
            return;
        }

        var reconnecting = State != VncSessionUiState.Created;
        var version = Interlocked.Increment(ref _operationVersion);
        var attempt = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _attempt = attempt;
        IsBusy = true;
        CanCancel = true;
        CanReconnect = false;
        Notice = null;
        SetState(
            VncSessionUiState.Connecting,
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
                    SetState(VncSessionUiState.Failed, HostConnectionError.Configuration);
                    return;
                }

                OnPropertyChanged(nameof(Endpoint));
                OnPropertyChanged(nameof(IsTextClipboardEnabled));
            }

            var session = await _factory
                .ConnectAsync(Host, Interaction, attempt.Token)
                .ConfigureAwait(true);
            if (IsAttemptObsolete(version, attempt))
            {
                StagePendingSession(session);
                var cleanup = await DisposePendingSessionsAsync()
                    .ConfigureAwait(true);
                if (Volatile.Read(ref _disposed) == 0 &&
                    version == Volatile.Read(ref _operationVersion) &&
                    attempt.IsCancellationRequested)
                {
                    SetState(
                        VncSessionUiState.Canceled,
                        HostConnectionError.Disconnected);
                }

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

            AttachSession(session);
            // The receive loop starts before the factory returns the session.
            if (!session.IsConnected)
            {
                await DisconnectCoreAsync(HostConnectionError.Disconnected, failed: false);
                return;
            }

            SetState(VncSessionUiState.Connected, error: null);
            if (!_isPresentationVisible)
            {
                UpdateDisplayUpdates();
            }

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
                    VncSessionUiState.Canceled,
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

            var error = FindHostError(exception)?.Error ?? HostConnectionError.Network;
            SetState(VncSessionUiState.Failed, error);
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

    private void AttachSession(IVncSession session)
    {
        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(
            _lifetime.Token);
        _session = session;
        _sessionCancellation = cancellation;
        ClearClipboardState();
        _heldKeys.Clear();
        Interlocked.Exchange(ref _inputOverflowed, 0);
        Interlocked.Exchange(ref _framePending, 0);
        Interlocked.Exchange(ref _frameScheduled, 0);
        _lastFrameTimestamp = 0;

        session.FrameAvailable += OnFrameAvailable;
        session.Disconnected += OnSessionDisconnected;
        session.PointerChanged += OnPointerChanged;
        if (IsTextClipboardEnabled)
        {
            session.ClipboardReceived += OnClipboardReceived;
        }

        session.InfoChanged += OnInfoChanged;

        var channel = Channel.CreateBounded<VncInputCommand>(
            new BoundedChannelOptions(InputQueueCapacity)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.Wait
            });
        _inputChannel = channel;
        _inputTask = Task.Run(
            () => PumpInputAsync(session, channel, cancellation.Token),
            CancellationToken.None);
        _displayUpdateTask = Task.CompletedTask;
        RefreshSessionInfo();
    }

    private void OnFrameAvailable()
    {
        if (!IsConnected)
        {
            return;
        }

        if (Interlocked.Exchange(ref _framePending, 1) == 0)
        {
            Dispatcher.UIThread.Post(
                () => ScheduleFramePump(immediate: false),
                DispatcherPriority.Render);
        }
    }

    private void OnSessionDisconnected(Exception? exception)
    {
        var session = _session;
        Dispatcher.UIThread.Post(() =>
        {
            if (session is null || !ReferenceEquals(session, _session) ||
                Volatile.Read(ref _disposed) != 0 ||
                State != VncSessionUiState.Connected)
            {
                return;
            }

            var error = exception is null
                ? HostConnectionError.Disconnected
                : FindHostError(exception)?.Error ?? HostConnectionError.Network;
            _ = DisconnectCoreAsync(error, failed: exception is not null);
        }, DispatcherPriority.Background);
    }

    private void OnPointerChanged(VncPointer pointer)
    {
        var session = _session;
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        Dispatcher.UIThread.Post(
            () =>
            {
                if (ReferenceEquals(session, _session) && CanSendInput &&
                    Volatile.Read(ref _disposed) == 0)
                {
                    PointerUpdated?.Invoke(pointer);
                }
            },
            DispatcherPriority.Input);
    }

    private void OnClipboardReceived(string text)
    {
        var session = _session;
        Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(session, _session) ||
                !CanSendInput ||
                Volatile.Read(ref _disposed) != 0 ||
                string.IsNullOrEmpty(text) ||
                text.Length > MaximumClipboardCharacters)
            {
                return;
            }

            Interlocked.Increment(ref _clipboardRevision);
            _lastClipboardText = text;
            ClipboardTextReceived?.Invoke(text);
        }, DispatcherPriority.Background);
    }

    private void OnInfoChanged()
    {
        Dispatcher.UIThread.Post(
            RefreshSessionInfo,
            DispatcherPriority.Background);
    }

    private void RefreshSessionInfo()
    {
        if (_session is not { } session ||
            Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        var info = session.Info;
        if (!string.Equals(DesktopName, info.DesktopName, StringComparison.Ordinal))
        {
            DesktopName = info.DesktopName;
        }

        var security = string.IsNullOrWhiteSpace(info.Security)
            ? $"RFB {info.ProtocolVersion}"
            : $"{info.Security} {info.ProtocolVersion}";
        if (!string.Equals(SecurityLabel, security, StringComparison.Ordinal))
        {
            SecurityLabel = security;
        }
    }

    private void ScheduleFramePump(bool immediate)
    {
        if (!IsFramePresentationActive() ||
            Volatile.Read(ref _disposed) != 0)
        {
            Interlocked.Exchange(ref _framePending, 0);
            Interlocked.Exchange(ref _frameScheduled, 0);
            return;
        }

        if (Interlocked.CompareExchange(ref _frameScheduled, 1, 0) != 0)
        {
            return;
        }

        var delay = TimeSpan.Zero;
        if (!immediate && _lastFrameTimestamp != 0)
        {
            var elapsed = Stopwatch.GetElapsedTime(_lastFrameTimestamp);
            if (elapsed < FrameInterval)
            {
                delay = FrameInterval - elapsed;
            }
        }

        if (delay <= TimeSpan.Zero)
        {
            PublishLatestFrame();
            return;
        }

        DispatcherTimer.RunOnce(
            PublishLatestFrame,
            delay,
            DispatcherPriority.Render);
    }

    private void PublishLatestFrame()
    {
        Interlocked.Exchange(ref _frameScheduled, 0);
        if (!IsFramePresentationActive() ||
            Volatile.Read(ref _disposed) != 0)
        {
            Interlocked.Exchange(ref _framePending, 0);
            return;
        }

        if (Interlocked.Exchange(ref _framePending, 0) == 0)
        {
            return;
        }

        _lastFrameTimestamp = Stopwatch.GetTimestamp();
        FrameReady?.Invoke(false);
        if (Volatile.Read(ref _framePending) != 0)
        {
            ScheduleFramePump(immediate: false);
        }
    }

    private void RefreshFramePresentation(bool forceFull)
    {
        if (!IsFramePresentationActive())
        {
            Interlocked.Exchange(ref _framePending, 0);
            return;
        }

        if (forceFull)
        {
            _lastFrameTimestamp = 0;
            Interlocked.Exchange(ref _frameScheduled, 0);
            Interlocked.Exchange(ref _framePending, 0);
            FrameReady?.Invoke(true);
            return;
        }

        Interlocked.Exchange(ref _framePending, 1);
        ScheduleFramePump(immediate: false);
    }

    private bool IsFramePresentationActive() =>
        Volatile.Read(ref _disposed) == 0 &&
        IsSelected &&
        State == VncSessionUiState.Connected &&
        _isPresentationVisible;

    private void UpdateDisplayUpdates()
    {
        var generation = Interlocked.Increment(ref _displayUpdateGeneration);
        var session = _session;
        var cancellation = _sessionCancellation;
        if (session is null || cancellation is null)
        {
            return;
        }

        var desired = IsFramePresentationActive();
        var task = ApplyDisplayUpdatesAfterAsync(
            _displayUpdateTask,
            session,
            cancellation.Token,
            desired,
            generation);
        _displayUpdateTask = task;
        _ = ObserveDisplayUpdatesAsync(task);
    }

    private async Task ApplyDisplayUpdatesAfterAsync(
        Task previous,
        IVncSession session,
        CancellationToken cancellationToken,
        bool visible,
        int generation)
    {
        try
        {
            await previous.ConfigureAwait(false);
        }
        catch (Exception)
        {
        }

        if (generation != Volatile.Read(ref _displayUpdateGeneration) ||
            !ReferenceEquals(session, _session) ||
            Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        try
        {
            await session
                .SetDisplayUpdatesAsync(visible, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (ReferenceEquals(session, _session))
        {
            Dispatcher.UIThread.Post(
                () => ReportRuntimeFailure(exception),
                DispatcherPriority.Background);
        }
    }

    private static async Task ObserveDisplayUpdatesAsync(Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            System.Diagnostics.Trace.TraceError(
                "VNC display update transition failed: {0}",
                exception);
        }
    }

    private bool EnqueueInput(in VncInputCommand command)
    {
        var channel = _inputChannel;
        var session = _session;
        if (channel is null ||
            session is null ||
            !session.IsConnected)
        {
            return false;
        }

        if (!channel.Writer.TryWrite(command))
        {
            Interlocked.Exchange(ref _inputOverflowed, 1);
            return false;
        }

        if (command.Kind == VncInputCommandKind.Key)
        {
            lock (_heldKeysLock)
            {
                if (command.Down)
                {
                    _heldKeys.Add((command.KeySym, command.ScanCode));
                }
                else
                {
                    _heldKeys.Remove((command.KeySym, command.ScanCode));
                }
            }
        }

        return true;
    }

    private async Task PumpInputAsync(
        IVncSession session,
        Channel<VncInputCommand> channel,
        CancellationToken cancellationToken)
    {
        try
        {
            while (await channel.Reader
                       .WaitToReadAsync(cancellationToken)
                       .ConfigureAwait(false))
            {
                if (Interlocked.Exchange(ref _inputOverflowed, 0) != 0)
                {
                    while (channel.Reader.TryRead(out _))
                    {
                    }

                    (uint Keysym, uint ScanCode)[] keys;
                    lock (_heldKeysLock)
                    {
                        keys = [.. _heldKeys];
                        _heldKeys.Clear();
                    }

                    foreach (var key in keys)
                    {
                        await session
                            .KeyAsync(
                                key.Keysym,
                                key.ScanCode,
                                down: false,
                                cancellationToken)
                            .ConfigureAwait(false);
                    }

                    await session
                        .PointerAsync(
                            VncButtons.None,
                            _lastPointerX,
                            _lastPointerY,
                            cancellationToken)
                        .ConfigureAwait(false);
                }

                while (channel.Reader.TryRead(out var command))
                {
                    switch (command.Kind)
                    {
                        case VncInputCommandKind.Key:
                            // Keep the key-up and subsequent input behind the clipboard transfer.
                            if (command.SyncClipboard)
                            {
                                var published = await Dispatcher.UIThread.InvokeAsync(() =>
                                    ReferenceEquals(session, _session) && IsFramePresentationActive() &&
                                    ClipboardRequested is { } publish
                                        ? publish()
                                        : Task.FromResult(false))
                                    .WaitAsync(cancellationToken).ConfigureAwait(false);
                                if (!published)
                                {
                                    break;
                                }
                            }

                            await session
                                .KeyAsync(
                                    command.KeySym,
                                    command.ScanCode,
                                    command.Down,
                                    cancellationToken)
                                .ConfigureAwait(false);
                            break;
                        case VncInputCommandKind.Pointer:
                            await session
                                .PointerAsync(
                                    command.Buttons,
                                    command.X,
                                    command.Y,
                                    cancellationToken)
                                .ConfigureAwait(false);
                            break;
                    }
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (Exception exception) when (ReferenceEquals(session, _session))
        {
            Dispatcher.UIThread.Post(
                () => ReportRuntimeFailure(exception),
                DispatcherPriority.Background);
        }
    }

    internal void ReportPresentationFailure(Exception exception)
    {
        ReportRuntimeFailure(exception);
    }

    private void ReportRuntimeFailure(Exception exception)
    {
        if (State != VncSessionUiState.Connected ||
            Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        var error = FindHostError(exception)?.Error ?? HostConnectionError.Network;
        _ = DisconnectCoreAsync(error, failed: true);
    }

    private async Task DisconnectCoreAsync(
        HostConnectionError? error,
        bool failed)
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
            failed ? VncSessionUiState.Failed : VncSessionUiState.Disconnected,
            error ?? HostConnectionError.Disconnected);
        if (cleanupFailure is not null)
        {
            Notice = Strings.Format("SessionCloseError", cleanupFailure.Message);
        }
    }

    private async Task DisposeRuntimeAsync()
    {
        List<Exception>? failures = null;
        var session = _session;
        _session = null;
        var cancellation = _sessionCancellation;
        _sessionCancellation = null;
        var channel = _inputChannel;
        _inputChannel = null;
        Interlocked.Increment(ref _displayUpdateGeneration);
        Interlocked.Exchange(ref _framePending, 0);
        Interlocked.Exchange(ref _frameScheduled, 0);
        ClearClipboardState();
        lock (_heldKeysLock)
        {
            _heldKeys.Clear();
        }

        if (session is not null)
        {
            StagePendingSession(session);
            session.FrameAvailable -= OnFrameAvailable;
            session.Disconnected -= OnSessionDisconnected;
            session.PointerChanged -= OnPointerChanged;
            session.ClipboardReceived -= OnClipboardReceived;
            session.InfoChanged -= OnInfoChanged;
        }

        if (cancellation is not null)
        {
            try
            {
                cancellation.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
            catch (Exception exception)
            {
                (failures ??= []).Add(exception);
            }
        }

        channel?.Writer.TryComplete();
        try
        {
            await _inputTask.ConfigureAwait(true);
        }
        catch (Exception exception)
        {
            (failures ??= []).Add(exception);
        }
        finally
        {
            _inputTask = Task.CompletedTask;
        }

        try
        {
            await _displayUpdateTask.ConfigureAwait(true);
        }
        catch (Exception exception)
        {
            (failures ??= []).Add(exception);
        }
        finally
        {
            _displayUpdateTask = Task.CompletedTask;
        }

        cancellation?.Dispose();
        var cleanup = await DisposePendingSessionsAsync().ConfigureAwait(true);
        if (cleanup is not null)
        {
            if (failures is null)
            {
                failures = [.. cleanup.InnerExceptions];
            }
            else
            {
                failures.AddRange(cleanup.InnerExceptions);
            }
        }

        DesktopName = string.Empty;
        ResolutionLabel = "0 × 0";
        EncodingLabel = string.Empty;
        SecurityLabel = string.Empty;
        if (failures is not null)
        {
            throw new AggregateException(
                "The VNC session could not be fully closed.",
                failures);
        }
    }

    private void SetState(
        VncSessionUiState state,
        HostConnectionError? error)
    {
        _lastConnectionError = error;
        State = state;
        IsBusy = State == VncSessionUiState.Connecting;
        IsStatusVisible = State != VncSessionUiState.Connected;
        RefreshCapabilities();
    }

    private void RefreshCapabilities()
    {
        CanReconnect =
            !IsBusy &&
            State is VncSessionUiState.Disconnected or
                VncSessionUiState.Failed or
                VncSessionUiState.Canceled;
        CanCancel = IsBusy && _attempt is not null;
        CanDisconnect = State == VncSessionUiState.Connected;
        ReconnectCommand.NotifyCanExecuteChanged();
        CancelConnectionCommand.NotifyCanExecuteChanged();
        DisconnectCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(TabAccessibleName));
        OnPropertyChanged(nameof(CanSendInput));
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
        if (IsConnected)
        {
            SetState(VncSessionUiState.Disconnected, HostConnectionError.Disconnected);
        }
        CancelAttempt();
        Interaction.CredentialCancelRequested -= CancelAttempt;
        Interaction.CancelPendingRequests();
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
            Interaction.Dispose();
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
                    "The VNC session could not be fully closed.",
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

    private void StagePendingSession(IVncSession session)
    {
        if (!_pendingSessionDisposals.Contains(session))
        {
            _pendingSessionDisposals.Add(session);
        }
    }

    private async Task<AggregateException?> DisposePendingSessionsAsync()
    {
        List<Exception>? failures = null;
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
                "The VNC session could not be closed.",
                failures);
    }

    private static string DescribeStateTitle(VncSessionUiState state) =>
        Strings.Get(state switch
        {
            VncSessionUiState.Connected => "SessionConnected",
            VncSessionUiState.Disconnected => "SessionDisconnected",
            VncSessionUiState.Failed => "SessionFailed",
            VncSessionUiState.Canceled => "SessionCanceled",
            VncSessionUiState.Closed => "SessionClosed",
            VncSessionUiState.Connecting => "SessionConnecting",
            _ => "SessionCreated"
        });

    private static string DescribeStateLabel(VncSessionUiState state) =>
        Strings.Get(state switch
        {
            VncSessionUiState.Connected => "PaneConnected",
            VncSessionUiState.Disconnected => "PaneDisconnected",
            VncSessionUiState.Failed => "PaneFailed",
            VncSessionUiState.Canceled => "PaneCanceled",
            VncSessionUiState.Closed => "PaneClosed",
            _ => "PaneConnecting"
        });

    private enum VncInputCommandKind : byte
    {
        Key,
        Pointer
    }

    private readonly record struct VncInputCommand(
        VncInputCommandKind Kind,
        VncButtons Buttons = VncButtons.None,
        bool Down = false,
        bool SyncClipboard = false,
        uint KeySym = 0,
        uint ScanCode = 0,
        ushort X = 0,
        ushort Y = 0);
}
