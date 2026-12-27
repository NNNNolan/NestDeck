using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.Core.Connections;
using NestDeck.Core.Files;
using NestDeck.Core.Hosts;
using NestDeck.Core.Security;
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

namespace NestDeck.UI.Tests;

[TestClass]
public sealed class SftpBrowserUiTests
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
    public async Task TransferRefreshOnlyReloadsTheMatchingFinishedDestinationOnce()
    {
        var host = await _service.CreateAsync(CreateSshHost("Refresh", "example.org") with
        {
            SshOptions = new SshOptions { SftpStartupPath = "/srv" }
        });
        var remote = new UiSftpDirectorySession { WorkingDirectory = "/srv" };
        remote.SetEntries("/srv", FileEntryFor("/srv/a", "a", 1));
        var factory = new UiSftpConnectionFactory();
        factory.EnqueueSession(remote);
        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var queue = new RecordingTransferQueue();
            await using var browser = new SftpBrowserViewModel(_service, new LocalFileSystem(), factory, _testDirectory);
            browser.ConfigureTransfers(queue, new SshConnectionInteractionViewModel());
            await browser.InitializeAsync();
            await browser.OpenHostAsync(host);
            var initial = remote.ListCallCount("/srv");
            var upload = RecordingTransferQueue.Snapshot(Guid.NewGuid(), TransferState.Succeeded, true) with
            {
                Direction = TransferDirection.Upload,
                DestinationHostId = host.Id,
                DestinationPath = "/srv/a"
            };
            queue.Raise(upload with { IsFinished = false }, TransferChangeKind.Updated);
            queue.Raise(upload, TransferChangeKind.Removed);
            queue.Raise(upload with { DestinationPath = "/other/a" }, TransferChangeKind.Updated);
            queue.Raise(upload with { DestinationHostId = Guid.NewGuid() }, TransferChangeKind.Updated);
            Dispatcher.UIThread.RunJobs();
            Assert.AreEqual(initial, remote.ListCallCount("/srv"));
            queue.Raise(upload, TransferChangeKind.Updated);
            queue.Raise(upload with { Id = Guid.NewGuid(), DestinationPath = "/srv/b" }, TransferChangeKind.Updated);
            await WaitUntilAsync(() => remote.ListCallCount("/srv") > initial, "Upload did not refresh the destination.");
            Dispatcher.UIThread.RunJobs();
            Assert.AreEqual(initial + 1, remote.ListCallCount("/srv"));
        });
    }

    [TestMethod]
    public async Task ShowSftp_LeaveKeepsReadyRemotePanes()
    {
        var localDirectory = Path.Combine(_testDirectory, "local");
        Directory.CreateDirectory(localDirectory);
        await File.WriteAllTextAsync(
            Path.Combine(localDirectory, "local-sample.txt"),
            "local");
        var sshHost = await _service.CreateAsync(
            CreateSshHost("SFTP host", "192.0.2.80") with
            {
                SshOptions = new SshOptions
                {
                    DefaultEntry = SshDefaultEntry.Sftp,
                    SftpStartupPath = "/srv/app",
                },
            });
        var rdpHost = await _service.CreateAsync(new HostProfile
        {
            Name = "RDP host",
            Address = "192.0.2.81",
            Port = 3389,
            Username = "operator",
            Protocol = ConnectionProtocol.Rdp,
            Tags = [],
            Notes = string.Empty,
        });
        var factory = new RecordingSftpConnectionFactory();

        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var browser = new SftpBrowserViewModel(
                _service,
                new LocalFileSystem(),
                factory,
                localDirectory);
            var workspace = new WorkspaceViewModel(
                _service,
                new UiSshConnectionFactory(),
                sftpBrowser: browser);
            var window = new WorkspaceWindow(workspace);
            var closed = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            window.Closed += (_, _) => closed.TrySetResult();
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(100);
                Dispatcher.UIThread.RunJobs();

                Assert.IsTrue(browser.Panes.All(pane => pane.IsPending));
                Assert.AreEqual(0, browser.SshHosts.Count);
                Assert.AreEqual(0, factory.ConnectCount);

                await workspace.ShowSftpCommand.ExecuteAsync(null);
                await WaitUntilAsync(
                    () => workspace.IsSftpVisible && browser.Panes[0].IsReady,
                    "The explicit SFTP command did not initialize the local pane.");

                Assert.AreEqual(localDirectory, browser.Panes[0].CurrentPath);
                Assert.IsTrue(
                    browser.Panes[0].VisibleFiles.Any(
                        file => file.Name == "local-sample.txt"));
                Assert.IsTrue(browser.SshHosts.Any(host => host.Id == sshHost.Id));
                Assert.IsFalse(browser.SshHosts.Any(host => host.Id == rdpHost.Id));

                await workspace.ConnectHostAsync(sshHost);
                var remotePane = browser.Panes.Single(
                    pane => pane.Host?.Id == sshHost.Id);
                await WaitUntilAsync(
                    () => remotePane.IsReady,
                    "The SFTP host did not finish opening its startup path.");

                Assert.AreEqual("/srv/app", remotePane.CurrentPath);
                Assert.AreEqual(1, factory.ConnectCount);
                var session = factory.LastSession!;
                Assert.IsFalse(session.IsDisposed);

                workspace.ShowHostsCommand.Execute(null);
                await WaitUntilAsync(
                    () => !workspace.IsSftpVisible,
                    "SFTP remained visible after returning to hosts.");

                Assert.IsTrue(remotePane.IsReady);
                Assert.AreEqual(sshHost.Id, remotePane.Host?.Id);
                Assert.AreEqual("/srv/app", remotePane.CurrentPath);
                Assert.IsFalse(session.IsDisposed);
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

    [TestMethod]
    public async Task PendingPane_FiltersSshHostsThenFiltersFilesAfterConnecting()
    {
        var host = await _service.CreateAsync(CreateSshHost("Build server", "192.0.2.45") with { Port = 2222 });
        await _service.CreateAsync(CreateSshHost("Database", "192.0.2.46"));
        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var factory = new RecordingSftpConnectionFactory();
            await using var browser = new SftpBrowserViewModel(_service, new LocalFileSystem(), factory, _testDirectory);
            var pane = browser.Panes[1];
            using var view = new SftpPaneView(browser, pane);
            var window = new Window { Content = view, Width = 720, Height = 500 };
            try
            {
                window.Show();
                await browser.RefreshEndpointsAsync();
                Dispatcher.UIThread.RunJobs();
                var filter = view.GetVisualDescendants().OfType<Arc.SearchField>().Single();
                var picker = view.GetVisualDescendants().OfType<Arc.ScrollArea>().Single(area => area.Name == "EndpointPicker");
                var choices = (StackPanel)picker.Content!;
                int VisibleEndpoints() => choices.Children.OfType<Arc.Button>().Count(button => button.IsVisible);
                void Filter(string text)
                {
                    filter.Text = text;
                    Dispatcher.UIThread.RunJobs();
                }

                Assert.IsTrue(filter.IsEnabled);
                Assert.AreEqual(3, VisibleEndpoints());
                Filter("BUILD operator@192.0.2.45 2222");
                Assert.AreEqual(1, VisibleEndpoints());
                await browser.RefreshEndpointsAsync();
                Assert.AreEqual(1, VisibleEndpoints());
                Filter("missing");
                Assert.AreEqual(0, VisibleEndpoints());
                Filter(string.Empty);
                Assert.AreEqual(3, VisibleEndpoints());
                Assert.AreEqual(0, factory.ConnectCount);
                Filter("build");
                await browser.OpenEndpointAsync(pane, host);
                Assert.IsTrue(pane.IsReady);
                Assert.IsTrue(string.IsNullOrEmpty(filter.Text));
                Assert.AreEqual("readme.md", pane.VisibleFiles.Single().Name);
                Filter("build");
                Assert.IsEmpty(pane.VisibleFiles);
                Filter("readme");
                Assert.AreEqual(1, pane.VisibleFiles.Count);
                Assert.AreEqual(1, factory.ConnectCount);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [TestMethod]
    public async Task WindowClose_ReleasesReadyRemoteSession()
    {
        var localDirectory = Path.Combine(_testDirectory, "close-local");
        Directory.CreateDirectory(localDirectory);
        var host = await _service.CreateAsync(
            CreateSshHost("Close release host", "192.0.2.83") with
            {
                SshOptions = new SshOptions
                {
                    DefaultEntry = SshDefaultEntry.Sftp,
                },
            });
        var factory = new RecordingSftpConnectionFactory();

        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var browser = new SftpBrowserViewModel(
                _service,
                new LocalFileSystem(),
                factory,
                localDirectory);
            var workspace = new WorkspaceViewModel(
                _service,
                new UiSshConnectionFactory(),
                sftpBrowser: browser);
            var window = new WorkspaceWindow(workspace);
            var closed = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            window.Closed += (_, _) => closed.TrySetResult();

            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                await workspace.ShowSftpCommand.ExecuteAsync(null);
                await workspace.ConnectHostAsync(host);
                await WaitUntilAsync(
                    () => browser.Panes.Any(
                        pane => pane.IsReady && pane.Host?.Id == host.Id),
                    $"The SFTP host did not become ready. " +
                    $"Connects={factory.ConnectCount}; " +
                    string.Join(
                        " | ",
                        browser.Panes.Select(pane =>
                            $"{pane.State}; Host={pane.Host?.Id}; " +
                            $"Error={pane.ErrorTitle}/{pane.ErrorMessage}/{pane.ErrorDetail}")));
                var session = factory.LastSession!;

                window.Close();
                await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Dispatcher.UIThread.RunJobs();

                Assert.IsTrue(session.IsDisposed);
            }
            finally
            {
                if (window.IsVisible)
                {
                    window.Close();
                }

                if (!closed.Task.IsCompleted)
                {
                    await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
                }

                Dispatcher.UIThread.RunJobs();
            }
        });
    }

    [TestMethod]
    public async Task SftpSuccess_RecordsRecentConnectionOnHostCard()
    {
        var localDirectory = Path.Combine(_testDirectory, "recent-local");
        Directory.CreateDirectory(localDirectory);
        var host = await _service.CreateAsync(
            CreateSshHost("Recent SFTP host", "192.0.2.84") with
            {
                SshOptions = new SshOptions
                {
                    DefaultEntry = SshDefaultEntry.Sftp,
                },
            });
        var before = await _service.GetAsync(host.Id);
        var connectedAt = new DateTimeOffset(
            2026,
            12,
            6,
            6,
            45,
            0,
            TimeSpan.Zero);
        var factory = new RecordingSftpConnectionFactory();

        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var browser = new SftpBrowserViewModel(
                _service,
                new LocalFileSystem(),
                factory,
                localDirectory);
            var workspace = new WorkspaceViewModel(
                _service,
                new UiSshConnectionFactory(),
                new FixedTimeProvider(connectedAt),
                browser);
            try
            {
                await workspace.HostLibrary.InitializeAsync();
                await workspace.ConnectHostAsync(host);

                var after = await _service.GetAsync(host.Id);
                Assert.IsNotNull(after);
                Assert.AreEqual(connectedAt, after.LastConnectedUtc);
                Assert.AreEqual(before!.Revision + 1, after.Revision);

                var card = workspace.HostLibrary.Hosts.Single(
                    candidate => candidate.Profile.Id == host.Id);
                Assert.AreEqual(connectedAt, card.Profile.LastConnectedUtc);
            }
            finally
            {
                await workspace.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task ClosePane_ReleaseFailureStillRemovesPaneAndReports()
    {
        var localDirectory = Path.Combine(_testDirectory, "close-pane-local");
        Directory.CreateDirectory(localDirectory);
        var host = await _service.CreateAsync(
            CreateSshHost("Release failure host", "192.0.2.85"));
        var factory = new RecordingSftpConnectionFactory();

        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var browser = new SftpBrowserViewModel(
                _service,
                new LocalFileSystem(),
                factory,
                localDirectory);
            try
            {
                await browser.InitializeAsync();
                Assert.IsTrue(await browser.OpenHostAsync(host));
                var remotePane = browser.Panes.Single(
                    pane => pane.Host?.Id == host.Id);
                Assert.IsTrue(remotePane.IsReady);
                factory.LastSession!.DisposeException =
                    new IOException("The SFTP release failed.");

                await browser.ClosePaneAsync(remotePane);

                Assert.IsFalse(browser.Panes.Contains(remotePane));
                Assert.AreEqual(1, browser.Panes.Count);
                Assert.AreEqual(SftpText.CloseSessionFailed, browser.Notice);
            }
            finally
            {
                await browser.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task BrowserDispose_WaitsForClosingPaneRelease()
    {
        var localDirectory = Path.Combine(_testDirectory, "closing-pane-local");
        Directory.CreateDirectory(localDirectory);
        var host = await _service.CreateAsync(
            CreateSshHost("Close wait host", "192.0.2.86"));
        var factory = new RecordingSftpConnectionFactory();

        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var browser = new SftpBrowserViewModel(
                _service,
                new LocalFileSystem(),
                factory,
                localDirectory);
            var release = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            Task? closeTask = null;
            Task? disposeTask = null;
            try
            {
                await browser.InitializeAsync();
                Assert.IsTrue(await browser.OpenHostAsync(host));
                var remotePane = browser.Panes.Single(
                    pane => pane.Host?.Id == host.Id);
                factory.LastSession!.DisposeGate = release;

                closeTask = browser.ClosePaneAsync(remotePane);
                Assert.IsFalse(browser.Panes.Contains(remotePane));
                disposeTask = browser.DisposeAsync().AsTask();
                await Task.Delay(50);

                Assert.IsFalse(disposeTask.IsCompleted);
                release.SetResult();
                await closeTask.WaitAsync(TimeSpan.FromSeconds(5));
                await disposeTask.WaitAsync(TimeSpan.FromSeconds(5));
            }
            finally
            {
                release.TrySetResult();
                if (closeTask is not null)
                {
                    await closeTask.WaitAsync(TimeSpan.FromSeconds(5));
                }

                if (disposeTask is not null)
                {
                    await disposeTask.WaitAsync(TimeSpan.FromSeconds(5));
                }
                else
                {
                    await browser.DisposeAsync();
                }
            }
        });
    }

    [TestMethod]
    public async Task RetryUsesTheNewSavedProxyReference()
    {
        using var original = SecretMaterial.FromString(Guid.NewGuid().ToString("N"));
        using var replacement = SecretMaterial.FromString(Guid.NewGuid().ToString("N"));
        var host = await _service.CreateAsync(CreateSshHost("Retry", "server.test") with
        {
            SshOptions = new SshOptions
            {
                Proxy = new SshProxyOptions(SshProxyKind.Socks5, "proxy.test", 1080, "operator")
            }
        }, null, original);
        var factory = new UiSftpConnectionFactory();
        factory.EnqueueFailure(new HostConnectionException(HostConnectionError.ProxyCredentials, "Missing"));
        factory.EnqueueSession(new UiSftpDirectorySession());

        await RunUiAsync(async () =>
        {
            await using var browser = new SftpBrowserViewModel(_service, new LocalFileSystem(), factory, _testDirectory);
            Assert.IsTrue(await browser.OpenHostAsync(host));
            var pane = browser.Panes.Single(p => p.Host?.Id == host.Id);
            Assert.IsTrue(pane.CanRetry);
            var updated = await _service.UpdateAsync(host, null, replacement);
            await pane.RetryAsync();
            Assert.IsTrue(pane.IsReady, pane.ErrorMessage);
            Assert.AreEqual(updated.SshOptions.ProxyCredentialReference, factory.LastHost?.SshOptions.ProxyCredentialReference);
        });
    }

    [TestMethod]
    [DataRow(HostConnectionError.Authentication, "SftpAuthenticationFailedMessage")]
    [DataRow(HostConnectionError.ProxyCredentials, "SshProxyCredentialUnavailable")]
    public async Task ConnectionFailure_UsesLocalizedMessageWithoutExceptionText(
        HostConnectionError error, string messageKey)
    {
        const string sensitiveDetail =
            "The username and secret were rejected by the server.";
        var host = await _service.CreateAsync(
            CreateSshHost("Failing SFTP host", "192.0.2.82") with
            {
                SshOptions = new SshOptions
                {
                    DefaultEntry = SshDefaultEntry.Sftp,
                },
            });
        var connectedAt = new DateTimeOffset(
            2026,
            12,
            6,
            6,
            50,
            0,
            TimeSpan.Zero);
        var factory = new RecordingSftpConnectionFactory
        {
            ConnectHandler = (_, _, _) => throw new HostConnectionException(error, sensitiveDetail),
        };

        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var localDirectory = Path.Combine(_testDirectory, "failure-local");
            Directory.CreateDirectory(localDirectory);
            var browser = new SftpBrowserViewModel(
                _service,
                new LocalFileSystem(),
                factory,
                localDirectory);
            var workspace = new WorkspaceViewModel(
                _service,
                new UiSshConnectionFactory(),
                new FixedTimeProvider(connectedAt),
                browser);
            try
            {
                await workspace.ConnectHostAsync(host);
                var pane = browser.Panes.Single(
                    candidate => candidate.Host?.Id == host.Id);

                Assert.IsTrue(pane.HasError);
                Assert.AreEqual(SftpText.AuthenticationFailed, pane.ErrorTitle);
                Assert.AreEqual(Strings.Get(messageKey), pane.ErrorMessage);
                Assert.IsFalse(
                    string.Join(
                        "\n",
                        pane.ErrorTitle,
                        pane.ErrorMessage,
                        pane.ErrorDetail,
                        pane.ErrorPath)
                    .Contains(sensitiveDetail, StringComparison.Ordinal));

                var after = await _service.GetAsync(host.Id);
                Assert.IsNotNull(after);
                Assert.IsNull(after.LastConnectedUtc);
            }
            finally
            {
                await workspace.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task FileContextMenu_RenamesDeletesAndRefusesDirectories()
    {
        var localDirectory = Path.Combine(_testDirectory, "file-actions-local");
        Directory.CreateDirectory(localDirectory);
        var host = await _service.CreateAsync(
            CreateSshHost("File actions", "192.0.2.230") with
            {
                SshOptions = new SshOptions
                {
                    DefaultEntry = SshDefaultEntry.Sftp,
                    SftpStartupPath = "/work",
                },
            });
        var remote = new UiSftpDirectorySession
        {
            WorkingDirectory = "/work",
        };
        remote.SetEntries(
            "/work",
            FileEntryFor("/work/one.txt", "one.txt", 10),
            FileEntryFor("/work/two.txt", "two.txt", 20),
            DirectoryEntryFor("/work/tools", "tools"));
        remote.SetFile("/work/one.txt", 1, 2, 3, 4, 5);
        var factory = new UiSftpConnectionFactory();
        factory.EnqueueSession(remote);

        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var browser = new SftpBrowserViewModel(
                _service,
                new LocalFileSystem(),
                factory,
                localDirectory,
                new SftpFileOperations(new FileCopier()));
            var pane = browser.Panes[1];
            var prompt = new UiFileOperationPrompt();
            var view = new SftpPaneView(browser, pane)
            {
                FileOperationPrompt = prompt,
            };
            var window = new Window
            {
                Width = 900,
                Height = 600,
                Content = new Grid
                {
                    Children = { view },
                },
            };
            Arc.MenuSurface? surface = null;
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                await pane.OpenHostAsync(host);
                await WaitUntilAsync(
                    () => pane.IsReady && pane.VisibleFiles.Count == 3,
                    "The writable file rows did not render.");
                surface = Arc.ContextMenu.GetMenu(view.TableControl);
                Assert.IsNotNull(surface);
                var menu = surface;

                var one = pane.VisibleFiles.Single(
                    file => file.Name == "one.txt");
                await SelectFileRowAsync(
                    window,
                    view.TableControl,
                    one,
                    RawInputModifiers.None,
                    () =>
                        pane.SelectedItems.Count == 1 &&
                        pane.SelectedItems.Contains(one),
                    "The first file row was not selected.");
                prompt.RenameName = "one-renamed.txt";
                await RaiseMenuAsync(
                    menu,
                    () => RaiseContextRequested(view.TableControl),
                    () => Entry(menu, SftpText.Rename).IsEnabled,
                    "The writable file menu did not open.");
                var menuEntries = menu.Items
                    .OfType<Arc.MenuEntry>()
                    .ToArray();
                Assert.AreEqual(9, menuEntries.Length);
                Assert.AreEqual(SftpText.Edit, menuEntries[0].Header);
                Assert.IsTrue(menuEntries[0].HasSubmenu);
                Assert.AreEqual(SftpText.Rename, menuEntries[2].Header);
                Assert.AreEqual(
                    SftpText.Permissions,
                    menuEntries[3].Header);
                Assert.AreEqual(SftpText.CopyPath, menuEntries[4].Header);
                Assert.AreEqual(SftpText.Delete, menuEntries[5].Header);
                Assert.AreEqual(
                    SftpText.NewFolder,
                    menuEntries[6].Header);
                Assert.AreEqual(
                    SftpText.UploadMenu,
                    menuEntries[7].Header);
                Assert.AreEqual(SftpText.Refresh, menuEntries[8].Header);
                Assert.IsInstanceOfType<Arc.MenuEntrySeparator>(
                    menu.Items[6]);
                Entry(menu, SftpText.Rename).PerformClick();
                await WaitUntilAsync(
                    () =>
                        pane.IsReady &&
                        remote.Renames.Any(rename =>
                            rename.SourcePath == "/work/one.txt" &&
                            rename.DestinationPath == "/work/one-renamed.txt" &&
                            rename.Mode == FilePublishMode.FailIfExists) &&
                        pane.VisibleFiles.Any(file =>
                            file.Name == "one-renamed.txt"),
                    "The single selected file was not renamed.");

                menu.Close(false);
                await WaitUntilAsync(
                    () => !menu.IsOpen,
                    "The rename menu did not close.");
                var two = pane.VisibleFiles.Single(
                    file => file.Name == "two.txt");
                var renamed = pane.VisibleFiles.Single(
                    file => file.Name == "one-renamed.txt");
                await SelectFileRowAsync(
                    window,
                    view.TableControl,
                    renamed,
                    RawInputModifiers.None,
                    () =>
                        pane.SelectedItems.Count == 1 &&
                        pane.SelectedItems.Contains(renamed),
                    "The renamed file row was not selected.");
                await SelectFileRowAsync(
                    window,
                    view.TableControl,
                    two,
                    RawInputModifiers.Control,
                    () =>
                        pane.SelectedItems.Count == 2 &&
                        pane.SelectedItems.Contains(renamed) &&
                        pane.SelectedItems.Contains(two),
                    "The second file row was not added to the selection.");
                await RaiseMenuAsync(
                    menu,
                    () => RaiseContextRequested(view.TableControl),
                    () => menu.Items.Count == 10,
                    "The multi-selection file menu did not open.");
                Assert.IsTrue(Entry(menu, SftpText.Delete).IsEnabled);
                Entry(menu, SftpText.Delete).PerformClick();
                await WaitUntilAsync(
                    () =>
                        pane.IsReady &&
                        remote.DeletedPaths.Count == 2 &&
                        pane.VisibleFiles.Count == 1,
                    "The multi-selection delete did not remove both files.");

                menu.Close(false);
                await WaitUntilAsync(
                    () => !menu.IsOpen,
                    "The delete menu did not close.");
                var tools = pane.VisibleFiles.Single(
                    file => file.Name == "tools");
                await SelectFileRowAsync(
                    window,
                    view.TableControl,
                    tools,
                    RawInputModifiers.None,
                    () =>
                        pane.SelectedItems.Count == 1 &&
                        pane.SelectedItems.Contains(tools),
                    "The directory row was not selected.");
                await RaiseMenuAsync(
                    menu,
                    () => RaiseContextRequested(view.TableControl),
                    () => menu.Items.Count == 10,
                    "The directory menu did not open.");
                Assert.IsTrue(Entry(menu, SftpText.Open).IsEnabled);
                Assert.IsTrue(Entry(menu, SftpText.Delete).IsEnabled);
                Assert.IsTrue(Entry(menu, SftpText.Rename).IsEnabled);
                prompt.RenameName = "tools-renamed";
                Entry(menu, SftpText.Rename).PerformClick();
                await WaitUntilAsync(
                    () =>
                        pane.IsReady &&
                        remote.Renames.Any(rename =>
                            rename.SourcePath == "/work/tools" &&
                            rename.DestinationPath == "/work/tools-renamed" &&
                            rename.Mode == FilePublishMode.FailIfExists) &&
                        pane.VisibleFiles.Any(file =>
                            file.Name == "tools-renamed"),
                    "The selected directory was not renamed.");

                menu.Close(false);
                await WaitUntilAsync(
                    () => !menu.IsOpen,
                    "The directory rename menu did not close.");
                var renamedTools = pane.VisibleFiles.Single(
                    file => file.Name == "tools-renamed");
                await SelectFileRowAsync(
                    window,
                    view.TableControl,
                    renamedTools,
                    RawInputModifiers.None,
                    () =>
                        pane.SelectedItems.Count == 1 &&
                        pane.SelectedItems.Contains(renamedTools),
                    "The renamed directory row was not selected.");
                await RaiseMenuAsync(
                    menu,
                    () => RaiseContextRequested(view.TableControl),
                    () => Entry(menu, SftpText.Delete).IsEnabled,
                    "The renamed directory menu did not open.");
                Entry(menu, SftpText.Delete).PerformClick();
                await WaitUntilAsync(
                    () =>
                        pane.IsReady &&
                        remote.DeletedPaths.Count == 3 &&
                        pane.VisibleFiles.Count == 0,
                    "The selected directory was not deleted.");

                Assert.IsTrue(
                    remote.Renames.Any(rename =>
                        rename.SourcePath == "/work/one.txt" &&
                        rename.DestinationPath == "/work/one-renamed.txt" &&
                        rename.Mode == FilePublishMode.FailIfExists));

                menu.Close(false);
                await WaitUntilAsync(
                    () => !menu.IsOpen,
                    "The directory menu did not close.");
                pane.ClearSelectionForContextMenu();
                await RaiseMenuAsync(
                    menu,
                    () => RaiseContextRequested(view.TableControl),
                    () => menu.Items.Count == 3,
                    "The blank menu did not open.");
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
                Assert.IsTrue(
                    Entry(menu, SftpText.NewFolder).IsEnabled);
                Assert.IsTrue(Entry(menu, SftpText.Refresh).IsEnabled);

                remote.SetEntries(
                    "/work",
                    DirectoryEntryFor("/work/tools", "tools"),
                    FileEntryFor("/work/refreshed.txt", "refreshed.txt", 30));
                var listCount = remote.ListCallCount("/work");
                Entry(menu, SftpText.Refresh).PerformClick();
                await WaitUntilAsync(
                    () =>
                        remote.ListCallCount("/work") > listCount &&
                        pane.VisibleFiles.Any(file =>
                            file.Name == "refreshed.txt"),
                    "The refresh command did not reload the current pane.");
            }
            finally
            {
                surface?.Close(false);
                window.Close();
                Dispatcher.UIThread.RunJobs();
                view.Dispose();
                await browser.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task LocalPane_CreatesFolderWithInjectedStorage()
    {
        var localDirectory = Path.Combine(_testDirectory, "local-create");
        Directory.CreateDirectory(localDirectory);

        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var browser = new SftpBrowserViewModel(
                _service,
                new LocalFileSystem(),
                new UiSftpConnectionFactory(),
                localDirectory,
                localFileStorage: new LocalFileStorage());
            try
            {
                await browser.InitializeAsync();
                var pane = browser.Panes[0];
                var context = pane.CaptureFileOperationContext();
                Assert.IsTrue(pane.CanCreateFolder(context));

                var notices = new List<(string Title, string? Detail)>();
                await FileOperationActions.NewFolderAsync(
                    new Grid(),
                    pane,
                    context,
                    static () => true,
                    () => pane.IsFileOperationContextCurrent(context),
                    static () => true,
                    new UiFileOperationPrompt
                    {
                        NewFolderName = "archive",
                    },
                    (title, detail) => notices.Add((title, detail)));

                Assert.IsTrue(
                    Directory.Exists(
                        Path.Combine(localDirectory, "archive")));
                Assert.AreEqual(1, notices.Count);
                Assert.IsTrue(
                    pane.VisibleFiles.Any(file =>
                        file.Name == "archive" &&
                        file.Kind == FileEntryKind.Directory));

                context = pane.CaptureFileOperationContext();
                notices.Clear();
                await FileOperationActions.NewFolderAsync(
                    new Grid(),
                    pane,
                    context,
                    static () => true,
                    () => pane.IsFileOperationContextCurrent(context),
                    static () => true,
                    new UiFileOperationPrompt
                    {
                        NewFolderName = "archive",
                    },
                    (title, detail) => notices.Add((title, detail)));

                Assert.AreEqual(1, notices.Count);
                Assert.IsTrue(
                    Directory.Exists(
                        Path.Combine(localDirectory, "archive")));
            }
            finally
            {
                await browser.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task LocalPane_WithoutInjectedStorageDisablesCreateFolder()
    {
        var localDirectory = Path.Combine(_testDirectory, "local-no-storage");
        Directory.CreateDirectory(localDirectory);

        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var browser = new SftpBrowserViewModel(
                _service,
                new LocalFileSystem(),
                new UiSftpConnectionFactory(),
                localDirectory);
            try
            {
                await browser.InitializeAsync();
                var pane = browser.Panes[0];
                Assert.IsFalse(
                    pane.CanCreateFolder(
                        pane.CaptureFileOperationContext()));
            }
            finally
            {
                await browser.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public void PosixCombine_AllowsBackslashAndRejectsPathSegments()
    {
        Assert.AreEqual(
            "/srv/app/back\\slash",
            SftpPathRules.Combine("/srv/app", "back\\slash", FilePathStyle.Posix));
        Assert.AreEqual(
            "/back\\slash",
            SftpPathRules.Combine("/", "back\\slash", FilePathStyle.Posix));

        foreach (var invalid in new[] { ".", "..", "folder/name", "bad\nname" })
        {
            Assert.ThrowsExactly<ArgumentException>(
                () => SftpPathRules.Combine("/srv", invalid, FilePathStyle.Posix));
        }

        Assert.ThrowsExactly<ArgumentException>(
            () => SftpPathRules.Combine(
                "C:\\srv",
                "back\\slash",
                FilePathStyle.Windows));
    }

    [TestMethod]
    public async Task TransferCapture_IsBlockedWhilePathListingChanges()
    {
        var localDirectory = Path.Combine(_testDirectory, "transfer-local");
        Directory.CreateDirectory(localDirectory);
        var host = await _service.CreateAsync(
            CreateSshHost("Transfer gate", "192.0.2.82") with
            {
                SshOptions = new SshOptions
                {
                    SftpStartupPath = "/srv/one",
                },
            });
        var remote = new UiSftpDirectorySession
        {
            WorkingDirectory = "/srv/one",
            ListGatePath = "/srv/two",
        };
        remote.SetEntries(
            "/srv/one",
            FileEntryFor("/srv/one/one.txt", "one.txt", 10));
        remote.SetEntries(
            "/srv/two",
            FileEntryFor("/srv/two/two.txt", "two.txt", 20));
        remote.ListGate = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = new UiSftpConnectionFactory();
        factory.EnqueueSession(remote);
        var queue = new RecordingTransferQueue();

        await RunUiAsync(async () =>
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
                await browser.OpenHostAsync(host);
                var source = browser.Panes.Single(pane => pane.IsRemote);
                var destination = browser.Panes.Single(pane => pane.IsLocal);
                var files = source.VisibleFiles.ToArray();
                var selection = browser.CaptureLocalTransferSelection(
                    source,
                    destination,
                    files);
                Assert.IsNotNull(selection);

                var navigation = source.NavigateAsync("/srv/two");
                await WaitUntilAsync(
                    () => remote.ListCallCount("/srv/two") == 1,
                    "The replacement listing did not start.");
                Assert.IsTrue(source.IsNavigating);

                Assert.IsNull(
                    browser.CaptureLocalTransferSelection(
                        source,
                        destination,
                        files));

                remote.ListGate.TrySetResult();
                await navigation.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.AreEqual("/srv/two", source.CurrentPath);
                Assert.IsFalse(source.IsNavigating);
                Assert.IsTrue(
                    browser.TryEnqueueLocalTransfers(selection));
                Assert.AreEqual(1, queue.Requests.Count);
                Assert.AreEqual(
                    "/srv/one/one.txt",
                    queue.Requests[0].SourcePath);
                Assert.AreEqual(
                    localDirectory,
                    queue.Requests[0].DestinationDirectory);
            }
            finally
            {
                remote.ListGate?.TrySetResult();
                await browser.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task FileTable_ModifiedColumnSortsAcrossYears()
    {
        var localDirectory = Path.Combine(_testDirectory, "sort-local");
        Directory.CreateDirectory(localDirectory);
        var host = await _service.CreateAsync(
            CreateSshHost("Modified sort", "[REDACTED]") with
            {
                SshOptions = new SshOptions
                {
                    SftpStartupPath = "/work",
                },
            });
        var remote = new UiSftpDirectorySession
        {
            WorkingDirectory = "/work",
        };
        remote.SetEntries(
            "/work",
            FileEntryFor("/work/newer.txt", "newer.txt", 10) with
            {
                LastWriteTimeUtc = new DateTimeOffset(2025, 1, 10, 12, 0, 0, TimeSpan.Zero),
            },
            FileEntryFor("/work/older.txt", "older.txt", 20) with
            {
                LastWriteTimeUtc = new DateTimeOffset(2024, 12, 20, 12, 0, 0, TimeSpan.Zero),
            },
            FileEntryFor("/work/middle.txt", "middle.txt", 30) with
            {
                LastWriteTimeUtc = new DateTimeOffset(2025, 6, 15, 12, 0, 0, TimeSpan.Zero),
            });
        var factory = new UiSftpConnectionFactory();
        factory.EnqueueSession(remote);

        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var browser = new SftpBrowserViewModel(
                _service,
                new LocalFileSystem(),
                factory,
                localDirectory);
            var pane = browser.Panes[1];
            using var view = new SftpPaneView(browser, pane);
            var window = new Window
            {
                Width = 900,
                Height = 600,
                Content = new Grid
                {
                    Children = { view },
                },
            };
            try
            {
                window.Show();
                await pane.OpenHostAsync(host);
                await WaitUntilAsync(
                    () => pane.IsReady && pane.VisibleFiles.Count == 3,
                    "The remote file rows did not render.");

                var table = view.TableControl;
                var modified = table.Columns.Single(column => column.Key == "modified");
                string[] ascending =
                [
                    "older.txt",
                    "newer.txt",
                    "middle.txt",
                ];
                string[] descending = ascending.Reverse().ToArray();

                table.Sort(modified, Arc.DataTableSortDirection.Ascending);
                await WaitUntilAsync(
                    () => FileTableTestHelpers.RenderedFileNames(table)
                        .SequenceEqual(ascending),
                    $"The modified column did not sort across years. Actual order: {string.Join(", ", FileTableTestHelpers.RenderedFileNames(table))}");

                table.Sort(modified, Arc.DataTableSortDirection.Descending);
                await WaitUntilAsync(
                    () => FileTableTestHelpers.RenderedFileNames(table)
                        .SequenceEqual(descending),
                    $"The modified column did not reverse the cross-year order. Actual order: {string.Join(", ", FileTableTestHelpers.RenderedFileNames(table))}");
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
                view.Dispose();
                await browser.DisposeAsync();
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

    private static async Task SelectFileRowAsync(
        Window window,
        Arc.Table table,
        SftpFileItemViewModel file,
        RawInputModifiers modifiers,
        Func<bool> selected,
        string failureMessage)
    {
        Control? row = null;
        await WaitUntilAsync(
            () =>
            {
                Dispatcher.UIThread.RunJobs();
                row = table.GetVisualDescendants()
                    .OfType<Control>()
                    .FirstOrDefault(control =>
                        control.IsEffectivelyVisible &&
                        ReferenceEquals(control.DataContext, file));
                return row is not null;
            },
            $"The row for '{file.Name}' did not render.");
        var point = row!.TranslatePoint(
            new Point(
                row.Bounds.Width / 2,
                row.Bounds.Height / 2),
            window) ?? throw new AssertFailedException(
            $"The row for '{file.Name}' is not in the window.");
        window.MouseDown(
            point,
            MouseButton.Left,
            modifiers);
        window.MouseUp(
            point,
            MouseButton.Left,
            modifiers);
        Dispatcher.UIThread.RunJobs();
        await WaitUntilAsync(
            selected,
            failureMessage);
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

    private static async Task RaiseMenuAsync(
        Arc.MenuSurface surface,
        Action raise,
        Func<bool> ready,
        string failureMessage)
    {
        var opened = false;
        void OnOpened(object? sender, EventArgs e)
        {
            opened = true;
        }

        surface.Opened += OnOpened;
        try
        {
            raise();
            await WaitUntilAsync(
                () => opened && ready(),
                failureMessage);
        }
        finally
        {
            surface.Opened -= OnOpened;
        }
    }

    private static FileEntry FileEntryFor(
        string path,
        string name,
        long size)
    {
        return new FileEntry(
            path,
            name,
            FileEntryKind.File,
            size,
            DateTimeOffset.UnixEpoch,
            "-rw-r--r--",
            1000,
            1000);
    }

    private static FileEntry DirectoryEntryFor(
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

    private static HostProfile CreateSshHost(string name, string address)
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

    private static void UseTestTheme()
    {
        Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
        Palette.Apply(dark: false);
    }

    private static async Task RunUiAsync(Func<Task> action)
    {
        await UiTestRunner.RunAsync(action);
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

            await Task.Delay(25);
        }
    }

    private sealed class RecordingSftpConnectionFactory : ISftpConnectionFactory
    {
        public Func<
            HostProfile,
            ISshConnectionInteraction,
            CancellationToken,
            ValueTask<ISftpDirectorySession>> ConnectHandler { get; set; } =
            (host, _, _) =>
            {
                var startupPath = host.SshOptions?.SftpStartupPath;
                return ValueTask.FromResult<ISftpDirectorySession>(
                    new RecordingSftpDirectorySession
                    {
                        WorkingDirectory = string.IsNullOrWhiteSpace(startupPath)
                            ? "/home/operator"
                            : startupPath,
                    });
            };

        public int ConnectCount { get; private set; }

        public RecordingSftpDirectorySession? LastSession { get; private set; }

        public ValueTask<ISftpDirectorySession> ConnectSftpAsync(
            HostProfile host,
            ISshConnectionInteraction interaction,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ConnectCount++;
            var result = ConnectHandler(host, interaction, cancellationToken);
            if (!result.IsCompletedSuccessfully)
            {
                return AwaitSessionAsync(result);
            }

            LastSession = (RecordingSftpDirectorySession)result.Result;
            return result;
        }

        private async ValueTask<ISftpDirectorySession> AwaitSessionAsync(
            ValueTask<ISftpDirectorySession> pending)
        {
            var session = await pending.ConfigureAwait(false);
            LastSession = (RecordingSftpDirectorySession)session;
            return session;
        }
    }

    private sealed class RecordingSftpDirectorySession : ISftpDirectorySession
    {
        public string WorkingDirectory { get; set; } = "/home/operator";

        public Exception? DisposeException { get; set; }

        public TaskCompletionSource? DisposeGate { get; set; }

        public bool IsConnected => !IsDisposed;

        public bool IsDisposed { get; private set; }

        public ValueTask<IReadOnlyList<FileEntry>> ListAsync(
            string path,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            IReadOnlyList<FileEntry> entries =
            [
                new(
                    $"{path.TrimEnd('/')}/readme.md",
                    "readme.md",
                    FileEntryKind.File,
                    128,
                    DateTimeOffset.UnixEpoch,
                    "-rw-r--r--",
                    1000),
            ];
            return ValueTask.FromResult(entries);
        }

        public async ValueTask DisposeAsync()
        {
            IsDisposed = true;
            if (DisposeException is { } exception)
            {
                throw exception;
            }

            if (DisposeGate is { } gate)
            {
                await gate.Task.ConfigureAwait(false);
            }
        }
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }
}
