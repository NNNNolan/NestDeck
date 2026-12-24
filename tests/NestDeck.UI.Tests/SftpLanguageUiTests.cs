using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.Core.Connections;
using NestDeck.Core.Files;
using NestDeck.Core.Hosts;
using NestDeck.Data.Hosts;
using NestDeck.Services.Hosts;
using NestDeck.Sftp;
using NestDeck.Models.Sftp;
using NestDeck.Resources;
using NestDeck.Styles;
using NestDeck.ViewModels.Sessions;
using NestDeck.ViewModels.Sftp;
using NestDeck.Views.Sessions;
using NestDeck.Views.Sftp;
using Arc = TKCode.Arc;

namespace NestDeck.UI.Tests;

[TestClass]
public sealed class SftpLanguageUiTests
{
    private CultureInfo _originalCulture = null!;

    [TestInitialize]
    public void Initialize()
    {
        _originalCulture = Strings.Culture;
    }

    [TestCleanup]
    public void Cleanup()
    {
        Strings.UseCulture(_originalCulture);
    }

    [TestMethod]
    public async Task Browser_OnlineCultureSwitchRefreshesChromeWithoutReloadingPanes()
    {
        var testDirectory = Path.Combine(
            Path.GetTempPath(),
            "NestDeck.UI.Tests",
            Guid.NewGuid().ToString("N"));
        var localDirectory = Path.Combine(testDirectory, "local");
        Directory.CreateDirectory(localDirectory);
        await File.WriteAllTextAsync(
            Path.Combine(localDirectory, "local.txt"),
            "local");
        using var hostStore = new SqliteHostStore(
            Path.Combine(testDirectory, "remote.db"));
        using var secrets = new UiMemorySecretStore();
        using var hosts = new HostLibraryService(hostStore, secrets);

        try
        {
            await UiTestRunner.RunAsync(async () =>
            {
                UseTestTheme(CultureInfo.GetCultureInfo("en"));

                var session = new UiSftpDirectorySession
                {
                    WorkingDirectory = "/srv/app",
                };
                session.SetEntries(
                    "/srv/app",
                    FileEntry("/srv/app/keep.txt", "keep.txt"),
                    FileEntry("/srv/app/other.txt", "other.txt"));
                var factory = new UiSftpConnectionFactory();
                factory.EnqueueSession(session);
                factory.EnqueueFailure(
                    new HostConnectionException(
                        HostConnectionError.Authentication,
                        "test detail"));
                var browser = new SftpBrowserViewModel(
                    hosts,
                    new LocalFileSystem(),
                    factory,
                    localDirectory);
                SftpPaneView? remoteView = null;
                SftpPaneView? localView = null;
                SftpPaneView? errorView = null;
                SftpBrowserView? browserView = null;
                Window? window = null;
                Arc.DropdownMenu? endpointMenu = null;
                try
                {
                    await browser.InitializeAsync();
                    var readyHost = CreateHost(
                        "ready.example",
                        "192.0.2.210",
                        "/srv/app");
                    var failedHost = CreateHost(
                        "failed.example",
                        "192.0.2.211",
                        "/srv/app");
                    browser.SshHosts.Add(readyHost);

                    var localPane = browser.Panes[0];
                    var remotePane = browser.Panes[1];
                    await remotePane.OpenHostAsync(readyHost);
                    var failedPane = browser.AddPaneAfter(remotePane);
                    Assert.IsNotNull(failedPane);
                    await failedPane.OpenHostAsync(failedHost);
                    Assert.IsTrue(remotePane.IsReady);
                    Assert.IsTrue(failedPane.HasError);

                    localPane.FilterText = "missing-local-file";
                    remotePane.FilterText = "keep";
                    var selected = remotePane.VisibleFiles.Single(
                        file => file.Name == "keep.txt");
                    remotePane.SelectedItems.Add(selected);
                    browser.ReportNotice("Language notice", null);

                    var connectCount = factory.ConnectCount;
                    var listCount = session.ListCallCount("/srv/app");
                    remoteView = new SftpPaneView(browser, remotePane);
                    localView = new SftpPaneView(browser, localPane);
                    errorView = new SftpPaneView(browser, failedPane);
                    browserView = new SftpBrowserView
                    {
                        DataContext = browser,
                    };
                    window = new Window
                    {
                        Width = 1100,
                        Height = 700,
                    };
                    window.Show();

                    window.Content = browserView;
                    await SettleAsync();
                    AssertBrowserChrome(
                        browserView,
                        CultureInfo.GetCultureInfo("en"));

                    window.Content = remoteView;
                    await SettleAsync();
                    Assert.IsFalse(FindNamed<Arc.DropdownMenu>(remoteView, "DriveMenu").IsVisible);
                    AssertPaneChrome(
                        remoteView,
                        readyHost,
                        CultureInfo.GetCultureInfo("en"));

                    var switchButton = FindNamed<Arc.Button>(
                        remoteView,
                        "SwitchButton");
                    endpointMenu = remoteView
                        .GetVisualDescendants()
                        .OfType<Arc.DropdownMenu>()
                        .Single(menu =>
                            ReferenceEquals(menu.Trigger, switchButton));
                    endpointMenu.IsOpen = true;
                    await SettleAsync();
                    AssertEndpointMenu(
                        endpointMenu,
                        CultureInfo.GetCultureInfo("en"));

                    Strings.UseCulture(CultureInfo.GetCultureInfo("zh-Hans"));
                    await SettleAsync();
                    AssertPaneChrome(
                        remoteView,
                        readyHost,
                        CultureInfo.GetCultureInfo("zh-Hans"));
                    AssertEndpointMenu(
                        endpointMenu,
                        CultureInfo.GetCultureInfo("zh-Hans"));

                    endpointMenu.IsOpen = false;
                    window.Content = localView;
                    await SettleAsync();
                    if (OperatingSystem.IsWindows())
                    {
                        var drives = FindNamed<Arc.DropdownMenu>(localView, "DriveMenu");
                        Assert.IsTrue(drives.IsEffectivelyVisible);
                        drives.IsOpen = true;
                        await SettleAsync();
                        CollectionAssert.AreEqual(Directory.GetLogicalDrives(), drives.Items.OfType<Arc.MenuEntry>()
                            .Select(entry => entry.Header?.ToString()).ToArray());
                        var root = Path.GetPathRoot(AppContext.BaseDirectory)!;
                        var entry = drives.Items.OfType<Arc.MenuEntry>().Single(item =>
                            root.Equals(item.Header as string, StringComparison.OrdinalIgnoreCase));
                        entry.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Arc.MenuEntry.ClickEvent));
                        await WaitUntilAsync(() => localPane.IsReady && localPane.CurrentPath == root,
                            "The drive entry did not navigate to its root.");
                        Assert.IsFalse(localPane.CanGoUp);
                        Assert.IsTrue(drives.IsEnabled);
                        drives.IsOpen = false;
                        await localPane.GoBackAsync();
                        Assert.AreEqual(localDirectory, localPane.CurrentPath);
                        localPane.FilterText = "missing-local-file";
                        await SettleAsync();
                    }
                    AssertTableTokens(
                        FindNamed<Arc.Table>(localView, "FileTable"),
                        CultureInfo.GetCultureInfo("zh-Hans"));
                    Assert.AreEqual(
                        Strings.Get(
                            "SftpNoMatches",
                            CultureInfo.GetCultureInfo("zh-Hans")),
                        FindNamed<Arc.Table>(localView, "FileTable")
                            .EmptyMessage);

                    window.Content = errorView;
                    await SettleAsync();
                    AssertErrorChrome(
                        errorView,
                        CultureInfo.GetCultureInfo("zh-Hans"));

                    errorView.IsVisible = false;
                    Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
                    await SettleAsync();
                    errorView.IsVisible = true;
                    await SettleAsync();
                    AssertErrorChrome(
                        errorView,
                        CultureInfo.GetCultureInfo("en"));

                    window.Content = localView;
                    await SettleAsync();
                    AssertTableTokens(
                        FindNamed<Arc.Table>(localView, "FileTable"),
                        CultureInfo.GetCultureInfo("en"));
                    Assert.AreEqual(
                        Strings.Get(
                            "SftpNoMatches",
                            CultureInfo.GetCultureInfo("en")),
                        FindNamed<Arc.Table>(localView, "FileTable")
                            .EmptyMessage);

                    window.Content = null;
                    await SettleAsync();
                    Strings.UseCulture(CultureInfo.GetCultureInfo("zh-Hans"));
                    await SettleAsync();
                    window.Content = browserView;
                    await SettleAsync();
                    AssertBrowserChrome(
                        browserView,
                        CultureInfo.GetCultureInfo("zh-Hans"));

                    Assert.AreSame(remotePane, browser.Panes[1]);
                    Assert.AreSame(selected, remotePane.SelectedItems.Single());
                    Assert.AreEqual("keep", remotePane.FilterText);
                    Assert.AreEqual("missing-local-file", localPane.FilterText);
                    Assert.AreEqual("/srv/app", remotePane.CurrentPath);
                    Assert.AreEqual(connectCount, factory.ConnectCount);
                    Assert.AreEqual(
                        listCount,
                        session.ListCallCount("/srv/app"));
                    Assert.IsFalse(session.IsDisposed);
                    Assert.IsTrue(failedPane.HasError);
                }
                finally
                {
                    if (endpointMenu is not null)
                    {
                        endpointMenu.IsOpen = false;
                    }

                    if (browserView is not null)
                    {
                        browserView.DataContext = null;
                    }

                    if (window is not null)
                    {
                        window.Content = null;
                        window.Close();
                    }

                    remoteView?.Dispose();
                    localView?.Dispose();
                    errorView?.Dispose();
                    await browser.DisposeAsync();
                }
            });
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(testDirectory))
            {
                Directory.Delete(testDirectory, recursive: true);
            }
        }
    }

    [TestMethod]
    public async Task FileDock_OnlineCultureSwitchPreservesPaneAndRefreshesChrome()
    {
        var testDirectory = Path.Combine(
            Path.GetTempPath(),
            "NestDeck.UI.Tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(testDirectory);

        try
        {
            await UiTestRunner.RunAsync(async () =>
            {
                UseTestTheme(CultureInfo.GetCultureInfo("en"));

                var host = CreateHost(
                    "dock.example",
                    "192.0.2.212",
                    "/");
                var session = new UiSftpDirectorySession
                {
                    WorkingDirectory = "/",
                };
                session.SetEntries(
                    "/",
                    FileEntry("/keep.txt", "keep.txt"),
                    FileEntry("/other.txt", "other.txt"));
                var factory = new UiSftpConnectionFactory();
                factory.EnqueueSession(session);
                var dock = new SshFileDockViewModel(host, factory);
                Window? window = null;
                SshFileDockView? view = null;
                try
                {
                    await dock.EnsureOpenAsync(1);
                    await WaitUntilAsync(
                        () => dock.Pane.IsReady && dock.Root.IsLoaded,
                        "The SSH file dock did not become ready.");

                    dock.Pane.FilterText = "keep";
                    var selected = dock.Pane.VisibleFiles.Single(
                        file => file.Name == "keep.txt");
                    dock.Pane.SelectedItems.Add(selected);
                    var connectCount = factory.ConnectCount;
                    var listCount = session.ListCallCount("/");

                    view = new SshFileDockView
                    {
                        DataContext = dock,
                    };
                    window = new Window
                    {
                        Width = 1000,
                        Height = 600,
                        Content = view,
                    };
                    window.Show();
                    await SettleAsync();
                    AssertDockChrome(
                        view,
                        CultureInfo.GetCultureInfo("en"));

                    view.IsVisible = false;
                    Strings.UseCulture(CultureInfo.GetCultureInfo("zh-Hans"));
                    await SettleAsync();
                    view.IsVisible = true;
                    await SettleAsync();
                    AssertDockChrome(
                        view,
                        CultureInfo.GetCultureInfo("zh-Hans"));

                    Assert.AreSame(selected, dock.Pane.SelectedItems.Single());
                    Assert.AreEqual("keep", dock.Pane.FilterText);
                    Assert.AreEqual("/", dock.Pane.CurrentPath);
                    Assert.AreEqual(connectCount, factory.ConnectCount);
                    Assert.AreEqual(listCount, session.ListCallCount("/"));

                    dock.Pane.FilterText = "missing-file";
                    await SettleAsync();
                    Assert.AreEqual(
                        Strings.Get(
                            "SftpNoMatches",
                            CultureInfo.GetCultureInfo("zh-Hans")),
                        FindNamed<Arc.Table>(view, "FileTable").EmptyMessage);

                    window.Content = null;
                    await SettleAsync();
                    Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
                    await SettleAsync();
                    window.Content = view;
                    await SettleAsync();
                    AssertDockChrome(
                        view,
                        CultureInfo.GetCultureInfo("en"));
                    Assert.AreEqual(
                        Strings.Get(
                            "SftpNoMatches",
                            CultureInfo.GetCultureInfo("en")),
                        FindNamed<Arc.Table>(view, "FileTable").EmptyMessage);
                    Assert.AreEqual(connectCount, factory.ConnectCount);
                    Assert.AreEqual(listCount, session.ListCallCount("/"));
                    Assert.IsFalse(session.IsDisposed);
                }
                finally
                {
                    if (window is not null)
                    {
                        window.Content = null;
                        window.Close();
                    }

                    view?.Dispose();
                    await dock.DisposeAsync();
                }
            });
        }
        finally
        {
            if (Directory.Exists(testDirectory))
            {
                Directory.Delete(testDirectory, recursive: true);
            }
        }
    }

    private static void AssertPaneChrome(
        SftpPaneView view,
        HostProfile host,
        CultureInfo culture)
    {
        var table = FindNamed<Arc.Table>(view, "FileTable");
        AssertColumns(table, culture, columnCount: 5);
        AssertTableTokens(table, culture);

        var filter = FindNamed<Arc.SearchField>(view, "Filter");
        Assert.AreEqual(
            Strings.Get("SftpFilterFiles", culture),
            filter.Label);
        Assert.AreEqual(
            Strings.Get("SftpFilter", culture),
            filter.Placeholder);
        Assert.AreEqual(
            Strings.Get("SftpClearFilter", culture),
            filter.ClearText);

        var breadcrumb = FindNamed<Arc.Breadcrumb>(view, "Breadcrumb");
        Assert.AreEqual(
            Strings.Get("SftpCurrentDirectory", culture),
            breadcrumb.Label);
        Assert.AreEqual(
            Strings.Get("SftpMoreParents", culture),
            breadcrumb.OverflowLabel);
        Assert.AreEqual(
            Strings.Get("SftpAvailableEndpoints", culture),
            FindNamed<Arc.ScrollArea>(view, "EndpointPicker").Label);

        AssertButtonText(view, "BackButton", "SftpBack", culture);
        AssertButtonText(view, "ForwardButton", "SftpForward", culture);
        AssertButtonText(view, "UpButton", "SftpUp", culture);
        AssertButtonText(view, "AddPaneButton", "SftpAddPane", culture);
        AssertButtonText(view, "ClosePaneButton", "SftpClosePane", culture);

        var switchButton = FindNamed<Arc.Button>(view, "SwitchButton");
        Assert.AreEqual(
            string.Format(
                culture,
                Strings.Get("SftpSelectEndpoint", culture),
                host.Name),
            AutomationProperties.GetName(switchButton));
        var endpointMenu = view
            .GetVisualDescendants()
            .OfType<Arc.DropdownMenu>()
            .Single(menu =>
                ReferenceEquals(menu.Trigger, switchButton));
        Assert.AreEqual(
            Strings.Get("SftpSwitchEndpoint", culture),
            endpointMenu.Label);

        var transferButton = FindNamed<Arc.Button>(
            view,
            "TransferButton");
        Assert.AreEqual(
            Strings.Get("SftpTransfer", culture),
            AutomationProperties.GetName(transferButton));
        Assert.AreEqual(
            Strings.Get("SftpTransferUnavailable", culture),
            ToolTip.GetTip(transferButton) as string);
    }

    private static void AssertBrowserChrome(
        SftpBrowserView view,
        CultureInfo culture)
    {
        Assert.AreEqual(
            Strings.Get("SftpFileBrowser", culture),
            AutomationProperties.GetName(view));
        Assert.IsTrue(
            view.GetVisualDescendants()
                .OfType<Arc.Button>()
                .Any(button =>
                    AutomationProperties.GetName(button) ==
                    Strings.Get("SftpDismiss", culture)));
    }

    private static void AssertEndpointMenu(
        Arc.DropdownMenu menu,
        CultureInfo culture)
    {
        Assert.IsTrue(menu.IsOpen);
        Assert.AreEqual(
            Strings.Get("SftpSwitchEndpoint", culture),
            menu.Label);
        Assert.IsTrue(
            menu.Items
                .OfType<Arc.MenuEntry>()
                .Any(entry =>
                    string.Equals(
                        entry.Header?.ToString(),
                        Strings.Get("SftpLocal", culture),
                        StringComparison.Ordinal)));
    }

    private static void AssertErrorChrome(
        SftpPaneView view,
        CultureInfo culture)
    {
        var panel = FindNamed<Border>(view, "ErrorPanel");
        Assert.IsTrue(panel.IsEffectivelyVisible);
        AssertVisibleText(
            panel,
            Strings.Get("SftpAuthenticationFailed", culture));
        AssertVisibleText(
            panel,
            Strings.Get("SftpAuthenticationFailedMessage", culture));
    }

    private static void AssertDockChrome(
        SshFileDockView view,
        CultureInfo culture)
    {
        var table = FindNamed<Arc.Table>(view, "FileTable");
        AssertColumns(table, culture, columnCount: 5);
        AssertTableTokens(table, culture);

        var filter = FindNamed<Arc.SearchField>(view, "FilterField");
        Assert.AreEqual(
            Strings.Get("SftpFilterFiles", culture),
            filter.Label);
        Assert.AreEqual(
            Strings.Get("SftpFilter", culture),
            filter.Placeholder);
        Assert.AreEqual(
            Strings.Get("SftpClearFilter", culture),
            filter.ClearText);

        AssertButtonText(view, "BackButton", "SftpBack", culture);
        AssertButtonText(view, "ForwardButton", "SftpForward", culture);
        AssertButtonText(view, "UpButton", "SftpUp", culture);
        AssertButtonText(
            view,
            "UploadButton",
            "SftpFileUpload",
            culture);
        AssertButtonText(view, "DownloadButton", "TransferDownload", culture);
        AssertButtonText(view, "CloseButton", "SftpClosePane", culture);
        Assert.AreEqual(
            Strings.Get("SftpFileBrowser", culture),
            AutomationProperties.GetName(view));
        Assert.AreEqual(
            Strings.Get("SftpFileBrowser", culture),
            AutomationProperties.GetName(
                FindNamed<Arc.TreeView>(view, "DirectoryTree")));
    }

    private static void AssertColumns(
        Arc.Table table,
        CultureInfo culture,
        int columnCount)
    {
        var keys = new[]
        {
            "SftpName",
            "SftpSize",
            "SftpPermissions",
            "SftpModified",
            "SftpOwner",
        };
        CollectionAssert.AreEqual(
            keys
                .Take(columnCount)
                .Select(key => Strings.Get(key, culture))
                .ToArray(),
            table.Columns
                .Select(column => column.Header)
                .ToArray());
    }

    private static void AssertTableTokens(
        Arc.Table table,
        CultureInfo culture)
    {
        Assert.AreEqual(
            Strings.Get("SftpItemOne", culture),
            table.ItemNameOne);
        Assert.AreEqual(
            Strings.Get("SftpItemOther", culture),
            table.ItemNameOther);
        Assert.AreEqual(
            Strings.Get("SftpSelected", culture),
            table.SelectedNoun);
        Assert.AreEqual(
            Strings.Get("SftpClearSelection", culture),
            table.ClearSelectionLabel);
        Assert.AreEqual(
            Strings.Get("SftpSelectAll", culture),
            table.SelectAllLabel);
    }

    private static void AssertButtonText(
        Visual root,
        string buttonName,
        string key,
        CultureInfo culture)
    {
        var button = FindNamed<Arc.Button>(root, buttonName);
        var expected = Strings.Get(key, culture);
        Assert.AreEqual(
            expected,
            AutomationProperties.GetName(button));
        Assert.AreEqual(expected, ToolTip.GetTip(button) as string);
    }

    private static void AssertVisibleText(
        Visual root,
        string expected)
    {
        Assert.IsTrue(
            root.GetVisualDescendants()
                .OfType<TextBlock>()
                .Any(block =>
                    block.IsEffectivelyVisible &&
                    string.Equals(
                        block.Text,
                        expected,
                        StringComparison.Ordinal)),
            $"Visible text '{expected}' was not found.");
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

    private static HostProfile CreateHost(
        string name,
        string address,
        string startupPath)
    {
        return new HostProfile
        {
            Id = Guid.NewGuid(),
            Name = name,
            Address = address,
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
            1,
            DateTimeOffset.UnixEpoch,
            "-rw-r--r--",
            1000);
    }

    private static void UseTestTheme(CultureInfo culture)
    {
        Strings.UseCulture(culture);
        Palette.Apply(dark: false);
    }

    private static async Task SettleAsync()
    {
        Dispatcher.UIThread.RunJobs();
        await Task.Delay(20);
        Dispatcher.UIThread.RunJobs();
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
