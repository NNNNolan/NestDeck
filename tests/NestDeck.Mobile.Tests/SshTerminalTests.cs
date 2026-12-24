using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.Core.Connections;
using NestDeck.Core.Hosts;
using NestDeck.Mobile.Services;
using NestDeck.Mobile.ViewModels;
using TKCode.Terminal.Core;

namespace NestDeck.Mobile.Tests;

[TestClass]
public sealed class SshTerminalTests
{
    [TestMethod]
    public async Task WritesOnlyToLiveTerminal()
    {
        var shell = new TestShell();
        await using var session = new MobileSshSession(new HostProfile(), shell);
        await Assert.ThrowsAsync<HostConnectionException>(() => session.SendTextAsync("pwd\r").AsTask());
        await session.ConnectAsync(60, 10, CancellationToken.None);
        await session.SendTextAsync("pwd\r");
        CollectionAssert.AreEqual(new[] { "pwd\r" }, shell.Writes);

        var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.Changed += () =>
        {
            if (!session.IsConnected)
            {
                disconnected.TrySetResult();
            }
        };
        await shell.DisposeAsync();
        await disconnected.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await Assert.ThrowsAsync<HostConnectionException>(() => session.SendTextAsync("ls\r").AsTask());
    }

    [TestMethod]
    public async Task SelectionAndPasteEncodingWorkOnMobileSession()
    {
        var shell = new TestShell();
        await using var session = new MobileSshSession(new HostProfile(), shell);
        await session.ConnectAsync(60, 10, CancellationToken.None);

        var promptReady = new TaskCompletionSource<FrameSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnFrame(FrameSnapshot frame)
        {
            if (frame.Rows.Length > 0 && frame.Rows[0].TextAt(0) == "t")
            {
                promptReady.TrySetResult(frame);
            }
        }

        session.FrameUpdated += OnFrame;
        if (session.Snapshot is { Rows.Length: > 0 } current && current.Rows[0].TextAt(0) == "t")
        {
            promptReady.TrySetResult(current);
        }

        await promptReady.Task.WaitAsync(TimeSpan.FromSeconds(3));
        session.FrameUpdated -= OnFrame;

        session.SelectWord(new ViewportPoint(0, 0));
        Assert.IsTrue(session.Snapshot is { Selection.Length: > 0 });
        var selectedWord = session.GetSelectionText();
        Assert.IsNotNull(selectedWord);
        StringAssert.StartsWith(selectedWord, "test");

        session.SelectRange(new ViewportPoint(0, 0), new ViewportPoint(3, 0));
        Assert.AreEqual("test", session.GetSelectionText());

        session.ClearSelection();
        Assert.IsTrue(session.Snapshot is { Selection.Length: 0 });
        Assert.IsNull(session.GetSelectionText());

        Assert.AreEqual(PasteOutcome.Written, session.EncodePaste("echo ok", out var singleLine));
        Assert.AreEqual("echo ok", Encoding.UTF8.GetString(singleLine));

        Assert.AreEqual(PasteOutcome.RequiresConfirmation, session.EncodePaste("echo 1\r\necho 2", out _));
        Assert.AreEqual(PasteOutcome.Written, session.EncodePaste("echo 1\r\necho 2", out var multiLine, confirmed: true));
        Assert.AreEqual("echo 1\recho 2", Encoding.UTF8.GetString(multiLine));
    }

    [TestMethod]
    public async Task PathsUseShellLocationAndFilterByCommand()
    {
        var shell = new TestShell();
        var entries = await shell.ListAsync("/work/", CancellationToken.None);
        Assert.IsTrue(MobilePathCompletion.TryParse("cd do", out var path));
        Assert.AreEqual("/work/", path.Resolve(shell.WorkingDirectory, "file://host/work", null));
        CollectionAssert.AreEqual(new[] { "cd docs/", "cd downloads/" }, path.Match(entries).ToArray());
        Assert.IsTrue(MobilePathCompletion.TryParse("cat ~/doc", out path));
        Assert.AreEqual("/home/test/", path.Resolve(shell.WorkingDirectory, "/work", null));
        CollectionAssert.Contains(path.Match(entries).ToArray(), "cat ~/document");
        Assert.IsFalse(MobilePathCompletion.TryParse("cd $(pwd)", out _));
    }
}
