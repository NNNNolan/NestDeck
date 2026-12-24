using System.Buffers.Binary;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.Rdp;
using NestDeck.Protocols.Rdp;

namespace NestDeck.Rdp.Tests;

[TestClass]
public sealed class RdpClipboardSaveTests
{
    [TestMethod]
    public async Task Save_RecreatesDirectoriesAndReadsKnownAndUnknownFiles()
    {
        using var directory = new TestDirectory();
        await using var fixture =
            await RdpTestFixtures.CreateConnectedSessionAsync();
        var files = await EmitFilesAsync(
            fixture,
            [
                new RdpWireClipboardFile("folder", true, 0),
                new RdpWireClipboardFile("folder\\known.bin", false, 5),
                new RdpWireClipboardFile(
                    "folder\\unknown.bin",
                    false,
                    0,
                    IsSizeKnown: false),
                new RdpWireClipboardFile("empty", true, 0),
                new RdpWireClipboardFile("zero.bin", false, 0)
            ]);
        Assert.IsFalse(files.Files[2].IsSizeKnown);
        fixture.Managed.FileRequestHandler = (_, index, flags, _, _) =>
            (index, flags) switch
            {
                (2, 1) => (1, SizeBytes(5)),
                (1, 2) => (1, "known"u8.ToArray()),
                (2, 2) => (1, "hello"u8.ToArray()),
                _ => (2, [])
            };

        var result = await fixture.Session.SaveClipboardFilesAsync(
                files,
                directory.Path)
            .WaitAsync(TimeSpan.FromSeconds(5));

        Assert.IsTrue(result.IsSuccess);
        Assert.AreEqual(5, result.Items.Count);
        Assert.IsTrue(result.Items.All(item =>
            item.State == RdpClipboardSaveItemState.Saved));
        Assert.IsTrue(Directory.Exists(Path.Combine(directory.Path, "folder")));
        Assert.IsTrue(Directory.Exists(Path.Combine(directory.Path, "empty")));
        CollectionAssert.AreEqual(
            "known"u8.ToArray(),
            File.ReadAllBytes(Path.Combine(
                directory.Path,
                "folder",
                "known.bin")));
        CollectionAssert.AreEqual(
            "hello"u8.ToArray(),
            File.ReadAllBytes(Path.Combine(
                directory.Path,
                "folder",
                "unknown.bin")));
        Assert.AreEqual(
            0,
            new FileInfo(Path.Combine(directory.Path, "zero.bin")).Length);
        CollectionAssert.AreEqual(
            new[] { 2u, 1u, 2u },
            fixture.Managed.FileRequests.Select(request => request.Flags).ToArray());
    }

    [TestMethod]
    public async Task Save_AppliesEachConflictPolicyWithoutPublishingPartialFiles()
    {
        using var directory = new TestDirectory();
        await using var fixture =
            await RdpTestFixtures.CreateConnectedSessionAsync();
        var files = await EmitFilesAsync(
            fixture,
            [new RdpWireClipboardFile("same.txt", false, 4)]);
        fixture.Managed.FileRequestHandler = (_, _, _, _, _) =>
            (1, "new!"u8.ToArray());

        var failDestination = CreateDestination(directory.Path, "fail");
        File.WriteAllText(Path.Combine(failDestination, "same.txt"), "old");
        var fail = await fixture.Session.SaveClipboardFilesAsync(
                files,
                failDestination,
                new RdpClipboardSaveOptions
                {
                    ConflictPolicy = RdpClipboardConflictPolicy.Fail
                })
            .WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(RdpClipboardSaveState.Failed, fail.State);
        Assert.AreEqual(RdpClipboardSaveFailure.Conflict, fail.Items[0].Failure);
        Assert.AreEqual("old", File.ReadAllText(
            Path.Combine(failDestination, "same.txt")));
        Assert.AreEqual(0, GetTemporaryFiles(failDestination).Length);

        var skipDestination = CreateDestination(directory.Path, "skip");
        File.WriteAllText(Path.Combine(skipDestination, "same.txt"), "old");
        var skip = await fixture.Session.SaveClipboardFilesAsync(
                files,
                skipDestination,
                new RdpClipboardSaveOptions
                {
                    ConflictPolicy = RdpClipboardConflictPolicy.Skip
                })
            .WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(RdpClipboardSaveState.Completed, skip.State);
        Assert.AreEqual(RdpClipboardSaveItemState.Skipped, skip.Items[0].State);
        Assert.AreEqual("old", File.ReadAllText(
            Path.Combine(skipDestination, "same.txt")));

        var renameDestination = CreateDestination(directory.Path, "rename");
        File.WriteAllText(Path.Combine(renameDestination, "same.txt"), "old");
        var rename = await fixture.Session.SaveClipboardFilesAsync(
                files,
                renameDestination,
                new RdpClipboardSaveOptions
                {
                    ConflictPolicy = RdpClipboardConflictPolicy.Rename
                })
            .WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(RdpClipboardSaveState.Completed, rename.State);
        Assert.AreEqual("old", File.ReadAllText(
            Path.Combine(renameDestination, "same.txt")));
        Assert.AreEqual(
            "new!",
            File.ReadAllText(Path.Combine(
                renameDestination,
                "same (1).txt")));

        var replaceDestination = CreateDestination(
            directory.Path,
            "replace");
        File.WriteAllText(Path.Combine(replaceDestination, "same.txt"), "old");
        var replace = await fixture.Session.SaveClipboardFilesAsync(
                files,
                replaceDestination,
                new RdpClipboardSaveOptions
                {
                    ConflictPolicy = RdpClipboardConflictPolicy.Replace
                })
            .WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(RdpClipboardSaveState.Completed, replace.State);
        Assert.AreEqual(
            "new!",
            File.ReadAllText(Path.Combine(replaceDestination, "same.txt")));
        Assert.AreEqual(0, GetTemporaryFiles(replaceDestination).Length);
    }

    [TestMethod]
    public async Task Save_CancellationKeepsCompletedFilesAndRemovesTheActiveTemporaryFile()
    {
        using var directory = new TestDirectory();
        await using var fixture =
            await RdpTestFixtures.CreateConnectedSessionAsync();
        var files = await EmitFilesAsync(
            fixture,
            [
                new RdpWireClipboardFile("one.bin", false, 3),
                new RdpWireClipboardFile("two.bin", false, 3)
            ]);
        var secondRequested = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        fixture.Managed.FileRequestHandler = (_, index, flags, _, _) =>
        {
            if (index == 0 && flags == 2)
            {
                return (1, "one"u8.ToArray());
            }

            if (index == 1 && flags == 2)
            {
                secondRequested.TrySetResult();
                release.Wait();
                return (1, "two"u8.ToArray());
            }

            return (2, []);
        };
        using var cancellation = new CancellationTokenSource();

        var save = Task.Run(() => fixture.Session.SaveClipboardFilesAsync(
            files,
            directory.Path,
            cancellationToken: cancellation.Token));
        try
        {
            await secondRequested.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cancellation.Cancel();
        }
        finally
        {
            release.Set();
        }

        var result = await save.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.AreEqual(RdpClipboardSaveState.Canceled, result.State);
        Assert.AreEqual(RdpClipboardSaveItemState.Saved, result.Items[0].State);
        Assert.AreEqual(RdpClipboardSaveItemState.Canceled, result.Items[1].State);
        CollectionAssert.AreEqual(
            "one"u8.ToArray(),
            File.ReadAllBytes(Path.Combine(directory.Path, "one.bin")));
        Assert.IsFalse(File.Exists(Path.Combine(directory.Path, "two.bin")));
        Assert.AreEqual(0, GetTemporaryFiles(directory.Path).Length);
    }

    [TestMethod]
    public async Task Save_FailedNewFormatCancelsTheCapturedGeneration()
    {
        using var directory = new TestDirectory();
        await using var fixture =
            await RdpTestFixtures.CreateConnectedSessionAsync();
        var files = await EmitFilesAsync(
            fixture,
            [new RdpWireClipboardFile("pending.bin", false, 4)]);
        var requested = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        fixture.Managed.FileRequestHandler = (_, _, _, _, _) =>
        {
            requested.TrySetResult();
            release.Wait();
            return (2, []);
        };

        var save = Task.Run(() => fixture.Session.SaveClipboardFilesAsync(
            files,
            directory.Path));
        try
        {
            await requested.Task.WaitAsync(TimeSpan.FromSeconds(5));
            fixture.Managed.RaiseClipboard(new RdpClipboardEvent(3, 0, 0, []));
        }
        finally
        {
            release.Set();
        }

        var result = await save.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.AreEqual(RdpClipboardSaveState.Failed, result.State);
        Assert.AreEqual(RdpClipboardSaveFailure.StaleGeneration, result.Failure);
        Assert.AreEqual(files.Generation + 1, fixture.Session.ClipboardGeneration);
        Assert.IsNull(fixture.Session.ClipboardFiles);
        Assert.IsFalse(File.Exists(Path.Combine(
            directory.Path,
            "pending.bin")));
        Assert.AreEqual(0, GetTemporaryFiles(directory.Path).Length);
    }

    [TestMethod]
    public async Task Save_TimesOutAndCleansTheStagingFile()
    {
        using var directory = new TestDirectory();
        await using var fixture =
            await RdpTestFixtures.CreateConnectedSessionAsync();
        var files = await EmitFilesAsync(
            fixture,
            [new RdpWireClipboardFile("timeout.bin", false, 4)]);

        var result = await fixture.Session.SaveClipboardFilesAsync(
                files,
                directory.Path,
                new RdpClipboardSaveOptions
                {
                    RequestTimeout = TimeSpan.FromMilliseconds(50)
                })
            .WaitAsync(TimeSpan.FromSeconds(5));

        Assert.AreEqual(RdpClipboardSaveState.Failed, result.State);
        Assert.AreEqual(RdpClipboardSaveFailure.Timeout, result.Items[0].Failure);
        Assert.IsFalse(File.Exists(Path.Combine(
            directory.Path,
            "timeout.bin")));
        Assert.AreEqual(0, GetTemporaryFiles(directory.Path).Length);
    }

    [TestMethod]
    public async Task Save_MapsRemoteFailuresWithoutPublishingTheFile()
    {
        using var directory = new TestDirectory();
        await using var fixture =
            await RdpTestFixtures.CreateConnectedSessionAsync();
        var files = await EmitFilesAsync(
            fixture,
            [new RdpWireClipboardFile("rejected.bin", false, 4)]);
        fixture.Managed.FileRequestHandler = (_, _, _, _, _) => (2, []);

        var result = await fixture.Session.SaveClipboardFilesAsync(
                files,
                directory.Path)
            .WaitAsync(TimeSpan.FromSeconds(5));

        Assert.AreEqual(RdpClipboardSaveState.Failed, result.State);
        Assert.AreEqual(
            RdpClipboardSaveFailure.RemoteRejected,
            result.Items[0].Failure);
        Assert.IsFalse(File.Exists(Path.Combine(
            directory.Path,
            "rejected.bin")));
        Assert.AreEqual(0, GetTemporaryFiles(directory.Path).Length);
    }

    [TestMethod]
    public async Task Save_RejectsAnInvalidChunkWithoutPublishingTheFile()
    {
        using var directory = new TestDirectory();
        await using var fixture =
            await RdpTestFixtures.CreateConnectedSessionAsync();
        var files = await EmitFilesAsync(
            fixture,
            [new RdpWireClipboardFile("invalid.bin", false, 2)]);
        fixture.Managed.FileRequestHandler = (_, _, _, _, _) =>
            (1, "bad"u8.ToArray());

        var result = await fixture.Session.SaveClipboardFilesAsync(
                files,
                directory.Path)
            .WaitAsync(TimeSpan.FromSeconds(5));

        Assert.AreEqual(RdpClipboardSaveState.Failed, result.State);
        Assert.IsFalse(File.Exists(Path.Combine(
            directory.Path,
            "invalid.bin")));
        Assert.AreEqual(0, GetTemporaryFiles(directory.Path).Length);
    }

    [TestMethod]
    public async Task Save_ReportsBusyForAConcurrentOperation()
    {
        using var directory = new TestDirectory();
        await using var fixture =
            await RdpTestFixtures.CreateConnectedSessionAsync();
        var files = await EmitFilesAsync(
            fixture,
            [new RdpWireClipboardFile("pending.bin", false, 4)]);
        var requested = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        fixture.Managed.FileRequestHandler = (_, _, _, _, _) =>
        {
            requested.TrySetResult();
            release.Wait();
            return (2, []);
        };
        using var cancellation = new CancellationTokenSource();

        var first = Task.Run(() => fixture.Session.SaveClipboardFilesAsync(
            files,
            directory.Path,
            cancellationToken: cancellation.Token));
        RdpClipboardSaveResult second;
        try
        {
            await requested.Task.WaitAsync(TimeSpan.FromSeconds(5));
            second = await fixture.Session.SaveClipboardFilesAsync(
                files,
                directory.Path);
        }
        finally
        {
            cancellation.Cancel();
            release.Set();
        }

        Assert.AreEqual(RdpClipboardSaveState.Failed, second.State);
        Assert.AreEqual(RdpClipboardSaveFailure.Busy, second.Failure);
        Assert.AreEqual(0, second.Items.Count);

        await first.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [TestMethod]
    public async Task Save_DisconnectCancelsTheActiveOperation()
    {
        using var directory = new TestDirectory();
        await using var fixture =
            await RdpTestFixtures.CreateConnectedSessionAsync();
        var files = await EmitFilesAsync(
            fixture,
            [new RdpWireClipboardFile("pending.bin", false, 4)]);
        var requested = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        fixture.Managed.FileRequestHandler = (_, _, _, _, _) =>
        {
            requested.TrySetResult();
            release.Wait();
            return (2, []);
        };

        var save = Task.Run(() => fixture.Session.SaveClipboardFilesAsync(
            files,
            directory.Path));
        try
        {
            await requested.Task.WaitAsync(TimeSpan.FromSeconds(5));
            fixture.Managed.RaiseClipboard(new RdpClipboardEvent(10, 0, 0, []));
        }
        finally
        {
            release.Set();
        }

        var result = await save.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.AreEqual(RdpClipboardSaveState.Failed, result.State);
        Assert.IsFalse(File.Exists(Path.Combine(
            directory.Path,
            "pending.bin")));
        Assert.AreEqual(0, GetTemporaryFiles(directory.Path).Length);
    }

    [TestMethod]
    public async Task Save_UnknownSizeAboveTheLimitIsRejectedBeforeCreatingAFile()
    {
        using var directory = new TestDirectory();
        await using var fixture =
            await RdpTestFixtures.CreateConnectedSessionAsync();
        var files = await EmitFilesAsync(
            fixture,
            [
                new RdpWireClipboardFile(
                    "large.bin",
                    false,
                    0,
                    IsSizeKnown: false)
            ]);
        fixture.Managed.FileRequestHandler = (_, _, flags, _, _) =>
            flags == 1
                ? ((ushort)1, SizeBytes(RdpClipboardLimits.MaxFileBytes))
                : ((ushort)2, []);

        var result = await fixture.Session.SaveClipboardFilesAsync(
                files,
                directory.Path)
            .WaitAsync(TimeSpan.FromSeconds(5));

        Assert.AreEqual(RdpClipboardSaveState.Failed, result.State);
        Assert.AreEqual(
            RdpClipboardSaveFailure.FileTooLarge,
            result.Items[0].Failure);
        Assert.IsFalse(File.Exists(Path.Combine(
            directory.Path,
            "large.bin")));
        Assert.AreEqual(0, GetTemporaryFiles(directory.Path).Length);
    }

    [TestMethod]
    public async Task Save_RejectsKnownTotalAboveTheLimitBeforeStarting()
    {
        using var directory = new TestDirectory();
        await using var fixture =
            await RdpTestFixtures.CreateConnectedSessionAsync();
        var files = new RdpClipboardFileList(
            1,
            [
                new RdpClipboardFile(
                    0,
                    "large.bin",
                    false,
                    true,
                    RdpClipboardLimits.MaxTotalBytes - 1),
                new RdpClipboardFile(
                    1,
                    "tail.bin",
                    false,
                    true,
                    2)
            ]);
        fixture.Managed.FileRequestHandler = (_, _, _, _, _) =>
            throw new AssertFailedException(
                "An over-limit manifest must not issue a remote request.");

        Assert.Throws<ArgumentException>(
            () => fixture.Session.SaveClipboardFilesAsync(
                files,
                directory.Path));

        Assert.AreEqual(0, fixture.Managed.FileRequests.Count);
        Assert.AreEqual(0, GetTemporaryFiles(directory.Path).Length);
    }

    [TestMethod]
    public async Task Save_AcceptsKnownTotalAtTheLimit()
    {
        using var directory = new TestDirectory();
        await using var fixture =
            await RdpTestFixtures.CreateConnectedSessionAsync();
        var files = await EmitFilesAsync(
            fixture,
            [
                new RdpWireClipboardFile("small.bin", false, 1),
                new RdpWireClipboardFile(
                    "large.bin",
                    false,
                    RdpClipboardLimits.MaxTotalBytes - 1)
            ]);
        File.WriteAllBytes(Path.Combine(directory.Path, "large.bin"), []);
        fixture.Managed.FileRequestHandler = (_, index, flags, _, _) =>
            index == 0 && flags == 2
                ? ((ushort)1, "a"u8.ToArray())
                : ((ushort)2, []);

        var result = await fixture.Session.SaveClipboardFilesAsync(
                files,
                directory.Path,
                new RdpClipboardSaveOptions
                {
                    ConflictPolicy = RdpClipboardConflictPolicy.Skip
                })
            .WaitAsync(TimeSpan.FromSeconds(5));

        Assert.AreEqual(RdpClipboardSaveState.Completed, result.State);
        Assert.AreEqual(RdpClipboardSaveItemState.Saved, result.Items[0].State);
        Assert.AreEqual(RdpClipboardSaveItemState.Skipped, result.Items[1].State);
        Assert.IsFalse(result.Items.Any(item =>
            item.Failure == RdpClipboardSaveFailure.FileTooLarge));
        Assert.IsFalse(fixture.Managed.FileRequests.Any(request =>
            request.Index == 1));
    }

    [TestMethod]
    public void Save_RejectsTraversalBeforeStarting()
    {
        using var directory = new TestDirectory();
        var fixture = RdpTestFixtures.CreateSession();
        try
        {
            var invalid = new[]
            {
                "..\\escape.txt",
                "safe\\..\\escape.txt",
                "C:\\escape.txt",
                "\\\\server\\share\\escape.txt"
            };

            foreach (var path in invalid)
            {
                var files = new RdpClipboardFileList(
                    1,
                    [new RdpClipboardFile(0, path, false, true, 1)]);
                Assert.Throws<ArgumentException>(
                    () => fixture.Session.SaveClipboardFilesAsync(
                        files,
                        directory.Path));
            }
        }
        finally
        {
            fixture.Session.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    private static async Task<RdpClipboardFileList> EmitFilesAsync(
        RdpSessionFixture fixture,
        IReadOnlyList<RdpWireClipboardFile> files)
    {
        fixture.Managed.SupportsFileClipboard = true;
        fixture.Managed.RaiseClipboard(new RdpClipboardEvent(2, 0, 0, []));
        var descriptor = RdpClipboardCodec.EncodeFiles(files);
        fixture.Managed.FormatRequestHandler = format =>
            format == RdpClipboardCodec.FileGroupDescriptorW
                ? (true, descriptor)
                : (false, []);
        var completion = new TaskCompletionSource<RdpClipboardFileList>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        void OnFiles(RdpClipboardFileList value) => completion.TrySetResult(value);
        fixture.Session.ClipboardFilesReceived += OnFiles;
        try
        {
            fixture.Managed.RaiseClipboard(
                new RdpClipboardEvent(
                    3,
                    0,
                    0,
                    Encoding.UTF8.GetBytes(
                        $"{RdpClipboardCodec.FileGroupDescriptorW}\tFileGroupDescriptorW\n" +
                        $"{RdpClipboardCodec.FileContents}\tFileContents\n")));
            return await completion.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            fixture.Session.ClipboardFilesReceived -= OnFiles;
        }
    }

    private static byte[] SizeBytes(ulong value)
    {
        var data = new byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(data, value);
        return data;
    }

    private static string CreateDestination(string root, string name)
    {
        var path = Path.Combine(root, name);
        Directory.CreateDirectory(path);
        return path;
    }

    private static string[] GetTemporaryFiles(string directory) =>
        Directory.GetFiles(
            directory,
            ".remote-clipboard-*.tmp",
            SearchOption.AllDirectories);

    private sealed class TestDirectory : IDisposable
    {
        internal TestDirectory()
        {
            Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                $"remote-rdp-clipboard-save-{Guid.NewGuid():N}");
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
