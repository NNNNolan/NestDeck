using System.Buffers;
using System.Text;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using NestDeck.Core.Connections;
using NestDeck.Styles;
using TKCode.Terminal.Avalonia;
using TKCode.Terminal.Core;

namespace NestDeck.ViewModels.Sessions;

public sealed partial class TerminalPaneViewModel : LocalizedObservableObject, IAsyncDisposable
{
    private const int ReadBufferSize = 32 * 1024;

    private readonly TerminalCore _terminal;
    private readonly TerminalFrameScheduler _frames;
    private readonly InputEncoder _input = new();
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly object _writeDrainLock = new();
    private TaskCompletionSource? _writeDrain;
    private ITerminalSession? _session;
    private CancellationTokenSource? _readCancellation;
    private Task? _readTask;
    private TerminalSize _terminalSize = new(80, 24, 8, 16);
    private int _pendingWrites;
    private int _readVersion;
    private int _disposed;

    public TerminalPaneViewModel()
    {
        _frames = new TerminalFrameScheduler(PublishFrame);
        _terminal = TerminalCore.Create(
            new TerminalCoreOptions(_terminalSize),
            new PaneEffects(this));
        ApplyTheme();
    }

    [ObservableProperty]
    private FrameSnapshot? _snapshot;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSendInput))]
    private bool _isSelected = true;

    public event Action<TerminalPaneViewModel, Exception?>? Closed;

    public bool IsConnected =>
        Volatile.Read(ref _disposed) == 0 &&
        _session?.IsConnected == true;

    public bool CanSendInput => IsSelected && IsConnected;

    public bool IsMouseTracking =>
        _terminal.ReadInputModes().MouseTracking != MouseTracking.None;

    public bool IsAlternateScreenActive =>
        _terminal.ReadInputModes().AlternateScreen;

    public bool IsViewingHistory =>
        Snapshot is { Scrollbar: var bar } &&
        bar.Offset + bar.Length < bar.Total;

    public async Task AttachAsync(ITerminalSession session)
    {
        EnsureUiThread();
        ArgumentNullException.ThrowIfNull(session);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        ResetCommandCompletion();
        StopReads();
        _session = null;
        await WaitForPendingWritesAsync().ConfigureAwait(true);

        _session = session;
        var version = Interlocked.Increment(ref _readVersion);
        var cancellation = new CancellationTokenSource();
        _readCancellation = cancellation;
        OnPropertyChanged(nameof(IsConnected));
        OnPropertyChanged(nameof(CanSendInput));

        try
        {
            await session.ResizeAsync(
                ToPtySize(_terminalSize),
                cancellation.Token).ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            ReportFailure(session, exception);
        }

        _readTask = Task.Run(() => ReadLoopAsync(session, version, cancellation.Token));
    }

    public async Task DetachAsync()
    {
        EnsureUiThread();
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        StopReads();
        _session = null;
        ResetCommandCompletion();
        OnPropertyChanged(nameof(IsConnected));
        OnPropertyChanged(nameof(CanSendInput));
        await WaitForPendingWritesAsync().ConfigureAwait(true);
    }

    public void Resize(TerminalSize size)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        var columns = Math.Clamp(size.Columns, 1, 1000);
        var rows = Math.Clamp(size.Rows, 1, 1000);
        var next = new TerminalSize(
            columns,
            rows,
            Math.Max(0, size.CellWidth),
            Math.Max(0, size.CellHeight));
        if (_terminalSize == next)
        {
            return;
        }

        _terminalSize = next;
        _terminal.Resize(next);
        PublishFrame(force: true);

        var session = _session;
        var cancellation = _readCancellation;
        if (session is not null && cancellation is not null)
        {
            _ = ResizeRemoteAsync(session, cancellation.Token);
        }
    }

    public byte[] EncodeKey(in KeyInput key)
    {
        Span<byte> destination = stackalloc byte[128];
        _input.Apply(_terminal.ReadInputModes());
        var length = _input.EncodeKey(in key, destination);
        return length == 0 ? [] : destination[..length].ToArray();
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
        return length == 0 ? [] : destination[..length].ToArray();
    }

    public byte[] EncodeFocus(bool focused)
    {
        if (!_terminal.ReadInputModes().FocusEvents)
        {
            return [];
        }

        Span<byte> destination = stackalloc byte[32];
        var length = InputEncoder.EncodeFocus(focused, destination);
        return length == 0 ? [] : destination[..length].ToArray();
    }

    public PasteOutcome EncodePaste(
        string text,
        out byte[] encoded,
        bool confirmed = false)
    {
        encoded = [];
        if (text.Length is 0 or > 1024 * 1024 ||
            text.Any(static ch => char.IsControl(ch) && ch is not ('\r' or '\n' or '\t')))
        {
            return PasteOutcome.Empty;
        }

        var bracketed = _terminal.ReadInputModes().BracketedPaste;
        if (!bracketed &&
            text.AsSpan().ContainsAny('\r', '\n', '\t') &&
            !confirmed)
        {
            return PasteOutcome.RequiresConfirmation;
        }

        text = text
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n');
        var buffer = new ArrayBufferWriter<byte>();
        var outcome = _terminal.EncodePaste(text, allowUnsafe: confirmed, buffer);
        encoded = buffer.WrittenSpan.ToArray();
        return outcome;
    }

    public void WriteText(string text)
    {
        if (text.Length == 0 || !CanSendInput)
        {
            return;
        }

        var bytes = Encoding.UTF8.GetBytes(text);
        _ = WriteAsync(bytes, CancellationToken.None);
    }

    public async Task WriteAsync(
        ReadOnlyMemory<byte> data,
        CancellationToken cancellationToken)
    {
        if (data.IsEmpty || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        var session = _session;
        var cancellation = _readCancellation;
        if (session is null || cancellation is null)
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
                    !ReferenceEquals(session, _session) ||
                    !ReferenceEquals(cancellation, _readCancellation))
                {
                    return;
                }

                await session.WriteAsync(data, linked.Token).ConfigureAwait(false);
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
            ReportFailure(session, exception);
        }
        finally
        {
            EndWrite();
        }
    }

    internal string? GetSelectedText() => _terminal.GetSelectionText();

    internal void SelectText(ViewportPoint start, ViewportPoint end)
    {
        _terminal.Select(SelectionRequest.Range(start, end));
        PublishFrame(force: true);
    }

    internal void ClearSelection()
    {
        _terminal.ClearSelection();
        PublishFrame(force: true);
    }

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

    internal void ScrollViewport(ViewportScroll scroll)
    {
        _terminal.ScrollViewport(scroll);
        PublishFrame(force: true);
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

        StopReads();
        _session = null;
        await WaitForPendingWritesAsync().ConfigureAwait(true);
        _input.Dispose();
        _terminal.Dispose();
        _writeGate.Dispose();
    }

    private async Task ResizeRemoteAsync(
        ITerminalSession session,
        CancellationToken cancellationToken)
    {
        try
        {
            await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (!ReferenceEquals(session, _session))
                {
                    return;
                }

                await session.ResizeAsync(
                    ToPtySize(_terminalSize),
                    cancellationToken).ConfigureAwait(false);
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
            ReportFailure(session, exception);
        }
    }

    private async Task ReadLoopAsync(
        ITerminalSession session,
        int version,
        CancellationToken cancellationToken)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(ReadBufferSize);
        var read = 0;
        Action consume = () =>
        {
            if (version == Volatile.Read(ref _readVersion) && ReferenceEquals(session, _session))
            {
                WriteOutput(buffer.AsSpan(0, read));
            }
        };
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                read = await session
                    .ReadAsync(buffer.AsMemory(0, ReadBufferSize), cancellationToken)
                    .ConfigureAwait(false);
                if (read == 0)
                {
                    PostClosed(session, version, null);
                    return;
                }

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
            PostClosed(session, version, exception);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    private void PostClosed(
        ITerminalSession session,
        int version,
        Exception? exception)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (version == Volatile.Read(ref _readVersion) &&
                ReferenceEquals(session, _session) &&
                Volatile.Read(ref _disposed) == 0)
            {
                _frames.Flush();
                OnPropertyChanged(nameof(IsConnected));
                OnPropertyChanged(nameof(CanSendInput));
                Closed?.Invoke(this, exception);
            }
        }, DispatcherPriority.Background);
    }

    private void WriteOutput(ReadOnlySpan<byte> data)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        var previousRevision = CompletionRevision;
        if (CommandCompletionEnabled)
        {
            WriteCommandCompletionOutput(data);
            _frames.Request(force: CompletionRevision != previousRevision);
        }
        else
        {
            _terminal.Write(data);
            _frames.Request();
        }
    }

    private void PublishFrame(bool force)
    {
        if (_terminal.CaptureFrame(force) is not { } frame)
        {
            return;
        }

        var modes = _terminal.ReadInputModes();
        Snapshot = modes.AlternateScreen || modes.MouseTracking != MouseTracking.None
            ? frame
            : SshTerminalColors.Highlight(frame);
    }

    private void QueueReply(ReadOnlySpan<byte> reply)
    {
        var copy = reply.ToArray();
        _ = WriteAsync(copy, CancellationToken.None);
    }

    private void ReportFailure(ITerminalSession session, Exception exception)
    {
        if (!ReferenceEquals(session, _session))
        {
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(session, _session) &&
                Volatile.Read(ref _disposed) == 0)
            {
                OnPropertyChanged(nameof(IsConnected));
                OnPropertyChanged(nameof(CanSendInput));
                Closed?.Invoke(this, exception);
            }
        }, DispatcherPriority.Background);
    }

    private void StopReads()
    {
        _frames.Reset();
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
            _ = ObserveReadTaskAsync(readTask, cancellation);
        }
        else
        {
            cancellation?.Dispose();
        }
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

    private static void EnsureUiThread()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            throw new InvalidOperationException(
                "Terminal panes must be changed on the UI thread.");
        }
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

    private static PtySize ToPtySize(TerminalSize size) =>
        new(
            (uint)size.Columns,
            (uint)size.Rows,
            (uint)Math.Max(0, size.Columns * size.CellWidth),
            (uint)Math.Max(0, size.Rows * size.CellHeight));

    private sealed class PaneEffects(TerminalPaneViewModel owner) : ITerminalEffects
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
            owner.ObserveCommandWorkingDirectory();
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
            owner.ObserveCommandPrompt(in e);
        }

        public void RenderHold(bool hold)
        {
        }

        public void ResizeWindowRequested(int columns, int rows)
        {
        }

        public void FullReset()
        {
            owner.ResetCommandCompletion();
        }

        public void UnknownOsc(ReadOnlySpan<byte> payload, bool truncated)
        {
        }
    }
}
