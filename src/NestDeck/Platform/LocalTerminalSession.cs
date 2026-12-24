using NestDeck.Core.Connections;
using Porta.Pty;

namespace NestDeck.Platform;

internal sealed class LocalTerminalSession : ITerminalSession
{
    private const int ExitWaitMilliseconds = 2_000;
    private readonly IPtyConnection _terminal;
    private volatile bool _outputClosed;
    private int _disposed;

    internal LocalTerminalSession(IPtyConnection terminal)
    {
        _terminal = terminal;
    }

    public bool IsConnected => Volatile.Read(ref _disposed) == 0 && !_terminal.HasExited;

    public static async ValueTask<ITerminalSession> StartAsync(string shell, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var selected = LocalShell.Installed().FirstOrDefault(candidate => candidate.Name == shell)
            ?? throw new HostConnectionException(HostConnectionError.Configuration, "Local shell unavailable.");
        var options = new PtyOptions
        {
            App = selected.Executable,
            CommandLine = selected.Arguments,
            Cwd = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Cols = 80,
            Rows = 24,
            UseAsyncIo = true
        };
        var terminal = await Task.Run(() => PtyProvider.SpawnAsync(options, cancellationToken), cancellationToken)
            .ConfigureAwait(false);
        var session = new LocalTerminalSession(terminal);
        if (cancellationToken.IsCancellationRequested)
        {
            await session.DisposeAsync().ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
        }

        return session;
    }

    public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var count = await _terminal.ReaderStream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        if (count == 0 && !buffer.IsEmpty)
        {
            _outputClosed = true;
        }

        return count;
    }

    public ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default) =>
        _terminal.WriterStream.WriteAsync(data, cancellationToken);

    public ValueTask ResizeAsync(int columns, int rows, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(columns);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(rows);
        _terminal.Resize(columns, rows);
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            if (_terminal.HasExited)
            {
                return;
            }

            // Unix PTY output can reach EOF before Porta.Pty reaps the shell.
            if (_outputClosed && await Task.Run(() => _terminal.WaitForExit(ExitWaitMilliseconds)).ConfigureAwait(false))
            {
                return;
            }

            await _terminal.KillAsync().ConfigureAwait(false);
        }
        finally
        {
            _terminal.Dispose();
        }
    }
}
