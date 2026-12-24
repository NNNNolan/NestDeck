using System.Diagnostics;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.Core.Hosts;
using NestDeck.Rdp;
using NestDeck.Resources;
using NestDeck.ViewModels.Sessions;

namespace NestDeck.UI.Tests;

[TestClass]
public sealed class RdpClipboardActionAcceptanceUiTests
{
    [TestMethod]
    public async Task Copy_WaitsForNewerGenerationAndIgnoresStaleText()
    {
        await RunUiAsync(async () =>
        {
            var fixture = await ConnectAsync();
            try
            {
                fixture.Connection.ClipboardGeneration = 7;
                var writes = new List<string>();
                var generation = fixture.Session.CaptureInputGeneration();
                Assert.AreNotEqual(0, generation);

                var copyTask = fixture.Session.StartRdpClipboardCopyAsync(
                    generation,
                    text =>
                    {
                        writes.Add(text);
                        return Task.CompletedTask;
                    },
                    () => true,
                    () => false,
                    TimeSpan.FromSeconds(2));
                await WaitUntilAsync(
                    () => fixture.Connection.InputEvents.Count == 4,
                    "Copy did not send the local Ctrl+C chord.");

                fixture.Connection.EmitClipboardText("stale", 7);
                await Task.Delay(40);
                Assert.IsFalse(
                    copyTask.IsCompleted,
                    "Copy completed from the baseline clipboard generation.");

                fixture.Connection.EmitClipboardText("fresh", 8);
                await copyTask.WaitAsync(TimeSpan.FromSeconds(2));

                Assert.AreEqual(1, writes.Count);
                Assert.AreEqual("fresh", writes[0]);
                Assert.AreEqual(
                    Strings.Get("RdpCopyCompleted"),
                    fixture.Session.Notice);
            }
            finally
            {
                await fixture.Session.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task Copy_ContextLossBeforeText_DoesNotWriteClipboard()
    {
        await RunUiAsync(async () =>
        {
            var fixture = await ConnectAsync();
            try
            {
                fixture.Connection.ClipboardGeneration = 10;
                var writes = new List<string>();
                var contextCurrent = true;
                var generation = fixture.Session.CaptureInputGeneration();
                var copyTask = fixture.Session.StartRdpClipboardCopyAsync(
                    generation,
                    text =>
                    {
                        writes.Add(text);
                        return Task.CompletedTask;
                    },
                    () => contextCurrent,
                    () => false,
                    TimeSpan.FromSeconds(2));
                await WaitUntilAsync(
                    () => fixture.Connection.InputEvents.Count == 4,
                    "Copy did not send the local Ctrl+C chord.");

                contextCurrent = false;
                fixture.Connection.EmitClipboardText("late", 11);
                await copyTask.WaitAsync(TimeSpan.FromSeconds(2));

                Assert.AreEqual(0, writes.Count);
                Assert.AreEqual(
                    Strings.Get("RdpCopyFocusRequired"),
                    fixture.Session.Notice);
            }
            finally
            {
                await fixture.Session.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task Copy_DisconnectBeforeText_DoesNotWriteClipboard()
    {
        await RunUiAsync(async () =>
        {
            var fixture = await ConnectAsync();
            try
            {
                fixture.Connection.ClipboardGeneration = 20;
                var writes = new List<string>();
                var generation = fixture.Session.CaptureInputGeneration();
                var copyTask = fixture.Session.StartRdpClipboardCopyAsync(
                    generation,
                    text =>
                    {
                        writes.Add(text);
                        return Task.CompletedTask;
                    },
                    () => true,
                    () => false,
                    TimeSpan.FromSeconds(2));
                await WaitUntilAsync(
                    () => fixture.Connection.InputEvents.Count == 4,
                    "Copy did not send the local Ctrl+C chord.");

                fixture.Connection.EmitDisconnected("network");
                await WaitUntilAsync(
                    () => fixture.Session.State == RdpSessionState.Disconnected,
                    "The fake RDP session did not disconnect.");
                fixture.Connection.EmitClipboardText("late", 21);
                await copyTask.WaitAsync(TimeSpan.FromSeconds(2));

                Assert.AreEqual(0, writes.Count);
            }
            finally
            {
                await fixture.Session.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task Autotype_SendsUtf16CodeUnitsAndCanBeStopped()
    {
        await RunUiAsync(async () =>
        {
            var fixture = await ConnectAsync();
            try
            {
                var generation = fixture.Session.CaptureInputGeneration();
                await fixture.Session.StartRdpAutotypeAsync(
                    generation,
                    "A\U0001F600",
                    () => true)
                    .WaitAsync(TimeSpan.FromSeconds(2));

                RdpInputEvent[] events = fixture.Connection.InputEvents
                    .Where(input => input.Type == RdpInputType.Unicode)
                    .ToArray();
                Assert.AreEqual(6, events.Length);
                AssertCodeUnitEvents(events, 0, 'A');
                AssertCodeUnitEvents(events, 2, '\uD83D');
                AssertCodeUnitEvents(events, 4, '\uDE00');
                Assert.IsFalse(fixture.Session.IsRdpAutotypeRunning);

                var stopGeneration = fixture.Session.CaptureInputGeneration();
                var stopTask = fixture.Session.StartRdpAutotypeAsync(
                    stopGeneration,
                    "abcdefghij",
                    () => true);
                await WaitUntilAsync(
                    () => fixture.Connection.InputEvents.Count >= 8,
                    "Autotype did not begin sending characters.");
                Assert.IsTrue(fixture.Session.TryStopRdpAutotype());
                await stopTask.WaitAsync(TimeSpan.FromSeconds(2));
                Assert.IsFalse(fixture.Session.IsRdpAutotypeRunning);
                Assert.IsTrue(fixture.Connection.InputEvents.Count < 26);
            }
            finally
            {
                await fixture.Session.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task Autotype_ContextLossAndQueueFullStopExplicitly()
    {
        await RunUiAsync(async () =>
        {
            var fixture = await ConnectAsync();
            try
            {
                var contextCurrent = true;
                var generation = fixture.Session.CaptureInputGeneration();
                var task = fixture.Session.StartRdpAutotypeAsync(
                    generation,
                    "abcdefghij",
                    () => contextCurrent);
                await WaitUntilAsync(
                    () => fixture.Connection.InputEvents.Count >= 2,
                    "Autotype did not begin sending characters.");
                contextCurrent = false;
                await task.WaitAsync(TimeSpan.FromSeconds(2));
                Assert.IsTrue(fixture.Connection.InputEvents.Count < 20);

                fixture.Connection.InputEvents.Clear();
                fixture.Connection.QueueInputStatus = RdpOperationStatus.QueueFull;
                await fixture.Session.StartRdpAutotypeAsync(
                    generation,
                    "queue",
                    () => true)
                    .WaitAsync(TimeSpan.FromSeconds(2));
                Assert.AreEqual(0, fixture.Connection.InputEvents.Count);
                Assert.AreEqual(
                    Strings.Get("RdpAutotypeQueueFull"),
                    fixture.Session.Notice);
            }
            finally
            {
                await fixture.Session.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task Autotype_ConnectionAndGenerationChange_StopOldQueue()
    {
        await RunUiAsync(async () =>
        {
            var first = new FakeRdpSessionConnection();
            var second = new FakeRdpSessionConnection();
            var factory = new UiRdpConnectionFactory();
            factory.EnqueueConnection(first);
            factory.EnqueueConnection(second);
            var session = new RdpSessionTabViewModel(
                CreateHost(),
                factory);
            try
            {
                await session.ConnectAsync();
                await WaitUntilAsync(
                    () => session.IsConnected,
                    "The first fake RDP session did not connect.");
                PresentFrame(first, session);

                var generation = session.CaptureInputGeneration();
                var task = session.StartRdpAutotypeAsync(
                    generation,
                    new string('x', 30),
                    () => true);
                await WaitUntilAsync(
                    () => first.InputEvents.Count >= 4,
                    "Autotype did not start on the first connection.");

                first.EmitDisconnected("network");
                await WaitUntilAsync(
                    () => session.State == RdpSessionState.Disconnected,
                    "The first fake RDP session did not disconnect.");
                await task.WaitAsync(TimeSpan.FromSeconds(2));
                Assert.IsFalse(session.IsRdpAutotypeRunning);
                Assert.IsTrue(first.InputEvents.Count < 60);

                await session.ConnectAsync();
                await WaitUntilAsync(
                    () => session.IsConnected &&
                          factory.CreateCount == 2,
                    "The RDP tab did not reconnect with a new connection.");
                PresentFrame(second, session);

                Assert.AreNotEqual(
                    generation,
                    session.CaptureInputGeneration());
                await session.StartRdpAutotypeAsync(
                    generation,
                    "stale",
                    () => true);
                Assert.AreEqual(0, second.InputEvents.Count);
                Assert.AreEqual(
                    Strings.Get("RdpAutotypeUnavailable"),
                    session.Notice);
            }
            finally
            {
                await session.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task Save_CurrentRequestUsesTheCapturedFakeFiles()
    {
        var destination = Path.Combine(
            Path.GetTempPath(),
            "NestDeck.UI.Tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(destination);
        try
        {
            await RunUiAsync(async () =>
            {
                var fixture = await ConnectAsync();
                try
                {
                    var files = CreateFileList(30, "report.txt");
                    fixture.Connection.EmitClipboardFiles(files);
                    fixture.Session.RefreshRdpClipboardActionState();
                    Assert.IsTrue(fixture.Session.CanUseRdpSaveFiles);

                    var generation = fixture.Session.CaptureInputGeneration();
                    var request = fixture.Session
                        .CaptureRdpClipboardSaveRequest(
                            generation,
                            out var failure);
                    Assert.IsNotNull(request);
                    Assert.AreEqual(RdpClipboardActionFailure.None, failure);

                    var result = await fixture.Session
                        .StartRdpClipboardFileSaveAsync(
                            request,
                            destination,
                            RdpClipboardConflictPolicy.Rename);
                    Assert.IsNotNull(result);
                    Assert.IsTrue(result.IsSuccess);
                    Assert.AreEqual(
                        Strings.Format("RdpSaveFilesCompleted", 1, 1),
                        fixture.Session.Notice);
                    Assert.AreEqual(
                        1,
                        fixture.Connection.SaveClipboardCalls.Count);
                    var call = fixture.Connection.SaveClipboardCalls[0];
                    Assert.AreEqual(destination, call.DestinationDirectory);
                    Assert.AreEqual(
                        RdpClipboardConflictPolicy.Rename,
                        call.Options?.ConflictPolicy);
                    Assert.AreSame(files, call.Files);
                }
                finally
                {
                    await fixture.Session.DisposeAsync();
                }
            });
        }
        finally
        {
            Directory.Delete(destination, recursive: true);
        }
    }

    [TestMethod]
    public async Task Save_NewClipboardGenerationInvalidatesCapturedRequest()
    {
        var destination = Path.Combine(
            Path.GetTempPath(),
            "NestDeck.UI.Tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(destination);
        try
        {
            await RunUiAsync(async () =>
            {
                var fixture = await ConnectAsync();
                try
                {
                    fixture.Connection.EmitClipboardFiles(
                        CreateFileList(40, "old.txt"));
                    fixture.Session.RefreshRdpClipboardActionState();
                    var generation = fixture.Session.CaptureInputGeneration();
                    var request = fixture.Session
                        .CaptureRdpClipboardSaveRequest(
                            generation,
                            out _);
                    Assert.IsNotNull(request);

                    fixture.Connection.EmitClipboardText("new", 41);
                    var result = await fixture.Session
                        .StartRdpClipboardFileSaveAsync(
                            request,
                            destination,
                            RdpClipboardConflictPolicy.Fail);

                    Assert.IsNull(
                        result,
                        "A stale file-list request still called the connection.");
                    Assert.AreEqual(
                        0,
                        fixture.Connection.SaveClipboardCalls.Count);
                    Assert.AreEqual(
                        Strings.Get("RdpSaveFilesStale"),
                        fixture.Session.Notice);
                }
                finally
                {
                    await fixture.Session.DisposeAsync();
                }
            });
        }
        finally
        {
            Directory.Delete(destination, recursive: true);
        }
    }

    [TestMethod]
    public async Task TextClipboardChange_RefreshesTheSaveFilesMenuCount()
    {
        await RunUiAsync(async () =>
        {
            var fixture = await ConnectAsync();
            try
            {
                fixture.Connection.EmitClipboardFiles(
                    CreateFileList(50, "one.txt"));
                fixture.Session.RefreshRdpClipboardActionState();
                Assert.AreEqual(
                    Strings.Format("RdpSaveFilesCount", 1),
                    fixture.Session.RdpSaveFilesHeader);
                Assert.IsTrue(fixture.Session.CanUseRdpSaveFiles);

                fixture.Connection.EmitClipboardText("replacement", 51);
                await WaitUntilAsync(
                    () => !fixture.Session.CanUseRdpSaveFiles &&
                          fixture.Session.RdpSaveFilesHeader ==
                          Strings.Format("RdpSaveFilesCount", 0),
                    "A text clipboard update did not clear the save-files menu.");
                Assert.IsNull(fixture.Connection.ClipboardFiles);
            }
            finally
            {
                await fixture.Session.DisposeAsync();
            }
        });
    }

    private static void AssertCodeUnitEvents(
        IReadOnlyList<RdpInputEvent> events,
        int offset,
        int codeUnit)
    {
        Assert.AreEqual(codeUnit, events[offset].Code);
        Assert.AreEqual(
            RdpKeyboardFlags.None,
            (RdpKeyboardFlags)events[offset].Flags);
        Assert.AreEqual(codeUnit, events[offset + 1].Code);
        Assert.AreEqual(
            RdpKeyboardFlags.Release,
            (RdpKeyboardFlags)events[offset + 1].Flags);
    }

    private static RdpClipboardFileList CreateFileList(
        ulong generation,
        string relativePath)
    {
        return new RdpClipboardFileList(
            generation,
            [
                new RdpClipboardFile(
                    0,
                    relativePath,
                    false,
                    true,
                    16),
            ]);
    }

    private static void PresentFrame(
        FakeRdpSessionConnection connection,
        RdpSessionTabViewModel session)
    {
        var frame = new RdpFrameInfo(2, 2, 8, 1, 1, null);
        connection.EmitFrame(
            frame,
            [
                36, 112, 210, 255, 36, 112, 210, 255,
                36, 112, 210, 255, 36, 112, 210, 255,
            ]);
        session.MarkFramePresented(frame);
    }

    private static async Task<RdpSessionFixture> ConnectAsync()
    {
        var connection = new FakeRdpSessionConnection();
        var factory = new UiRdpConnectionFactory();
        factory.EnqueueConnection(connection);
        var session = new RdpSessionTabViewModel(
            CreateHost(),
            factory);
        await session.ConnectAsync();
        await WaitUntilAsync(
            () => session.IsConnected,
            "The fake RDP session did not connect.");

        PresentFrame(connection, session);
        return new RdpSessionFixture(session, connection);
    }

    private static HostProfile CreateHost()
    {
        return new HostProfile
        {
            Name = "Clipboard actions",
            Address = "198.51.100.140",
            Port = 3389,
            Username = "administrator",
            Protocol = ConnectionProtocol.Rdp,
            Tags = [],
            Notes = string.Empty,
        };
    }

    private static Task RunUiAsync(Func<Task> action)
    {
        return UiTestRunner.RunAsync(action);
    }

    private static async Task WaitUntilAsync(
        Func<bool> condition,
        string failureMessage)
    {
        var stopwatch = Stopwatch.StartNew();
        while (!condition())
        {
            if (stopwatch.Elapsed > TimeSpan.FromSeconds(3))
            {
                Assert.Fail(failureMessage);
            }

            await Task.Delay(10);
        }
    }

    private sealed record RdpSessionFixture(
        RdpSessionTabViewModel Session,
        FakeRdpSessionConnection Connection);
}
