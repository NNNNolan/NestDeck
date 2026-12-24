using System.Diagnostics;
using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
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
using NestDeck.Transfers;
using NestDeck.Models.Sftp;
using NestDeck.Models.Transfers;
using NestDeck.Resources;
using NestDeck.Styles;
using NestDeck.ViewModels.Sessions;
using NestDeck.ViewModels.Sftp;
using NestDeck.ViewModels.Transfers;
using NestDeck.ViewModels.Workspace;
using NestDeck.Views.Sessions;
using NestDeck.Views.Sftp;
using NestDeck.Views.Transfers;
using NestDeck.Views.Workspace;
using Arc = TKCode.Arc;

namespace NestDeck.UI.Tests;

[TestClass]
public sealed class TransferWorkspaceUiTests
{
    private const double PrototypeWidth = 1440;
    private const double PrototypeHeight = 900;
    private const double MinimumWidth = 900;
    private const double MinimumHeight = 600;

    private static readonly DateTimeOffset ReleaseModified =
        new(2026, 12, 5, 10, 42, 3, TimeSpan.Zero);

    private static readonly DateTimeOffset ReadmeModified =
        new(2026, 12, 5, 10, 43, 7, TimeSpan.Zero);

    private string _testDirectory = null!;
    private string _localDirectory = null!;
    private string _downloadDirectory = null!;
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
        _downloadDirectory = Path.Combine(_testDirectory, "downloads");
        Directory.CreateDirectory(_localDirectory);
        Directory.CreateDirectory(_downloadDirectory);

        _hostStore = new SqliteHostStore(
            Path.Combine(_testDirectory, "remote.db"));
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
    public async Task TwoEntrypoints_ShareQueuePopoverAndCapturedTransferSnapshot(
        bool dark,
        string theme)
    {
        var host = await CreateHostAsync();
        var queue = new RecordingTransferQueue();
        var screenshots = Path.Combine(
            FindRepositoryRoot(),
            "artifacts",
            "ui-snapshots");
        Directory.CreateDirectory(screenshots);

        await UiTestRunner.RunAsync(async () =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("zh-Hans"));
            Palette.Apply(dark);

            var sshFactory = new UiSshConnectionFactory();
            sshFactory.EnqueueConnection(
                new FakeSshSessionConnection(new FakeSshTerminalChannel()));
            var dockFactory = new UiSftpConnectionFactory();
            dockFactory.EnqueueSession(CreateRemoteSession());
            var browserFactory = new UiSftpConnectionFactory();
            browserFactory.EnqueueSession(CreateRemoteSession());
            var browser = new SftpBrowserViewModel(
                _service,
                new LocalFileSystem(),
                browserFactory,
                _localDirectory);
            var workspace = new WorkspaceViewModel(
                _service,
                sshFactory,
                sftpBrowser: browser,
                filesFactory: dockFactory,
                transferQueue: queue);
            var session = new SshSessionTabViewModel(
                host,
                sshFactory,
                filesFactory: dockFactory,
                transferQueue: queue,
                transferInteraction: workspace.TransferInteraction);
            workspace.AddSession(session);
            workspace.SelectedSession = session;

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
                await session.ConnectAsync();
                await WaitUntilAsync(
                    () => session.Files is
                    {
                        Pane.IsReady: true,
                        Root.IsLoaded: true,
                    } &&
                    HasText(window, "release.tar.gz"),
                    "The SSH file dock did not render the remote files.");

                var dock = window.GetVisualDescendants()
                    .OfType<SshFileDockView>()
                    .Single();
                dock.ChooseDownloadDirectory = _ =>
                    Task.FromResult<string?>(_downloadDirectory);
                await session.ToggleFilesCommand.ExecuteAsync(null);
                await WaitUntilAsync(
                    () => !session.IsFileDockVisible &&
                          !dock.IsEffectivelyVisible,
                    "The SSH file dock did not hide for the empty snapshot.");

                var sessionEntry = FindNamed<Button>(
                    window,
                    "SessionTransfersButton");
                Click(sessionEntry);
                await WaitUntilAsync(
                    () => FindPopover(window).IsOpen,
                    "The session transfer entry did not open.");
                var popover = FindPopover(window);
                var emptySurface = popover.Surface;
                Assert.IsNotNull(
                    emptySurface,
                    "The shared transfer popover did not create its surface.");
                AssertSurfaceWidths(emptySurface);
                Assert.IsTrue(
                    HasText(emptySurface, TransferText.Empty),
                    "The empty transfer state was not rendered.");
                CaptureScreenshot(
                    window,
                    screenshots,
                    $"transfers-{theme}.png",
                    PrototypeWidth,
                    PrototypeHeight);

                popover.Close();
                await WaitUntilAsync(
                    () => !popover.IsOpen,
                    "The empty transfer popover did not close.");

                await session.ToggleFilesCommand.ExecuteAsync(null);
                await WaitUntilAsync(
                    () => session.IsFileDockVisible &&
                          dock.IsEffectivelyVisible,
                    "The SSH file dock did not reopen for the download.");
                var release = session.Files!.Pane.VisibleFiles.Single(
                    file => file.Name == "release.tar.gz");
                session.Files.Pane.SelectedItems.Clear();
                session.Files.Pane.SelectedItems.Add(release);
                await WaitUntilAsync(
                    () => session.Files.CanDownload &&
                          FindNamed<Button>(dock, "DownloadButton").IsEnabled,
                    "The selected SSH download did not become available.");
                Click(FindNamed<Button>(dock, "DownloadButton"));
                await WaitUntilAsync(
                    () => queue.Requests.Count == 1 &&
                          queue.GetTasks().Count == 1 &&
                          workspace.Transfers.Tasks.Count == 1,
                    "The SSH download button did not enqueue the captured file.");

                AssertRequest(
                    queue.Requests[0],
                    host,
                    "/srv/workspace/release.tar.gz",
                    _downloadDirectory,
                    "release.tar.gz",
                    5_872_026,
                    ReleaseModified);
                var firstSnapshot = queue.GetTasks().Single();
                queue.Seed(
                    firstSnapshot with
                    {
                        HostId = queue.Requests[0].Host.Id,
                        HostName = queue.Requests[0].Host.Name,
                        SourcePath = queue.Requests[0].SourcePath,
                        DestinationPath = Path.Combine(
                            queue.Requests[0].DestinationDirectory,
                            queue.Requests[0].DestinationFileName),
                        TotalBytes = queue.Requests[0].SourceSize,
                        State = TransferState.Transferring,
                        BytesTransferred = 1_400_000,
                    },
                    TransferChangeKind.Updated);
                Dispatcher.UIThread.RunJobs();
                await WaitUntilAsync(
                    () => popover.Surface is { } surface &&
                          HasText(surface, "release.tar.gz"),
                    "The active SSH transfer did not render in the popover.");
                var sshSurface = popover.Surface;
                Assert.IsNotNull(
                    sshSurface,
                    "The SSH transfer popover did not have a surface.");
                AssertSurfaceWidths(sshSurface);
                if (popover.IsOpen)
                {
                    popover.Close();
                }
                await WaitUntilAsync(
                    () => !popover.IsOpen,
                    "The session transfer popover did not close.");

                await workspace.ShowSftpCommand.ExecuteAsync(null);
                await WaitUntilAsync(
                    () => workspace.IsSftpVisible &&
                          browser.Panes[0].IsReady &&
                          browser.SshHosts.Any(candidate => candidate.Id == host.Id),
                    "The shared SFTP page did not become ready.");
                Assert.IsTrue(await browser.OpenHostAsync(host));
                await WaitUntilAsync(
                    () => browser.Panes.Any(pane =>
                        pane.Host?.Id == host.Id &&
                        pane.IsReady &&
                        pane.VisibleFiles.Any(file => file.Name == "README.md")),
                    "The SFTP endpoint did not render the remote files.");
                Dispatcher.UIThread.RunJobs();

                var remote = browser.Panes.Single(
                    pane => pane.Host?.Id == host.Id && pane.IsReady);
                var remoteView = window.GetVisualDescendants()
                    .OfType<SftpPaneView>()
                    .Single(view =>
                        view.GetVisualDescendants()
                            .OfType<Arc.Table>()
                            .Any(table =>
                                ReferenceEquals(table.ItemsSource, remote.VisibleFiles)));
                var readme = remote.VisibleFiles.Single(
                    file => file.Name == "README.md");
                remote.SelectedItems.Clear();
                remote.SelectedItems.Add(readme);
                var transferButton = FindNamed<Button>(
                    remoteView,
                    "TransferButton");
                await WaitUntilAsync(
                    () => transferButton.IsEnabled,
                    "The SFTP transfer dropdown did not enable.");
                var menu = remoteView.GetVisualDescendants()
                    .OfType<Arc.DropdownMenu>()
                    .Single(candidate =>
                        ReferenceEquals(candidate.Trigger, transferButton));
                menu.Open(true);
                await WaitUntilAsync(
                    () => menu.IsOpen &&
                          menu.Items.OfType<Arc.MenuEntry>().Any(
                              entry => entry.IsEnabled),
                    "The SFTP transfer dropdown did not list the local pane.");
                var localEntry = menu.Items
                    .OfType<Arc.MenuEntry>()
                    .Single(entry => entry.IsEnabled);
                StringAssert.Contains(
                    localEntry.Header?.ToString() ?? string.Empty,
                    _localDirectory);
                localEntry.PerformClick();
                await WaitUntilAsync(
                    () => queue.Requests.Count == 2,
                    "The local-pane dropdown item did not enqueue the file.");

                AssertRequest(
                    queue.Requests[1],
                    host,
                    "/srv/workspace/README.md",
                    _localDirectory,
                    "README.md",
                    2_162,
                    ReadmeModified);
                var secondSnapshot = queue.GetTasks().Single(
                    task => task.Id != firstSnapshot.Id);
                queue.Seed(
                    secondSnapshot with
                    {
                        HostId = queue.Requests[1].Host.Id,
                        HostName = queue.Requests[1].Host.Name,
                        SourcePath = queue.Requests[1].SourcePath,
                        DestinationPath = Path.Combine(
                            queue.Requests[1].DestinationDirectory,
                            queue.Requests[1].DestinationFileName),
                        TotalBytes = queue.Requests[1].SourceSize,
                        State = TransferState.Succeeded,
                        IsFinished = true,
                        BytesTransferred = queue.Requests[1].SourceSize,
                    },
                    TransferChangeKind.Updated);
                Dispatcher.UIThread.RunJobs();

                if (popover.IsOpen)
                {
                    popover.Close();
                }
                await WaitUntilAsync(
                    () => !popover.IsOpen,
                    "The active transfer popover did not close.");
                var sftpEntry = FindNamed<Button>(
                    window,
                    "SftpTransfersButton");
                Assert.IsTrue(
                    sftpEntry.IsEffectivelyVisible,
                    "The SFTP transfer entry was not visible.");
                Click(sftpEntry);
                await WaitUntilAsync(
                    () => popover.IsOpen &&
                          workspace.Transfers.Tasks.Count == 2,
                    "The SFTP transfer entry did not open the shared queue.");
                Dispatcher.UIThread.RunJobs();

                CollectionAssert.AreEqual(
                    new[] { firstSnapshot.Id, secondSnapshot.Id },
                    workspace.Transfers.Tasks.Select(task => task.Id).ToArray());

                if (popover.IsOpen)
                {
                    popover.Close();
                }
                await WaitUntilAsync(
                    () => !popover.IsOpen,
                    "The SFTP transfer popover did not close.");
                workspace.SelectedSession = session;
                await WaitUntilAsync(
                    () => workspace.IsSessionVisible &&
                          session.IsSelected &&
                          !workspace.IsSftpVisible,
                    "The SSH workspace did not regain focus.");
                if (session.IsFileDockVisible)
                {
                    await session.CloseFileDockCommand.ExecuteAsync(null);
                    await WaitUntilAsync(
                        () => !session.IsFileDockVisible &&
                              !dock.IsEffectivelyVisible,
                        "The SSH file dock did not hide for the active snapshot.");
                }
                Click(sessionEntry);
                await WaitUntilAsync(
                    () => popover.IsOpen &&
                          workspace.Transfers.Tasks.Count == 2,
                    "The session transfer entry did not reopen the shared queue.");
                Dispatcher.UIThread.RunJobs();

                var activeSurface = popover.Surface;
                Assert.IsNotNull(
                    activeSurface,
                    "The active transfer popover did not have a surface.");
                AssertSurfaceWidths(activeSurface);
                Assert.IsTrue(
                    HasText(activeSurface, "release.tar.gz"),
                    "The active SSH transfer was not rendered.");
                Assert.IsTrue(
                    HasText(activeSurface, "README.md"),
                    "The active SFTP transfer was not rendered.");
                var transferList = activeSurface.GetVisualDescendants()
                    .OfType<TransferListView>()
                    .Single();
                Assert.AreSame(
                    workspace.Transfers,
                    transferList.DataContext);
                CaptureScreenshot(
                    window,
                    screenshots,
                    $"transfer-active-{theme}.png",
                    PrototypeWidth,
                    PrototypeHeight);

                window.Width = MinimumWidth;
                window.Height = MinimumHeight;
                await WaitUntilAsync(
                    () => Math.Abs(
                              window.ClientSize.Width - MinimumWidth) <= 0.5 &&
                          Math.Abs(
                              window.ClientSize.Height - MinimumHeight) <= 0.5,
                    "The transfer workspace did not reach 900x600.");
                Dispatcher.UIThread.RunJobs();
                AssertSurfaceWidths(activeSurface);
                var surfaceOrigin = activeSurface.TranslatePoint(
                    new Point(0, 0),
                    window);
                Assert.IsNotNull(
                    surfaceOrigin,
                    "The transfer popover was not attached to the window.");
                var surfaceBounds = new Rect(
                    surfaceOrigin.Value,
                    activeSurface.Bounds.Size);
                AssertRectInside(
                    surfaceBounds,
                    new Rect(new Point(0, 0), window.ClientSize),
                    "transfer popover");
                Assert.IsTrue(
                    transferList.Bounds.Width >= 292 - 0.5,
                    "The transfer list was clipped below its prototype width.");

                var queuedId = firstSnapshot.Id;
                await workspace.CloseSessionAsync(session);
                await WaitUntilAsync(
                    () => workspace.Sessions.Count == 0,
                    "The ordinary SSH tab did not close.");
                Assert.IsTrue(
                    queue.GetTasks().Any(task => task.Id == queuedId),
                    "Closing the SSH tab removed its queued transfer.");
                Assert.IsFalse(
                    queue.CanceledIds.Contains(queuedId),
                    "Closing the SSH tab canceled its queued transfer.");
            }
            finally
            {
                await workspace.DisposeAsync();
                window.Close();
                await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Dispatcher.UIThread.RunJobs();
                Palette.Apply(dark: false);
                Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
            }
        });
    }

    [TestMethod]
    public async Task WindowClose_CancelsActiveTransfersAndWaitsForQueueIdle()
    {
        var queue = new RecordingTransferQueue();
        var idleBarrier = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        queue.WaitForIdleGate = idleBarrier.Task;
        var taskId = Guid.NewGuid();

        await UiTestRunner.RunAsync(async () =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
            Palette.Apply(dark: false);
            var workspace = new WorkspaceViewModel(
                _service,
                new UiSshConnectionFactory(),
                transferQueue: queue);
            var window = new WorkspaceWindow(workspace);
            var closed = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            window.Closed += (_, _) => closed.TrySetResult();

            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                queue.Seed(
                    RecordingTransferQueue.Snapshot(
                        taskId,
                        TransferState.Transferring,
                        isFinished: false,
                        bytesTransferred: 512,
                        totalBytes: 4_096) with
                    {
                        HostId = Guid.NewGuid(),
                        HostName = "atlas-prod-01",
                        SourcePath = "/srv/workspace/release.tar.gz",
                        DestinationPath = "C:\\Downloads\\release.tar.gz",
                    },
                    TransferChangeKind.Added);
                Dispatcher.UIThread.RunJobs();
                await WaitUntilAsync(
                    () => workspace.Transfers.Tasks.Any(
                        task => task.Id == taskId && task.IsActive),
                    "The active transfer did not enter the shared list.");

                window.Close();
                await queue.WaitForIdleStarted.Task.WaitAsync(
                    TimeSpan.FromSeconds(5));

                Assert.IsTrue(
                    queue.CanceledIds.Contains(taskId),
                    "Closing the workspace did not cancel the active transfer.");
                Assert.AreEqual(
                    1,
                    queue.WaitForIdleCalls,
                    "Closing the workspace did not wait for the queue exactly once.");
                Assert.IsFalse(
                    closed.Task.IsCompleted,
                    "The workspace closed before the transfer queue became idle.");
                Assert.IsTrue(
                    window.IsVisible,
                    "The workspace window disappeared while transfers were stopping.");

                idleBarrier.TrySetResult();
                await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
            finally
            {
                idleBarrier.TrySetResult();
                window.Close();
                await workspace.DisposeAsync();
                Dispatcher.UIThread.RunJobs();
                Palette.Apply(dark: false);
                Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
            }
        });
    }

    [TestMethod]
    public async Task LanguageSwitch_AndTwoEntrypoints_KeepSingleSharedTransfer()
    {
        var host = await CreateHostAsync();
        var queue = new RecordingTransferQueue();
        var taskId = Guid.NewGuid();
        var snapshot = RecordingTransferQueue.Snapshot(
            taskId,
            TransferState.Transferring,
            isFinished: false,
            bytesTransferred: 1_400_000,
            totalBytes: 5_872_026,
            fileName: "release.tar.gz",
            sourceDirectory: "/srv/workspace") with
        {
            HostId = host.Id,
            HostName = host.Name,
            DestinationPath = Path.Combine(
                _downloadDirectory,
                "release.tar.gz"),
        };
        queue.Seed(snapshot, TransferChangeKind.Added);

        await UiTestRunner.RunAsync(async () =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
            Palette.Apply(dark: false);
            var sshFactory = new UiSshConnectionFactory();
            var browser = new SftpBrowserViewModel(
                _service,
                new LocalFileSystem(),
                new UiSftpConnectionFactory(),
                _localDirectory);
            var workspace = new WorkspaceViewModel(
                _service,
                sshFactory,
                sftpBrowser: browser,
                transferQueue: queue);
            var session = new SshSessionTabViewModel(
                host,
                sshFactory,
                transferQueue: queue,
                transferInteraction: workspace.TransferInteraction);
            workspace.AddSession(session);
            workspace.SelectedSession = session;
            var window = new WorkspaceWindow(workspace)
            {
                Width = PrototypeWidth,
                Height = PrototypeHeight,
            };

            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                await WaitUntilAsync(
                    () =>
                        workspace.Transfers.Tasks.Count == 1 &&
                        workspace.Transfers.Tasks[0].Id == taskId,
                    "The active transfer did not load into the shared list.");

                var item = workspace.Transfers.Tasks.Single();
                Assert.AreEqual(snapshot.BytesTransferred, item.ProgressValue);
                Assert.AreEqual(snapshot.TotalBytes, item.ProgressMaximum);
                var sessionEntry = FindNamed<Button>(
                    window,
                    "SessionTransfersButton");
                Click(sessionEntry);
                await WaitUntilAsync(
                    () => FindPopover(window).IsOpen,
                    "The session transfer entry did not open.");
                var popover = FindPopover(window);
                var sessionSurface = popover.Surface;
                Assert.IsNotNull(sessionSurface);
                await WaitUntilAsync(
                    () =>
                        HasText(sessionSurface, item.FileName) &&
                        HasText(sessionSurface, item.RouteText),
                    "The active transfer did not render from the session entry.");

                var sessionProgress = FindTransferProgress(
                    sessionSurface,
                    item);
                Assert.AreEqual(
                    item.ProgressMaximum,
                    sessionProgress.Maximum,
                    0.001);
                Assert.AreEqual(
                    item.ProgressValue,
                    sessionProgress.Value,
                    0.001);
                Assert.AreEqual(
                    item.ProgressAccessibleName,
                    AutomationProperties.GetName(sessionProgress));

                var chinese = CultureInfo.GetCultureInfo("zh-Hans");
                Strings.UseCulture(chinese);
                await WaitUntilAsync(
                    () =>
                    {
                        Dispatcher.UIThread.RunJobs();
                        var route = TransferText.RouteDownload(host.Name);
                        var list = sessionSurface
                            .GetVisualDescendants()
                            .OfType<Arc.ScrollArea>()
                            .Single(scroll =>
                                scroll.Name == "TransferScroll");
                        return list.Label == TransferText.List &&
                               item.RouteText == route &&
                               HasText(sessionSurface, route) &&
                               HasText(
                                   sessionSurface,
                                   item.StatusText) &&
                               AutomationProperties.GetName(
                                   sessionProgress) ==
                               item.ProgressAccessibleName;
                    },
                    "The open transfer popover did not refresh.");

                Assert.AreSame(
                    item,
                    workspace.Transfers.Tasks.Single());
                Assert.AreSame(
                    sessionProgress,
                    FindTransferProgress(sessionSurface, item));
                Assert.AreEqual(taskId, item.Id);
                Assert.AreEqual(
                    snapshot.BytesTransferred,
                    item.ProgressValue);
                Assert.AreEqual(
                    sessionProgress.Value,
                    item.ProgressValue,
                    0.001);
                Assert.AreEqual(1, queue.GetTasks().Count);
                Assert.AreEqual(0, queue.Requests.Count);

                popover.Close();
                await WaitUntilAsync(
                    () => !popover.IsOpen,
                    "The session transfer popover did not close.");
                await workspace.ShowSftpCommand.ExecuteAsync(null);
                await WaitUntilAsync(
                    () =>
                        workspace.IsSftpVisible &&
                        browser.Panes.Count > 0 &&
                        FindNamed<Button>(
                            window,
                            "SftpTransfersButton").IsEffectivelyVisible,
                    "The shared SFTP page did not become ready.");

                var sftpEntry = FindNamed<Button>(
                    window,
                    "SftpTransfersButton");
                Click(sftpEntry);
                await WaitUntilAsync(
                    () => popover.IsOpen,
                    "The SFTP transfer entry did not open.");
                var sftpSurface = popover.Surface;
                Assert.IsNotNull(sftpSurface);
                await WaitUntilAsync(
                    () => HasText(sftpSurface, item.FileName),
                    "The SFTP entry did not show the shared transfer.");

                var sftpProgress = FindTransferProgress(
                    sftpSurface,
                    item);
                Assert.AreSame(
                    item,
                    workspace.Transfers.Tasks.Single());
                Assert.AreEqual(1, queue.GetTasks().Count);
                Assert.AreEqual(taskId, queue.GetTasks()[0].Id);
                Assert.AreEqual(
                    snapshot.BytesTransferred,
                    item.ProgressValue);
                Assert.AreEqual(
                    item.ProgressValue,
                    sftpProgress.Value,
                    0.001);
                Assert.AreEqual(
                    item.ProgressMaximum,
                    sftpProgress.Maximum,
                    0.001);
                Assert.AreEqual(
                    item.ProgressAccessibleName,
                    AutomationProperties.GetName(sftpProgress));
                Assert.AreEqual(0, queue.Requests.Count);
            }
            finally
            {
                await workspace.DisposeAsync();
                window.Close();
                Dispatcher.UIThread.RunJobs();
                Palette.Apply(dark: false);
                Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
            }
        });
    }

    [TestMethod]
    public async Task SftpNavigation_UsesCapturedPaths_AndClosedPaneEnqueuesNothing()
    {
        var host = await CreateHostAsync();
        var queue = new RecordingTransferQueue();
        var interaction = new SshConnectionInteractionViewModel();
        var remoteDirectory = Path.Combine(_localDirectory, "other");
        Directory.CreateDirectory(remoteDirectory);

        await UiTestRunner.RunAsync(async () =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
            Palette.Apply(dark: false);
            var factory = new UiSftpConnectionFactory();
            factory.EnqueueSession(CreateRemoteSession());
            var browser = new SftpBrowserViewModel(
                _service,
                new LocalFileSystem(),
                factory,
                _localDirectory);
            browser.ConfigureTransfers(queue, interaction);
            var view = new SftpBrowserView
            {
                DataContext = browser,
            };
            var window = new Window
            {
                Width = 1200,
                Height = 700,
                Content = view,
            };

            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                await browser.InitializeAsync();
                Assert.IsTrue(await browser.OpenHostAsync(host));
                await WaitUntilAsync(
                    () => browser.Panes.Any(pane =>
                        pane.Host?.Id == host.Id &&
                        pane.IsReady &&
                        pane.VisibleFiles.Any(file => file.Name == "README.md")),
                    "The SFTP endpoint did not become ready.");
                Dispatcher.UIThread.RunJobs();

                var source = browser.Panes.Single(
                    pane => pane.Host?.Id == host.Id && pane.IsReady);
                var destination = browser.Panes.Single(pane => pane.IsLocal);
                var sourceView = FindPaneView(view, source);
                var readme = source.VisibleFiles.Single(
                    file => file.Name == "README.md");
                source.SelectedItems.Clear();
                source.SelectedItems.Add(readme);
                var menu = await OpenTransferMenuAsync(sourceView);
                var capturedDestination = destination.CurrentPath;
                var localEntry = EnabledMenuEntry(menu);

                localEntry.PerformClick();
                await WaitUntilAsync(
                    () => queue.Requests.Count == 1,
                    "The captured transfer was not enqueued.");

                AssertRequest(
                    queue.Requests[0],
                    host,
                    "/srv/workspace/README.md",
                    capturedDestination,
                    "README.md",
                    2_162,
                    ReadmeModified);
                Assert.IsNull(
                    browser.Notice,
                    "A valid captured transfer reported a navigation error.");

                menu = await OpenTransferMenuAsync(sourceView);
                localEntry = EnabledMenuEntry(menu);
                var destinationNavigationSourceActivation =
                    sourceView.CaptureViewActivation();
                var destinationBeforeNavigation = destination.CurrentPath;
                await destination.NavigateAsync(remoteDirectory);
                Assert.AreEqual(
                    "/srv/workspace",
                    source.CurrentPath,
                    "Navigating the target changed the source path.");
                Assert.AreNotEqual(
                    destinationBeforeNavigation,
                    destination.CurrentPath);
                Assert.IsTrue(
                    sourceView.IsViewActivationCurrent(
                        destinationNavigationSourceActivation),
                    "Navigating the target invalidated the source view.");
                localEntry.PerformClick();
                await WaitUntilAsync(
                    () => browser.Notice?.StartsWith(
                        SftpText.OperationExpired,
                        StringComparison.Ordinal) == true,
                    "The stale target action did not report an expired operation.");

                Assert.AreEqual(
                    1,
                    queue.Requests.Count,
                    "A transfer menu captured before target navigation enqueued a stale request.");
                browser.DismissNotice();

                menu = await OpenTransferMenuAsync(sourceView);
                localEntry = EnabledMenuEntry(menu);
                var sourceNavigationActivation =
                    sourceView.CaptureViewActivation();
                await source.NavigateAsync("/srv");
                Assert.IsFalse(
                    sourceView.IsViewActivationCurrent(
                        sourceNavigationActivation),
                    "Navigating the source left the old menu activation current.");
                Assert.AreNotEqual(
                    "/srv/workspace",
                    source.CurrentPath);
                localEntry.PerformClick();
                Dispatcher.UIThread.RunJobs();
                Assert.IsNull(
                    browser.Notice,
                    "A stale source action replaced the current notice.");
                Assert.AreEqual(
                    1,
                    queue.Requests.Count,
                    "A transfer menu captured before source navigation enqueued a stale request.");

                await source.NavigateAsync("/srv/workspace");
                await WaitUntilAsync(
                    () => source.VisibleFiles.Any(
                        file => file.Name == "README.md"),
                    "The source pane did not return to the captured directory.");
                source.SelectedItems.Clear();
                source.SelectedItems.Add(
                    source.VisibleFiles.Single(
                        file => file.Name == "README.md"));
                menu = await OpenTransferMenuAsync(sourceView);
                localEntry = EnabledMenuEntry(menu);
                var endpointActivation =
                    sourceView.CaptureViewActivation();

                var changedHost = await _service.UpdateAsync(host with
                {
                    Address = "192.0.2.181",
                });
                factory.EnqueueSession(CreateRemoteSession());
                await browser.OpenEndpointAsync(source, changedHost);
                await WaitUntilAsync(
                    () => source.IsReady &&
                          source.Host?.Address == changedHost.Address &&
                          source.VisibleFiles.Any(
                              file => file.Name == "README.md"),
                    "The edited endpoint did not reopen in the source pane.");
                Assert.IsFalse(
                    sourceView.IsViewActivationCurrent(endpointActivation),
                    "Replacing the endpoint left the old menu activation current.");

                localEntry.PerformClick();
                Dispatcher.UIThread.RunJobs();
                Assert.IsNull(
                    browser.Notice,
                    "A stale endpoint action replaced the current notice.");
                Assert.AreEqual(
                    1,
                    queue.Requests.Count,
                    "A transfer menu captured before endpoint replacement enqueued a stale request.");

                browser.DismissNotice();
                source.SelectedItems.Clear();
                source.SelectedItems.Add(
                    source.VisibleFiles.Single(
                        file => file.Name == "README.md"));
                menu = await OpenTransferMenuAsync(sourceView);
                localEntry = EnabledMenuEntry(menu);

                await browser.ClosePaneAsync(destination);
                await WaitUntilAsync(
                    () => !browser.Panes.Contains(destination),
                    "The destination local pane did not close.");
                Assert.IsFalse(
                    menu.IsOpen,
                    "Closing the target left the captured transfer menu open.");
                localEntry.PerformClick();
                Dispatcher.UIThread.RunJobs();

                Assert.AreEqual(1, queue.Requests.Count);
                Assert.AreEqual(
                    capturedDestination,
                    queue.Requests[0].DestinationDirectory);
                source.SelectedItems.Clear();
                Dispatcher.UIThread.RunJobs();
            }
            finally
            {
                await browser.DisposeAsync();
                window.Close();
                Dispatcher.UIThread.RunJobs();
                interaction.Dispose();
                Palette.Apply(dark: false);
                Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
            }
        });
    }

    [TestMethod]
    public async Task SftpFilter_KeepsOnlyVisibleSelectionTransferable()
    {
        var host = await CreateHostAsync();
        var queue = new RecordingTransferQueue();
        var interaction = new SshConnectionInteractionViewModel();

        await UiTestRunner.RunAsync(async () =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
            Palette.Apply(dark: false);
            var factory = new UiSftpConnectionFactory();
            factory.EnqueueSession(CreateRemoteSession());
            var browser = new SftpBrowserViewModel(
                _service,
                new LocalFileSystem(),
                factory,
                _localDirectory);
            browser.ConfigureTransfers(queue, interaction);
            var view = new SftpBrowserView
            {
                DataContext = browser,
            };
            var window = new Window
            {
                Width = 1200,
                Height = 700,
                Content = view,
            };

            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                await browser.InitializeAsync();
                Assert.IsTrue(await browser.OpenHostAsync(host));
                await WaitUntilAsync(
                    () => browser.Panes.Any(pane =>
                        pane.Host?.Id == host.Id &&
                        pane.IsReady &&
                        pane.VisibleFiles.Any(file => file.Name == "README.md")),
                    "The SFTP endpoint did not become ready.");
                Dispatcher.UIThread.RunJobs();

                var source = browser.Panes.Single(
                    pane => pane.Host?.Id == host.Id && pane.IsReady);
                var sourceView = FindPaneView(view, source);
                var table = sourceView.GetVisualDescendants()
                    .OfType<Arc.Table>()
                    .Single(candidate =>
                        ReferenceEquals(candidate.ItemsSource, source.VisibleFiles));
                await WaitUntilAsync(
                    () => HasText(table, "config") &&
                          HasText(table, "README.md") &&
                          HasText(table, "release.tar.gz"),
                    "The SFTP table did not realize all fixture rows.");

                var readme = source.VisibleFiles.Single(
                    file => file.Name == "README.md");
                var release = source.VisibleFiles.Single(
                    file => file.Name == "release.tar.gz");
                source.SelectedItems.Clear();
                source.SelectedItems.Add(readme);
                source.SelectedItems.Add(release);
                Dispatcher.UIThread.RunJobs();

                var filter = FindNamed<Arc.SearchField>(sourceView, "Filter");
                filter.Text = "README";
                await WaitUntilAsync(
                    () => source.VisibleFiles.Count == 1 &&
                          source.VisibleFiles[0].Name == "README.md",
                    "The SFTP filter did not reduce the table to README.");
                Dispatcher.UIThread.RunJobs();

                CollectionAssert.AreEqual(
                    new[] { readme },
                    source.SelectedItems.ToArray());
                var menu = await OpenTransferMenuAsync(sourceView);
                EnabledMenuEntry(menu).PerformClick();
                await WaitUntilAsync(
                    () => queue.Requests.Count == 1,
                    "The visible filtered selection did not enqueue.");

                AssertRequest(
                    queue.Requests[0],
                    host,
                    "/srv/workspace/README.md",
                    _localDirectory,
                    "README.md",
                    2_162,
                    ReadmeModified);
                Assert.AreEqual(1, queue.GetTasks().Count);
            }
            finally
            {
                await browser.DisposeAsync();
                window.Close();
                Dispatcher.UIThread.RunJobs();
                interaction.Dispose();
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
            Address = "192.0.2.180",
            Port = 22,
            Username = "ops",
            Protocol = ConnectionProtocol.Ssh,
            Tags = [],
            Notes = string.Empty,
            SshOptions = new SshOptions
            {
                OpenSftpOnConnected = true,
                SftpStartupPath = "/srv/workspace",
            },
        });
    }

    private static UiSftpDirectorySession CreateRemoteSession()
    {
        var remote = new UiSftpDirectorySession
        {
            WorkingDirectory = "/srv/workspace",
        };
        remote.SetEntries(
            "/srv/workspace",
            Entry(
                "/srv/workspace/release.tar.gz",
                "release.tar.gz",
                5_872_026,
                ReleaseModified),
            Entry(
                "/srv/workspace/README.md",
                "README.md",
                2_162,
                ReadmeModified),
            DirectoryEntry("/srv/workspace/config", "config"));
        remote.SetEntries(
            "/",
            DirectoryEntry("/srv", "srv"));
        remote.SetEntries(
            "/srv",
            DirectoryEntry("/srv/workspace", "workspace"));
        return remote;
    }

    private static FileEntry Entry(
        string path,
        string name,
        long size,
        DateTimeOffset modified)
    {
        return new FileEntry(
            path,
            name,
            FileEntryKind.File,
            size,
            modified,
            "-rw-r--r--",
            1000);
    }

    private static FileEntry DirectoryEntry(string path, string name)
    {
        return new FileEntry(
            path,
            name,
            FileEntryKind.Directory,
            0,
            new DateTimeOffset(2026, 12, 5, 10, 40, 0, TimeSpan.Zero),
            "drwxr-xr-x",
            1000);
    }

    private static void AssertRequest(
        TransferDownloadRequest request,
        HostProfile host,
        string sourcePath,
        string destinationDirectory,
        string fileName,
        long sourceSize,
        DateTimeOffset modified)
    {
        Assert.AreEqual(host.Id, request.Host.Id);
        Assert.AreEqual(sourcePath, request.SourcePath);
        Assert.AreEqual(destinationDirectory, request.DestinationDirectory);
        Assert.AreEqual(fileName, request.DestinationFileName);
        Assert.AreEqual(sourceSize, request.SourceSize);
        Assert.AreEqual(
            modified.ToUniversalTime(),
            request.SourceLastWriteTimeUtc?.ToUniversalTime());
    }

    private static void AssertSurfaceWidths(Control surface)
    {
        Assert.AreEqual(332d, surface.MaxWidth);
        Assert.AreEqual(320d, surface.MinWidth);
        Assert.IsTrue(
            surface.Bounds.Width >= 320 - 0.5 &&
            surface.Bounds.Width <= 332 + 0.5,
            $"Unexpected transfer popover width {surface.Bounds.Width}.");
    }

    private static SftpPaneView FindPaneView(
        SftpBrowserView browserView,
        SftpPaneViewModel pane)
    {
        return browserView.GetVisualDescendants()
            .OfType<SftpPaneView>()
            .Single(view =>
                view.GetVisualDescendants()
                    .OfType<Arc.Table>()
                    .Any(table =>
                        ReferenceEquals(table.ItemsSource, pane.VisibleFiles)));
    }

    private static async Task<Arc.DropdownMenu> OpenTransferMenuAsync(
        SftpPaneView paneView)
    {
        var transferButton = FindNamed<Button>(
            paneView,
            "TransferButton");
        Assert.IsTrue(
            transferButton.IsEnabled,
            "The transfer button was disabled.");
        var menu = paneView.GetVisualDescendants()
            .OfType<Arc.DropdownMenu>()
            .Single(candidate =>
                ReferenceEquals(candidate.Trigger, transferButton));
        menu.Open(true);
        await WaitUntilAsync(
            () => menu.IsOpen &&
                  menu.Items.OfType<Arc.MenuEntry>().Any(
                      entry => entry.IsEnabled),
            "The transfer menu did not list a destination.");
        return menu;
    }

    private static Arc.MenuEntry EnabledMenuEntry(
        Arc.DropdownMenu menu)
    {
        return menu.Items
            .OfType<Arc.MenuEntry>()
            .Single(entry => entry.IsEnabled);
    }

    private static Arc.Progress FindTransferProgress(
        Control surface,
        TransferItemViewModel item)
    {
        return surface.GetVisualDescendants()
            .OfType<Arc.Progress>()
            .Single(progress =>
                ReferenceEquals(progress.DataContext, item));
    }

    private static Arc.Popover FindPopover(Window window)
    {
        return FindNamed<Arc.Popover>(window, "TransfersPopover");
    }

    private static void Click(Button button)
    {
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
    }

    private static bool HasText(Visual root, string text)
    {
        return root.GetVisualDescendants()
            .OfType<TextBlock>()
            .Any(block =>
                block.IsEffectivelyVisible &&
                block.Text == text);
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

    private static void AssertRectInside(
        Rect inner,
        Rect outer,
        string label)
    {
        const double tolerance = 0.5;
        Assert.IsTrue(
            inner.Left >= outer.Left - tolerance &&
            inner.Top >= outer.Top - tolerance &&
            inner.Right <= outer.Right + tolerance &&
            inner.Bottom <= outer.Bottom + tolerance,
            $"{label} bounds {inner} exceed {outer}.");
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

            Dispatcher.UIThread.RunJobs();
            await Task.Delay(25);
        }

        Dispatcher.UIThread.RunJobs();
    }

    private static string FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory);
             directory is not null;
             directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(
                    directory.FullName,
                    "NestDeck.slnx")))
            {
                return directory.FullName;
            }
        }

        throw new DirectoryNotFoundException(
            "Could not locate the repository root.");
    }
}
