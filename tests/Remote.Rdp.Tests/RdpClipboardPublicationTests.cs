using Microsoft.VisualStudio.TestTools.UnitTesting;
using Remote.Rdp;
using Remote.Rdp.Native;
using Remote.Rdp.Tests.Fakes;

namespace Remote.Rdp.Tests;

[TestClass]
public sealed class RdpClipboardPublicationTests
{
    [TestMethod]
    public async Task Publication_QueuesEarlyAcknowledgementsUntilTheRevisionIsKnown()
    {
        var fixture = CreateReadySession();
        try
        {
            fixture.Native.ClipboardPublicationRevision = 10;
            fixture.Native.DuringClipboardPublishText = revision =>
            {
                fixture.Native.EmitClipboardPublication(
                    revision - 1,
                    (int)RdpNativeStatus.Ok);
                fixture.Native.EmitClipboardPublication(
                    revision,
                    (int)RdpNativeStatus.Ok);
            };

            var result = await fixture.Session.PublishClipboardTextAsync("hello")
                .WaitAsync(TimeSpan.FromSeconds(1));

            Assert.IsTrue(result.IsSuccess);
            Assert.AreEqual(10UL, result.Revision);
        }
        finally
        {
            await fixture.Session.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task Publication_DoesNotCompleteAReplacementWithAStaleAcknowledgement()
    {
        var fixture = CreateReadySession();
        try
        {
            fixture.Native.ClipboardPublicationRevision = 20;
            fixture.Native.DuringClipboardPublishText = revision =>
                fixture.Native.EmitClipboardPublication(
                    revision,
                    (int)RdpNativeStatus.Ok);
            await fixture.Session.PublishClipboardTextAsync("first")
                .WaitAsync(TimeSpan.FromSeconds(1));

            fixture.Native.ClipboardPublicationRevision = 21;
            fixture.Native.DuringClipboardPublishText = _ =>
                fixture.Native.EmitClipboardPublication(
                    20,
                    (int)RdpNativeStatus.Ok);
            var second = fixture.Session.PublishClipboardTextAsync("second");

            Assert.IsFalse(second.IsCompleted);

            fixture.Native.EmitClipboardPublication(
                21,
                (int)RdpNativeStatus.Ok);
            var result = await second.WaitAsync(TimeSpan.FromSeconds(1));
            Assert.IsTrue(result.IsSuccess);
            Assert.AreEqual(21UL, result.Revision);
        }
        finally
        {
            await fixture.Session.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task Publication_CancellationAfterNativeAcceptanceReleasesThePublicationSlot()
    {
        var fixture = CreateReadySession();
        try
        {
            using var cancellation = new CancellationTokenSource();
            fixture.Native.ClipboardPublicationRevision = 30;
            fixture.Native.DuringClipboardPublishText = _ => cancellation.Cancel();

            try
            {
                await fixture.Session.PublishClipboardTextAsync(
                    "cancelled",
                    cancellation.Token);
                Assert.Fail("The cancelled publication completed.");
            }
            catch (OperationCanceledException)
            {
            }

            fixture.Native.ClipboardPublicationRevision = 31;
            fixture.Native.DuringClipboardPublishText = revision =>
                fixture.Native.EmitClipboardPublication(
                    revision,
                    (int)RdpNativeStatus.Ok);
            var result = await fixture.Session.PublishClipboardTextAsync("next")
                .WaitAsync(TimeSpan.FromSeconds(1));

            Assert.IsTrue(result.IsSuccess);
            Assert.AreEqual(31UL, result.Revision);
            Assert.AreEqual(2, fixture.Native.ClipboardPublishTextCalls);
        }
        finally
        {
            await fixture.Session.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task Publication_CancelCompletesThePendingCallAndReleasesTheSlot()
    {
        var fixture = CreateReadySession();
        try
        {
            fixture.Native.EmitClipboardText("seed", generation: 5);
            fixture.Native.ClipboardPublicationRevision = 32;
            var publication = fixture.Session.PublishClipboardTextAsync("pending");

            Assert.IsFalse(publication.IsCompleted);
            fixture.Session.CancelClipboardPublication();
            var result = await publication.WaitAsync(TimeSpan.FromSeconds(1));

            Assert.AreEqual(RdpClipboardStatus.Cancelled, result.Status);
            Assert.AreEqual(32UL, result.Revision);
            Assert.AreEqual(RdpClipboardState.Ready, fixture.Session.ClipboardState);
            Assert.AreEqual(5UL, fixture.Session.ClipboardGeneration);

            fixture.Native.ClipboardPublicationRevision = 33;
            var next = fixture.Session.PublishClipboardTextAsync("next");
            Assert.IsFalse(next.IsCompleted);

            fixture.Native.EmitClipboardPublication(
                32,
                (int)RdpNativeStatus.Ok);
            Assert.IsFalse(next.IsCompleted);

            fixture.Native.EmitClipboardPublication(
                33,
                (int)RdpNativeStatus.Ok);
            var nextResult = await next.WaitAsync(TimeSpan.FromSeconds(1));
            Assert.IsTrue(nextResult.IsSuccess);
            Assert.AreEqual(33UL, nextResult.Revision);
        }
        finally
        {
            await fixture.Session.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task Publication_NativeFailureClearsTheWaiter()
    {
        var fixture = CreateReadySession();
        try
        {
            fixture.Native.ClipboardPublicationRevision = 40;
            fixture.Native.ClipboardPublishTextException =
                new InvalidOperationException("publish failed");

            await Assert.ThrowsAsync<InvalidOperationException>(
                () => fixture.Session.PublishClipboardTextAsync("failed"));

            fixture.Native.ClipboardPublishTextException = null;
            fixture.Native.ClipboardPublicationRevision = 41;
            fixture.Native.DuringClipboardPublishText = revision =>
                fixture.Native.EmitClipboardPublication(
                    revision,
                    (int)RdpNativeStatus.Ok);
            var result = await fixture.Session.PublishClipboardTextAsync("next")
                .WaitAsync(TimeSpan.FromSeconds(1));

            Assert.IsTrue(result.IsSuccess);
            Assert.AreEqual(41UL, result.Revision);
        }
        finally
        {
            await fixture.Session.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task Publication_DisconnectCompletesThePendingCall()
    {
        var fixture = CreateReadySession();
        try
        {
            fixture.Native.ClipboardPublicationRevision = 50;
            var publication = fixture.Session.PublishClipboardTextAsync("pending");

            fixture.Native.EmitClipboardState(RdpNativeClipboardState.Disconnected);
            var result = await publication.WaitAsync(TimeSpan.FromSeconds(1));

            Assert.AreEqual(RdpClipboardStatus.Unavailable, result.Status);
            Assert.AreEqual(RdpClipboardState.Disconnected, fixture.Session.ClipboardState);
        }
        finally
        {
            await fixture.Session.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task Publication_BusyIsReportedWhileTheCurrentWaiterIsPending()
    {
        var fixture = CreateReadySession();
        try
        {
            fixture.Native.ClipboardPublicationRevision = 60;
            var first = fixture.Session.PublishClipboardTextAsync("first");
            var second = await fixture.Session.PublishClipboardTextAsync("second");

            Assert.AreEqual(RdpClipboardStatus.Busy, second.Status);
            Assert.AreEqual(1, fixture.Native.ClipboardPublishTextCalls);

            fixture.Native.EmitClipboardPublication(
                60,
                (int)RdpNativeStatus.Ok);
            Assert.IsTrue(
                (await first.WaitAsync(TimeSpan.FromSeconds(1))).IsSuccess);
        }
        finally
        {
            await fixture.Session.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task LocalFiles_KeepEmptyDirectoriesAndArePublishedOnlyAfterTheAck()
    {
        using var directory = new TestDirectory();
        var fixture = CreateReadySession();
        try
        {
            var root = Path.Combine(directory.Path, "root");
            Directory.CreateDirectory(Path.Combine(root, "empty"));
            File.WriteAllBytes(Path.Combine(root, "zero.bin"), []);

            fixture.Native.ClipboardPublicationRevision = 70;
            fixture.Native.DuringClipboardPublishFiles = revision =>
                fixture.Native.EmitClipboardPublication(
                    revision,
                    (int)RdpNativeStatus.Ok);
            var result = await fixture.Session.PublishClipboardFilesAsync([root])
                .WaitAsync(TimeSpan.FromSeconds(1));

            Assert.IsTrue(result.IsSuccess);
            var files = fixture.Native.LastPublishedClipboardFiles!;
            CollectionAssert.AreEquivalent(
                new[]
                {
                    "root",
                    "root\\empty",
                    "root\\zero.bin"
                },
                files.Select(file => file.Name).ToArray());
            var empty = files.Single(file => file.Name == "root\\empty");
            Assert.AreEqual(RdpNativeConstants.ClipboardFileDirectory, empty.Flags);
            var zero = files.Single(file => file.Name == "root\\zero.bin");
            Assert.AreEqual(RdpNativeConstants.ClipboardFileSizeKnown, zero.Flags);
            Assert.AreEqual(0UL, zero.FileSize);
        }
        finally
        {
            await fixture.Session.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task SessionCancel_IgnoresLateClipboardCallbacks()
    {
        var fixture = CreateReadySession();
        try
        {
            var states = new List<RdpClipboardState>();
            var texts = new List<RdpClipboardText>();
            fixture.Session.ClipboardStateChanged += states.Add;
            fixture.Session.ClipboardTextReceived += texts.Add;

            fixture.Session.Cancel(RdpCancelReason.User);
            fixture.Native.EmitClipboardState(RdpNativeClipboardState.Ready);
            fixture.Native.EmitClipboardText("late");

            Assert.AreEqual(
                RdpClipboardState.Disconnected,
                fixture.Session.ClipboardState);
            Assert.AreEqual(0UL, fixture.Session.ClipboardGeneration);
            Assert.AreEqual(0, states.Count);
            Assert.AreEqual(0, texts.Count);
        }
        finally
        {
            await fixture.Session.DisposeAsync();
        }
    }

    [TestMethod]
    public void PathRules_RejectTraversalDevicesAndUnsafeNames()
    {
        var invalid = new[]
        {
            "..\\escape.txt",
            "folder\\..\\escape.txt",
            "/root.txt",
            "C:\\root.txt",
            "folder\\CON.txt",
            "folder\\COM\u00b9.txt",
            "folder\\LPT\u00b3.txt",
            "folder\\trailing.",
            "folder\\trailing ",
            "folder\\bad:name",
            "folder\\\\name",
            new string('a', 256)
        };

        foreach (var value in invalid)
        {
            Assert.IsFalse(
                RdpClipboardPathRules.TryNormalizeRelative(value, out _),
                value);
        }

        Assert.IsTrue(
            RdpClipboardPathRules.TryNormalizeRelative(
                "folder\\file.txt",
                out var normalized));
        Assert.AreEqual("folder\\file.txt", normalized);
    }

    [TestMethod]
    public void Generation_IgnoresTextAndFilesFromOlderCallbacks()
    {
        var fixture = CreateReadySession();
        try
        {
            var texts = new List<RdpClipboardText>();
            var fileLists = new List<RdpClipboardFileList>();
            fixture.Session.ClipboardTextReceived += texts.Add;
            fixture.Session.ClipboardFilesReceived += fileLists.Add;
            fixture.Native.EmitClipboardText("two", generation: 2);
            fixture.Native.EmitClipboardText("one", generation: 1);
            fixture.Native.EmitClipboardFiles(
                [
                    new RdpNativeClipboardFile(
                        0,
                        RdpNativeConstants.ClipboardFileSizeKnown,
                        1,
                        "one.txt")
                ],
                generation: 3);
            fixture.Native.EmitClipboardFiles(
                [
                    new RdpNativeClipboardFile(
                        0,
                        RdpNativeConstants.ClipboardFileSizeKnown,
                        2,
                        "two.txt")
                ],
                generation: 2);

            Assert.AreEqual(1, texts.Count);
            Assert.AreEqual("two", texts[0].Text);
            Assert.AreEqual(1, fileLists.Count);
            Assert.AreEqual(3UL, fileLists[0].Generation);
            Assert.AreEqual(3UL, fixture.Session.ClipboardGeneration);
            Assert.AreEqual("one.txt", fixture.Session.ClipboardFiles!.Files[0].RelativePath);
        }
        finally
        {
            fixture.Session.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    private static (
        FakeRdpNativeBridge Bridge,
        FakeRdpNativeSession Native,
        RdpSession Session) CreateReadySession()
    {
        var fixture = RdpTestFixtures.CreateConnectedSession();
        fixture.Native.ClipboardGeneration = 1;
        fixture.Native.EmitClipboardState(RdpNativeClipboardState.Ready);
        return fixture;
    }

    private sealed class TestDirectory : IDisposable
    {
        internal TestDirectory()
        {
            Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                $"remote-rdp-clipboard-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path);
        }

        internal string Path { get; }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Path, recursive: true);
            }
            catch (DirectoryNotFoundException)
            {
            }
        }
    }
}
