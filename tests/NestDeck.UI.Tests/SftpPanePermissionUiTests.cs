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
public sealed class SftpPanePermissionUiTests
{
    [TestMethod]
    public async Task CanEditPermissions_RequiresCurrentPosixPermissionStorage()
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
                Entry("/srv/app/readme.md", FileEntryKind.File, "0644"));
            var pane = await OpenPaneAsync(remote, "/srv/app");
            try
            {
                var context = pane.CaptureFileOperationContext();
                var entry = context.Items[0];

                Assert.IsTrue(pane.CanEditPermissions(context, entry));
                Assert.IsFalse(pane.CanEditPermissions(
                    context,
                    entry with { Kind = FileEntryKind.SymbolicLink }));
                Assert.IsFalse(pane.CanEditPermissions(
                    context,
                    entry with { UnixMode = null }));
                Assert.IsFalse(pane.CanEditPermissions(
                    context with
                    {
                        Items =
                        [
                            entry with
                            {
                                Path = "/srv/app/other.md",
                            },
                        ],
                    },
                    entry));

                await remote.DisposeAsync();

                Assert.IsFalse(pane.CanEditPermissions(context, entry));
            }
            finally
            {
                await pane.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task SetPermissions_UsesFreshSnapshotAndRefreshesCurrentPane()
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
                Entry("/srv/app/readme.md", FileEntryKind.File, "0644"));
            var pane = await OpenPaneAsync(remote, "/srv/app");
            try
            {
                var context = pane.CaptureFileOperationContext();
                var refreshed = context.Items[0] with
                {
                    UnixMode = Mode("0600"),
                };
                remote.SetEntries("/srv/app", refreshed);
                var listings = remote.ListCallCount("/srv/app");

                var result = await pane.SetPermissionsAsync(
                    context,
                    refreshed,
                    Mode("0700"));

                Assert.IsNotNull(result);
                Assert.AreEqual(0, result.Operation.FailedCount);
                Assert.IsFalse(result.Operation.RefreshFailed);
                Assert.AreEqual(Mode("0700"), result.Entry?.UnixMode);
                var actual = await remote.GetEntryAsync(
                    "/srv/app/readme.md",
                    CancellationToken.None);
                Assert.AreEqual(Mode("0700"), actual?.UnixMode);
                Assert.IsTrue(
                    remote.ListCallCount("/srv/app") > listings);
                Assert.AreEqual("/srv/app", pane.CurrentPath);
            }
            finally
            {
                await pane.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task SetPermissions_DoesNotWriteForAnExpiredView()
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
                Entry("/srv/app/readme.md", FileEntryKind.File, "0644"));
            var pane = await OpenPaneAsync(remote, "/srv/app");
            try
            {
                var context = pane.CaptureFileOperationContext();

                var result = await pane.SetPermissionsAsync(
                    context,
                    context.Items[0],
                    Mode("0700"),
                    isViewCurrent: static () => false);

                Assert.IsNull(result);
                var actual = await remote.GetEntryAsync(
                    "/srv/app/readme.md",
                    CancellationToken.None);
                Assert.AreEqual(Mode("0644"), actual?.UnixMode);
            }
            finally
            {
                await pane.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task SetPermissions_DoesNotWriteAfterNavigation()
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
                Entry("/srv/app/readme.md", FileEntryKind.File, "0644"));
            remote.SetEntries("/srv/other");
            var pane = await OpenPaneAsync(remote, "/srv/app");
            try
            {
                var context = pane.CaptureFileOperationContext();
                await pane.NavigateAsync("/srv/other");

                var result = await pane.SetPermissionsAsync(
                    context,
                    context.Items[0],
                    Mode("0700"));

                Assert.IsNull(result);
                var actual = await remote.GetEntryAsync(
                    "/srv/app/readme.md",
                    CancellationToken.None);
                Assert.AreEqual(Mode("0644"), actual?.UnixMode);
                Assert.AreEqual("/srv/other", pane.CurrentPath);
            }
            finally
            {
                await pane.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task SetPermissions_ReportsAChangedSnapshotWithoutWriting()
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
                Entry("/srv/app/readme.md", FileEntryKind.File, "0644"));
            var pane = await OpenPaneAsync(remote, "/srv/app");
            try
            {
                var context = pane.CaptureFileOperationContext();
                remote.SetEntries(
                    "/srv/app",
                    context.Items[0] with
                    {
                        UnixMode = Mode("0600"),
                    });

                var result = await pane.SetPermissionsAsync(
                    context,
                    context.Items[0],
                    Mode("0700"));

                Assert.IsNotNull(result);
                Assert.AreEqual(1, result.Operation.FailedCount);
                Assert.AreEqual(
                    SftpFileOperationFailure.Conflict,
                    result.Operation.Items[0].Failure);
                var actual = await remote.GetEntryAsync(
                    "/srv/app/readme.md",
                    CancellationToken.None);
                Assert.AreEqual(Mode("0600"), actual?.UnixMode);
            }
            finally
            {
                await pane.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task SetPermissions_CancelAfterCommitReportsUnconfirmed()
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
                Entry("/srv/app/readme.md", FileEntryKind.File, "0644"));
            var committed = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var returnGate = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            remote.PermissionCommitted = committed;
            remote.PermissionReturnGate = returnGate;
            var pane = await OpenPaneAsync(remote, "/srv/app");
            try
            {
                var context = pane.CaptureFileOperationContext();
                using var cancellation = new CancellationTokenSource();
                var operation = pane.SetPermissionsAsync(
                    context,
                    context.Items[0],
                    Mode("0700"),
                    cancellation.Token);

                await committed.Task.WaitAsync(TimeSpan.FromSeconds(5));
                cancellation.Cancel();
                returnGate.SetResult();
                var result = await operation.WaitAsync(TimeSpan.FromSeconds(5));

                Assert.IsNotNull(result);
                Assert.AreEqual(1, result.Operation.FailedCount);
                Assert.AreEqual(
                    SftpFileOperationFailure.PublishUnconfirmed,
                    result.Operation.Items[0].Failure);
                var actual = await remote.GetEntryAsync(
                    "/srv/app/readme.md",
                    CancellationToken.None);
                Assert.AreEqual(Mode("0700"), actual?.UnixMode);
            }
            finally
            {
                remote.PermissionReturnGate?.TrySetResult();
                await pane.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task SetPermissions_ReportsRefreshFailureAfterReadback()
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
                Entry("/srv/app/readme.md", FileEntryKind.File, "0644"));
            var pane = await OpenPaneAsync(remote, "/srv/app");
            try
            {
                var context = pane.CaptureFileOperationContext();
                remote.Fail(
                    "/srv/app",
                    new IOException("The listing failed."));

                var result = await pane.SetPermissionsAsync(
                    context,
                    context.Items[0],
                    Mode("0700"));

                Assert.IsNotNull(result);
                Assert.AreEqual(1, result.Operation.ConfirmedCount);
                Assert.IsTrue(result.Operation.RefreshFailed);
                Assert.AreEqual(Mode("0700"), result.Entry?.UnixMode);
            }
            finally
            {
                await pane.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task SetPermissions_AllowsADirectoryModeChange()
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
                Entry(
                    "/srv/app/cache",
                    FileEntryKind.Directory,
                    "0755"));
            var pane = await OpenPaneAsync(remote, "/srv/app");
            try
            {
                var context = pane.CaptureFileOperationContext();
                Assert.IsTrue(pane.CanEditPermissions(
                    context,
                    context.Items[0]));

                var result = await pane.SetPermissionsAsync(
                    context,
                    context.Items[0],
                    Mode("1755"));

                Assert.IsNotNull(result);
                Assert.AreEqual(0, result.Operation.FailedCount);
                Assert.AreEqual(Mode("1755"), result.Entry?.UnixMode);
            }
            finally
            {
                await pane.DisposeAsync();
            }
        });
    }

    private static async Task<SftpPaneViewModel> OpenPaneAsync(
        UiSftpDirectorySession remote,
        string path)
    {
        var factory = new UiSftpConnectionFactory();
        factory.EnqueueSession(remote);
        var pane = new SftpPaneViewModel(
            factory,
            ReportNotice,
            new SftpFileOperations(new FileCopier()));
        await pane.OpenHostAsync(CreateHost(path));
        await WaitUntilAsync(
            () => pane.IsReady,
            "The fake SFTP pane did not become ready.");
        pane.SelectFileForContextMenu(pane.VisibleFiles.Single());
        return pane;
    }

    private static FileEntry Entry(
        string path,
        FileEntryKind kind,
        string octal)
    {
        return new FileEntry(
            path,
            FilePathRules.GetFileName(path, FilePathStyle.Posix),
            kind,
            kind == FileEntryKind.File ? 10 : -1,
            DateTimeOffset.UnixEpoch,
            "-rw-r--r--",
            1000,
            1000,
            Mode(octal));
    }

    private static UnixFileMode Mode(string octal) =>
        (UnixFileMode)Convert.ToInt32(octal, 8);

    private static HostProfile CreateHost(string startupPath)
    {
        return new HostProfile
        {
            Id = Guid.NewGuid(),
            Name = "permission-host",
            Address = "192.0.2.180",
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
        var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        while (!condition())
        {
            if (DateTimeOffset.UtcNow >= deadline)
            {
                Assert.Fail(failureMessage);
            }

            await Task.Delay(20);
        }
    }
}
