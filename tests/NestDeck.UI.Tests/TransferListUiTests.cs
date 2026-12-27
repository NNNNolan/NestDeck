using System.Globalization;
using Avalonia.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.Transfers;
using NestDeck.Models.Transfers;
using NestDeck.Resources;
using NestDeck.ViewModels.Transfers;
using TKCode.Arc;
using TransferDirection = NestDeck.Transfers.TransferDirection;

namespace NestDeck.UI.Tests;

[TestClass]
public sealed class TransferListUiTests
{
    [TestMethod]
    public async Task ProgressUpdatesOnlyTheActiveRowWithoutAllocatingOrRevertingCompletion()
    {
        await UiTestRunner.RunAsync(() =>
        {
            var queue = new RecordingTransferQueue();
            var start = RecordingTransferQueue.Snapshot(Guid.NewGuid(), TransferState.Transferring,
                isFinished: false, totalBytes: 2000);
            queue.Seed(start, TransferChangeKind.Added);
            using var list = new TransferListViewModel(queue);
            var item = list.Tasks.Single();
            var changes = 0;
            item.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(item.ProgressValue))
                {
                    changes++;
                }
            };
            queue.Raise(new TransferTaskChangedEventArgs(start, 1, hasCheckpoint: true));
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var bytes = 2; bytes <= 1001; bytes++)
            {
                queue.Raise(new TransferTaskChangedEventArgs(start, bytes, hasCheckpoint: true));
            }

            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.AreEqual(0L, allocated);
            Assert.AreEqual(1001, changes);
            Assert.AreEqual(1001d, item.ProgressValue);
            queue.Seed(start with { State = TransferState.Canceled, IsFinished = true }, TransferChangeKind.Updated);
            queue.Raise(new TransferTaskChangedEventArgs(start, 1001, hasCheckpoint: true));
            Assert.IsFalse(item.IsActive);
            Assert.AreEqual(0d, item.ProgressValue);
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public async Task BackgroundUpdatesKeepTheNewestStateAndQueueOrderAcrossGroups()
    {
        await UiTestRunner.RunAsync(async () =>
        {
            var queue = new RecordingTransferQueue();
            var first = RecordingTransferQueue.Snapshot(Guid.NewGuid(), TransferState.Transferring, false);
            var second = RecordingTransferQueue.Snapshot(Guid.NewGuid(), TransferState.Queued, false);
            var third = RecordingTransferQueue.Snapshot(Guid.NewGuid(), TransferState.Queued, false);
            queue.Seed(first, TransferChangeKind.Added);
            queue.Seed(second, TransferChangeKind.Added);
            queue.Seed(third, TransferChangeKind.Added);
            using var list = new TransferListViewModel(queue);
            var secondRow = list.Tasks[1];
            await Task.Run(() =>
            {
                queue.Raise(new TransferTaskChangedEventArgs(second, 30, false));
                queue.Seed(second with { State = TransferState.Succeeded, IsFinished = true, BytesTransferred = 100 },
                    TransferChangeKind.Updated);
                queue.Raise(new TransferTaskChangedEventArgs(second, 40, false));
            });
            await WaitUntilAsync(() => list.CanClearFinished, "The completion was lost.");
            Assert.AreSame(secondRow, list.Tasks[2]);
            Assert.AreEqual(100d, secondRow.ProgressValue);
            queue.Seed(second, TransferChangeKind.Updated);
            Assert.AreSame(secondRow, list.Tasks[1]);
            Assert.IsFalse(list.CanClearFinished);
        });
    }

    [TestMethod]
    public async Task BackgroundAdd_RaisesOneTaskAddedEvent()
    {
        await UiTestRunner.RunAsync(async () =>
        {
            var queue = new RecordingTransferQueue();
            using var viewModel = new TransferListViewModel(queue);
            var added = 0;
            viewModel.TaskAdded += (_, _) => added++;

            await Task.Run(() => queue.Seed(
                RecordingTransferQueue.Snapshot(
                    Guid.NewGuid(),
                    TransferState.Queued,
                    isFinished: false),
                TransferChangeKind.Added));
            await WaitUntilAsync(
                () => added == 1 && viewModel.Tasks.Count == 1,
                "The background transfer event did not reach the list.");

            Assert.AreEqual(1, viewModel.Tasks.Count);
            Assert.IsTrue(viewModel.HasTasks);
            Assert.IsFalse(viewModel.HasNoTasks);
        });
    }

    [TestMethod]
    public async Task SameId_UpdatesInPlace_AndLateStaleEventDoesNotRollback()
    {
        await UiTestRunner.RunAsync(async () =>
        {
            var queue = new RecordingTransferQueue();
            var id = Guid.NewGuid();
            queue.Seed(
                RecordingTransferQueue.Snapshot(
                    id,
                    TransferState.Queued,
                    isFinished: false),
                TransferChangeKind.Added);
            using var viewModel = new TransferListViewModel(queue);
            var item = viewModel.Tasks.Single();

            queue.Seed(
                RecordingTransferQueue.Snapshot(
                    id,
                    TransferState.Transferring,
                    isFinished: false,
                    bytesTransferred: 40),
                TransferChangeKind.Updated);
            queue.Raise(
                RecordingTransferQueue.Snapshot(
                    id,
                    TransferState.Queued,
                    isFinished: false),
                TransferChangeKind.Updated);
            Dispatcher.UIThread.RunJobs();

            Assert.AreEqual(1, viewModel.Tasks.Count);
            Assert.AreSame(item, viewModel.Tasks.Single());
            Assert.AreEqual(
                TransferText.State(TransferState.Transferring),
                item.StateText);
            Assert.IsTrue(item.ShowProgress);
            StringAssert.Contains(item.StatusText, " / ");
            Assert.AreEqual(
                1,
                item.StatusText.Split("/s", StringSplitOptions.None).Length - 1,
                $"Unexpected rate format: {item.StatusText}");
        });
    }

    [TestMethod]
    public async Task ConflictActionsAndRemove_AreGatedByFinishedState()
    {
        await UiTestRunner.RunAsync(async () =>
        {
            var queue = new RecordingTransferQueue();
            var conflictId = Guid.NewGuid();
            queue.Seed(
                RecordingTransferQueue.Snapshot(
                    conflictId,
                    TransferState.Failed,
                    isFinished: false,
                    failureReason: TransferFailureReason.Conflict),
                TransferChangeKind.Added);
            using var viewModel = new TransferListViewModel(queue);
            var item = viewModel.Tasks.Single();

            Assert.IsFalse(item.CanResolveConflict);
            Assert.IsFalse(item.CanRemove);

            queue.Seed(
                RecordingTransferQueue.Snapshot(
                    conflictId,
                    TransferState.Failed,
                    isFinished: true,
                    failureReason: TransferFailureReason.Conflict),
                TransferChangeKind.Updated);
            Assert.IsTrue(item.CanResolveConflict);
            Assert.IsTrue(item.CanRenameConflict);
            Assert.IsTrue(item.CanRemove);
            Assert.IsTrue(item.SkipConflictCommand.CanExecute(null));
            Assert.IsTrue(item.RenameConflictCommand.CanExecute(null));

            item.SkipConflictCommand.Execute(null);
            CollectionAssert.AreEqual(
                new[] { (conflictId, TransferConflictPolicy.Skip) },
                queue.ResolvedConflicts);

            var succeededId = Guid.NewGuid();
            queue.Seed(
                RecordingTransferQueue.Snapshot(
                    succeededId,
                    TransferState.Succeeded,
                    isFinished: true,
                    bytesTransferred: 100),
                TransferChangeKind.Added);
            var succeeded = viewModel.Tasks.Single(task => task.Id == succeededId);
            Assert.AreEqual(TransferText.Completed, succeeded.StatusText);
            Assert.IsTrue(succeeded.CanRemove);
            succeeded.RemoveCommand.Execute(null);
            CollectionAssert.Contains(queue.RemovedIds, succeededId);
        });
    }

    [TestMethod]
    public async Task ClearFinished_DelegatesToQueue()
    {
        await UiTestRunner.RunAsync(async () =>
        {
            var queue = new RecordingTransferQueue();
            queue.Seed(
                RecordingTransferQueue.Snapshot(
                    Guid.NewGuid(),
                    TransferState.Succeeded,
                    isFinished: true),
                TransferChangeKind.Added);
            using var viewModel = new TransferListViewModel(queue);

            Assert.IsTrue(viewModel.CanClearFinished);
            viewModel.ClearFinishedCommand.Execute(null);

            Assert.AreEqual(1, queue.ClearFinishedCount);
            Assert.AreEqual(0, viewModel.Tasks.Count);
            Assert.IsTrue(viewModel.HasNoTasks);
        });
    }

    [TestMethod]
    public async Task UploadPresentation_UsesLocalRouteWindowsNameAndEntryIcon()
    {
        await UiTestRunner.RunAsync(() =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
            var queue = new RecordingTransferQueue();
            var directoryId = Guid.NewGuid();
            var fileId = Guid.NewGuid();
            queue.Seed(
                RecordingTransferQueue.Snapshot(
                    directoryId,
                    TransferState.Queued,
                    isFinished: false,
                    totalBytes: 0) with
                {
                    SourcePath = @"C:\source\bundle",
                    DestinationPath = "/srv/uploads/bundle",
                    Direction = NestDeck.Transfers.TransferDirection.Upload,
                    EntryKind = TransferEntryKind.Directory,
                },
                TransferChangeKind.Added);
            queue.Seed(
                RecordingTransferQueue.Snapshot(
                    fileId,
                    TransferState.Queued,
                    isFinished: false) with
                {
                    SourcePath = @"C:\source\bundle\notes.md",
                    DestinationPath = "/srv/uploads/bundle/notes.md",
                    Direction = NestDeck.Transfers.TransferDirection.Upload,
                },
                TransferChangeKind.Added);

            using var viewModel = new TransferListViewModel(queue);
            var directory = viewModel.Tasks.Single(task => task.Id == directoryId);
            var file = viewModel.Tasks.Single(task => task.Id == fileId);

            Assert.AreEqual("bundle", directory.FileName);
            Assert.AreEqual("This computer → atlas-prod-01", directory.RouteText);
            Assert.AreSame(ArcIcons.Folder, directory.TransferIcon);
            Assert.AreEqual("notes.md", file.FileName);
            Assert.AreEqual("This computer → atlas-prod-01", file.RouteText);
            Assert.AreSame(ArcIcons.Upload, file.TransferIcon);

            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public async Task DownloadPresentation_RemainsRemoteToLocal()
    {
        await UiTestRunner.RunAsync(() =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
            var queue = new RecordingTransferQueue();
            var snapshot = RecordingTransferQueue.Snapshot(
                Guid.NewGuid(),
                TransferState.Queued,
                isFinished: false) with
            {
                SourcePath = @"/srv/app/archive\report.tar.gz",
                DestinationPath = @"C:\Downloads\archive\report.tar.gz",
                Direction = NestDeck.Transfers.TransferDirection.Download,
            };
            queue.Seed(snapshot, TransferChangeKind.Added);

            using var viewModel = new TransferListViewModel(queue);
            var item = viewModel.Tasks.Single();

            Assert.AreEqual(@"archive\report.tar.gz", item.FileName);
            Assert.AreEqual(
                "atlas-prod-01 → This computer",
                item.RouteText);
            Assert.AreSame(ArcIcons.Download, item.TransferIcon);

            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public async Task RemoteCopyPresentation_ShowsBothEndpointsAndCopyIcon()
    {
        await UiTestRunner.RunAsync(() =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
            var queue = new RecordingTransferQueue();
            queue.Seed(
                RecordingTransferQueue.Snapshot(
                    Guid.NewGuid(),
                    TransferState.Queued,
                    isFinished: false) with
                {
                    SourcePath = "/srv/app/report.tar.gz",
                    DestinationPath = "/backup/report.tar.gz",
                    Direction = TransferDirection.RemoteCopy,
                    SourceHostName = "atlas-prod-01",
                    DestinationHostName = "mirror-prod-02",
                },
                TransferChangeKind.Added);

            using var viewModel = new TransferListViewModel(queue);
            var item = viewModel.Tasks.Single();

            Assert.AreEqual("report.tar.gz", item.FileName);
            Assert.AreEqual(
                "atlas-prod-01 → mirror-prod-02",
                item.RouteText);
            Assert.AreSame(ArcIcons.Copy, item.TransferIcon);

            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public async Task ParentDirectoryUnavailable_HasSpecificFailureText()
    {
        await UiTestRunner.RunAsync(() =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
            var queue = new RecordingTransferQueue();
            queue.Seed(
                RecordingTransferQueue.Snapshot(
                    Guid.NewGuid(),
                    TransferState.Failed,
                    isFinished: true,
                    failureReason:
                        TransferFailureReason.ParentDirectoryUnavailable)
                    with
                    {
                        Direction =
                            NestDeck.Transfers.TransferDirection.Upload,
                    },
                TransferChangeKind.Added);

            using var viewModel = new TransferListViewModel(queue);
            var item = viewModel.Tasks.Single();

            Assert.AreEqual(
                "Parent folder is unavailable",
                item.FailureText);
            Assert.IsTrue(item.HasFailureText);

            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public async Task UploadDirectoryConflict_AllowsSkipAndRename()
    {
        await UiTestRunner.RunAsync(() =>
        {
            var queue = new RecordingTransferQueue();
            var renameId = Guid.NewGuid();
            queue.Seed(
                RecordingTransferQueue.Snapshot(
                    renameId,
                    TransferState.Failed,
                    isFinished: true,
                    failureReason: TransferFailureReason.Conflict)
                    with
                    {
                        SourcePath = @"C:\source\bundle",
                        DestinationPath = "/srv/uploads/bundle",
                        Direction =
                            NestDeck.Transfers.TransferDirection.Upload,
                        EntryKind = TransferEntryKind.Directory,
                    },
                TransferChangeKind.Added);
            var skipId = Guid.NewGuid();
            queue.Seed(
                RecordingTransferQueue.Snapshot(
                    skipId,
                    TransferState.Failed,
                    isFinished: true,
                    failureReason: TransferFailureReason.Conflict)
                    with
                    {
                        SourcePath = @"C:\source\archive",
                        DestinationPath = "/srv/uploads/archive",
                        Direction =
                            NestDeck.Transfers.TransferDirection.Upload,
                        EntryKind = TransferEntryKind.Directory,
                    },
                TransferChangeKind.Added);

            using var viewModel = new TransferListViewModel(queue);
            var rename = viewModel.Tasks.Single(item => item.Id == renameId);
            var skip = viewModel.Tasks.Single(item => item.Id == skipId);

            Assert.IsTrue(rename.CanResolveConflict);
            Assert.IsTrue(rename.CanRenameConflict);
            Assert.IsTrue(rename.SkipConflictCommand.CanExecute(null));
            Assert.IsTrue(rename.RenameConflictCommand.CanExecute(null));
            Assert.IsTrue(skip.CanResolveConflict);
            Assert.IsTrue(skip.CanRenameConflict);

            rename.RenameConflictCommand.Execute(null);
            skip.SkipConflictCommand.Execute(null);
            CollectionAssert.AreEqual(
                new[]
                {
                    (renameId, TransferConflictPolicy.Rename),
                    (skipId, TransferConflictPolicy.Skip),
                },
                queue.ResolvedConflicts);
            return Task.CompletedTask;
        });
    }

    private static async Task WaitUntilAsync(
        Func<bool> condition,
        string failureMessage)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        while (!condition())
        {
            if (DateTimeOffset.UtcNow >= deadline)
            {
                Assert.Fail(failureMessage);
            }

            Dispatcher.UIThread.RunJobs();
            await Task.Delay(25);
        }

        Dispatcher.UIThread.RunJobs();
    }
}
