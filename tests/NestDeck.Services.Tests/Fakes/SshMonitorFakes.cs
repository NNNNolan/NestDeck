using NestDeck.Core.Connections;
using NestDeck.Ssh;

namespace NestDeck.Services.Tests.Fakes;

internal sealed class FakeMonitorSshSessionConnection : ISshDockerCommandSession, ISshDockerTerminalSession
{
    private bool _connected = true;
    private int _disposed;

    public bool CanRunFixedCommands { get; set; } = true;

    public bool CanReadProcSnapshot { get; set; }

    internal Func<string, PtySize, CancellationToken, ValueTask<ISshTerminalChannel>>? OpenDockerTerminal { get; set; }

    public bool CanOpenDockerTerminal => OpenDockerTerminal is not null && IsConnected;

    public ValueTask<ISshTerminalChannel> OpenDockerTerminalAsync(
        string containerId, PtySize size, CancellationToken cancellationToken) =>
        (OpenDockerTerminal ?? throw new NotSupportedException())(containerId, size, cancellationToken);

    public Func<PtySize, CancellationToken, ValueTask<ISshTerminalChannel>> OpenTerminal
    {
        get;
        set;
    } = static (_, _) => throw new InvalidOperationException(
        "No terminal was configured.");

    public Func<SshFixedAction, CancellationToken, ValueTask<SshCommandResult>> RunFixed
    {
        get;
        set;
    } = static (_, _) => throw new InvalidOperationException(
        "No fixed command was configured.");

    public Func<
        SshDockerCommand,
        string,
        CancellationToken,
        ValueTask<SshCommandResult>> RunDocker
    {
        get;
        set;
    } = static (_, _, _) => throw new InvalidOperationException(
        "No Docker command was configured.");

    public Func<ValueTask>? Dispose { get; set; }

    public bool IsConnected => Volatile.Read(ref _disposed) == 0 && _connected;

    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public List<PtySize> OpenSizes { get; } = [];

    public void DisconnectTransport() => _connected = false;

    public ValueTask<ISshTerminalChannel> OpenTerminalAsync(
        PtySize size,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();
        OpenSizes.Add(size);
        return OpenTerminal(size, cancellationToken);
    }

    public ValueTask<SshCommandResult> RunFixedAsync(
        SshFixedAction action,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();
        return RunFixed(action, cancellationToken);
    }

    public ValueTask<SshCommandResult> RunDockerAsync(
        SshDockerCommand command,
        string containerId,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();
        return RunDocker(command, containerId, cancellationToken);
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return ValueTask.CompletedTask;
        }

        _connected = false;
        return Dispose?.Invoke() ?? ValueTask.CompletedTask;
    }
}

internal sealed class FakeMonitorTerminalChannel : ISshTerminalChannel
{
    private int _disposed;

    public Func<Memory<byte>, CancellationToken, ValueTask<int>> Read
    {
        get;
        set;
    } = static (_, _) => ValueTask.FromResult(0);

    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public ValueTask<int> ReadAsync(
        Memory<byte> buffer,
        CancellationToken cancellationToken)
    {
        return Read(buffer, cancellationToken);
    }

    public ValueTask WriteAsync(
        ReadOnlyMemory<byte> buffer,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.CompletedTask;
    }

    public void Resize(PtySize size)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
    }

    public ValueTask DisposeAsync()
    {
        Interlocked.Exchange(ref _disposed, 1);
        return ValueTask.CompletedTask;
    }
}
