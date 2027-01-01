namespace NestDeck.Core.Connections;

using NestDeck.Core.Hosts;

public interface ITerminalConnectionFactory
{
    ValueTask<ITerminalSession> ConnectAsync(
        HostProfile host,
        CancellationToken cancellationToken = default);
}

public interface ITerminalSession : IAsyncDisposable
{
    bool IsConnected { get; }

    ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default);

    ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default);

    ValueTask ResizeAsync(int columns, int rows, CancellationToken cancellationToken = default);

    ValueTask ResizeAsync(PtySize size, CancellationToken cancellationToken = default) =>
        ResizeAsync((int)size.Columns, (int)size.Rows, cancellationToken);
}

public enum SerialControlLine
{
    Dtr,
    Rts
}

public interface ISerialTerminalSession : ITerminalSession
{
    string PortName { get; }

    bool CanControlRts { get; }

    Task<bool> SendBreakAsync(CancellationToken cancellationToken = default);

    Task<bool> PulseAsync(SerialControlLine line, CancellationToken cancellationToken = default);

    Task<bool> ToggleAsync(SerialControlLine line, CancellationToken cancellationToken = default);
}

public readonly record struct SerialPortInfo(string PortName, string Description)
{
    public string Label => Description.Length > 0 ? $"{Description} ({PortName})" : PortName;
}
