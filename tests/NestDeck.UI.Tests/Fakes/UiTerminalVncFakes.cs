using System.Collections.Concurrent;
using NestDeck.Core.Connections;
using NestDeck.Core.Hosts;
using NestDeck.Services.Sessions;
using NestDeck.Protocols.Vnc;

namespace NestDeck.UI.Tests;

internal sealed class UiTerminalConnectionFactory : ITerminalConnectionFactory
{
    private readonly Queue<ITerminalSession> _sessions;

    public UiTerminalConnectionFactory(params ITerminalSession[] sessions)
    {
        _sessions = new Queue<ITerminalSession>(sessions);
    }

    public int ConnectCount { get; private set; }

    public HostProfile? LastHost { get; private set; }

    public ValueTask<ITerminalSession> ConnectAsync(
        HostProfile host,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ConnectCount++;
        LastHost = host;
        if (!_sessions.TryDequeue(out var session))
        {
            throw new InvalidOperationException(
                "No terminal connection was configured for the test.");
        }

        return ValueTask.FromResult(session);
    }
}

internal class FakeTerminalSession : ITerminalSession
{
    private readonly TaskCompletionSource<int> _readResult =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _disposeCount;
    private int _disposeFailuresRemaining;
    private bool _isConnected = true;

    public bool IsConnected
    {
        get => _isConnected;
        set => _isConnected = value;
    }

    public int DisposeCount => Volatile.Read(ref _disposeCount);

    public int DisposeFailuresRemaining
    {
        get => Volatile.Read(ref _disposeFailuresRemaining);
        set => Volatile.Write(ref _disposeFailuresRemaining, value);
    }

    public List<byte[]> Writes { get; } = [];

    public List<(int Columns, int Rows)> ResizeRequests { get; } = [];

    public async ValueTask<int> ReadAsync(
        Memory<byte> buffer,
        CancellationToken cancellationToken = default) =>
        await _readResult.Task.WaitAsync(cancellationToken).ConfigureAwait(false);

    public ValueTask WriteAsync(
        ReadOnlyMemory<byte> data,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Writes.Add(data.ToArray());
        return ValueTask.CompletedTask;
    }

    public ValueTask ResizeAsync(
        int columns,
        int rows,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ResizeRequests.Add((columns, rows));
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        Interlocked.Increment(ref _disposeCount);
        _isConnected = false;
        var failures = Volatile.Read(ref _disposeFailuresRemaining);
        if (failures > 0 &&
            Interlocked.CompareExchange(
                ref _disposeFailuresRemaining,
                failures - 1,
                failures) == failures)
        {
            return ValueTask.FromException(
                new IOException("Terminal close failed."));
        }

        return ValueTask.CompletedTask;
    }

    public void CloseFromRemote()
    {
        _isConnected = false;
        _readResult.TrySetResult(0);
    }
}

internal sealed class FakeSerialTerminalSession : FakeTerminalSession, ISerialTerminalSession
{
    public string PortName { get; set; } = "COM3";

    public bool CanControlRts { get; set; }

    public int BreakCount { get; private set; }

    public Task<bool>? BreakResult { get; set; }

    public int PulseCount { get; private set; }

    public int ToggleCount { get; private set; }

    public Task<bool> SendBreakAsync(
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        BreakCount++;
        return BreakResult ?? Task.FromResult(true);
    }

    public Task<bool> PulseAsync(
        SerialControlLine line,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        PulseCount++;
        return Task.FromResult(line != SerialControlLine.Rts || CanControlRts);
    }

    public Task<bool> ToggleAsync(
        SerialControlLine line,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ToggleCount++;
        return Task.FromResult(line != SerialControlLine.Rts || CanControlRts);
    }
}

internal sealed class UiVncSessionFactory : IVncSessionFactory
{
    private readonly Queue<IVncSession> _sessions;

    public UiVncSessionFactory(params IVncSession[] sessions)
    {
        _sessions = new Queue<IVncSession>(sessions);
    }

    public int ConnectCount { get; private set; }

    public HostProfile? LastHost { get; private set; }

    public ValueTask<IVncSession> ConnectAsync(
        HostProfile host,
        IVncConnectionInteraction interaction,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ConnectCount++;
        LastHost = host;
        if (!_sessions.TryDequeue(out var session))
        {
            throw new InvalidOperationException(
                "No VNC connection was configured for the test.");
        }

        return ValueTask.FromResult(session);
    }
}

internal sealed class FakeVncSession : IVncSession
{
    private readonly object _gate = new();
    private int _disposeCount;
    private int _disposeFailuresRemaining;
    private int _connected = 1;
    private int _fullFrameCopyCount;

    public event Action? FrameAvailable;

    public event Action<Exception?>? Disconnected;

    public event Action<VncPointer>? PointerChanged;

    public event Action<string>? ClipboardReceived;

    public event Action? InfoChanged;

    public event Action<Exception>? AudioFailed
    {
        add { }
        remove { }
    }

    public bool IsConnected
    {
        get => Volatile.Read(ref _connected) != 0;
        set => Volatile.Write(ref _connected, value ? 1 : 0);
    }

    public VncSessionInfo Info { get; } = new("3.8", "None", "Lab", false);

    public string LastEncoding => "Raw";

    public bool CanResize => false;

    public bool SupportsScanCodes => true;

    public bool AudioActive => false;

    public IVncFileTransfer? FileTransfer => null;

    public int FrameWidth { get; set; } = 2;

    public int FrameHeight { get; set; } = 2;

    public int DisposeCount => Volatile.Read(ref _disposeCount);

    public int DisposeFailuresRemaining
    {
        get => Volatile.Read(ref _disposeFailuresRemaining);
        set => Volatile.Write(ref _disposeFailuresRemaining, value);
    }

    public List<string> ClipboardSendAttempts { get; } = [];

    public ConcurrentQueue<(VncButtons Buttons, int X, int Y)> PointerEvents { get; } = new();

    public ConcurrentQueue<(uint Symbol, bool Down)> KeyEvents { get; } = new();

    public bool DisplayUpdatesEnabled { get; private set; }

    public Func<string, CancellationToken, Task>? SendClipboardHandler { get; set; }

    public int FullFrameCopyCount
    {
        get
        {
            lock (_gate)
            {
                return _fullFrameCopyCount;
            }
        }
    }

    public VncFrameCopy CopyFrame(
        Span<byte> destination,
        int stride,
        int width,
        int height,
        bool full = false)
    {
        if (destination.Length > 0)
        {
            for (var row = 0; row < FrameHeight; row++)
            {
                destination
                    .Slice(row * stride, FrameWidth * 4)
                    .Fill(0x7F);
            }

            if (full)
            {
                lock (_gate)
                {
                    _fullFrameCopyCount++;
                }
            }
        }

        return new VncFrameCopy(
            FrameWidth,
            FrameHeight,
            new VncRegion(0, 0, FrameWidth, FrameHeight),
            SizeChanged: false);
    }

    public Task KeyAsync(
        uint keysym,
        uint scanCode,
        bool down,
        CancellationToken ct = default)
    {
        KeyEvents.Enqueue((keysym, down));
        return Task.CompletedTask;
    }

    public Task PointerAsync(
        VncButtons buttons,
        int x,
        int y,
        CancellationToken ct = default)
    {
        PointerEvents.Enqueue((buttons, x, y));
        return Task.CompletedTask;
    }

    public async Task SendClipboardAsync(
        string text,
        CancellationToken ct = default)
    {
        ClipboardSendAttempts.Add(text);
        if (SendClipboardHandler is { } handler)
        {
            await handler(text, ct).ConfigureAwait(false);
        }
    }

    public Task RequestResizeAsync(
        int width,
        int height,
        CancellationToken ct = default) => Task.CompletedTask;

    public Task SetDisplayUpdatesAsync(
        bool visible,
        CancellationToken ct = default)
    {
        DisplayUpdatesEnabled = visible;
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        Interlocked.Increment(ref _disposeCount);
        Volatile.Write(ref _connected, 0);
        var failures = Volatile.Read(ref _disposeFailuresRemaining);
        if (failures > 0 &&
            Interlocked.CompareExchange(
                ref _disposeFailuresRemaining,
                failures - 1,
                failures) == failures)
        {
            return ValueTask.FromException(new IOException("VNC close failed."));
        }

        return ValueTask.CompletedTask;
    }

    public void RaiseFrameAvailable() => FrameAvailable?.Invoke();

    public void RaiseDisconnected(Exception? exception) =>
        Disconnected?.Invoke(exception);

    public void RaisePointerChanged(VncPointer pointer) =>
        PointerChanged?.Invoke(pointer);

    public void RaiseClipboardReceived(string text) =>
        ClipboardReceived?.Invoke(text);

    public void RaiseInfoChanged() => InfoChanged?.Invoke();
}
