using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.Core.Connections;
using NestDeck.Core.Files;
using NestDeck.Services.Files;
using NestDeck.Transfers;

namespace NestDeck.Services.Tests.Files;

[TestClass]
public sealed class SftpFileOperationsTests
{
    private readonly SftpFileOperations _operations = new(new FileCopier());

    [TestMethod]
    public void Supports_RequiresFileStorageAndPosix()
    {
        Assert.IsTrue(_operations.Supports(new MemorySftpSession()));
        Assert.IsFalse(_operations.Supports(
            new MemorySftpSession { PathStyle = FilePathStyle.Windows }));
        Assert.IsFalse(_operations.Supports(new DirectoryOnlySession()));
        Assert.IsFalse(_operations.Supports(null));
    }

    [TestMethod]
    public async Task DeleteFileAsync_DeletesARegularFileAfterSnapshotChecks()
    {
        var session = CreateSession();
        session.AddFile("/dir/item.bin", [1, 2, 3]);
        var selected = await session.GetEntryAsync("/dir/item.bin", CancellationToken.None);

        await _operations.DeleteFileAsync(
            session,
            "/dir",
            selected!,
            CancellationToken.None);

        Assert.IsFalse(session.Files.ContainsKey("/dir/item.bin"));
        CollectionAssert.AreEqual(new[] { "/dir/item.bin" }, session.DeletedPaths);
    }

    [TestMethod]
    public async Task DeleteFileAsync_RejectsASymbolicLinkWithoutMutation()
    {
        var session = CreateSession();
        session.AddSymbolicLink("/dir/link");
        var link = await session.GetEntryAsync("/dir/link", CancellationToken.None);

        var exception = await Assert.ThrowsExactlyAsync<RemoteFileException>(
            async () => await _operations.DeleteFileAsync(
                session,
                "/dir",
                link!,
                CancellationToken.None));
        Assert.AreEqual(RemoteFileError.Unsupported, exception.Error);

        Assert.AreEqual(0, session.DeletedPaths.Count);
        Assert.AreEqual(0, session.DeletedDirectoryPaths.Count);
    }

    [TestMethod]
    public async Task DeleteFileAsync_RejectsANonChildPathAndChangedMetadata()
    {
        var session = CreateSession();
        session.AddFile("/dir/item.bin", [1, 2, 3]);
        session.AddFile("/other/item.bin", [1, 2, 3]);
        var selected = await session.GetEntryAsync("/dir/item.bin", CancellationToken.None);

        await Assert.ThrowsExactlyAsync<ArgumentException>(
            async () => await _operations.DeleteFileAsync(
                session,
                "/other",
                selected!,
                CancellationToken.None));

        session.SetEntry(selected! with { Size = 4 });
        var changed = await Assert.ThrowsExactlyAsync<RemoteFileException>(
            async () => await _operations.DeleteFileAsync(
                session,
                "/dir",
                selected!,
                CancellationToken.None));
        Assert.AreEqual(RemoteFileError.Conflict, changed.Error);
        Assert.AreEqual(0, session.DeletedPaths.Count);
    }

    [TestMethod]
    public async Task DeleteFileAsync_RejectsAKnownSymbolicLinkAncestor()
    {
        var session = CreateSession();
        session.AddSymbolicLink("/dir/link");
        session.AddDirectory("/dir/link/nested");
        session.AddFile("/dir/link/nested/item.bin", [1]);
        var selected = await session.GetEntryAsync(
            "/dir/link/nested/item.bin",
            CancellationToken.None);

        var exception = await Assert.ThrowsExactlyAsync<RemoteFileException>(
            async () => await _operations.DeleteFileAsync(
                session,
                "/dir/link/nested",
                selected!,
                CancellationToken.None));

        Assert.AreEqual(RemoteFileError.Unsupported, exception.Error);
        Assert.AreEqual(0, session.DeletedPaths.Count);
    }

    [TestMethod]
    public async Task DeleteFileAsync_DoesNotReportSuccessWhenTheCommitIsUnconfirmed()
    {
        var session = CreateSession();
        session.AddFile("/dir/item.bin", [1]);
        var selected = await session.GetEntryAsync("/dir/item.bin", CancellationToken.None);
        session.DeleteExceptionAfterApply = new IOException("The connection was lost.");

        var exception = await Assert.ThrowsExactlyAsync<RemoteFileException>(
            async () => await _operations.DeleteFileAsync(
                session,
                "/dir",
                selected!,
                CancellationToken.None));

        Assert.AreEqual(RemoteFileError.Unconfirmed, exception.Error);
        Assert.IsFalse(session.Files.ContainsKey("/dir/item.bin"));
    }

    [TestMethod]
    public async Task DeleteFileAsync_DoesNotReportSuccessWhenVerificationFails()
    {
        var session = CreateSession();
        session.AddFile("/dir/item.bin", [1]);
        var selected = await session.GetEntryAsync("/dir/item.bin", CancellationToken.None);
        var reads = 0;
        session.EntryRead = path =>
        {
            if (path == "/dir/item.bin" && ++reads == 2)
            {
                throw new IOException("The connection was lost.");
            }
        };

        var exception = await Assert.ThrowsExactlyAsync<RemoteFileException>(
            async () => await _operations.DeleteFileAsync(
                session,
                "/dir",
                selected!,
                CancellationToken.None));

        Assert.AreEqual(RemoteFileError.Unconfirmed, exception.Error);
    }

    [TestMethod]
    public async Task DeleteFileAsync_DoesNotReportSuccessWhenVerificationIsCanceled()
    {
        var session = CreateSession();
        session.AddFile("/dir/item.bin", [1]);
        var selected = await session.GetEntryAsync("/dir/item.bin", CancellationToken.None);
        using var cancellation = new CancellationTokenSource();
        session.DeleteCommitted = cancellation.Cancel;

        var exception = await Assert.ThrowsExactlyAsync<RemoteFileException>(
            async () => await _operations.DeleteFileAsync(
                session,
                "/dir",
                selected!,
                cancellation.Token));

        Assert.AreEqual(RemoteFileError.Unconfirmed, exception.Error);
        Assert.IsFalse(session.Files.ContainsKey("/dir/item.bin"));
    }

    [TestMethod]
    public async Task RenameFileAsync_RenamesOnlyTheLeafInTheCapturedDirectory()
    {
        var session = CreateSession();
        session.AddFile("/dir/item.bin", [1, 2, 3]);
        var selected = await session.GetEntryAsync("/dir/item.bin", CancellationToken.None);

        var renamed = await _operations.RenameFileAsync(
            session,
            "/dir",
            selected!,
            "renamed.bin",
            CancellationToken.None);

        Assert.AreEqual("/dir/renamed.bin", renamed.Path);
        Assert.IsFalse(session.Files.ContainsKey("/dir/item.bin"));
        CollectionAssert.AreEqual(
            new byte[] { 1, 2, 3 },
            session.Files["/dir/renamed.bin"]);
        Assert.AreEqual(1, session.Renames.Count);
        Assert.AreEqual(FilePublishMode.FailIfExists, session.Renames[0].Mode);
    }

    [TestMethod]
    public async Task RenameFileAsync_RejectsAConflictWithoutCallingRename()
    {
        var session = CreateSession();
        session.AddFile("/dir/item.bin", [1]);
        session.AddFile("/dir/existing.bin", [9, 9]);
        var selected = await session.GetEntryAsync("/dir/item.bin", CancellationToken.None);

        var exception = await Assert.ThrowsExactlyAsync<RemoteFileException>(
            async () => await _operations.RenameFileAsync(
                session,
                "/dir",
                selected!,
                "existing.bin",
                CancellationToken.None));

        Assert.AreEqual(RemoteFileError.Conflict, exception.Error);
        CollectionAssert.AreEqual(new byte[] { 9, 9 }, session.Files["/dir/existing.bin"]);
        CollectionAssert.AreEqual(new byte[] { 1 }, session.Files["/dir/item.bin"]);
        Assert.AreEqual(0, session.Renames.Count);
    }

    [TestMethod]
    public async Task RenameFileAsync_RejectsASymbolicLinkTargetWithoutRenaming()
    {
        var session = CreateSession();
        session.AddFile("/dir/item.bin", [1]);
        session.AddSymbolicLink("/dir/existing.bin");
        var selected = await session.GetEntryAsync("/dir/item.bin", CancellationToken.None);

        var exception = await Assert.ThrowsExactlyAsync<RemoteFileException>(
            async () => await _operations.RenameFileAsync(
                session,
                "/dir",
                selected!,
                "existing.bin",
                CancellationToken.None));

        Assert.AreEqual(RemoteFileError.Conflict, exception.Error);
        var target = await session.GetEntryAsync(
            "/dir/existing.bin",
            CancellationToken.None);
        Assert.IsNotNull(target);
        Assert.AreEqual(FileEntryKind.SymbolicLink, target.Kind);
        Assert.AreEqual(0, session.Renames.Count);
        Assert.IsTrue(session.Files.ContainsKey("/dir/item.bin"));
    }

    [TestMethod]
    public async Task RenameFileAsync_RejectsATargetThatAppearsDuringCommit()
    {
        var session = CreateSession();
        session.AddFile("/dir/item.bin", [1]);
        var selected = await session.GetEntryAsync("/dir/item.bin", CancellationToken.None);
        session.TargetAppearsAtCommit = true;

        var exception = await Assert.ThrowsExactlyAsync<RemoteFileException>(
            async () => await _operations.RenameFileAsync(
                session,
                "/dir",
                selected!,
                "renamed.bin",
                CancellationToken.None));

        Assert.AreEqual(RemoteFileError.Conflict, exception.Error);
        CollectionAssert.AreEqual(
            new byte[] { 9, 9 },
            session.Files["/dir/renamed.bin"]);
        Assert.IsTrue(session.Files.ContainsKey("/dir/item.bin"));
    }

    [TestMethod]
    public async Task RenameFileAsync_DoesNotReportSuccessWhenTheCommitIsUnconfirmed()
    {
        var session = CreateSession();
        session.AddFile("/dir/item.bin", [1]);
        var selected = await session.GetEntryAsync("/dir/item.bin", CancellationToken.None);
        session.RenameExceptionAfterApply = new IOException("The connection was lost.");

        var exception = await Assert.ThrowsExactlyAsync<RemoteFileException>(
            async () => await _operations.RenameFileAsync(
                session,
                "/dir",
                selected!,
                "renamed.bin",
                CancellationToken.None));

        Assert.AreEqual(RemoteFileError.Unconfirmed, exception.Error);
        Assert.IsFalse(session.Files.ContainsKey("/dir/item.bin"));
        Assert.IsTrue(session.Files.ContainsKey("/dir/renamed.bin"));
    }

    [TestMethod]
    public async Task RenameFileAsync_DoesNotReportSuccessWhenVerificationIsCanceled()
    {
        var session = CreateSession();
        session.AddFile("/dir/item.bin", [1]);
        var selected = await session.GetEntryAsync("/dir/item.bin", CancellationToken.None);
        using var cancellation = new CancellationTokenSource();
        session.RenameCommitted = cancellation.Cancel;

        var exception = await Assert.ThrowsExactlyAsync<RemoteFileException>(
            async () => await _operations.RenameFileAsync(
                session,
                "/dir",
                selected!,
                "renamed.bin",
                cancellation.Token));

        Assert.AreEqual(RemoteFileError.Unconfirmed, exception.Error);
        Assert.IsFalse(session.Files.ContainsKey("/dir/item.bin"));
        Assert.IsTrue(session.Files.ContainsKey("/dir/renamed.bin"));
    }

    [TestMethod]
    public async Task CopyFileAsync_CopiesVerifiedBytesWithoutTouchingOtherEntries()
    {
        var session = CreateSession();
        session.AddFile("/source/item.bin", [1, 2, 3]);
        session.AddFile("/source/neighbor.bin", [7]);
        session.AddFile("/target/neighbor.bin", [8]);
        var selected = await session.GetEntryAsync("/source/item.bin", CancellationToken.None);

        var result = await _operations.CopyFileAsync(
            session,
            "/source",
            selected!,
            "/target",
            progress: null,
            CancellationToken.None);

        Assert.AreEqual("/target/item.bin", result.DestinationPath);
        Assert.AreEqual(3, result.BytesCopied);
        CollectionAssert.AreEqual(
            new byte[] { 1, 2, 3 },
            session.Files["/target/item.bin"]);
        CollectionAssert.AreEqual(new byte[] { 7 }, session.Files["/source/neighbor.bin"]);
        CollectionAssert.AreEqual(new byte[] { 8 }, session.Files["/target/neighbor.bin"]);
        Assert.AreEqual(1, session.Renames.Count);
        Assert.AreEqual(FilePublishMode.FailIfExists, session.Renames[0].Mode);
    }

    [TestMethod]
    public async Task CopyFileAsync_KeepsTheExistingTargetOnConflict()
    {
        var session = CreateSession();
        session.AddFile("/source/item.bin", [1, 2, 3]);
        session.AddFile("/target/item.bin", [9, 9]);
        var selected = await session.GetEntryAsync("/source/item.bin", CancellationToken.None);

        var exception = await Assert.ThrowsExactlyAsync<FileCopyException>(
            async () => await _operations.CopyFileAsync(
                session,
                "/source",
                selected!,
                "/target",
                progress: null,
                CancellationToken.None));

        Assert.AreEqual(FileCopyFailure.Conflict, exception.Failure);
        CollectionAssert.AreEqual(new byte[] { 9, 9 }, session.Files["/target/item.bin"]);
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, session.Files["/source/item.bin"]);
        Assert.AreEqual(0, session.CreatedPaths.Count);
    }

    [TestMethod]
    public async Task CopyFileAsync_RejectsASymbolicLinkTargetWithoutStaging()
    {
        var session = CreateSession();
        session.AddFile("/source/item.bin", [1, 2, 3]);
        session.AddSymbolicLink("/target/item.bin");
        var selected = await session.GetEntryAsync("/source/item.bin", CancellationToken.None);

        var exception = await Assert.ThrowsExactlyAsync<FileCopyException>(
            async () => await _operations.CopyFileAsync(
                session,
                "/source",
                selected!,
                "/target",
                progress: null,
                CancellationToken.None));

        Assert.AreEqual(FileCopyFailure.Conflict, exception.Failure);
        var target = await session.GetEntryAsync(
            "/target/item.bin",
            CancellationToken.None);
        Assert.IsNotNull(target);
        Assert.AreEqual(FileEntryKind.SymbolicLink, target.Kind);
        Assert.AreEqual(0, session.CreatedPaths.Count);
        Assert.IsTrue(session.Files.ContainsKey("/source/item.bin"));
    }

    [TestMethod]
    public async Task CopyFileAsync_KeepsATargetThatAppearsDuringPublish()
    {
        var session = CreateSession();
        session.AddFile("/source/item.bin", [1, 2, 3]);
        var selected = await session.GetEntryAsync("/source/item.bin", CancellationToken.None);
        session.TargetAppearsAtCommit = true;

        var exception = await Assert.ThrowsExactlyAsync<FileCopyException>(
            async () => await _operations.CopyFileAsync(
                session,
                "/source",
                selected!,
                "/target",
                progress: null,
                CancellationToken.None));

        Assert.AreEqual(FileCopyFailure.Conflict, exception.Failure);
        CollectionAssert.AreEqual(new byte[] { 9, 9 }, session.Files["/target/item.bin"]);
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, session.Files["/source/item.bin"]);
        Assert.IsFalse(session.Files.Keys.Any(static path =>
            path.EndsWith(".part", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task CopyFileAsync_RejectsAKnownSymbolicLinkAncestor()
    {
        var session = CreateSession();
        session.AddSymbolicLink("/source/link");
        session.AddDirectory("/source/link/sub");
        session.AddFile("/source/link/sub/item.bin", [1]);
        var selected = await session.GetEntryAsync(
            "/source/link/sub/item.bin",
            CancellationToken.None);

        var exception = await Assert.ThrowsExactlyAsync<RemoteFileException>(
            async () => await _operations.CopyFileAsync(
                session,
                "/source/link/sub",
                selected!,
                "/target",
                progress: null,
                CancellationToken.None));

        Assert.AreEqual(RemoteFileError.Unsupported, exception.Error);
        Assert.AreEqual(0, session.CreatedPaths.Count);
    }

    [TestMethod]
    public async Task CopyFileAsync_RejectsANonFileSelection()
    {
        var session = CreateSession();
        session.AddDirectory("/source/sub");
        var selected = await session.GetEntryAsync("/source/sub", CancellationToken.None);

        var exception = await Assert.ThrowsExactlyAsync<RemoteFileException>(
            async () => await _operations.CopyFileAsync(
                session,
                "/source",
                selected!,
                "/target",
                progress: null,
                CancellationToken.None));

        Assert.AreEqual(RemoteFileError.Unsupported, exception.Error);
        Assert.AreEqual(0, session.CreatedPaths.Count);
    }

    [TestMethod]
    public async Task DeleteFileAsync_RecursivelyDeletesADirectoryWithoutFollowingLinks()
    {
        var session = CreateSession();
        session.AddDirectory("/dir/tree");
        session.AddFile("/dir/tree/root.txt", [1]);
        session.AddDirectory("/dir/tree/nested");
        session.AddFile("/dir/tree/nested/child.txt", [2]);
        session.AddSymbolicLink("/dir/tree/link");
        session.AddDirectory("/outside");
        session.AddFile("/outside/keep.txt", [3]);
        var selected = await session.GetEntryAsync("/dir/tree", CancellationToken.None);

        await _operations.DeleteFileAsync(
            session,
            "/dir",
            selected!,
            CancellationToken.None);

        Assert.IsFalse(session.Files.ContainsKey("/dir/tree/root.txt"));
        Assert.IsFalse(session.Files.ContainsKey("/dir/tree/nested/child.txt"));
        CollectionAssert.AreEqual(
            new byte[] { 3 },
            session.Files["/outside/keep.txt"]);
        CollectionAssert.Contains(session.DeletedPaths, "/dir/tree/link");
        CollectionAssert.Contains(
            session.DeletedDirectoryPaths,
            "/dir/tree/nested");
        CollectionAssert.Contains(
            session.DeletedDirectoryPaths,
            "/dir/tree");
        CollectionAssert.DoesNotContain(
            session.ListedPaths,
            "/dir/tree/link");
    }

    [TestMethod]
    public async Task DeleteFileAsync_IgnoresChangedDirectorySizeAndTime()
    {
        var session = CreateSession();
        session.AddDirectory("/dir/tree");
        var selected = await session.GetEntryAsync("/dir/tree", CancellationToken.None);
        session.SetEntry(selected! with
        {
            Size = 42,
            LastWriteTimeUtc = DateTimeOffset.UnixEpoch.AddYears(1),
        });

        await _operations.DeleteFileAsync(
            session,
            "/dir",
            selected!,
            CancellationToken.None);

        CollectionAssert.Contains(
            session.DeletedDirectoryPaths,
            "/dir/tree");
    }

    [TestMethod]
    public async Task DeleteFileAsync_DeletesEachNestedDirectoryExactlyOnce()
    {
        var session = CreateSession();
        session.AddDirectory("/dir/tree");
        session.AddDirectory("/dir/tree/level1");
        session.AddDirectory("/dir/tree/level1/level2");
        session.AddDirectory("/dir/tree/empty");
        session.AddFile("/dir/tree/level1/item.txt", [1]);
        var selected = await session.GetEntryAsync("/dir/tree", CancellationToken.None);

        await _operations.DeleteFileAsync(
            session,
            "/dir",
            selected!,
            CancellationToken.None);

        Assert.AreEqual(
            1,
            session.DeletedDirectoryPaths.Count(
                path => path == "/dir/tree/level1/level2"));
        Assert.AreEqual(
            1,
            session.DeletedDirectoryPaths.Count(path => path == "/dir/tree/level1"));
        Assert.AreEqual(
            1,
            session.DeletedDirectoryPaths.Count(path => path == "/dir/tree/empty"));
        Assert.AreEqual(
            1,
            session.DeletedDirectoryPaths.Count(path => path == "/dir/tree"));
    }

    [TestMethod]
    public async Task DeleteFileAsync_PipelinesFourFilesAndReportsEachPath()
    {
        var session = CreateSession();
        session.AddDirectory("/dir/tree");
        foreach (var index in Enumerable.Range(0, 12))
        {
            session.AddFile($"/dir/tree/{index}.txt", [1]);
        }
        session.AddDirectory("/dir/tree/nested");
        session.AddFile("/dir/tree/nested/last.txt", [1]);
        var selected = await session.GetEntryAsync("/dir/tree", CancellationToken.None);
        var active = 0;
        var peak = 0;
        session.BeforeDelete = async (path, token) =>
        {
            var count = Interlocked.Increment(ref active);
            InterlockedMax(ref peak, count);
            await Task.Delay(50, token);
            Interlocked.Decrement(ref active);
        };
        session.DirectoryListed = path => Assert.AreEqual(0, Volatile.Read(ref active));
        var started = new System.Collections.Concurrent.ConcurrentBag<string>();
        var deleted = new System.Collections.Concurrent.ConcurrentBag<string>();
        var elapsed = System.Diagnostics.Stopwatch.StartNew();

        await _operations.DeleteFileAsync(session, "/dir", selected!, CancellationToken.None,
            deleted.Add, started.Add);

        elapsed.Stop();
        Console.WriteLine($"Deleted 13 files and 2 directories in {elapsed.ElapsedMilliseconds} ms with peak {peak} concurrent file requests (50 ms simulated latency per file).");
        Assert.AreEqual(4, peak);
        Assert.AreEqual(15, started.Count);
        Assert.AreEqual(15, deleted.Count);
        CollectionAssert.AreEquivalent(started.ToArray(), deleted.ToArray());
        CollectionAssert.AreEquivalent(session.DeletedPaths.Concat(session.DeletedDirectoryPaths).ToArray(), deleted.ToArray());
        Assert.IsNull(await session.GetEntryAsync("/dir/tree", CancellationToken.None));

        static void InterlockedMax(ref int value, int candidate)
        {
            int current;
            do
            {
                current = Volatile.Read(ref value);
                if (current >= candidate)
                {
                    return;
                }
            }
            while (Interlocked.CompareExchange(ref value, candidate, current) != current);
        }
    }

    [TestMethod]
    public async Task DeleteFileAsync_CancellationDrainsIssuedRequestsWithoutStartingMore()
    {
        var session = CreateSession();
        session.AddDirectory("/dir/tree");
        foreach (var index in Enumerable.Range(0, 8))
        {
            session.AddFile($"/dir/tree/{index}.txt", [1]);
        }
        var selected = await session.GetEntryAsync("/dir/tree", CancellationToken.None);
        var started = 0;
        var issued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.BeforeDelete = async (_, _) =>
        {
            if (Interlocked.Increment(ref started) == 4)
            {
                issued.SetResult();
            }
            await release.Task;
        };
        using var cancellation = new CancellationTokenSource();
        var deletion = _operations.DeleteFileAsync(session, "/dir", selected!, cancellation.Token).AsTask();
        await issued.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();
        Assert.IsFalse(deletion.IsCompleted);
        release.SetResult();
        await Assert.ThrowsExactlyAsync<RemoteFileException>(async () => await deletion.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.AreEqual(4, started);
        Assert.AreEqual(0, session.DeletedPaths.Count);
        Assert.AreEqual(0, session.DeletedDirectoryPaths.Count);
    }

    [TestMethod]
    public async Task DeleteFileAsync_RejectsAnUntrustedChildPathBeforeMutation()
    {
        var session = CreateSession();
        session.AddDirectory("/dir/tree");
        session.AddFile("/dir/tree/keep.txt", [1]);
        session.SetListing(
            "/dir/tree",
            new FileEntry(
                "/dir/escape",
                "escape",
                FileEntryKind.File,
                1,
                DateTimeOffset.UnixEpoch));
        var selected = await session.GetEntryAsync("/dir/tree", CancellationToken.None);

        var exception = await Assert.ThrowsExactlyAsync<RemoteFileException>(
            async () => await _operations.DeleteFileAsync(
                session,
                "/dir",
                selected!,
                CancellationToken.None));

        Assert.AreEqual(RemoteFileError.Unsupported, exception.Error);
        Assert.AreEqual(0, session.DeletedPaths.Count);
        Assert.AreEqual(0, session.DeletedDirectoryPaths.Count);
        Assert.IsTrue(session.Files.ContainsKey("/dir/tree/keep.txt"));
    }

    [TestMethod]
    public async Task DeleteFileAsync_RejectsDuplicateChildrenBeforeMutation()
    {
        var session = CreateSession();
        session.AddDirectory("/dir/tree");
        session.AddFile("/dir/tree/item.txt", [1]);
        var child = (await session.GetEntryAsync(
            "/dir/tree/item.txt",
            CancellationToken.None))!;
        session.SetListing("/dir/tree", child, child);
        var selected = await session.GetEntryAsync("/dir/tree", CancellationToken.None);

        var exception = await Assert.ThrowsExactlyAsync<RemoteFileException>(
            async () => await _operations.DeleteFileAsync(
                session,
                "/dir",
                selected!,
                CancellationToken.None));

        Assert.AreEqual(RemoteFileError.Unsupported, exception.Error);
        Assert.AreEqual(0, session.DeletedPaths.Count);
        Assert.AreEqual(0, session.DeletedDirectoryPaths.Count);
        Assert.IsTrue(session.Files.ContainsKey("/dir/tree/item.txt"));
    }

    [TestMethod]
    public async Task DeleteFileAsync_RejectsAChangedChildKindBeforeMutation()
    {
        var session = CreateSession();
        session.AddDirectory("/dir/tree");
        session.AddDirectory("/dir/tree/item");
        var listed = new FileEntry(
            "/dir/tree/item",
            "item",
            FileEntryKind.File,
            1,
            DateTimeOffset.UnixEpoch);
        session.SetListing("/dir/tree", listed);
        var selected = await session.GetEntryAsync("/dir/tree", CancellationToken.None);

        var exception = await Assert.ThrowsExactlyAsync<RemoteFileException>(
            async () => await _operations.DeleteFileAsync(
                session,
                "/dir",
                selected!,
                CancellationToken.None));

        Assert.AreEqual(RemoteFileError.Conflict, exception.Error);
        Assert.AreEqual(0, session.DeletedPaths.Count);
        Assert.AreEqual(0, session.DeletedDirectoryPaths.Count);
    }

    [TestMethod]
    public async Task DeleteFileAsync_ReportsUnconfirmedAfterOneChildAndCancellation()
    {
        var session = CreateSession();
        session.AddDirectory("/dir/tree");
        session.AddFile("/dir/tree/first.txt", [1]);
        session.AddFile("/dir/tree/second.txt", [2]);
        var first = (await session.GetEntryAsync(
            "/dir/tree/first.txt",
            CancellationToken.None))!;
        var second = (await session.GetEntryAsync(
            "/dir/tree/second.txt",
            CancellationToken.None))!;
        session.SetListing("/dir/tree", first, second);
        var selected = await session.GetEntryAsync("/dir/tree", CancellationToken.None);
        using var cancellation = new CancellationTokenSource();
        session.DeleteCommitted = cancellation.Cancel;

        var exception = await Assert.ThrowsExactlyAsync<RemoteFileException>(
            async () => await _operations.DeleteFileAsync(
                session,
                "/dir",
                selected!,
                cancellation.Token));

        Assert.AreEqual(RemoteFileError.Unconfirmed, exception.Error);
        Assert.IsFalse(session.Files.ContainsKey("/dir/tree/first.txt"));
        Assert.IsTrue(session.Files.ContainsKey("/dir/tree/second.txt"));
        Assert.IsNotNull(await session.GetEntryAsync(
            "/dir/tree",
            CancellationToken.None));
        CollectionAssert.AreEqual(
            new[] { "/dir/tree/first.txt" },
            session.DeletedPaths);
        Assert.AreEqual(0, session.DeletedDirectoryPaths.Count);
    }

    [TestMethod]
    public async Task DeleteFileAsync_ReportsUnconfirmedAfterOneChildAndAChangedSibling()
    {
        var session = CreateSession();
        session.AddDirectory("/dir/tree");
        session.AddFile("/dir/tree/first.txt", [1]);
        session.AddFile("/dir/tree/second.txt", [2]);
        var first = (await session.GetEntryAsync(
            "/dir/tree/first.txt",
            CancellationToken.None))!;
        var second = (await session.GetEntryAsync(
            "/dir/tree/second.txt",
            CancellationToken.None))!;
        session.SetListing("/dir/tree", first, second);
        var selected = await session.GetEntryAsync("/dir/tree", CancellationToken.None);
        session.EntryRead = path =>
        {
            if (path == "/dir/tree/second.txt")
            {
                session.SetEntry(new FileEntry(
                    path,
                    "second.txt",
                    FileEntryKind.Directory,
                    0,
                    DateTimeOffset.UnixEpoch));
            }
        };

        var exception = await Assert.ThrowsExactlyAsync<RemoteFileException>(
            async () => await _operations.DeleteFileAsync(
                session,
                "/dir",
                selected!,
                CancellationToken.None));

        Assert.AreEqual(RemoteFileError.Unconfirmed, exception.Error);
        Assert.IsFalse(session.Files.ContainsKey("/dir/tree/first.txt"));
        Assert.IsNotNull(await session.GetEntryAsync(
            "/dir/tree/second.txt",
            CancellationToken.None));
        Assert.IsNotNull(await session.GetEntryAsync(
            "/dir/tree",
            CancellationToken.None));
        CollectionAssert.AreEqual(
            new[] { "/dir/tree/first.txt" },
            session.DeletedPaths);
        Assert.AreEqual(0, session.DeletedDirectoryPaths.Count);
    }

    [TestMethod]
    public async Task DeleteFileAsync_KeepsZeroMutationCancellationCanceled()
    {
        var session = CreateSession();
        session.AddDirectory("/dir/tree");
        session.AddFile("/dir/tree/first.txt", [1]);
        session.AddFile("/dir/tree/second.txt", [2]);
        var first = (await session.GetEntryAsync(
            "/dir/tree/first.txt",
            CancellationToken.None))!;
        var second = (await session.GetEntryAsync(
            "/dir/tree/second.txt",
            CancellationToken.None))!;
        session.SetListing("/dir/tree", first, second);
        var selected = await session.GetEntryAsync("/dir/tree", CancellationToken.None);
        using var cancellation = new CancellationTokenSource();
        session.DirectoryListed = path =>
        {
            if (path == "/dir/tree")
            {
                cancellation.Cancel();
            }
        };

        await Assert.ThrowsExactlyAsync<OperationCanceledException>(
            async () => await _operations.DeleteFileAsync(
                session,
                "/dir",
                selected!,
                cancellation.Token));

        Assert.IsTrue(session.Files.ContainsKey("/dir/tree/first.txt"));
        Assert.IsTrue(session.Files.ContainsKey("/dir/tree/second.txt"));
        Assert.IsNotNull(await session.GetEntryAsync(
            "/dir/tree",
            CancellationToken.None));
        Assert.AreEqual(0, session.DeletedPaths.Count);
        Assert.AreEqual(0, session.DeletedDirectoryPaths.Count);
    }

    [TestMethod]
    public async Task DeleteFileAsync_DoesNotReportSuccessWhenDirectoryCommitFails()
    {
        var session = CreateSession();
        session.AddDirectory("/dir/tree");
        var selected = await session.GetEntryAsync("/dir/tree", CancellationToken.None);
        session.DeleteDirectoryExceptionAfterApply =
            new IOException("The connection was lost.");

        var exception = await Assert.ThrowsExactlyAsync<RemoteFileException>(
            async () => await _operations.DeleteFileAsync(
                session,
                "/dir",
                selected!,
                CancellationToken.None));

        Assert.AreEqual(RemoteFileError.Unconfirmed, exception.Error);
        Assert.IsNull(await session.GetEntryAsync(
            "/dir/tree",
            CancellationToken.None));
    }

    [TestMethod]
    public async Task DeleteFileAsync_DoesNotReportSuccessWhenDirectoryVerificationIsCanceled()
    {
        var session = CreateSession();
        session.AddDirectory("/dir/tree");
        var selected = await session.GetEntryAsync("/dir/tree", CancellationToken.None);
        using var cancellation = new CancellationTokenSource();
        session.DeleteDirectoryCommitted = cancellation.Cancel;

        var exception = await Assert.ThrowsExactlyAsync<RemoteFileException>(
            async () => await _operations.DeleteFileAsync(
                session,
                "/dir",
                selected!,
                cancellation.Token));

        Assert.AreEqual(RemoteFileError.Unconfirmed, exception.Error);
        Assert.IsNull(await session.GetEntryAsync(
            "/dir/tree",
            CancellationToken.None));
    }

    [TestMethod]
    public async Task RenameFileAsync_RenamesADirectoryWithoutRequiringUnchangedMetadata()
    {
        var session = CreateSession();
        session.AddDirectory("/dir/tree");
        session.AddFile("/dir/tree/item.txt", [1, 2]);
        var selected = await session.GetEntryAsync("/dir/tree", CancellationToken.None);
        session.SetEntry(selected! with
        {
            Size = 42,
            LastWriteTimeUtc = DateTimeOffset.UnixEpoch.AddYears(1),
        });

        var renamed = await _operations.RenameFileAsync(
            session,
            "/dir",
            selected!,
            "renamed",
            CancellationToken.None);

        Assert.AreEqual("/dir/renamed", renamed.Path);
        Assert.AreEqual(FileEntryKind.Directory, renamed.Kind);
        CollectionAssert.AreEqual(
            new byte[] { 1, 2 },
            session.Files["/dir/renamed/item.txt"]);
        Assert.AreEqual(1, session.DirectoryRenames.Count);
        Assert.AreEqual(
            FilePublishMode.FailIfExists,
            session.DirectoryRenames[0].Mode);
    }

    [TestMethod]
    public async Task RenameFileAsync_RejectsAnExistingDirectoryTarget()
    {
        var session = CreateSession();
        session.AddDirectory("/dir/tree");
        session.AddDirectory("/dir/existing");
        var selected = await session.GetEntryAsync("/dir/tree", CancellationToken.None);

        var exception = await Assert.ThrowsExactlyAsync<RemoteFileException>(
            async () => await _operations.RenameFileAsync(
                session,
                "/dir",
                selected!,
                "existing",
                CancellationToken.None));

        Assert.AreEqual(RemoteFileError.Conflict, exception.Error);
        Assert.AreEqual(0, session.DirectoryRenames.Count);
        Assert.IsNotNull(await session.GetEntryAsync(
            "/dir/tree",
            CancellationToken.None));
    }

    [TestMethod]
    public async Task RenameFileAsync_RejectsADirectorySnapshotFromAnotherParent()
    {
        var session = CreateSession();
        session.AddDirectory("/other/tree");
        var selected = await session.GetEntryAsync(
            "/other/tree",
            CancellationToken.None);

        await Assert.ThrowsExactlyAsync<ArgumentException>(
            async () => await _operations.RenameFileAsync(
                session,
                "/dir",
                selected!,
                "renamed",
                CancellationToken.None));

        Assert.AreEqual(0, session.DirectoryRenames.Count);
    }

    [TestMethod]
    public async Task RenameFileAsync_DoesNotReportSuccessWhenDirectoryCommitFails()
    {
        var session = CreateSession();
        session.AddDirectory("/dir/tree");
        var selected = await session.GetEntryAsync("/dir/tree", CancellationToken.None);
        session.RenameDirectoryExceptionAfterApply =
            new IOException("The connection was lost.");

        var exception = await Assert.ThrowsExactlyAsync<RemoteFileException>(
            async () => await _operations.RenameFileAsync(
                session,
                "/dir",
                selected!,
                "renamed",
                CancellationToken.None));

        Assert.AreEqual(RemoteFileError.Unconfirmed, exception.Error);
        Assert.IsNull(await session.GetEntryAsync(
            "/dir/tree",
            CancellationToken.None));
        Assert.IsNotNull(await session.GetEntryAsync(
            "/dir/renamed",
            CancellationToken.None));
    }

    [TestMethod]
    public async Task RenameFileAsync_DoesNotReportSuccessWhenDirectoryVerificationIsCanceled()
    {
        var session = CreateSession();
        session.AddDirectory("/dir/tree");
        var selected = await session.GetEntryAsync("/dir/tree", CancellationToken.None);
        using var cancellation = new CancellationTokenSource();
        session.RenameDirectoryCommitted = cancellation.Cancel;

        var exception = await Assert.ThrowsExactlyAsync<RemoteFileException>(
            async () => await _operations.RenameFileAsync(
                session,
                "/dir",
                selected!,
                "renamed",
                cancellation.Token));

        Assert.AreEqual(RemoteFileError.Unconfirmed, exception.Error);
        Assert.IsNull(await session.GetEntryAsync(
            "/dir/tree",
            CancellationToken.None));
        Assert.IsNotNull(await session.GetEntryAsync(
            "/dir/renamed",
            CancellationToken.None));
    }

    [TestMethod]
    public async Task CreateDirectoryAsync_CreatesAtTheCapturedParentAndReturnsActualEntry()
    {
        var session = CreateSession();

        var created = await _operations.CreateDirectoryAsync(
            session,
            "/dir",
            "new-folder",
            CancellationToken.None);

        Assert.AreEqual("/dir/new-folder", created.Path);
        Assert.AreEqual(FileEntryKind.Directory, created.Kind);
        CollectionAssert.Contains(
            session.CreatedDirectoryPaths,
            "/dir/new-folder");
    }

    [TestMethod]
    public async Task CreateDirectoryAsync_RejectsAnExistingPathWithoutCreating()
    {
        var session = CreateSession();
        session.AddDirectory("/dir/existing");

        var exception = await Assert.ThrowsExactlyAsync<RemoteFileException>(
            async () => await _operations.CreateDirectoryAsync(
                session,
                "/dir",
                "existing",
                CancellationToken.None));

        Assert.AreEqual(RemoteFileError.Conflict, exception.Error);
        Assert.AreEqual(0, session.CreatedDirectoryPaths.Count);
    }

    [TestMethod]
    public async Task CreateDirectoryAsync_DoesNotReportSuccessWhenCommitFailsAfterApply()
    {
        var session = CreateSession();
        session.CreateDirectoryExceptionAfterApply =
            new IOException("The connection was lost.");

        var exception = await Assert.ThrowsExactlyAsync<RemoteFileException>(
            async () => await _operations.CreateDirectoryAsync(
                session,
                "/dir",
                "new-folder",
                CancellationToken.None));

        Assert.AreEqual(RemoteFileError.Unconfirmed, exception.Error);
        Assert.IsNotNull(await session.GetEntryAsync(
            "/dir/new-folder",
            CancellationToken.None));
    }

    [TestMethod]
    public async Task CreateDirectoryAsync_DoesNotReportSuccessWhenVerificationIsCanceled()
    {
        var session = CreateSession();
        using var cancellation = new CancellationTokenSource();
        session.CreateDirectoryCommitted = cancellation.Cancel;

        var exception = await Assert.ThrowsExactlyAsync<RemoteFileException>(
            async () => await _operations.CreateDirectoryAsync(
                session,
                "/dir",
                "new-folder",
                cancellation.Token));

        Assert.AreEqual(RemoteFileError.Unconfirmed, exception.Error);
        Assert.IsNotNull(await session.GetEntryAsync(
            "/dir/new-folder",
            CancellationToken.None));
    }

    [DataTestMethod]
    [DataRow(0x9ED)]
    [DataRow(0x5ED)]
    [DataRow(0x3ED)]
    public async Task SetPermissionsAsync_AppliesSpecialBitsAndReturnsReadback(
        int requestedBits)
    {
        var session = CreateSession();
        session.AddFile("/dir/item.txt", [1]);
        session.SetUnixMode(
            "/dir/item.txt",
            (UnixFileMode)0x1A4,
            userId: 1000,
            groupId: 1001);
        var selected = await session.GetEntryAsync(
            "/dir/item.txt",
            CancellationToken.None);
        var requested = (UnixFileMode)requestedBits;

        var changed = await _operations.SetPermissionsAsync(
            session,
            "/dir",
            selected!,
            requested,
            CancellationToken.None);

        Assert.AreEqual<UnixFileMode?>(requested, changed.UnixMode);
        Assert.AreEqual(1000, changed.UserId);
        Assert.AreEqual(1001, changed.GroupId);
        Assert.AreEqual(1, session.PermissionChanges.Count);
        Assert.AreEqual(requested, session.PermissionChanges[0].Mode);
    }

    [TestMethod]
    public async Task SetPermissionsAsync_ChangesADirectoryMode()
    {
        var session = CreateSession();
        session.AddDirectory("/dir/tree");
        session.SetUnixMode("/dir/tree", (UnixFileMode)0x1ED);
        var selected = await session.GetEntryAsync("/dir/tree", CancellationToken.None);
        var requested = (UnixFileMode)0x1A4;

        var changed = await _operations.SetPermissionsAsync(
            session,
            "/dir",
            selected!,
            requested,
            CancellationToken.None);

        Assert.AreEqual<UnixFileMode?>(requested, changed.UnixMode);
        Assert.AreEqual(FileEntryKind.Directory, changed.Kind);
    }

    [TestMethod]
    public async Task SetPermissionsAsync_RejectsADirectoryModeChangeSinceSelection()
    {
        var session = CreateSession();
        session.AddDirectory("/dir/tree");
        session.SetUnixMode(
            "/dir/tree",
            (UnixFileMode)0x1ED,
            userId: 0,
            groupId: 0);
        var selected = await session.GetEntryAsync("/dir/tree", CancellationToken.None);
        session.SetUnixMode(
            "/dir/tree",
            (UnixFileMode)0x1A4,
            userId: 0,
            groupId: 0);

        var exception = await Assert.ThrowsExactlyAsync<RemoteFileException>(
            async () => await _operations.SetPermissionsAsync(
                session,
                "/dir",
                selected!,
                (UnixFileMode)0x1FF,
                CancellationToken.None));

        Assert.AreEqual(RemoteFileError.Conflict, exception.Error);
        Assert.AreEqual(0, session.PermissionChanges.Count);
        var current = await session.GetEntryAsync("/dir/tree", CancellationToken.None);
        Assert.AreEqual<UnixFileMode?>((UnixFileMode)0x1A4, current!.UnixMode);
        Assert.AreEqual(0, current.UserId);
        Assert.AreEqual(0, current.GroupId);
    }

    [TestMethod]
    public async Task SetPermissionsAsync_RejectsADirectoryOwnerChangeSinceSelection()
    {
        var session = CreateSession();
        session.AddDirectory("/dir/tree");
        session.SetUnixMode(
            "/dir/tree",
            (UnixFileMode)0x1ED,
            userId: 0,
            groupId: 0);
        var selected = await session.GetEntryAsync("/dir/tree", CancellationToken.None);
        session.SetUnixMode(
            "/dir/tree",
            (UnixFileMode)0x1ED,
            userId: 1,
            groupId: 2);

        var exception = await Assert.ThrowsExactlyAsync<RemoteFileException>(
            async () => await _operations.SetPermissionsAsync(
                session,
                "/dir",
                selected!,
                (UnixFileMode)0x1A4,
                CancellationToken.None));

        Assert.AreEqual(RemoteFileError.Conflict, exception.Error);
        Assert.AreEqual(0, session.PermissionChanges.Count);
        var current = await session.GetEntryAsync("/dir/tree", CancellationToken.None);
        Assert.AreEqual(1, current!.UserId);
        Assert.AreEqual(2, current.GroupId);
    }

    [TestMethod]
    public async Task SetPermissionsAsync_RejectsBitsOutsideTwelveBits()
    {
        var session = CreateSession();
        session.AddFile("/dir/item.txt", [1]);
        session.SetUnixMode("/dir/item.txt", (UnixFileMode)0x1A4);
        var selected = await session.GetEntryAsync(
            "/dir/item.txt",
            CancellationToken.None);

        await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(
            async () => await _operations.SetPermissionsAsync(
                session,
                "/dir",
                selected!,
                (UnixFileMode)0x1000,
                CancellationToken.None));
        Assert.AreEqual(0, session.PermissionChanges.Count);
    }

    [TestMethod]
    public async Task SetPermissionsAsync_RejectsSymbolicLinksAndUnknownModes()
    {
        var session = CreateSession();
        session.AddSymbolicLink("/dir/link");
        session.SetUnixMode("/dir/link", (UnixFileMode)0x1A4);
        var link = await session.GetEntryAsync("/dir/link", CancellationToken.None);
        session.AddFile("/dir/item.txt", [1]);
        var unknown = await session.GetEntryAsync(
            "/dir/item.txt",
            CancellationToken.None);

        foreach (var selected in new[] { link!, unknown! })
        {
            var exception = await Assert.ThrowsExactlyAsync<RemoteFileException>(
                async () => await _operations.SetPermissionsAsync(
                    session,
                    "/dir",
                    selected,
                    (UnixFileMode)0x1A4,
                    CancellationToken.None));
            Assert.AreEqual(RemoteFileError.Unsupported, exception.Error);
        }

        Assert.AreEqual(0, session.PermissionChanges.Count);
    }

    [TestMethod]
    public async Task SetPermissionsAsync_DoesNotReportSuccessWhenReadbackDoesNotMatch()
    {
        var session = CreateSession();
        session.AddFile("/dir/item.txt", [1]);
        session.SetUnixMode("/dir/item.txt", (UnixFileMode)0x1A4);
        var selected = await session.GetEntryAsync(
            "/dir/item.txt",
            CancellationToken.None);
        session.PermissionVerificationReturnsOriginal = true;

        var exception = await Assert.ThrowsExactlyAsync<RemoteFileException>(
            async () => await _operations.SetPermissionsAsync(
                session,
                "/dir",
                selected!,
                (UnixFileMode)0x1ED,
                CancellationToken.None));

        Assert.AreEqual(RemoteFileError.Unconfirmed, exception.Error);
        Assert.AreEqual(1, session.PermissionChanges.Count);
    }

    [TestMethod]
    public async Task SetPermissionsAsync_DoesNotReportSuccessWhenCommitFailsAfterApply()
    {
        var session = CreateSession();
        session.AddFile("/dir/item.txt", [1]);
        session.SetUnixMode("/dir/item.txt", (UnixFileMode)0x1A4);
        var selected = await session.GetEntryAsync(
            "/dir/item.txt",
            CancellationToken.None);
        session.PermissionExceptionAfterApply =
            new IOException("The connection was lost.");

        var exception = await Assert.ThrowsExactlyAsync<RemoteFileException>(
            async () => await _operations.SetPermissionsAsync(
                session,
                "/dir",
                selected!,
                (UnixFileMode)0x1ED,
                CancellationToken.None));

        Assert.AreEqual(RemoteFileError.Unconfirmed, exception.Error);
        Assert.AreEqual(1, session.PermissionChanges.Count);
    }

    [TestMethod]
    public async Task SetPermissionsAsync_DoesNotReportSuccessWhenVerificationIsCanceled()
    {
        var session = CreateSession();
        session.AddFile("/dir/item.txt", [1]);
        session.SetUnixMode("/dir/item.txt", (UnixFileMode)0x1A4);
        var selected = await session.GetEntryAsync(
            "/dir/item.txt",
            CancellationToken.None);
        using var cancellation = new CancellationTokenSource();
        session.PermissionCommitted = cancellation.Cancel;

        var exception = await Assert.ThrowsExactlyAsync<RemoteFileException>(
            async () => await _operations.SetPermissionsAsync(
                session,
                "/dir",
                selected!,
                (UnixFileMode)0x1ED,
                cancellation.Token));

        Assert.AreEqual(RemoteFileError.Unconfirmed, exception.Error);
        Assert.AreEqual<UnixFileMode?>(
            (UnixFileMode)0x1ED,
            (await session.GetEntryAsync(
                "/dir/item.txt",
                CancellationToken.None))!.UnixMode);
    }

    private static MemorySftpSession CreateSession()
    {
        var session = new MemorySftpSession();
        session.AddDirectory("/dir");
        session.AddDirectory("/other");
        session.AddDirectory("/source");
        session.AddDirectory("/target");
        return session;
    }

    private sealed class DirectoryOnlySession : ISftpDirectorySession
    {
        public bool IsConnected => true;

        public string WorkingDirectory => "/";

        public ValueTask<IReadOnlyList<FileEntry>> ListAsync(
            string path,
            CancellationToken cancellationToken)
        {
            return ValueTask.FromResult<IReadOnlyList<FileEntry>>([]);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class MemorySftpSession :
        ISftpDirectorySession,
        IFileStorage,
        IFileDirectoryStorage,
        IPosixPermissionStorage
    {
        private static readonly DateTimeOffset Timestamp =
            new(2026, 12, 6, 1, 2, 3, TimeSpan.Zero);

        private readonly Dictionary<string, FileEntry> _entries =
            new(StringComparer.Ordinal);
        private readonly Dictionary<string, IReadOnlyList<FileEntry>> _listOverrides =
            new(StringComparer.Ordinal);
        private readonly Dictionary<string, byte[]> _files =
            new(StringComparer.Ordinal);
        private readonly object _mutationGate = new();

        public MemorySftpSession()
        {
            AddDirectory("/");
        }

        public string DisplayName => "memory";

        public FilePathStyle PathStyle { get; set; } = FilePathStyle.Posix;

        public bool IsConnected { get; set; } = true;

        public string WorkingDirectory => "/";

        public Action<string>? EntryRead { get; set; }

        public Action<string>? DirectoryListed { get; set; }

        public Exception? DeleteExceptionAfterApply { get; set; }

        public Exception? DeleteDirectoryExceptionAfterApply { get; set; }

        public Exception? RenameExceptionAfterApply { get; set; }

        public Exception? RenameDirectoryExceptionAfterApply { get; set; }

        public Exception? CreateDirectoryExceptionAfterApply { get; set; }

        public Exception? PermissionExceptionAfterApply { get; set; }

        public Action? DeleteCommitted { get; set; }

        public Func<string, CancellationToken, Task>? BeforeDelete { get; set; }

        public Action? DeleteDirectoryCommitted { get; set; }

        public Action? RenameCommitted { get; set; }

        public Action? RenameDirectoryCommitted { get; set; }

        public Action? CreateDirectoryCommitted { get; set; }

        public Action? PermissionCommitted { get; set; }

        public bool TargetAppearsAtCommit { get; set; }

        public bool PermissionVerificationReturnsOriginal { get; set; }

        public IReadOnlyDictionary<string, byte[]> Files => _files;

        public List<string> DeletedPaths { get; } = [];

        public List<string> DeletedDirectoryPaths { get; } = [];

        public List<string> CreatedPaths { get; } = [];

        public List<string> CreatedDirectoryPaths { get; } = [];

        public List<string> ListedPaths { get; } = [];

        public List<(string SourcePath, string DestinationPath, FilePublishMode Mode)> Renames { get; } = [];

        public List<(
            string SourcePath,
            string DestinationPath,
            FilePublishMode Mode)> DirectoryRenames { get; } = [];

        public List<(string Path, UnixFileMode Mode)> PermissionChanges { get; } = [];

        public void SetListing(string path, params FileEntry[] entries)
        {
            _listOverrides[path] = entries;
        }

        public void AddDirectory(string path)
        {
            _entries[path] = new FileEntry(
                path,
                GetName(path),
                FileEntryKind.Directory,
                0,
                Timestamp);
        }

        public void AddSymbolicLink(string path)
        {
            _entries[path] = new FileEntry(
                path,
                GetName(path),
                FileEntryKind.SymbolicLink,
                0,
                Timestamp);
        }

        public void AddFile(string path, byte[] contents)
        {
            _files[path] = contents;
            _entries[path] = new FileEntry(
                path,
                GetName(path),
                FileEntryKind.File,
                contents.Length,
                Timestamp);
        }

        public void SetEntry(FileEntry entry)
        {
            _entries[entry.Path] = entry;
            if (entry.Kind != FileEntryKind.File)
            {
                _files.Remove(entry.Path);
            }
        }

        public void SetUnixMode(
            string path,
            UnixFileMode mode,
            int? userId = 1000,
            int? groupId = 1000)
        {
            var entry = _entries[path];
            _entries[path] = entry with
            {
                UnixMode = mode,
                UserId = userId,
                GroupId = groupId,
            };
        }

        public ValueTask<IReadOnlyList<FileEntry>> ListAsync(
            string path,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            IReadOnlyList<FileEntry> listed;
            lock (_mutationGate)
            {
                ListedPaths.Add(path);
                if (_listOverrides.TryGetValue(path, out var overridden))
                {
                    listed = overridden;
                }
                else
                {
                    listed = _entries.Values
                        .Where(entry =>
                            string.Equals(
                                FilePathRules.GetDirectoryName(
                                    entry.Path,
                                    FilePathStyle.Posix),
                                path,
                                StringComparison.Ordinal))
                        .ToArray();
                }
            }

            DirectoryListed?.Invoke(path);
            return ValueTask.FromResult(listed);
        }

        public ValueTask<FileEntry?> GetEntryAsync(
            string path,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            EntryRead?.Invoke(path);
            lock (_mutationGate)
            {
                return ValueTask.FromResult(_entries.GetValueOrDefault(path));
            }
        }

        public ValueTask<Stream> OpenReadAsync(
            string path,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!_files.TryGetValue(path, out var contents))
            {
                throw new RemoteFileException(
                    RemoteFileError.NotFound,
                    "The file does not exist.");
            }

            return ValueTask.FromResult<Stream>(
                new MemoryStream(contents, writable: false));
        }

        public ValueTask EnsureDirectoryAsync(
            string path,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            AddDirectory(path);
            CreatedDirectoryPaths.Add(path);
            CreateDirectoryCommitted?.Invoke();
            if (CreateDirectoryExceptionAfterApply is not null)
            {
                throw CreateDirectoryExceptionAfterApply;
            }

            return ValueTask.CompletedTask;
        }

        public ValueTask<Stream> CreateNewAsync(
            string path,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_entries.ContainsKey(path))
            {
                throw new RemoteFileException(
                    RemoteFileError.Conflict,
                    "The path already exists.");
            }

            _files[path] = [];
            _entries[path] = new FileEntry(
                path,
                GetName(path),
                FileEntryKind.File,
                0,
                Timestamp);
            CreatedPaths.Add(path);
            return ValueTask.FromResult<Stream>(
                new StorageWriteStream(this, path));
        }

        public ValueTask RenameAsync(
            string sourcePath,
            string destinationPath,
            FilePublishMode mode,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Renames.Add((sourcePath, destinationPath, mode));
            if (mode != FilePublishMode.FailIfExists)
            {
                throw new RemoteFileException(
                    RemoteFileError.Unsupported,
                    "Only FailIfExists is supported.");
            }

            if (TargetAppearsAtCommit && !_entries.ContainsKey(destinationPath))
            {
                _files[destinationPath] = [9, 9];
                _entries[destinationPath] = new FileEntry(
                    destinationPath,
                    GetName(destinationPath),
                    FileEntryKind.File,
                    2,
                    Timestamp);
            }

            if (_entries.ContainsKey(destinationPath))
            {
                throw new RemoteFileException(
                    RemoteFileError.Conflict,
                    "The destination exists.");
            }

            if (!_files.Remove(sourcePath, out var contents))
            {
                throw new RemoteFileException(
                    RemoteFileError.NotFound,
                    "The source does not exist.");
            }

            _files[destinationPath] = contents;
            _entries.Remove(sourcePath);
            _entries[destinationPath] = new FileEntry(
                destinationPath,
                GetName(destinationPath),
                FileEntryKind.File,
                contents.Length,
                Timestamp);
            RenameCommitted?.Invoke();
            if (RenameExceptionAfterApply is not null)
            {
                throw RenameExceptionAfterApply;
            }

            return ValueTask.CompletedTask;
        }

        public ValueTask RenameDirectoryAsync(
            string sourcePath,
            string destinationPath,
            FilePublishMode mode,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            DirectoryRenames.Add((sourcePath, destinationPath, mode));
            if (mode != FilePublishMode.FailIfExists)
            {
                throw new RemoteFileException(
                    RemoteFileError.Unsupported,
                    "Only FailIfExists is supported.");
            }

            if (!_entries.TryGetValue(sourcePath, out var source) ||
                source.Kind != FileEntryKind.Directory)
            {
                throw new RemoteFileException(
                    RemoteFileError.NotFound,
                    "The source directory does not exist.");
            }

            if (_entries.ContainsKey(destinationPath))
            {
                throw new RemoteFileException(
                    RemoteFileError.Conflict,
                    "The destination exists.");
            }

            var sourcePrefix = sourcePath + "/";
            foreach (var path in _entries.Keys
                         .Where(path => path.StartsWith(
                             sourcePrefix,
                             StringComparison.Ordinal))
                         .ToArray())
            {
                var destination = destinationPath + path[sourcePath.Length..];
                var entry = _entries[path] with
                {
                    Path = destination,
                    Name = GetName(destination),
                };
                _entries.Remove(path);
                _entries[destination] = entry;
                if (_files.Remove(path, out var contents))
                {
                    _files[destination] = contents;
                }
            }

            _entries.Remove(sourcePath);
            _entries[destinationPath] = source with
            {
                Path = destinationPath,
                Name = GetName(destinationPath),
            };
            RenameDirectoryCommitted?.Invoke();
            if (RenameDirectoryExceptionAfterApply is not null)
            {
                throw RenameDirectoryExceptionAfterApply;
            }

            return ValueTask.CompletedTask;
        }

        public ValueTask DeleteDirectoryAsync(
            string path,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            DeletedDirectoryPaths.Add(path);
            if (!_entries.TryGetValue(path, out var entry) ||
                entry.Kind != FileEntryKind.Directory)
            {
                throw new RemoteFileException(
                    RemoteFileError.NotFound,
                    "The directory does not exist.");
            }

            if (_entries.Keys.Any(candidate =>
                    !string.Equals(candidate, path, StringComparison.Ordinal) &&
                    string.Equals(
                        FilePathRules.GetDirectoryName(
                            candidate,
                            FilePathStyle.Posix),
                        path,
                        StringComparison.Ordinal)))
            {
                throw new RemoteFileException(
                    RemoteFileError.Io,
                    "The directory is not empty.");
            }

            _entries.Remove(path);
            DeleteDirectoryCommitted?.Invoke();
            if (DeleteDirectoryExceptionAfterApply is not null)
            {
                throw DeleteDirectoryExceptionAfterApply;
            }

            return ValueTask.CompletedTask;
        }

        public ValueTask SetPermissionsAsync(
            string path,
            UnixFileMode mode,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!_entries.TryGetValue(path, out var entry) ||
                entry.Kind is not (FileEntryKind.File or FileEntryKind.Directory) ||
                entry.UnixMode is null)
            {
                throw new RemoteFileException(
                    RemoteFileError.NotFound,
                    "The POSIX path does not exist.");
            }

            PermissionChanges.Add((path, mode));
            _entries[path] = PermissionVerificationReturnsOriginal
                ? entry
                : entry with { UnixMode = mode };
            PermissionCommitted?.Invoke();
            if (PermissionExceptionAfterApply is not null)
            {
                throw PermissionExceptionAfterApply;
            }

            return ValueTask.CompletedTask;
        }

        public async ValueTask DeleteFileAsync(
            string path,
            CancellationToken cancellationToken)
        {
            if (BeforeDelete is { } beforeDelete)
            {
                await beforeDelete(path, cancellationToken);
            }
            cancellationToken.ThrowIfCancellationRequested();
            lock (_mutationGate)
            {
                DeletedPaths.Add(path);
                if (!_entries.TryGetValue(path, out var entry) ||
                    entry.Kind is not (FileEntryKind.File or FileEntryKind.SymbolicLink))
                {
                    throw new RemoteFileException(
                        RemoteFileError.NotFound,
                        "The file or link does not exist.");
                }

                _files.Remove(path);
                _entries.Remove(path);
                DeleteCommitted?.Invoke();
                if (DeleteExceptionAfterApply is not null)
                {
                    throw DeleteExceptionAfterApply;
                }
            }
        }

        public ValueTask DisposeAsync()
        {
            IsConnected = false;
            return ValueTask.CompletedTask;
        }

        private void CommitFile(string path, byte[] contents)
        {
            _files[path] = contents;
            _entries[path] = new FileEntry(
                path,
                GetName(path),
                FileEntryKind.File,
                contents.Length,
                Timestamp);
        }

        private static string GetName(string path) =>
            path == "/"
                ? "/"
                : FilePathRules.GetFileName(path, FilePathStyle.Posix);

        private sealed class StorageWriteStream(
            MemorySftpSession session,
            string path) : MemoryStream
        {
            private bool _committed;

            protected override void Dispose(bool disposing)
            {
                if (disposing && !_committed)
                {
                    _committed = true;
                    session.CommitFile(path, ToArray());
                }

                base.Dispose(disposing);
            }

            public override ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
