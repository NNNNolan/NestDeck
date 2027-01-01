using System.Diagnostics;
using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.Core.Connections;
using NestDeck.Core.Hosts;
using NestDeck.Services.Sessions;
using NestDeck.Ssh;
using NestDeck.Models.Sessions;
using NestDeck.Resources;
using NestDeck.Styles;
using NestDeck.ViewModels.Sessions;
using NestDeck.Views.Sessions;
using Arc = TKCode.Arc;
using TKCode.Terminal.Avalonia;

namespace NestDeck.UI.Tests;

[TestClass]
public sealed class DockerReadUiTests
{
    private static readonly TimeSpan WaitTimeout =
        TimeSpan.FromSeconds(5);

    [TestMethod]
    public async Task ContainerTerminal_RequiresRunningSelectionAndClosesWithOwner()
    {
        await RunUiAsync(async () =>
        {
            UseCulture("en");
            var connection = new DockerTerminalConnection();
            var factory = new UiSshConnectionFactory();
            factory.Enqueue((_, _, _, _) => ValueTask.FromResult<ISshSessionConnection>(connection));
            var interaction = new SshConnectionInteractionViewModel();
            var host = new HostProfile
            {
                Id = Guid.NewGuid(),
                Name = "Docker test",
                Address = "192.0.2.70",
                Port = 22,
                Username = "operator",
                Protocol = ConnectionProtocol.Ssh,
            };
            await using var runtime = new SshSessionRuntime(host, factory, interaction);
            var hostPane = (await runtime.StartAsync(new PtySize(), default)).Single();
            using var viewModel = new SshDockerListViewModel(runtime, host);
            viewModel.SyncSession(SshSessionState.Connected, runtime.Generation);
            viewModel.SyncSession(SshSessionState.Connected, runtime.Generation);
            Assert.AreEqual(1, connection.ProbeCount);
            Assert.AreEqual(SshContainerEngine.Podman, viewModel.ContainerEngine);
            var list = new DockerWindow(viewModel);
            try
            {
                list.Show();
                await list.LoadAsync();
                Assert.AreEqual("Podman / " + host.Name, list.Title);
                Assert.AreEqual(3.25, viewModel.SelectedContainer!.Usage!.CpuPercent);
                Assert.AreEqual("128 MiB", viewModel.MemoryText);
                viewModel.PageIndex = 2;
                Assert.AreEqual("data", viewModel.Resources.Single().Name);
                viewModel.PageIndex = 0;
                Assert.AreEqual(0, viewModel.Resources.Count);
                var enter = FindNamed<Arc.Button>(list, "DockerEnterButton");
                viewModel.SelectedKeys = [DockerTerminalConnection.StoppedId];
                Dispatcher.UIThread.RunJobs();
                Assert.IsFalse(enter.IsEnabled);

                viewModel.SelectedKeys = [DockerTerminalConnection.RunningId];
                await ClickButtonAsync(list, enter);
                var shell = list.ChildWindows.OfType<DockerShellWindow>().Single();
                var terminal = shell.GetVisualDescendants()
                    .OfType<TerminalView>()
                    .Single();
                await WaitUntilAsync(
                    () => connection.ContainerOpened && terminal.IsFocused && terminal.Snapshot is not null,
                    "The independent container PTY did not open.");
                Assert.AreEqual(700, shell.Width);
                Assert.AreEqual(395, shell.Height);
                shell.KeyTextInput("echo");
                await WaitUntilAsync(
                    () => connection.ContainerChannel.Writes.Count > 0,
                    "Container input did not reach the container channel.");
                Assert.AreEqual(0, connection.HostChannel.Writes.Count);

                list.Close();
                await WaitUntilAsync(() => connection.ContainerChannel.IsDisposed,
                    "Closing the Docker list did not release the container channel.");
                Assert.IsFalse(connection.HostChannel.IsDisposed);
                await hostPane.WriteAsync(new byte[] { 65 }, default);
                Assert.AreEqual(1, connection.HostChannel.Writes.Count);
                viewModel.SyncSession(SshSessionState.Disconnected, runtime.Generation);
                Assert.IsNull(viewModel.ContainerEngine);
                Assert.IsFalse(viewModel.IsAvailable);
                Assert.AreEqual(0, viewModel.Containers.Count);
            }
            finally
            {
                list.Close();
            }
        });
    }

    private sealed class DockerTerminalConnection : ISshFixedCommandSession, ISshDockerTerminalSession
    {
        public const string RunningId = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        public const string StoppedId = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

        public DockerTerminalConnection(string? containerOutput = "test-container$ ")
        {
            ContainerChannel = new FakeSshTerminalChannel(containerOutput);
        }

        public FakeSshTerminalChannel HostChannel { get; } = new();
        public FakeSshTerminalChannel ContainerChannel { get; }
        public bool ContainerOpened { get; private set; }
        public int ProbeCount { get; private set; }
        public bool IsConnected => true;
        public bool CanRunFixedCommands => true;
        public bool CanOpenDockerTerminal => true;

        public ValueTask<ISshTerminalChannel> OpenTerminalAsync(PtySize size, CancellationToken cancellationToken) =>
            ValueTask.FromResult<ISshTerminalChannel>(HostChannel);

        public ValueTask<ISshTerminalChannel> OpenDockerTerminalAsync(
            string containerId, PtySize size, CancellationToken cancellationToken)
        {
            Assert.AreEqual(RunningId, containerId);
            ContainerOpened = true;
            return ValueTask.FromResult<ISshTerminalChannel>(ContainerChannel);
        }

        public ValueTask<SshCommandResult> RunFixedAsync(SshFixedAction action, CancellationToken cancellationToken)
        {
            if (action == SshFixedAction.DetectContainerEngine)
            {
                ProbeCount++;
                return ValueTask.FromResult(new SshCommandResult(0, string.Empty, string.Empty, null, false)
                {
                    ContainerEngine = SshContainerEngine.Podman,
                });
            }

            if (action == SshFixedAction.ListDockerVolumes)
            {
                return ValueTask.FromResult(new SshCommandResult(0, "data|local|local", string.Empty, null, false));
            }
            if (action == SshFixedAction.ContainerUsage)
            {
                return ValueTask.FromResult(new SshCommandResult(0, RunningId + "|3.25%|128MiB / 1GiB", string.Empty, null, false));
            }
            Assert.AreEqual(SshFixedAction.ListContainers, action);
            const string lines =
                "{\"Id\":\"" + RunningId + "\",\"Name\":\"web\",\"State\":\"running\",\"Image\":\"nginx\",\"Ports\":\"\"}\n" +
                "{\"Id\":\"" + StoppedId + "\",\"Name\":\"batch\",\"State\":\"exited\",\"Image\":\"alpine\",\"Ports\":\"\"}\n";
            return ValueTask.FromResult(new SshCommandResult(0, lines, string.Empty, null, false));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [TestMethod]
    public async Task DetailsAndLogs_KeepCapturedRowReuseWindowsAndCancelOnReconnect()
    {
        await RunUiAsync(async () =>
        {
            UseCulture("en");
            var sessionId = Guid.NewGuid();
            var edge = Container(
                'a',
                "edge-proxy",
                "running",
                "nginx:1.27-alpine",
                "0.0.0.0:8080->80/tcp");
            var worker = Container(
                'b',
                "worker",
                "exited",
                "alpine:3.22",
                string.Empty);
            var detailsRequests = new List<(long Generation, string Id)>();
            var logsRequests = new List<(long Generation, string Id)>();
            var viewModel = CreateListViewModel(
                sessionId,
                7,
                [edge, worker],
                (generation, containerId, _) =>
                {
                    detailsRequests.Add((generation, containerId));
                    return Task.FromResult(DetailsResult(
                        sessionId,
                        generation,
                        containerId));
                },
                (generation, containerId, _) =>
                {
                    logsRequests.Add((generation, containerId));
                    return Task.FromResult(LogsResult(
                        sessionId,
                        generation,
                        containerId,
                        containerId == worker.Id
                            ? "worker line 1\nworker line 2"
                            : "edge line 1\nedge line 2"));
                });
            DockerWindow? listWindow = null;
            try
            {
                viewModel.SyncSession(SshSessionState.Connected, 7);
                listWindow = new DockerWindow(viewModel);
                listWindow.Show();
                await listWindow.LoadAsync();

                viewModel.SelectedKeys = [];
                Dispatcher.UIThread.RunJobs();
                Assert.IsFalse(viewModel.CanOpenDockerDetails);
                Assert.IsFalse(viewModel.CanOpenDockerLogs);

                viewModel.SelectedKeys = [edge.Id];
                Dispatcher.UIThread.RunJobs();
                Assert.IsTrue(viewModel.CanOpenDockerDetails);
                Assert.IsTrue(viewModel.CanOpenDockerLogs);

                var detailsButton = FindNamed<Arc.Button>(
                    listWindow,
                    "DockerDetailsButton");
                await ClickButtonAsync(listWindow, detailsButton);
                await WaitUntilAsync(
                    () => DetailsWindows(listWindow).Any(
                        window => window.ViewModel.IsAvailable),
                    "The edge details window did not load.");
                var edgeDetails = DetailsWindows(listWindow)
                    .Single(window =>
                        window.ViewModel.ContainerId == edge.Id);
                Assert.AreEqual(sessionId, edgeDetails.ViewModel.SessionId);
                Assert.AreEqual(7, edgeDetails.ViewModel.Generation);
                Assert.AreEqual("edge-proxy", edgeDetails.ViewModel.ContainerName);
                Assert.AreEqual("Running", edgeDetails.ViewModel.StateText);
                Assert.AreEqual(
                    "nginx:1.27-alpine",
                    edgeDetails.ViewModel.ImageText);
                Assert.AreEqual(
                    "0.0.0.0:8080 → 80/tcp",
                    edgeDetails.ViewModel.PortsText);
                Assert.AreEqual("root", edgeDetails.ViewModel.UserText);
                Assert.AreEqual("0", edgeDetails.ViewModel.RestartCountText);
                Assert.AreEqual(
                    "/etc/nginx",
                    edgeDetails.ViewModel.WorkingDirectoryText);
                Assert.AreEqual(
                    "proxy-conf → /etc/nginx/conf.d",
                    edgeDetails.ViewModel.MountsText);
                CollectionAssert.AreEqual(
                    new[] { (7L, edge.Id) },
                    detailsRequests.ToArray());

                await ClickButtonAsync(listWindow, detailsButton);
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(1, DetailsWindows(listWindow).Count);
                Assert.AreSame(
                    edgeDetails,
                    DetailsWindows(listWindow).Single());

                viewModel.SelectedKeys = [worker.Id];
                Dispatcher.UIThread.RunJobs();
                await ClickButtonAsync(listWindow, detailsButton);
                await WaitUntilAsync(
                    () => DetailsWindows(listWindow).Count == 2,
                    "The worker details window did not open.");
                Assert.AreEqual(
                    edge.Id,
                    edgeDetails.ViewModel.ContainerId);
                Assert.AreEqual(
                    "edge-proxy",
                    edgeDetails.ViewModel.ContainerName);

                var logsButton = FindNamed<Arc.Button>(
                    listWindow,
                    "DockerLogsButton");
                await ClickButtonAsync(listWindow, logsButton);
                await WaitUntilAsync(
                    () => LogsWindows(listWindow).Any(
                        window => window.ViewModel.IsAvailable),
                    "The worker logs window did not load.");
                var workerLogs = LogsWindows(listWindow).Single();
                Assert.AreEqual(worker.Id, workerLogs.ViewModel.ContainerId);
                Assert.AreEqual(
                    "worker line 1\nworker line 2",
                    workerLogs.ViewModel.LogText);
                Assert.IsTrue(workerLogs.ViewModel.CanCopy);
                CollectionAssert.AreEqual(
                    new[] { (7L, worker.Id) },
                    logsRequests.ToArray());

                viewModel.SelectedKeys = [edge.Id];
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(
                    worker.Id,
                    workerLogs.ViewModel.ContainerId);

                viewModel.SyncSession(SshSessionState.Connected, 8);
                Dispatcher.UIThread.RunJobs();
                await WaitUntilAsync(
                    () => listWindow.ChildWindows.Count == 0,
                    "Reconnect did not close Docker read windows.");
                await WaitUntilAsync(
                    () => viewModel.IsAvailable,
                    "The list did not reload for the new generation.");

                viewModel.SelectedKeys = [edge.Id];
                Dispatcher.UIThread.RunJobs();
                await ClickButtonAsync(listWindow, detailsButton);
                await WaitUntilAsync(
                    () => listWindow.ChildWindows.Count == 1,
                    "The reopened details window did not appear.");
                listWindow.Close();
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(0, listWindow.ChildWindows.Count);
                listWindow = null;
            }
            finally
            {
                listWindow?.Close();
                viewModel.Dispose();
                Dispatcher.UIThread.RunJobs();
                UseCulture("en");
            }
        });
    }

    [TestMethod]
    public async Task LanguageSwitch_RefreshesExistingDockerWindowsAndAccessibility()
    {
        await RunUiAsync(async () =>
        {
            UseCulture("en");
            var sessionId = Guid.NewGuid();
            var edge = Container(
                'a',
                "edge-proxy",
                "running",
                "nginx:1.27-alpine",
                "0.0.0.0:8080->80/tcp");
            var worker = Container(
                'b',
                "worker",
                "exited",
                "alpine:3.22",
                string.Empty);
            var detailsRequests = 0;
            var logsRequests = 0;
            var viewModel = CreateListViewModel(
                sessionId,
                9,
                [edge, worker],
                (generation, containerId, _) =>
                {
                    Interlocked.Increment(ref detailsRequests);
                    return Task.FromResult(DetailsResult(
                        sessionId,
                        generation,
                        containerId));
                },
                (generation, containerId, _) =>
                {
                    Interlocked.Increment(ref logsRequests);
                    return Task.FromResult(LogsResult(
                        sessionId,
                        generation,
                        containerId,
                        "edge started\nedge ready"));
                });
            DockerWindow? listWindow = null;
            try
            {
                viewModel.SyncSession(SshSessionState.Connected, 9);
                listWindow = new DockerWindow(viewModel);
                listWindow.Show();
                await listWindow.LoadAsync();
                viewModel.SelectedKeys = [edge.Id];
                Dispatcher.UIThread.RunJobs();

                var table = FindNamed<Arc.TreeTable>(
                    listWindow,
                    "DockerTable");
                var rowsBefore = viewModel.Containers.ToArray();
                Assert.AreEqual(2, rowsBefore.Length);
                Assert.AreEqual("Running", rowsBefore[0].StateText);
                Assert.AreEqual("Stopped", rowsBefore[1].StateText);
                Assert.AreEqual(
                    "0.0.0.0:8080 → 80/tcp",
                    rowsBefore[0].PortsText);
                Assert.AreEqual(
                    "Not mapped",
                    rowsBefore[1].PortsText);
                AssertStateBadge(table, "Running");

                await ClickButtonAsync(
                    listWindow,
                    FindNamed<Arc.Button>(
                        listWindow,
                        "DockerDetailsButton"));
                await WaitUntilAsync(
                    () => DetailsWindows(listWindow).Any(
                        window => window.ViewModel.IsAvailable),
                    "The Docker details window did not load.");
                var details = DetailsWindows(listWindow).Single();

                await ClickButtonAsync(
                    listWindow,
                    FindNamed<Arc.Button>(
                        listWindow,
                        "DockerLogsButton"));
                await WaitUntilAsync(
                    () => LogsWindows(listWindow).Any(
                        window => window.ViewModel.IsAvailable),
                    "The Docker logs window did not load.");
                var logs = LogsWindows(listWindow).Single();

                var detailsWindowCount = listWindow.ChildWindows.Count;
                Assert.AreEqual(1, detailsRequests);
                Assert.AreEqual(1, logsRequests);
                Assert.AreEqual(
                    Strings.Get("DockerDetails"),
                    AutomationProperties.GetName(FindNamed<Arc.Button>(
                        listWindow,
                        "DockerDetailsButton")));
                Assert.AreEqual(
                    Strings.Get("DockerStateColumn"),
                    table.Columns[1].Header);
                Assert.AreEqual(
                    Strings.Get("DockerDetailsRuntime"),
                    FindNamed<Arc.Card>(
                        details,
                        "DockerRuntimeCard").Title);
                Assert.AreEqual(
                    Strings.Get("DockerCopyLogs"),
                    FindNamed<Arc.CopyButton>(
                        logs,
                        "DockerCopyLogsButton").Label);

                Strings.UseCulture(CultureInfo.GetCultureInfo("zh-Hans"));
                await WaitUntilAsync(
                    () => table.Columns[1].Header ==
                          Strings.Get("DockerStateColumn") &&
                          rowsBefore[0].StateText ==
                          Strings.Get("DockerRunning") &&
                          DetailsWindows(listWindow).Single()
                              .Title ==
                          Strings.Format(
                              "DockerDetailsWindowTitle",
                              "edge-proxy") &&
                          LogsWindows(listWindow).Single()
                              .Title ==
                          Strings.Format(
                              "DockerLogsWindowTitle",
                              "edge-proxy"),
                    "The original Docker windows did not refresh.");
                Dispatcher.UIThread.RunJobs();

                Assert.AreEqual(2, viewModel.Containers.Count);
                Assert.AreSame(rowsBefore[0], viewModel.Containers[0]);
                Assert.AreSame(rowsBefore[1], viewModel.Containers[1]);
                Assert.AreEqual(edge.Id, viewModel.Containers[0].Id);
                Assert.AreEqual(
                    Strings.Get("DockerRunning"),
                    viewModel.Containers[0].StateText);
                Assert.AreEqual(
                    Strings.Get("DockerStopped"),
                    viewModel.Containers[1].StateText);
                AssertStateBadge(table, Strings.Get("DockerRunning"));
                Assert.AreEqual(
                    Strings.Get("DockerNameColumn"),
                    table.Columns[0].Header);
                Assert.AreEqual(
                    Strings.Get("DockerImageColumn"),
                    table.Columns[2].Header);
                Assert.AreEqual(
                    Strings.Get("DockerPortsColumn"),
                    table.Columns[3].Header);
                Assert.AreEqual(
                    Strings.Get("DockerDetails"),
                    AutomationProperties.GetName(FindNamed<Arc.Button>(
                        listWindow,
                        "DockerDetailsButton")));
                Assert.AreEqual(
                    Strings.Get("DockerLogs"),
                    AutomationProperties.GetName(FindNamed<Arc.Button>(
                        listWindow,
                        "DockerLogsButton")));
                Assert.AreEqual(
                    Strings.Get("DockerRunning"),
                    FindNamed<Arc.Badge>(
                        details,
                        "DockerDetailsState").Content);
                Assert.AreEqual(
                    Strings.Get("DockerDetailsRuntime"),
                    FindNamed<Arc.Card>(
                        details,
                        "DockerRuntimeCard").Title);
                Assert.AreEqual(
                    Strings.Get("DockerCopyLogs"),
                    FindNamed<Arc.CopyButton>(
                        logs,
                        "DockerCopyLogsButton").Label);
                Assert.IsTrue(HasText(
                    logs,
                    Strings.Format(
                        "DockerLogCardTitle",
                        "edge-proxy")));
                Assert.AreEqual(detailsWindowCount, listWindow.ChildWindows.Count);
                Assert.AreEqual(1, detailsRequests);
                Assert.AreEqual(1, logsRequests);

                Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
                await WaitUntilAsync(
                    () => rowsBefore[0].StateText == "Running" &&
                          DetailsWindows(listWindow).Single()
                              .Title ==
                          Strings.Format(
                              "DockerDetailsWindowTitle",
                              "edge-proxy"),
                    "The Docker windows did not return to English.");
                Dispatcher.UIThread.RunJobs();
                Assert.AreSame(rowsBefore[0], viewModel.Containers[0]);
                AssertStateBadge(table, "Running");
                Assert.AreEqual(1, detailsRequests);
                Assert.AreEqual(1, logsRequests);
            }
            finally
            {
                listWindow?.Close();
                viewModel.Dispose();
                Dispatcher.UIThread.RunJobs();
                UseCulture("en");
            }
        });
    }

    [DataTestMethod]
    [DataRow("details", false, "light")]
    [DataRow("details", true, "dark")]
    [DataRow("logs", false, "light")]
    [DataRow("logs", true, "dark")]
    public async Task ReadWindows_RenderPrototypeScreenshots(
        string kind,
        bool dark,
        string theme)
    {
        var screenshotDirectory = Path.Combine(
            FindRepositoryRoot(),
            "artifacts",
            "verify",
            "r06-docker-read");
        Directory.CreateDirectory(screenshotDirectory);

        await RunUiAsync(async () =>
        {
            UseCulture("zh-Hans");
            Palette.Apply(dark);
            var sessionId = Guid.NewGuid();
            var container = Container(
                'c',
                "edge-proxy",
                "running",
                "nginx:1.27-alpine",
                "0.0.0.0:8080->80/tcp");
            var logText =
                "10:20:01  container created\n" +
                "10:20:02  container started\n" +
                "10:20:04  nginx/1.27.4 started\n" +
                "10:20:05  listening on 0.0.0.0:80";
            var viewModel = CreateListViewModel(
                sessionId,
                3,
                [container],
                (generation, containerId, _) => Task.FromResult(
                    DetailsResult(
                        sessionId,
                        generation,
                        containerId)),
                (generation, containerId, _) => Task.FromResult(
                    LogsResult(
                        sessionId,
                        generation,
                        containerId,
                        logText)));
            DockerWindow? listWindow = null;
            try
            {
                viewModel.SyncSession(SshSessionState.Connected, 3);
                listWindow = new DockerWindow(viewModel);
                listWindow.Show();
                await listWindow.LoadAsync();
                viewModel.SelectedKeys = [container.Id];
                Dispatcher.UIThread.RunJobs();

                var inspector = FindNamed<Border>(listWindow, "Inspector");
                var inspectorValues = inspector.GetVisualDescendants().OfType<SelectableTextBlock>();
                await AssertSelectionCopiesAsync(listWindow, inspectorValues.Single(text => text.Text == container.Id));

                var button = FindNamed<Arc.Button>(
                    listWindow,
                    kind == "details"
                        ? "DockerDetailsButton"
                        : "DockerLogsButton");
                await ClickButtonAsync(listWindow, button);
                await WaitUntilAsync(
                    () => listWindow.ChildWindows.Count == 1 &&
                        (kind == "details"
                            ? DetailsWindows(listWindow).Single()
                                .ViewModel.IsAvailable
                            : LogsWindows(listWindow).Single()
                                .ViewModel.IsAvailable),
                    $"The {kind} window did not load.");

                var child = listWindow.ChildWindows.Single();
                Assert.AreSame(listWindow, child.Owner);
                Assert.AreEqual(
                    WindowStartupLocation.CenterOwner,
                    child.WindowStartupLocation);
                Assert.AreEqual(
                    kind == "details" ? 660d : 650d,
                    child.Width,
                    0.01);
                Assert.AreEqual(
                    kind == "details" ? 310d : 290d,
                    child.Height,
                    0.01);
                Assert.AreEqual(440d, child.MinWidth, 0.01);
                Assert.AreEqual(245d, child.MinHeight, 0.01);

                if (kind == "details")
                {
                    var details = (DockerDetailsWindow)child;
                    Assert.AreEqual(
                        Strings.Format(
                            "DockerDetailsWindowTitle",
                            "edge-proxy"),
                        details.Title);
                    Assert.AreEqual(
                        2,
                        details.GetVisualDescendants()
                            .OfType<Arc.Card>()
                            .Count());
                    Assert.IsTrue(HasText(details, "运行配置"));
                    Assert.IsTrue(HasText(details, "网络与存储"));
                    await AssertSelectionCopiesAsync(details, details.GetVisualDescendants()
                        .OfType<SelectableTextBlock>().Single(text => text.Text == container.Image));
                    Assert.IsTrue(HasText(details, "edge-proxy"));
                    Assert.IsTrue(HasText(details, "运行中"));
                    Assert.AreEqual(
                        container.Id[..12],
                        FindNamed<TextBlock>(
                            details,
                            "DockerContainerIdText").Text);
                    Assert.AreEqual(
                        container.Id,
                        ToolTip.GetTip(
                            FindNamed<TextBlock>(
                                details,
                                "DockerContainerIdText")));
                }
                else
                {
                    var logs = (DockerLogsWindow)child;
                    Assert.AreEqual(
                        Strings.Format(
                            "DockerLogsWindowTitle",
                            "edge-proxy"),
                        logs.Title);
                    Assert.AreEqual(
                        1,
                        logs.GetVisualDescendants()
                            .OfType<Arc.Card>()
                            .Count());
                    var copy = FindNamed<Arc.CopyButton>(
                        logs,
                        "DockerCopyLogsButton");
                    Assert.IsTrue(copy.IsEnabled);
                    Assert.AreEqual(logText, copy.Value);
                    Assert.AreEqual(
                        logText,
                        FindNamed<SelectableTextBlock>(
                            logs,
                            "DockerLogText").Text);
                }

                CaptureScreenshot(
                    child,
                    screenshotDirectory,
                    $"docker-{kind}-{theme}.png",
                    kind == "details" ? 660 : 650,
                    kind == "details" ? 310 : 290);
            }
            finally
            {
                listWindow?.Close();
                viewModel.Dispose();
                Dispatcher.UIThread.RunJobs();
                Palette.Apply(dark: false);
                UseCulture("en");
            }
        });
    }

    [TestMethod]
    public async Task Logs_OnlyExposeSuccessfulBodyAndReportTruncation()
    {
        await RunUiAsync(async () =>
        {
            UseCulture("en");
            var sessionId = Guid.NewGuid();
            var container = Container(
                'd',
                "edge-proxy",
                "running",
                "nginx",
                "80/tcp");

            var success = new SshDockerLogsViewModel(
                sessionId,
                1,
                "atlas-prod-01",
                DockerContainerRow.From(container),
                (_, _, _) => Task.FromResult(
                    new SshDockerLogsResult(
                        sessionId,
                        1,
                        container.Id,
                        SshDockerReadStatus.Available,
                        "line one\nline two",
                        Truncated: true)));
            var empty = new SshDockerLogsViewModel(
                sessionId,
                1,
                "atlas-prod-01",
                DockerContainerRow.From(container),
                (_, _, _) => Task.FromResult(
                    new SshDockerLogsResult(
                        sessionId,
                        1,
                        container.Id,
                        SshDockerReadStatus.Available,
                        string.Empty,
                        Truncated: false)));
            var missing = new SshDockerLogsViewModel(
                sessionId,
                1,
                "atlas-prod-01",
                DockerContainerRow.From(container),
                (_, _, _) => Task.FromResult(
                    new SshDockerLogsResult(
                        sessionId,
                        1,
                        container.Id,
                        SshDockerReadStatus.ContainerMissing,
                        "must not be exposed",
                        Truncated: false)));
            var failed = new SshDockerLogsViewModel(
                sessionId,
                1,
                "atlas-prod-01",
                DockerContainerRow.From(container),
                (_, _, _) =>
                    Task.FromException<SshDockerLogsResult>(
                        new InvalidOperationException(
                            "permission denied in remote stderr")));
            try
            {
                await success.OpenWindowAsync();
                Assert.IsTrue(success.IsAvailable);
                Assert.AreEqual(
                    "line one\nline two",
                    success.LogText);
                Assert.IsTrue(success.CanCopy);
                Assert.IsFalse(success.IsEmpty);
                Assert.IsTrue(success.IsTruncated);

                await empty.OpenWindowAsync();
                Assert.IsTrue(empty.IsAvailable);
                Assert.IsTrue(empty.IsEmpty);
                Assert.IsFalse(empty.CanCopy);
                Assert.AreEqual(string.Empty, empty.LogText);

                await missing.OpenWindowAsync();
                Assert.IsFalse(missing.IsAvailable);
                Assert.IsFalse(missing.CanCopy);
                Assert.AreEqual(string.Empty, missing.LogText);
                Assert.AreEqual(
                    Strings.Get("DockerContainerMissing"),
                    missing.StatusText);

                await failed.OpenWindowAsync();
                Assert.IsFalse(failed.IsAvailable);
                Assert.IsFalse(failed.CanCopy);
                Assert.AreEqual(
                    Strings.Get("DockerLogsFailed"),
                    failed.StatusText);
                Assert.IsFalse(failed.StatusText.Contains(
                    "permission denied",
                    StringComparison.OrdinalIgnoreCase));

                success.Dispose();
                Assert.AreEqual(string.Empty, success.LogText);
                Assert.IsFalse(success.IsTruncated);
                Assert.IsFalse(success.CanCopy);
            }
            finally
            {
                success.Dispose();
                empty.Dispose();
                missing.Dispose();
                failed.Dispose();
            }
        });
    }

    [TestMethod]
    public async Task ReadRequests_RejectWrongBindingAndIgnoreLateClosedResult()
    {
        await RunUiAsync(async () =>
        {
            UseCulture("en");
            var sessionId = Guid.NewGuid();
            var container = Container(
                'e',
                "edge-proxy",
                "running",
                "nginx",
                "80/tcp");
            var row = DockerContainerRow.From(container);
            var wrongResults = new[]
            {
                DetailsResult(
                    Guid.NewGuid(),
                    4,
                    container.Id),
                DetailsResult(
                    sessionId,
                    5,
                    container.Id),
                DetailsResult(
                    sessionId,
                    4,
                    new string('f', 64)),
            };
            foreach (var wrong in wrongResults)
            {
                using var viewModel = new SshDockerDetailsViewModel(
                    sessionId,
                    4,
                    "atlas-prod-01",
                    row,
                    (_, _, _) => Task.FromResult(wrong));
                await viewModel.OpenWindowAsync();
                Assert.IsFalse(viewModel.IsAvailable);
                Assert.AreEqual(
                    Strings.Get("DockerDetailsFailed"),
                    viewModel.StatusText);
                Assert.AreEqual(string.Empty, viewModel.UserText);
                Assert.AreEqual(
                    container.Id[..12],
                    viewModel.ContainerIdText);
                Assert.AreEqual("Running", viewModel.StateText);
                Assert.AreEqual("nginx", viewModel.ImageText);
                Assert.AreEqual("80/tcp", viewModel.PortsText);
            }

            var late =
                new TaskCompletionSource<SshDockerDetailsResult>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
            var started =
                new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously);
            var lateViewModel = new SshDockerDetailsViewModel(
                sessionId,
                4,
                "atlas-prod-01",
                row,
                (_, _, _) =>
                {
                    started.TrySetResult();
                    return late.Task;
                });
            try
            {
                var opening = lateViewModel.OpenWindowAsync();
                await started.Task.WaitAsync(WaitTimeout);
                lateViewModel.CloseWindow();
                late.SetResult(DetailsResult(
                    sessionId,
                    4,
                    container.Id));
                await opening.WaitAsync(WaitTimeout);

                Assert.IsFalse(lateViewModel.IsAvailable);
                Assert.AreEqual(
                    string.Empty,
                    lateViewModel.UserText);
                Assert.AreEqual(
                    string.Empty,
                    lateViewModel.WorkingDirectoryText);
            }
            finally
            {
                lateViewModel.Dispose();
            }
        });
    }

    private static SshDockerListViewModel CreateListViewModel(
        Guid sessionId,
        long generation,
        IReadOnlyList<SshDockerContainer> containers,
        Func<long, string, CancellationToken, Task<SshDockerDetailsResult>>
            loadDetails,
        Func<long, string, CancellationToken, Task<SshDockerLogsResult>>
            loadLogs)
    {
        return new SshDockerListViewModel(
            sessionId,
            generation,
            "atlas-prod-01",
            (requestedGeneration, _) => Task.FromResult(
                new SshDockerListResult(
                    sessionId,
                    requestedGeneration,
                    SshDockerListStatus.Available,
                    containers)),
            loadDetails,
            loadLogs);
    }

    private static SshDockerDetailsResult DetailsResult(
        Guid sessionId,
        long generation,
        string containerId)
    {
        return new SshDockerDetailsResult(
            sessionId,
            generation,
            containerId,
            SshDockerReadStatus.Available,
            new SshDockerContainerDetails(
                "root",
                0,
                "/etc/nginx",
                ["proxy-conf → /etc/nginx/conf.d"]));
    }

    private static SshDockerLogsResult LogsResult(
        Guid sessionId,
        long generation,
        string containerId,
        string content)
    {
        return new SshDockerLogsResult(
            sessionId,
            generation,
            containerId,
            SshDockerReadStatus.Available,
            content,
            Truncated: false);
    }

    private static SshDockerContainer Container(
        char id,
        string name,
        string state,
        string image,
        string ports)
    {
        return new SshDockerContainer(
            new string(id, 64),
            name,
            state,
            image,
            ports,
            string.Equals(
                state,
                "running",
                StringComparison.OrdinalIgnoreCase));
    }

    private static IReadOnlyList<DockerDetailsWindow> DetailsWindows(
        DockerWindow window) =>
        window.ChildWindows
            .OfType<DockerDetailsWindow>()
            .ToArray();

    private static IReadOnlyList<DockerLogsWindow> LogsWindows(
        DockerWindow window) =>
        window.ChildWindows
            .OfType<DockerLogsWindow>()
            .ToArray();

    private static void CaptureScreenshot(
        Window window,
        string directory,
        string fileName,
        int expectedWidth,
        int expectedHeight)
    {
        Dispatcher.UIThread.RunJobs();
        using var frame = window.CaptureRenderedFrame();
        if (frame is null)
        {
            Assert.Fail($"No rendered frame was captured for {fileName}.");
            return;
        }

        Assert.AreEqual(
            expectedWidth,
            frame.PixelSize.Width,
            $"{fileName} width");
        Assert.AreEqual(
            expectedHeight,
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
            .Any(block =>
                block.IsEffectivelyVisible &&
                block.Text == text);
    }

    private static void AssertStateBadge(Visual root, string expected)
    {
        Dispatcher.UIThread.RunJobs();
        Assert.IsTrue(
            root.GetVisualDescendants()
                .OfType<Arc.Badge>()
                .Any(badge =>
                    badge.IsEffectivelyVisible &&
                    string.Equals(
                        badge.Content?.ToString(),
                        expected,
                        StringComparison.Ordinal)),
            $"The Docker state badge '{expected}' was not rendered.");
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

    private static async Task AssertSelectionCopiesAsync(Window window, SelectableTextBlock field)
    {
        window.UpdateLayout();
        var start = field.TranslatePoint(new Point(1, 8), window)!.Value;
        var end = start + new Vector(42, 0);
        window.MouseDown(start, MouseButton.Left);
        window.MouseMove(end, RawInputModifiers.LeftMouseButton);
        window.MouseUp(end, MouseButton.Left);
        Assert.IsNotNull(field.SelectionBrush);
        Assert.IsTrue(field.SelectedText.Length > 0 && field.SelectedText.Length < field.Text!.Length);
        var clipboard = window.Clipboard!;
        await clipboard.SetTextAsync("before");
        var modifier = OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control;
        window.KeyPress(Key.C, modifier, PhysicalKey.C, string.Empty);
        window.KeyRelease(Key.C, modifier, PhysicalKey.C, string.Empty);
        Dispatcher.UIThread.RunJobs();
        using var data = await clipboard.TryGetDataAsync();
        Assert.AreEqual(field.SelectedText, await data!.TryGetTextAsync());
    }

    private static async Task ClickButtonAsync(
        Window window,
        Button button)
    {
        await WaitUntilAsync(
            () =>
            {
                Dispatcher.UIThread.RunJobs();
                return TryGetHittableButtonPoint(
                    window,
                    button,
                    out _);
            },
            "The native button did not become hittable at its centre.");
        Dispatcher.UIThread.RunJobs();
        Assert.IsTrue(
            TryGetHittableButtonPoint(window, button, out var point),
            "The native button is not hittable at its centre.");
        window.MouseDown(
            point,
            MouseButton.Left,
            RawInputModifiers.None);
        window.MouseUp(
            point,
            MouseButton.Left,
            RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();
    }

    private static bool TryGetHittableButtonPoint(
        Window window,
        Button button,
        out Point point)
    {
        point = default;
        if (!button.IsEffectivelyVisible ||
            !button.IsEnabled ||
            !button.IsHitTestVisible ||
            button.Bounds.Width <= 0.5 ||
            button.Bounds.Height <= 0.5 ||
            button.TranslatePoint(
                new Point(
                    button.Bounds.Width / 2,
                    button.Bounds.Height / 2),
                window) is not { } centre)
        {
            return false;
        }

        point = centre;
        var hit = window.InputHitTest(point) as Visual;
        return hit is not null &&
            (ReferenceEquals(hit, button) ||
             hit.GetVisualAncestors().Any(ancestor =>
                 ReferenceEquals(ancestor, button)));
    }

    private static async Task WaitUntilAsync(
        Func<bool> condition,
        string failureMessage)
    {
        var stopwatch = Stopwatch.StartNew();
        while (!condition())
        {
            if (stopwatch.Elapsed > WaitTimeout)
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

    private static void UseCulture(string cultureName)
    {
        Strings.UseCulture(CultureInfo.GetCultureInfo(cultureName));
        Palette.Apply(dark: false);
    }

    private static async Task RunUiAsync(Func<Task> action)
    {
        await UiTestRunner.RunAsync(action);
    }
}
