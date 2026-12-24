using System.Buffers;
using System.Text;
using NestDeck.Core.Connections;
using NestDeck.Core.Files;
using NestDeck.Core.Hosts;
using NestDeck.Core.Security;
using NestDeck.Mobile.Platform;
using NestDeck.Mobile.Styles;
using NestDeck.Rdp;
using NestDeck.Services.Sessions;
using NestDeck.Ssh;
using TKCode.Terminal.Core;

namespace NestDeck.Mobile.Services;

internal sealed class MobileConnectionInteraction :
    ISshConnectionInteraction,
    IRdpConnectionInteraction
{
    private readonly string? _quickPassword;
    private readonly Guid? _sshTarget;

    public MobileConnectionInteraction(string? quickPassword, Guid? sshTarget = null)
    {
        _sshTarget = sshTarget;
        var sanitized = MobileInputSanitizer.StripNulls(quickPassword);
        _quickPassword = sanitized.Length == 0 ? null : sanitized;
    }

    public ValueTask<SecretMaterial?> RequestCredentialAsync(
        SshCredentialRequest request,
        CancellationToken token)
    {
        if (!string.IsNullOrEmpty(_quickPassword) &&
            request.Host.Id == _sshTarget &&
            request.Kind == SshCredentialKind.Password)
        {
            return ValueTask.FromResult<SecretMaterial?>(
                SecretMaterial.FromString(_quickPassword));
        }

        return MobileHost.Dialogs?.RequestSshCredentialAsync(request, token)
            ?? ValueTask.FromResult<SecretMaterial?>(null);
    }

    public ValueTask<SecretMaterial?> RequestCredentialAsync(
        RdpCredentialRequest request,
        CancellationToken token)
    {
        if (!string.IsNullOrEmpty(_quickPassword) &&
            request.Kind == RdpCredentialKind.Desktop)
        {
            return ValueTask.FromResult<SecretMaterial?>(
                SecretMaterial.FromString(_quickPassword));
        }

        return MobileHost.Dialogs?.RequestRdpCredentialAsync(request, token)
            ?? ValueTask.FromResult<SecretMaterial?>(null);
    }

    public ValueTask<HostKeyDecision> ApproveAsync(
        HostKeyChallenge challenge,
        CancellationToken cancellationToken)
    {
        return MobileHost.Dialogs?.ApproveHostKeyAsync(challenge, cancellationToken)
            ?? ValueTask.FromResult(HostKeyDecision.Reject);
    }

    public static Task<RdpCertificateDecision> ApproveCertificateAsync(
        RdpCertificateRequest request,
        CancellationToken cancellationToken)
    {
        return (MobileHost.Dialogs?.ApproveRdpCertificateAsync(request, cancellationToken)
                ?? ValueTask.FromResult(RdpCertificateDecision.Reject))
            .AsTask();
    }
}

public interface IMobileSessionRuntime : IAsyncDisposable
{
    HostProfile Host { get; }

    string ProtocolLabel { get; }

    string StatusText { get; }

    string DetailText { get; }

    event Action? Changed;
}

public sealed class MobileSessionRecord
{
    public MobileSessionRecord(IMobileSessionRuntime runtime)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        Id = Guid.NewGuid();
        Runtime = runtime;
        Host = runtime.Host;
        ProtocolLabel = runtime.ProtocolLabel;
        StartedUtc = DateTimeOffset.UtcNow;
    }

    public Guid Id { get; }

    public HostProfile Host { get; }

    public string ProtocolLabel { get; }

    public IMobileSessionRuntime Runtime { get; }

    public object? Workspace { get; set; }

    public DateTimeOffset StartedUtc { get; }

    public DateTimeOffset? ClosedUtc { get; set; }
}

public sealed class MobileSessionManager
{
    public System.Collections.ObjectModel.ObservableCollection<MobileSessionRecord> Active { get; } = [];

    public System.Collections.ObjectModel.ObservableCollection<MobileSessionRecord> Recent { get; } = [];

    public MobileSessionRecord Track(IMobileSessionRuntime runtime)
    {
        var record = new MobileSessionRecord(runtime);
        Active.Insert(0, record);
        return record;
    }

    public async ValueTask CloseAsync(MobileSessionRecord record)
    {
        Active.Remove(record);
        record.ClosedUtc = DateTimeOffset.UtcNow;
        Recent.Insert(0, record);
        while (Recent.Count > 20)
        {
            Recent.RemoveAt(Recent.Count - 1);
        }

        await record.Runtime.DisposeAsync().ConfigureAwait(false);
    }
}

public sealed class MobileSshSession : IMobileSessionRuntime
{
    private readonly ISshConnectionFactory _factory;
    private readonly string? _quickPassword;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly SemaphoreSlim _sftpGate = new(1, 1);
    private readonly Lock _terminalGate = new();
    private readonly Lock _resizeGate = new();
    private ISshSessionConnection? _connection;
    private ISshTerminalChannel? _channel;
    private ISftpDirectorySession? _sftp;
    private TerminalCore? _terminal;
    private PtySize? _pendingPtySize;
    private bool _ptyResizeRunning;
    private int _columns = 80;
    private int _rows = 24;
    private CancellationTokenSource? _readCancellation;
    private Task? _readTask;
    private string _statusText = "等待连接";
    private string _detailText = string.Empty;
    private int _disposed;

    public MobileSshSession(
        HostProfile host,
        ISshConnectionFactory factory,
        string? quickPassword = null)
    {
        Host = host;
        _factory = factory;
        _quickPassword = quickPassword;
        InlineConversationId = Guid.NewGuid();
        ThemePalette.ThemeChanged += OnThemeChanged;
    }

    public HostProfile Host { get; }

    public Guid InlineConversationId { get; }

    public string ProtocolLabel => "SSH";

    public string StatusText => Volatile.Read(ref _statusText);

    public string DetailText => Volatile.Read(ref _detailText);

    public bool IsConnected => Volatile.Read(ref _disposed) == 0 &&
        _connection is { IsConnected: true } &&
        Volatile.Read(ref _channel) is not null;

    public string? WorkingDirectory
    {
        get
        {
            lock (_terminalGate)
            {
                return _terminal?.WorkingDirectoryRaw;
            }
        }
    }

    public FrameSnapshot? Snapshot { get; private set; }

    public ISftpDirectorySession? Sftp => _sftp;

    public event Action? Changed;

    public event Action<FrameSnapshot>? FrameUpdated;

    public async Task ConnectAsync(
        int columns,
        int rows,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        columns = Math.Clamp(columns, 20, 500);
        rows = Math.Clamp(rows, 4, 200);
        await Task.Run(
                () => ConnectCoreAsync(columns, rows, cancellationToken),
                cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task ConnectCoreAsync(
        int columns,
        int rows,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        lock (_terminalGate)
        {
            _columns = columns;
            _rows = rows;
        }

        SetStatus("正在连接", "SSH");
        try
        {
            var interaction = new MobileConnectionInteraction(_quickPassword, Host.Id);
            _connection = await _factory
                .ConnectAsync(Host, interaction, progress: null, cancellationToken)
                .ConfigureAwait(false);
            var size = new PtySize((uint)columns, (uint)rows);
            _channel = await _connection
                .OpenTerminalAsync(size, cancellationToken)
                .ConfigureAwait(false);
            var pendingColumns = columns;
            var pendingRows = rows;
            lock (_terminalGate)
            {
                pendingColumns = _columns;
                pendingRows = _rows;
                _terminal = TerminalCore.Create(
                    new TerminalCoreOptions(new TerminalSize(
                        pendingColumns,
                        pendingRows,
                        8,
                        16)),
                    new MobileTerminalEffects(this));
                if (_terminal.CaptureFrame(force: true) is { } initial)
                {
                    _terminal.SetDefaultColors(
                        MobileTerminalColors.Apply(initial.Palette),
                        ThemePalette.IsDark ? ColorScheme.Dark : ColorScheme.Light);
                }
            }

            if ((pendingColumns != columns || pendingRows != rows) && _channel is { } channel)
            {
                channel.Resize(new PtySize((uint)pendingColumns, (uint)pendingRows));
            }

            _readCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            SetStatus("已连接", "SSH");
            PublishFrameLocked();
            _readTask = ReadLoopAsync(_readCancellation.Token);
        }
        catch (Exception exception)
        {
            SetStatus("连接失败", exception.Message);
            await DisposeConnectionAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async ValueTask SendBytesAsync(
        ReadOnlyMemory<byte> bytes,
        CancellationToken cancellationToken = default)
    {
        if (Snapshot is { Scrollbar: var scroll } && scroll.Offset + scroll.Length < scroll.Total)
        {
            ScrollTerminal(ViewportScroll.Bottom);
        }

        await WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken)
    {
        if (bytes.IsEmpty)
        {
            return;
        }

        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!IsConnected || _channel is not { } channel)
            {
                throw new HostConnectionException(HostConnectionError.Disconnected, "SSH 终端未连接");
            }

            await channel.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public ValueTask SendTextAsync(
        string text,
        CancellationToken cancellationToken = default)
    {
        return string.IsNullOrEmpty(text)
            ? ValueTask.CompletedTask
            : SendBytesAsync(Encoding.UTF8.GetBytes(text), cancellationToken);
    }

    public void Resize(int columns, int rows)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        columns = Math.Clamp(columns, 20, 500);
        rows = Math.Clamp(rows, 4, 200);
        var resized = false;
        lock (_terminalGate)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            if (_terminal is not null && _columns == columns && _rows == rows)
            {
                return;
            }

            _columns = columns;
            _rows = rows;
            if (_terminal is { } terminal)
            {
                terminal.Resize(new TerminalSize(columns, rows, 8, 16));
                resized = true;
            }
        }

        if (resized)
        {
            PublishFrameLocked();
        }

        QueuePtyResize(columns, rows);
    }

    private void QueuePtyResize(int columns, int rows)
    {
        lock (_resizeGate)
        {
            _pendingPtySize = new PtySize((uint)columns, (uint)rows);
            if (_ptyResizeRunning)
            {
                return;
            }

            _ptyResizeRunning = true;
        }

        _ = Task.Run(DrainPtyResizesAsync);
    }

    private void DrainPtyResizesAsync()
    {
        while (true)
        {
            PtySize size;
            lock (_resizeGate)
            {
                if (Volatile.Read(ref _disposed) != 0 || _pendingPtySize is not { } pending)
                {
                    _pendingPtySize = null;
                    _ptyResizeRunning = false;
                    return;
                }

                size = pending;
                _pendingPtySize = null;
            }

            if (_channel is not { } channel)
            {
                lock (_resizeGate)
                {
                    _pendingPtySize = null;
                    _ptyResizeRunning = false;
                }

                return;
            }

            try
            {
                channel.Resize(size);
            }
            catch (Exception) when (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }
            catch (Exception exception)
            {
                if (IsConnected)
                {
                    SetStatus("窗口调整失败", exception.Message);
                }
            }
        }
    }

    public bool TryReadInputModes(out InputModes modes)
    {
        lock (_terminalGate)
        {
            if (Volatile.Read(ref _disposed) == 0 && _terminal is not null)
            {
                modes = _terminal.ReadInputModes();
                return true;
            }
        }

        modes = InputModes.Defaults;
        return false;
    }

    public void ScrollTerminal(ViewportScroll direction)
    {
        lock (_terminalGate)
        {
            if (Volatile.Read(ref _disposed) != 0 || _terminal is null)
            {
                return;
            }

            _terminal.ScrollViewport(direction);
            PublishFrameLocked();
        }
    }

    public string? GetSelectionText()
    {
        lock (_terminalGate)
        {
            return Volatile.Read(ref _disposed) == 0
                ? _terminal?.GetSelectionText()
                : null;
        }
    }

    public void SelectRange(ViewportPoint start, ViewportPoint end)
    {
        lock (_terminalGate)
        {
            if (Volatile.Read(ref _disposed) != 0 || _terminal is not { } terminal)
            {
                return;
            }

            terminal.Select(SelectionRequest.Range(start, end));
            PublishFrameLocked();
        }
    }

    public void SelectWord(ViewportPoint point)
    {
        lock (_terminalGate)
        {
            if (Volatile.Read(ref _disposed) != 0 || _terminal is not { } terminal)
            {
                return;
            }

            // Long press on blank cells still produces a visible single-cell selection.
            if (!terminal.Select(SelectionRequest.Word(point)) || !terminal.HasSelection)
            {
                terminal.Select(SelectionRequest.Range(point, point));
            }

            PublishFrameLocked();
        }
    }

    public void ClearSelection()
    {
        lock (_terminalGate)
        {
            if (Volatile.Read(ref _disposed) != 0 || _terminal is not { } terminal)
            {
                return;
            }

            terminal.ClearSelection();
            PublishFrameLocked();
        }
    }

    public PasteOutcome EncodePaste(string text, out byte[] encoded, bool confirmed = false)
    {
        encoded = [];
        if (text.Length is 0 or > 1024 * 1024 ||
            text.Any(static ch => char.IsControl(ch) && ch is not ('\r' or '\n' or '\t')))
        {
            return PasteOutcome.Empty;
        }

        lock (_terminalGate)
        {
            if (Volatile.Read(ref _disposed) != 0 || _terminal is not { } terminal)
            {
                return PasteOutcome.Empty;
            }

            var bracketed = terminal.ReadInputModes().BracketedPaste;
            if (!bracketed && text.AsSpan().ContainsAny('\r', '\n', '\t') && !confirmed)
            {
                return PasteOutcome.RequiresConfirmation;
            }

            // Only clipboard CR/LF are terminal line endings. Unicode separators remain ordinary text.
            text = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
            var buffer = new ArrayBufferWriter<byte>();
            var outcome = terminal.EncodePaste(text, allowUnsafe: confirmed, buffer);
            encoded = buffer.WrittenSpan.ToArray();
            return outcome;
        }
    }

    public async ValueTask<ISftpDirectorySession> OpenSftpAsync(
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (_sftp is { } existing)
        {
            return existing;
        }

        await _sftpGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (_sftp is { } ready)
            {
                return ready;
            }

            if (_connection is not ISshFileSessionConnection fileConnection ||
                !_connection.IsConnected)
            {
                throw new HostConnectionException(
                    HostConnectionError.Disconnected,
                    "当前 SSH 连接无法打开文件视图");
            }

            _sftp = await fileConnection
                .OpenSftpAsync(cancellationToken)
                .ConfigureAwait(false);
            return _sftp;
        }
        finally
        {
            _sftpGate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        ThemePalette.ThemeChanged -= OnThemeChanged;
        await DisposeConnectionAsync().ConfigureAwait(false);
        lock (_terminalGate)
        {
            _terminal?.Dispose();
            _terminal = null;
            Snapshot = null;
        }

        Changed?.Invoke();
    }

    private async Task ReadLoopAsync(CancellationToken cancellationToken)
    {
        var buffer = new byte[32 * 1024];
        try
        {
            while (!cancellationToken.IsCancellationRequested && _channel is { } channel)
            {
                var count = await channel
                    .ReadAsync(buffer, cancellationToken)
                    .ConfigureAwait(false);
                if (count == 0)
                {
                    Interlocked.Exchange(ref _channel, null);
                    SetStatus("已断开", "连接已关闭");
                    break;
                }

                FrameSnapshot? frame = null;
                lock (_terminalGate)
                {
                    if (Volatile.Read(ref _disposed) != 0 || _terminal is null)
                    {
                        return;
                    }

                    _terminal.Write(buffer.AsSpan(0, count));
                    frame = _terminal.CaptureFrame(force: true);
                    if (frame is not null)
                    {
                        frame = PresentLocked(_terminal, frame);
                        Snapshot = frame;
                    }
                }

                if (frame is { } updated)
                {
                    FrameUpdated?.Invoke(updated);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            if (Volatile.Read(ref _disposed) == 0)
            {
                Interlocked.Exchange(ref _channel, null);
                SetStatus("已断开", exception.Message);
            }
        }
    }

    private async Task SendReplyAsync(byte[] reply)
    {
        try
        {
            await WriteAsync(reply, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            if (Volatile.Read(ref _disposed) == 0)
            {
                SetStatus("终端应答失败", exception.Message);
            }
        }
    }

    private void PublishFrameLocked()
    {
        lock (_terminalGate)
        {
            if (_terminal is not { } terminal || terminal.CaptureFrame(force: true) is not { } frame)
            {
                return;
            }

            frame = PresentLocked(terminal, frame);
            Snapshot = frame;
            FrameUpdated?.Invoke(frame);
        }
    }

    private void OnThemeChanged(object? sender, EventArgs e)
    {
        lock (_terminalGate)
        {
            if (Volatile.Read(ref _disposed) != 0 || _terminal is not { } terminal)
            {
                return;
            }

            if (terminal.CaptureFrame(force: true) is not { } frame)
            {
                return;
            }

            terminal.SetDefaultColors(
                MobileTerminalColors.Apply(frame.Palette),
                ThemePalette.IsDark ? ColorScheme.Dark : ColorScheme.Light);
            PublishFrameLocked();
        }
    }

    private static FrameSnapshot PresentLocked(TerminalCore terminal, FrameSnapshot frame)
    {
        var modes = terminal.ReadInputModes();
        return modes.AlternateScreen || modes.MouseTracking != MouseTracking.None || frame.Cursor.PasswordInput
            ? frame
            : MobileTerminalColors.Highlight(frame);
    }

    private async ValueTask DisposeConnectionAsync()
    {
        using var cancellation = Interlocked.Exchange(ref _readCancellation, null);
        cancellation?.Cancel();
        if (_readTask is { } readTask)
        {
            await readTask.ConfigureAwait(false);
        }

        var fileSession = Interlocked.Exchange(ref _sftp, null);
        if (fileSession is not null)
        {
            try
            {
                await fileSession.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
        }

        var connection = Interlocked.Exchange(ref _connection, null);
        Interlocked.Exchange(ref _channel, null);
        if (connection is not null)
        {
            try
            {
                await connection.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
        }
    }

    private void SetStatus(string status, string detail)
    {
        Volatile.Write(ref _statusText, status);
        Volatile.Write(ref _detailText, detail);
        Changed?.Invoke();
    }

    private sealed class MobileTerminalEffects(MobileSshSession session) : ITerminalEffects
    {
        public void WriteToPty(ReadOnlySpan<byte> reply) => _ = session.SendReplyAsync(reply.ToArray());

        public void Bell()
        {
        }

        public void TitleChanged(string title)
        {
        }

        public void WorkingDirectoryChanged(string raw)
        {
        }

        public ClipboardWriteResult ClipboardWrite(
            ClipboardTarget target,
            string mime,
            ReadOnlySpan<byte> data) => ClipboardWriteResult.Denied;

        public ClipboardReadDecision ClipboardRead(in PendingClipboardRead request) =>
            ClipboardReadDecision.Denied;

        public void Notification(string title, string body)
        {
        }

        public void Progress(ProgressState state, int? percent)
        {
        }

        public void SemanticPrompt(in SemanticPromptEvent e)
        {
        }

        public void RenderHold(bool hold)
        {
        }

        public void ResizeWindowRequested(int columns, int rows) =>
            session.Resize(columns, rows);

        public void FullReset()
        {
        }

        public void UnknownOsc(ReadOnlySpan<byte> payload, bool truncated)
        {
        }
    }
}
