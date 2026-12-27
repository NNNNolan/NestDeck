using System.Collections.Concurrent;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.Core.Connections;
using NestDeck.Core.Files;
using NestDeck.Core.Hosts;
using NestDeck.Core.Security;
using NestDeck.Transfers;

namespace NestDeck.Transfers.Tests;

[TestClass]
public sealed class TransferQueueTests
{
    private static readonly DateTimeOffset Timestamp =
        new(2026, 12, 6, 2, 3, 4, TimeSpan.Zero);

    [TestMethod]
    public async Task RestoreTransfers_ReportsBrokenJournalsAndKeepsIndependentTasks()
    {
        var journal = Directory.CreateTempSubdirectory();
        try
        {
            var broken = Guid.NewGuid();
            var valid = Guid.NewGuid();
            var cycle = Guid.NewGuid();
            void WriteEntry(Guid id, Guid parentId)
            {
                File.WriteAllText(Path.Combine(journal.FullName, $"{id:N}.json"), $$"""
                    {
                      "Version": 1, "Id": "{{id}}", "ParentId": "{{parentId}}", "EntryKind": 1,
                      "SourceHost": { "Name": "host", "Address": "example.org", "Username": "user" },
                      "SourcePath": "/source/item", "DestinationDirectory": "C:\\incoming", "FileName": "item"
                    }
                    """);
            }

            File.WriteAllText(Path.Combine(journal.FullName, $"{broken:N}.json"), "{");
            File.WriteAllText(Path.Combine(journal.FullName, "invalid.json"), "{}");
            WriteEntry(Guid.NewGuid(), broken);
            WriteEntry(cycle, cycle);
            WriteEntry(valid, Guid.NewGuid()); // The completed parent no longer has a journal.
            var leases = new SourceLeaseFactory(CreateSourceStorage());
            await using var queue = new TransferQueue(new FileCopier(), leases.OpenAsync,
                CreateDestinationStorage(), _ => true, journal.FullName);
            Assert.Throws<InvalidDataException>(() => queue.RestoreTransfers(new NoopInteraction()));
            queue.RestoreTransfers(new NoopInteraction());
            Assert.AreEqual(valid, queue.GetTasks().Single().Id);
            Assert.AreEqual(5, journal.GetFiles().Length);
        }
        finally
        {
            journal.Delete(recursive: true);
        }
    }

    [TestMethod]
    public async Task CancelPausedDownload_CleanupDisconnectSurvivesRestartWithoutResumingCopy()
    {
        var source = CreateSourceStorage();
        var contents = new byte[] { 1, 2, 3, 4, 5, 6 };
        source.AddFile("/source/item.bin", contents);
        source.TransferIdentity = "verified-source";
        var destination = CreateDestinationStorage();
        destination.TransferIdentity = "verified-destination";
        destination.AddDirectory(@"C:\incoming");
        var leases = new SourceLeaseFactory(source);
        using var blocking = new BlockingReadStream(contents, 3);
        source.OpenReadStreamFactory = _ => blocking;
        var journal = Path.Combine(Path.GetTempPath(), "NestDeck.Transfers.Tests", Guid.NewGuid().ToString("N"));
        Guid id;
        string? staging;
        try
        {
            await using (var queue = new TransferQueue(new FileCopier(), leases.OpenAsync, destination, _ => true, journal))
            {
                id = queue.EnqueueDownload(CreateRequest(sourceSize: contents.Length)).Id;
                await WaitForConditionAsync(() => queue.GetTasks().Single().BytesTransferred == 3);
                Assert.IsTrue(queue.Pause(id));
                await WaitForIdleAsync(queue);
                staging = queue.GetTasks().Single().StagingPath;
                destination.GetEntryHook = path =>
                {
                    if (path == staging)
                    {
                        throw new RemoteFileException(RemoteFileError.Disconnected, "Checkpoint cleanup disconnected.");
                    }
                };

                Assert.IsTrue(queue.Cancel(id));
                await WaitForIdleAsync(queue);
                var interrupted = queue.GetTasks().Single();
                Assert.IsTrue(interrupted.CancelPending);
                Assert.AreEqual(TransferFailureReason.CleanupFailed, interrupted.FailureReason);
                Assert.AreEqual(0, queue.ClearFinished());
            }

            destination.GetEntryHook = null;
            await using var restored = new TransferQueue(new FileCopier(), leases.OpenAsync, destination, _ => true, journal);
            restored.RestoreTransfers(new NoopInteraction());
            Assert.IsTrue(restored.GetTasks().Single().CancelPending);
            Assert.IsFalse(restored.Resume(id));
            Assert.IsTrue(restored.Cancel(id));
            await WaitForIdleAsync(restored);
            Assert.AreEqual(TransferState.Canceled, restored.GetTasks().Single().State);
            Assert.AreEqual(0, destination.Files.Count);
            Assert.AreEqual(1, leases.OpenCount);
        }
        finally
        {
            if (Directory.Exists(journal))
            {
                Directory.Delete(journal, recursive: true);
            }
        }
    }

    [TestMethod]
    public async Task PausedDownload_RestoresConfirmedPrefixAndResumesAfterQueueRecreation()
    {
        var source = CreateSourceStorage();
        var contents = new byte[] { 1, 2, 3, 4, 5, 6 };
        source.AddFile("/source/item.bin", contents);
        source.TransferIdentity = "verified-source";
        var destination = CreateDestinationStorage();
        destination.TransferIdentity = "verified-destination";
        destination.AddDirectory(@"C:\incoming");
        var leases = new SourceLeaseFactory(source);
        using var blocking = new BlockingReadStream(contents, 3);
        source.OpenReadStreamFactory = _ => blocking;
        var journal = Path.Combine(Path.GetTempPath(), "NestDeck.Transfers.Tests", Guid.NewGuid().ToString("N"));
        Guid id;
        try
        {
            await using (var queue = new TransferQueue(new FileCopier(), leases.OpenAsync, destination, _ => true, journal))
            {
                id = queue.EnqueueDownload(CreateRequest(sourceSize: contents.Length)).Id;
                await WaitForConditionAsync(() => queue.GetTasks().Single().BytesTransferred == 3);
                Assert.IsTrue(queue.Pause(id));
                await WaitForIdleAsync(queue);
                var paused = queue.GetTasks().Single();
                Assert.AreEqual(TransferState.Paused, paused.State);
                Assert.AreEqual(3L, paused.BytesTransferred);
                Assert.IsNotNull(paused.StagingPath);
                CollectionAssert.AreEqual(contents[..3], destination.Files[paused.StagingPath]);
            }

            source.OpenReadStreamFactory = null;
            await using var resumed = new TransferQueue(new FileCopier(), leases.OpenAsync, destination, _ => true, journal);
            resumed.RestoreTransfers(new NoopInteraction());
            Assert.AreEqual(id, resumed.GetTasks().Single().Id);
            Assert.IsTrue(resumed.Resume(id));
            await WaitForIdleAsync(resumed);
            Assert.AreEqual(TransferState.Succeeded, resumed.GetTasks().Single().State);
            CollectionAssert.AreEqual(contents, destination.Files[@"C:\incoming\item.bin"]);
        }
        finally
        {
            if (Directory.Exists(journal))
            {
                Directory.Delete(journal, recursive: true);
            }
        }
    }

    [TestMethod]
    public async Task CheckpointIsDurableBeforeTheNextBlockAndPauseCapturesTheTail()
    {
        const int limit = 8 * 1024 * 1024;
        var contents = new byte[limit + 12];
        var source = CreateSourceStorage();
        source.TransferIdentity = "source";
        source.AddFile("/source/item.bin", contents);
        using var blocked = new BlockingReadStream(contents, limit + 7);
        source.OpenReadStreamFactory = _ => blocked;
        var destination = CreateDestinationStorage();
        destination.TransferIdentity = "destination";
        destination.AddDirectory(@"C:\incoming");
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            await using var queue = new TransferQueue(new FileCopier(), new SourceLeaseFactory(source).OpenAsync,
                destination, _ => true, directory.FullName);
            var id = queue.EnqueueDownload(CreateRequest(sourceSize: contents.Length)).Id;
            await WaitForConditionAsync(() => queue.GetTask(id)?.BytesTransferred == limit + 7);
            long SavedBytes()
            {
                using var entry = System.Text.Json.JsonDocument.Parse(File.ReadAllText(
                    Path.Combine(directory.FullName, $"{id:N}.json")));
                return entry.RootElement.GetProperty("Checkpoint").GetProperty("Bytes").GetInt64();
            }

            var saved = SavedBytes();
            Assert.IsTrue(saved > 0 && saved <= limit + 7);
            Assert.IsFalse(queue.WaitForIdleAsync().IsCompleted);
            Assert.IsTrue(queue.Pause(id));
            await WaitForIdleAsync(queue);
            Assert.AreEqual(limit + 7L, SavedBytes());
            Assert.AreEqual(TransferState.Paused, queue.GetTask(id)!.State);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [TestMethod]
    public async Task CopyCoalescesProgressWithoutAllocatingAfterWarmup()
    {
        var contents = new byte[256];
        var source = CreateSourceStorage();
        source.AddFile("/source/item.bin", contents);
        using var stream = new AllocationProbeStream(contents);
        source.OpenReadStreamFactory = _ => stream;
        var destination = CreateDestinationStorage();
        destination.AddDirectory(@"C:\incoming");
        await using var queue = CreateQueue(destination, new SourceLeaseFactory(source));
        queue.TaskChanged += (_, args) =>
        {
            if (args.IsProgress)
            {
                stream.LastNotification = args.ProgressBytes!.Value;
            }
        };

        queue.EnqueueDownload(CreateRequest(sourceSize: contents.Length));
        await WaitForIdleAsync(queue);
        var result = queue.GetTasks().Single();
        Assert.AreEqual(TransferState.Succeeded, result.State);
        Assert.AreEqual(contents.Length, result.BytesTransferred);
        Assert.IsTrue(stream.LastNotification > 0);
        Assert.AreEqual(contents.Length - 1, stream.MeasuredBlocks);
        Assert.AreEqual(0L, stream.AllocatedBytes);
    }

    [TestMethod]
    public async Task EnqueueDownload_CopiesFileAndDisposesItsLease()
    {
        var source = CreateSourceStorage();
        source.AddFile("/source/item.bin", [1, 2, 3, 4]);
        var destination = CreateDestinationStorage();
        destination.AddDirectory(@"C:\incoming");
        var leases = new SourceLeaseFactory(source);
        await using var queue = CreateQueue(destination, leases);
        var changedIds = new ConcurrentBag<Guid>();
        queue.TaskChanged += (_, args) => changedIds.Add(args.Task.Id);

        var initial = queue.EnqueueDownload(CreateRequest(sourceSize: 4));
        await WaitForIdleAsync(queue);

        var task = queue.GetTasks().Single();
        Assert.AreEqual(initial.Id, task.Id);
        Assert.AreEqual(TransferState.Succeeded, task.State);
        Assert.AreEqual(4, task.BytesTransferred);
        Assert.AreEqual(4, task.TotalBytes);
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3, 4 }, destination.Files[@"C:\incoming\item.bin"]);
        Assert.IsTrue(changedIds.All(id => id == initial.Id));
        Assert.AreEqual(1, leases.OpenCount);
        Assert.AreEqual(1, leases.DisposeCount);
    }

    [TestMethod]
    public async Task EnqueueDownload_RenamesWithoutOverwritingAnExistingTarget()
    {
        var source = CreateSourceStorage();
        source.AddFile("/source/item.bin", [1, 2, 3]);
        var destination = CreateDestinationStorage();
        destination.AddDirectory(@"C:\incoming");
        destination.AddFile(@"C:\incoming\item.bin", [9, 9]);
        var leases = new SourceLeaseFactory(source);
        await using var queue = CreateQueue(destination, leases);

        queue.EnqueueDownload(CreateRequest(
            conflictPolicy: TransferConflictPolicy.Rename));
        await WaitForIdleAsync(queue);

        var task = queue.GetTasks().Single();
        Assert.AreEqual(TransferState.Succeeded, task.State);
        Assert.AreEqual(@"C:\incoming\item (1).bin", task.DestinationPath);
        CollectionAssert.AreEqual(new byte[] { 9, 9 }, destination.Files[@"C:\incoming\item.bin"]);
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, destination.Files[task.DestinationPath]);
    }

    [TestMethod]
    public async Task EnqueueDownload_SkipsAnExistingTargetWithoutOpeningTheSource()
    {
        var source = CreateSourceStorage();
        source.AddFile("/source/item.bin", [1, 2, 3]);
        var destination = CreateDestinationStorage();
        destination.AddDirectory(@"C:\incoming");
        destination.AddFile(@"C:\incoming\item.bin", [9, 9]);
        var leases = new SourceLeaseFactory(source);
        await using var queue = CreateQueue(destination, leases);

        queue.EnqueueDownload(CreateRequest(
            conflictPolicy: TransferConflictPolicy.Skip));
        await WaitForIdleAsync(queue);

        var task = queue.GetTasks().Single();
        Assert.AreEqual(TransferState.Skipped, task.State);
        Assert.AreEqual(0, task.BytesTransferred);
        Assert.AreEqual(0, leases.OpenCount);
        CollectionAssert.AreEqual(new byte[] { 9, 9 }, destination.Files[@"C:\incoming\item.bin"]);
    }

    [TestMethod]
    public async Task EnqueueDownload_ReportsConflictWithoutOpeningTheSource()
    {
        var source = CreateSourceStorage();
        source.AddFile("/source/item.bin", [1, 2, 3]);
        var destination = CreateDestinationStorage();
        destination.AddDirectory(@"C:\incoming");
        destination.AddFile(@"C:\incoming\item.bin", [9, 9]);
        var leases = new SourceLeaseFactory(source);
        await using var queue = CreateQueue(destination, leases);

        queue.EnqueueDownload(CreateRequest());
        await WaitForIdleAsync(queue);

        var task = queue.GetTasks().Single();
        Assert.AreEqual(TransferState.Failed, task.State);
        Assert.AreEqual(TransferFailureReason.Conflict, task.FailureReason);
        Assert.AreEqual(0, leases.OpenCount);
    }

    [TestMethod]
    public async Task ResolveConflict_RenamesTheSameTaskAfterAPublishRace()
    {
        var source = CreateSourceStorage();
        source.AddFile("/source/item.bin", [1, 2, 3]);
        var destination = CreateDestinationStorage();
        destination.AddDirectory(@"C:\incoming");
        destination.TargetAppearsAtPublish = true;
        var leases = new SourceLeaseFactory(source);
        await using var queue = CreateQueue(destination, leases);

        var initial = queue.EnqueueDownload(CreateRequest());
        await WaitForIdleAsync(queue);

        var conflicted = queue.GetTasks().Single();
        Assert.AreEqual(initial.Id, conflicted.Id);
        Assert.AreEqual(TransferState.Failed, conflicted.State);
        Assert.AreEqual(TransferFailureReason.Conflict, conflicted.FailureReason);

        destination.TargetAppearsAtPublish = false;
        Assert.IsTrue(queue.ResolveConflict(initial.Id, TransferConflictPolicy.Rename));
        await WaitForIdleAsync(queue);

        var resolved = queue.GetTasks().Single();
        Assert.AreEqual(initial.Id, resolved.Id);
        Assert.AreEqual(TransferState.Succeeded, resolved.State);
        Assert.AreEqual(@"C:\incoming\item (1).bin", resolved.DestinationPath);
        CollectionAssert.AreEqual(new byte[] { 9, 9 }, destination.Files[@"C:\incoming\item.bin"]);
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, destination.Files[resolved.DestinationPath]);
        Assert.AreEqual(2, leases.OpenCount);
        Assert.AreEqual(2, leases.DisposeCount);
    }

    [TestMethod]
    public async Task ResolveConflict_SkipsTheSameTaskWithoutOpeningTheSource()
    {
        var source = CreateSourceStorage();
        source.AddFile("/source/item.bin", [1, 2, 3]);
        var destination = CreateDestinationStorage();
        destination.AddDirectory(@"C:\incoming");
        destination.AddFile(@"C:\incoming\item.bin", [9, 9]);
        var leases = new SourceLeaseFactory(source);
        await using var queue = CreateQueue(destination, leases);

        var initial = queue.EnqueueDownload(CreateRequest());
        await WaitForIdleAsync(queue);

        Assert.AreEqual(TransferState.Failed, queue.GetTasks().Single().State);
        Assert.IsTrue(destination.RemoveFile(@"C:\incoming\item.bin"));
        Assert.IsTrue(queue.ResolveConflict(initial.Id, TransferConflictPolicy.Skip));
        await WaitForIdleAsync(queue);

        var resolved = queue.GetTasks().Single();
        Assert.AreEqual(initial.Id, resolved.Id);
        Assert.AreEqual(TransferState.Skipped, resolved.State);
        Assert.IsNull(resolved.FailureReason);
        Assert.AreEqual(0, leases.OpenCount);
        Assert.IsFalse(destination.Files.ContainsKey(@"C:\incoming\item.bin"));
    }

    [TestMethod]
    public async Task EnqueueDownload_RenameStopsAtBoundedAttempts()
    {
        var source = CreateSourceStorage();
        source.AddFile("/source/item.bin", [1, 2, 3]);
        var destination = CreateDestinationStorage();
        destination.AddDirectory(@"C:\incoming");
        destination.AddFile(@"C:\incoming\item.bin", [9, 9]);
        for (var index = 1; index <= 100; index++)
        {
            destination.AddFile($@"C:\incoming\item ({index}).bin", [9, 9]);
        }

        var leases = new SourceLeaseFactory(source);
        await using var queue = CreateQueue(destination, leases);

        queue.EnqueueDownload(CreateRequest(
            conflictPolicy: TransferConflictPolicy.Rename));
        await WaitForIdleAsync(queue);

        var task = queue.GetTasks().Single();
        Assert.AreEqual(TransferState.Failed, task.State);
        Assert.AreEqual(TransferFailureReason.Conflict, task.FailureReason);
        Assert.AreEqual(0, leases.OpenCount);
        CollectionAssert.AreEqual(new byte[] { 9, 9 }, destination.Files[@"C:\incoming\item.bin"]);
    }

    [TestMethod]
    public async Task ResolveConflict_RejectsInvalidPoliciesAndIneligibleTasks()
    {
        var source = CreateSourceStorage();
        source.AddFile("/source/item.bin", [1, 2, 3]);
        var destination = CreateDestinationStorage();
        destination.AddDirectory(@"C:\incoming");
        var leases = new SourceLeaseFactory(source);
        await using var queue = CreateQueue(destination, leases);

        var task = queue.EnqueueDownload(CreateRequest());
        await WaitForIdleAsync(queue);

        Assert.IsFalse(queue.ResolveConflict(task.Id, TransferConflictPolicy.Rename));
        Assert.IsFalse(queue.ResolveConflict(Guid.NewGuid(), TransferConflictPolicy.Skip));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(
            () => queue.ResolveConflict(task.Id, TransferConflictPolicy.Fail));
    }

    [TestMethod]
    public async Task Conflict_IsNotResolvableOrClearableUntilLeaseReleaseFinishes()
    {
        var source = CreateSourceStorage();
        source.AddFile("/source/item.bin", [1, 2, 3]);
        var destination = CreateDestinationStorage();
        destination.AddDirectory(@"C:\incoming");
        destination.TargetAppearsAtPublish = true;
        var leases = new SourceLeaseFactory(source);
        await using var queue = CreateQueue(destination, leases);
        var observed = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var resolveWhileUnfinished = true;
        var removeWhileUnfinished = true;
        var clearWhileUnfinished = -1;
        queue.TaskChanged += (_, args) =>
        {
            if (args.Task.State == TransferState.Failed &&
                args.Task.FailureReason == TransferFailureReason.Conflict &&
                !args.Task.IsFinished)
            {
                resolveWhileUnfinished = queue.ResolveConflict(
                    args.Task.Id,
                    TransferConflictPolicy.Rename);
                removeWhileUnfinished = queue.Remove(args.Task.Id);
                clearWhileUnfinished = queue.ClearFinished();
                observed.TrySetResult();
            }
        };

        var initial = queue.EnqueueDownload(CreateRequest());
        await observed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await WaitForIdleAsync(queue);

        var finished = queue.GetTasks().Single();
        Assert.AreEqual(initial.Id, finished.Id);
        Assert.IsTrue(finished.IsFinished);
        Assert.IsFalse(resolveWhileUnfinished);
        Assert.IsFalse(removeWhileUnfinished);
        Assert.AreEqual(0, clearWhileUnfinished);
        Assert.AreEqual(1, leases.DisposeCount);
    }

    [TestMethod]
    public async Task Remove_DeletesOneFinishedTaskAndIgnoresUnknownIds()
    {
        var source = CreateSourceStorage();
        source.AddFile("/source/item.bin", [1, 2, 3]);
        var destination = CreateDestinationStorage();
        destination.AddDirectory(@"C:\incoming");
        var leases = new SourceLeaseFactory(source);
        await using var queue = CreateQueue(destination, leases);
        var removedIds = new ConcurrentBag<Guid>();
        queue.TaskChanged += (_, args) =>
        {
            if (args.Change == TransferChangeKind.Removed)
            {
                removedIds.Add(args.Task.Id);
            }
        };

        var initial = queue.EnqueueDownload(CreateRequest());
        await WaitForIdleAsync(queue);

        Assert.IsTrue(queue.GetTasks().Single().IsFinished);
        Assert.IsFalse(queue.Remove(Guid.NewGuid()));
        Assert.IsTrue(queue.Remove(initial.Id));
        Assert.IsFalse(queue.Remove(initial.Id));
        Assert.AreEqual(0, queue.GetTasks().Count);
        CollectionAssert.AreEqual(new[] { initial.Id }, removedIds.ToArray());
    }

    [TestMethod]
    public async Task EnqueueDownload_PublishUnconfirmedStaysForReviewAndCannotBeCleared()
    {
        var source = CreateSourceStorage();
        source.AddFile("/source/item.bin", [1, 2, 3]);
        var destination = CreateDestinationStorage();
        destination.AddDirectory(@"C:\incoming");
        destination.PublishException = new IOException("The connection was lost.");
        var leases = new SourceLeaseFactory(source);
        await using var queue = CreateQueue(destination, leases);

        var initial = queue.EnqueueDownload(CreateRequest());
        await WaitForIdleAsync(queue);

        var task = queue.GetTasks().Single();
        Assert.AreEqual(initial.Id, task.Id);
        Assert.AreEqual(TransferState.NeedsReview, task.State);
        Assert.AreEqual(TransferFailureReason.PublishUnconfirmed, task.FailureReason);
        Assert.IsNotNull(task.StagingPath);
        Assert.IsTrue(destination.Files.ContainsKey(task.StagingPath!));
        Assert.AreEqual(0, queue.ClearFinished());
        Assert.AreEqual(1, queue.GetTasks().Count);
        Assert.IsFalse(queue.ResolveConflict(initial.Id, TransferConflictPolicy.Rename));
        Assert.IsFalse(queue.Remove(initial.Id));
        Assert.AreEqual(1, leases.DisposeCount);
    }

    [TestMethod]
    public async Task EnqueueDownload_CleanupFailureKeepsStagingForInspection()
    {
        var source = CreateSourceStorage();
        source.AddFile("/source/item.bin", [1, 2, 3]);
        var destination = CreateDestinationStorage();
        destination.AddDirectory(@"C:\incoming");
        destination.TargetAppearsAtPublish = true;
        destination.DeleteException =
            new RemoteFileException(RemoteFileError.Io, "The staging file could not be removed.");
        var leases = new SourceLeaseFactory(source);
        await using var queue = CreateQueue(destination, leases);

        var initial = queue.EnqueueDownload(CreateRequest());
        await WaitForIdleAsync(queue);

        var task = queue.GetTasks().Single();
        Assert.AreEqual(initial.Id, task.Id);
        Assert.AreEqual(TransferState.Failed, task.State);
        Assert.AreEqual(TransferFailureReason.CleanupFailed, task.FailureReason);
        Assert.IsNotNull(task.StagingPath);
        Assert.IsTrue(destination.Files.ContainsKey(task.StagingPath!));
        Assert.IsFalse(queue.ResolveConflict(initial.Id, TransferConflictPolicy.Rename));
    }

    [TestMethod]
    public async Task Cancel_ActiveDownloadCleansStagingAndDisposesTheLease()
    {
        var source = CreateSourceStorage();
        var blocking = new BlockingReadStream([1, 2, 3, 4, 5, 6], firstChunkSize: 3);
        source.AddFile("/source/item.bin", [1, 2, 3, 4, 5, 6]);
        source.OpenReadStreamFactory = _ => blocking;
        var destination = CreateDestinationStorage();
        destination.AddDirectory(@"C:\incoming");
        var leases = new SourceLeaseFactory(source);
        await using var queue = CreateQueue(destination, leases);
        var progress = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        queue.TaskChanged += (_, args) =>
        {
            if (args.Task.BytesTransferred > 0)
            {
                progress.TrySetResult();
            }
        };

        var task = queue.EnqueueDownload(CreateRequest(sourceSize: 6));
        await progress.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.IsTrue(queue.Cancel(task.Id));
        await WaitForIdleAsync(queue);

        var canceled = queue.GetTasks().Single();
        Assert.AreEqual(TransferState.Canceled, canceled.State);
        Assert.IsFalse(destination.Files.ContainsKey(@"C:\incoming\item.bin"));
        Assert.AreEqual(0, destination.Files.Keys.Count(path => path.EndsWith(".part")));
        Assert.AreEqual(1, leases.DisposeCount);
    }

    [TestMethod]
    public async Task Cancel_QueuedTaskCanBeClearedWithoutAffectingTheActiveTask()
    {
        var source = CreateSourceStorage();
        var blocking = new BlockingReadStream([1, 2, 3, 4], firstChunkSize: 2);
        source.AddFile("/source/first.bin", [1, 2, 3, 4]);
        source.AddFile("/source/second.bin", [5, 6]);
        source.OpenReadStreamFactory = path =>
            path == "/source/first.bin" ? blocking : new MemoryStream([5, 6], writable: false);
        var destination = CreateDestinationStorage();
        destination.AddDirectory(@"C:\incoming");
        var leases = new SourceLeaseFactory(source);
        await using var queue = CreateQueue(destination, leases);
        var progress = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        queue.TaskChanged += (_, args) =>
        {
            if (args.Task.BytesTransferred > 0)
            {
                progress.TrySetResult();
            }
        };

        var first = queue.EnqueueDownload(CreateRequest(
            sourcePath: "/source/first.bin",
            fileName: "first.bin",
            sourceSize: 4));
        await progress.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = queue.EnqueueDownload(CreateRequest(
            sourcePath: "/source/second.bin",
            fileName: "second.bin",
            sourceSize: 2));

        Assert.IsTrue(queue.Cancel(second.Id));
        Assert.AreEqual(1, queue.ClearFinished());
        Assert.AreEqual(first.Id, queue.GetTasks().Single().Id);

        blocking.Release();
        await WaitForIdleAsync(queue);
        Assert.AreEqual(TransferState.Succeeded, queue.GetTasks().Single().State);
        Assert.IsFalse(destination.Files.ContainsKey(@"C:\incoming\second.bin"));
    }

    [TestMethod]
    public async Task EnqueueDownload_RejectsSourceSizeChangesAndDoesNotWriteTheTarget()
    {
        var source = CreateSourceStorage();
        source.AddFile("/source/item.bin", [1, 2, 3, 4]);
        var destination = CreateDestinationStorage();
        destination.AddDirectory(@"C:\incoming");
        var leases = new SourceLeaseFactory(source);
        await using var queue = CreateQueue(destination, leases);

        queue.EnqueueDownload(CreateRequest(sourceSize: 3));
        await WaitForIdleAsync(queue);

        var task = queue.GetTasks().Single();
        Assert.AreEqual(TransferState.Failed, task.State);
        Assert.AreEqual(TransferFailureReason.SourceChanged, task.FailureReason);
        Assert.IsFalse(destination.Files.ContainsKey(@"C:\incoming\item.bin"));
    }

    [TestMethod]
    public async Task EnqueueDownload_RejectsASelectedSourceVersionWithANewerMtime()
    {
        var source = CreateSourceStorage();
        source.AddFile("/source/item.bin", [1, 2, 3]);
        var destination = CreateDestinationStorage();
        destination.AddDirectory(@"C:\incoming");
        var leases = new SourceLeaseFactory(source);
        await using var queue = CreateQueue(destination, leases);

        queue.EnqueueDownload(CreateRequest(
            sourceLastWriteTimeUtc: Timestamp.AddSeconds(1)));
        await WaitForIdleAsync(queue);

        var task = queue.GetTasks().Single();
        Assert.AreEqual(TransferState.Failed, task.State);
        Assert.AreEqual(TransferFailureReason.SourceChanged, task.FailureReason);
        Assert.IsFalse(destination.Files.ContainsKey(@"C:\incoming\item.bin"));
    }

    [TestMethod]
    public async Task EnqueueDownload_RejectsUnavailableLocalPublish()
    {
        var source = CreateSourceStorage();
        source.AddFile("/source/item.bin", [1, 2, 3]);
        var destination = CreateDestinationStorage();
        destination.AddDirectory(@"C:\incoming");
        var leases = new SourceLeaseFactory(source);
        await using var queue = new TransferQueue(
            new FileCopier(),
            leases.OpenAsync,
            destination,
            static _ => false);

        Assert.IsFalse(queue.CanDownload);
        var exception = Assert.ThrowsExactly<RemoteFileException>(
            () => queue.EnqueueDownload(CreateRequest()));

        Assert.AreEqual(RemoteFileError.Unsupported, exception.Error);
        Assert.AreEqual(0, queue.GetTasks().Count);
        Assert.AreEqual(0, leases.OpenCount);
    }

    [TestMethod]
    public async Task EnqueueUploadBatch_RejectsUnavailableLocalSourceReads()
    {
        var local = CreateDestinationStorage();
        local.AddFile(@"C:\source\note.txt", [1, 2, 3]);
        var remote = CreateSourceStorage();
        remote.AddDirectory("/incoming");
        var leases = new SourceLeaseFactory(remote);
        await using var queue = new TransferQueue(
            new FileCopier(),
            leases.OpenAsync,
            local,
            static _ => false);

        Assert.IsFalse(queue.CanUpload);
        var exception = Assert.ThrowsExactly<RemoteFileException>(
            () => queue.EnqueueUploadBatch(
                CreateUploadRequest(
                [
                    new TransferUploadEntry(
                        @"C:\source\note.txt",
                        "note.txt",
                        TransferEntryKind.File,
                        3,
                        Timestamp),
                ])));

        Assert.AreEqual(RemoteFileError.Unsupported, exception.Error);
        Assert.AreEqual(0, leases.OpenCount);
        Assert.AreEqual(0, queue.GetTasks().Count);
    }

    [TestMethod]
    public async Task FailedSubscriber_DoesNotAffectTheTransferOrLeaseRelease()
    {
        var source = CreateSourceStorage();
        source.AddFile("/source/item.bin", [1, 2, 3]);
        var destination = CreateDestinationStorage();
        destination.AddDirectory(@"C:\incoming");
        var leases = new SourceLeaseFactory(source);
        await using var queue = CreateQueue(destination, leases);
        queue.TaskChanged += static (_, _) =>
            throw new InvalidOperationException("The subscriber failed.");

        queue.EnqueueDownload(CreateRequest());
        await WaitForIdleAsync(queue);

        var task = queue.GetTasks().Single();
        Assert.AreEqual(TransferState.Succeeded, task.State);
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, destination.Files[@"C:\incoming\item.bin"]);
        Assert.AreEqual(1, leases.DisposeCount);
    }

    [TestMethod]
    public async Task ReleaseFailure_IsRecordedAfterVerifiedSuccess()
    {
        var source = CreateSourceStorage();
        source.AddFile("/source/item.bin", [1, 2, 3]);
        var destination = CreateDestinationStorage();
        destination.AddDirectory(@"C:\incoming");
        var leases = new SourceLeaseFactory(source)
        {
            ReleaseException = new IOException("The session could not be released."),
        };
        await using var queue = CreateQueue(destination, leases);

        queue.EnqueueDownload(CreateRequest());
        await WaitForIdleAsync(queue);

        var task = queue.GetTasks().Single();
        Assert.AreEqual(TransferState.Succeeded, task.State);
        Assert.AreEqual(TransferFailureReason.StorageReleaseFailed, task.FailureReason);
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, destination.Files[@"C:\incoming\item.bin"]);
        Assert.AreEqual(1, leases.DisposeCount);
        Assert.AreEqual(1, queue.ClearFinished());
    }

    [TestMethod]
    public async Task DisposeAsync_CancelsAndWaitsForTheActiveTransfer()
    {
        var source = CreateSourceStorage();
        var blocking = new BlockingReadStream([1, 2, 3, 4], firstChunkSize: 2);
        source.AddFile("/source/item.bin", [1, 2, 3, 4]);
        source.OpenReadStreamFactory = _ => blocking;
        var destination = CreateDestinationStorage();
        destination.AddDirectory(@"C:\incoming");
        var leases = new SourceLeaseFactory(source);
        var queue = CreateQueue(destination, leases);
        var canceled = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        queue.TaskChanged += (_, args) =>
        {
            if (args.Task.State == TransferState.Canceled)
            {
                canceled.TrySetResult();
            }
        };

        queue.EnqueueDownload(CreateRequest(sourceSize: 4));
        await WaitForConditionAsync(() => queue.GetTasks().Single().BytesTransferred > 0);

        await queue.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        await canceled.Task.WaitAsync(TimeSpan.FromSeconds(1));

        Assert.AreEqual(1, leases.DisposeCount);
        Assert.IsFalse(destination.Files.ContainsKey(@"C:\incoming\item.bin"));
        Assert.AreEqual(0, destination.Files.Keys.Count(path => path.EndsWith(".part")));
    }

    [TestMethod]
    public async Task EnqueueUploadBatch_CreatesEmptyDirectoriesAndCopiesFilesInOrder()
    {
        var local = CreateDestinationStorage();
        local.AddDirectory(@"C:\source\folder");
        local.AddDirectory(@"C:\source\folder\empty");
        local.AddFile(@"C:\source\folder\note.txt", [1, 2, 3]);
        var remote = CreateSourceStorage();
        remote.AddDirectory("/incoming");
        var leases = new SourceLeaseFactory(remote);
        await using var queue = CreateQueue(local, leases);

        var snapshots = queue.EnqueueUploadBatch(
            CreateUploadRequest(
            [
                new TransferUploadEntry(
                    @"C:\source\folder",
                    "folder",
                    TransferEntryKind.Directory,
                    0,
                    null),
                new TransferUploadEntry(
                    @"C:\source\folder\empty",
                    "folder/empty",
                    TransferEntryKind.Directory,
                    0,
                    null),
                new TransferUploadEntry(
                    @"C:\source\folder\note.txt",
                    "folder/note.txt",
                    TransferEntryKind.File,
                    3,
                    Timestamp),
            ]));
        await WaitForIdleAsync(queue);

        Assert.AreEqual(3, snapshots.Count);
        Assert.IsTrue(snapshots.All(
            static snapshot => snapshot.Direction == TransferDirection.Upload));
        Assert.IsTrue(queue.GetTasks().All(static task => task.State == TransferState.Succeeded));
        Assert.IsTrue(remote.HasDirectory("/incoming/folder"));
        Assert.IsTrue(remote.HasDirectory("/incoming/folder/empty"));
        CollectionAssert.AreEqual(
            new byte[] { 1, 2, 3 },
            remote.Files["/incoming/folder/note.txt"]);
        Assert.AreEqual(1, leases.OpenCount);
        Assert.AreEqual(1, leases.DisposeCount);
    }

    [TestMethod]
    public async Task Uploads_ReleaseSessionAfterFailureAndBetweenBatches()
    {
        var local = CreateDestinationStorage();
        local.AddDirectory(@"C:\source\folder");
        local.AddFile(@"C:\source\note.txt", [1, 2, 3]);
        var remote = CreateSourceStorage();
        remote.AddDirectory("/incoming");
        remote.AddFile("/incoming/existing.txt", [4]);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        remote.EnsureDirectoryGate = token => gate.Task.WaitAsync(token);
        var leases = new SourceLeaseFactory(remote);
        await using var queue = CreateQueue(local, leases);
        TransferUploadEntry FileEntryFor(string name) =>
            new(@"C:\source\note.txt", name, TransferEntryKind.File, 3, Timestamp);

        queue.EnqueueUploadBatch(CreateUploadRequest([
            new TransferUploadEntry(@"C:\source\folder", "folder", TransferEntryKind.Directory, 0, null),
            FileEntryFor("existing.txt"),
            FileEntryFor("first.txt"),
        ]));
        queue.EnqueueUploadBatch(CreateUploadRequest([FileEntryFor("second.txt")]));
        gate.SetResult();
        await WaitForIdleAsync(queue);

        var completed = queue.GetTasks();
        Assert.AreEqual(TransferFailureReason.Conflict, completed[1].FailureReason);
        Assert.AreEqual(3, completed.Count(task => task.State == TransferState.Succeeded));
        Assert.AreEqual(3, leases.OpenCount);
        Assert.AreEqual(3, leases.DisposeCount);
    }

    [TestMethod]
    public async Task EnqueueUploadBatch_StopsChildrenWhenTheParentIsNotADirectory()
    {
        var local = CreateDestinationStorage();
        local.AddFile(@"C:\source\folder\note.txt", [1, 2, 3]);
        var remote = CreateSourceStorage();
        remote.AddDirectory("/incoming");
        remote.AddFile("/incoming/folder", [9, 9]);
        var leases = new SourceLeaseFactory(remote);
        await using var queue = CreateQueue(local, leases);

        queue.EnqueueUploadBatch(
            CreateUploadRequest(
            [
                new TransferUploadEntry(
                    @"C:\source\folder",
                    "folder",
                    TransferEntryKind.Directory,
                    0,
                    null),
                new TransferUploadEntry(
                    @"C:\source\folder\note.txt",
                    "folder/note.txt",
                    TransferEntryKind.File,
                    3,
                    Timestamp),
            ]));
        await WaitForIdleAsync(queue);

        var tasks = queue.GetTasks();
        Assert.AreEqual(TransferState.Failed, tasks[0].State);
        Assert.AreEqual(TransferFailureReason.Conflict, tasks[0].FailureReason);
        Assert.AreEqual(TransferState.Failed, tasks[1].State);
        Assert.AreEqual(
            TransferFailureReason.ParentDirectoryUnavailable,
            tasks[1].FailureReason);
        Assert.AreEqual(1, leases.OpenCount);
        Assert.IsFalse(remote.Files.ContainsKey("/incoming/folder/note.txt"));
    }

    [TestMethod]
    public async Task EnqueueUploadBatch_StopsChildrenWhenDirectoryCreationIsUnconfirmed()
    {
        var local = CreateDestinationStorage();
        local.AddFile(@"C:\source\folder\note.txt", [1, 2, 3]);
        var remote = CreateSourceStorage();
        remote.AddDirectory("/incoming");
        remote.EnsureDirectoryException = new RemoteFileException(
            RemoteFileError.Unconfirmed,
            "Directory creation result is unknown.");
        var leases = new SourceLeaseFactory(remote);
        await using var queue = CreateQueue(local, leases);

        queue.EnqueueUploadBatch(
            CreateUploadRequest(
            [
                new TransferUploadEntry(
                    @"C:\source\folder",
                    "folder",
                    TransferEntryKind.Directory,
                    0,
                    null),
                new TransferUploadEntry(
                    @"C:\source\folder\note.txt",
                    "folder/note.txt",
                    TransferEntryKind.File,
                    3,
                    Timestamp),
            ]));
        await WaitForIdleAsync(queue);

        var tasks = queue.GetTasks();
        Assert.AreEqual(TransferState.NeedsReview, tasks[0].State);
        Assert.AreEqual(TransferFailureReason.PublishUnconfirmed, tasks[0].FailureReason);
        Assert.AreEqual(TransferState.Failed, tasks[1].State);
        Assert.AreEqual(
            TransferFailureReason.ParentDirectoryUnavailable,
            tasks[1].FailureReason);
        Assert.AreEqual(1, leases.OpenCount);
        Assert.IsFalse(remote.Files.ContainsKey("/incoming/folder/note.txt"));
    }

    [TestMethod]
    public async Task EnqueueUploadBatch_MergesIntoAnExistingPlainDirectory()
    {
        var local = CreateDestinationStorage();
        local.AddDirectory(@"C:\source\folder");
        var remote = CreateSourceStorage();
        remote.AddDirectory("/incoming");
        remote.AddDirectory("/incoming/folder");
        var leases = new SourceLeaseFactory(remote);
        await using var queue = CreateQueue(local, leases);

        queue.EnqueueUploadBatch(
            CreateUploadRequest(
            [
                new TransferUploadEntry(
                    @"C:\source\folder",
                    "folder",
                    TransferEntryKind.Directory,
                    0,
                    null),
            ]));
        await WaitForIdleAsync(queue);

        Assert.AreEqual(TransferState.Succeeded, queue.GetTasks().Single().State);
        Assert.AreEqual(0, remote.EnsureDirectoryCalls.Count);
    }

    [TestMethod]
    public async Task EnqueueUploadBatch_PreservesAnExistingFileThenCanRenameTheUpload()
    {
        var local = CreateDestinationStorage();
        local.AddFile(@"C:\source\note.txt", [1, 2, 3]);
        var remote = CreateSourceStorage();
        remote.AddDirectory("/incoming");
        remote.AddFile("/incoming/note.txt", [9, 9]);
        var leases = new SourceLeaseFactory(remote);
        await using var queue = CreateQueue(local, leases);

        var task = queue.EnqueueUploadBatch(
            CreateUploadRequest(
            [
                new TransferUploadEntry(
                    @"C:\source\note.txt",
                    "note.txt",
                    TransferEntryKind.File,
                    3,
                    Timestamp),
            ]))
            .Single();
        await WaitForIdleAsync(queue);

        Assert.AreEqual(TransferState.Failed, queue.GetTasks().Single().State);
        Assert.AreEqual(
            TransferFailureReason.Conflict,
            queue.GetTasks().Single().FailureReason);
        CollectionAssert.AreEqual(new byte[] { 9, 9 }, remote.Files["/incoming/note.txt"]);
        Assert.IsTrue(queue.ResolveConflict(task.Id, TransferConflictPolicy.Rename));
        await WaitForIdleAsync(queue);

        Assert.AreEqual(TransferState.Succeeded, queue.GetTasks().Single().State);
        Assert.AreEqual("/incoming/note (1).txt", queue.GetTasks().Single().DestinationPath);
        CollectionAssert.AreEqual(new byte[] { 9, 9 }, remote.Files["/incoming/note.txt"]);
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, remote.Files["/incoming/note (1).txt"]);
    }

    [TestMethod]
    public async Task EnqueueUploadBatch_RejectsInvalidOrOutOfOrderEntries()
    {
        var local = CreateDestinationStorage();
        local.AddFile(@"C:\source\note.txt", [1, 2, 3]);
        var remote = CreateSourceStorage();
        remote.AddDirectory("/incoming");
        var leases = new SourceLeaseFactory(remote);
        await using var queue = CreateQueue(local, leases);

        Assert.ThrowsExactly<ArgumentException>(
            () => queue.EnqueueUploadBatch(
                CreateUploadRequest(
                [
                    new TransferUploadEntry(
                        @"C:\source\note.txt",
                        "folder/note.txt",
                        TransferEntryKind.File,
                        3,
                        Timestamp),
                ])));
        Assert.ThrowsExactly<ArgumentException>(
            () => queue.EnqueueUploadBatch(
                CreateUploadRequest(
                [
                    new TransferUploadEntry(
                        @"C:\source\folder",
                        "/absolute",
                        TransferEntryKind.Directory,
                        0,
                        null),
                ])));
        Assert.ThrowsExactly<ArgumentException>(
            () => queue.EnqueueUploadBatch(
                CreateUploadRequest(
                [
                    new TransferUploadEntry(
                        @"C:\source\note.txt",
                        "folder\\note.txt",
                        TransferEntryKind.File,
                        3,
                        Timestamp),
                ])));
        Assert.ThrowsExactly<ArgumentException>(
            () => queue.EnqueueUploadBatch(
                CreateUploadRequest(
                [
                    new TransferUploadEntry(
                        @"C:\source\note.txt",
                        "note.txt",
                        TransferEntryKind.File,
                        3,
                        null),
                ])));
        Assert.ThrowsExactly<ArgumentException>(
            () => queue.EnqueueUploadBatch(
                CreateUploadRequest(
                [
                    new TransferUploadEntry(
                        @"C:\source\note.txt:secret",
                        "note.txt",
                        TransferEntryKind.File,
                        3,
                        Timestamp),
                ])));
        Assert.ThrowsExactly<ArgumentException>(
            () => queue.EnqueueUploadBatch(
                CreateUploadRequest(
                [
                    new TransferUploadEntry(
                        @"C:\source\CON.txt",
                        "CON.txt",
                        TransferEntryKind.File,
                        3,
                        Timestamp),
                ])));
        Assert.ThrowsExactly<ArgumentException>(
            () => queue.EnqueueUploadBatch(
                CreateUploadRequest(
                [
                    new TransferUploadEntry(
                        @"\\?\C:\source\note.txt",
                        "note.txt",
                        TransferEntryKind.File,
                        3,
                        Timestamp),
                ])));
    }

    [TestMethod]
    public async Task Cancel_DirectoryCancelsQueuedDescendantsBeforeTheyConnect()
    {
        var local = CreateDestinationStorage();
        local.AddFile(@"C:\source\folder\note.txt", [1, 2, 3]);
        var remote = CreateSourceStorage();
        remote.AddDirectory("/incoming");
        remote.EnsureDirectoryGate = static cancellationToken =>
            Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        var leases = new SourceLeaseFactory(remote);
        await using var queue = CreateQueue(local, leases);

        var tasks = queue.EnqueueUploadBatch(
            CreateUploadRequest(
            [
                new TransferUploadEntry(
                    @"C:\source\folder",
                    "folder",
                    TransferEntryKind.Directory,
                    0,
                    null),
                new TransferUploadEntry(
                    @"C:\source\folder\note.txt",
                    "folder/note.txt",
                    TransferEntryKind.File,
                    3,
                    Timestamp),
            ]));
        await WaitForConditionAsync(() => remote.EnsureDirectoryCalls.Count == 1);

        Assert.IsTrue(queue.Cancel(tasks[0].Id));
        await WaitForIdleAsync(queue);

        var completed = queue.GetTasks();
        Assert.AreEqual(TransferState.Canceled, completed[0].State);
        Assert.AreEqual(TransferState.Canceled, completed[1].State);
        Assert.AreEqual(1, leases.OpenCount);
        Assert.IsFalse(remote.Files.ContainsKey("/incoming/folder/note.txt"));
    }

    [TestMethod]
    public async Task EnqueueRemoteDownloadBatch_PreservesHierarchyAndEmptyDirectories()
    {
        var source = CreateSourceStorage();
        source.AddDirectory("/source");
        source.AddDirectory("/source/folder");
        source.AddDirectory("/source/folder/empty");
        source.AddDirectory("/source/folder/nested");
        source.AddFile("/source/folder/nested/data.bin", [1, 2, 3]);
        var destination = CreateDestinationStorage();
        destination.AddDirectory(@"C:\downloads");
        var leases = new SourceLeaseFactory(source);
        await using var queue = CreateQueue(destination, leases);

        var snapshots = queue.EnqueueRemoteDownloadBatch(
            new TransferRemoteDownloadBatchRequest(
                CreateHost(),
                "/source",
                @"C:\downloads",
                [
                    new TransferBatchEntry(
                        "/source/folder",
                        "folder",
                        TransferEntryKind.Directory,
                        0,
                        null),
                    new TransferBatchEntry(
                        "/source/folder/empty",
                        "folder/empty",
                        TransferEntryKind.Directory,
                        0,
                        null),
                    new TransferBatchEntry(
                        "/source/folder/nested",
                        "folder/nested",
                        TransferEntryKind.Directory,
                        0,
                        null),
                    new TransferBatchEntry(
                        "/source/folder/nested/data.bin",
                        "folder/nested/data.bin",
                        TransferEntryKind.File,
                        3,
                        Timestamp),
                ],
                TransferConflictPolicy.Fail,
                new NoopInteraction()));
        await WaitForIdleAsync(queue);

        Assert.AreEqual(4, snapshots.Count);
        Assert.IsTrue(queue.GetTasks().All(
            static task =>
                task.State == TransferState.Succeeded &&
                task.Direction == TransferDirection.Download));
        Assert.IsTrue(destination.HasDirectory(@"C:\downloads\folder\empty"));
        Assert.IsTrue(destination.HasDirectory(@"C:\downloads\folder\nested"));
        CollectionAssert.AreEqual(
            new byte[] { 1, 2, 3 },
            destination.Files[@"C:\downloads\folder\nested\data.bin"]);
        Assert.AreEqual(4, leases.OpenCount);
        Assert.AreEqual(4, leases.DisposeCount);
    }

    [TestMethod]
    public async Task EnqueueRemoteDownloadBatch_ExistingDirectoryHonorsFail()
    {
        var source = CreateSourceStorage();
        source.AddDirectory("/source");
        source.AddDirectory("/source/folder");
        source.AddFile("/source/folder/note.txt", [1, 2, 3]);
        var destination = CreateDestinationStorage();
        destination.AddDirectory(@"C:\downloads");
        destination.AddDirectory(@"C:\downloads\folder");
        destination.AddFile(@"C:\downloads\folder\keep.txt", [9]);
        var leases = new SourceLeaseFactory(source);
        await using var queue = CreateQueue(destination, leases);

        queue.EnqueueRemoteDownloadBatch(
            new TransferRemoteDownloadBatchRequest(
                CreateHost(),
                "/source",
                @"C:\downloads",
                [
                    new TransferBatchEntry(
                        "/source/folder",
                        "folder",
                        TransferEntryKind.Directory,
                        0,
                        null),
                    new TransferBatchEntry(
                        "/source/folder/note.txt",
                        "folder/note.txt",
                        TransferEntryKind.File,
                        3,
                        Timestamp),
                ],
                TransferConflictPolicy.Fail,
                new NoopInteraction()));
        await WaitForIdleAsync(queue);

        var tasks = queue.GetTasks();
        Assert.AreEqual(TransferState.Failed, tasks[0].State);
        Assert.AreEqual(TransferFailureReason.Conflict, tasks[0].FailureReason);
        Assert.AreEqual(TransferState.Failed, tasks[1].State);
        Assert.AreEqual(
            TransferFailureReason.ParentDirectoryUnavailable,
            tasks[1].FailureReason);
        CollectionAssert.AreEqual(
            new byte[] { 9 },
            destination.Files[@"C:\downloads\folder\keep.txt"]);
        Assert.IsFalse(destination.Files.ContainsKey(@"C:\downloads\folder\note.txt"));
    }

    [TestMethod]
    public async Task EnqueueRemoteDownloadBatch_ExistingDirectoryHonorsSkipForTheSubtree()
    {
        var source = CreateSourceStorage();
        source.AddDirectory("/source");
        source.AddDirectory("/source/folder");
        source.AddFile("/source/folder/note.txt", [1, 2, 3]);
        var destination = CreateDestinationStorage();
        destination.AddDirectory(@"C:\downloads");
        destination.AddDirectory(@"C:\downloads\folder");
        var leases = new SourceLeaseFactory(source);
        await using var queue = CreateQueue(destination, leases);

        queue.EnqueueRemoteDownloadBatch(
            new TransferRemoteDownloadBatchRequest(
                CreateHost(),
                "/source",
                @"C:\downloads",
                [
                    new TransferBatchEntry(
                        "/source/folder",
                        "folder",
                        TransferEntryKind.Directory,
                        0,
                        null),
                    new TransferBatchEntry(
                        "/source/folder/note.txt",
                        "folder/note.txt",
                        TransferEntryKind.File,
                        3,
                        Timestamp),
                ],
                TransferConflictPolicy.Skip,
                new NoopInteraction()));
        await WaitForIdleAsync(queue);

        Assert.IsTrue(queue.GetTasks().All(
            static task => task.State == TransferState.Skipped));
        Assert.IsFalse(destination.Files.ContainsKey(@"C:\downloads\folder\note.txt"));
    }

    [TestMethod]
    public async Task EnqueueRemoteDownloadBatch_ExistingDirectoryHonorsKeepBothForTheSubtree()
    {
        var source = CreateSourceStorage();
        source.AddDirectory("/source");
        source.AddDirectory("/source/folder");
        source.AddFile("/source/folder/note.txt", [1, 2, 3]);
        var destination = CreateDestinationStorage();
        destination.AddDirectory(@"C:\downloads");
        destination.AddDirectory(@"C:\downloads\folder");
        destination.AddFile(@"C:\downloads\folder\keep.txt", [9]);
        var leases = new SourceLeaseFactory(source);
        await using var queue = CreateQueue(destination, leases);

        queue.EnqueueRemoteDownloadBatch(
            new TransferRemoteDownloadBatchRequest(
                CreateHost(),
                "/source",
                @"C:\downloads",
                [
                    new TransferBatchEntry(
                        "/source/folder",
                        "folder",
                        TransferEntryKind.Directory,
                        0,
                        null),
                    new TransferBatchEntry(
                        "/source/folder/note.txt",
                        "folder/note.txt",
                        TransferEntryKind.File,
                        3,
                        Timestamp),
                ],
                TransferConflictPolicy.Rename,
                new NoopInteraction()));
        await WaitForIdleAsync(queue);

        var tasks = queue.GetTasks();
        Assert.IsTrue(tasks.All(static task => task.State == TransferState.Succeeded));
        Assert.AreEqual(@"C:\downloads\folder (1)", tasks[0].DestinationPath);
        Assert.AreEqual(
            @"C:\downloads\folder (1)\note.txt",
            tasks[1].DestinationPath);
        CollectionAssert.AreEqual(
            new byte[] { 9 },
            destination.Files[@"C:\downloads\folder\keep.txt"]);
        CollectionAssert.AreEqual(
            new byte[] { 1, 2, 3 },
            destination.Files[@"C:\downloads\folder (1)\note.txt"]);
    }

    [TestMethod]
    public async Task EnqueueRemoteDownloadBatch_RechecksTheSourceKindBeforeCopying()
    {
        var source = CreateSourceStorage();
        source.AddDirectory("/source");
        source.AddDirectory("/source/item.bin");
        var destination = CreateDestinationStorage();
        destination.AddDirectory(@"C:\downloads");
        var leases = new SourceLeaseFactory(source);
        await using var queue = CreateQueue(destination, leases);

        queue.EnqueueRemoteDownloadBatch(
            new TransferRemoteDownloadBatchRequest(
                CreateHost(),
                "/source",
                @"C:\downloads",
                [
                    new TransferBatchEntry(
                        "/source/item.bin",
                        "item.bin",
                        TransferEntryKind.File,
                        3,
                        Timestamp),
                ],
                TransferConflictPolicy.Fail,
                new NoopInteraction()));
        await WaitForIdleAsync(queue);

        var task = queue.GetTasks().Single();
        Assert.AreEqual(TransferState.Failed, task.State);
        Assert.AreEqual(TransferFailureReason.SourceNotFile, task.FailureReason);
        Assert.IsFalse(destination.Files.ContainsKey(@"C:\downloads\item.bin"));
        Assert.AreEqual(1, leases.OpenCount);
        Assert.AreEqual(1, leases.DisposeCount);
    }

    [TestMethod]
    public async Task EnqueueRemoteDownloadBatch_CanceledDirectoryVerificationNeedsReview()
    {
        var source = CreateSourceStorage();
        source.AddDirectory("/source");
        source.AddDirectory("/source/folder");
        var destination = CreateDestinationStorage();
        destination.AddDirectory(@"C:\downloads");
        var leases = new SourceLeaseFactory(source);
        await using var queue = CreateQueue(destination, leases);
        var canceled = false;
        destination.GetEntryHook = path =>
        {
            if (!canceled &&
                path == @"C:\downloads\folder" &&
                destination.HasDirectory(path))
            {
                canceled = true;
                Assert.IsTrue(queue.Cancel(queue.GetTasks().Single().Id));
            }
        };

        queue.EnqueueRemoteDownloadBatch(
            new TransferRemoteDownloadBatchRequest(
                CreateHost(),
                "/source",
                @"C:\downloads",
                [
                    new TransferBatchEntry(
                        "/source/folder",
                        "folder",
                        TransferEntryKind.Directory,
                        0,
                        null),
                ],
                TransferConflictPolicy.Fail,
                new NoopInteraction()));
        await WaitForIdleAsync(queue);

        var task = queue.GetTasks().Single();
        Assert.IsTrue(canceled);
        Assert.AreEqual(TransferState.NeedsReview, task.State);
        Assert.AreEqual(TransferFailureReason.PublishUnconfirmed, task.FailureReason);
        Assert.IsTrue(destination.HasDirectory(@"C:\downloads\folder"));
    }

    [TestMethod]
    public async Task EnqueueRemoteDownloadBatch_CreatedDirectoryPathMismatchDoesNotRename()
    {
        var source = CreateSourceStorage();
        source.AddDirectory("/source");
        source.AddDirectory("/source/folder");
        source.AddFile("/source/folder/note.txt", [1, 2, 3]);
        var destination = CreateDestinationStorage();
        destination.AddDirectory(@"C:\downloads");
        destination.EnsureDirectoryCreated = path =>
        {
            if (path == @"C:\downloads\folder")
            {
                destination.EntryPathOverrides[path] = @"C:\downloads\wrong";
            }
        };
        var leases = new SourceLeaseFactory(source);
        await using var queue = CreateQueue(destination, leases);

        queue.EnqueueRemoteDownloadBatch(
            new TransferRemoteDownloadBatchRequest(
                CreateHost(),
                "/source",
                @"C:\downloads",
                [
                    new TransferBatchEntry(
                        "/source/folder",
                        "folder",
                        TransferEntryKind.Directory,
                        0,
                        null),
                    new TransferBatchEntry(
                        "/source/folder/note.txt",
                        "folder/note.txt",
                        TransferEntryKind.File,
                        3,
                        Timestamp),
                ],
                TransferConflictPolicy.Rename,
                new NoopInteraction()));
        await WaitForIdleAsync(queue);

        var tasks = queue.GetTasks();
        Assert.AreEqual(TransferState.NeedsReview, tasks[0].State);
        Assert.AreEqual(TransferFailureReason.PublishUnconfirmed, tasks[0].FailureReason);
        Assert.AreEqual(TransferState.Failed, tasks[1].State);
        Assert.AreEqual(
            TransferFailureReason.ParentDirectoryUnavailable,
            tasks[1].FailureReason);
        Assert.IsFalse(destination.HasDirectory(@"C:\downloads\folder (1)"));
        Assert.IsFalse(destination.Files.ContainsKey(@"C:\downloads\folder\note.txt"));
    }

    [TestMethod]
    public async Task EnqueueRemoteDownloadBatch_CreatedDirectoryMissingOnVerificationDoesNotSkip()
    {
        var source = CreateSourceStorage();
        source.AddDirectory("/source");
        source.AddDirectory("/source/folder");
        var destination = CreateDestinationStorage();
        destination.AddDirectory(@"C:\downloads");
        destination.EnsureDirectoryCreated = path => destination.RemoveDirectory(path);
        var leases = new SourceLeaseFactory(source);
        await using var queue = CreateQueue(destination, leases);

        queue.EnqueueRemoteDownloadBatch(
            new TransferRemoteDownloadBatchRequest(
                CreateHost(),
                "/source",
                @"C:\downloads",
                [
                    new TransferBatchEntry(
                        "/source/folder",
                        "folder",
                        TransferEntryKind.Directory,
                        0,
                        null),
                ],
                TransferConflictPolicy.Skip,
                new NoopInteraction()));
        await WaitForIdleAsync(queue);

        var task = queue.GetTasks().Single();
        Assert.AreEqual(TransferState.NeedsReview, task.State);
        Assert.AreEqual(TransferFailureReason.PublishUnconfirmed, task.FailureReason);
        Assert.IsFalse(destination.HasDirectory(@"C:\downloads\folder"));
    }

    [TestMethod]
    public async Task EnqueueRemoteCopyBatch_ReleasesBothLeasesWhenOneReleaseFails()
    {
        var source = new TestStorage(FilePathStyle.Posix);
        source.AddDirectory("/source");
        source.AddFile("/source/item.bin", [1, 2, 3]);
        var destination = new TestStorage(FilePathStyle.Posix);
        destination.AddDirectory("/dest");
        var sourceHost = CreateHost(
            Guid.Parse("11111111-1111-1111-1111-111111111111"),
            "source",
            "192.0.2.10");
        var destinationHost = CreateHost(
            Guid.Parse("22222222-2222-2222-2222-222222222222"),
            "destination",
            "192.0.2.20");
        var leases = new RemoteLeaseFactory(
            source,
            sourceHost.Id,
            destination,
            destinationHost.Id)
        {
            SourceReleaseException = new IOException("source lease release failed"),
        };
        await using var queue = new TransferQueue(
            new FileCopier(),
            leases.OpenAsync,
            CreateDestinationStorage(),
            static _ => true);

        queue.EnqueueRemoteCopyBatch(
            new TransferRemoteCopyBatchRequest(
                sourceHost,
                destinationHost,
                "/source",
                "/dest",
                [
                    new TransferBatchEntry(
                        "/source/item.bin",
                        "item.bin",
                        TransferEntryKind.File,
                        3,
                        Timestamp),
                ],
                TransferConflictPolicy.Fail,
                new NoopInteraction(),
                new NoopInteraction()));
        await WaitForIdleAsync(queue);

        var task = queue.GetTasks().Single();
        Assert.AreEqual(TransferState.Succeeded, task.State);
        Assert.AreEqual(TransferFailureReason.StorageReleaseFailed, task.FailureReason);
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, destination.Files["/dest/item.bin"]);
        Assert.AreEqual(1, leases.SourceOpenCount);
        Assert.AreEqual(1, leases.SourceDisposeCount);
        Assert.AreEqual(1, leases.DestinationOpenCount);
        Assert.AreEqual(1, leases.DestinationDisposeCount);
    }

    [TestMethod]
    public async Task EnqueueRemoteCopyBatch_RejectsSameEndpointDirectoryCyclesBeforeEnqueue()
    {
        var storage = new TestStorage(FilePathStyle.Posix);
        storage.AddDirectory("/source");
        storage.AddDirectory("/source/folder");
        var host = CreateHost();
        var leases = new RemoteLeaseFactory(
            storage,
            host.Id,
            storage,
            host.Id);
        await using var queue = new TransferQueue(
            new FileCopier(),
            leases.OpenAsync,
            CreateDestinationStorage(),
            static _ => true);
        var entries = new TransferBatchEntry[]
        {
            new(
                "/source/folder",
                "folder",
                TransferEntryKind.Directory,
                0,
                null),
        };

        Assert.ThrowsExactly<ArgumentException>(
            () => queue.EnqueueRemoteCopyBatch(
                new TransferRemoteCopyBatchRequest(
                    host,
                    host,
                    "/source",
                    "/source",
                    entries,
                    TransferConflictPolicy.Fail,
                    new NoopInteraction(),
                    new NoopInteraction())));
        Assert.ThrowsExactly<ArgumentException>(
            () => queue.EnqueueRemoteCopyBatch(
                new TransferRemoteCopyBatchRequest(
                    host,
                    host,
                    "/source",
                    "/source/folder",
                    entries,
                    TransferConflictPolicy.Fail,
                    new NoopInteraction(),
                    new NoopInteraction())));
        Assert.AreEqual(0, queue.GetTasks().Count);
    }

    [TestMethod]
    public async Task EnqueueRemoteCopyBatch_RejectsMissingOrLinkedDestinationAncestors()
    {
        var source = new TestStorage(FilePathStyle.Posix);
        source.AddDirectory("/source");
        source.AddDirectory("/source/folder");
        var destination = new TestStorage(FilePathStyle.Posix);
        destination.AddDirectory("/dest");
        destination.AddSymbolicLink("/dest/link");
        var sourceHost = CreateHost(
            Guid.Parse("11111111-1111-1111-1111-111111111111"),
            "source",
            "192.0.2.10");
        var destinationHost = CreateHost(
            Guid.Parse("22222222-2222-2222-2222-222222222222"),
            "destination",
            "192.0.2.20");
        var leases = new RemoteLeaseFactory(
            source,
            sourceHost.Id,
            destination,
            destinationHost.Id);
        await using var queue = new TransferQueue(
            new FileCopier(),
            leases.OpenAsync,
            CreateDestinationStorage(),
            static _ => true);
        var entries = new TransferBatchEntry[]
        {
            new(
                "/source/folder",
                "folder",
                TransferEntryKind.Directory,
                0,
                null),
        };

        queue.EnqueueRemoteCopyBatch(
            new TransferRemoteCopyBatchRequest(
                sourceHost,
                destinationHost,
                "/source",
                "/dest/link",
                entries,
                TransferConflictPolicy.Fail,
                new NoopInteraction(),
                new NoopInteraction()));
        queue.EnqueueRemoteCopyBatch(
            new TransferRemoteCopyBatchRequest(
                sourceHost,
                destinationHost,
                "/source",
                "/dest/missing",
                entries,
                TransferConflictPolicy.Fail,
                new NoopInteraction(),
                new NoopInteraction()));
        await WaitForIdleAsync(queue);

        var tasks = queue.GetTasks();
        Assert.AreEqual(2, tasks.Count);
        Assert.AreEqual(TransferFailureReason.DestinationNotDirectory, tasks[0].FailureReason);
        Assert.AreEqual(TransferFailureReason.DestinationMissing, tasks[1].FailureReason);
        Assert.AreEqual(0, destination.EnsureDirectoryCalls.Count);
        Assert.AreEqual(2, leases.SourceOpenCount);
        Assert.AreEqual(2, leases.SourceDisposeCount);
        Assert.AreEqual(2, leases.DestinationOpenCount);
        Assert.AreEqual(2, leases.DestinationDisposeCount);
    }

    [TestMethod]
    public async Task EnqueueRemoteCopyBatch_RejectsMismatchedDestinationMetadataPaths()
    {
        var source = new TestStorage(FilePathStyle.Posix);
        source.AddDirectory("/source");
        source.AddDirectory("/source/folder");
        var destination = new TestStorage(FilePathStyle.Posix);
        destination.AddDirectory("/dest");
        destination.EntryPathOverrides["/dest"] = "/not-the-destination";
        var sourceHost = CreateHost(
            Guid.Parse("11111111-1111-1111-1111-111111111111"),
            "source",
            "192.0.2.10");
        var destinationHost = CreateHost(
            Guid.Parse("22222222-2222-2222-2222-222222222222"),
            "destination",
            "192.0.2.20");
        var leases = new RemoteLeaseFactory(
            source,
            sourceHost.Id,
            destination,
            destinationHost.Id);
        await using var queue = new TransferQueue(
            new FileCopier(),
            leases.OpenAsync,
            CreateDestinationStorage(),
            static _ => true);

        queue.EnqueueRemoteCopyBatch(
            new TransferRemoteCopyBatchRequest(
                sourceHost,
                destinationHost,
                "/source",
                "/dest",
                [
                    new TransferBatchEntry(
                        "/source/folder",
                        "folder",
                        TransferEntryKind.Directory,
                        0,
                        null),
                ],
                TransferConflictPolicy.Fail,
                new NoopInteraction(),
                new NoopInteraction()));
        await WaitForIdleAsync(queue);

        var task = queue.GetTasks().Single();
        Assert.AreEqual(TransferState.Failed, task.State);
        Assert.AreEqual(TransferFailureReason.DestinationNotDirectory, task.FailureReason);
        Assert.AreEqual(0, destination.EnsureDirectoryCalls.Count);
        Assert.IsFalse(destination.HasDirectory("/dest/folder"));
        Assert.AreEqual(1, leases.SourceDisposeCount);
        Assert.AreEqual(1, leases.DestinationDisposeCount);
    }

    [TestMethod]
    public async Task EnqueueRemoteCopyBatch_DoesNotMergeAnExistingDirectory()
    {
        var source = new TestStorage(FilePathStyle.Posix);
        source.AddDirectory("/source");
        source.AddDirectory("/source/folder");
        var destination = new TestStorage(FilePathStyle.Posix);
        destination.AddDirectory("/dest");
        destination.AddDirectory("/dest/folder");
        var sourceHost = CreateHost(
            Guid.Parse("11111111-1111-1111-1111-111111111111"),
            "source",
            "192.0.2.10");
        var destinationHost = CreateHost(
            Guid.Parse("22222222-2222-2222-2222-222222222222"),
            "destination",
            "192.0.2.20");
        var leases = new RemoteLeaseFactory(
            source,
            sourceHost.Id,
            destination,
            destinationHost.Id);
        await using var queue = new TransferQueue(
            new FileCopier(),
            leases.OpenAsync,
            CreateDestinationStorage(),
            static _ => true);

        queue.EnqueueRemoteCopyBatch(
            new TransferRemoteCopyBatchRequest(
                sourceHost,
                destinationHost,
                "/source",
                "/dest",
                [
                    new TransferBatchEntry(
                        "/source/folder",
                        "folder",
                        TransferEntryKind.Directory,
                        0,
                        null),
                ],
                TransferConflictPolicy.Fail,
                new NoopInteraction(),
                new NoopInteraction()));
        await WaitForIdleAsync(queue);

        var task = queue.GetTasks().Single();
        Assert.AreEqual(TransferState.Failed, task.State);
        Assert.AreEqual(TransferFailureReason.Conflict, task.FailureReason);
        Assert.AreEqual(0, destination.EnsureDirectoryCalls.Count);
    }

    [TestMethod]
    public async Task ResolveConflict_RenamesDirectoryAndRequeuesItsSubtree()
    {
        var local = CreateDestinationStorage();
        local.AddDirectory(@"C:\source");
        local.AddDirectory(@"C:\source\folder.name");
        local.AddFile(@"C:\source\folder.name\note.txt", [1, 2, 3]);
        var remote = CreateSourceStorage();
        remote.AddDirectory("/incoming");
        remote.AddFile("/incoming/folder.name", [9, 9]);
        var leases = new SourceLeaseFactory(remote);
        await using var queue = CreateQueue(local, leases);

        var tasks = queue.EnqueueUploadBatch(
            CreateUploadRequest(
            [
                new TransferUploadEntry(
                    @"C:\source\folder.name",
                    "folder.name",
                    TransferEntryKind.Directory,
                    0,
                    null),
                new TransferUploadEntry(
                    @"C:\source\folder.name\note.txt",
                    "folder.name/note.txt",
                    TransferEntryKind.File,
                    3,
                    Timestamp),
            ]));
        await WaitForIdleAsync(queue);

        var failed = queue.GetTasks();
        Assert.AreEqual(TransferState.Failed, failed[0].State);
        Assert.AreEqual(TransferFailureReason.Conflict, failed[0].FailureReason);
        Assert.AreEqual(TransferState.Failed, failed[1].State);
        Assert.AreEqual(
            TransferFailureReason.ParentDirectoryUnavailable,
            failed[1].FailureReason);

        Assert.IsTrue(queue.ResolveConflict(tasks[0].Id, TransferConflictPolicy.Rename));
        await WaitForIdleAsync(queue);

        var resolved = queue.GetTasks();
        Assert.AreEqual(TransferState.Succeeded, resolved[0].State);
        Assert.AreEqual("/incoming/folder.name (1)", resolved[0].DestinationPath);
        Assert.AreEqual(TransferState.Succeeded, resolved[1].State);
        Assert.AreEqual(
            "/incoming/folder.name (1)/note.txt",
            resolved[1].DestinationPath);
        CollectionAssert.AreEqual(new byte[] { 9, 9 }, remote.Files["/incoming/folder.name"]);
        CollectionAssert.AreEqual(
            new byte[] { 1, 2, 3 },
            remote.Files["/incoming/folder.name (1)/note.txt"]);
    }

    [TestMethod]
    public async Task ResolveConflict_RetriesAChildUnderTheCurrentRenamedParent()
    {
        var source = CreateSourceStorage();
        source.AddDirectory("/source");
        source.AddDirectory("/source/folder");
        source.AddFile("/source/folder/note.txt", [1, 2, 3]);
        var destination = CreateDestinationStorage();
        destination.AddDirectory(@"C:\downloads");
        destination.AddDirectory(@"C:\downloads\folder");
        var leases = new SourceLeaseFactory(source);
        await using var queue = CreateQueue(destination, leases);

        var tasks = queue.EnqueueRemoteDownloadBatch(
            new TransferRemoteDownloadBatchRequest(
                CreateHost(),
                "/source",
                @"C:\downloads",
                [
                    new TransferBatchEntry(
                        "/source/folder",
                        "folder",
                        TransferEntryKind.Directory,
                        0,
                        null),
                    new TransferBatchEntry(
                        "/source/folder/note.txt",
                        "folder/note.txt",
                        TransferEntryKind.File,
                        3,
                        Timestamp),
                ],
                TransferConflictPolicy.Fail,
                new NoopInteraction()));
        await WaitForIdleAsync(queue);

        destination.EnsureDirectoryCreated = path =>
        {
            if (path == @"C:\downloads\folder (1)")
            {
                destination.AddFile(@"C:\downloads\folder (1)\note.txt", [9, 9]);
            }
        };

        Assert.IsTrue(queue.ResolveConflict(tasks[0].Id, TransferConflictPolicy.Rename));
        await WaitForIdleAsync(queue);
        var child = queue.GetTasks()[1];
        Assert.AreEqual(TransferState.Failed, child.State);
        Assert.AreEqual(TransferFailureReason.Conflict, child.FailureReason);
        Assert.AreEqual(
            @"C:\downloads\folder (1)\note.txt",
            child.DestinationPath);

        Assert.IsTrue(queue.ResolveConflict(tasks[1].Id, TransferConflictPolicy.Rename));
        await WaitForIdleAsync(queue);
        var resolved = queue.GetTasks();
        Assert.AreEqual(TransferState.Succeeded, resolved[0].State);
        Assert.AreEqual(TransferState.Succeeded, resolved[1].State);
        Assert.AreEqual(
            @"C:\downloads\folder (1)\note (1).txt",
            resolved[1].DestinationPath);
        CollectionAssert.AreEqual(
            new byte[] { 9, 9 },
            destination.Files[@"C:\downloads\folder (1)\note.txt"]);
        CollectionAssert.AreEqual(
            new byte[] { 1, 2, 3 },
            destination.Files[@"C:\downloads\folder (1)\note (1).txt"]);
    }

    [TestMethod]
    public async Task ResolveConflict_KeepsNestedDescendantsUnderRenamedAncestors()
    {
        var source = CreateSourceStorage();
        source.AddDirectory("/source");
        source.AddDirectory("/source/top");
        source.AddDirectory("/source/top/mid");
        source.AddFile("/source/top/mid/note.txt", [1, 2, 3]);
        var destination = CreateDestinationStorage();
        destination.AddDirectory(@"C:\downloads");
        destination.AddDirectory(@"C:\downloads\top");
        destination.EnsureDirectoryCreated = path =>
        {
            if (path == @"C:\downloads\top (1)")
            {
                destination.AddDirectory(path + @"\mid");
            }
        };
        var leases = new SourceLeaseFactory(source);
        await using var queue = CreateQueue(destination, leases);

        var tasks = queue.EnqueueRemoteDownloadBatch(
            new TransferRemoteDownloadBatchRequest(
                CreateHost(),
                "/source",
                @"C:\downloads",
                [
                    new TransferBatchEntry(
                        "/source/top",
                        "top",
                        TransferEntryKind.Directory,
                        0,
                        null),
                    new TransferBatchEntry(
                        "/source/top/mid",
                        "top/mid",
                        TransferEntryKind.Directory,
                        0,
                        null),
                    new TransferBatchEntry(
                        "/source/top/mid/note.txt",
                        "top/mid/note.txt",
                        TransferEntryKind.File,
                        3,
                        Timestamp),
                ],
                TransferConflictPolicy.Fail,
                new NoopInteraction()));
        await WaitForIdleAsync(queue);

        Assert.IsTrue(queue.ResolveConflict(tasks[0].Id, TransferConflictPolicy.Rename));
        await WaitForIdleAsync(queue);
        var nested = queue.GetTasks();
        Assert.AreEqual(TransferState.Succeeded, nested[0].State);
        Assert.AreEqual(@"C:\downloads\top (1)", nested[0].DestinationPath);
        Assert.AreEqual(TransferState.Failed, nested[1].State);
        Assert.AreEqual(TransferFailureReason.Conflict, nested[1].FailureReason);
        Assert.AreEqual(
            @"C:\downloads\top (1)\mid",
            nested[1].DestinationPath);

        Assert.IsTrue(queue.ResolveConflict(tasks[1].Id, TransferConflictPolicy.Rename));
        await WaitForIdleAsync(queue);
        var resolved = queue.GetTasks();
        Assert.IsTrue(resolved.All(static task => task.State == TransferState.Succeeded));
        Assert.AreEqual(
            @"C:\downloads\top (1)\mid (1)",
            resolved[1].DestinationPath);
        Assert.AreEqual(
            @"C:\downloads\top (1)\mid (1)\note.txt",
            resolved[2].DestinationPath);
        CollectionAssert.AreEqual(
            new byte[] { 1, 2, 3 },
            destination.Files[@"C:\downloads\top (1)\mid (1)\note.txt"]);
    }

    [TestMethod]
    public async Task ResolveConflict_RebasesDescendantsAfterARepeatedDirectoryRename()
    {
        var source = CreateSourceStorage();
        source.AddDirectory("/source");
        source.AddDirectory("/source/folder");
        source.AddFile("/source/folder/note.txt", [1, 2, 3]);
        var destination = CreateDestinationStorage();
        destination.AddDirectory(@"C:\downloads");
        destination.AddFile(@"C:\downloads\folder", [9, 9]);
        var leases = new SourceLeaseFactory(source);
        await using var queue = CreateQueue(destination, leases);

        var tasks = queue.EnqueueRemoteDownloadBatch(
            new TransferRemoteDownloadBatchRequest(
                CreateHost(),
                "/source",
                @"C:\downloads",
                [
                    new TransferBatchEntry(
                        "/source/folder",
                        "folder",
                        TransferEntryKind.Directory,
                        0,
                        null),
                    new TransferBatchEntry(
                        "/source/folder/note.txt",
                        "folder/note.txt",
                        TransferEntryKind.File,
                        3,
                        Timestamp),
                ],
                TransferConflictPolicy.Fail,
                new NoopInteraction()));
        await WaitForIdleAsync(queue);

        var injectedNames = Enumerable
            .Range(1, 100)
            .Select(static index => $@"C:\downloads\folder ({index})")
            .ToHashSet(StringComparer.Ordinal);
        destination.EnsureDirectoryGate = _ =>
        {
            var path = destination.EnsureDirectoryCalls[^1];
            if (injectedNames.Contains(path))
            {
                destination.AddFile(path, [9, 9]);
            }

            return Task.CompletedTask;
        };

        Assert.IsTrue(queue.ResolveConflict(tasks[0].Id, TransferConflictPolicy.Rename));
        await WaitForIdleAsync(queue);
        var failed = queue.GetTasks();
        Assert.AreEqual(TransferState.Failed, failed[0].State);
        Assert.AreEqual(TransferFailureReason.Conflict, failed[0].FailureReason);
        Assert.AreEqual(TransferState.Failed, failed[1].State);
        Assert.AreEqual(
            TransferFailureReason.ParentDirectoryUnavailable,
            failed[1].FailureReason);
        Assert.AreEqual(@"C:\downloads\folder (100)\note.txt", failed[1].DestinationPath);

        foreach (var path in injectedNames.Where(
                     static path => !path.EndsWith(" (100)", StringComparison.Ordinal)))
        {
            Assert.IsTrue(destination.RemoveFile(path));
        }

        destination.EnsureDirectoryGate = null;
        Assert.IsTrue(queue.ResolveConflict(tasks[0].Id, TransferConflictPolicy.Rename));
        await WaitForIdleAsync(queue);

        var resolved = queue.GetTasks();
        Assert.AreEqual(TransferState.Succeeded, resolved[0].State);
        Assert.AreEqual(@"C:\downloads\folder (1)", resolved[0].DestinationPath);
        Assert.AreEqual(TransferState.Succeeded, resolved[1].State);
        Assert.AreEqual(
            @"C:\downloads\folder (1)\note.txt",
            resolved[1].DestinationPath);
        CollectionAssert.AreEqual(
            new byte[] { 1, 2, 3 },
            destination.Files[@"C:\downloads\folder (1)\note.txt"]);
    }

    private static TransferQueue CreateQueue(
        TestStorage localStorage,
        SourceLeaseFactory leases) =>
        new(
            new FileCopier(),
            leases.OpenAsync,
            localStorage,
            static _ => true);

    private static HostProfile CreateHost(
        Guid? id = null,
        string name = "test-host",
        string address = "127.0.0.1") =>
        new()
        {
            Id = id ?? Guid.Parse("11111111-1111-1111-1111-111111111111"),
            Name = name,
            Address = address,
            Port = 22,
            Username = "operator",
            Protocol = ConnectionProtocol.Ssh,
        };

    private static TestStorage CreateSourceStorage() =>
        new(FilePathStyle.Posix);

    private static TestStorage CreateDestinationStorage() =>
        new(FilePathStyle.Windows);

    private static TransferDownloadRequest CreateRequest(
        string sourcePath = "/source/item.bin",
        string fileName = "item.bin",
        long sourceSize = 3,
        TransferConflictPolicy conflictPolicy = TransferConflictPolicy.Fail,
        DateTimeOffset? sourceLastWriteTimeUtc = null) =>
        new(
            new HostProfile
            {
                Id = Guid.Parse("11111111-1111-1111-1111-111111111111"),
                Name = "test-host",
                Address = "127.0.0.1",
                Port = 22,
                Username = "operator",
                Protocol = ConnectionProtocol.Ssh,
            },
            sourcePath,
            sourceSize,
            @"C:\incoming",
            fileName,
            conflictPolicy,
            new NoopInteraction(),
            sourceLastWriteTimeUtc);

    private static TransferUploadBatchRequest CreateUploadRequest(
        IReadOnlyList<TransferUploadEntry> entries,
        TransferConflictPolicy conflictPolicy = TransferConflictPolicy.Fail) =>
        new(
            new HostProfile
            {
                Id = Guid.Parse("11111111-1111-1111-1111-111111111111"),
                Name = "test-host",
                Address = "127.0.0.1",
                Port = 22,
                Username = "operator",
                Protocol = ConnectionProtocol.Ssh,
            },
            "/incoming",
            entries,
            conflictPolicy,
            new NoopInteraction());

    private static Task WaitForIdleAsync(ITransferQueue queue) =>
        queue.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));

    private static async Task WaitForConditionAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline)
            {
                Assert.Fail("The expected transfer state was not observed.");
            }

            await Task.Delay(10);
        }
    }

    private sealed class NoopInteraction : ISshConnectionInteraction
    {
        public ValueTask<HostKeyDecision> ApproveAsync(
            HostKeyChallenge challenge,
            CancellationToken cancellationToken) =>
            ValueTask.FromResult(HostKeyDecision.Reject);

        public ValueTask<SecretMaterial?> RequestCredentialAsync(
            SshCredentialRequest request,
            CancellationToken token) =>
            ValueTask.FromResult<SecretMaterial?>(null);
    }

    private sealed class SourceLeaseFactory(TestStorage storage)
    {
        private int _openCount;
        private int _disposeCount;

        public Exception? ReleaseException { get; set; }

        public int OpenCount => Volatile.Read(ref _openCount);

        public int DisposeCount => Volatile.Read(ref _disposeCount);

        public ValueTask<TransferStorageLease> OpenAsync(
            HostProfile host,
            ISshConnectionInteraction interaction,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Interlocked.Increment(ref _openCount);
            return ValueTask.FromResult(
                new TransferStorageLease(
                    storage,
                    new CountingAsyncDisposable(
                        () =>
                        {
                            Interlocked.Increment(ref _disposeCount);
                            if (ReleaseException is not null)
                            {
                                throw ReleaseException;
                            }
                        })));
        }
    }

    private sealed class RemoteLeaseFactory(
        TestStorage sourceStorage,
        Guid sourceHostId,
        TestStorage destinationStorage,
        Guid destinationHostId)
    {
        private int _sourceOpenCount;
        private int _sourceDisposeCount;
        private int _destinationOpenCount;
        private int _destinationDisposeCount;

        public Exception? SourceReleaseException { get; set; }

        public int SourceOpenCount => Volatile.Read(ref _sourceOpenCount);

        public int SourceDisposeCount => Volatile.Read(ref _sourceDisposeCount);

        public int DestinationOpenCount => Volatile.Read(ref _destinationOpenCount);

        public int DestinationDisposeCount => Volatile.Read(ref _destinationDisposeCount);

        public ValueTask<TransferStorageLease> OpenAsync(
            HostProfile host,
            ISshConnectionInteraction interaction,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (host.Id == sourceHostId)
            {
                Interlocked.Increment(ref _sourceOpenCount);
                return ValueTask.FromResult(
                    new TransferStorageLease(
                        sourceStorage,
                        new CountingAsyncDisposable(
                            () =>
                            {
                                Interlocked.Increment(ref _sourceDisposeCount);
                                if (SourceReleaseException is not null)
                                {
                                    throw SourceReleaseException;
                                }
                            })));
            }

            if (host.Id == destinationHostId)
            {
                Interlocked.Increment(ref _destinationOpenCount);
                return ValueTask.FromResult(
                    new TransferStorageLease(
                        destinationStorage,
                        new CountingAsyncDisposable(
                            () => Interlocked.Increment(
                                ref _destinationDisposeCount))));
            }

            throw new InvalidOperationException("Unexpected host.");
        }
    }

    private sealed class CountingAsyncDisposable(Action disposed) : IAsyncDisposable
    {
        private int _isDisposed;

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _isDisposed, 1) == 0)
            {
                disposed();
            }

            return ValueTask.CompletedTask;
        }
    }

    private sealed class TestStorage(FilePathStyle pathStyle) : IResumableFileStorage
    {
        private readonly Dictionary<string, byte[]> _files = new(StringComparer.Ordinal);
        private readonly HashSet<string> _directories = new(StringComparer.Ordinal);
        private readonly HashSet<string> _links = new(StringComparer.Ordinal);

        public string DisplayName => "test";

        public string? TransferIdentity { get; set; }

        public FilePathStyle PathStyle { get; } = pathStyle;

        public Exception? PublishException { get; set; }

        public bool TargetAppearsAtPublish { get; set; }

        public Exception? DeleteException { get; set; }

        public Exception? EnsureDirectoryException { get; set; }

        public Func<CancellationToken, Task>? EnsureDirectoryGate { get; set; }

        public Action<string>? EnsureDirectoryCreated { get; set; }

        public Action<string>? GetEntryHook { get; set; }

        public Func<string, Stream>? OpenReadStreamFactory { get; set; }

        public IReadOnlyDictionary<string, byte[]> Files => _files;

        public List<string> EnsureDirectoryCalls { get; } = [];

        public Dictionary<string, string> EntryPathOverrides { get; } =
            new(StringComparer.Ordinal);

        public void AddDirectory(string path) => _directories.Add(path);

        public void AddFile(string path, byte[] contents) => _files[path] = contents;

        public void AddSymbolicLink(string path) => _links.Add(path);

        public bool RemoveFile(string path) => _files.Remove(path);

        public bool RemoveDirectory(string path) => _directories.Remove(path);

        public bool HasDirectory(string path) => _directories.Contains(path);

        public ValueTask<IReadOnlyList<FileEntry>> ListAsync(
            string path,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public ValueTask<FileEntry?> GetEntryAsync(
            string path,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            GetEntryHook?.Invoke(path);
            cancellationToken.ThrowIfCancellationRequested();
            if (path == "/" && PathStyle == FilePathStyle.Posix)
            {
                return ValueTask.FromResult(
                    ApplyPathOverride(
                        new FileEntry("/", "/", FileEntryKind.Directory, 0, Timestamp)));
            }

            if (_files.TryGetValue(path, out var contents))
            {
                return ValueTask.FromResult(
                    ApplyPathOverride(
                        new FileEntry(
                        path,
                        FilePathRules.GetFileName(path, PathStyle),
                        FileEntryKind.File,
                        contents.Length,
                        Timestamp)));
            }

            var separator = PathStyle == FilePathStyle.Windows ? '\\' : '/';
            var childPrefix = path.EndsWith(separator) ? path : path + separator;
            var comparison = PathStyle == FilePathStyle.Windows
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            var implicitDirectory =
                _files.Keys.Any(child => child.StartsWith(childPrefix, comparison)) ||
                _directories.Any(child => child.StartsWith(childPrefix, comparison));
            var entry =
                _links.Contains(path)
                    ? new FileEntry(
                        path,
                        FilePathRules.GetFileName(path, PathStyle),
                        FileEntryKind.SymbolicLink,
                        0,
                        null)
                    : _directories.Contains(path) || implicitDirectory
                        ? new FileEntry(
                            path,
                            FilePathRules.GetFileName(path, PathStyle),
                            FileEntryKind.Directory,
                            0,
                            Timestamp)
                        : null;
            return ValueTask.FromResult(ApplyPathOverride(entry));
        }

        private FileEntry? ApplyPathOverride(FileEntry? entry) =>
            entry is not null &&
            EntryPathOverrides.TryGetValue(entry.Path, out var overriddenPath)
                ? entry with { Path = overriddenPath }
                : entry;

        public ValueTask<Stream> OpenReadAsync(
            string path,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (OpenReadStreamFactory is not null)
            {
                return ValueTask.FromResult(OpenReadStreamFactory(path));
            }

            return _files.TryGetValue(path, out var contents)
                ? ValueTask.FromResult<Stream>(new MemoryStream(contents, writable: false))
                : throw new RemoteFileException(RemoteFileError.NotFound, "Missing file.");
        }

        public ValueTask<Stream> CreateNewAsync(
            string path,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_files.ContainsKey(path) || _directories.Contains(path))
            {
                throw new RemoteFileException(
                    RemoteFileError.Conflict,
                    "The path already exists.");
            }

            _files[path] = [];
            return ValueTask.FromResult<Stream>(new StorageWriteStream(this, path));
        }

        public ValueTask<Stream> OpenCheckpointAsync(string path, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var stream = new StorageWriteStream(this, path);
            stream.Write(_files[path]);
            stream.Position = 0;
            return ValueTask.FromResult<Stream>(stream);
        }

        public async ValueTask EnsureDirectoryAsync(
            string path,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureDirectoryCalls.Add(path);
            if (EnsureDirectoryGate is not null)
            {
                await EnsureDirectoryGate(cancellationToken);
            }

            if (EnsureDirectoryException is not null)
            {
                throw EnsureDirectoryException;
            }

            if (_files.ContainsKey(path) || _links.Contains(path))
            {
                throw new RemoteFileException(
                    RemoteFileError.Conflict,
                    "A non-directory entry already exists.");
            }

            _directories.Add(path);
            EnsureDirectoryCreated?.Invoke(path);
        }

        public ValueTask RenameAsync(
            string sourcePath,
            string destinationPath,
            FilePublishMode mode,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (PublishException is not null)
            {
                throw PublishException;
            }

            if (TargetAppearsAtPublish &&
                !_files.ContainsKey(destinationPath) &&
                !_directories.Contains(destinationPath))
            {
                _files[destinationPath] = [9, 9];
            }

            if (mode == FilePublishMode.FailIfExists &&
                (_files.ContainsKey(destinationPath) || _directories.Contains(destinationPath)))
            {
                throw new RemoteFileException(
                    RemoteFileError.Conflict,
                    "The destination exists.");
            }

            if (!_files.Remove(sourcePath, out var contents))
            {
                throw new RemoteFileException(
                    RemoteFileError.NotFound,
                    "The staged file is missing.");
            }

            _files[destinationPath] = contents;
            return ValueTask.CompletedTask;
        }

        public ValueTask DeleteFileAsync(
            string path,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (DeleteException is not null)
            {
                throw DeleteException;
            }

            if (!_files.Remove(path))
            {
                throw new RemoteFileException(
                    RemoteFileError.NotFound,
                    "The file is missing.");
            }

            return ValueTask.CompletedTask;
        }

        private sealed class StorageWriteStream(TestStorage storage, string path) : MemoryStream
        {
            private bool _committed;

            protected override void Dispose(bool disposing)
            {
                if (disposing && !_committed)
                {
                    _committed = true;
                    storage._files[path] = ToArray();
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

    // One byte per read keeps all writes inside the first MemoryStream backing buffer.
    private sealed class AllocationProbeStream(byte[] contents) : MemoryStream(contents, writable: false)
    {
        private long _before;
        public long LastNotification { get; set; }
        public int MeasuredBlocks { get; private set; }
        public long AllocatedBytes { get; private set; }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var now = GC.GetAllocatedBytesForCurrentThread();
            if (Position > 1)
            {
                AllocatedBytes += now - _before;
                MeasuredBlocks++;
            }

            _before = now;
            return ValueTask.FromResult(Read(buffer.Span[..1]));
        }
    }

    private sealed class BlockingReadStream(byte[] contents, int firstChunkSize) : Stream
    {
        private readonly TaskCompletionSource _release =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _position;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => contents.Length;

        public override long Position
        {
            get => _position;
            set => throw new NotSupportedException();
        }

        public void Release() => _release.TrySetResult();

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            if (_position < firstChunkSize && _position < contents.Length)
            {
                var read = Math.Min(Math.Min(firstChunkSize, contents.Length) - _position, buffer.Length);
                contents.AsMemory(_position, read).CopyTo(buffer);
                _position += read;
                return read;
            }

            await _release.Task.WaitAsync(cancellationToken);
            var remaining = Math.Min(buffer.Length, contents.Length - _position);
            contents.AsMemory(_position, remaining).CopyTo(buffer);
            _position += remaining;
            return remaining;
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) =>
            throw new NotSupportedException();

        public override void SetLength(long value) =>
            throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();
    }
}
