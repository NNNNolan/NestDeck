using System.Diagnostics;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Remote.Services.Sessions;
using Remote.UI.Models.Sessions;
using Remote.UI.Resources;
using Remote.UI.Styles;
using Remote.UI.ViewModels.Sessions;
using Remote.UI.Views.Sessions;
using Arc = TKCode.Arc;

namespace Remote.UI.Tests;

[TestClass]
public sealed class DockerLifecycleUiTests
{
    private static readonly TimeSpan WaitTimeout =
        TimeSpan.FromSeconds(5);

    [TestMethod]
    public async Task SucceededAction_RequeriesActualStateBeforeCompletion()
    {
        await RunUiAsync(async () =>
        {
            UseCulture("en");
            var sessionId = Guid.NewGuid();
            var stopped = Container(
                'a',
                "edge-proxy",
                "exited",
                "nginx",
                "80/tcp");
            var running = Container(
                'a',
                "edge-proxy",
                "running",
                "nginx",
                "80/tcp");
            var listCalls = 0;
            var actions = new List<(
                long Generation,
                string ContainerId,
                SshDockerContainerAction Action)>();
            var viewModel = CreateViewModel(
                sessionId,
                7,
                (generation, _) => Task.FromResult(
                    new SshDockerListResult(
                        sessionId,
                        generation,
                        SshDockerListStatus.Available,
                        listCalls++ == 0 ? [stopped] : [running])),
                (generation, containerId, action, _) =>
                {
                    actions.Add((generation, containerId, action));
                    return Task.FromResult(
                        new SshDockerActionResult(
                            sessionId,
                            generation,
                            containerId,
                            action,
                            SshDockerActionStatus.Succeeded));
                });
            try
            {
                viewModel.SyncSession(SshSessionState.Connected, 7);
                await viewModel.OpenWindowAsync();
                var row = viewModel.SelectedContainer ??
                    throw new AssertFailedException(
                        "The initial container was not selected.");
                Assert.IsTrue(viewModel.CanStart);
                Assert.IsFalse(viewModel.CanStop);
                Assert.IsTrue(viewModel.CanDelete);

                await viewModel.RunContainerActionAsync(
                    row,
                    SshDockerContainerAction.Start);

                Assert.AreEqual(2, listCalls);
                Assert.AreEqual(1, actions.Count);
                Assert.AreEqual(7, actions[0].Generation);
                Assert.AreEqual(stopped.Id, actions[0].ContainerId);
                Assert.AreEqual(
                    SshDockerContainerAction.Start,
                    actions[0].Action);
                Assert.AreEqual(
                    DockerContainerDisplayState.Running,
                    viewModel.Containers[0].DisplayState);
                Assert.AreEqual(
                    Strings.Get("DockerStartCompleted"),
                    viewModel.ActionStatusText);
                Assert.IsFalse(viewModel.IsActionRunning);
                Assert.IsFalse(viewModel.CanStart);
                Assert.IsTrue(viewModel.CanStop);
                Assert.IsTrue(viewModel.CanRestart);
                Assert.IsTrue(viewModel.CanDelete);
            }
            finally
            {
                viewModel.Dispose();
            }
        });
    }

    [DataTestMethod]
    [DataRow(
        SshDockerContainerAction.Stop,
        "running",
        "exited",
        "DockerStopCompleted")]
    [DataRow(
        SshDockerContainerAction.Restart,
        "running",
        "running",
        "DockerRestartCompleted")]
    public async Task SuccessfulStopAndRestart_RequeryAndReportCompletion(
        SshDockerContainerAction action,
        string initialState,
        string refreshedState,
        string messageKey)
    {
        await RunUiAsync(async () =>
        {
            UseCulture("en");
            var sessionId = Guid.NewGuid();
            var initial = Container(
                'c',
                "worker",
                initialState,
                "alpine",
                string.Empty);
            var refreshed = Container(
                'c',
                "worker",
                refreshedState,
                "alpine",
                string.Empty);
            var listCalls = 0;
            var viewModel = CreateViewModel(
                sessionId,
                16,
                (generation, _) => Task.FromResult(
                    new SshDockerListResult(
                        sessionId,
                        generation,
                        SshDockerListStatus.Available,
                        listCalls++ == 0 ? [initial] : [refreshed])),
                (generation, containerId, requestedAction, _) =>
                    Task.FromResult(
                        new SshDockerActionResult(
                            sessionId,
                            generation,
                            containerId,
                            requestedAction,
                            SshDockerActionStatus.Succeeded)));
            try
            {
                viewModel.SyncSession(SshSessionState.Connected, 16);
                await viewModel.OpenWindowAsync();
                await viewModel.RunContainerActionAsync(
                    viewModel.SelectedContainer!,
                    action);

                Assert.AreEqual(2, listCalls);
                Assert.AreEqual(
                    Strings.Get(messageKey),
                    viewModel.ActionStatusText);
                Assert.IsFalse(viewModel.IsActionRunning);
            }
            finally
            {
                viewModel.Dispose();
            }
        });
    }

    [DataTestMethod]
    [DataRow(
        SshDockerActionStatus.TimedOut,
        "DockerActionTimedOut")]
    [DataRow(
        SshDockerActionStatus.Failed,
        "DockerActionFailed")]
    public async Task FailedAndTimedOutActions_RequeryWithoutOptimisticState(
        SshDockerActionStatus status,
        string messageKey)
    {
        await RunUiAsync(async () =>
        {
            UseCulture("en");
            var sessionId = Guid.NewGuid();
            var stopped = Container(
                'b',
                "backup-job",
                "exited",
                "alpine",
                string.Empty);
            var listReads = 0;
            var viewModel = CreateViewModel(
                sessionId,
                3,
                (generation, _) =>
                {
                    listReads++;
                    return Task.FromResult(
                        new SshDockerListResult(
                            sessionId,
                            generation,
                            SshDockerListStatus.Available,
                            [stopped]));
                },
                (generation, containerId, action, _) =>
                    Task.FromResult(
                        new SshDockerActionResult(
                            sessionId,
                            generation,
                            containerId,
                            action,
                            status)));
            try
            {
                viewModel.SyncSession(SshSessionState.Connected, 3);
                await viewModel.OpenWindowAsync();
                var row = viewModel.SelectedContainer ??
                    throw new AssertFailedException(
                        "The initial container was not selected.");

                await viewModel.RunContainerActionAsync(
                    row,
                    SshDockerContainerAction.Start);

                Assert.AreEqual(2, listReads);
                Assert.AreEqual(
                    DockerContainerDisplayState.Stopped,
                    viewModel.Containers[0].DisplayState);
                Assert.AreEqual(
                    Strings.Get(messageKey),
                    viewModel.ActionStatusText);
                Assert.AreNotEqual(
                    Strings.Get("DockerStartCompleted"),
                    viewModel.ActionStatusText);
            }
            finally
            {
                viewModel.Dispose();
            }
        });
    }

    [TestMethod]
    public async Task SucceededAction_WithUnchangedState_ReportsMismatch()
    {
        await RunUiAsync(async () =>
        {
            UseCulture("en");
            var sessionId = Guid.NewGuid();
            var stopped = Container(
                'c',
                "cache-main",
                "exited",
                "redis",
                "6379/tcp");
            var viewModel = CreateViewModel(
                sessionId,
                14,
                (generation, _) => Task.FromResult(
                    new SshDockerListResult(
                        sessionId,
                        generation,
                        SshDockerListStatus.Available,
                        [stopped])),
                (generation, containerId, action, _) =>
                    Task.FromResult(
                        new SshDockerActionResult(
                            sessionId,
                            generation,
                            containerId,
                            action,
                            SshDockerActionStatus.Succeeded)));
            try
            {
                viewModel.SyncSession(SshSessionState.Connected, 14);
                await viewModel.OpenWindowAsync();
                await viewModel.RunContainerActionAsync(
                    viewModel.SelectedContainer!,
                    SshDockerContainerAction.Start);

                Assert.AreEqual(
                    Strings.Format(
                        "DockerActionStateMismatch",
                        Strings.Get("DockerStart"),
                        Strings.Get("DockerStopped")),
                    viewModel.ActionStatusText);
                Assert.AreNotEqual(
                    Strings.Get("DockerStartCompleted"),
                    viewModel.ActionStatusText);
                Assert.AreEqual(
                    DockerContainerDisplayState.Stopped,
                    viewModel.Containers[0].DisplayState);
            }
            finally
            {
                viewModel.Dispose();
            }
        });
    }

    [DataTestMethod]
    [DataRow(
        SshDockerContainerAction.Start,
        SshDockerActionStatus.Succeeded)]
    [DataRow(
        SshDockerContainerAction.Start,
        SshDockerActionStatus.Unsupported)]
    [DataRow(
        SshDockerContainerAction.Delete,
        SshDockerActionStatus.Succeeded)]
    public async Task ActionWithFailedRequery_ReportsNeutralUnconfirmedState(
        SshDockerContainerAction requestedAction,
        SshDockerActionStatus status)
    {
        await RunUiAsync(async () =>
        {
            UseCulture("en");
            var sessionId = Guid.NewGuid();
            var stopped = Container(
                'd',
                "backup-job",
                "exited",
                "alpine",
                string.Empty);
            var listReads = 0;
            var viewModel = CreateViewModel(
                sessionId,
                15,
                (generation, _) =>
                {
                    listReads++;
                    return Task.FromResult(
                        new SshDockerListResult(
                            sessionId,
                            generation,
                            listReads == 1
                                ? SshDockerListStatus.Available
                                : SshDockerListStatus.Failed,
                            listReads == 1 ? [stopped] : []));
                },
                (generation, containerId, action, _) =>
                    Task.FromResult(
                        new SshDockerActionResult(
                            sessionId,
                            generation,
                            containerId,
                            action,
                            status)));
            try
            {
                viewModel.SyncSession(SshSessionState.Connected, 15);
                await viewModel.OpenWindowAsync();
                await viewModel.RunContainerActionAsync(
                    viewModel.SelectedContainer!,
                    requestedAction);

                Assert.AreEqual(2, listReads);
                Assert.AreEqual(
                    Strings.Get("DockerActionRefreshFailed"),
                    viewModel.ActionStatusText);
                Assert.AreNotEqual(
                    Strings.Get("DockerStartCompleted"),
                    viewModel.ActionStatusText);
                Assert.AreNotEqual(
                    Strings.Get("DockerDeleteCompleted"),
                    viewModel.ActionStatusText);
                Assert.IsFalse(viewModel.ActionStatusText.Contains(
                    "sent",
                    StringComparison.OrdinalIgnoreCase));
                Assert.IsFalse(viewModel.ActionStatusText.Contains(
                    "success",
                    StringComparison.OrdinalIgnoreCase));
                Assert.IsFalse(viewModel.IsAvailable);
                Assert.AreEqual(0, viewModel.Containers.Count);
            }
            finally
            {
                viewModel.Dispose();
            }
        });
    }

    [TestMethod]
    public async Task DuplicateAction_IsIgnoredWhileRequestIsInFlight()
    {
        await RunUiAsync(async () =>
        {
            UseCulture("en");
            var sessionId = Guid.NewGuid();
            var stopped = Container(
                'c',
                "worker",
                "exited",
                "alpine",
                string.Empty);
            var running = Container(
                'c',
                "worker",
                "running",
                "alpine",
                string.Empty);
            var actionCompletion =
                new TaskCompletionSource<SshDockerActionResult>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
            var actionStarted =
                new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously);
            var actionCalls = 0;
            var listCalls = 0;
            var viewModel = CreateViewModel(
                sessionId,
                4,
                (generation, _) => Task.FromResult(
                    new SshDockerListResult(
                        sessionId,
                        generation,
                        SshDockerListStatus.Available,
                        listCalls++ == 0 ? [stopped] : [running])),
                (generation, containerId, action, _) =>
                {
                    actionCalls++;
                    actionStarted.TrySetResult();
                    return actionCompletion.Task;
                });
            try
            {
                viewModel.SyncSession(SshSessionState.Connected, 4);
                await viewModel.OpenWindowAsync();
                var row = viewModel.SelectedContainer ??
                    throw new AssertFailedException(
                        "The initial container was not selected.");

                var first = viewModel.RunContainerActionAsync(
                    row,
                    SshDockerContainerAction.Start);
                await actionStarted.Task.WaitAsync(WaitTimeout);

                var second = viewModel.RunContainerActionAsync(
                    row,
                    SshDockerContainerAction.Delete);
                await second.WaitAsync(WaitTimeout);

                Assert.AreEqual(1, actionCalls);
                Assert.AreEqual(1, listCalls);
                Assert.IsTrue(viewModel.IsActionRunning);

                actionCompletion.SetResult(
                    new SshDockerActionResult(
                        sessionId,
                        4,
                        row.Id,
                        SshDockerContainerAction.Start,
                        SshDockerActionStatus.Succeeded));
                await first.WaitAsync(WaitTimeout);

                Assert.AreEqual(1, actionCalls);
                Assert.AreEqual(2, listCalls);
            }
            finally
            {
                viewModel.Dispose();
            }
        });
    }

    [TestMethod]
    public async Task CancelledAction_DoesNotReleaseNewerActionState()
    {
        await RunUiAsync(async () =>
        {
            UseCulture("en");
            var sessionId = Guid.NewGuid();
            var stopped = Container(
                'c',
                "worker",
                "exited",
                "alpine",
                string.Empty);
            var running = Container(
                'c',
                "worker",
                "running",
                "alpine",
                string.Empty);
            var firstCompletion =
                new TaskCompletionSource<SshDockerActionResult>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
            var secondCompletion =
                new TaskCompletionSource<SshDockerActionResult>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
            var firstStarted =
                new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously);
            var secondStarted =
                new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously);
            var actionCalls = 0;
            var listCalls = 0;
            var viewModel = CreateViewModel(
                sessionId,
                4,
                (generation, _) => Task.FromResult(
                    new SshDockerListResult(
                        sessionId,
                        generation,
                        SshDockerListStatus.Available,
                        listCalls++ < 2 ? [stopped] : [running])),
                (generation, containerId, action, _) =>
                {
                    actionCalls++;
                    if (actionCalls == 1)
                    {
                        firstStarted.TrySetResult();
                        return firstCompletion.Task;
                    }

                    secondStarted.TrySetResult();
                    return secondCompletion.Task;
                });
            try
            {
                viewModel.SyncSession(SshSessionState.Connected, 4);
                await viewModel.OpenWindowAsync();
                var firstRow = viewModel.SelectedContainer ??
                    throw new AssertFailedException(
                        "The initial container was not selected.");
                var first = viewModel.RunContainerActionAsync(
                    firstRow,
                    SshDockerContainerAction.Start);
                await firstStarted.Task.WaitAsync(WaitTimeout);

                viewModel.CloseWindow();
                await viewModel.OpenWindowAsync();
                var secondRow = viewModel.SelectedContainer ??
                    throw new AssertFailedException(
                        "The reopened window did not select a container.");
                var second = viewModel.RunContainerActionAsync(
                    secondRow,
                    SshDockerContainerAction.Start);
                await secondStarted.Task.WaitAsync(WaitTimeout);
                Assert.IsTrue(viewModel.IsActionRunning);

                firstCompletion.SetResult(
                    new SshDockerActionResult(
                        sessionId,
                        4,
                        firstRow.Id,
                        SshDockerContainerAction.Start,
                        SshDockerActionStatus.Succeeded));
                await first.WaitAsync(WaitTimeout);

                Assert.IsTrue(viewModel.IsActionRunning);
                Assert.IsFalse(viewModel.CanStart);
                Assert.IsFalse(viewModel.CanStop);
                Assert.IsFalse(viewModel.CanRestart);
                Assert.IsFalse(viewModel.CanDelete);

                secondCompletion.SetResult(
                    new SshDockerActionResult(
                        sessionId,
                        4,
                        secondRow.Id,
                        SshDockerContainerAction.Start,
                        SshDockerActionStatus.Succeeded));
                await second.WaitAsync(WaitTimeout);

                Assert.AreEqual(2, actionCalls);
                Assert.AreEqual(3, listCalls);
                Assert.IsFalse(viewModel.IsActionRunning);
                Assert.AreEqual(
                    Strings.Get("DockerStartCompleted"),
                    viewModel.ActionStatusText);
                Assert.IsFalse(viewModel.CanStart);
                Assert.IsTrue(viewModel.CanStop);
                Assert.IsTrue(viewModel.CanRestart);
                Assert.IsTrue(viewModel.CanDelete);
            }
            finally
            {
                viewModel.Dispose();
            }
        });
    }

    [TestMethod]
    public async Task RunningDelete_StaysEnabledAndReportsManualStopRequirement()
    {
        await RunUiAsync(async () =>
        {
            UseCulture("en");
            var sessionId = Guid.NewGuid();
            var running = Container(
                'd',
                "edge-proxy",
                "running",
                "nginx",
                "80/tcp");
            var actions = new List<SshDockerContainerAction>();
            var viewModel = CreateViewModel(
                sessionId,
                5,
                (generation, _) => Task.FromResult(
                    new SshDockerListResult(
                        sessionId,
                        generation,
                        SshDockerListStatus.Available,
                        [running])),
                (generation, containerId, action, _) =>
                {
                    actions.Add(action);
                    return Task.FromResult(
                        new SshDockerActionResult(
                            sessionId,
                            generation,
                            containerId,
                            action,
                            SshDockerActionStatus.ContainerRunning));
                });
            var window = new DockerWindow(viewModel);
            try
            {
                viewModel.SyncSession(SshSessionState.Connected, 5);
                window.Show();
                await window.LoadAsync();
                Dispatcher.UIThread.RunJobs();

                var row = viewModel.SelectedContainer ??
                    throw new AssertFailedException(
                        "The running container was not selected.");
                Assert.IsTrue(viewModel.CanDelete);
                Assert.IsTrue(
                    FindNamed<Arc.Button>(
                        window,
                        "DockerDeleteButton").IsEnabled);
                Assert.AreEqual(
                    Strings.Format(
                        "DockerDeleteTitle",
                        running.Name),
                    DockerWindow.DeleteConfirmationTitle(row));
                var impact =
                    DockerWindow.DeleteConfirmationImpact(row);
                StringAssert.Contains(impact, running.Name);
                StringAssert.Contains(impact, "writable layer");

                await viewModel.RunContainerActionAsync(
                    row,
                    SshDockerContainerAction.Delete);

                CollectionAssert.AreEqual(
                    new[] { SshDockerContainerAction.Delete },
                    actions);
                Assert.AreEqual(
                    Strings.Get("DockerDeleteRunning"),
                    viewModel.ActionStatusText);
                Assert.IsTrue(viewModel.Containers[0].IsRunning);
            }
            finally
            {
                window.Close();
                viewModel.Dispose();
                Dispatcher.UIThread.RunJobs();
            }
        });
    }

    [TestMethod]
    public async Task GenerationChange_DoesNotApplyLateActionResult()
    {
        await RunUiAsync(async () =>
        {
            UseCulture("en");
            var sessionId = Guid.NewGuid();
            var old = Container(
                'e',
                "old",
                "exited",
                "alpine",
                string.Empty);
            var replacement = Container(
                'f',
                "replacement",
                "running",
                "nginx",
                "80/tcp");
            var completion =
                new TaskCompletionSource<SshDockerActionResult>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
            var started =
                new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously);
            var generations = new List<long>();
            var refreshes = 0;
            var viewModel = CreateViewModel(
                sessionId,
                10,
                (generation, _) =>
                {
                    generations.Add(generation);
                    return Task.FromResult(
                        new SshDockerListResult(
                            sessionId,
                            generation,
                            SshDockerListStatus.Available,
                            generation == 10
                                ? [old]
                                : [replacement]));
                },
                (generation, containerId, action, _) =>
                {
                    started.TrySetResult();
                    return completion.Task;
                });
            viewModel.ContainersRefreshed += (_, _) => refreshes++;
            try
            {
                viewModel.SyncSession(SshSessionState.Connected, 10);
                await viewModel.OpenWindowAsync();
                var row = viewModel.SelectedContainer ??
                    throw new AssertFailedException(
                        "The initial container was not selected.");
                var action = viewModel.RunContainerActionAsync(
                    row,
                    SshDockerContainerAction.Start);
                await started.Task.WaitAsync(WaitTimeout);

                viewModel.SyncSession(SshSessionState.Connected, 11);
                await WaitUntilAsync(
                    () => viewModel.Containers.Any(container =>
                        container.Id == replacement.Id),
                    "The replacement generation did not load.");

                completion.SetResult(
                    new SshDockerActionResult(
                        sessionId,
                        10,
                        row.Id,
                        SshDockerContainerAction.Start,
                        SshDockerActionStatus.Succeeded));
                await action.WaitAsync(WaitTimeout);

                CollectionAssert.AreEqual(
                    new long[] { 10, 11 },
                    generations.ToArray());
                Assert.AreEqual(1, viewModel.Containers.Count);
                Assert.AreEqual(
                    replacement.Name,
                    viewModel.Containers[0].Name);
                Assert.AreEqual(string.Empty, viewModel.ActionStatusText);
                Assert.AreEqual(0, refreshes);
            }
            finally
            {
                viewModel.Dispose();
            }
        });
    }

    [TestMethod]
    public async Task ClosedWindow_DoesNotApplyLateActionResult()
    {
        await RunUiAsync(async () =>
        {
            UseCulture("en");
            var sessionId = Guid.NewGuid();
            var stopped = Container(
                'a',
                "edge-proxy",
                "exited",
                "nginx",
                "80/tcp");
            var completion =
                new TaskCompletionSource<SshDockerActionResult>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
            var started =
                new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously);
            var listCalls = 0;
            var refreshes = 0;
            var viewModel = CreateViewModel(
                sessionId,
                6,
                (generation, _) =>
                {
                    listCalls++;
                    return Task.FromResult(
                        new SshDockerListResult(
                            sessionId,
                            generation,
                            SshDockerListStatus.Available,
                            [stopped]));
                },
                (generation, containerId, action, _) =>
                {
                    started.TrySetResult();
                    return completion.Task;
                });
            viewModel.ContainersRefreshed += (_, _) => refreshes++;
            try
            {
                viewModel.SyncSession(SshSessionState.Connected, 6);
                await viewModel.OpenWindowAsync();
                var row = viewModel.SelectedContainer ??
                    throw new AssertFailedException(
                        "The initial container was not selected.");
                var action = viewModel.RunContainerActionAsync(
                    row,
                    SshDockerContainerAction.Start);
                await started.Task.WaitAsync(WaitTimeout);

                viewModel.CloseWindow();
                completion.SetResult(
                    new SshDockerActionResult(
                        sessionId,
                        6,
                        row.Id,
                        SshDockerContainerAction.Start,
                        SshDockerActionStatus.Succeeded));
                await action.WaitAsync(WaitTimeout);

                Assert.AreEqual(1, listCalls);
                Assert.AreEqual(1, viewModel.Containers.Count);
                Assert.AreEqual(
                    DockerContainerDisplayState.Stopped,
                    viewModel.Containers[0].DisplayState);
                Assert.AreEqual(string.Empty, viewModel.ActionStatusText);
                Assert.AreEqual(0, refreshes);
            }
            finally
            {
                viewModel.Dispose();
            }
        });
    }

    [TestMethod]
    public async Task NonDeleteRefresh_KeepsAndReloadsMatchingChildWindows()
    {
        await RunUiAsync(async () =>
        {
            UseCulture("en");
            var sessionId = Guid.NewGuid();
            var stopped = Container(
                'b',
                "atlas-api",
                "exited",
                "atlas/api",
                "8080/tcp");
            var running = Container(
                'b',
                "atlas-api",
                "running",
                "atlas/api",
                "8080/tcp");
            var listCalls = 0;
            var detailsCalls = 0;
            var logsCalls = 0;
            var viewModel = CreateViewModel(
                sessionId,
                8,
                (generation, _) => Task.FromResult(
                    new SshDockerListResult(
                        sessionId,
                        generation,
                        SshDockerListStatus.Available,
                        listCalls++ == 0 ? [stopped] : [running])),
                (generation, containerId, action, _) =>
                    Task.FromResult(
                        new SshDockerActionResult(
                            sessionId,
                            generation,
                            containerId,
                            action,
                            SshDockerActionStatus.Succeeded)),
                (generation, containerId, _) =>
                {
                    detailsCalls++;
                    return Task.FromResult(
                        new SshDockerDetailsResult(
                            sessionId,
                            generation,
                            containerId,
                            SshDockerReadStatus.Available,
                            new SshDockerContainerDetails(
                                "app",
                                1,
                                "/app",
                                [])));
                },
                (generation, containerId, _) =>
                {
                    logsCalls++;
                    return Task.FromResult(
                        new SshDockerLogsResult(
                            sessionId,
                            generation,
                            containerId,
                            SshDockerReadStatus.Available,
                            $"log {logsCalls}",
                            Truncated: false));
                });
            DockerWindow? window = null;
            try
            {
                viewModel.SyncSession(SshSessionState.Connected, 8);
                window = new DockerWindow(viewModel);
                window.Show();
                await window.LoadAsync();
                Dispatcher.UIThread.RunJobs();
                viewModel.SelectedKeys = [viewModel.Containers[0].Id];
                Dispatcher.UIThread.RunJobs();

                await ClickButtonAsync(
                    window,
                    FindNamed<Arc.Button>(
                        window,
                        "DockerDetailsButton"));
                await ClickButtonAsync(
                    window,
                    FindNamed<Arc.Button>(
                        window,
                        "DockerLogsButton"));
                await WaitUntilAsync(
                    () => window.ChildWindows.Count == 2 &&
                        detailsCalls == 1 &&
                        logsCalls == 1,
                    "The initial Docker child windows did not load.");

                var details = window.ChildWindows
                    .OfType<DockerDetailsWindow>()
                    .Single();
                var logs = window.ChildWindows
                    .OfType<DockerLogsWindow>()
                    .Single();
                await viewModel.RunContainerActionAsync(
                    viewModel.SelectedContainer!,
                    SshDockerContainerAction.Start);
                await WaitUntilAsync(
                    () => detailsCalls == 2 &&
                        logsCalls == 2 &&
                        details.ViewModel.StateText == "Running",
                    "The Docker child windows were not refreshed.");

                Assert.AreSame(
                    details,
                    window.ChildWindows
                        .OfType<DockerDetailsWindow>()
                        .Single());
                Assert.AreSame(
                    logs,
                    window.ChildWindows
                        .OfType<DockerLogsWindow>()
                        .Single());
                Assert.AreEqual("log 2", logs.ViewModel.LogText);
            }
            finally
            {
                window?.Close();
                viewModel.Dispose();
                Dispatcher.UIThread.RunJobs();
            }
        });
    }

    [TestMethod]
    public async Task ConfirmedDelete_RunsExactlyOneActionAndClosesWindows()
    {
        await RunUiAsync(async () =>
        {
            UseCulture("en");
            var sessionId = Guid.NewGuid();
            var first = Container(
                'a',
                "first",
                "exited",
                "alpine",
                string.Empty);
            var second = Container(
                'b',
                "second",
                "running",
                "nginx",
                "80/tcp");
            var third = Container(
                'c',
                "third",
                "running",
                "redis",
                "6379/tcp");
            var listCalls = 0;
            var actionCalls = 0;
            var approval =
                new TaskCompletionSource<bool>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
            var confirmationStarted =
                new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously);
            var viewModel = CreateViewModel(
                sessionId,
                9,
                (generation, _) => Task.FromResult(
                    new SshDockerListResult(
                        sessionId,
                        generation,
                        SshDockerListStatus.Available,
                        listCalls++ == 0
                            ? [first, second, third]
                            : [second, third])),
                (generation, containerId, action, _) =>
                {
                    actionCalls++;
                    return Task.FromResult(
                        new SshDockerActionResult(
                            sessionId,
                            generation,
                            containerId,
                            action,
                            SshDockerActionStatus.Succeeded));
                },
                (generation, containerId, _) =>
                    Task.FromResult(
                        new SshDockerDetailsResult(
                            sessionId,
                            generation,
                            containerId,
                            SshDockerReadStatus.Available,
                            new SshDockerContainerDetails(
                                "root",
                                0,
                                "/",
                                []))),
                (generation, containerId, _) =>
                    Task.FromResult(
                        new SshDockerLogsResult(
                            sessionId,
                            generation,
                            containerId,
                            SshDockerReadStatus.Available,
                            "line",
                            Truncated: false)));
            DockerWindow? window = null;
            try
            {
                viewModel.SyncSession(SshSessionState.Connected, 9);
                window = new DockerWindow(
                    viewModel,
                    _ =>
                    {
                        confirmationStarted.TrySetResult();
                        return approval.Task;
                    });
                window.Show();
                await window.LoadAsync();
                Dispatcher.UIThread.RunJobs();
                viewModel.SelectedKeys = [first.Id];
                Dispatcher.UIThread.RunJobs();

                await ClickButtonAsync(
                    window,
                    FindNamed<Arc.Button>(
                        window,
                        "DockerDetailsButton"));
                await ClickButtonAsync(
                    window,
                    FindNamed<Arc.Button>(
                        window,
                        "DockerLogsButton"));
                await WaitUntilAsync(
                    () => window.ChildWindows.Count == 2,
                    "The first container child windows did not open.");

                await ClickButtonAsync(
                    window,
                    FindNamed<Arc.Button>(
                        window,
                        "DockerDeleteButton"));
                await confirmationStarted.Task.WaitAsync(WaitTimeout);
                Assert.AreEqual(0, actionCalls);

                approval.SetResult(true);
                await WaitUntilAsync(
                    () => actionCalls == 1 &&
                        !window.IsDeleteConfirmationOpen,
                    "The approved delete did not complete once.");
                await WaitUntilAsync(
                    () => window.ChildWindows.Count == 0,
                    "The deleted container child windows did not close.");

                Assert.AreEqual(1, actionCalls);
                Assert.AreEqual(second.Id, viewModel.SelectedContainer?.Id);
                Assert.AreEqual(2, viewModel.Containers.Count);
                Assert.AreEqual(
                    Strings.Get("DockerDeleteCompleted"),
                    viewModel.ActionStatusText);
            }
            finally
            {
                approval.TrySetResult(false);
                window?.Close();
                viewModel.Dispose();
                Dispatcher.UIThread.RunJobs();
            }
        });
    }

    [TestMethod]
    public async Task ConfirmedDelete_IgnoresReplacedTargetRow()
    {
        await RunUiAsync(async () =>
        {
            UseCulture("en");
            var sessionId = Guid.NewGuid();
            var original = Container(
                'a',
                "first",
                "exited",
                "alpine",
                string.Empty);
            var actionCalls = 0;
            var approval =
                new TaskCompletionSource<bool>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
            var confirmationStarted =
                new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously);
            var viewModel = CreateViewModel(
                sessionId,
                9,
                (generation, _) => Task.FromResult(
                    new SshDockerListResult(
                        sessionId,
                        generation,
                        SshDockerListStatus.Available,
                        [original])),
                (generation, containerId, action, _) =>
                {
                    actionCalls++;
                    return Task.FromResult(
                        new SshDockerActionResult(
                            sessionId,
                            generation,
                            containerId,
                            action,
                            SshDockerActionStatus.Succeeded));
                });
            DockerWindow? window = null;
            try
            {
                viewModel.SyncSession(SshSessionState.Connected, 9);
                window = new DockerWindow(
                    viewModel,
                    _ =>
                    {
                        confirmationStarted.TrySetResult();
                        return approval.Task;
                    });
                window.Show();
                await window.LoadAsync();
                Dispatcher.UIThread.RunJobs();
                var originalRow = viewModel.SelectedContainer ??
                    throw new AssertFailedException(
                        "The initial container was not selected.");

                await ClickButtonAsync(
                    window,
                    FindNamed<Arc.Button>(
                        window,
                        "DockerDeleteButton"));
                await confirmationStarted.Task.WaitAsync(WaitTimeout);

                var replacement = DockerContainerRow.From(original);
                viewModel.Containers = [replacement];
                viewModel.SelectedKeys = [replacement.Id];
                Dispatcher.UIThread.RunJobs();

                approval.SetResult(true);
                await WaitUntilAsync(
                    () => !window.IsDeleteConfirmationOpen,
                    "The replaced target confirmation did not finish.");

                Assert.AreEqual(0, actionCalls);
                Assert.AreSame(replacement, viewModel.SelectedContainer);
                Assert.AreNotSame(originalRow, replacement);
            }
            finally
            {
                approval.TrySetResult(false);
                window?.Close();
                viewModel.Dispose();
                Dispatcher.UIThread.RunJobs();
            }
        });
    }

    [TestMethod]
    public async Task ReconnectWhileDeleteConfirmationPending_DoesNotRunAction()
    {
        await RunUiAsync(async () =>
        {
            UseCulture("en");
            var sessionId = Guid.NewGuid();
            var target = Container(
                'e',
                "worker",
                "exited",
                "alpine",
                string.Empty);
            var actionCalls = 0;
            var approval =
                new TaskCompletionSource<bool>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
            var confirmationStarted =
                new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously);
            var viewModel = CreateViewModel(
                sessionId,
                21,
                (generation, _) => Task.FromResult(
                    new SshDockerListResult(
                        sessionId,
                        generation,
                        SshDockerListStatus.Available,
                        [target])),
                (generation, containerId, action, _) =>
                {
                    actionCalls++;
                    return Task.FromResult(
                        new SshDockerActionResult(
                            sessionId,
                            generation,
                            containerId,
                            action,
                            SshDockerActionStatus.Succeeded));
                });
            DockerWindow? window = null;
            try
            {
                viewModel.SyncSession(SshSessionState.Connected, 21);
                window = new DockerWindow(
                    viewModel,
                    _ =>
                    {
                        confirmationStarted.TrySetResult();
                        return approval.Task;
                    });
                window.Show();
                await window.LoadAsync();
                Dispatcher.UIThread.RunJobs();

                await ClickButtonAsync(
                    window,
                    FindNamed<Arc.Button>(
                        window,
                        "DockerDeleteButton"));
                await confirmationStarted.Task.WaitAsync(WaitTimeout);

                viewModel.SyncSession(SshSessionState.Disconnected, 22);
                viewModel.SyncSession(SshSessionState.Connected, 22);
                await WaitUntilAsync(
                    () => viewModel.Generation == 22 &&
                        viewModel.IsAvailable &&
                        viewModel.Containers.Count == 1,
                    "The reconnected Docker list did not load.");

                approval.SetResult(true);
                await WaitUntilAsync(
                    () => !window.IsDeleteConfirmationOpen,
                    "The stale delete confirmation did not finish.");

                Assert.AreEqual(0, actionCalls);
                Assert.AreEqual(22, viewModel.Generation);
            }
            finally
            {
                approval.TrySetResult(false);
                window?.Close();
                viewModel.Dispose();
                Dispatcher.UIThread.RunJobs();
            }
        });
    }

    [TestMethod]
    public async Task ReopenedWindowCannotUseDeleteApprovalFromClosedOwner()
    {
        await RunUiAsync(async () =>
        {
            UseCulture("en");
            var sessionId = Guid.NewGuid();
            var target = Container(
                'f',
                "cache",
                "exited",
                "redis",
                string.Empty);
            var actionCalls = 0;
            var approval =
                new TaskCompletionSource<bool>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
            var confirmationStarted =
                new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously);
            var viewModel = CreateViewModel(
                sessionId,
                31,
                (generation, _) => Task.FromResult(
                    new SshDockerListResult(
                        sessionId,
                        generation,
                        SshDockerListStatus.Available,
                        [target])),
                (generation, containerId, action, _) =>
                {
                    actionCalls++;
                    return Task.FromResult(
                        new SshDockerActionResult(
                            sessionId,
                            generation,
                            containerId,
                            action,
                            SshDockerActionStatus.Succeeded));
                });
            DockerWindow? originalWindow = null;
            DockerWindow? reopenedWindow = null;
            try
            {
                viewModel.SyncSession(SshSessionState.Connected, 31);
                originalWindow = new DockerWindow(
                    viewModel,
                    _ =>
                    {
                        confirmationStarted.TrySetResult();
                        return approval.Task;
                    });
                originalWindow.Show();
                await originalWindow.LoadAsync();
                Dispatcher.UIThread.RunJobs();

                await ClickButtonAsync(
                    originalWindow,
                    FindNamed<Arc.Button>(
                        originalWindow,
                        "DockerDeleteButton"));
                await confirmationStarted.Task.WaitAsync(WaitTimeout);

                originalWindow.Close();
                Dispatcher.UIThread.RunJobs();
                reopenedWindow = new DockerWindow(viewModel);
                reopenedWindow.Show();
                await reopenedWindow.LoadAsync();
                await WaitUntilAsync(
                    () => reopenedWindow.IsVisible &&
                        viewModel.IsAvailable &&
                        viewModel.SelectedContainer is not null,
                    "The reopened Docker window did not load.");

                approval.SetResult(true);
                await WaitUntilAsync(
                    () => !originalWindow.IsDeleteConfirmationOpen,
                    "The closed owner's delete confirmation did not finish.");

                Assert.AreEqual(0, actionCalls);
                Assert.IsTrue(reopenedWindow.IsVisible);
            }
            finally
            {
                approval.TrySetResult(false);
                reopenedWindow?.Close();
                originalWindow?.Close();
                viewModel.Dispose();
                Dispatcher.UIThread.RunJobs();
            }
        });
    }

    [TestMethod]
    public async Task TimedOutDelete_WithTargetStillListed_KeepsChildWindows()
    {
        await RunUiAsync(async () =>
        {
            UseCulture("en");
            var sessionId = Guid.NewGuid();
            var target = Container(
                'd',
                "backup-job",
                "exited",
                "alpine",
                string.Empty);
            var detailsCalls = 0;
            var logsCalls = 0;
            var viewModel = CreateViewModel(
                sessionId,
                12,
                (generation, _) => Task.FromResult(
                    new SshDockerListResult(
                        sessionId,
                        generation,
                        SshDockerListStatus.Available,
                        [target])),
                (generation, containerId, action, _) =>
                    Task.FromResult(
                        new SshDockerActionResult(
                            sessionId,
                            generation,
                            containerId,
                            action,
                            SshDockerActionStatus.TimedOut)),
                (generation, containerId, _) =>
                {
                    detailsCalls++;
                    return Task.FromResult(
                        new SshDockerDetailsResult(
                            sessionId,
                            generation,
                            containerId,
                            SshDockerReadStatus.Available,
                            new SshDockerContainerDetails(
                                "root",
                                0,
                                "/backup",
                                [])));
                },
                (generation, containerId, _) =>
                {
                    logsCalls++;
                    return Task.FromResult(
                        new SshDockerLogsResult(
                            sessionId,
                            generation,
                            containerId,
                            SshDockerReadStatus.Available,
                            "line",
                            Truncated: false));
                });
            DockerWindow? window = null;
            try
            {
                viewModel.SyncSession(SshSessionState.Connected, 12);
                window = new DockerWindow(viewModel);
                window.Show();
                await window.LoadAsync();
                Dispatcher.UIThread.RunJobs();
                viewModel.SelectedKeys = [target.Id];
                Dispatcher.UIThread.RunJobs();

                await ClickButtonAsync(
                    window,
                    FindNamed<Arc.Button>(
                        window,
                        "DockerDetailsButton"));
                await ClickButtonAsync(
                    window,
                    FindNamed<Arc.Button>(
                        window,
                        "DockerLogsButton"));
                await WaitUntilAsync(
                    () => window.ChildWindows.Count == 2,
                    "The Docker child windows did not open.");

                await viewModel.RunContainerActionAsync(
                    viewModel.SelectedContainer!,
                    SshDockerContainerAction.Delete);
                await WaitUntilAsync(
                    () => detailsCalls == 2 && logsCalls == 2,
                    "The retained Docker child windows did not refresh.");

                Assert.AreEqual(2, window.ChildWindows.Count);
                Assert.AreEqual(target.Id, viewModel.SelectedContainer?.Id);
                Assert.AreEqual(
                    Strings.Get("DockerActionTimedOut"),
                    viewModel.ActionStatusText);
            }
            finally
            {
                window?.Close();
                viewModel.Dispose();
                Dispatcher.UIThread.RunJobs();
            }
        });
    }

    [TestMethod]
    public async Task ActionStatus_FollowsOnlineLanguageChange()
    {
        await RunUiAsync(async () =>
        {
            UseCulture("en");
            var sessionId = Guid.NewGuid();
            var target = Container(
                'e',
                "metrics",
                "exited",
                "prometheus",
                string.Empty);
            var viewModel = CreateViewModel(
                sessionId,
                13,
                (generation, _) => Task.FromResult(
                    new SshDockerListResult(
                        sessionId,
                        generation,
                        SshDockerListStatus.Available,
                        [target])),
                (generation, containerId, action, _) =>
                    Task.FromResult(
                        new SshDockerActionResult(
                            sessionId,
                            generation,
                            containerId,
                            action,
                            SshDockerActionStatus.Succeeded)));
            try
            {
                viewModel.SyncSession(SshSessionState.Connected, 13);
                await viewModel.OpenWindowAsync();
                await viewModel.RunContainerActionAsync(
                    viewModel.SelectedContainer!,
                    SshDockerContainerAction.Start);
                Assert.AreEqual(
                    Strings.Format(
                        "DockerActionStateMismatch",
                        Strings.Get("DockerStart"),
                        Strings.Get("DockerStopped")),
                    viewModel.ActionStatusText);

                Strings.UseCulture(
                    CultureInfo.GetCultureInfo("zh-Hans"));
                Dispatcher.UIThread.RunJobs();

                Assert.AreEqual(
                    Strings.Format(
                        "DockerActionStateMismatch",
                        Strings.Get("DockerStart"),
                        Strings.Get("DockerStopped")),
                    viewModel.ActionStatusText);
                Assert.AreEqual(
                    "启动已完成。当前状态为 已停止。",
                    viewModel.ActionStatusText);
            }
            finally
            {
                viewModel.Dispose();
                UseCulture("en");
            }
        });
    }

    private static SshDockerListViewModel CreateViewModel(
        Guid sessionId,
        long generation,
        Func<long, CancellationToken, Task<SshDockerListResult>>
            listContainers,
        Func<
            long,
            string,
            SshDockerContainerAction,
            CancellationToken,
            Task<SshDockerActionResult>>? actionRunner = null,
        Func<long, string, CancellationToken, Task<SshDockerDetailsResult>>?
            detailsLoader = null,
        Func<long, string, CancellationToken, Task<SshDockerLogsResult>>?
            logsLoader = null)
    {
        return new SshDockerListViewModel(
            sessionId,
            generation,
            "atlas-prod-01",
            listContainers,
            detailsLoader,
            logsLoader,
            actionRunner);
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

    private static T FindNamed<T>(Visual root, string name)
        where T : Control
    {
        return root.GetVisualDescendants()
            .OfType<T>()
            .SingleOrDefault(control => control.Name == name)
            ?? throw new AssertFailedException(
                $"The control '{name}' was not found.");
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
