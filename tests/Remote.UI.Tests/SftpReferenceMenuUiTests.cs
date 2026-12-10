using System.Globalization;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Remote.Core.Connections;
using Remote.Core.Files;
using Remote.Core.Hosts;
using Remote.Services.Files;
using Remote.Transfers;
using Remote.UI.Models.Sftp;
using Remote.UI.Resources;
using Remote.UI.Styles;
using Remote.UI.ViewModels.Sftp;
using Remote.UI.Views.Sftp;
using Arc = TKCode.Arc;

namespace Remote.UI.Tests;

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
            FileOperationMenu.Populate(
                surface,
                fileContext,
                fileCapabilities,
                _ => { },
                transfer,
                uploadTargets);

            CollectionAssert.AreEqual(
                new object?[]
                {
                    SftpText.Open,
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
            Assert.IsFalse(Entry(surface, SftpText.Open).IsEnabled);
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
