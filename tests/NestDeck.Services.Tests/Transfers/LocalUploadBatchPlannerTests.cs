using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.Services.Transfers;
using NestDeck.Sftp;
using NestDeck.Transfers;

namespace NestDeck.Services.Tests.Transfers;

[TestClass]
public sealed class LocalUploadBatchPlannerTests
{
    [TestMethod]
    public async Task PlanAsync_PreservesHierarchyEmptyDirectoriesAndParentOrder()
    {
        using var temporary = new TemporaryDirectory();
        var root = temporary.CreateDirectory("folder");
        temporary.CreateDirectory("folder/empty");
        temporary.CreateDirectory("folder/nested");
        var file = temporary.CreateFile("folder/nested/data.bin", [1, 2, 3]);
        var planner = new LocalUploadBatchPlanner(new LocalFileSystem());

        var plan = await planner.PlanAsync([root], CancellationToken.None);

        CollectionAssert.AreEqual(
            new[]
            {
                "folder",
                "folder/empty",
                "folder/nested",
                "folder/nested/data.bin",
            },
            plan.Entries.Select(static entry => entry.RelativePath).ToArray());
        Assert.AreEqual(
            TransferEntryKind.Directory,
            plan.Entries[0].Kind);
        Assert.IsTrue(plan.Entries.Any(
            static entry =>
                entry.RelativePath == "folder/empty" &&
                entry.Kind == TransferEntryKind.Directory));
        var fileEntry = plan.Entries.Single(
            static entry => entry.RelativePath == "folder/nested/data.bin");
        Assert.AreEqual(3, fileEntry.Size);
        Assert.AreEqual(file, fileEntry.SourcePath);
        Assert.IsNotNull(fileEntry.LastWriteTimeUtc);
        Assert.AreEqual(0, plan.Skipped.Count);
    }

    [TestMethod]
    public async Task PlanAsync_SkipsLinksWithoutFollowingThem()
    {
        using var temporary = new TemporaryDirectory();
        var root = temporary.CreateDirectory("folder");
        var target = temporary.CreateDirectory("target");
        temporary.CreateFile("target/hidden.txt", [9, 9]);
        if (!TemporaryDirectory.TryCreateDirectoryLink(
                Path.Combine(root, "linked"),
                target))
        {
            Assert.Inconclusive("This environment cannot create symbolic links without elevation.");
        }

        var planner = new LocalUploadBatchPlanner(new LocalFileSystem());
        var plan = await planner.PlanAsync([root], CancellationToken.None);

        Assert.IsFalse(plan.Entries.Any(
            static entry => entry.RelativePath.Contains("linked", StringComparison.Ordinal)));
        var skipped = plan.Skipped.Single();
        Assert.AreEqual("folder/linked", skipped.RelativePath);
        Assert.AreEqual(LocalUploadSkipReason.SymbolicLink, skipped.Reason);
    }

    [TestMethod]
    public async Task PlanAsync_RejectsDuplicateTargetsRootsAndCancellation()
    {
        using var temporary = new TemporaryDirectory();
        var file = temporary.CreateFile("note.txt", [1, 2, 3]);
        var planner = new LocalUploadBatchPlanner(new LocalFileSystem());

        await Assert.ThrowsExactlyAsync<ArgumentException>(
            async () => await planner.PlanAsync([file, file], CancellationToken.None));
        await Assert.ThrowsExactlyAsync<ArgumentException>(
            async () => await planner.PlanAsync(
                [Path.GetPathRoot(temporary.Path)!],
                CancellationToken.None));

        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(
            async () => await planner.PlanAsync([file], cancellation.Token));
    }

    [TestMethod]
    public async Task PlanAsync_RejectsWindowsDeviceAdsAndExtendedRootsBeforeMetadataRead()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Windows upload roots are validated only on Windows.");
        }

        var planner = new LocalUploadBatchPlanner(new LocalFileSystem());
        foreach (var sourcePath in new[]
                 {
                     @"C:\source\CON.txt",
                     @"C:\source\NUL",
                     @"C:\source\note.txt:secret",
                     @"C:\source\..\note.txt",
                     @"\\?\C:\source",
                     @"\\.\C:\source",
                 })
        {
            await Assert.ThrowsExactlyAsync<ArgumentException>(
                async () => await planner.PlanAsync([sourcePath], CancellationToken.None));
        }
    }

    [TestMethod]
    public async Task PlanAsync_RejectsUncAndFileSystemRootsBeforeMetadataRead()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Windows upload roots are validated only on Windows.");
        }

        var planner = new LocalUploadBatchPlanner(new LocalFileSystem());
        foreach (var sourcePath in new[]
                 {
                     @"\\server\share",
                     @"\\server\share\folder",
                     @"C:\",
                 })
        {
            await Assert.ThrowsExactlyAsync<ArgumentException>(
                async () => await planner.PlanAsync([sourcePath], CancellationToken.None));
        }
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public TemporaryDirectory()
        {
            Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                $"NestDeck.Services.Tests-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public string CreateDirectory(string relativePath)
        {
            var path = System.IO.Path.Combine(
                Path,
                relativePath.Replace('/', System.IO.Path.DirectorySeparatorChar));
            Directory.CreateDirectory(path);
            return path;
        }

        public string CreateFile(string relativePath, byte[] contents)
        {
            var path = System.IO.Path.Combine(
                Path,
                relativePath.Replace('/', System.IO.Path.DirectorySeparatorChar));
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, contents);
            return path;
        }

        public static bool TryCreateDirectoryLink(string linkPath, string targetPath)
        {
            try
            {
                Directory.CreateSymbolicLink(linkPath, targetPath);
                return true;
            }
            catch (UnauthorizedAccessException)
            {
                return false;
            }
            catch (PlatformNotSupportedException)
            {
                return false;
            }
        }

        public void Dispose()
        {
            if (Directory.Exists(Path))
            {
                Directory.Delete(Path, recursive: true);
            }
        }
    }
}
