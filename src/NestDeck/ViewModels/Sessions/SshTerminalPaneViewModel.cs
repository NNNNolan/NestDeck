using System.Buffers;
using System.Text;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NestDeck.Core.Connections;
using NestDeck.Services.Sessions;
using NestDeck.Ssh.OhMyPosh;
using NestDeck.Resources;
using NestDeck.Styles;
using TKCode.Terminal.Avalonia;
using TKCode.Terminal.Core;

namespace NestDeck.ViewModels.Sessions;

public sealed partial class SshTerminalPaneViewModel : LocalizedObservableObject, IAsyncDisposable
{
    private const int ReadBufferSize = 32 * 1024;
    private readonly SshSessionTabViewModel _session;
    private readonly TerminalCore _terminal;
    private readonly TerminalFrameScheduler _frames;
    private readonly InputEncoder _input = new();
    private readonly SshPromptPresentation _prompts = new();
    private FrameSnapshot? _shellFrame;
    private FrameSnapshot? _lastMainFrame;
    private TaskCompletionSource? _parserReady;
    private string? _selectedShellText;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private SshPaneHandle? _handle;
    private Guid? _runtimePaneId;
    private CancellationTokenSource? _readCancellation;
    private Task? _readTask;
    private readonly object _writeDrainLock = new();
    private TaskCompletionSource? _writeDrain;
    private int _pendingWrites;
    private int _readVersion;
    private PtySize _ptySize = new();
    private int _disposed;

    public SshTerminalPaneViewModel(SshSessionTabViewModel session)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _frames = new TerminalFrameScheduler(PublishFrame);
        _terminal = TerminalCore.Create(
            new TerminalCoreOptions(ToTerminalSize(_ptySize)),
            new PaneEffects(this));
        _prompts.Theme = _session.LoadPromptTheme();
        ApplyTheme();
        ActivateCommand = new RelayCommand(Activate);
        CloseCommand = new AsyncRelayCommand(CloseAsync, CanClose);
    }

    [ObservableProperty]
    private FrameSnapshot? _snapshot;

    [ObservableProperty]
    private bool _isHeaderVisible;

    [ObservableProperty]
    private bool _isActive;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CloseCommand))]
    private bool _isClosing;

    [ObservableProperty]
    private string _stateLabel = Strings.Get("SessionCreated");

    public string Name => _session.Host.Name;

    public string Endpoint => $"{_session.Host.Username}@{_session.Host.Address}";

    public string HeaderLocation => GetShellWorkingDirectory() ?? Endpoint;

    public string PaneLabel => Strings.Format("TerminalPaneNumber", _session.RootLayout.Panes.TakeWhile(pane => pane != this).Count() + 1);

    public string AccessibleName => Strings.Format("TerminalPaneAccessible", Name, Endpoint);

    public string CloseAccessibleName => Strings.Format("CloseTerminal", Name);

    public bool IsConnected => _handle is not null && _session.IsConnected;

    internal bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public Guid PaneId { get; } = Guid.NewGuid();

    public SshSessionTabViewModel Session => _session;

    public PtySize PtySize => _ptySize;

    public Guid? RuntimePaneId => _runtimePaneId;

    public long? CurrentHandleGeneration => _handle?.Generation;

    public IRelayCommand ActivateCommand { get; }

    public IAsyncRelayCommand CloseCommand { get; }

    internal event EventHandler? AiActionTargetChanged;

    public async Task AttachAsync(SshPaneHandle handle)
    {
        EnsureUiThread();
        ArgumentNullException.ThrowIfNull(handle);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (_runtimePaneId is { } paneId && paneId != handle.Id)
        {
            throw new InvalidOperationException("The SSH pane identity changed unexpectedly.");
        }

        StopReads();
        _handle = null;
        ResetCompletion();
        await WaitForPendingWritesAsync().ConfigureAwait(true);

        _runtimePaneId = handle.Id;
        _handle = handle;
        var version = Interlocked.Increment(ref _readVersion);
        var cancellation = new CancellationTokenSource();
        _readCancellation = cancellation;
        ObserveState();
        try
        {
            handle.Resize(_ptySize);
        }
        catch (Exception exception)
        {
            _session.ReportPaneFailure(this, exception);
        }

        _readTask = Task.Run(() => ReadLoopAsync(handle, version, cancellation.Token));
    }

    public async Task DetachAsync()
    {
        EnsureUiThread();
        StopReads();
        _handle = null;
        ResetCompletion();
        await WaitForPendingWritesAsync().ConfigureAwait(true);
        ObserveState();
    }

    public void Resize(TerminalSize size)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        var columns = (uint)Math.Clamp(size.Columns, 1, 1000);
        var rows = (uint)Math.Clamp(size.Rows, 1, 1000);
        var pixelsWidth = (uint)Math.Max(0, size.CellWidth * size.Columns);
        var pixelsHeight = (uint)Math.Max(0, size.CellHeight * size.Rows);
        var next = new PtySize(columns, rows, pixelsWidth, pixelsHeight);
        if (next == _ptySize)
        {
            return;
        }

        _ptySize = next;
        if (_shellFrame is { } previous && !_terminal.ReadInputModes().AlternateScreen)
        {
            _lastMainFrame = CaptureLiveFrame(previous);
        }
        _terminal.Resize(size);
        PublishFrame(force: true);
        if (_handle is null)
        {
            return;
        }

        try
        {
            _handle.Resize(_ptySize);
        }
        catch (Exception exception)
        {
            _session.ReportPaneFailure(this, exception);
        }
    }

    public byte[] EncodeKey(in KeyInput key)
    {
        Span<byte> destination = stackalloc byte[128];
        _input.Apply(_terminal.ReadInputModes());
        var length = _input.EncodeKey(in key, destination);
        return length == 0 ? Array.Empty<byte>() : destination[..length].ToArray();
    }

    internal (long? Command, ulong Row, ulong Content, int Column, bool Alternate, string Directory)? GetPasteContext()
    {
        if (_shellFrame is not { RenderHeld: false } frame || IsViewingHistory || !_terminal.IsParserGround ||
            (uint)frame.Cursor.Row >= (uint)frame.Rows.Length)
        {
            return null;
        }

        var row = frame.Rows[frame.Cursor.Row];
        return (GetInlineTaskCommandRecordId(), row.RowId, row.ContentHash, frame.Cursor.Column,
            IsAlternateScreenActive, _terminal.WorkingDirectoryRaw);
    }

    internal PasteOutcome EncodePaste(string text, out byte[] encoded, bool confirmed = false)
    {
        encoded = [];
        if (text.Length is 0 or > 1024 * 1024 ||
            text.Any(static ch => char.IsControl(ch) && ch is not ('\r' or '\n' or '\t')))
        {
            return PasteOutcome.Empty;
        }

        var bracketed = _terminal.ReadInputModes().BracketedPaste;
        if (!bracketed && text.AsSpan().ContainsAny('\r', '\n', '\t') && !confirmed)
        {
            return PasteOutcome.RequiresConfirmation;
        }

        // Only clipboard CR/LF are terminal line endings. Unicode separators remain ordinary text.
        text = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var buffer = new ArrayBufferWriter<byte>();
        var outcome = _terminal.EncodePaste(text, allowUnsafe: confirmed, buffer);
        encoded = buffer.WrittenSpan.ToArray();
        return outcome;
    }

    internal bool IsMouseTracking => _terminal.ReadInputModes().MouseTracking != MouseTracking.None;

    internal string? GetSelectedText()
    {
        var current = _terminal.GetSelectionText();
        if (current is null)
        {
            return null;
        }
        if (_prompts.SelectedText is not null && current != _selectedShellText)
        {
            RefreshPromptSelection(current);
        }
        return _prompts.SelectedText ?? current;
    }

    internal long SelectionRevision { get; private set; }

    internal void SelectWord(ViewportPoint point)
    {
        if (Snapshot is not { } frame || (uint)point.Row >= frame.Rows.Length)
        {
            return;
        }

        var row = frame.Rows[point.Row];
        bool IsWordCell(int column) =>
            (uint)column < row.Cells.Length &&
            (TCell.Width(row.Cells[column]) == CellWidth.SpacerTail ||
             !string.IsNullOrWhiteSpace(row.TextAt(column)));

        if (!IsWordCell(point.Column))
        {
            ClearSelection();
            return;
        }

        var left = point.Column;
        var right = point.Column;
        while (IsWordCell(left - 1))
        {
            left--;
        }
        while (IsWordCell(right + 1))
        {
            right++;
        }

        SelectText(new(left, point.Row), new(right, point.Row));
    }

    internal void SelectText(ViewportPoint start, ViewportPoint end)
    {
        SelectionRevision++;
        if (Snapshot is { } frame)
        {
            _prompts.RememberSelection(frame, start, end);
            _terminal.Select(SelectionRequest.Range(_prompts.ShellPoint(frame, start), _prompts.ShellPoint(frame, end)));
            _selectedShellText = _prompts.SelectedText is null ? null : _terminal.GetSelectionText();
        }
        PublishFrame(force: true);
    }

    internal void ClearSelection()
    {
        SelectionRevision++;
        _prompts.ClearSelection();
        _selectedShellText = null;
        _terminal.ClearSelection();
        PublishFrame(force: true);
    }

    public byte[] EncodeMouse(
        in MouseInput mouse,
        in MouseGeometry geometry,
        bool anyButtonPressed)
    {
        Span<byte> destination = stackalloc byte[128];
        _input.Apply(_terminal.ReadInputModes());
        var length = _input.EncodeMouse(
            in mouse,
            in geometry,
            anyButtonPressed,
            destination);
        return length == 0 ? Array.Empty<byte>() : destination[..length].ToArray();
    }

    public byte[] EncodeFocus(bool focused)
    {
        if (!_terminal.ReadInputModes().FocusEvents)
        {
            return [];
        }

        Span<byte> destination = stackalloc byte[32];
        var length = InputEncoder.EncodeFocus(focused, destination);
        return length == 0 ? Array.Empty<byte>() : destination[..length].ToArray();
    }

    public async Task WriteAsync(
        ReadOnlyMemory<byte> data,
        CancellationToken cancellationToken,
        long? inputEpoch = null)
    {
        if (data.IsEmpty || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        var handle = _handle;
        var cancellation = _readCancellation;
        if (handle is null || cancellation is null)
        {
            return;
        }

        Interlocked.Increment(ref _pendingWrites);
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                cancellation.Token);
            await _writeGate.WaitAsync(linked.Token).ConfigureAwait(false);
            try
            {
                if (Volatile.Read(ref _disposed) != 0 ||
                    !ReferenceEquals(handle, _handle) ||
                    !ReferenceEquals(cancellation, _readCancellation))
                {
                    return;
                }

                if (inputEpoch is { } epoch && !_session.IsInputAllowed(epoch))
                {
                    return;
                }

                await handle.WriteAsync(data, linked.Token).ConfigureAwait(false);
            }
            finally
            {
                _writeGate.Release();
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (Exception exception)
        {
            _session.ReportPaneFailure(this, exception);
        }
        finally
        {
            EndWrite();
        }
    }

    public void ApplyTheme()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        var frame = _terminal.CaptureFrame(force: true);
        if (frame is null)
        {
            return;
        }

        _terminal.SetDefaultColors(
            SshTerminalColors.Apply(frame.Palette),
            Palette.IsDark ? ColorScheme.Dark : ColorScheme.Light);
        PublishFrame(force: true);
    }

    internal void RefreshSessionState()
    {
        OnPropertyChanged(nameof(PaneLabel));
        StateLabel = _session.PaneStateLabel;
        OnPropertyChanged(nameof(IsConnected));
        CloseCommand.NotifyCanExecuteChanged();
    }

    internal void SetPromptTheme(OhMyPoshTheme? theme)
    {
        _prompts.ClearSelection();
        _prompts.Theme = theme;
        PublishFrame(force: true);
        RefreshPromptSelection(_terminal.GetSelectionText());
    }

    private void RefreshPromptSelection(string? shellText)
    {
        _prompts.ClearSelection();
        _selectedShellText = null;
        if (shellText is not null && Snapshot is { Selection: [var first, ..] } frame)
        {
            var last = frame.Selection[^1];
            _prompts.RememberSelection(frame, new(first.StartColumn, first.Row), new(last.EndColumn, last.Row));
            if (_prompts.SelectedText is not null)
            {
                _selectedShellText = shellText;
            }
        }
    }

    protected override void RefreshLocalizedProperties()
    {
        base.RefreshLocalizedProperties();
        RefreshSessionState();
    }

    public async ValueTask DisposeAsync()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            await RunOnUiThreadAsync(DisposeOnUiThreadAsync).ConfigureAwait(false);
            return;
        }

        await DisposeOnUiThreadAsync().ConfigureAwait(true);
    }

    private async Task DisposeOnUiThreadAsync()
    {
        EnsureUiThread();
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        OnPropertyChanged(nameof(IsDisposed));
        StopReads();
        ClearPathCompletionCache();
        _handle = null;
        await WaitForPendingWritesAsync().ConfigureAwait(true);
        _input.Dispose();
        _terminal.Dispose();
        _writeGate.Dispose();
    }

    internal Task WaitForParserReadyAsync(CancellationToken cancellationToken)
    {
        if (_terminal.IsParserGround)
        {
            return Task.CompletedTask;
        }

        _parserReady ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
        return _parserReady.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
    }

    private void WriteOutput(ReadOnlySpan<byte> data)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        var previousRevision = CompletionRevision;
        var capturedBoundary = WriteShellOutput(data);

        // A packet containing only OSC 133 B changes input readiness without changing a cell.
        var promptChanged = previousRevision != CompletionRevision;
        if (_terminal.ReadInputModes().AlternateScreen)
        {
            InvalidateCompletionDraft();
        }

        if (_completionStart is not null && !promptChanged && !capturedBoundary)
        {
            PublishFrame(force: false);
        }
        else
        {
            _frames.Request(force: promptChanged || capturedBoundary);
        }

        // A split control sequence can finish without changing any cells or publishing a frame.
        if (_parserReady is { } ready && _terminal.IsParserGround)
        {
            _parserReady = null;
            ready.TrySetResult();
        }
    }

    private async Task ReadLoopAsync(
        SshPaneHandle handle,
        int version,
        CancellationToken cancellationToken)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(ReadBufferSize);
        var read = 0;
        Action consume = () =>
        {
            if (version == Volatile.Read(ref _readVersion) && ReferenceEquals(handle, _handle))
            {
                WriteOutput(buffer.AsSpan(0, read));
            }
        };
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                read = await handle
                    .ReadAsync(buffer.AsMemory(0, ReadBufferSize), cancellationToken)
                    .ConfigureAwait(false);
                if (read == 0)
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (version == Volatile.Read(ref _readVersion) &&
                            ReferenceEquals(handle, _handle))
                        {
                            _frames.Flush();
                            _session.PaneExited(this, handle.Generation);
                        }
                    }, DispatcherPriority.Background);
                    return;
                }

                // Wait for the UI to consume this slice before reusing the pooled buffer.
                await Dispatcher.UIThread.InvokeAsync(consume, DispatcherPriority.Background);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (Exception exception)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (version == Volatile.Read(ref _readVersion) &&
                    ReferenceEquals(handle, _handle))
                {
                    _session.ReportPaneFailure(this, exception);
                }
            }, DispatcherPriority.Background);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    private void Activate()
    {
        _session.ActivatePane(this);
    }

    private async Task CloseAsync()
    {
        if (!CanClose())
        {
            return;
        }

        IsClosing = true;
        try
        {
            await _session.ClosePaneAsync(this);
        }
        finally
        {
            IsClosing = false;
        }
    }

    private bool CanClose() =>
        !IsClosing &&
        !_session.IsBusy &&
        Volatile.Read(ref _disposed) == 0;

    private void StopReads()
    {
        _frames.Reset();
        _parserReady?.TrySetCanceled();
        _parserReady = null;
        var cancellation = _readCancellation;
        _readCancellation = null;
        Interlocked.Increment(ref _readVersion);
        if (cancellation is not null)
        {
            try
            {
                cancellation.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        var readTask = _readTask;
        _readTask = null;
        if (readTask is not null)
        {
            ObserveReadTask(readTask, cancellation);
        }
        else
        {
            cancellation?.Dispose();
        }
    }

    private static void ObserveReadTask(Task readTask, CancellationTokenSource? cancellation)
    {
        _ = ObserveReadTaskAsync(readTask, cancellation);
    }

    private static async Task ObserveReadTaskAsync(
        Task readTask,
        CancellationTokenSource? cancellation)
    {
        try
        {
            await readTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        finally
        {
            cancellation?.Dispose();
        }
    }

    private Task WaitForPendingWritesAsync()
    {
        lock (_writeDrainLock)
        {
            if (Volatile.Read(ref _pendingWrites) == 0)
            {
                return Task.CompletedTask;
            }

            return (_writeDrain ??= new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        }
    }

    private void EndWrite()
    {
        TaskCompletionSource? drain = null;
        lock (_writeDrainLock)
        {
            if (Interlocked.Decrement(ref _pendingWrites) == 0)
            {
                drain = _writeDrain;
                _writeDrain = null;
            }
        }

        drain?.TrySetResult();
    }

    private void EnsureUiThread()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            throw new InvalidOperationException(
                "SSH terminal panes must be changed on the UI thread.");
        }
    }

    private void PublishFrame(bool force)
    {
        if (_terminal.CaptureFrame(force) is not { } frame)
        {
            return;
        }

        var modes = _terminal.ReadInputModes();
        if (!modes.AlternateScreen)
        {
            if (_lastMainFrame is { } before && (before.Columns != frame.Columns || before.Rows.Length != frame.Rows.Length))
            {
                var live = CaptureLiveFrame(frame);
                ReflowPromptAnchors(before, live);
                _lastMainFrame = live;
            }
            else if (frame.Scrollbar.Offset + frame.Scrollbar.Length == frame.Scrollbar.Total)
            {
                _lastMainFrame = frame;
            }
        }
        _shellFrame = frame;
        var presented = _prompts.Present(frame, modes);
        Snapshot = modes.AlternateScreen || modes.MouseTracking != MouseTracking.None || frame.Cursor.PasswordInput
            ? presented : SshTerminalColors.Highlight(presented);
    }

    private void ObserveState() => RefreshSessionState();

    private void QueueReply(ReadOnlySpan<byte> reply)
    {
        if (_localRenditionReply is { } capture)
        {
            capture.Write(reply);
            return;
        }

        var copy = reply.ToArray();
        _ = WriteAsync(copy, CancellationToken.None);
    }

    private static TerminalSize ToTerminalSize(PtySize size) =>
        new((int)size.Columns, (int)size.Rows, 8, 16);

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

    private sealed class PaneEffects(SshTerminalPaneViewModel owner) : ITerminalEffects
    {
        public void WriteToPty(ReadOnlySpan<byte> reply) => owner.QueueReply(reply);

        public void Bell()
        {
        }

        public void TitleChanged(string title)
        {
        }

        public void WorkingDirectoryChanged(string raw)
        {
            owner.ObserveWorkingDirectory();
            owner.AiActionTargetChanged?.Invoke(owner, EventArgs.Empty);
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
            owner.ObservePrompt(in e);
        }

        public void RenderHold(bool hold)
        {
        }

        public void ResizeWindowRequested(int columns, int rows)
        {
        }

        public void FullReset()
        {
            owner.ResetCompletion();
        }

        public void UnknownOsc(ReadOnlySpan<byte> payload, bool truncated)
        {
        }
    }
}
