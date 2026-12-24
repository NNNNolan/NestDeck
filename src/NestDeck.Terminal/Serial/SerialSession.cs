using System.Buffers;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using NestDeck.Core.Connections;
using NestDeck.Core.Hosts;
using NestDeck.Terminal;

namespace NestDeck.Terminal.Serial;

internal sealed class SerialSession : ISerialTerminalSession
{
    private const int ReadChunkSize = 8192;
    private const int InboundCapacity = 32;
    private static readonly TimeSpan BreakDuration = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan ResetPulseWidth = TimeSpan.FromMilliseconds(120);

    private readonly ISerialPortHandle _port;
    private readonly SerialOptions _config;
    private SerialLineDiscipline _discipline;
    private readonly LocalEchoRenderer _echo = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly CancellationToken _stop;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly object _disposeLock = new();
    private readonly TaskCompletionSource _readerFinished =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Channel<InboundChunk> _inbound = Channel.CreateBounded<InboundChunk>(
        new BoundedChannelOptions(InboundCapacity)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait
        });
    private readonly object _pendingLock = new();

    private byte[]? _pendingBuffer;
    private int _pendingOffset;
    private int _pendingLength;
    private int _disposed;
    private Task? _disposeTask;

    private SerialSession(ISerialPortHandle port, SerialOptions config)
    {
        _port = port;
        _config = config;
        _discipline = new SerialLineDiscipline(config);
        _stop = _lifetime.Token;
        var thread = new Thread(ReadLoop)
        {
            IsBackground = true,
            Name = $"nestdeck-serial:{port.PortName}"
        };
        thread.Start();
    }

    public string PortName => _port.PortName;

    public bool CanControlRts => _port.CanControlRts;

    public bool IsConnected => !_stop.IsCancellationRequested;

    public static async Task<SerialSession> ConnectAsync(
        string portName,
        SerialOptions options,
        CancellationToken cancellationToken)
    {
        return await ConnectAsync(
                portName,
                options,
                SystemSerialPortHandle.Open,
                cancellationToken)
            .ConfigureAwait(false);
    }

    internal static async Task<SerialSession> ConnectAsync(
        string portName,
        SerialOptions options,
        Func<string, SerialOptions, ISerialPortHandle> open,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(portName);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(open);
        cancellationToken.ThrowIfCancellationRequested();

        var opening = Task.Run(
            () => open(portName.Trim(), options),
            CancellationToken.None);
        ISerialPortHandle port;
        try
        {
            port = await opening
                .WaitAsync(cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (
            cancellationToken.IsCancellationRequested)
        {
            _ = DisposeAbandonedPortAsync(opening);
            throw;
        }

        return new SerialSession(port, options);
    }

    private static async Task DisposeAbandonedPortAsync(
        Task<ISerialPortHandle> opening)
    {
        try
        {
            ISerialPortHandle port = await opening.ConfigureAwait(false);
            port.Dispose();
        }
        catch (Exception exception)
        {
            Trace.TraceError(
                "A serial port opened after its connection was canceled and could not be released: {0}",
                exception);
        }
    }

    internal static SerialSession ConnectWithHandle(
        ISerialPortHandle port,
        SerialOptions options)
    {
        ArgumentNullException.ThrowIfNull(port);
        ArgumentNullException.ThrowIfNull(options);
        return new SerialSession(port, options);
    }

    public async ValueTask<int> ReadAsync(
        Memory<byte> buffer,
        CancellationToken cancellationToken = default)
    {
        if (buffer.IsEmpty)
        {
            return 0;
        }

        while (true)
        {
            byte[]? consumed = null;
            int copied = 0;
            lock (_pendingLock)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    return 0;
                }

                if (_pendingLength > 0)
                {
                    copied = Math.Min(buffer.Length, _pendingLength);
                    _pendingBuffer!.AsSpan(_pendingOffset, copied).CopyTo(buffer.Span);
                    _pendingOffset += copied;
                    _pendingLength -= copied;
                    if (_pendingLength == 0)
                    {
                        consumed = _pendingBuffer;
                        _pendingBuffer = null;
                        _pendingOffset = 0;
                    }
                }
            }

            if (consumed is not null)
            {
                ArrayPool<byte>.Shared.Return(consumed);
            }

            if (copied > 0)
            {
                return copied;
            }

            try
            {
                if (!await _inbound.Reader
                        .WaitToReadAsync(cancellationToken)
                        .ConfigureAwait(false))
                {
                    return 0;
                }
            }
            catch (OperationCanceledException)
            {
                return 0;
            }

            if (!_inbound.Reader.TryRead(out InboundChunk chunk))
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    return 0;
                }

                continue;
            }

            bool returnChunk = false;
            lock (_pendingLock)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    returnChunk = true;
                }
                else
                {
                    copied = Math.Min(buffer.Length, chunk.Length);
                    chunk.Buffer.AsSpan(0, copied).CopyTo(buffer.Span);
                    if (copied < chunk.Length)
                    {
                        _pendingBuffer = chunk.Buffer;
                        _pendingOffset = copied;
                        _pendingLength = chunk.Length - copied;
                    }
                    else
                    {
                        returnChunk = true;
                    }
                }
            }

            if (returnChunk)
            {
                ArrayPool<byte>.Shared.Return(chunk.Buffer);
            }

            if (Volatile.Read(ref _disposed) != 0)
            {
                return 0;
            }

            if (copied > 0)
            {
                return copied;
            }
        }
    }

    public async ValueTask WriteAsync(
        ReadOnlyMemory<byte> data,
        CancellationToken cancellationToken = default)
    {
        if (data.IsEmpty || !IsConnected)
        {
            return;
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            _stop);
        try
        {
            await _writeGate.WaitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (
            _stop.IsCancellationRequested &&
            !cancellationToken.IsCancellationRequested)
        {
            return;
        }

        byte[]? rented = null;
        try
        {
            if (!IsConnected)
            {
                return;
            }

            bool rewrite = _config.EnterMode != SerialEnterMode.Cr;
            byte[] writeBuffer;
            int writeOffset = 0;
            int writeLength;
            if (!rewrite &&
                MemoryMarshal.TryGetArray(data, out ArraySegment<byte> segment) &&
                segment.Array is { } callerBuffer)
            {
                writeBuffer = callerBuffer;
                writeOffset = segment.Offset;
                writeLength = data.Length;
            }
            else
            {
                int capacity = rewrite
                    ? _discipline.GetMaxTransmitLength(data.Length)
                    : data.Length;
                rented = ArrayPool<byte>.Shared.Rent(capacity);
                writeBuffer = rented;
                if (rewrite)
                {
                    writeLength = _discipline.Transmit(
                        data.Span,
                        rented.AsSpan(0, capacity));
                }
                else
                {
                    data.Span.CopyTo(rented);
                    writeLength = data.Length;
                }
            }

            if (writeLength == 0)
            {
                return;
            }

            if (_config.LocalEcho)
            {
                int maxEcho = LocalEchoRenderer.GetMaxOutputLength(writeLength);
                byte[] echoBuffer = ArrayPool<byte>.Shared.Rent(maxEcho);
                bool echoTransferred = false;
                try
                {
                    int echoLength = _echo.Render(
                        writeBuffer.AsSpan(writeOffset, writeLength),
                        echoBuffer.AsSpan(0, maxEcho));
                    if (echoLength > 0)
                    {
                        await _inbound.Writer
                            .WriteAsync(
                                new InboundChunk(echoBuffer, echoLength),
                                linked.Token)
                            .ConfigureAwait(false);
                        echoTransferred = true;
                    }
                }
                finally
                {
                    if (!echoTransferred)
                    {
                        ArrayPool<byte>.Shared.Return(echoBuffer);
                    }
                }
            }

            if (IsPaced(_config))
            {
                await Task.Run(
                    () => WritePaced(writeBuffer, writeOffset, writeLength, linked.Token),
                    linked.Token).ConfigureAwait(false);
            }
            else
            {
                await Task.Run(
                    () => _port.Write(writeBuffer, writeOffset, writeLength),
                    linked.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (
            _stop.IsCancellationRequested &&
            !cancellationToken.IsCancellationRequested)
        {
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }

            _writeGate.Release();
        }
    }

    public ValueTask ResizeAsync(
        int columns,
        int rows,
        CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

    public Task<bool> SendBreakAsync(CancellationToken cancellationToken = default) =>
        OnLineAsync(async token =>
        {
            _port.SetBreak(true);
            try
            {
                await Task.Delay(BreakDuration, token).ConfigureAwait(false);
            }
            finally
            {
                _port.SetBreak(false);
            }
        }, cancellationToken);

    public Task<bool> PulseAsync(
        SerialControlLine line,
        CancellationToken cancellationToken = default)
    {
        if (line == SerialControlLine.Rts && !_port.CanControlRts)
        {
            return Task.FromResult(false);
        }

        return OnLineAsync(async token =>
        {
            bool original = GetLine(line);
            SetLine(line, !original);
            try
            {
                await Task.Delay(ResetPulseWidth, token).ConfigureAwait(false);
            }
            finally
            {
                SetLine(line, original);
            }
        }, cancellationToken);
    }

    public Task<bool> ToggleAsync(
        SerialControlLine line,
        CancellationToken cancellationToken = default)
    {
        if (line == SerialControlLine.Rts && !_port.CanControlRts)
        {
            return Task.FromResult(false);
        }

        return OnLineAsync(_ =>
        {
            SetLine(line, !GetLine(line));
            return Task.CompletedTask;
        }, cancellationToken);
    }

    public ValueTask DisposeAsync()
    {
        lock (_disposeLock)
        {
            if (_disposeTask is null)
            {
                _disposeTask = StopReaderAsync();
            }
            else if (_disposeTask.IsFaulted && _readerFinished.Task.IsFaulted)
            {
                // The reader has relinquished the handle. Retry a failed driver close off the UI thread.
                _disposeTask = Task.Run(_port.Dispose);
            }

            // Only the caller's wait expires. A second close must join any ongoing driver operation.
            return new ValueTask(_disposeTask.WaitAsync(TimeSpan.FromSeconds(3)));
        }
    }

    private async Task StopReaderAsync()
    {
        await _lifetime.CancelAsync().ConfigureAwait(false);
        try
        {
            await _readerFinished.Task.ConfigureAwait(false);
        }
        finally
        {
            ReleaseBufferedInput();
            _lifetime.Dispose();
        }
    }

    private void ReadLoop()
    {
        byte[] readBuffer = ArrayPool<byte>.Shared.Rent(ReadChunkSize);
        Exception? failure = null;
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                int read;
                try
                {
                    read = _port.Read(readBuffer, 0, ReadChunkSize);
                }
                catch (TimeoutException)
                {
                    continue;
                }
                catch (Exception exception) when (
                    exception is IOException or UnauthorizedAccessException or InvalidOperationException)
                {
                    // Drivers report unplugged or closed devices through different exception types.
                    Trace.TraceInformation("Serial input ended: {0}", exception.Message);
                    break;
                }

                if (read <= 0)
                {
                    break;
                }

                int maxLength = _discipline.GetMaxReceiveLength(read);
                byte[] chunkBuffer = ArrayPool<byte>.Shared.Rent(maxLength);
                bool transferred = false;
                try
                {
                    int length = _discipline.Receive(
                        readBuffer.AsSpan(0, read),
                        chunkBuffer.AsSpan(0, maxLength));
                    if (length == 0)
                    {
                        continue;
                    }

                    _inbound.Writer.WriteAsync(new InboundChunk(chunkBuffer, length), _stop)
                        .AsTask()
                        .GetAwaiter()
                        .GetResult();
                    transferred = true;
                }
                finally
                {
                    if (!transferred)
                    {
                        ArrayPool<byte>.Shared.Return(chunkBuffer);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            failure = exception;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(readBuffer);
            // Cancel pending writes and let BREAK/DTR/RTS restore their state before closing.
            _lifetime.Cancel();
            _writeGate.Wait();
            Exception? closeFailure = null;
            try
            {
                _port.Dispose();
            }
            catch (Exception exception)
            {
                Trace.TraceError("Closing the serial port failed: {0}", exception);
                closeFailure = exception;
            }
            finally
            {
                _writeGate.Release();
            }

            _ = _inbound.Writer.TryComplete(failure ?? closeFailure);
            if (closeFailure is null)
            {
                _readerFinished.SetResult();
            }
            else
            {
                _readerFinished.SetException(closeFailure);
            }
        }
    }

    private void WritePaced(
        byte[] data,
        int offset,
        int length,
        CancellationToken cancellationToken)
    {
        ReadOnlySpan<byte> payload = data.AsSpan(offset, length);
        for (int index = 0; index < length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (index > 0 && _config.TxDelayPerByteMs > 0)
            {
                PacingWait(
                    TimeSpan.FromMilliseconds(_config.TxDelayPerByteMs),
                    cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
            }

            _port.Write(data, offset + index, 1);
            if (_config.TxDelayPerLineMs > 0 && EndsLine(payload, index))
            {
                PacingWait(
                    TimeSpan.FromMilliseconds(_config.TxDelayPerLineMs),
                    cancellationToken);
            }
        }
    }

    private void ReleaseBufferedInput()
    {
        byte[]? pending;
        lock (_pendingLock)
        {
            Volatile.Write(ref _disposed, 1);
            pending = _pendingBuffer;
            _pendingBuffer = null;
            _pendingOffset = 0;
            _pendingLength = 0;
        }

        if (pending is not null)
        {
            ArrayPool<byte>.Shared.Return(pending);
        }

        while (_inbound.Reader.TryRead(out InboundChunk chunk))
        {
            ArrayPool<byte>.Shared.Return(chunk.Buffer);
        }
    }

    internal static bool EndsLine(ReadOnlySpan<byte> data, int index) =>
        data[index] == 0x0A ||
        (data[index] == 0x0D &&
         (index + 1 >= data.Length || data[index + 1] != 0x0A));

    internal static void PacingWait(TimeSpan delay, CancellationToken cancellationToken)
    {
        const long CoarseSleepMarginMs = 16;
        long deadline =
            Stopwatch.GetTimestamp() +
            (long)(delay.TotalSeconds * Stopwatch.Frequency);
        while (true)
        {
            long remainingMs =
                (deadline - Stopwatch.GetTimestamp()) * 1000 / Stopwatch.Frequency;
            if (remainingMs <= CoarseSleepMarginMs)
            {
                break;
            }

            if (cancellationToken.WaitHandle.WaitOne(
                    (int)(remainingMs - CoarseSleepMarginMs)))
            {
                cancellationToken.ThrowIfCancellationRequested();
            }
        }

        var spinner = new SpinWait();
        while (Stopwatch.GetTimestamp() < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            spinner.SpinOnce(sleep1Threshold: -1);
        }
    }

    private async Task<bool> OnLineAsync(
        Func<CancellationToken, Task> action,
        CancellationToken cancellationToken)
    {
        if (!IsConnected)
        {
            return false;
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stop);
        try
        {
            await _writeGate.WaitAsync(linked.Token).ConfigureAwait(false);
            try
            {
                if (!IsConnected)
                {
                    return false;
                }

                await action(linked.Token).ConfigureAwait(false);
                return true;
            }
            finally
            {
                _writeGate.Release();
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested)
        {
            return false;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    private bool GetLine(SerialControlLine line) =>
        line == SerialControlLine.Dtr ? _port.DtrEnable : _port.RtsEnable;

    private void SetLine(SerialControlLine line, bool value)
    {
        if (line == SerialControlLine.Dtr)
        {
            _port.DtrEnable = value;
        }
        else
        {
            _port.RtsEnable = value;
        }
    }

    private static bool IsPaced(SerialOptions options) =>
        options.TxDelayPerByteMs > 0 || options.TxDelayPerLineMs > 0;

    private readonly struct InboundChunk
    {
        public InboundChunk(byte[] buffer, int length)
        {
            Buffer = buffer;
            Length = length;
        }

        public byte[] Buffer { get; }
        public int Length { get; }
    }
}
