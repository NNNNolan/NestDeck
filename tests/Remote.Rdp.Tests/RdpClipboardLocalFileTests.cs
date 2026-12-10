using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Remote.Rdp;
using Remote.Rdp.Native;
using Remote.Rdp.Tests.Fakes;

namespace Remote.Rdp.Tests;

[TestClass]
public sealed class RdpClipboardLocalFileTests
{
    [TestMethod]
    public async Task LocalFileWorker_ReturnsSizeAndRangeForTheActiveRevision()
    {
        using var directory = new TestDirectory();
        var fixture = CreateReadySession();
        try
        {
            var path = Path.Combine(directory.Path, "sample.bin");
            File.WriteAllText(path, "abc");
            fixture.Native.ClipboardPublicationRevision = 100;
            fixture.Native.DuringClipboardPublishFiles = revision =>
                fixture.Native.EmitClipboardPublication(
                    revision,
                    (int)RdpNativeStatus.Ok);
            var publication = await fixture.Session.PublishClipboardFilesAsync([path])
                .WaitAsync(TimeSpan.FromSeconds(1));
            var responses =
                new ConcurrentQueue<RdpNativeClipboardLocalFileResponse>();
            fixture.Native.OnLocalFileResponse = responses.Enqueue;

            fixture.Native.EmitClipboardLocalFileRequest(
                new RdpNativeClipboardLocalFileRequest(
                    RdpNativeClipboardContentsKind.Size,
                    StreamId: 1,
                    ListIndex: 0,
                    Generation: publication.Revision,
                    Offset: 0,
                    Length: 0));
            Assert.IsTrue(SpinWait.SpinUntil(
                () => responses.Count >= 1,
                TimeSpan.FromSeconds(1)));
            Assert.IsTrue(responses.TryDequeue(out var size));
            Assert.AreEqual(RdpNativeStatus.Ok, size.Status);
            Assert.AreEqual(3UL, size.FileSize);
            Assert.IsTrue(size.Data.IsEmpty);

            fixture.Native.EmitClipboardLocalFileRequest(
                new RdpNativeClipboardLocalFileRequest(
                    RdpNativeClipboardContentsKind.Range,
                    StreamId: 2,
                    ListIndex: 0,
                    Generation: publication.Revision,
                    Offset: 0,
                    Length: 3));
            Assert.IsTrue(SpinWait.SpinUntil(
                () => responses.Count >= 1,
                TimeSpan.FromSeconds(1)));
            Assert.IsTrue(responses.TryDequeue(out var range));
            Assert.AreEqual(RdpNativeStatus.Ok, range.Status);
            CollectionAssert.AreEqual(
                "abc"u8.ToArray(),
                range.Data.ToArray());
        }
        finally
        {
            await fixture.Session.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task LocalFileWorker_FailsARequestFromAReplacedPublication()
    {
        using var directory = new TestDirectory();
        var fixture = CreateReadySession();
        try
        {
            var path = Path.Combine(directory.Path, "sample.bin");
            File.WriteAllText(path, "abc");
            fixture.Native.ClipboardPublicationRevision = 110;
            fixture.Native.DuringClipboardPublishFiles = revision =>
                fixture.Native.EmitClipboardPublication(
                    revision,
                    (int)RdpNativeStatus.Ok);
            var files = await fixture.Session.PublishClipboardFilesAsync([path])
                .WaitAsync(TimeSpan.FromSeconds(1));

            fixture.Native.ClipboardPublicationRevision = 111;
            fixture.Native.DuringClipboardPublishText = revision =>
                fixture.Native.EmitClipboardPublication(
                    revision,
                    (int)RdpNativeStatus.Ok);
            await fixture.Session.PublishClipboardTextAsync("next")
                .WaitAsync(TimeSpan.FromSeconds(1));

            var responses =
                new ConcurrentQueue<RdpNativeClipboardLocalFileResponse>();
            fixture.Native.OnLocalFileResponse = responses.Enqueue;
            fixture.Native.EmitClipboardLocalFileRequest(
                new RdpNativeClipboardLocalFileRequest(
                    RdpNativeClipboardContentsKind.Size,
                    StreamId: 3,
                    ListIndex: 0,
                    Generation: files.Revision,
                    Offset: 0,
                    Length: 0));

            Assert.IsTrue(SpinWait.SpinUntil(
                () => responses.Count >= 1,
                TimeSpan.FromSeconds(1)));
            Assert.IsTrue(responses.TryDequeue(out var response));
            Assert.AreEqual(
                RdpNativeStatus.ClipboardFormatUnavailable,
                response.Status);
            Assert.AreEqual(files.Revision, response.Generation);
            Assert.AreEqual(3u, response.StreamId);
        }
        finally
        {
            await fixture.Session.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task LocalFileWorker_IgnoresRequestsAfterDispose()
    {
        using var directory = new TestDirectory();
        var fixture = CreateReadySession();
        var path = Path.Combine(directory.Path, "sample.bin");
        File.WriteAllText(path, "abc");
        fixture.Native.ClipboardPublicationRevision = 120;
        fixture.Native.DuringClipboardPublishFiles = revision =>
            fixture.Native.EmitClipboardPublication(
                revision,
                (int)RdpNativeStatus.Ok);
        var publication = await fixture.Session.PublishClipboardFilesAsync([path])
            .WaitAsync(TimeSpan.FromSeconds(1));
        var responses =
            new ConcurrentQueue<RdpNativeClipboardLocalFileResponse>();
        fixture.Native.OnLocalFileResponse = responses.Enqueue;
        await fixture.Session.DisposeAsync();

        fixture.Native.EmitClipboardLocalFileRequest(
            new RdpNativeClipboardLocalFileRequest(
                RdpNativeClipboardContentsKind.Range,
                StreamId: 4,
                ListIndex: 0,
                Generation: publication.Revision,
                Offset: 0,
                Length: 3));

        await Task.Delay(100);
        Assert.AreEqual(0, responses.Count);
    }

    [TestMethod]
    public async Task LocalFileWorker_CancelPublicationClearsTheFileLedger()
    {
        using var directory = new TestDirectory();
        var fixture = CreateReadySession();
        try
        {
            var path = Path.Combine(directory.Path, "sample.bin");
            File.WriteAllText(path, "abc");
            fixture.Native.ClipboardPublicationRevision = 130;
            var publication = fixture.Session.PublishClipboardFilesAsync([path]);
            Assert.IsTrue(SpinWait.SpinUntil(
                () => fixture.Native.ClipboardPublishFilesCalls == 1,
                TimeSpan.FromSeconds(1)));

            fixture.Session.CancelClipboardPublication();
            var result = await publication.WaitAsync(TimeSpan.FromSeconds(1));
            Assert.AreEqual(RdpClipboardStatus.Cancelled, result.Status);

            var responses =
                new ConcurrentQueue<RdpNativeClipboardLocalFileResponse>();
            fixture.Native.OnLocalFileResponse = responses.Enqueue;
            fixture.Native.EmitClipboardLocalFileRequest(
                new RdpNativeClipboardLocalFileRequest(
                    RdpNativeClipboardContentsKind.Size,
                    StreamId: 5,
                    ListIndex: 0,
                    Generation: 130,
                    Offset: 0,
                    Length: 0));

            Assert.IsTrue(SpinWait.SpinUntil(
                () => responses.Count >= 1,
                TimeSpan.FromSeconds(1)));
            Assert.IsTrue(responses.TryDequeue(out var response));
            Assert.AreEqual(
                RdpNativeStatus.ClipboardFormatUnavailable,
                response.Status);
            Assert.AreEqual(130UL, response.Generation);
            Assert.AreEqual(0UL, response.FileSize);
            Assert.IsTrue(response.Data.IsEmpty);
        }
        finally
        {
            await fixture.Session.DisposeAsync();
        }
    }

    [TestMethod]
    public void LocalFiles_RejectUnsafeSelectionPaths()
    {
        using var directory = new TestDirectory();
        var file = Path.Combine(directory.Path, "sample.txt");
        File.WriteAllText(file, "abc");
        var unsafePaths = new[]
        {
            "relative.txt",
            file + ":secret",
            @"\\?\C:\Windows",
            @"\\.\C:\Windows",
            "//?/C:/Windows",
            "//./C:/Windows",
            Path.Combine(directory.Path, $"bad{(char)1}name.txt")
        };

        foreach (var path in unsafePaths)
        {
            Assert.Throws<IOException>(
                () => RdpLocalClipboardFileSet.Create(
                    [path],
                    CancellationToken.None),
                path);
        }

        var rootPaths = new[]
        {
            Path.GetPathRoot(directory.Path)!,
            @"\\server\share"
        };
        foreach (var path in rootPaths)
        {
            Assert.Throws<ArgumentException>(
                () => RdpLocalClipboardFileSet.Create(
                    [path],
                    CancellationToken.None),
                path);
        }
    }

    [TestMethod]
    public async Task LocalFiles_SkipReparsePointEntries()
    {
        using var directory = new TestDirectory();
        var root = Path.Combine(directory.Path, "root");
        var target = Path.Combine(directory.Path, "target");
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(root, "real.txt"), "real");
        File.WriteAllText(Path.Combine(target, "inside.txt"), "inside");
        var outside = Path.Combine(directory.Path, "outside.txt");
        File.WriteAllText(outside, "outside");
        var directoryLink = Path.Combine(root, "link");
        var fileLink = Path.Combine(root, "link.txt");
        try
        {
            Directory.CreateSymbolicLink(directoryLink, target);
            File.CreateSymbolicLink(fileLink, outside);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException)
        {
            Assert.Inconclusive(
                $"Symbolic links are unavailable: {exception.Message}");
            return;
        }

        var fileSet = await RdpLocalClipboardFileSet.CreateAsync(
            [root],
            CancellationToken.None);
        var names = fileSet.Entries
            .Select(entry => entry.RelativePath)
            .ToArray();

        CollectionAssert.Contains(names, "root\\real.txt");
        Assert.IsFalse(
            names.Contains("root\\link", StringComparer.OrdinalIgnoreCase));
        Assert.IsFalse(
            names.Contains(
                "root\\link\\inside.txt",
                StringComparer.OrdinalIgnoreCase));
        Assert.IsFalse(
            names.Contains("root\\link.txt", StringComparer.OrdinalIgnoreCase));
        Assert.Throws<IOException>(
            () => RdpLocalClipboardFileSet.Create(
                [directoryLink],
                CancellationToken.None));
        Assert.Throws<IOException>(
            () => RdpLocalClipboardFileSet.Create(
                [fileLink],
                CancellationToken.None));
    }

    [TestMethod]
    public async Task LocalFiles_RejectAnAlreadyCancelledPlanningToken()
    {
        using var directory = new TestDirectory();
        var file = Path.Combine(directory.Path, "sample.txt");
        File.WriteAllText(file, "abc");
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(
            async () => await RdpLocalClipboardFileSet.CreateAsync(
                [file],
                cancellation.Token));
    }

    [TestMethod]
    public async Task LocalFiles_EnforceTheTotalLimitAcrossSparseFiles()
    {
        using var directory = new TestDirectory();
        var root = Path.Combine(directory.Path, "root");
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(Path.Combine(root, "empty"));
        CreateSparseFile(
            Path.Combine(root, "large.bin"),
            checked((long)RdpNativeConstants.MaxClipboardTotalBytes - 1));
        File.WriteAllBytes(Path.Combine(root, "tail.bin"), [0x01]);
        File.WriteAllBytes(Path.Combine(root, "zero.bin"), []);

        var atLimit = await RdpLocalClipboardFileSet.CreateAsync(
            [root],
            CancellationToken.None);
        var totalBytes = atLimit.Entries
            .Where(entry => !entry.IsDirectory)
            .Aggregate(0UL, (total, entry) => total + entry.Size);

        Assert.AreEqual(
            RdpNativeConstants.MaxClipboardTotalBytes,
            totalBytes);
        Assert.IsTrue(atLimit.Entries.Any(entry =>
            entry.IsDirectory &&
            entry.RelativePath == "root\\empty"));
        Assert.IsTrue(atLimit.Entries.Any(entry =>
            entry.RelativePath == "root\\zero.bin" &&
            entry.Size == 0));

        File.WriteAllBytes(Path.Combine(root, "overflow.bin"), [0x01]);
        Assert.Throws<IOException>(
            () => RdpLocalClipboardFileSet.Create(
                [root],
                CancellationToken.None));
    }

    private const uint FsctlSetSparse = 0x000900C4;

    private static void CreateSparseFile(string path, long length)
    {
        using var stream = new FileStream(
            path,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None);
        if (OperatingSystem.IsWindows() &&
            !DeviceIoControl(
                stream.SafeFileHandle.DangerousGetHandle(),
                FsctlSetSparse,
                0,
                0,
                0,
                0,
                out _,
                0))
        {
            Assert.Inconclusive(
                $"Sparse files are unavailable: {Marshal.GetLastPInvokeError()}.");
        }

        stream.SetLength(length);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(
        nint device,
        uint controlCode,
        nint inputBuffer,
        uint inputSize,
        nint outputBuffer,
        uint outputSize,
        out uint bytesReturned,
        nint overlapped);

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
                $"remote-rdp-clipboard-local-{Guid.NewGuid():N}");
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
