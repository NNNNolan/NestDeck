using System.Globalization;
using Avalonia.Automation;
using Avalonia.Controls;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.Core.Connections;
using NestDeck.Core.Files;
using NestDeck.Core.Hosts;
using NestDeck.Models.Sftp;
using NestDeck.Models.Transfers;
using NestDeck.Resources;
using NestDeck.Styles;
using NestDeck.ViewModels.Sftp;
using NestDeck.Views.Sftp;
using Arc = TKCode.Arc;

namespace NestDeck.UI.Tests;

[TestClass]
public sealed class FileOperationUiTests
{
    [TestMethod]
    public async Task Menu_UsesReferenceOrderAndReadOnlyPolicy()
    {
        await UiTestRunner.RunAsync(() =>
        {
            UseTestTheme();
            var host = CreateHost();
            var file = FileEntry(
                "/srv/app/readme.md",
                "readme.md",
                unixMode: UnixFileMode.UserRead);
            var context = Context(host, file);
            var capabilities = FileOperationPolicy.GetCapabilities(
                context,
                transfersAvailable: true,
                contextCurrent: true);

            Assert.IsFalse(capabilities.CanOpen);
            Assert.IsTrue(capabilities.CanTransfer);
            Assert.IsTrue(capabilities.CanShowPermissions);
            Assert.IsFalse(capabilities.CanUpload);
            Assert.IsFalse(capabilities.CanDelete);
            Assert.IsFalse(capabilities.CanRename);
            Assert.IsFalse(capabilities.CanCopy);
            Assert.IsTrue(capabilities.CanCopyPath);
            Assert.IsFalse(capabilities.CanCreateFolder);
            Assert.IsFalse(capabilities.CanRefresh);

            var surface = new Arc.MenuSurface();
            var executed = new List<FileOperationCommand>();
            var transfer = new FileOperationMenuTransfer(
                true,
                TransferText.Download,
                () => executed.Add(FileOperationCommand.Download));
            FileOperationMenu.Populate(
                surface,
                context,
                capabilities,
                executed.Add,
                transfer);

            var upload = Entry(surface, SftpText.UploadMenu);
            var download = Entry(surface, TransferText.Download);
            var delete = Entry(surface, SftpText.Delete);
            var rename = Entry(surface, SftpText.Rename);
            var open = Entry(surface, SftpText.Open);
            var permissions = Entry(surface, SftpText.Permissions);
            var copyPath = Entry(surface, SftpText.CopyPath);
            var newFolder = Entry(surface, SftpText.NewFolder);
            var refresh = Entry(surface, SftpText.Refresh);
            Assert.IsFalse(upload.IsEnabled);
            Assert.IsTrue(download.IsEnabled);
            Assert.IsFalse(delete.IsEnabled);
            Assert.IsFalse(rename.IsEnabled);
            Assert.IsFalse(open.IsEnabled);
            Assert.IsTrue(permissions.IsEnabled);
            Assert.IsTrue(copyPath.IsEnabled);
            Assert.IsFalse(newFolder.IsEnabled);
            Assert.IsFalse(refresh.IsEnabled);

            download.PerformClick();
            permissions.PerformClick();
            copyPath.PerformClick();
            CollectionAssert.AreEqual(
                new[]
                {
                    FileOperationCommand.Download,
                    FileOperationCommand.Permissions,
                    FileOperationCommand.CopyPath,
                },
                executed);

            var mixed = Context(
                host,
                file,
                DirectoryEntry("/srv/app/tools", "tools"));
            var mixedCapabilities =
                FileOperationPolicy.GetCapabilities(
                    mixed,
                    transfersAvailable: true,
                    contextCurrent: true);
            Assert.IsTrue(mixedCapabilities.CanTransfer);
            Assert.IsFalse(mixedCapabilities.CanShowPermissions);
            FileOperationMenu.Populate(
                surface,
                mixed,
                mixedCapabilities,
                executed.Add,
                transfer);
            Assert.IsTrue(
                Entry(surface, TransferText.Download).IsEnabled);

            var directory = DirectoryEntry(
                "/srv/app/tools",
                "tools");
            var directoryCapabilities =
                FileOperationPolicy.GetCapabilities(
                    Context(host, directory),
                    transfersAvailable: true,
                    contextCurrent: true);
            Assert.IsTrue(directoryCapabilities.CanTransfer);
            var directoryWithoutTransfers =
                FileOperationPolicy.GetCapabilities(
                    Context(host, directory),
                    transfersAvailable: false,
                    contextCurrent: true);
            Assert.IsFalse(directoryWithoutTransfers.CanTransfer);
            var unsupported =
                FileOperationPolicy.GetCapabilities(
                    Context(
                        host,
                        new FileEntry(
                            "/srv/app/link",
                            "link",
                            FileEntryKind.SymbolicLink,
                            0,
                            DateTimeOffset.UnixEpoch)),
                    transfersAvailable: true,
                    contextCurrent: true);
            Assert.IsFalse(unsupported.CanTransfer);

            var empty = Context(host);
            var emptyCapabilities =
                FileOperationPolicy.GetCapabilities(
                    empty,
                    transfersAvailable: true,
                    contextCurrent: true);
            FileOperationMenu.Populate(
                surface,
                empty,
                emptyCapabilities,
                executed.Add);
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
            var blankEntries = surface.Items
                .OfType<Arc.MenuEntry>()
                .ToArray();
            Assert.IsTrue(blankEntries.All(entry => !entry.IsEnabled));

            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public async Task Properties_ShowsOnlyFieldsPresentInTheEntry()
    {
        await UiTestRunner.RunAsync(() =>
        {
            UseTestTheme();
            var host = CreateHost();
            var unixMode =
                UnixFileMode.UserRead |
                UnixFileMode.UserWrite |
                UnixFileMode.UserExecute |
                UnixFileMode.GroupRead |
                UnixFileMode.GroupExecute |
                UnixFileMode.OtherRead |
                UnixFileMode.OtherExecute |
                UnixFileMode.SetGroup;
            var remote = FileEntry(
                "/srv/app/readme.md",
                "readme.md",
                size: 2_048,
                permissions: "-rwxr-sr-x",
                userId: 1000,
                groupId: 1001,
                unixMode: unixMode);
            var remoteContent = FilePropertiesDialog.BuildContent(
                Context(host, remote),
                remote);
            var remoteText = TextValues(remoteContent);

            CollectionAssert.Contains(remoteText, remote.Name);
            CollectionAssert.Contains(remoteText, SftpText.Location);
            CollectionAssert.Contains(remoteText, "/srv/app");
            CollectionAssert.Contains(remoteText, SftpText.Size);
            CollectionAssert.Contains(
                remoteText,
                SftpFileItemViewModel.FormatBytes(remote.Size));
            CollectionAssert.Contains(
                remoteText,
                remote.UserId!.Value.ToString(Strings.Culture));
            CollectionAssert.Contains(
                remoteText,
                remote.GroupId!.Value.ToString(Strings.Culture));
            CollectionAssert.Contains(remoteText, SftpText.Permissions);
            CollectionAssert.Contains(
                remoteText,
                Strings.Get("SftpFilePermissionOctal"));
            CollectionAssert.Contains(remoteText, "2755");

            var checkboxes = Descendants(remoteContent)
                .OfType<Arc.Checkbox>()
                .ToArray();
            Assert.AreEqual(12, checkboxes.Length);
            foreach (var checkbox in checkboxes)
            {
                Assert.IsFalse(checkbox.IsEnabled);
            }

            var permissionRows = Descendants(remoteContent)
                .OfType<Grid>()
                .Where(row => row.ColumnDefinitions.Count == 5)
                .Where(row => Descendants(row)
                    .OfType<Arc.Checkbox>()
                    .Any())
                .ToArray();
            Assert.AreEqual(3, permissionRows.Length);
            foreach (var row in permissionRows)
            {
                CollectionAssert.AreEqual(
                    new[] { 84d, 44d, 44d, 44d, 128d },
                    row.ColumnDefinitions
                        .Select(definition => definition.Width.Value)
                        .ToArray());
                Assert.AreEqual(6d, row.ColumnSpacing);
            }

            var owner = SftpText.Owner;
            var group = Strings.Get("SftpFilePermissionGroup");
            var others = Strings.Get("SftpFilePermissionOthers");
            AssertCheckbox(remoteContent, $"{owner} R", expected: true);
            AssertCheckbox(remoteContent, $"{owner} W", expected: true);
            AssertCheckbox(remoteContent, $"{owner} X", expected: true);
            AssertCheckbox(remoteContent, $"{group} R", expected: true);
            AssertCheckbox(remoteContent, $"{group} W", expected: false);
            AssertCheckbox(remoteContent, $"{group} X", expected: true);
            AssertCheckbox(remoteContent, $"{others} R", expected: true);
            AssertCheckbox(remoteContent, $"{others} W", expected: false);
            AssertCheckbox(remoteContent, $"{others} X", expected: true);

            AssertCheckbox(
                remoteContent,
                $"{owner} {Strings.Get("SftpFilePermissionSetUid")}",
                expected: false);
            AssertCheckbox(
                remoteContent,
                $"{group} {Strings.Get("SftpFilePermissionSetGid")}",
                expected: true);
            AssertCheckbox(
                remoteContent,
                $"{others} {Strings.Get("SftpFilePermissionSticky")}",
                expected: false);
            Assert.IsFalse(
                remoteText.Contains(
                    SftpText.Modified,
                    StringComparer.Ordinal));
            Assert.IsFalse(
                remoteText.Contains(
                    SftpText.Kind(FileEntryKind.File),
                    StringComparer.Ordinal));

            var local = FileEntry(
                @"C:\Users\operator\readme.txt",
                "readme.txt",
                size: 512);
            var localText = TextValues(
                FilePropertiesDialog.BuildContent(
                    Context(null, local),
                    local));
            CollectionAssert.Contains(localText, local.Name);
            CollectionAssert.Contains(localText, SftpText.Location);
            CollectionAssert.Contains(localText, SftpText.Size);
            Assert.IsFalse(
                localText.Contains(
                    SftpText.OwnerUid,
                    StringComparer.Ordinal));
            Assert.IsFalse(
                localText.Contains(
                    SftpText.GroupGid,
                    StringComparer.Ordinal));
            Assert.IsFalse(
                localText.Contains(
                    SftpText.Permissions,
                    StringComparer.Ordinal));
            Assert.IsFalse(
                localText.Contains(
                    SftpText.Modified,
                    StringComparer.Ordinal));

            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public async Task Properties_DoesNotInventPermissionsWhenUnixModeIsUnknown()
    {
        await UiTestRunner.RunAsync(() =>
        {
            UseTestTheme();
            var host = CreateHost();
            var entry = FileEntry(
                "/srv/app/readme.md",
                "readme.md",
                permissions: "-rw-r--r--",
                userId: 0,
                groupId: 0);
            var content = FilePropertiesDialog.BuildContent(
                Context(host, entry),
                entry);
            var text = TextValues(content);

            Assert.AreEqual(
                0,
                Descendants(content).OfType<Arc.Checkbox>().Count());
            Assert.IsFalse(
                text.Contains(
                    SftpText.Permissions,
                    StringComparer.Ordinal));
            Assert.IsFalse(
                text.Contains(
                    Strings.Get("SftpFilePermissionOctal"),
                    StringComparer.Ordinal));
            Assert.IsFalse(
                text.Contains("0644", StringComparer.Ordinal));

            return Task.CompletedTask;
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

    private static string[] TextValues(Control root)
    {
        return Descendants(root)
            .SelectMany(control => control switch
            {
                TextBlock block =>
                    new[] { block.Text ?? string.Empty },
                Arc.Input input =>
                    new[]
                    {
                        input.Label ?? string.Empty,
                        input.Text ?? string.Empty,
                    },
                _ => Array.Empty<string>(),
            })
            .Where(text => text.Length > 0)
            .ToArray();
    }

    private static void AssertCheckbox(
        Control root,
        string name,
        bool expected)
    {
        var checkbox = Descendants(root)
            .OfType<Arc.Checkbox>()
            .Single(item => string.Equals(
                AutomationProperties.GetName(item),
                name,
                StringComparison.Ordinal));
        Assert.AreEqual<bool?>(expected, checkbox.IsChecked);
    }

    private static IEnumerable<Control> Descendants(Control root)
    {
        yield return root;
        if (root is Panel panel)
        {
            foreach (var child in panel.Children)
            {
                foreach (var descendant in Descendants(child))
                {
                    yield return descendant;
                }
            }
        }
    }

    private static FileOperationContext Context(
        HostProfile? host,
        params FileEntry[] items)
    {
        var style = items.Length > 0 &&
                    items[0].Path.Contains('\\')
            ? FilePathStyle.Windows
            : FilePathStyle.Posix;
        return new FileOperationContext(
            Guid.NewGuid(),
            host,
            RemoteGeneration: 1,
            NavigationRevision: 1,
            SourceDirectory: items.Length == 0
                ? "/srv/app"
                : SftpPathRules.GetParent(
                    items[0].Path,
                    style) ?? "/srv/app",
            Items: items);
    }

    private static HostProfile CreateHost()
    {
        return new HostProfile
        {
            Id = Guid.NewGuid(),
            Name = "atlas-prod-01",
            Address = "192.0.2.180",
            Port = 22,
            Username = "ops",
            Protocol = ConnectionProtocol.Ssh,
            Tags = [],
            Notes = string.Empty,
        };
    }

    private static FileEntry FileEntry(
        string path,
        string name,
        long size = 10,
        string? permissions = null,
        int? userId = null,
        int? groupId = null,
        UnixFileMode? unixMode = null)
    {
        return new FileEntry(
            path,
            name,
            FileEntryKind.File,
            size,
            DateTimeOffset.UnixEpoch,
            permissions,
            userId,
            groupId,
            unixMode);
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
            1000);
    }

    private static void UseTestTheme()
    {
        Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
        Palette.Apply(dark: false);
    }
}
