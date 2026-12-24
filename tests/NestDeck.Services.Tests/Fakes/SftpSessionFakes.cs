using NestDeck.Core.Connections;
using NestDeck.Core.Files;
using NestDeck.Core.Hosts;

namespace NestDeck.Services.Tests.Fakes;

internal sealed class FakeSftpConnectionFactory : ISftpConnectionFactory
{
    public Func<
        HostProfile,
        ISshConnectionInteraction,
        CancellationToken,
        ValueTask<ISftpDirectorySession>> Connect { get; set; } =
        static (_, _, _) => throw new InvalidOperationException(
            "No SFTP connection was configured.");

    public HostProfile? LastHost { get; private set; }

    public ISshConnectionInteraction? LastInteraction { get; private set; }

    public ValueTask<ISftpDirectorySession> ConnectSftpAsync(
        HostProfile host,
        ISshConnectionInteraction interaction,
        CancellationToken cancellationToken)
    {
        LastHost = host;
        LastInteraction = interaction;
        return Connect(host, interaction, cancellationToken);
    }
}

internal sealed class FakeSftpDirectorySession : ISftpDirectorySession
{
    private bool _connected = true;
    private int _disposed;

    public string WorkingDirectory { get; set; } = "/home/operator";

    public Func<string, CancellationToken, ValueTask<IReadOnlyList<FileEntry>>> List { get; set; } =
        static (_, _) => ValueTask.FromResult<IReadOnlyList<FileEntry>>([]);

    public Func<ValueTask>? Dispose { get; set; }

    public bool IsConnected => Volatile.Read(ref _disposed) == 0 && _connected;

    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public List<string> ListPaths { get; } = [];

    public ValueTask<IReadOnlyList<FileEntry>> ListAsync(
        string path,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();
        ListPaths.Add(path);
        return List(path, cancellationToken);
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

    public void Disconnect()
    {
        _connected = false;
    }
}
