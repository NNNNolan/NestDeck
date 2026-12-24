using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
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
using NestDeck.Services.Transfers;
using NestDeck.Sftp;
using NestDeck.Models.Sftp;
using NestDeck.Models.Transfers;
using NestDeck.Resources;
using NestDeck.Styles;
using NestDeck.ViewModels.Sessions;
using NestDeck.ViewModels.Sftp;
using NestDeck.Views.Sessions;
using NestDeck.Views.Sftp;
using Arc = TKCode.Arc;

namespace NestDeck.UI.Tests;

[TestClass]
public sealed class SftpRemoteBatchTransferUiTests
{
    private string _testDirectory = null!;
    private string _databasePath = null!;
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
        _databasePath = Path.Combine(_testDirectory, "remote.db");
        _hostStore = new SqliteHostStore(_databasePath);
        _secretStore = new UiMemorySecretStore();
        _service = new HostLibraryService(_hostStore, _secretStore);
    }

    [TestCleanup]
    public void Cleanup()
    {
        _service.Dispose();
        _hostStore.Dispose();
        _secretStore.Dispose();
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_testDirectory))
        {
            Directory.Delete(_testDirectory, recursive: true);
        }
    }

    [TestMethod]
    public async Task MixedDirectoryDownload_UsesOneRemoteBatchAndReportsSkippedLinks()
    {
        var localDirectory = Path.Combine(_testDirectory, "download");
        Directory.CreateDirectory(localDirectory);
        var host = await _service.CreateAsync(
            CreateHost("source", "192.0.2.210") with
            {
                SshOptions = new SshOptions
                {
                    SftpStartupPath = "/srv/source",
                },
            });
        var remote = CreateSourceSession();
        var factory = new UiSftpConnectionFactory();
        factory.EnqueueSession(remote);
        var queue = new RecordingTransferQueue();

        await UiTestRunner.RunAsync(async () =>
        {
            UseTestTheme();
            var browser = new SftpBrowserViewModel(
                _service,
                new LocalFileSystem(),
                factory,
                localDirectory);
            browser.ConfigureTransfers(
                queue,
                new SshConnectionInteractionViewModel(),
                remotePlanner: new RemoteFileBatchPlanner());
            try
            {
                await browser.InitializeAsync();
                Assert.IsTrue(await browser.OpenHostAsync(host));
                var source = browser.Panes.Single(pane => pane.IsRemote);
                var destination = browser.Panes.Single(pane => pane.IsLocal);
                Select(source, "one.txt", "tools");

                var selection = Capture(
                    browser,
                    source,
                    destination);
                Assert.IsNotNull(selection);
                Assert.IsTrue(
                    await browser.EnqueueRemoteTransfersAsync(
                        selection,
                        static () => true));

                var request = queue.RemoteDownloadBatchRequests.Single();
                Assert.AreEqual(host.Id, request.Host.Id);
                Assert.AreEqual("/srv/source", request.SourceDirectory);
                Assert.AreEqual(localDirectory, request.DestinationDirectory);
                CollectionAssert.AreEqual(
                    new[] { "one.txt", "tools", "tools/child.txt" },
                    request.Entries.Select(static entry => entry.RelativePath).ToArray());
                Assert.AreEqual(
                    Strings.Get("TransferPartlySkipped") + "\n" +
                    Strings.Format("TransferRemoteSkippedSymbolicLinks", 1),
                    browser.Notice);
                Assert.AreEqual(0, queue.Requests.Count);
            }
            finally
            {
                await browser.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task RemoteCopy_BindsCapturedSourceAndDestinationPanes()
    {
        var localDirectory = Path.Combine(_testDirectory, "copy-local");
        Directory.CreateDirectory(localDirectory);
        var sourceHost = await _service.CreateAsync(
            CreateHost("source", "192.0.2.211") with
            {
                SshOptions = new SshOptions
                {
                    SftpStartupPath = "/srv/source",
                },
            });
        var destinationHost = await _service.CreateAsync(
            CreateHost("destination", "192.0.2.212") with
            {
                SshOptions = new SshOptions
                {
                    SftpStartupPath = "/srv/target",
                },
            });
        var factory = new UiSftpConnectionFactory();
        factory.EnqueueSession(CreateSourceSession());
        factory.EnqueueSession(CreateTargetSession());
        var queue = new RecordingTransferQueue();

        await UiTestRunner.RunAsync(async () =>
        {
            UseTestTheme();
            var browser = new SftpBrowserViewModel(
                _service,
                new LocalFileSystem(),
                factory,
                localDirectory);
            browser.ConfigureTransfers(
                queue,
                new SshConnectionInteractionViewModel(),
                remotePlanner: new RemoteFileBatchPlanner());
            try
            {
                await browser.InitializeAsync();
                Assert.IsTrue(await browser.OpenHostAsync(sourceHost));
                var source = browser.Panes.Single(pane => pane.IsRemote);
                var destination = browser.AddPaneAfter(source);
                Assert.IsNotNull(destination);
                await browser.OpenEndpointAsync(
                    destination,
                    destinationHost);
                Assert.IsTrue(destination.IsReady);
                Select(source, "one.txt", "tools");

                var selection = Capture(
                    browser,
                    source,
                    destination);
                Assert.IsNotNull(selection);
                Assert.IsTrue(
                    await browser.EnqueueRemoteTransfersAsync(
                        selection,
                        static () => true));

                var request = queue.RemoteCopyBatchRequests.Single();
                Assert.AreEqual(sourceHost.Id, request.SourceHost.Id);
                Assert.AreEqual(destinationHost.Id, request.DestinationHost.Id);
                Assert.AreEqual("/srv/source", request.SourceDirectory);
                Assert.AreEqual("/srv/target", request.DestinationDirectory);
                Assert.AreEqual(0, queue.RemoteDownloadBatchRequests.Count);
            }
            finally
            {
                await browser.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task CapturedBatch_IsRejectedAfterSourceNavigation()
    {
        var localDirectory = Path.Combine(_testDirectory, "stale");
        Directory.CreateDirectory(localDirectory);
        var host = await _service.CreateAsync(
            CreateHost("stale", "192.0.2.213") with
            {
                SshOptions = new SshOptions
                {
                    SftpStartupPath = "/srv/source",
                },
            });
        var factory = new UiSftpConnectionFactory();
        factory.EnqueueSession(CreateSourceSession());
        var queue = new RecordingTransferQueue();

        await UiTestRunner.RunAsync(async () =>
        {
            UseTestTheme();
            var browser = new SftpBrowserViewModel(
                _service,
                new LocalFileSystem(),
                factory,
                localDirectory);
            browser.ConfigureTransfers(
                queue,
                new SshConnectionInteractionViewModel(),
                remotePlanner: new RemoteFileBatchPlanner());
            try
            {
                await browser.InitializeAsync();
                Assert.IsTrue(await browser.OpenHostAsync(host));
                var source = browser.Panes.Single(pane => pane.IsRemote);
                var destination = browser.Panes.Single(pane => pane.IsLocal);
                Select(source, "one.txt", "tools");
                var selection = Capture(
                    browser,
                    source,
                    destination);
                Assert.IsNotNull(selection);

                await source.NavigateAsync("/srv/other");
                Assert.IsFalse(
                    await browser.EnqueueRemoteTransfersAsync(
                        selection,
                        static () => true));
                Assert.AreEqual(
                    0,
                    queue.RemoteDownloadBatchRequests.Count);
            }
            finally
            {
                await browser.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task FileDock_MixedDownload_UsesRemoteBatch()
    {
        var destination = Path.Combine(_testDirectory, "dock-download");
        Directory.CreateDirectory(destination);
        var host = await _service.CreateAsync(
            CreateHost("dock", "192.0.2.214") with
            {
                SshOptions = new SshOptions
                {
                    SftpStartupPath = "/srv/source",
                },
            });
        var factory = new UiSftpConnectionFactory();
        factory.EnqueueSession(CreateSourceSession());
        var queue = new RecordingTransferQueue();

        await UiTestRunner.RunAsync(async () =>
        {
            UseTestTheme();
            var dock = new SshFileDockViewModel(
                host,
                factory,
                queue,
                new SshConnectionInteractionViewModel(),
                remotePlanner: new RemoteFileBatchPlanner());
            try
            {
                await dock.EnsureOpenAsync(1);
                Select(dock.Pane, "one.txt", "tools");
                var context = dock.CaptureFileOperationContext();

                Assert.IsTrue(
                    await dock.EnqueueFileOperationDownloadsAsync(
                        context,
                        destination,
                        static () => true));

                var request = queue.RemoteDownloadBatchRequests.Single();
                Assert.AreEqual("/srv/source", request.SourceDirectory);
                Assert.AreEqual(destination, request.DestinationDirectory);
                Assert.AreEqual(3, request.Entries.Count);
            }
            finally
            {
                await dock.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task PlainQueue_FileTransferIsEnabledAndDirectoryTransferIsDisabled()
    {
        var localDirectory = Path.Combine(_testDirectory, "plain-local");
        Directory.CreateDirectory(localDirectory);
        var host = await _service.CreateAsync(
            CreateHost("plain", "192.0.2.215") with
            {
                SshOptions = new SshOptions
                {
                    SftpStartupPath = "/srv/source",
                },
            });
        var factory = new UiSftpConnectionFactory();
        factory.EnqueueSession(CreateSourceSession());
        var queue = new PlainTransferQueue();

        await UiTestRunner.RunAsync(async () =>
        {
            UseTestTheme();
            var browser = new SftpBrowserViewModel(
                _service,
                new LocalFileSystem(),
                factory,
                localDirectory);
            browser.ConfigureTransfers(
                queue,
                new SshConnectionInteractionViewModel());
            SftpPaneView? view = null;
            Window? window = null;
            try
            {
                await browser.InitializeAsync();
                Assert.IsTrue(await browser.OpenHostAsync(host));
                var source = browser.Panes.Single(pane => pane.IsRemote);
                var destination = browser.Panes.Single(pane => pane.IsLocal);
                view = new SftpPaneView(browser, source);
                window = new Window
                {
                    Width = 1000,
                    Height = 700,
                    Content = view,
                };
                var surface = Arc.ContextMenu.GetMenu(view.TableControl);
                Assert.IsNotNull(surface);
                window.Show();
                await WaitUntilAsync(
                    () => source.IsReady &&
                          view.TableControl.IsEffectivelyVisible,
                    "The plain-queue SFTP pane did not render.");

                var sendMenu = FindSendMenu(view);
                Select(source, "one.txt");
                Dispatcher.UIThread.RunJobs();
                Assert.IsTrue(sendMenu.IsEnabled);
                sendMenu.IsOpen = true;
                await WaitUntilAsync(
                    () => sendMenu.IsOpen &&
                          sendMenu.Items
                              .OfType<Arc.MenuEntry>()
                              .Any(),
                    "The file send menu did not open.");
                var fileSendTarget = sendMenu.Items
                    .OfType<Arc.MenuEntry>()
                    .Single();
                Assert.IsTrue(fileSendTarget.IsEnabled);
                sendMenu.IsOpen = false;
                await WaitUntilAsync(
                    () => !sendMenu.IsOpen,
                    "The file send menu did not close.");

                RaiseContextRequested(view.TableControl);
                await WaitUntilAsync(
                    () => surface.IsOpen &&
                          surface.Items
                              .OfType<Arc.MenuEntry>()
                              .Any(entry =>
                                  entry.Header as string ==
                                  SftpText.SendToOther),
                    "The file context menu did not open.");
                var fileTransfer = Entry(
                    surface,
                    SftpText.SendToOther);
                Assert.IsTrue(fileTransfer.IsEnabled);
                fileTransfer.PerformClick();
                await WaitUntilAsync(
                    () => queue.Inner.Requests.Count == 1,
                    "The plain file transfer was not queued.");
                Assert.AreEqual(
                    "/srv/source/one.txt",
                    queue.Inner.Requests[0].SourcePath);

                Select(source, "tools");
                Dispatcher.UIThread.RunJobs();
                Assert.IsFalse(sendMenu.IsEnabled);
                surface.Close(false);
                await WaitUntilAsync(
                    () => !surface.IsOpen,
                    "The file context menu did not close.");
                RaiseContextRequested(view.TableControl);
                await WaitUntilAsync(
                    () => surface.IsOpen &&
                          surface.Items
                              .OfType<Arc.MenuEntry>()
                              .Any(entry =>
                                  entry.Header as string ==
                                  SftpText.SendToOther),
                    "The directory context menu did not open.");
                Assert.IsFalse(
                    Entry(surface, SftpText.SendToOther).IsEnabled);
                Assert.AreEqual(1, queue.Inner.Requests.Count);
                Assert.AreEqual(
                    0,
                    queue.Inner.RemoteDownloadBatchRequests.Count);
                Assert.AreEqual(
                    0,
                    queue.Inner.RemoteCopyBatchRequests.Count);
            }
            finally
            {
                window?.Close();
                view?.Dispose();
                await browser.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task FileTransferEntry_RejectsAfterEitherPaneNavigation()
    {
        var localDirectory = Path.Combine(_testDirectory, "capture-local");
        var otherLocalDirectory = Path.Combine(_testDirectory, "capture-other");
        Directory.CreateDirectory(localDirectory);
        Directory.CreateDirectory(otherLocalDirectory);
        var host = await _service.CreateAsync(
            CreateHost("capture", "192.0.2.216") with
            {
                SshOptions = new SshOptions
                {
                    SftpStartupPath = "/srv/source",
                },
            });
        var factory = new UiSftpConnectionFactory();
        factory.EnqueueSession(CreateSourceSession());
        var queue = new PlainTransferQueue();

        await UiTestRunner.RunAsync(async () =>
        {
            UseTestTheme();
            var browser = new SftpBrowserViewModel(
                _service,
                new LocalFileSystem(),
                factory,
                localDirectory);
            browser.ConfigureTransfers(
                queue,
                new SshConnectionInteractionViewModel());
            try
            {
                await browser.InitializeAsync();
                Assert.IsTrue(await browser.OpenHostAsync(host));
                var source = browser.Panes.Single(pane => pane.IsRemote);
                var destination = browser.Panes.Single(pane => pane.IsLocal);
                Select(source, "one.txt");
                var sourceSelection = Capture(
                    browser,
                    source,
                    destination);
                Assert.IsNotNull(sourceSelection);

                await source.NavigateAsync("/srv/other");
                Assert.IsFalse(
                    await browser.EnqueueRemoteTransfersAsync(
                        sourceSelection,
                        static () => true));
                Assert.AreEqual(0, queue.Inner.Requests.Count);

                await source.NavigateAsync("/srv/source");
                Assert.IsTrue(source.IsReady);
                Select(source, "one.txt");
                var destinationSelection = Capture(
                    browser,
                    source,
                    destination);
                Assert.IsNotNull(destinationSelection);
                await destination.NavigateAsync(otherLocalDirectory);
                Assert.IsFalse(
                    await browser.EnqueueRemoteTransfersAsync(
                        destinationSelection,
                        static () => true));
                Assert.AreEqual(0, queue.Inner.Requests.Count);
            }
            finally
            {
                await browser.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task DirectoryTransferEntry_RejectsWhenDestinationNavigates()
    {
        var localDirectory = Path.Combine(_testDirectory, "stale-target");
        var otherLocalDirectory = Path.Combine(_testDirectory, "stale-target-other");
        Directory.CreateDirectory(localDirectory);
        Directory.CreateDirectory(otherLocalDirectory);
        var host = await _service.CreateAsync(
            CreateHost("stale-target", "192.0.2.217") with
            {
                SshOptions = new SshOptions
                {
                    SftpStartupPath = "/srv/source",
                },
            });
        var factory = new UiSftpConnectionFactory();
        factory.EnqueueSession(CreateSourceSession());
        var queue = new RecordingTransferQueue();

        await UiTestRunner.RunAsync(async () =>
        {
            UseTestTheme();
            var browser = new SftpBrowserViewModel(
                _service,
                new LocalFileSystem(),
                factory,
                localDirectory);
            browser.ConfigureTransfers(
                queue,
                new SshConnectionInteractionViewModel(),
                remotePlanner: new RemoteFileBatchPlanner());
            SftpPaneView? view = null;
            Window? window = null;
            try
            {
                await browser.InitializeAsync();
                Assert.IsTrue(await browser.OpenHostAsync(host));
                var source = browser.Panes.Single(pane => pane.IsRemote);
                var destination = browser.Panes.Single(pane => pane.IsLocal);
                view = new SftpPaneView(browser, source);
                window = new Window
                {
                    Width = 1000,
                    Height = 700,
                    Content = view,
                };
                var surface = Arc.ContextMenu.GetMenu(view.TableControl);
                Assert.IsNotNull(surface);
                window.Show();
                await WaitUntilAsync(
                    () => source.IsReady &&
                          view.TableControl.IsEffectivelyVisible,
                    "The stale-target SFTP pane did not render.");
                Select(source, "tools");
                RaiseContextRequested(view.TableControl);
                await WaitUntilAsync(
                    () => surface.IsOpen &&
                          surface.Items
                              .OfType<Arc.MenuEntry>()
                              .Any(entry =>
                                  entry.Header as string ==
                                  SftpText.SendToOther),
                    "The directory transfer menu did not open.");
                var transfer = Entry(surface, SftpText.SendToOther);
                Assert.IsTrue(transfer.IsEnabled);

                await destination.NavigateAsync(otherLocalDirectory);
                transfer.PerformClick();
                await WaitUntilAsync(
                    () => browser.HasNotice,
                    "The stale destination did not report an expired selection.");
                Assert.AreEqual(
                    SftpText.OperationExpired + "\n" +
                    SftpText.OperationReselect,
                    browser.Notice);
                Assert.AreEqual(0, queue.RemoteDownloadBatchRequests.Count);
                Assert.AreEqual(0, queue.Requests.Count);
            }
            finally
            {
                window?.Close();
                view?.Dispose();
                await browser.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task FileDock_MixedDownloadCancel_DoesNotEnqueue()
    {
        var host = await _service.CreateAsync(
            CreateHost("dock-cancel", "192.0.2.218") with
            {
                SshOptions = new SshOptions
                {
                    SftpStartupPath = "/srv/source",
                },
            });
        var factory = new UiSftpConnectionFactory();
        factory.EnqueueSession(CreateSourceSession());
        var queue = new RecordingTransferQueue();

        await UiTestRunner.RunAsync(async () =>
        {
            UseTestTheme();
            var dock = new SshFileDockViewModel(
                host,
                factory,
                queue,
                new SshConnectionInteractionViewModel(),
                remotePlanner: new RemoteFileBatchPlanner());
            SshFileDockView? view = null;
            try
            {
                await dock.EnsureOpenAsync(1);
                Select(dock.Pane, "one.txt", "tools");
                view = new SshFileDockView
                {
                    DataContext = dock,
                    ChooseDownloadDirectory = _ =>
                        Task.FromResult<string?>(null),
                };
                await view.DownloadSelectedAsync();
                Assert.AreEqual(
                    0,
                    queue.RemoteDownloadBatchRequests.Count);
                Assert.AreEqual(0, queue.Requests.Count);
                Assert.IsNull(dock.Notice);
            }
            finally
            {
                view?.Dispose();
                await dock.DisposeAsync();
            }
        });
    }

    private static SftpBrowserViewModel.RemoteTransferSelection? Capture(
        SftpBrowserViewModel browser,
        SftpPaneViewModel source,
        SftpPaneViewModel destination)
    {
        return browser.CaptureRemoteTransferSelection(
            source,
            source.CaptureFileOperationContext(),
            destination,
            destination.CaptureFileOperationContext());
    }

    private static void Select(
        SftpPaneViewModel pane,
        params string[] names)
    {
        pane.SelectedItems.Clear();
        foreach (var name in names)
        {
            pane.SelectedItems.Add(
                pane.VisibleFiles.Single(file => file.Name == name));
        }
    }

    private static Arc.DropdownMenu FindSendMenu(SftpPaneView view)
    {
        var button = view
            .GetVisualDescendants()
            .OfType<Arc.Button>()
            .Single(candidate => candidate.Name == "TransferButton");
        return view
            .GetVisualDescendants()
            .OfType<Arc.DropdownMenu>()
            .Single(menu => ReferenceEquals(menu.Trigger, button));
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

    private static void RaiseContextRequested(Control source)
    {
        source.RaiseEvent(new ContextRequestedEventArgs
        {
            RoutedEvent = InputElement.ContextRequestedEvent,
            Source = source,
        });
        Dispatcher.UIThread.RunJobs();
    }

    private static async Task WaitUntilAsync(
        Func<bool> condition,
        string failureMessage)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            if (condition())
            {
                return;
            }

            await Task.Delay(20);
        }

        Assert.Fail(failureMessage);
    }

    private static UiSftpDirectorySession CreateSourceSession()
    {
        var session = new UiSftpDirectorySession
        {
            WorkingDirectory = "/srv/source",
        };
        session.SetEntries(
            "/srv/source",
            FileEntry("/srv/source/one.txt", "one.txt"),
            DirectoryEntry("/srv/source/tools", "tools"));
        session.SetEntries(
            "/srv/source/tools",
            FileEntry("/srv/source/tools/child.txt", "child.txt"),
            new FileEntry(
                "/srv/source/tools/link",
                "link",
                FileEntryKind.SymbolicLink,
                0,
                DateTimeOffset.UnixEpoch));
        session.SetEntries("/srv/source/empty", []);
        session.SetEntries(
            "/srv/other",
            FileEntry("/srv/other/other.txt", "other.txt"));
        return session;
    }

    private static UiSftpDirectorySession CreateTargetSession()
    {
        var session = new UiSftpDirectorySession
        {
            WorkingDirectory = "/srv/target",
        };
        session.SetEntries("/srv/target", []);
        return session;
    }

    private static HostProfile CreateHost(
        string name,
        string address)
    {
        return new HostProfile
        {
            Name = name,
            Address = address,
            Port = 22,
            Username = "operator",
            Protocol = ConnectionProtocol.Ssh,
            Tags = [],
            Notes = string.Empty,
        };
    }

    private static FileEntry FileEntry(
        string path,
        string name)
    {
        return new FileEntry(
            path,
            name,
            FileEntryKind.File,
            10,
            DateTimeOffset.UnixEpoch,
            "-rw-r--r--",
            1000,
            1000);
    }

    private static FileEntry DirectoryEntry(
        string path,
        string name)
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
