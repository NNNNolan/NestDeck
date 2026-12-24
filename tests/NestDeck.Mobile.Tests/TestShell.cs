using System.Text;
using System.Threading.Channels;
using NestDeck.Core.Connections;
using NestDeck.Core.Files;
using NestDeck.Core.Hosts;

namespace NestDeck.Mobile.Tests;

internal sealed class TestShell : ISshConnectionFactory, ISshSessionConnection, ISshTerminalChannel,
    ISshFileSessionConnection, ISftpDirectorySession
{
    private readonly Channel<string> _output = Channel.CreateUnbounded<string>();
    public bool IsConnected => true;
    public string WorkingDirectory => "/home/test";
    public List<string> Writes { get; } = [];

    public ValueTask<ISshSessionConnection> ConnectAsync(HostProfile host, ISshConnectionInteraction interaction,
        IProgress<SshConnectionPhase>? progress, CancellationToken cancellationToken) =>
        ValueTask.FromResult<ISshSessionConnection>(this);

    public ValueTask<ISshTerminalChannel> OpenTerminalAsync(PtySize size, CancellationToken cancellationToken)
    {
        _output.Writer.TryWrite("test@local:~$ ");
        return ValueTask.FromResult<ISshTerminalChannel>(this);
    }

    public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        if (!await _output.Reader.WaitToReadAsync(cancellationToken))
        {
            return 0;
        }

        var text = await _output.Reader.ReadAsync(cancellationToken);
        return Encoding.UTF8.GetBytes(text, buffer.Span);
    }

    public ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken)
    {
        var input = Encoding.UTF8.GetString(buffer.Span);
        Writes.Add(input);
        return _output.Writer.WriteAsync(input.Replace("\r", "\r\nOK\r\ntest@local:~$ "), cancellationToken);
    }

    public ValueTask<ISftpDirectorySession> OpenSftpAsync(CancellationToken cancellationToken) =>
        ValueTask.FromResult<ISftpDirectorySession>(this);

    public ValueTask<IReadOnlyList<FileEntry>> ListAsync(string path, CancellationToken cancellationToken) =>
        ValueTask.FromResult<IReadOnlyList<FileEntry>>(
        [
            new(path + "docs", "docs", FileEntryKind.Directory, 0, null),
            new(path + "downloads", "downloads", FileEntryKind.Directory, 0, null),
            new(path + "document", "document", FileEntryKind.File, 0, null),
        ]);

    public void Resize(PtySize size) { }

    public ValueTask DisposeAsync()
    {
        _output.Writer.TryComplete();
        return ValueTask.CompletedTask;
    }
}
