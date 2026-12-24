using NestDeck.Platform;
using Porta.Pty;

namespace NestDeck.UI.Tests;

[TestClass]
public sealed class LocalTerminalSessionTests
{
    [TestMethod]
    public async Task DisposeAfterEof_WaitsForShellExitBeforeSendingSignals()
    {
        var pty = new ExitingPty(exitsOnWait: true);
        var session = new LocalTerminalSession(pty);
        Assert.AreEqual(0, await session.ReadAsync(new byte[1]));

        await session.DisposeAsync();

        Assert.IsTrue(pty.HasExited);
        Assert.IsTrue(pty.IsDisposed);
    }

    [TestMethod]
    public async Task DisposeAfterEof_ReportsKillFailureIfShellIsStillRunning()
    {
        var pty = new ExitingPty(exitsOnWait: false);
        var session = new LocalTerminalSession(pty);
        Assert.AreEqual(0, await session.ReadAsync(new byte[1]));

        var error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => session.DisposeAsync().AsTask());

        Assert.AreSame(pty.KillFailure, error);
        Assert.IsTrue(pty.IsDisposed);
    }

    private sealed class ExitingPty(bool exitsOnWait) : IPtyConnection
    {
        public Stream ReaderStream => Stream.Null;
        public Stream WriterStream => Stream.Null;
        public int Pid => 1;
        public int ExitCode => 0;
        public bool HasExited { get; private set; }
        public bool IsDisposed { get; private set; }
        public InvalidOperationException KillFailure { get; } = new("Killing terminal failed with error 1");
        public event EventHandler<PtyExitedEventArgs>? ProcessExited { add { } remove { } }

        public bool WaitForExit(int milliseconds)
        {
            if (milliseconds > 0)
            {
                HasExited = exitsOnWait;
            }

            return HasExited;
        }

        public void Kill() => throw KillFailure;
        public void Resize(int cols, int rows) => throw new NotSupportedException();
        public void Dispose() => IsDisposed = true;
    }
}
