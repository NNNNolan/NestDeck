using NestDeck.Core.Hosts;

namespace NestDeck.Core.Connections;

public sealed record PtySize(uint Columns = 120, uint Rows = 32, uint PixelWidth = 0, uint PixelHeight = 0)
{
    public uint Columns { get; } = Columns is >= 1 and <= 1000
        ? Columns
        : throw new ArgumentOutOfRangeException(nameof(Columns));

    public uint Rows { get; } = Rows is >= 1 and <= 1000
        ? Rows
        : throw new ArgumentOutOfRangeException(nameof(Rows));
}

public interface ISshTerminalChannel : IAsyncDisposable
{
    ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken);

    ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken);

    void Resize(PtySize size);
}

public interface ISshSessionConnection : IAsyncDisposable
{
    bool IsConnected { get; }

    ValueTask<ISshTerminalChannel> OpenTerminalAsync(
        PtySize size,
        CancellationToken cancellationToken);
}

public enum SshConnectionPhase
{
    AwaitingCredentials,
    EstablishingTransport,
    VerifyingHostKey,
    AwaitingHostKeyDecision,
    Authenticating,
}

public interface ISshConnectionFactory
{
    ValueTask<ISshSessionConnection> ConnectAsync(
        HostProfile host,
        ISshConnectionInteraction interaction,
        IProgress<SshConnectionPhase>? progress,
        CancellationToken cancellationToken);
}
