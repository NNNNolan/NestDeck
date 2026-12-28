using System.Globalization;
using Avalonia;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Threading;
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
using NestDeck.Views.Sftp;
using Arc = TKCode.Arc;

namespace NestDeck.UI.Tests;

[TestClass]
public sealed class SftpReferenceMenuUiTests
{
    [TestMethod]
    public async Task Menu_MatchesReferenceOrderAndContextCapabilities()
    {
        await UiTestRunner.RunAsync(() =>
        {
            UseTestTheme();
            var host = CreateHost();
            var file = FileEntry("/work/one.txt", "one.txt");
            var directory = DirectoryEntry("/work/tools", "tools");
            var transfer = new FileOperationMenuTransfer(
                true,
                "Send to local",
                () => { });
            var uploadTargets = new[]
            {
                new FileOperationMenuTarget("Choose files", () => { }),
                new FileOperationMenuTarget("Choose folder", () => { }),
            };

            var fileContext = Context(host, file);
            var fileCapabilities = FileOperationPolicy.GetCapabilities(
                fileContext,
                transfersAvailable: true,
                contextCurrent: true,
                uploadAvailable: true,
                fileOperationsAvailable: true,
                createFolderAvailable: true,
                refreshAvailable: true);
            var surface = new Arc.MenuSurface();
            var executed = new List<FileOperationCommand>();
            FileOperationMenu.Populate(
                surface,
                fileContext,
                fileCapabilities,
                executed.Add,
                transfer,
                uploadTargets);

            CollectionAssert.AreEqual(
                new object?[]
                {
                    SftpText.Edit,
                    transfer.Header,
                    SftpText.Rename,
                    SftpText.Permissions,
                    SftpText.CopyPath,
                    SftpText.Delete,
                    SftpText.NewFolder,
                    SftpText.UploadMenu,
                    SftpText.Refresh,
                },
                surface.Items
                    .OfType<Arc.MenuEntry>()
                    .Select(entry => entry.Header)
                    .ToArray());
            Assert.IsInstanceOfType<Arc.MenuEntrySeparator>(
                surface.Items[6]);
            var editors = Entry(surface, SftpText.Edit).Items.OfType<Arc.MenuEntry>().ToArray();
            Assert.AreEqual(SftpText.ProgramEditor, editors[0].Header);
            Assert.AreEqual(SftpText.SystemEditor, editors[1].Header);
            Assert.AreEqual(SftpText.ChooseEditor, editors[^2].Header);
            Assert.AreEqual(SftpText.ConfigureEditor, editors[^1].Header);
            var anchor = new Border();
            var window = new Window { Width = 600, Height = 480, Content = anchor };
            try
            {
                window.Show();
                surface.OpenAt(anchor, new Point(12, 18), Arc.MenuOpenFocus.Surface);
                Dispatcher.UIThread.RunJobs();
                var edit = Entry(surface, SftpText.Edit);
                var point = edit.TranslatePoint(new Rect(edit.Bounds.Size).Center, window)!.Value;
                window.MouseDown(point, MouseButton.Left);
                window.MouseUp(point, MouseButton.Left);
                Assert.IsFalse(surface.IsOpen);
            }
            finally
            {
                window.Close();
            }
            editors[0].PerformClick();
            editors[1].PerformClick();
            editors[^2].PerformClick();
            editors[^1].PerformClick();
            CollectionAssert.AreEqual(new[]
            {
                FileOperationCommand.Edit,
                FileOperationCommand.Edit,
                FileOperationCommand.EditSystem,
                FileOperationCommand.ChooseEditor,
                FileOperationCommand.ConfigureEditor,
            }, executed);
            Assert.IsTrue(Entry(surface, SftpText.Edit).IsEnabled);
            Assert.IsTrue(Entry(surface, transfer.Header).IsEnabled);
            Assert.IsTrue(Entry(surface, SftpText.Delete).IsEnabled);
            Assert.AreSame(
                Arc.ArcIcons.Lock,
                Entry(surface, SftpText.Permissions).Icon);
            Assert.AreSame(
                Arc.ArcIcons.FolderOpen,
                Entry(surface, SftpText.NewFolder).Icon);
            Assert.AreSame(
                Arc.ArcIcons.ArrowUpDown,
                Entry(surface, transfer.Header).Icon);

            var directoryContext = Context(host, directory);
            var directoryCapabilities =
                FileOperationPolicy.GetCapabilities(
                    directoryContext,
                    transfersAvailable: true,
                    contextCurrent: true,
                    uploadAvailable: true,
                    fileOperationsAvailable: true,
                    createFolderAvailable: true,
                    refreshAvailable: true);
            FileOperationMenu.Populate(
                surface,
                directoryContext,
                directoryCapabilities,
                _ => { },
                transfer,
                uploadTargets);
            Assert.IsTrue(Entry(surface, SftpText.Open).IsEnabled);
            Assert.IsTrue(Entry(surface, transfer.Header).IsEnabled);
            Assert.IsTrue(Entry(surface, SftpText.Delete).IsEnabled);
            Assert.IsTrue(Entry(surface, SftpText.Rename).IsEnabled);

            var staleCapabilities = FileOperationPolicy.GetCapabilities(
                fileContext,
                transfersAvailable: true,
                contextCurrent: false,
                uploadAvailable: true,
                fileOperationsAvailable: true,
                createFolderAvailable: true,
                refreshAvailable: true);
            FileOperationMenu.Populate(
                surface,
                fileContext,
                staleCapabilities,
                _ => { },
                transfer,
                uploadTargets);
            Assert.IsFalse(
                Entry(surface, transfer.Header).IsEnabled);

            var blankContext = Context(host);
            var blankCapabilities = FileOperationPolicy.GetCapabilities(
                blankContext,
                transfersAvailable: true,
                contextCurrent: true,
                uploadAvailable: true,
                fileOperationsAvailable: true,
                createFolderAvailable: true,
                refreshAvailable: true);
            FileOperationMenu.Populate(
                surface,
                blankContext,
                blankCapabilities,
                _ => { },
                transfer,
                uploadTargets);
            CollectionAssert.AreEqual(
                new object?[]
                {
                    SftpText.NewFolder,
                    SftpText.UploadMenu,
                    SftpText.Refresh,
                },
                surface.Items
                    .OfType<Arc.MenuEntry>()
                    .Select(entry => entry.Header)
                    .ToArray());
            Assert.IsTrue(
                surface.Items
                    .OfType<Arc.MenuEntry>()
                    .All(entry => entry.IsEnabled));

            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public async Task CopyPath_WritesSelectedPathsToClipboard()
    {
        await UiTestRunner.RunAsync(async () =>
        {
            UseTestTheme();
            var window = new Window
            {
                Width = 400,
                Height = 300,
            };
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                var clipboard = TopLevel.GetTopLevel(window)?.Clipboard ??
                    throw new AssertFailedException(
                        "The headless window did not expose a clipboard.");
                await clipboard.SetTextAsync("before");

                var context = Context(
                    CreateHost(),
                    FileEntry("/work/one.txt", "one.txt"),
                    DirectoryEntry("/work/tools", "tools"));
                var notices = new List<(string Title, string? Detail)>();
                await FileOperationActions.CopyPathAsync(
                    window,
                    context,
                    static () => true,
                    (title, detail) => notices.Add((title, detail)));

                Assert.AreEqual(
                    "/work/one.txt" +
                    Environment.NewLine +
                    "/work/tools",
                    await clipboard.TryGetTextAsync());
                Assert.AreEqual(0, notices.Count);
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
        });
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task RemoteEdit_FinishCleansOnlySyncedCopies(bool changed, bool disconnect)
    {
        await UiTestRunner.RunAsync(async () =>
        {
            UseTestTheme();
            const string target = "/work/config.json";
            var remote = new UiSftpDirectorySession { WorkingDirectory = "/work", SupportsReplace = true };
            remote.SetFile(target, "old"u8.ToArray());
            var factory = new UiSftpConnectionFactory();
            factory.EnqueueSession(remote);
            var opened = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var pane = new SftpPaneViewModel(factory, (string _, string? _) => { },
                new SftpFileOperations(new FileCopier()));
            await pane.OpenHostAsync(CreateHost());
            pane.SelectedItems.Add(pane.VisibleFiles.Single());
            var context = pane.CaptureFileOperationContext();
            var edit = pane.EditRemoteFileAsync(context, (path, _) =>
            {
                opened.SetResult(path);
                return Task.CompletedTask;
            }, external: true);
            var local = await opened.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var directory = Path.GetDirectoryName(local)!;
            try
            {
                var finish = pane.GetFinishExternalEdit(context);
                Assert.IsNotNull(finish);
                if (changed)
                {
                    await File.WriteAllTextAsync(local, "new");
                }
                finish();
                if (disconnect)
                {
                    await pane.DisposeAsync();
                }
                await edit.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.IsNull(pane.GetFinishExternalEdit(context));
                if (disconnect && changed)
                {
                    Assert.AreEqual("new", await File.ReadAllTextAsync(local));
                }
                else
                {
                    Assert.IsFalse(Directory.Exists(directory));
                    CollectionAssert.AreEqual(changed ? "new"u8.ToArray() : "old"u8.ToArray(), remote.GetFileContents(target));
                }
            }
            finally
            {
                if (Directory.Exists(directory))
                {
                    File.Delete(local);
                    Directory.Delete(directory);
                }
            }
        });
    }

    [TestMethod]
    public async Task RemoteEdit_CloseDuringUploadSyncsLatestSaveAndKeepsOtherFiles()
    {
        await UiTestRunner.RunAsync(async () =>
        {
            UseTestTheme();
            const string target = "/work/config.json";
            var remote = new UiSftpDirectorySession
            {
                WorkingDirectory = "/work",
                SupportsReplace = true,
                PermissionWriteStarted = new(TaskCreationOptions.RunContinuationsAsynchronously),
                PermissionWriteGate = new(TaskCreationOptions.RunContinuationsAsynchronously)
            };
            remote.SetFile(target, "old"u8.ToArray());
            var factory = new UiSftpConnectionFactory();
            factory.EnqueueSession(remote);
            var opened = new TaskCompletionSource<(string Path, Action Finish)>(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var pane = new SftpPaneViewModel(factory, (string _, string? _) => { },
                new SftpFileOperations(new FileCopier()));
            await pane.OpenHostAsync(CreateHost());
            pane.SelectedItems.Add(pane.VisibleFiles.Single());
            var edit = pane.EditRemoteFileAsync(pane.CaptureFileOperationContext(), (path, finish) =>
            {
                opened.SetResult((path, finish));
                return Task.CompletedTask;
            });
            var (local, close) = await opened.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var other = local + ".bak";
            try
            {
                await File.WriteAllTextAsync(other, "backup");
                await File.WriteAllTextAsync(local, "first");
                await remote.PermissionWriteStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await File.WriteAllTextAsync(local, "last");
                close();
                Assert.IsFalse(edit.IsCompleted);
                Assert.IsTrue(File.Exists(local));
                remote.PermissionWriteGate.SetResult();
                await edit.WaitAsync(TimeSpan.FromSeconds(5));
                CollectionAssert.AreEqual("last"u8.ToArray(), remote.GetFileContents(target));
                Assert.IsFalse(File.Exists(local));
                Assert.AreEqual("backup", await File.ReadAllTextAsync(other));
            }
            finally
            {
                remote.PermissionWriteGate.TrySetResult();
                File.Delete(local);
                File.Delete(other);
                Directory.Delete(Path.GetDirectoryName(local)!);
            }
        });
    }

    [TestMethod]
    public async Task RemoteEdit_SyncsSavesAndKeepsLocalCopyOnConflict()
    {
        await UiTestRunner.RunAsync(async () =>
        {
            UseTestTheme();
            const string target = "/work/config.json";
            var remote = new UiSftpDirectorySession { WorkingDirectory = "/work", SupportsReplace = true };
            remote.SetFile(target, "old"u8.ToArray());
            var factory = new UiSftpConnectionFactory();
            factory.EnqueueSession(remote);
            var opened = new TaskCompletionSource<string>();
            var saved = new TaskCompletionSource();
            string? failure = null;
            await using var pane = new SftpPaneViewModel(factory, (string title, string? detail) =>
            {
                if (title == Strings.Get("SftpEditFailed"))
                {
                    failure = detail;
                }
                saved.TrySetResult();
            }, new SftpFileOperations(new FileCopier()));
            await pane.OpenHostAsync(CreateHost());
            pane.SelectedItems.Add(pane.VisibleFiles.Single());
            var edit = pane.EditRemoteFileAsync(pane.CaptureFileOperationContext(), (path, _) =>
            {
                opened.SetResult(path);
                return Task.CompletedTask;
            });
            var local = await opened.Task.WaitAsync(TimeSpan.FromSeconds(5));
            try
            {
                Assert.AreEqual("config.json", Path.GetFileName(local));
                Assert.AreEqual("old", await File.ReadAllTextAsync(local));
                if (OperatingSystem.IsWindows())
                {
                    await using (var editorSave = new FileStream(local, FileMode.Create, FileAccess.Write, FileShare.None))
                    {
                        await editorSave.WriteAsync("first"u8.ToArray());
                        await editorSave.FlushAsync();
                        await Task.Delay(650);
                    }
                }
                else
                {
                    await File.WriteAllTextAsync(local, "first");
                }
                await saved.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.IsNull(failure, failure);
                CollectionAssert.AreEqual("first"u8.ToArray(), remote.GetFileContents(target));
                saved = new TaskCompletionSource();
                await File.WriteAllTextAsync(local + ".tmp", "second");
                File.Move(local + ".tmp", local, true);
                await saved.Task.WaitAsync(TimeSpan.FromSeconds(5));
                CollectionAssert.AreEqual("second"u8.ToArray(), remote.GetFileContents(target));
                remote.SetFile(target, "server"u8.ToArray());
                await File.WriteAllTextAsync(local, "third");
                await edit.WaitAsync(TimeSpan.FromSeconds(5));
                StringAssert.Contains(failure!, local);
                Assert.AreEqual("third", await File.ReadAllTextAsync(local));
                CollectionAssert.AreEqual("server"u8.ToArray(), remote.GetFileContents(target));
                Assert.IsFalse((await remote.ListAsync("/work", default)).Any(item => item.Name.EndsWith(".part")));
            }
            finally
            {
                File.Delete(local);
                File.Delete(local + ".tmp");
                Directory.Delete(Path.GetDirectoryName(local)!);
            }
        });
    }

    [TestMethod]
    public async Task RemotePane_OpensDirectoryAndCreatesFolder()
    {
        await UiTestRunner.RunAsync(async () =>
        {
            UseTestTheme();
            var remote = new UiSftpDirectorySession
            {
                WorkingDirectory = "/work",
            };
            remote.SetEntries(
                "/work",
                FileEntry("/work/one.txt", "one.txt"),
                DirectoryEntry("/work/tools", "tools"));
            remote.SetEntries(
                "/work/tools",
                FileEntry("/work/tools/readme.txt", "readme.txt"));
            var factory = new UiSftpConnectionFactory();
            factory.EnqueueSession(remote);
            var pane = new SftpPaneViewModel(
                factory,
                (string _, string? _) => { },
                new SftpFileOperations(new FileCopier()));
            try
            {
                await pane.OpenHostAsync(CreateHost("/work"));
                var tools = pane.VisibleFiles.Single(
                    file => file.Name == "tools");
                await pane.OpenDirectoryAsync(tools);

                Assert.AreEqual("/work/tools", pane.CurrentPath);
                Assert.IsTrue(
                    pane.VisibleFiles.Any(file =>
                        file.Name == "readme.txt"));

                var context = pane.CaptureFileOperationContext();
                var prompt = new UiFileOperationPrompt
                {
                    NewFolderName = "archive",
                };
                var notices = new List<(string Title, string? Detail)>();
                await FileOperationActions.NewFolderAsync(
                    new Grid(),
                    pane,
                    context,
                    static () => true,
                    () => pane.IsFileOperationContextCurrent(context),
                    static () => true,
                    prompt,
                    (title, detail) => notices.Add((title, detail)));

                var created = await remote.GetEntryAsync(
                    "/work/tools/archive",
                    CancellationToken.None);
                Assert.IsNotNull(created);
                Assert.AreEqual(
                    FileEntryKind.Directory,
                    created.Kind);
                Assert.IsTrue(
                    pane.VisibleFiles.Any(file =>
                        file.Name == "archive"));
                Assert.AreEqual(1, notices.Count);
            }
            finally
            {
                await pane.DisposeAsync();
            }
        });
    }

    private static Arc.MenuEntry Entry(
        Arc.MenuSurface surface,
        string header)
    {
        return surface.Items
            .OfType<Arc.MenuEntry>()
            .Single(entry =>
                string.Equals(
                    entry.Header as string,
                    header,
                    StringComparison.Ordinal));
    }

    private static FileOperationContext Context(
        HostProfile host,
        params FileEntry[] items)
    {
        return new FileOperationContext(
            Guid.NewGuid(),
            host,
            RemoteGeneration: 1,
            NavigationRevision: 1,
            SourceDirectory: "/work",
            Items: items);
    }

    private static HostProfile CreateHost(string startupPath = "/work")
    {
        return new HostProfile
        {
            Id = Guid.NewGuid(),
            Name = "reference-menu-host",
            Address = "192.0.2.241",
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
            1000,
            1000,
            UnixFileMode.UserRead);
    }

    private static FileEntry DirectoryEntry(string path, string name)
    {
        return new FileEntry(
            path,
            name,
            FileEntryKind.Directory,
            0,
            DateTimeOffset.UnixEpoch,
            "drwxr-xr-x",
            1000,
            1000,
            UnixFileMode.UserRead | UnixFileMode.UserExecute);
    }

    private static void UseTestTheme()
    {
        Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
        Palette.Apply(dark: false);
    }
}
