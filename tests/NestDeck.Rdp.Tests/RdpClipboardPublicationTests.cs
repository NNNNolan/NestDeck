using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.Rdp;
using NestDeck.Rdp.Tests.Fakes;
using NestDeck.Protocols.Rdp;

namespace NestDeck.Rdp.Tests;

[TestClass]
public sealed class RdpClipboardPublicationTests
{
    [TestMethod]
    public void DecodeText_IgnoresPaddingOnlyAfterAnAlignedTerminator()
    {
        var text = RdpClipboardCodec.EncodeText("PS> 中文");
        Assert.AreEqual("PS> 中文", RdpClipboardCodec.DecodeText([.. text, 0, 0xd8, 1]));
        Assert.Throws<InvalidDataException>(() => RdpClipboardCodec.DecodeText([0, 0xd8, 0, 0]));
        Assert.Throws<InvalidDataException>(() => RdpClipboardCodec.DecodeText([65, 0, 0]));
    }

    [TestMethod]
    public async Task TextPublication_IsVisibleToRemoteBeforeAckAndCommitsAfterAck()
    {
        await using var fixture = await CreateReadySessionAsync();
        fixture.Managed.AutoAcknowledgeOffers = false;

        var publication = fixture.Session.PublishClipboardTextAsync("hello");
        await fixture.Managed.WaitForOffersAsync(1);
        Assert.IsFalse(publication.IsCompleted);
        Assert.AreEqual(
            $"{RdpClipboardCodec.UnicodeText}\t\n",
            fixture.Managed.OfferedFormats.Single());
        Assert.AreEqual(0UL, fixture.Session.ClipboardGeneration);

        fixture.Managed.RaiseClipboard(
            new RdpClipboardEvent(4, RdpClipboardCodec.UnicodeText, 0, []));
        await fixture.Managed.WaitForFormatResponsesAsync(1);
        var response = fixture.Managed.FormatResponses.Single();
        Assert.IsTrue(response.Success);
        Assert.AreEqual(
            "hello",
            RdpClipboardCodec.DecodeText(response.Data));

        fixture.Managed.CompleteOffer();
        var result = await publication.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.IsTrue(result.IsSuccess);
        Assert.AreEqual(1UL, result.Revision);
    }

    [TestMethod]
    public async Task TextPublication_RejectionRestoresThePreviousPublication()
    {
        await using var fixture = await CreateReadySessionAsync();
        var first = await fixture.Session.PublishClipboardTextAsync("old");
        Assert.IsTrue(first.IsSuccess);

        fixture.Managed.AutoAcknowledgeOffers = false;
        var second = fixture.Session.PublishClipboardTextAsync("new");
        await fixture.Managed.WaitForOffersAsync(2);
        fixture.Managed.CompleteOffer(false);
        var rejected = await second.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.AreEqual(RdpClipboardStatus.RemoteRejected, rejected.Status);
        Assert.AreEqual(0UL, rejected.Revision);
        Assert.AreEqual(1UL, first.Revision);

        fixture.Managed.RaiseClipboard(
            new RdpClipboardEvent(4, RdpClipboardCodec.UnicodeText, 0, []));
        await fixture.Managed.WaitForFormatResponsesAsync(1);
        Assert.AreEqual(
            "old",
            RdpClipboardCodec.DecodeText(
                fixture.Managed.FormatResponses.Single().Data));
    }

    [TestMethod]
    public async Task TextPublication_CancelRollsBackAndReleasesTheSlot()
    {
        await using var fixture = await CreateReadySessionAsync();
        var first = await fixture.Session.PublishClipboardTextAsync("old");
        fixture.Managed.AutoAcknowledgeOffers = false;

        var publication = fixture.Session.PublishClipboardTextAsync("cancelled");
        await fixture.Managed.WaitForOffersAsync(2);
        fixture.Session.CancelClipboardPublication();
        var result = await publication.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.AreEqual(RdpClipboardStatus.Cancelled, result.Status);
        Assert.AreEqual(0UL, result.Revision);
        Assert.AreEqual(RdpClipboardState.Ready, fixture.Session.ClipboardState);

        fixture.Managed.AutoAcknowledgeOffers = true;
        var next = await fixture.Session.PublishClipboardTextAsync("next");
        Assert.IsTrue(next.IsSuccess);
        Assert.AreEqual(first.Revision + 1, next.Revision);
    }

    [TestMethod]
    public async Task TextPublication_DisconnectCompletesThePendingCall()
    {
        await using var fixture = await CreateReadySessionAsync();
        var fault = new TaskCompletionSource<RdpSessionFault>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Session.Faulted += value => fault.TrySetResult(value);
        fixture.Managed.AutoAcknowledgeOffers = false;
        var publication = fixture.Session.PublishClipboardTextAsync("pending");
        await fixture.Managed.WaitForOffersAsync(1);

        fixture.Managed.RaiseClipboard(
            new RdpClipboardEvent(10, 0, 0, Encoding.UTF8.GetBytes("clipboard lost")));
        var result = await publication.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.AreEqual(RdpClipboardStatus.Unavailable, result.Status);
        Assert.IsTrue((await fault.Task.WaitAsync(TimeSpan.FromSeconds(5))).IsClipboard);
        Assert.AreEqual(
            RdpClipboardState.Disconnected,
            fixture.Session.ClipboardState);
    }

    [TestMethod]
    public async Task TextPublication_ConcurrentCallIsBusy()
    {
        await using var fixture = await CreateReadySessionAsync();
        fixture.Managed.AutoAcknowledgeOffers = false;
        var first = fixture.Session.PublishClipboardTextAsync("first");
        await fixture.Managed.WaitForOffersAsync(1);

        var second = await fixture.Session.PublishClipboardTextAsync("second");
        Assert.AreEqual(RdpClipboardStatus.Busy, second.Status);

        fixture.Managed.CompleteOffer();
        Assert.IsTrue(
            (await first.WaitAsync(TimeSpan.FromSeconds(5))).IsSuccess);
        Assert.AreEqual(1, fixture.Managed.OfferedFormats.Count);
    }

    [TestMethod]
    public async Task FilePublication_ReadsCapabilityAtPublishTime()
    {
        using var directory = new TestDirectory();
        var file = Path.Combine(directory.Path, "file.txt");
        await File.WriteAllTextAsync(file, "payload");
        await using var fixture = await CreateReadySessionAsync();
        Assert.IsFalse(fixture.Managed.SupportsFileClipboard);
        Assert.AreEqual(
            RdpClipboardStatus.FormatUnavailable,
            (await fixture.Session.PublishClipboardFilesAsync([file])).Status);

        fixture.Managed.SupportsFileClipboard = true;
        var result = await fixture.Session.PublishClipboardFilesAsync([file])
            .WaitAsync(TimeSpan.FromSeconds(5));

        Assert.IsTrue(result.IsSuccess);
    }

    [TestMethod]
    public async Task FilePublication_IsVisibleToRemoteBeforeAck()
    {
        using var directory = new TestDirectory();
        var file = Path.Combine(directory.Path, "file.txt");
        await File.WriteAllTextAsync(file, "payload");
        await using var fixture = await CreateReadySessionAsync();
        fixture.Managed.SupportsFileClipboard = true;
        fixture.Managed.AutoAcknowledgeOffers = false;

        var publication = fixture.Session.PublishClipboardFilesAsync([file]);
        await fixture.Managed.WaitForOffersAsync(1);
        Assert.IsFalse(publication.IsCompleted);

        fixture.Managed.RaiseClipboard(
            new RdpClipboardEvent(4, RdpClipboardCodec.FileGroupDescriptorW, 0, []));
        await fixture.Managed.WaitForFormatResponsesAsync(1);
        var response = fixture.Managed.FormatResponses.Single();
        Assert.IsTrue(response.Success);
        Assert.IsTrue(response.Data.Length > 4);

        fixture.Managed.CompleteOffer();
        var result = await publication.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(result.IsSuccess);
    }

    [TestMethod]
    public async Task RemoteText_RejectedRequestAllowsNextCopy()
    {
        await using var fixture = await CreateReadySessionAsync();
        var fault = new TaskCompletionSource<RdpSessionFault>(TaskCreationOptions.RunContinuationsAsynchronously);
        var received = new TaskCompletionSource<RdpClipboardText>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Session.Faulted += value => fault.TrySetResult(value);
        fixture.Session.ClipboardTextReceived += value => received.TrySetResult(value);
        var formats = new RdpClipboardEvent(3, 0, 0, Encoding.UTF8.GetBytes($"{RdpClipboardCodec.UnicodeText}\t\n"));
        fixture.Managed.FormatRequestHandler = _ => (false, []);
        fixture.Managed.RaiseClipboard(formats);
        Assert.IsTrue((await fault.Task.WaitAsync(TimeSpan.FromSeconds(5))).IsClipboard);

        fixture.Managed.FormatRequestHandler = _ => (true, RdpClipboardCodec.EncodeText("PS> Get-Date"));
        fixture.Managed.RaiseClipboard(formats);
        Assert.AreEqual("PS> Get-Date", (await received.Task.WaitAsync(TimeSpan.FromSeconds(5))).Text);
    }

    [TestMethod]
    public async Task ReadyAndFormatsAreReplayedToLateClipboardSubscriber()
    {
        var receivedText = new TaskCompletionSource<RdpClipboardText>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = new FakeRdpManagedSessionFactory();
        factory.ConnectHandler = (_, _, _) =>
        {
            var managed = new FakeRdpManagedSession();
            managed.RaiseClipboard(new RdpClipboardEvent(2, 0, 0, []));
            managed.RaiseClipboard(
                new RdpClipboardEvent(
                    3,
                    0,
                    0,
                    Encoding.UTF8.GetBytes(
                        $"{RdpClipboardCodec.UnicodeText}\t\n")));
            return Task.FromResult(factory.CreateConnection(managed));
        };
        await using var fixture = RdpTestFixtures.CreateSession(factory: factory);
        fixture.Session.ClipboardTextReceived += text =>
            receivedText.TrySetResult(text);

        await fixture.StartAndWaitConnectedAsync();

        Assert.AreEqual(RdpClipboardState.Ready, fixture.Session.ClipboardState);
        await fixture.Managed.WaitForFormatRequestsAsync(1);
        Assert.AreEqual(
            RdpClipboardCodec.UnicodeText,
            fixture.Managed.RequestedFormats.Single());
        fixture.Managed.RaiseClipboard(
            new RdpClipboardEvent(
                5,
                1,
                RdpClipboardCodec.UnicodeText,
                RdpClipboardCodec.EncodeText("remote text")));
        var received = await receivedText.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(1UL, received.Generation);
        Assert.AreEqual("remote text", received.Text);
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

    private static async Task<RdpSessionFixture> CreateReadySessionAsync()
    {
        var fixture = await RdpTestFixtures.CreateConnectedSessionAsync();
        fixture.Managed.RaiseClipboard(new RdpClipboardEvent(2, 0, 0, []));
        Assert.AreEqual(RdpClipboardState.Ready, fixture.Session.ClipboardState);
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
