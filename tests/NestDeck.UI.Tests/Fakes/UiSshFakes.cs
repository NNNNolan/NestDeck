using System.Text;
using NestDeck.Core.Connections;
using NestDeck.Core.Hosts;

namespace NestDeck.UI.Tests;

internal sealed class UiSshConnectionFactory : ISshConnectionFactory
{
    private readonly Queue<ConnectStep> _steps = [];
    private readonly object _gate = new();

    public int ConnectCount { get; private set; }

    public HostProfile? LastHost { get; private set; }

    public ISshConnectionInteraction? LastInteraction { get; private set; }

    public void EnqueueConnection(FakeSshSessionConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        Enqueue((_, _, _, _) => ValueTask.FromResult<ISshSessionConnection>(connection));
    }

    public void EnqueueFailure(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        Enqueue((_, _, _, _) => ValueTask.FromException<ISshSessionConnection>(exception));
    }

    public void Enqueue(ConnectStep step)
    {
        ArgumentNullException.ThrowIfNull(step);
        lock (_gate)
        {
            _steps.Enqueue(step);
        }
    }

    public ValueTask<ISshSessionConnection> ConnectAsync(
        HostProfile host,
        ISshConnectionInteraction interaction,
        IProgress<SshConnectionPhase>? progress,
        CancellationToken cancellationToken)
    {
        ConnectStep step;
        lock (_gate)
        {
            if (!_steps.TryDequeue(out step!))
            {
                throw new InvalidOperationException("No SSH connection step was configured.");
            }

            ConnectCount++;
            LastHost = host;
            LastInteraction = interaction;
        }

        return step(host, interaction, progress, cancellationToken);
    }
}

internal delegate ValueTask<ISshSessionConnection> ConnectStep(
    HostProfile host,
    ISshConnectionInteraction interaction,
    IProgress<SshConnectionPhase>? progress,
    CancellationToken cancellationToken);

internal class FakeSshSessionConnection : ISshSessionConnection
{
    private readonly Queue<FakeSshTerminalChannel> _channels;
    private readonly List<PtySize> _openSizes = [];
    private readonly object _gate = new();
    private int _disposed;

    public FakeSshSessionConnection(params FakeSshTerminalChannel[] channels)
    {
        ArgumentNullException.ThrowIfNull(channels);
        _channels = new Queue<FakeSshTerminalChannel>(channels);
    }

    public bool IsConnected => Volatile.Read(ref _disposed) == 0;

    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public Func<ValueTask>? DisposeAsyncCallback { get; set; }

    public IReadOnlyList<PtySize> OpenSizes
    {
        get
        {
            lock (_gate)
            {
                return _openSizes.ToArray();
            }
        }
    }

    public ValueTask<ISshTerminalChannel> OpenTerminalAsync(
        PtySize size,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (!_channels.TryDequeue(out var channel))
            {
                throw new InvalidOperationException("No terminal channel was configured.");
            }

            _openSizes.Add(size);
            return ValueTask.FromResult<ISshTerminalChannel>(channel);
        }
    }

    public ValueTask DisposeAsync()
    {
        Interlocked.Exchange(ref _disposed, 1);
        return DisposeAsyncCallback?.Invoke() ?? ValueTask.CompletedTask;
    }
}

internal sealed class FakeSshTerminalChannel : ISshTerminalChannel
{
    private readonly System.Threading.Channels.Channel<byte[]> _output = System.Threading.Channels.Channel.CreateUnbounded<byte[]>();
    private readonly List<byte[]> _writes = [];
    private readonly List<PtySize> _resizes = [];
    private readonly object _gate = new();
    private byte[]? _initialOutput;
    private int _disposed;

    public FakeSshTerminalChannel(string? initialOutput = null)
    {
        _initialOutput = string.IsNullOrEmpty(initialOutput)
            ? null
            : Encoding.UTF8.GetBytes(initialOutput);
    }

    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public IReadOnlyList<byte[]> Writes
    {
        get
        {
            lock (_gate)
            {
                return _writes.Select(write => write.ToArray()).ToArray();
            }
        }
    }

    public IReadOnlyList<PtySize> Resizes
    {
        get
        {
            lock (_gate)
            {
                return _resizes.ToArray();
            }
        }
    }

    public ValueTask<int> ReadAsync(
        Memory<byte> buffer,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (_initialOutput is { Length: > 0 })
            {
                var length = Math.Min(buffer.Length, _initialOutput.Length);
                _initialOutput.AsSpan(0, length).CopyTo(buffer.Span);
                _initialOutput = _initialOutput[length..];
                return new ValueTask<int>(length);
            }
        }

        return ReadNextOutputAsync(buffer, cancellationToken);
    }

    public void EmitOutput(string text) => _output.Writer.TryWrite(Encoding.UTF8.GetBytes(text));

    public void CompleteOutput() => _output.Writer.TryComplete();

    public ValueTask WriteAsync(
        ReadOnlyMemory<byte> buffer,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            _writes.Add(buffer.ToArray());
        }

        return ValueTask.CompletedTask;
    }

    public void Resize(PtySize size)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        lock (_gate)
        {
            _resizes.Add(size);
        }
    }

    public ValueTask DisposeAsync()
    {
        Interlocked.Exchange(ref _disposed, 1);
        return ValueTask.CompletedTask;
    }

    private async ValueTask<int> ReadNextOutputAsync(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        if (!await _output.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false) ||
            !_output.Reader.TryRead(out var bytes))
        {
            return 0;
        }

        var length = Math.Min(bytes.Length, buffer.Length);
        bytes.AsMemory(0, length).CopyTo(buffer);
        lock (_gate)
        {
            _initialOutput = bytes[length..];
        }
        return length;
    }
}
