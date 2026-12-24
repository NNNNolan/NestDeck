using System.Buffers;
using System.Net.Sockets;
using System.Threading.Channels;
using NestDeck.Core.Connections;
using NestDeck.Core.Hosts;

namespace NestDeck.Terminal.Telnet;

internal sealed class TelnetSession : ITerminalSession
{
    private const int ReadChunkSize = 16 * 1024;
    private const int NegotiationSliceSize = 1024;
    private static readonly int ResponseChunkSize =
        TelnetNegotiator.GetResponseBufferSize(NegotiationSliceSize);
    private const int WriteChunkSize = 16 * 1024;
    private const int EchoChunkSize = 16 * 1024;
    private const int OutputCapacity = 32;
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(15);

    private readonly Stream _stream;
    private readonly TelnetNegotiator _negotiator;
    private readonly TelnetLocalEcho _localEcho;
    private readonly LocalEchoRenderer _echo = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly Lock _outputGate = new();
    private readonly Channel<OutputChunk> _output = Channel.CreateBounded<OutputChunk>(
        new BoundedChannelOptions(OutputCapacity)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait
        });

    private OutputChunk _carry;
    private Task? _pump;
    private int _connected = 1;
    private int _disposed;

    private TelnetSession(Stream stream, TelnetOptions options)
    {
        _stream = stream;
        _localEcho = options.LocalEcho;
        _negotiator = new(options);
    }

    public bool IsConnected =>
        Volatile.Read(ref _connected) != 0 && Volatile.Read(ref _disposed) == 0;

    public static Task<TelnetSession> ConnectAsync(
        string host,
        int port,
        TelnetOptions options,
        int columns,
        int rows,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(host);
        ArgumentOutOfRangeException.ThrowIfLessThan(port, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(port, 65535);
        return ConnectAsync(
            token => OpenStreamAsync(host, port, token),
            options,
            columns,
            rows,
            ConnectTimeout,
            cancellationToken);
    }

    private static async Task<Stream> OpenStreamAsync(
        string host,
        int port,
        CancellationToken cancellationToken)
    {
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(host, port, cancellationToken).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    internal static async Task<TelnetSession> ConnectAsync(
        Func<CancellationToken, Task<Stream>> open,
        TelnetOptions options,
        int columns,
        int rows,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(open);
        ArgumentNullException.ThrowIfNull(options);
        cancellationToken.ThrowIfCancellationRequested();
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        attempt.CancelAfter(timeout);
        try
        {
            var stream = await open(attempt.Token).ConfigureAwait(false);
            var session = new TelnetSession(stream, options);
            try
            {
                byte[] hello = ArrayPool<byte>.Shared.Rent(32);
                try
                {
                    int helloLength = session._negotiator.BuildInitialRequests(columns, rows, hello);
                    await session.WriteWireAsync(
                            hello.AsMemory(0, helloLength),
                            attempt.Token)
                        .ConfigureAwait(false);
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(hello);
                }
                attempt.Token.ThrowIfCancellationRequested();
                session._pump = Task.Run(session.PumpAsync, CancellationToken.None);
                return session;
            }
            catch
            {
                await session.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }
        catch (OperationCanceledException exception) when (
            attempt.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("The Telnet connection timed out.", exception);
        }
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
            int copied = 0;
            byte[]? completedBuffer = null;
            lock (_outputGate)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    return 0;
                }

                if (!_carry.IsEmpty)
                {
                    byte[] carryBuffer = _carry.Buffer!;
                    copied = Math.Min(buffer.Length, _carry.Length);
                    carryBuffer
                        .AsSpan(_carry.Offset, _carry.Length)[..copied]
                        .CopyTo(buffer.Span);
                    if (copied == _carry.Length)
                    {
                        completedBuffer = carryBuffer;
                        _carry = default;
                    }
                    else
                    {
                        _carry = new OutputChunk(
                            carryBuffer,
                            _carry.Offset + copied,
                            _carry.Length - copied);
                    }
                }
            }

            if (completedBuffer is not null)
            {
                ArrayPool<byte>.Shared.Return(completedBuffer);
            }
            if (copied > 0)
            {
                return copied;
            }

            // WaitToReadAsync propagates the transport error and returns false only for EOF.
            if (!await _output.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return 0;
            }

            if (!_output.Reader.TryRead(out OutputChunk chunk))
            {
                continue;
            }

            if (Volatile.Read(ref _disposed) != 0)
            {
                ReturnPooledBuffer(chunk.Buffer);
                return 0;
            }

            lock (_outputGate)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    ReturnPooledBuffer(chunk.Buffer);
                    return 0;
                }

                _carry = chunk;
            }
        }
    }

    public ValueTask WriteAsync(
        ReadOnlyMemory<byte> data,
        CancellationToken cancellationToken = default)
    {
        if (!IsConnected || data.IsEmpty)
        {
            return ValueTask.CompletedTask;
        }

        return new ValueTask(UnderWriteGateAsync(async token =>
        {
            await WriteEncodedAsync(data, token)
                .ConfigureAwait(false);
            if (ShouldEchoLocally())
            {
                await EchoAsync(data, token).ConfigureAwait(false);
            }
        }, cancellationToken));
    }

    public ValueTask ResizeAsync(
        int columns,
        int rows,
        CancellationToken cancellationToken = default)
    {
        if (!IsConnected)
        {
            return ValueTask.CompletedTask;
        }

        return new ValueTask(UnderWriteGateAsync(token =>
            WriteWindowSizeAsync(columns, rows, token), cancellationToken));
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        CompleteOutput();
        DrainOutput();
        await _lifetime.CancelAsync().ConfigureAwait(false);
        try
        {
            _stream.Dispose();
        }
        catch (ObjectDisposedException)
        {
        }

        var pumpCompleted = true;
        if (_pump is { } pump)
        {
            try
            {
                await pump.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                pumpCompleted = false;
            }
        }

        // A timed-out pump may still be unwinding a custom stream.
        // Keep the managed-only gate and lifetime alive until its users finish.
        if (pumpCompleted)
        {
            _lifetime.Dispose();
        }
        else
        {
            _ = DisposeLifetimeWhenPumpCompletesAsync(_pump!);
        }
    }

    private bool ShouldEchoLocally() => _localEcho switch
    {
        TelnetLocalEcho.On => true,
        TelnetLocalEcho.Off => false,
        _ => !_negotiator.RemoteEcho
    };

    private async Task UnderWriteGateAsync(
        Func<CancellationToken, Task> action,
        CancellationToken cancellationToken)
    {
        CancellationTokenSource? linked = null;
        try
        {
            CancellationToken token = _lifetime.Token;
            if (cancellationToken.CanBeCanceled)
            {
                linked = CancellationTokenSource.CreateLinkedTokenSource(
                    cancellationToken,
                    token);
                token = linked.Token;
            }

            await _writeGate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if (IsConnected)
                {
                    await action(token).ConfigureAwait(false);
                }
            }
            catch (Exception exception) when (
                exception is IOException or ObjectDisposedException or SocketException or
                    TimeoutException or ChannelClosedException)
            {
                if (IsConnected)
                {
                    // The receive pump can still be blocked in ReadAsync after a failed send.
                    CompleteOutput(exception);
                    throw;
                }
            }
            finally
            {
                _writeGate.Release();
            }
        }
        catch (OperationCanceledException) when (
            _lifetime.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
        }
        catch (ObjectDisposedException) when (Volatile.Read(ref _disposed) != 0)
        {
        }
        finally
        {
            linked?.Dispose();
        }
    }

    private void CompleteOutput(Exception? failure = null)
    {
        // A concurrent pump exit must not replace a write failure with EOF.
        if (Interlocked.Exchange(ref _connected, 0) == 0)
        {
            return;
        }

        if (failure is ObjectDisposedException)
        {
            failure = new IOException("The Telnet stream closed unexpectedly.", failure);
        }

        _output.Writer.TryComplete(failure);
    }

    private async Task DisposeLifetimeWhenPumpCompletesAsync(Task pump)
    {
        try
        {
            await pump.ConfigureAwait(false);
        }
        finally
        {
            _lifetime.Dispose();
        }
    }

    private async Task WriteEncodedAsync(
        ReadOnlyMemory<byte> data,
        CancellationToken cancellationToken)
    {
        for (int offset = 0; offset < data.Length; offset += WriteChunkSize)
        {
            int count = Math.Min(WriteChunkSize, data.Length - offset);
            int maximum = checked(count * 2);
            byte[] encoded = ArrayPool<byte>.Shared.Rent(Math.Max(1, maximum));
            try
            {
                int length = _negotiator.EncodeOutbound(
                    data.Span.Slice(offset, count),
                    encoded);
                if (length > 0)
                {
                    await WriteWireAsync(encoded.AsMemory(0, length), cancellationToken)
                        .ConfigureAwait(false);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(encoded);
            }
        }
    }

    private async Task WriteWindowSizeAsync(
        int columns,
        int rows,
        CancellationToken cancellationToken)
    {
        byte[] frame = ArrayPool<byte>.Shared.Rent(16);
        try
        {
            int length = _negotiator.BuildWindowSize(columns, rows, frame);
            if (length > 0)
            {
                await WriteWireAsync(frame.AsMemory(0, length), cancellationToken)
                    .ConfigureAwait(false);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(frame);
        }
    }

    private async Task EchoAsync(
        ReadOnlyMemory<byte> data,
        CancellationToken cancellationToken)
    {
        for (int offset = 0; offset < data.Length; offset += EchoChunkSize)
        {
            int count = Math.Min(EchoChunkSize, data.Length - offset);
            int maximum = LocalEchoRenderer.GetMaxOutputLength(count);
            byte[] echoBuffer = ArrayPool<byte>.Shared.Rent(Math.Max(1, maximum));
            bool handedOff = false;
            try
            {
                int length = _echo.Render(
                    data.Span.Slice(offset, count),
                    echoBuffer.AsSpan(0, maximum));
                if (length == 0)
                {
                    continue;
                }

                var chunk = new OutputChunk(echoBuffer, 0, length);
                handedOff = true;
                await DeliverOwnedAsync(chunk, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                if (!handedOff)
                {
                    ReturnPooledBuffer(echoBuffer);
                }
            }
        }
    }

    private async Task WriteWireAsync(
        ReadOnlyMemory<byte> payload,
        CancellationToken cancellationToken)
    {
        if (payload.IsEmpty)
        {
            return;
        }

        await _stream.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
        await _stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask DeliverOwnedAsync(
        OutputChunk chunk,
        CancellationToken cancellationToken)
    {
        if (_output.Writer.TryWrite(chunk))
        {
            return;
        }

        try
        {
            await _output.Writer.WriteAsync(chunk, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            ReturnPooledBuffer(chunk.Buffer);
            throw;
        }
    }

    private void DrainOutput()
    {
        OutputChunk carry;
        lock (_outputGate)
        {
            carry = _carry;
            _carry = default;
        }

        ReturnPooledBuffer(carry.Buffer);
        while (_output.Reader.TryRead(out OutputChunk chunk))
        {
            ReturnPooledBuffer(chunk.Buffer);
        }
    }

    private static void ReturnPooledBuffer(byte[]? buffer)
    {
        if (buffer is not null)
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private async Task PumpAsync()
    {
        byte[] readBuffer = ArrayPool<byte>.Shared.Rent(ReadChunkSize);
        byte[] responseBuffer = ArrayPool<byte>.Shared.Rent(ResponseChunkSize);
        Exception? failure = null;
        try
        {
            CancellationToken token = _lifetime.Token;
            while (IsConnected)
            {
                int read = await _stream
                    .ReadAsync(readBuffer.AsMemory(0, ReadChunkSize), token)
                    .ConfigureAwait(false);
                if (read <= 0)
                {
                    break;
                }

                byte[] dataBuffer = ArrayPool<byte>.Shared.Rent(read);
                bool handedOff = false;
                try
                {
                    int dataLength = 0;
                    int offset = 0;
                    while (offset < read)
                    {
                        int sliceLength = Math.Min(NegotiationSliceSize, read - offset);
                        _negotiator.Process(
                            readBuffer.AsSpan(offset, sliceLength),
                            dataBuffer.AsSpan(dataLength, sliceLength),
                            responseBuffer.AsSpan(0, ResponseChunkSize),
                            out int producedData,
                            out int producedResponses);
                        dataLength += producedData;
                        if (producedResponses > 0)
                        {
                            ReadOnlyMemory<byte> reply =
                                responseBuffer.AsMemory(0, producedResponses);
                            await UnderWriteGateAsync(
                                ct => WriteWireAsync(reply, ct),
                                token).ConfigureAwait(false);
                        }
                        offset += sliceLength;
                    }

                    if (dataLength > 0)
                    {
                        var chunk = new OutputChunk(dataBuffer, 0, dataLength);
                        handedOff = true;
                        await DeliverOwnedAsync(chunk, token).ConfigureAwait(false);
                    }
                }
                finally
                {
                    if (!handedOff)
                    {
                        ReturnPooledBuffer(dataBuffer);
                    }
                }
            }
        }
        catch (Exception exception)
        {
            failure = exception;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(readBuffer);
            ArrayPool<byte>.Shared.Return(responseBuffer);
            CompleteOutput(failure);
        }
    }

    private readonly struct OutputChunk
    {
        public OutputChunk(byte[] buffer, int offset, int length)
        {
            Buffer = buffer;
            Offset = offset;
            Length = length;
        }

        public byte[]? Buffer { get; }

        public int Offset { get; }

        public int Length { get; }

        public bool IsEmpty => Length == 0;
    }
}
