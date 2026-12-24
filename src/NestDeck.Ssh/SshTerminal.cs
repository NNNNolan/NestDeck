using System.IO.Pipelines;
using NestDeck.Core.Connections;
using NestDeck.Protocols.Ssh.Channels;
using NestDeck.Protocols.Ssh.Diagnostics;

namespace NestDeck.Ssh;

public sealed class SshTerminal : ISshTerminalChannel
{
    private const int MaximumWriteChunkSize = 64 * 1024;
    private readonly SshShell _shell;
    private readonly Stream _output;
    private readonly Action<SshTerminal> _onDisposed;
    private readonly TimeSpan _writeIdleTimeout;
    private readonly SemaphoreSlim _readGate = new(1, 1);
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly SemaphoreSlim _resizeGate = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Lock _disposeGate = new();
    private Exception? _streamError;
    private Task? _disposeTask;
    private int _closed;
    private int _disposed;

    internal SshTerminal(
        SshShell shell,
        Action<SshTerminal> onDisposed,
        TimeSpan writeIdleTimeout)
    {
        _shell = shell ?? throw new ArgumentNullException(nameof(shell));
        _output = shell.Channel.AsStream(ownsChannel: false);
        _onDisposed = onDisposed ?? throw new ArgumentNullException(nameof(onDisposed));
        _writeIdleTimeout = writeIdleTimeout > TimeSpan.Zero
            ? writeIdleTimeout
            : throw new ArgumentOutOfRangeException(nameof(writeIdleTimeout));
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
            ThrowIfStreamFaulted();
            if (IsClosed || Volatile.Read(ref _disposed) != 0)
            {
                return 0;
            }

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                _lifetime.Token);
            while (true)
            {
                ReadResult result;
                try
                {
                    result = await _shell.StandardOutput
                        .ReadAsync(linked.Token)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    return 0;
                }
                catch (ObjectDisposedException) when (Volatile.Read(ref _disposed) != 0)
                {
                    return 0;
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    throw MapReadFailure(exception);
                }

                if (result.IsCanceled)
                {
                    _shell.StandardOutput.AdvanceTo(result.Buffer.Start);
                    return 0;
                }

                if (result.Buffer.Length > 0)
                {
                    var count = (int)Math.Min(buffer.Length, result.Buffer.Length);
                    var written = 0;
                    foreach (var segment in result.Buffer.Slice(0, count))
                    {
                        segment.Span.CopyTo(buffer.Span[written..]);
                        written += segment.Length;
                    }

                    _shell.StandardOutput.AdvanceTo(result.Buffer.GetPosition(count));
                    return count;
                }

                _shell.StandardOutput.AdvanceTo(result.Buffer.End);
                if (result.IsCompleted)
                {
                    Interlocked.Exchange(ref _closed, 1);
                    return 0;
                }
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
                await WriteCommittedAsync(buffer).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                ObjectDisposedException.ThrowIf(
                    Volatile.Read(ref _disposed) != 0 &&
                    exception is OperationCanceledException or IOException or ObjectDisposedException,
                    this);

                var failure = MapWriteFailure(exception);
                RecordStreamError(failure);
                throw failure;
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
            using var timeout = new CancellationTokenSource(_writeIdleTimeout);
            try
            {
                _shell.ResizeAsync(
                        new SshTerminalSize(
                            checked((int)size.Columns),
                            checked((int)size.Rows),
                            checked((int)size.PixelWidth),
                            checked((int)size.PixelHeight)),
                        timeout.Token)
                    .AsTask()
                    .GetAwaiter()
                    .GetResult();
            }
            catch (OperationCanceledException) when (Volatile.Read(ref _disposed) == 0)
            {
                throw new HostConnectionException(
                    HostConnectionError.Timeout,
                    "The SSH terminal resize timed out.");
            }
            catch (Exception exception)
            {
                throw MapResizeFailure(exception);
            }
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
                _lifetime.Cancel();
                _disposeTask = DisposeCoreAsync();
            }

            disposal = _disposeTask;
        }

        return new ValueTask(disposal);
    }

    private async Task DisposeCoreAsync()
    {
        var errors = new List<Exception>(1);
        try
        {
            _shell.StandardOutput.CancelPendingRead();
        }
        catch (Exception exception)
        {
            errors.Add(exception);
        }

        try
        {
            await _shell.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            errors.Add(exception);
        }

        try
        {
            await _writeGate.WaitAsync().ConfigureAwait(false);
            _writeGate.Release();
            await _resizeGate.WaitAsync().ConfigureAwait(false);
            _resizeGate.Release();
            await _readGate.WaitAsync().ConfigureAwait(false);
            _readGate.Release();
        }
        catch (Exception exception)
        {
            errors.Add(exception);
        }

        try
        {
            _onDisposed(this);
        }
        catch (Exception exception)
        {
            errors.Add(exception);
        }

        if (errors.Count > 0)
        {
            throw new AggregateException("SSH terminal cleanup failed.", errors);
        }
    }

    private async ValueTask WriteCommittedAsync(ReadOnlyMemory<byte> buffer)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            ThrowIfUnavailable();
            var count = Math.Min(buffer.Length - offset, MaximumWriteChunkSize);
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            idle.CancelAfter(_writeIdleTimeout);
            try
            {
                await _output
                    .WriteAsync(buffer.Slice(offset, count), idle.Token)
                    .ConfigureAwait(false);
                await _output.FlushAsync(idle.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    throw;
                }

                if (idle.IsCancellationRequested)
                {
                    throw new HostConnectionException(
                        HostConnectionError.Timeout,
                        "The SSH terminal write timed out waiting for remote window capacity.");
                }

                throw;
            }

            offset += count;
        }
    }

    private static HostConnectionException MapReadFailure(Exception exception) =>
        exception switch
        {
            HostConnectionException host => host,
            ObjectDisposedException => new HostConnectionException(
                HostConnectionError.Disconnected,
                "The SSH terminal is closed.",
                exception),
            SshException => new HostConnectionException(
                HostConnectionError.Network,
                "The SSH terminal stream failed.",
                exception),
            IOException or InvalidOperationException => new HostConnectionException(
                HostConnectionError.Disconnected,
                "The SSH terminal stream closed.",
                exception),
            _ => new HostConnectionException(
                HostConnectionError.Network,
                "The SSH terminal stream failed.",
                exception),
        };

    private static HostConnectionException MapWriteFailure(Exception exception) =>
        exception switch
        {
            HostConnectionException host => host,
            ObjectDisposedException => new HostConnectionException(
                HostConnectionError.Disconnected,
                "The SSH terminal is closed.",
                exception),
            SshException => new HostConnectionException(
                HostConnectionError.Network,
                "The SSH terminal write failed.",
                exception),
            IOException or InvalidOperationException => new HostConnectionException(
                HostConnectionError.Disconnected,
                "The SSH terminal is closed.",
                exception),
            _ => new HostConnectionException(
                HostConnectionError.Network,
                "The SSH terminal write failed.",
                exception),
        };

    private static HostConnectionException MapResizeFailure(Exception exception) =>
        exception switch
        {
            HostConnectionException host => host,
            ObjectDisposedException => new HostConnectionException(
                HostConnectionError.Disconnected,
                "The SSH terminal is closed.",
                exception),
            SshException => new HostConnectionException(
                HostConnectionError.Network,
                "The SSH terminal resize failed.",
                exception),
            _ => new HostConnectionException(
                HostConnectionError.Network,
                "The SSH terminal resize failed.",
                exception),
        };

    private void RecordStreamError(Exception exception) =>
        Interlocked.CompareExchange(ref _streamError, exception, null);

    private bool IsClosed => Volatile.Read(ref _closed) != 0;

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
