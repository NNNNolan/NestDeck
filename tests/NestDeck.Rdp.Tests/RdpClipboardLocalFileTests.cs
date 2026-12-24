using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.Rdp;
using NestDeck.Protocols.Rdp;

namespace NestDeck.Rdp.Tests;

[TestClass]
public sealed class RdpClipboardLocalFileTests
{
    [TestMethod]
    public async Task LocalFileWorker_ReturnsSizeAndRangeForThePublishedFile()
    {
        using var directory = new TestDirectory();
        await using var fixture = await CreateReadySessionAsync();
        var path = Path.Combine(directory.Path, "sample.bin");
        await File.WriteAllTextAsync(path, "abc");
        fixture.Managed.SupportsFileClipboard = true;
        var publication = await fixture.Session.PublishClipboardFilesAsync([path])
            .WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(publication.IsSuccess);

        fixture.Managed.RaiseClipboard(
            new RdpClipboardEvent(6, 1, 0, FileRequest(flags: 1, length: 0)));
        await fixture.Managed.WaitForFileResponsesAsync(1);
        var size = fixture.Managed.FileResponses.Single();
        Assert.IsTrue(size.Success);
        Assert.AreEqual(
            3UL,
            BinaryPrimitives.ReadUInt64LittleEndian(size.Data));

        fixture.Managed.RaiseClipboard(
            new RdpClipboardEvent(6, 2, 0, FileRequest(flags: 2, length: 3)));
        await fixture.Managed.WaitForFileResponsesAsync(1);
        var range = fixture.Managed.FileResponses[1];
        Assert.IsTrue(range.Success);
        CollectionAssert.AreEqual("abc"u8.ToArray(), range.Data);
        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
        }

        fixture.Managed.RaiseClipboard(
            new RdpClipboardEvent(6, 3, 0, FileRequest(flags: 2, offset: 2, length: 8)));
        await fixture.Managed.WaitForFileResponsesAsync(1);
        var finalRange = fixture.Managed.FileResponses[2];
        Assert.IsTrue(finalRange.Success);
        CollectionAssert.AreEqual("c"u8.ToArray(), finalRange.Data);
        fixture.Managed.RaiseClipboard(
            new RdpClipboardEvent(6, 4, 0, FileRequest(flags: 2, length: 3)));
        await fixture.Managed.WaitForFileResponsesAsync(1);
        CollectionAssert.AreEqual("abc"u8.ToArray(), fixture.Managed.FileResponses[3].Data);
        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
        }
    }

    [TestMethod]
    public async Task LocalFileWorker_AllowsReplacingThePublishedPathWithoutHoldingItOpen()
    {
        using var directory = new TestDirectory();
        await using var fixture = await CreateReadySessionAsync();
        var path = Path.Combine(directory.Path, "sample.bin");
        var replacement = Path.Combine(directory.Path, "replacement.bin");
        await File.WriteAllTextAsync(path, "abc");
        await File.WriteAllTextAsync(replacement, "xyz");
        File.SetLastWriteTimeUtc(
            replacement,
            File.GetLastWriteTimeUtc(path));
        fixture.Managed.SupportsFileClipboard = true;
        var publication = await fixture.Session.PublishClipboardFilesAsync([path])
            .WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(publication.IsSuccess);

        File.Move(replacement, path, overwrite: true);
        Assert.AreEqual("xyz", await File.ReadAllTextAsync(path));

        fixture.Managed.RaiseClipboard(
            new RdpClipboardEvent(6, 1, 0, FileRequest(flags: 2, length: 3)));
        await fixture.Managed.WaitForFileResponsesAsync(1);
        var range = fixture.Managed.FileResponses.Single();
        Assert.IsTrue(range.Success);
        CollectionAssert.AreEqual("xyz"u8.ToArray(), range.Data);
        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
        }

        await fixture.Session.DisposeAsync();
        if (File.Exists(path))
        {
            File.Delete(path);
        }

        if (File.Exists(replacement))
        {
            File.Delete(replacement);
        }
    }

    [TestMethod]
    public async Task LocalFileWorker_RejectsARequestFromAReplacedPublication()
    {
        using var directory = new TestDirectory();
        await using var fixture = await CreateReadySessionAsync();
        var path = Path.Combine(directory.Path, "sample.bin");
        await File.WriteAllTextAsync(path, "abc");
        fixture.Managed.SupportsFileClipboard = true;
        await fixture.Session.PublishClipboardFilesAsync([path]);
        await fixture.Session.PublishClipboardTextAsync("next");

        fixture.Managed.RaiseClipboard(
            new RdpClipboardEvent(6, 3, 0, FileRequest(flags: 1, length: 0)));
        await fixture.Managed.WaitForFileResponsesAsync(1);

        Assert.IsFalse(fixture.Managed.FileResponses.Single().Success);
    }

    [TestMethod]
    public async Task LocalFileWorker_CancelPublicationClearsTheFileLedger()
    {
        using var directory = new TestDirectory();
        await using var fixture = await CreateReadySessionAsync();
        var path = Path.Combine(directory.Path, "sample.bin");
        await File.WriteAllTextAsync(path, "abc");
        fixture.Managed.SupportsFileClipboard = true;
        fixture.Managed.AutoAcknowledgeOffers = false;

        var publication = fixture.Session.PublishClipboardFilesAsync([path]);
        await fixture.Managed.WaitForOffersAsync(1);
        fixture.Session.CancelClipboardPublication();
        Assert.AreEqual(
            RdpClipboardStatus.Cancelled,
            (await publication.WaitAsync(TimeSpan.FromSeconds(5))).Status);

        fixture.Managed.RaiseClipboard(
            new RdpClipboardEvent(6, 4, 0, FileRequest(flags: 1, length: 0)));
        await fixture.Managed.WaitForFileResponsesAsync(1);

        Assert.IsFalse(fixture.Managed.FileResponses.Single().Success);
    }

    [TestMethod]
    public async Task LocalFileWorker_IgnoresRequestsAfterDispose()
    {
        using var directory = new TestDirectory();
        var fixture = await CreateReadySessionAsync();
        var path = Path.Combine(directory.Path, "sample.bin");
        await File.WriteAllTextAsync(path, "abc");
        fixture.Managed.SupportsFileClipboard = true;
        await fixture.Session.PublishClipboardFilesAsync([path]);
        await fixture.Session.DisposeAsync();
        var before = fixture.Managed.FileResponses.Count;

        fixture.Managed.RaiseClipboard(
            new RdpClipboardEvent(6, 5, 0, FileRequest(flags: 2, length: 3)));
        await Task.Delay(100);

        Assert.AreEqual(before, fixture.Managed.FileResponses.Count);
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
        try
        {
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
        finally
        {
            fileSet.Cancel();
        }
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
            checked((long)RdpClipboardLimits.MaxTotalBytes - 1));
        File.WriteAllBytes(Path.Combine(root, "tail.bin"), [0x01]);
        File.WriteAllBytes(Path.Combine(root, "zero.bin"), []);

        var atLimit = await RdpLocalClipboardFileSet.CreateAsync(
            [root],
            CancellationToken.None);
        try
        {
            var totalBytes = atLimit.Entries
                .Where(entry => !entry.IsDirectory)
                .Aggregate(0UL, (total, entry) => total + entry.Size);

            Assert.AreEqual(RdpClipboardLimits.MaxTotalBytes, totalBytes);
            Assert.IsTrue(atLimit.Entries.Any(entry =>
                entry.IsDirectory &&
                entry.RelativePath == "root\\empty"));
            Assert.IsTrue(atLimit.Entries.Any(entry =>
                entry.RelativePath == "root\\zero.bin" &&
                entry.Size == 0));
        }
        finally
        {
            atLimit.Cancel();
        }

        File.WriteAllBytes(Path.Combine(root, "overflow.bin"), [0x01]);
        Assert.Throws<IOException>(
            () => RdpLocalClipboardFileSet.Create(
                [root],
                CancellationToken.None));
    }

    private static async Task<RdpSessionFixture> CreateReadySessionAsync()
    {
        var fixture = await RdpTestFixtures.CreateConnectedSessionAsync();
        fixture.Managed.RaiseClipboard(new RdpClipboardEvent(2, 0, 0, []));
        return fixture;
    }

    private static byte[] FileRequest(
        uint flags,
        ulong offset = 0,
        uint length = 0)
    {
        var data = new byte[16];
        BinaryPrimitives.WriteUInt32LittleEndian(data, flags);
        BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(4), offset);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(12), length);
        return data;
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
