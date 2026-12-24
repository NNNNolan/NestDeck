using System.Diagnostics;
using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.Core.Connections;
using NestDeck.Core.Files;
using NestDeck.Core.Hosts;
using NestDeck.Data.Hosts;
using NestDeck.Services.Files;
using NestDeck.Services.Hosts;
using NestDeck.Sftp;
using NestDeck.Transfers;
using NestDeck.Models.Sftp;
using NestDeck.Resources;
using NestDeck.Styles;
using NestDeck.ViewModels.Sessions;
using NestDeck.ViewModels.Sftp;
using NestDeck.ViewModels.Workspace;
using NestDeck.Views.Sftp;
using NestDeck.Views.Workspace;
using Arc = TKCode.Arc;
using MediaPath = Avalonia.Controls.Shapes.Path;

namespace NestDeck.UI.Tests;

[TestClass]
public sealed class SftpVisualUiTests
{
    private const double PrototypeWidth = 1440;
    private const double PrototypeHeight = 900;
    private const double MinimumWidth = 900;
    private const double MinimumHeight = 600;

    private static readonly string[] LocalFileNames =
    [
        "config.d",
        "README.md",
        "release.tar.gz",
        "photo.png",
        "Dockerfile",
        "server.bin",
    ];

    private static readonly (string Name, SftpFileSymbol Symbol)[] RemoteIconCases =
    [
        ("config.d", SftpFileSymbol.Folder),
        ("README.md", SftpFileSymbol.Description),
        ("release.tar.gz", SftpFileSymbol.Archive),
        ("photo.png", SftpFileSymbol.Image),
        ("README-link.md", SftpFileSymbol.Link),
        ("Dockerfile", SftpFileSymbol.Config),
        ("server.bin", SftpFileSymbol.Draft),
    ];

    private static readonly string[] CoreToolNames =
    [
        "SwitchButton",
        "BackButton",
        "ForwardButton",
        "UpButton",
        "Filter",
        "TransferButton",
        "AddPaneButton",
        "ClosePaneButton",
    ];

    private static readonly DateTimeOffset SampleModified =
        new(2026, 12, 5, 10, 42, 0, TimeSpan.Zero);

    private static readonly IReadOnlyList<FileEntry> RemoteFiles =
    [
        Entry("config.d", FileEntryKind.Directory, 0, "drwxr-xr-x"),
        Entry("README.md", FileEntryKind.File, 2_162, "-rw-r--r--"),
        Entry("release.tar.gz", FileEntryKind.File, 1_378_291, "-rw-r--r--"),
        Entry("photo.png", FileEntryKind.File, 48_520, "-rw-r--r--"),
        Entry("README-link.md", FileEntryKind.SymbolicLink, 0, "lrwxrwxrwx"),
        Entry("Dockerfile", FileEntryKind.File, 412, "-rw-r--r--"),
        Entry("server.bin", FileEntryKind.File, 8_192, "-rw-r--r--"),
    ];

    private string _testDirectory = null!;
    private string _localDirectory = null!;
    private SqliteHostStore _hostStore = null!;
    private UiMemorySecretStore _secretStore = null!;
    private HostLibraryService _service = null!;

    [TestInitialize]
    public void Initialize()
    {
        _testDirectory = Path.Combine(
            Path.GetTempPath(),
            "NestDeck.UI.Tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_testDirectory);

        _localDirectory = Path.Combine(_testDirectory, "local");
        Directory.CreateDirectory(_localDirectory);
        CreateLocalFiles(_localDirectory);

        _hostStore = new SqliteHostStore(Path.Combine(_testDirectory, "remote.db"));
        _secretStore = new UiMemorySecretStore();
        _service = new HostLibraryService(_hostStore, _secretStore);
    }

    [TestCleanup]
    public void Cleanup()
    {
        _service.Dispose();
        _secretStore.Dispose();
        _hostStore.Dispose();
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_testDirectory))
        {
            Directory.Delete(_testDirectory, recursive: true);
        }
    }

    [DataTestMethod]
    [DataRow(false, "light")]
    [DataRow(true, "dark")]
    public async Task WorkspaceSftp_RendersPrototypeStatesAndFitsMinimumWindow(
        bool dark,
        string theme)
    {
        var host = await CreateHostAsync();
        var screenshotDirectory = Path.Combine(
            FindRepositoryRoot(),
            "artifacts",
            "ui-snapshots");
        Directory.CreateDirectory(screenshotDirectory);

        await RunUiAsync(async () =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("zh-Hans"));
            Palette.Apply(dark);

            var factory = new FakeSftpConnectionFactory();
            var browser = new SftpBrowserViewModel(
                _service,
                new LocalFileSystem(),
                factory,
                _localDirectory);
            var workspace = new WorkspaceViewModel(
                _service,
                new UiSshConnectionFactory(),
                sftpBrowser: browser);
            var window = new WorkspaceWindow(workspace)
            {
                Width = PrototypeWidth,
                Height = PrototypeHeight,
            };
            var closed = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            window.Closed += (_, _) => closed.TrySetResult();

            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();

                await workspace.ShowSftpCommand.ExecuteAsync(null);
                await WaitUntilAsync(
                    () => workspace.IsSftpVisible &&
                          browser.Panes.Count == 2 &&
                          browser.Panes[0].IsReady &&
                          browser.SshHosts.Any(candidate => candidate.Id == host.Id) &&
                          HasText(window, "README.md"),
                    "The initial SFTP page did not render.");

                AssertInitialState(browser, window, host);
                CaptureScreenshot(
                    window,
                    screenshotDirectory,
                    $"sftp-{theme}.png",
                    PrototypeWidth,
                    PrototypeHeight);

                window.Width = MinimumWidth;
                window.Height = MinimumHeight;
                await WaitUntilAsync(
                    () => Math.Abs(window.ClientSize.Width - MinimumWidth) <= 0.5 &&
                          Math.Abs(window.ClientSize.Height - MinimumHeight) <= 0.5,
                    "The SFTP workspace did not reach 900x600.");
                Dispatcher.UIThread.RunJobs();
                AssertCoreToolsFit(window);
                CaptureScreenshot(
                    window,
                    screenshotDirectory,
                    $"sftp-minimum-{theme}.png",
                    MinimumWidth,
                    MinimumHeight);

                window.Width = PrototypeWidth;
                window.Height = PrototypeHeight;
                await WaitUntilAsync(
                    () => Math.Abs(window.ClientSize.Width - PrototypeWidth) <= 0.5 &&
                          Math.Abs(window.ClientSize.Height - PrototypeHeight) <= 0.5,
                    "The SFTP workspace did not return to 1440x900.");

                await workspace.ConnectHostAsync(host);
                await WaitUntilAsync(
                    () => browser.Panes.Any(
                              pane => pane.Host?.Id == host.Id && pane.IsReady) &&
                          HasText(window, "README-link.md"),
                    "The connected SFTP pane did not render.");
                Dispatcher.UIThread.RunJobs();

                AssertConnectedState(browser, window, host);
                Assert.AreEqual(1, factory.ConnectCount);
                CaptureScreenshot(
                    window,
                    screenshotDirectory,
                    $"sftp-connected-{theme}.png",
                    PrototypeWidth,
                    PrototypeHeight);
            }
            finally
            {
                await workspace.DisposeAsync();
                window.Close();
                await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Dispatcher.UIThread.RunJobs();
            }
        });
    }

    [DataTestMethod]
    [DataRow(1440, 900, false, "light")]
    [DataRow(1440, 900, true, "dark")]
    [DataRow(900, 600, false, "light")]
    [DataRow(900, 600, true, "dark")]
    public async Task WorkspaceSftp_InteractiveStates_CaptureMenuPathAndPermissionEvidence(
        int width,
        int height,
        bool dark,
        string theme)
    {
        var host = await CreateHostAsync();
        var screenshotDirectory = Path.Combine(
            FindRepositoryRoot(),
            "artifacts",
            "verify",
            "sftp-reference-menu");
        Directory.CreateDirectory(screenshotDirectory);

        await RunUiAsync(async () =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("zh-Hans"));
            Palette.Apply(dark);

            var remote = new UiSftpDirectorySession
            {
                WorkingDirectory = "/srv/app",
            };
            remote.SetEntries(
                "/srv/app",
                RemoteFiles.Select(AddEditableMetadata).ToArray());
            var factory = new UiSftpConnectionFactory();
            factory.EnqueueSession(remote);
            var queue = new RecordingTransferQueue();
            var interaction = new SshConnectionInteractionViewModel();
            var browser = new SftpBrowserViewModel(
                _service,
                new LocalFileSystem(),
                factory,
                _localDirectory,
                new SftpFileOperations(new FileCopier()));
            browser.ConfigureTransfers(queue, interaction);
            var workspace = new WorkspaceViewModel(
                _service,
                new UiSshConnectionFactory(),
                sftpBrowser: browser);
            var window = new WorkspaceWindow(workspace)
            {
                Width = width,
                Height = height,
            };
            var closed = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            window.Closed += (_, _) => closed.TrySetResult();

            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();

                await workspace.ShowSftpCommand.ExecuteAsync(null);
                await WaitUntilAsync(
                    () =>
                        workspace.IsSftpVisible &&
                        browser.Panes.Count == 2 &&
                        browser.Panes[0].IsReady,
                    "The SFTP page did not render.");
                await workspace.ConnectHostAsync(host);
                await WaitUntilAsync(
                    () => browser.Panes.Any(
                              pane =>
                                  pane.Host?.Id == host.Id &&
                                  pane.IsReady &&
                                  pane.VisibleFiles.Any(
                                      file => file.Name == "README.md")) &&
                          HasText(window, "README.md"),
                    "The remote SFTP pane did not render.");

                if (width == MinimumWidth)
                {
                    var local = browser.Panes.Single(pane => pane.IsLocal);
                    await browser.ClosePaneAsync(local);
                    await WaitUntilAsync(
                        () => browser.Panes.Count == 1 &&
                              browser.Panes[0].IsReady,
                        "The remote SFTP pane did not expand after closing the local pane.");
                }

                await CaptureInteractiveStatesAsync(
                    window,
                    browser,
                    screenshotDirectory,
                    width,
                    height,
                    theme);
            }
            finally
            {
                await workspace.DisposeAsync();
                interaction.Dispose();
                window.Close();
                await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Dispatcher.UIThread.RunJobs();
                Palette.Apply(dark: false);
                Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
            }
        });
    }

    private Task<HostProfile> CreateHostAsync()
    {
        return _service.CreateAsync(new HostProfile
        {
            Name = "atlas-prod-01",
            Address = "192.0.2.80",
            Port = 22,
            Username = "ops",
            Protocol = ConnectionProtocol.Ssh,
            Tags = [],
            Notes = string.Empty,
            SshOptions = new SshOptions
            {
                DefaultEntry = SshDefaultEntry.Sftp,
                SftpStartupPath = "/srv/app",
            },
        });
    }

    private static void CreateLocalFiles(string directory)
    {
        Directory.CreateDirectory(Path.Combine(directory, "config.d"));
        File.WriteAllText(
            Path.Combine(directory, "README.md"),
            "# Temporary local sample\n");
        File.WriteAllBytes(
            Path.Combine(directory, "release.tar.gz"),
            new byte[4_096]);
        File.WriteAllBytes(
            Path.Combine(directory, "photo.png"),
            new byte[2_048]);
        File.WriteAllText(
            Path.Combine(directory, "Dockerfile"),
            "FROM scratch\n");
        File.WriteAllBytes(
            Path.Combine(directory, "server.bin"),
            new byte[1_024]);
    }

    private static FileEntry Entry(
        string name,
        FileEntryKind kind,
        long size,
        string permissions)
    {
        return new FileEntry(
            $"/srv/app/{name}",
            name,
            kind,
            size,
            SampleModified,
            permissions,
            1000);
    }

    private static FileEntry AddEditableMetadata(FileEntry entry)
    {
        var mode = entry.Kind == FileEntryKind.Directory
            ? UnixFileMode.UserRead |
              UnixFileMode.UserWrite |
              UnixFileMode.UserExecute |
              UnixFileMode.GroupRead |
              UnixFileMode.GroupExecute |
              UnixFileMode.OtherRead |
              UnixFileMode.OtherExecute
            : UnixFileMode.UserRead |
              UnixFileMode.UserWrite |
              UnixFileMode.GroupRead |
              UnixFileMode.OtherRead;
        return entry with
        {
            UserId = 1000,
            GroupId = 1000,
            UnixMode = mode,
        };
    }

    private static async Task CaptureInteractiveStatesAsync(
        Window window,
        SftpBrowserViewModel browser,
        string screenshotDirectory,
        double width,
        double height,
        string theme)
    {
        var source = browser.Panes.Single(
            pane => pane.IsRemote && pane.IsReady);
        var sourceView = FindPaneView(window, source);
        var file = source.VisibleFiles.Single(
            candidate => candidate.Name == "README.md");
        var table = sourceView.TableControl;
        var menu = Arc.ContextMenu.GetMenu(table);
        Assert.IsNotNull(
            menu,
            "The SFTP file table did not expose its context menu.");

        source.SelectedItems.Clear();
        source.SelectedItems.Add(file);
        OpenFileMenu(menu, table);
        await WaitUntilAsync(
            () => menu.IsOpen &&
                  menu.Items.OfType<Arc.MenuEntry>().Count() == 9 &&
                  menu.Items.OfType<Arc.MenuEntrySeparator>().Count() == 1 &&
                  MenuShows(
                      menu,
                      SftpText.Edit,
                      SftpText.SendToOther,
                      SftpText.Rename,
                      SftpText.Permissions,
                      SftpText.CopyPath,
                      SftpText.Delete,
                      SftpText.NewFolder,
                      SftpText.UploadMenu,
                      SftpText.Refresh),
            "The file context menu did not render nine entries and one separator.");
        CollectionAssert.AreEqual(
            new object?[]
            {
                SftpText.Edit,
                SftpText.SendToOther,
                SftpText.Rename,
                SftpText.Permissions,
                SftpText.CopyPath,
                SftpText.Delete,
                SftpText.NewFolder,
                SftpText.UploadMenu,
                SftpText.Refresh,
            },
            menu.Items
                .OfType<Arc.MenuEntry>()
                .Select(entry => entry.Header)
                .ToArray());
        Assert.IsInstanceOfType<Arc.MenuEntrySeparator>(
            menu.Items[6]);
        AssertMainFileTableIsReadable(window, sourceView);
        await SettleVisualAsync();
        CaptureScreenshot(
            window,
            screenshotDirectory,
            $"sftp-file-menu-{width:0}x{height:0}-{theme}.png",
            width,
            height);
        var menuScroll = FindMenuScroll(menu);
        menuScroll.Offset = new Vector(
            menuScroll.Offset.X,
            Math.Max(
                0,
                menuScroll.Extent.Height -
                menuScroll.Viewport.Height));
        await SettleVisualAsync();
        var refresh = menu.GetVisualDescendants()
            .OfType<TextBlock>()
            .Single(block =>
                block.IsEffectivelyVisible &&
                string.Equals(
                    block.Text,
                    SftpText.Refresh,
                    StringComparison.Ordinal));
        var refreshOrigin = refresh.TranslatePoint(
            new Point(0, 0),
            menuScroll);
        Assert.IsNotNull(
            refreshOrigin,
            "The Refresh menu row is not inside the menu viewport.");
        Assert.IsTrue(
            refreshOrigin.Value.Y >= -0.5 &&
            refreshOrigin.Value.Y + refresh.Bounds.Height <=
                menuScroll.Bounds.Height + 0.5,
            "The Refresh menu row remained clipped after scrolling.");
        CaptureScreenshot(
            window,
            screenshotDirectory,
            $"sftp-file-menu-bottom-{width:0}x{height:0}-{theme}.png",
            width,
            height);

        menu.Close(false);
        await WaitUntilAsync(
            () => !menu.IsOpen,
            "The file context menu did not close.");

        source.SelectedItems.Clear();
        OpenFileMenu(menu, table);
        await WaitUntilAsync(
            () => menu.IsOpen &&
                  menu.Items.Count == 3 &&
                  menu.Items.OfType<Arc.MenuEntry>().Count() == 3 &&
                  MenuShows(
                      menu,
                      SftpText.NewFolder,
                      SftpText.UploadMenu,
                      SftpText.Refresh),
            "The blank context menu did not render three entries.");
        CollectionAssert.AreEqual(
            new object?[]
            {
                SftpText.NewFolder,
                SftpText.UploadMenu,
                SftpText.Refresh,
            },
            menu.Items
                .OfType<Arc.MenuEntry>()
                .Select(entry => entry.Header)
                .ToArray());
        await SettleVisualAsync();
        CaptureScreenshot(
            window,
            screenshotDirectory,
            $"sftp-blank-menu-{width:0}x{height:0}-{theme}.png",
            width,
            height);

        menu.Close(false);
        await WaitUntilAsync(
            () => !menu.IsOpen,
            "The blank context menu did not close.");

        var pathBar = FindNamed<PathBar>(sourceView, "PathBar");
        pathBar.BeginEdit();
        Dispatcher.UIThread.RunJobs();
        Assert.IsTrue(
            pathBar.IsEditing && pathBar.Editor.IsVisible,
            "The path bar did not enter edit mode.");
        CaptureScreenshot(
            window,
            screenshotDirectory,
            $"sftp-path-edit-{width:0}x{height:0}-{theme}.png",
            width,
            height);
        PressEscape(window);
        await WaitUntilAsync(
            () => !pathBar.IsEditing,
            "The path bar did not leave edit mode.");

        source.SelectedItems.Clear();
        source.SelectedItems.Add(file);
        OpenFileMenu(menu, table);
        await WaitUntilAsync(
            () => menu.IsOpen &&
                  menu.Items.OfType<Arc.MenuEntry>().Any(
                      entry =>
                          string.Equals(
                              entry.Header as string,
                              SftpText.Permissions,
                              StringComparison.Ordinal) &&
                          entry.IsEnabled),
            "The permissions menu entry did not become available.");
        menu.Items
            .OfType<Arc.MenuEntry>()
            .Single(entry =>
                string.Equals(
                    entry.Header as string,
                    SftpText.Permissions,
                    StringComparison.Ordinal))
            .PerformClick();

        var dialog = await WaitForDialogAsync(window);
        var ownerExecute = dialog.GetVisualDescendants()
            .OfType<Arc.Checkbox>()
            .Single(checkbox =>
                string.Equals(
                    AutomationProperties.GetName(checkbox),
                    $"{SftpText.Owner} X",
                    StringComparison.Ordinal));
        Assert.IsTrue(
            ownerExecute.IsEnabled,
            "The property dialog did not expose editable permissions.");
        ownerExecute.IsChecked = true;
        await WaitUntilAsync(
            () =>
            {
                Dispatcher.UIThread.RunJobs();
                return dialog.GetVisualDescendants()
                    .OfType<Arc.Button>()
                    .Any(button =>
                        button.IsEffectivelyVisible &&
                        button.IsEnabled &&
                        Equals(
                            button.Content,
                            Strings.Get("SftpFilePermissionApply")));
            },
            "The permission Apply action did not become available.");
        await DialogLayoutAssertions.WaitForActionsInsideAsync(
            window,
            dialog,
            Strings.Get("Cancel"),
            Strings.Get("SftpFilePermissionApply"));
        CaptureScreenshot(
            window,
            screenshotDirectory,
            $"sftp-permissions-apply-{width:0}x{height:0}-{theme}.png",
            width,
            height);

        PressEscape(window);
        await WaitUntilAsync(
            () => FindVisibleDialog(window) is null,
            "The editable properties dialog did not close.");
    }

    private static void AssertMainFileTableIsReadable(
        Window window,
        SftpPaneView paneView)
    {
        var table = paneView.TableControl;
        Assert.IsTrue(
            table.IsEffectivelyVisible,
            "The main file table is not visible.");
        Assert.AreEqual(
            5,
            table.Columns.Count,
            "The remote file table must expose all five columns.");
        Assert.IsTrue(
            table.Bounds.Width >= 520,
            $"The file table width {table.Bounds.Width} clips the remote columns.");
        AssertRectInside(
            GetWindowBounds(table, window),
            GetWindowBounds(paneView, window),
            "Main file table");
        AssertRectInside(
            GetWindowBounds(table, window),
            new Rect(new Point(0, 0), window.ClientSize),
            "Main file table");
    }

    private static SftpPaneView FindPaneView(
        Window window,
        SftpPaneViewModel pane)
    {
        return window.GetVisualDescendants()
            .OfType<SftpPaneView>()
            .Single(view =>
                view.GetVisualDescendants()
                    .OfType<Arc.Table>()
                    .Any(table =>
                        ReferenceEquals(table.ItemsSource, pane.VisibleFiles)));
    }

    private static void OpenFileMenu(
        Arc.MenuSurface menu,
        Control anchor)
    {
        menu.OpenAt(
            anchor,
            new Point(12, 18),
            Arc.MenuOpenFocus.Surface);
        Dispatcher.UIThread.RunJobs();
    }

    private static bool MenuShows(
        Arc.MenuSurface menu,
        params string[] labels)
    {
        Dispatcher.UIThread.RunJobs();
        var visible = menu.GetVisualDescendants()
            .OfType<TextBlock>()
            .Where(block => block.IsEffectivelyVisible)
            .Select(block => block.Text)
            .Where(text => text is not null)
            .ToHashSet(StringComparer.Ordinal);
        return labels.All(visible.Contains);
    }

    private static ScrollViewer FindMenuScroll(
        Arc.MenuSurface menu)
    {
        return menu.GetVisualAncestors()
            .Concat(menu.GetVisualDescendants())
            .OfType<ScrollViewer>()
            .FirstOrDefault(scroll =>
                scroll.Extent.Height > scroll.Viewport.Height)
            ?? throw new AssertFailedException(
                "The menu did not expose a scrollable viewport.");
    }

    private static async Task SettleVisualAsync()
    {
        await Task.Delay(400);
        Dispatcher.UIThread.RunJobs();
    }

    private static void PressEscape(Window window)
    {
        window.KeyPress(
            Key.Escape,
            RawInputModifiers.None,
            PhysicalKey.Escape,
            string.Empty);
        window.KeyRelease(
            Key.Escape,
            RawInputModifiers.None,
            PhysicalKey.Escape,
            string.Empty);
        Dispatcher.UIThread.RunJobs();
    }

    private static async Task<Arc.DialogSurface> WaitForDialogAsync(
        Window window)
    {
        Arc.DialogSurface? dialog = null;
        await WaitUntilAsync(
            () =>
            {
                Dispatcher.UIThread.RunJobs();
                dialog = FindVisibleDialog(window);
                return dialog is not null;
            },
            "The native Arc properties dialog did not open.");
        return dialog!;
    }

    private static Arc.DialogSurface? FindVisibleDialog(Window window)
    {
        return window.GetVisualDescendants()
            .OfType<Arc.DialogSurface>()
            .SingleOrDefault(surface => surface.IsEffectivelyVisible);
    }

    private static void AssertInitialState(
        SftpBrowserViewModel browser,
        Window window,
        HostProfile host)
    {
        Assert.AreEqual(2, browser.Panes.Count);
        Assert.IsTrue(browser.Panes[0].IsLocal);
        Assert.IsTrue(browser.Panes[0].IsReady);
        Assert.IsTrue(browser.Panes[1].IsPending);
        Assert.IsTrue(
            browser.SshHosts.Any(candidate => candidate.Id == host.Id));
        Assert.IsTrue(
            browser.SshHosts.All(candidate =>
                candidate.Protocol == ConnectionProtocol.Ssh));

        foreach (var name in LocalFileNames)
        {
            Assert.IsTrue(
                browser.Panes[0].VisibleFiles.Any(file => file.Name == name),
                $"Local file '{name}' was missing from the view model.");
            Assert.IsTrue(
                HasText(window, name),
                $"Local file name '{name}' was not displayed as text.");
        }

        var paneViews = window.GetVisualDescendants()
            .OfType<SftpPaneView>()
            .ToArray();
        Assert.AreEqual(2, paneViews.Length);
        Assert.IsTrue(paneViews.All(view => view.IsEffectivelyVisible));
    }

    private static void AssertConnectedState(
        SftpBrowserViewModel browser,
        Window window,
        HostProfile host)
    {
        var remotePane = browser.Panes.Single(
            pane => pane.Host?.Id == host.Id);
        Assert.AreEqual("/srv/app", remotePane.CurrentPath);
        Assert.IsTrue(remotePane.IsReady);

        foreach (var (name, expectedSymbol) in RemoteIconCases)
        {
            var entry = RemoteFiles.Single(file => file.Name == name);
            Assert.AreEqual(
                expectedSymbol,
                SftpFileSymbols.For(entry),
                $"The icon mapping for '{name}' changed.");
            var geometry = SftpFileSymbols.GetGeometry(expectedSymbol);
            Assert.IsTrue(
                geometry.Bounds.Width > 0 && geometry.Bounds.Height > 0,
                $"The local Material Symbol resource for '{expectedSymbol}' did not load.");
        }

        Assert.IsTrue(
            window.GetVisualDescendants()
                .OfType<MediaPath>()
                .Any(path =>
                    path.IsEffectivelyVisible &&
                    path.Classes.Contains("file-type-primary")),
            "The rendered file list did not contain a visible Material Symbol icon.");

        foreach (var (name, _) in RemoteIconCases)
        {
            Assert.IsTrue(
                remotePane.VisibleFiles.Any(file => file.Name == name),
                $"Remote file '{name}' was missing from the view model.");
            Assert.IsTrue(
                HasText(window, name),
                $"Remote file name '{name}' was not displayed as text.");
        }
    }

    private static void AssertCoreToolsFit(Window window)
    {
        var windowBounds = new Rect(new Point(0, 0), window.ClientSize);
        var paneViews = window.GetVisualDescendants()
            .OfType<SftpPaneView>()
            .ToArray();
        Assert.AreEqual(2, paneViews.Length);

        foreach (var paneView in paneViews)
        {
            var paneBounds = GetWindowBounds(paneView, window);
            AssertRectInside(paneBounds, windowBounds, "SFTP pane");
            foreach (var name in CoreToolNames)
            {
                var control = FindNamed<Control>(paneView, name);
                Assert.IsTrue(
                    control.IsEffectivelyVisible,
                    $"Core SFTP control '{name}' is not visible at 900x600.");
                Assert.IsTrue(
                    control.Bounds.Width > 0.5 && control.Bounds.Height > 0.5,
                    $"Core SFTP control '{name}' has no rendered size.");
                var bounds = GetWindowBounds(control, window);
                AssertRectInside(bounds, paneBounds, name);
                AssertRectInside(bounds, windowBounds, name);
                AssertNotClipped(control, window, name);
            }
        }
    }

    private static void CaptureScreenshot(
        Window window,
        string directory,
        string fileName,
        double expectedWidth,
        double expectedHeight)
    {
        Dispatcher.UIThread.RunJobs();
        using var frame = window.CaptureRenderedFrame();
        if (frame is null)
        {
            Assert.Fail($"No rendered frame was captured for {fileName}.");
            return;
        }

        Assert.AreEqual(
            (int)Math.Round(expectedWidth),
            frame.PixelSize.Width,
            $"{fileName} width");
        Assert.AreEqual(
            (int)Math.Round(expectedHeight),
            frame.PixelSize.Height,
            $"{fileName} height");

        var path = Path.Combine(directory, fileName);
        frame.Save(path);
        Assert.IsTrue(
            new FileInfo(path).Length > 1_024,
            $"{fileName} should contain rendered content.");
    }

    private static bool HasText(Visual root, string text)
    {
        return root.GetVisualDescendants()
            .OfType<TextBlock>()
            .Any(block => block.IsEffectivelyVisible && block.Text == text);
    }

    private static T FindNamed<T>(Visual root, string name)
        where T : Control
    {
        return root.GetVisualDescendants()
            .OfType<T>()
            .SingleOrDefault(control => control.Name == name)
            ?? throw new AssertFailedException(
                $"The control '{name}' was not found.");
    }

    private static Rect GetWindowBounds(Control control, Window window)
    {
        var origin = control.TranslatePoint(new Point(0, 0), window);
        Assert.IsNotNull(
            origin,
            $"{control.GetType().Name} is not attached to the window.");
        return new Rect(origin.Value, control.Bounds.Size);
    }

    private static void AssertRectInside(Rect inner, Rect outer, string label)
    {
        const double tolerance = 0.5;
        Assert.IsTrue(
            inner.Left >= outer.Left - tolerance &&
            inner.Top >= outer.Top - tolerance &&
            inner.Right <= outer.Right + tolerance &&
            inner.Bottom <= outer.Bottom + tolerance,
            $"{label} bounds {inner} exceed {outer}.");
    }

    private static void AssertNotClipped(
        Control control,
        Window window,
        string label)
    {
        var bounds = GetWindowBounds(control, window);
        foreach (var ancestor in control.GetVisualAncestors()
                     .OfType<Control>()
                     .TakeWhile(ancestor => !ReferenceEquals(ancestor, window)))
        {
            if (!ancestor.ClipToBounds)
            {
                continue;
            }

            AssertRectInside(
                bounds,
                GetWindowBounds(ancestor, window),
                $"{label} clipped by {ancestor.GetType().Name}");
        }
    }

    private static async Task RunUiAsync(Func<Task> action)
    {
        await UiTestRunner.RunAsync(action);
    }

    private static async Task WaitUntilAsync(
        Func<bool> condition,
        string failureMessage)
    {
        var stopwatch = Stopwatch.StartNew();
        while (!condition())
        {
            if (stopwatch.Elapsed > TimeSpan.FromSeconds(5))
            {
                Assert.Fail(failureMessage);
            }

            await Task.Delay(25);
        }
    }

    private static string FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory);
             directory is not null;
             directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "NestDeck.slnx")))
            {
                return directory.FullName;
            }
        }

        throw new DirectoryNotFoundException(
            "Could not locate the repository root.");
    }

    private sealed class FakeSftpConnectionFactory : ISftpConnectionFactory
    {
        public int ConnectCount { get; private set; }

        public ValueTask<ISftpDirectorySession> ConnectSftpAsync(
            HostProfile host,
            ISshConnectionInteraction interaction,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(host);
            ArgumentNullException.ThrowIfNull(interaction);
            cancellationToken.ThrowIfCancellationRequested();
            ConnectCount++;
            return ValueTask.FromResult<ISftpDirectorySession>(
                new FakeSftpDirectorySession());
        }
    }

    private sealed class FakeSftpDirectorySession : ISftpDirectorySession
    {
        private int _disposed;

        public bool IsConnected => Volatile.Read(ref _disposed) == 0;

        public string WorkingDirectory => "/srv/app";

        public ValueTask<IReadOnlyList<FileEntry>> ListAsync(
            string path,
            CancellationToken cancellationToken)
        {
            ObjectDisposedException.ThrowIf(
                Volatile.Read(ref _disposed) != 0,
                this);
            ArgumentException.ThrowIfNullOrWhiteSpace(path);
            if (!path.StartsWith('/'))
            {
                throw new ArgumentException(
                    "A fake SFTP path must be absolute POSIX.",
                    nameof(path));
            }

            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(RemoteFiles);
        }

        public ValueTask DisposeAsync()
        {
            Interlocked.Exchange(ref _disposed, 1);
            return ValueTask.CompletedTask;
        }
    }
}
