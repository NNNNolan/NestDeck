using System.Collections.Concurrent;
using NestDeck.Protocols.Rdp;

namespace NestDeck.Rdp.Tests.Fakes;

internal sealed class FakeRdpManagedSessionFactory : IRdpManagedSessionFactory
{
    private readonly object _gate = new();
    private readonly List<RdpClientOptions> _attempts = [];
    private readonly List<FakeRdpManagedSession> _sessions = [];

    public Func<RdpClientOptions, int, CancellationToken, Task<RdpManagedConnection>>?
        ConnectHandler { get; set; }

    public bool SupportsFileClipboard { get; set; }

    public IReadOnlyList<RdpClientOptions> Attempts
    {
        get
        {
            lock (_gate)
            {
                return _attempts.ToArray();
            }
        }
    }

    public IReadOnlyList<FakeRdpManagedSession> Sessions
    {
        get
        {
            lock (_gate)
            {
                return _sessions.ToArray();
            }
        }
    }

    public FakeRdpManagedSession? Session
    {
        get
        {
            lock (_gate)
            {
                return _sessions.Count == 0 ? null : _sessions[^1];
            }
        }
    }

    public async Task<RdpManagedConnection> ConnectAsync(
        RdpClientOptions options,
        CancellationToken cancellationToken)
    {
        int attempt;
        lock (_gate)
        {
            attempt = _attempts.Count + 1;
            _attempts.Add(options);
        }

        if (ConnectHandler is not null)
        {
            return await ConnectHandler(options, attempt, cancellationToken)
                .ConfigureAwait(false);
        }

        return CreateConnection();
    }

    public RdpManagedConnection CreateConnection()
    {
        var session = new FakeRdpManagedSession
        {
            SupportsFileClipboard = SupportsFileClipboard
        };
        return CreateConnection(session);
    }

    public RdpManagedConnection CreateConnection(FakeRdpManagedSession session)
    {
        lock (_gate)
        {
            _sessions.Add(session);
        }

        return new RdpManagedConnection(
            session,
            () => session.SupportsFileClipboard,
            session.AbortConnection);
    }
}

internal sealed class FakeRdpManagedSession : IRdpSession
{
    private readonly object _gate = new();
    private byte[] _pixels;
    private readonly SemaphoreSlim _inputSignal = new(0);
    private readonly SemaphoreSlim _offerSignal = new(0);
    private readonly SemaphoreSlim _formatRequestSignal = new(0);
    private readonly SemaphoreSlim _formatResponseSignal = new(0);
    private readonly SemaphoreSlim _fileResponseSignal = new(0);
    private readonly Queue<OfferWaiter> _offers = [];
    private readonly List<Action<RdpClipboardEvent>> _clipboardHandlers = [];
    private RdpClipboardEvent? _lastReady;
    private RdpClipboardEvent? _lastFormats;
    private int _width = 4;
    private int _height = 3;
    private byte _pixel = 0xA5;
    private bool _dirty;
    private bool _connected = true;
    private int _disposeCalls;
    private int _copyCalls;
    private int _displayUpdateChanges;
    private bool _displayUpdatesVisible = true;
    private RdpFrameRegion _changed;

    public FakeRdpManagedSession()
    {
        _pixels = new byte[_width * _height * 4];
        FillPixels();
    }

    public event Action? FrameAvailable;

    public event Action<Exception?>? Disconnected;

    public event Action<RdpClipboardEvent>? ClipboardEvent
    {
        add
        {
            lock (_gate)
            {
                _clipboardHandlers.Add(value);
                if (_lastReady is { } ready)
                {
                    value(ready);
                }

                if (_lastFormats is { } formats)
                {
                    value(formats);
                }
            }
        }
        remove
        {
            lock (_gate)
            {
                _clipboardHandlers.Remove(value);
            }
        }
    }

    public bool IsConnected
    {
        get
        {
            lock (_gate)
            {
                return _connected;
            }
        }
    }

    public bool AutoAcknowledgeOffers { get; set; } = true;

    public bool RejectOffers { get; set; }

    public bool SupportsFileClipboard { get; set; }

    public int CopyCalls
    {
        get
        {
            lock (_gate)
            {
                return _copyCalls;
            }
        }
    }

    public bool DisplayUpdatesVisible
    {
        get
        {
            lock (_gate)
            {
                return _displayUpdatesVisible;
            }
        }
    }

    public int DisplayUpdateChanges
    {
        get
        {
            lock (_gate)
            {
                return _displayUpdateChanges;
            }
        }
    }

    public int DisposeCalls => Volatile.Read(ref _disposeCalls);

    public string? AbortReason { get; private set; }

    public List<(uint Code, bool Down)> Keys { get; } = [];

    public List<string> UnicodeTexts { get; } = [];

    public List<(ushort Code, bool Down)> UnicodeKeys { get; } = [];

    public List<(uint Flags, uint X, uint Y)> MouseEvents { get; } = [];

    public List<(uint Flags, uint X, uint Y)> ExtendedMouseEvents { get; } = [];

    public List<uint> SynchronizedToggles { get; } = [];

    public ConcurrentQueue<(int Width, int Height, int ScalePercent)> ResizeRequests { get; } = new();

    public List<string> OfferedFormats { get; } = [];

    public List<uint> RequestedFormats { get; } = [];

    public List<(byte[] Data, bool Success)> FormatResponses { get; } = [];

    public List<(uint Stream, uint Index, uint Flags, ulong Offset, uint Length)>
        FileRequests { get; } = [];

    public List<(uint Stream, byte[] Data, bool Success)> FileResponses { get; } = [];

    public Func<uint, uint, uint, ulong, uint, (ushort Flags, byte[] Data)>?
        FileRequestHandler { get; set; }

    public Func<uint, (bool Success, byte[] Data)>? FormatRequestHandler { get; set; }

    public void SetFrame(
        int width,
        int height,
        byte pixel = 0xA5,
        bool raiseEvent = true)
    {
        lock (_gate)
        {
            if (width != _width || height != _height)
            {
                _width = width;
                _height = height;
                _pixels = new byte[width * height * 4];
            }

            _pixel = pixel;
            FillPixels();
            _dirty = true;
            _changed = new RdpFrameRegion(0, 0, width, height);
        }

        if (raiseEvent)
        {
            FrameAvailable?.Invoke();
        }
    }

    public void Resize(int width, int height, byte pixel = 0xA5)
        => SetFrame(width, height, pixel);

    public void SetFrameDimensionsForValidation(int width, int height)
    {
        lock (_gate)
        {
            _width = width;
            _height = height;
            _dirty = true;
            _changed = new RdpFrameRegion(0, 0, width, height);
        }

        FrameAvailable?.Invoke();
    }

    public void RaiseDisconnected(Exception? cause) =>
        Disconnected?.Invoke(cause);

    public void RaiseClipboard(RdpClipboardEvent value)
    {
        Action<RdpClipboardEvent>[] handlers;
        lock (_gate)
        {
            if (value.Kind == 2)
            {
                _lastReady = value;
            }

            if (value.Kind is 3 or 9)
            {
                _lastFormats = value;
            }

            handlers = _clipboardHandlers.ToArray();
        }

        foreach (var handler in handlers)
        {
            handler(value);
        }
    }

    public void CompleteOffer(bool accepted = true)
    {
        OfferWaiter waiter;
        lock (_gate)
        {
            if (!_offers.TryDequeue(out waiter))
            {
                throw new InvalidOperationException("No clipboard offer is pending.");
            }
        }

        waiter.Completion.TrySetResult(accepted);
    }

    public RdpFrame? TakeFrame()
    {
        lock (_gate)
        {
            if (!_dirty)
            {
                return null;
            }

            _dirty = false;
            return new RdpFrame(_width, _height, _pixels.ToArray());
        }
    }

    public RdpFrameCopy CopyFrame(
        Span<byte> destination,
        int stride,
        int width,
        int height,
        bool full = false)
    {
        lock (_gate)
        {
            _copyCalls++;
            if (width != _width || height != _height)
            {
                return new RdpFrameCopy(
                    _width,
                    _height,
                    default,
                    SizeChanged: true);
            }

            if (destination.IsEmpty)
            {
                return new RdpFrameCopy(_width, _height, default, false);
            }

            var changed = full
                ? new RdpFrameRegion(0, 0, _width, _height)
                : _dirty
                    ? _changed
                    : default;
            if (changed.IsEmpty)
            {
                return new RdpFrameCopy(_width, _height, changed, false);
            }

            for (var row = 0; row < changed.Height; row++)
            {
                var source = (y: changed.Y + row, x: changed.X * 4);
                var sourceOffset = source.y * _width * 4 + source.x;
                var destinationOffset = row * stride;
                _pixels.AsSpan(sourceOffset, changed.Width * 4)
                    .CopyTo(destination.Slice(
                        destinationOffset,
                        changed.Width * 4));
            }

            _dirty = false;
            return new RdpFrameCopy(_width, _height, changed, false);
        }
    }

    public Task KeyAsync(
        uint code,
        bool down,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            Keys.Add((code, down));
        }

        _inputSignal.Release();
        return Task.CompletedTask;
    }

    public Task UnicodeAsync(
        string text,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            UnicodeTexts.Add(text);
        }

        _inputSignal.Release();
        return Task.CompletedTask;
    }

    public Task MouseAsync(
        uint flags,
        uint x,
        uint y,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            MouseEvents.Add((flags, x, y));
        }

        _inputSignal.Release();
        return Task.CompletedTask;
    }

    public Task UnicodeKeyAsync(
        ushort code,
        bool down,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            UnicodeKeys.Add((code, down));
        }

        _inputSignal.Release();
        return Task.CompletedTask;
    }

    public Task ExtendedMouseAsync(
        uint flags,
        uint x,
        uint y,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            ExtendedMouseEvents.Add((flags, x, y));
        }

        _inputSignal.Release();
        return Task.CompletedTask;
    }

    public Task SynchronizeAsync(
        uint toggles,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            SynchronizedToggles.Add(toggles);
        }

        _inputSignal.Release();
        return Task.CompletedTask;
    }

    public Task RequestResizeAsync(
        int width,
        int height,
        CancellationToken ct = default) =>
        RequestResizeAsync(width, height, 100, ct);

    public Task RequestResizeAsync(
        int width,
        int height,
        int scalePercent,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ResizeRequests.Enqueue((width, height, scalePercent));
        return Task.CompletedTask;
    }

    public Task SetDisplayUpdatesAsync(
        bool visible,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (_displayUpdatesVisible != visible)
            {
                _displayUpdatesVisible = visible;
                _displayUpdateChanges++;
            }
        }

        return Task.CompletedTask;
    }

    public async Task WaitForInputEventsAsync(
        int count,
        TimeSpan? timeout = null)
    {
        for (var index = 0; index < count; index++)
        {
            await _inputSignal
                .WaitAsync(timeout ?? TimeSpan.FromSeconds(5))
                .ConfigureAwait(false);
        }
    }

    public Task OfferFormatsAsync(
        string formats,
        CancellationToken cancellationToken)
    {
        OfferWaiter waiter;
        lock (_gate)
        {
            OfferedFormats.Add(formats);
            if (AutoAcknowledgeOffers)
            {
                _offerSignal.Release();
                if (RejectOffers)
                {
                    return Task.FromException(
                        new IOException("The remote clipboard rejected the formats."));
                }

                return Task.CompletedTask;
            }

            waiter = new OfferWaiter(
                new TaskCompletionSource<bool>(
                    TaskCreationOptions.RunContinuationsAsynchronously));
            _offers.Enqueue(waiter);
        }

        _offerSignal.Release();
        return WaitForOfferAsync(waiter, cancellationToken);
    }

    public Task RequestFormatAsync(
        uint format,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Func<uint, (bool Success, byte[] Data)>? handler;
        lock (_gate)
        {
            RequestedFormats.Add(format);
            handler = FormatRequestHandler;
        }

        _formatRequestSignal.Release();
        if (handler is not null)
        {
            var (success, data) = handler(format);
            RaiseClipboard(new RdpClipboardEvent(
                5,
                success ? 1u : 0u,
                format,
                data));
        }

        return Task.CompletedTask;
    }

    public Task RespondFormatAsync(
        byte[] data,
        bool success,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            FormatResponses.Add((data.ToArray(), success));
        }

        _formatResponseSignal.Release();
        return Task.CompletedTask;
    }

    public async Task WaitForOffersAsync(
        int count,
        TimeSpan? timeout = null)
    {
        for (var index = 0; index < count; index++)
        {
            await _offerSignal
                .WaitAsync(timeout ?? TimeSpan.FromSeconds(5))
                .ConfigureAwait(false);
        }
    }

    public async Task WaitForFormatResponsesAsync(
        int count,
        TimeSpan? timeout = null)
    {
        for (var index = 0; index < count; index++)
        {
            await _formatResponseSignal
                .WaitAsync(timeout ?? TimeSpan.FromSeconds(5))
                .ConfigureAwait(false);
        }
    }

    public async Task WaitForFormatRequestsAsync(
        int count,
        TimeSpan? timeout = null)
    {
        for (var index = 0; index < count; index++)
        {
            await _formatRequestSignal
                .WaitAsync(timeout ?? TimeSpan.FromSeconds(5))
                .ConfigureAwait(false);
        }
    }

    public Task RequestFileAsync(
        uint stream,
        uint index,
        uint flags,
        ulong offset,
        uint length,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Func<uint, uint, uint, ulong, uint, (ushort Flags, byte[] Data)>?
            handler;
        lock (_gate)
        {
            FileRequests.Add((stream, index, flags, offset, length));
            handler = FileRequestHandler;
        }

        if (handler is not null)
        {
            var (responseFlags, data) =
                handler(stream, index, flags, offset, length);
            RaiseClipboard(new RdpClipboardEvent(
                7,
                stream,
                responseFlags == 1 ? 1u : 0u,
                data)
            {
                ResponseFlags = responseFlags
            });
        }

        return Task.CompletedTask;
    }

    public Task RespondFileAsync(
        uint stream,
        byte[] data,
        bool success,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            FileResponses.Add((stream, data.ToArray(), success));
        }

        _fileResponseSignal.Release();
        return Task.CompletedTask;
    }

    public async Task WaitForFileResponsesAsync(
        int count,
        TimeSpan? timeout = null)
    {
        for (var index = 0; index < count; index++)
        {
            await _fileResponseSignal
                .WaitAsync(timeout ?? TimeSpan.FromSeconds(5))
                .ConfigureAwait(false);
        }
    }

    public void AbortConnection(string reason)
    {
        lock (_gate)
        {
            AbortReason = reason;
            _connected = false;
        }
    }

    public ValueTask DisposeAsync()
    {
        Interlocked.Increment(ref _disposeCalls);
        lock (_gate)
        {
            _connected = false;
        }

        return ValueTask.CompletedTask;
    }

    private async Task WaitForOfferAsync(
        OfferWaiter waiter,
        CancellationToken cancellationToken)
    {
        var accepted = await waiter.Completion.Task
            .WaitAsync(cancellationToken)
            .ConfigureAwait(false);
        if (!accepted)
        {
            throw new IOException("The remote clipboard rejected the formats.");
        }
    }

    private void FillPixels()
    {
        _pixels.AsSpan().Fill(_pixel);
    }

    private sealed record OfferWaiter(TaskCompletionSource<bool> Completion);
}
