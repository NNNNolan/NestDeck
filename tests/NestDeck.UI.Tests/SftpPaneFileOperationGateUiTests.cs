using System.Globalization;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.Core.Connections;
using NestDeck.Core.Files;
using NestDeck.Core.Hosts;
using NestDeck.Services.Files;
using NestDeck.Transfers;
using NestDeck.Models.Sftp;
using NestDeck.Resources;
using NestDeck.Styles;
using NestDeck.ViewModels.Sftp;

namespace NestDeck.UI.Tests;

[TestClass]
public sealed class SftpPaneFileOperationGateUiTests
{
    [TestMethod]
    public async Task DeleteFileOperation_StopsAtNextItemWhenViewExpires()
    {
        await UiTestRunner.RunAsync(async () =>
        {
            UseTestTheme();
            var remote = new UiSftpDirectorySession
            {
                WorkingDirectory = "/srv/app",
            };
            remote.SetEntries(
                "/srv/app",
                FileEntry("/srv/app/one.txt", "one.txt"),
                FileEntry("/srv/app/two.txt", "two.txt"));
            var factory = new UiSftpConnectionFactory();
            factory.EnqueueSession(remote);
            var pane = new SftpPaneViewModel(
                factory,
                ReportNotice,
                new SftpFileOperations(new FileCopier()));
            try
            {
                await pane.OpenHostAsync(CreateHost("/srv/app"));
                var initialListings = remote.ListCallCount("/srv/app");
                pane.SelectedItems.Add(pane.VisibleFiles[0]);
                pane.SelectedItems.Add(pane.VisibleFiles[1]);
                var context = pane.CaptureFileOperationContext();

                var result = await pane.DeleteFileOperationAsync(
                    context,
                    isViewCurrent: () => remote.DeletedPaths.Count == 0);

                Assert.IsNotNull(result);
                Assert.AreEqual(2, result.RequestedCount);
                Assert.AreEqual(1, result.ConfirmedCount);
                Assert.AreEqual(1, result.NotExecutedCount);
                Assert.AreEqual("one.txt", result.Items[0].Name);
                Assert.AreEqual(
                    SftpOperationItemState.Succeeded,
                    result.Items[0].State);
                Assert.AreEqual("two.txt", result.Items[1].Name);
                Assert.AreEqual(
                    SftpOperationItemState.NotExecuted,
                    result.Items[1].State);
                Assert.AreEqual(
                    SftpFileOperationFailure.ContextExpired,
                    result.Items[1].Failure);
                CollectionAssert.AreEqual(
                    new[] { "/srv/app/one.txt" },
                    remote.DeletedPaths.ToArray());
                Assert.AreEqual(
                    initialListings,
                    remote.ListCallCount("/srv/app"));
            }
            finally
            {
                await pane.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task CopyAndRename_DoNotMutateWhenViewExpiresBeforeGate()
    {
        await UiTestRunner.RunAsync(async () =>
        {
            UseTestTheme();
            var remote = new UiSftpDirectorySession
            {
                WorkingDirectory = "/srv/app",
            };
            remote.SetEntries(
                "/srv/app",
                FileEntry("/srv/app/one.txt", "one.txt"),
                FileEntry("/srv/app/two.txt", "two.txt"));
            remote.SetEntries("/srv/destination");
            var factory = new UiSftpConnectionFactory();
            factory.EnqueueSession(remote);
            var pane = new SftpPaneViewModel(
                factory,
                ReportNotice,
                new SftpFileOperations(new FileCopier()));
            try
            {
                await pane.OpenHostAsync(CreateHost("/srv/app"));
                pane.SelectedItems.Add(pane.VisibleFiles[0]);
                pane.SelectedItems.Add(pane.VisibleFiles[1]);
                var copyContext = pane.CaptureFileOperationContext();

                var copyResult = await pane.CopyFileOperationAsync(
                    copyContext,
                    "/srv/destination",
                    isViewCurrent: static () => false);

                Assert.IsNull(copyResult);
                pane.SelectedItems.RemoveAt(1);
                var renameContext = pane.CaptureFileOperationContext();
                var renameResult = await pane.RenameFileOperationAsync(
                    renameContext,
                    "one-renamed.txt",
                    isViewCurrent: static () => false);

                Assert.IsNull(renameResult);
                Assert.AreEqual(0, remote.Renames.Count);
                Assert.AreEqual(0, remote.DeletedPaths.Count);
            }
            finally
            {
                await pane.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task DeleteFileOperation_RechecksContextAfterWaitingForGate()
    {
        await UiTestRunner.RunAsync(async () =>
        {
            UseTestTheme();
            var remote = new UiSftpDirectorySession
            {
                WorkingDirectory = "/srv/app",
            };
            remote.SetEntries(
                "/srv/app",
                FileEntry("/srv/app/one.txt", "one.txt"));
            remote.SetEntries(
                "/srv/two",
                FileEntry("/srv/two/two.txt", "two.txt"));
            var factory = new UiSftpConnectionFactory();
            factory.EnqueueSession(remote);
            var pane = new SftpPaneViewModel(
                factory,
                ReportNotice,
                new SftpFileOperations(new FileCopier()));
            try
            {
                await pane.OpenHostAsync(CreateHost("/srv/app"));
                pane.SelectedItems.Add(pane.VisibleFiles[0]);
                var context = pane.CaptureFileOperationContext();
                var initialListings = remote.ListCallCount("/srv/app");
                var listGate = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                remote.ListGate = listGate;
                remote.ListGatePath = "/srv/app";
                var heldListing = pane.ListDirectoryAsync(
                    "/srv/app",
                    CancellationToken.None);
                await WaitUntilAsync(
                    () =>
                        remote.ListCallCount("/srv/app") >
                        initialListings,
                    "The held directory listing did not start.");

                var deletion = pane.DeleteFileOperationAsync(context);
                Assert.IsFalse(deletion.IsCompleted);
                var navigation = pane.NavigateAsync("/srv/two");
                Assert.IsFalse(navigation.IsCompleted);
                listGate.SetResult();

                Assert.IsNull(await deletion.WaitAsync(
                    TimeSpan.FromSeconds(5)));
                await heldListing.WaitAsync(TimeSpan.FromSeconds(5));
                await navigation.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.AreEqual(0, remote.DeletedPaths.Count);
                Assert.AreEqual("/srv/two", pane.CurrentPath);
                Assert.IsTrue(pane.IsReady);
            }
            finally
            {
                remote.ListGate?.TrySetResult();
                await pane.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task CanMutateFiles_RequiresAConnectedSession()
    {
        await UiTestRunner.RunAsync(async () =>
        {
            UseTestTheme();
            var remote = new UiSftpDirectorySession
            {
                WorkingDirectory = "/srv/app",
            };
            remote.SetEntries(
                "/srv/app",
                FileEntry("/srv/app/one.txt", "one.txt"));
            var factory = new UiSftpConnectionFactory();
            factory.EnqueueSession(remote);
            var pane = new SftpPaneViewModel(
                factory,
                ReportNotice,
                new SftpFileOperations(new FileCopier()));
            try
            {
                await pane.OpenHostAsync(CreateHost("/srv/app"));
                Assert.IsTrue(pane.CanMutateFiles);

                await remote.DisposeAsync();

                Assert.IsFalse(pane.CanMutateFiles);
            }
            finally
            {
                await pane.DisposeAsync();
            }
        });
    }

    private static HostProfile CreateHost(string startupPath)
    {
        return new HostProfile
        {
            Id = Guid.NewGuid(),
            Name = "Mutation gate host",
            Address = "192.0.2.240",
            Port = 22,
            Username = "operator",
            Protocol = ConnectionProtocol.Ssh,
            Tags = [],
            Notes = string.Empty,
            SshOptions = new SshOptions
            {
                SftpStartupPath = startupPath,
            },
        };
    }

    private static FileEntry FileEntry(string path, string name)
    {
        return new FileEntry(
            path,
            name,
            FileEntryKind.File,
            10,
            DateTimeOffset.UnixEpoch,
            "-rw-r--r--",
            1000);
    }

    private static void ReportNotice(string title, string? detail)
    {
    }

    private static void UseTestTheme()
    {
        Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
        Palette.Apply(dark: false);
    }

    private static async Task WaitUntilAsync(
        Func<bool> condition,
        string failureMessage)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline)
            {
                Assert.Fail(failureMessage);
            }

            await Task.Delay(20);
        }
    }
}
