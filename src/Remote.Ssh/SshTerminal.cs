using System.Diagnostics;
using System.Reflection;
using System.Threading.Channels;
using Remote.Core.Connections;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace Remote.Ssh;

public sealed class SshTerminal : ISshTerminalChannel
{
    private const uint MaximumWriteChunkSize = 64 * 1024;
    private const int WindowPollMilliseconds = 10;
    private readonly ShellStream _stream;
    private readonly Action<SshTerminal> _onDisposed;
    private readonly Func<uint> _getRemoteWindowSize;
    private readonly TimeSpan _writeIdleTimeout;
    private readonly SemaphoreSlim _readGate = new(1, 1);
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly SemaphoreSlim _resizeGate = new(1, 1);
    private readonly Lock _disposeGate = new();
    private readonly Channel<bool> _notifications = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1)
        {
            FullMode = BoundedChannelFullMode.DropWrite,
            SingleReader = true,
            SingleWriter = false,
            AllowSynchronousContinuations = false,
        });
    private Exception? _streamError;
    private Task? _disposeTask;
    private int _closed;
    private int _disposed;

    internal SshTerminal(
        ShellStream stream,
        Action<SshTerminal> onDisposed,
        TimeSpan writeIdleTimeout)
    {
        _stream = stream ?? throw new ArgumentNullException(nameof(stream));
        _onDisposed = onDisposed ?? throw new ArgumentNullException(nameof(onDisposed));
        _writeIdleTimeout = writeIdleTimeout > TimeSpan.Zero
            ? writeIdleTimeout
            : throw new ArgumentOutOfRangeException(nameof(writeIdleTimeout));
        _getRemoteWindowSize = CreateRemoteWindowSizeReader(_stream);
        _stream.DataReceived += OnDataReceived;
        _stream.Closed += OnClosed;
        _stream.ErrorOccurred += OnErrorOccurred;

        if (!_stream.CanRead || !_stream.CanWrite)
        {
            Interlocked.Exchange(ref _closed, 1);
        }

        if (_stream.DataAvailable || Volatile.Read(ref _closed) != 0)
        {
            Signal();
        }
    }

    public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        if (buffer.IsEmpty)
        {
            return 0;
        }

        await _readGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            while (true)
            {
                ThrowIfStreamFaulted();
                while (_notifications.Reader.TryRead(out _))
                {
                }

                if (_stream.DataAvailable)
                {
                    return _stream.Read(buffer.Span);
                }

                if (IsClosed)
                {
                    return 0;
                }

                await _notifications.Reader
                    .WaitToReadAsync(cancellationToken)
                    .ConfigureAwait(false);
            }
        }
        finally
        {
            _readGate.Release();
        }
    }

    public async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken)
    {
        if (buffer.IsEmpty)
        {
            return;
        }

        ThrowIfUnavailable();
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfUnavailable();
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await Task.Run(() => WriteCommitted(buffer.Span)).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                if (exception is not ObjectDisposedException)
                {
                    RecordStreamError(exception);
                }

                throw;
            }

            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public void Resize(uint columns, uint rows, uint pixelWidth = 0, uint pixelHeight = 0)
    {
        Resize(new PtySize(columns, rows, pixelWidth, pixelHeight));
    }

    public void Resize(PtySize size)
    {
        ArgumentNullException.ThrowIfNull(size);
        ThrowIfUnavailable();
        _resizeGate.Wait();
        try
        {
            ThrowIfUnavailable();
            _stream.ChangeWindowSize(size.Columns, size.Rows, size.PixelWidth, size.PixelHeight);
        }
        finally
        {
            _resizeGate.Release();
        }
    }

    public ValueTask DisposeAsync()
    {
        Task disposal;
        lock (_disposeGate)
        {
            if (_disposeTask is null)
            {
                Volatile.Write(ref _disposed, 1);
                Interlocked.Exchange(ref _closed, 1);
                _notifications.Writer.TryComplete();
                Signal();
                _disposeTask = Task.Run(DisposeCoreAsync);
            }

            disposal = _disposeTask;
        }

        return new ValueTask(disposal);
    }

    private async Task DisposeCoreAsync()
    {
        Exception? failure = null;
        try
        {
            _stream.DataReceived -= OnDataReceived;
            _stream.Closed -= OnClosed;
            _stream.ErrorOccurred -= OnErrorOccurred;

            await _writeGate.WaitAsync().ConfigureAwait(false);
            _writeGate.Release();
            await _resizeGate.WaitAsync().ConfigureAwait(false);
            _resizeGate.Release();
            await _readGate.WaitAsync().ConfigureAwait(false);
            _readGate.Release();
            _stream.Dispose();
        }
        catch (Exception exception)
        {
            failure = exception;
        }
        finally
        {
            try
            {
                _onDisposed(this);
            }
            catch (Exception exception)
            {
                failure = failure is null
                    ? exception
                    : new AggregateException(failure, exception);
            }
        }

        if (failure is not null)
        {
            throw failure;
        }
    }

    private static Func<uint> CreateRemoteWindowSizeReader(ShellStream stream)
    {
        var channelField = typeof(ShellStream).GetField(
            "_channel",
            BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException(
                "The SSH.NET ShellStream channel field is unavailable.");
        var channel = channelField.GetValue(stream)
            ?? throw new InvalidOperationException(
                "The SSH.NET ShellStream channel is unavailable.");
        var windowProperty = channel.GetType().GetProperty(
            "RemoteWindowSize",
            BindingFlags.Instance | BindingFlags.Public)
            ?? throw new InvalidOperationException(
                "The SSH.NET channel remote window is unavailable.");

        return () => (uint)(windowProperty.GetValue(channel)
            ?? throw new InvalidOperationException(
                "The SSH.NET channel remote window could not be read."));
    }

    private void WriteCommitted(ReadOnlySpan<byte> buffer)
    {
        var lastProgress = Stopwatch.GetTimestamp();
        while (!buffer.IsEmpty)
        {
            ThrowIfUnavailable();
            var remoteWindow = _getRemoteWindowSize();
            if (remoteWindow == 0)
            {
                if (Stopwatch.GetElapsedTime(lastProgress) >= _writeIdleTimeout)
                {
                    throw new HostConnectionException(
                        HostConnectionError.Timeout,
                        "The SSH terminal write timed out waiting for remote window capacity.");
                }

                Thread.Sleep(WindowPollMilliseconds);
                continue;
            }

            var count = (int)Math.Min(
                (uint)buffer.Length,
                Math.Min(remoteWindow, MaximumWriteChunkSize));
            _stream.Write(buffer[..count]);
            _stream.Flush();
            buffer = buffer[count..];
            lastProgress = Stopwatch.GetTimestamp();
        }
    }

    private void OnDataReceived(object? sender, ShellDataEventArgs e) => Signal();

    private void OnClosed(object? sender, EventArgs e)
    {
        Interlocked.Exchange(ref _closed, 1);
        Signal();
    }

    private void OnErrorOccurred(object? sender, ExceptionEventArgs e)
    {
        RecordStreamError(e.Exception);
    }

    private void RecordStreamError(Exception exception)
    {
        Interlocked.CompareExchange(ref _streamError, exception, null);
        Signal();
    }

    private void Signal() => _notifications.Writer.TryWrite(true);

    private bool IsClosed =>
        Volatile.Read(ref _closed) != 0 || !_stream.CanRead || !_stream.CanWrite;

    private void ThrowIfUnavailable()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ThrowIfStreamFaulted();
        if (IsClosed)
        {
            throw new HostConnectionException(
                HostConnectionError.Disconnected,
                "The SSH terminal is closed.");
        }
    }

    private void ThrowIfStreamFaulted()
    {
        if (Volatile.Read(ref _streamError) is { } exception)
        {
            if (exception is HostConnectionException hostConnectionException)
            {
                throw hostConnectionException;
            }

            throw new HostConnectionException(
                HostConnectionError.Network,
                "The SSH terminal stream failed.",
                exception);
        }
    }
}
