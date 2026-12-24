using System.Diagnostics;
using System.Globalization;
using System.Text;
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
using NestDeck.Core.Hosts;
using NestDeck.Services.Hosts;
using NestDeck.Services.Sessions;
using NestDeck.Models.Sessions;
using NestDeck.Resources;
using NestDeck.Styles;
using NestDeck.ViewModels.Sessions;
using NestDeck.ViewModels.Workspace;
using NestDeck.Views.Sessions;
using NestDeck.Views.Workspace;
using Arc = TKCode.Arc;

namespace NestDeck.UI.Tests;

[TestClass]
public sealed class DockerListUiTests
{
    private static readonly TimeSpan WaitTimeout =
        TimeSpan.FromSeconds(5);

    [TestMethod]
    public async Task AvailableResult_MapsRowsCountsAndStates()
    {
        await RunUiAsync(async () =>
        {
            UseCulture("en");
            var sessionId = Guid.NewGuid();
            var viewModel = CreateViewModel(
                sessionId,
                7,
                (_, _) => Task.FromResult(new SshDockerListResult(
                    sessionId,
                    7,
                    SshDockerListStatus.Available,
                    [
                        Container("edge", "running", "nginx", "0.0.0.0:8080->80/tcp"),
                        Container("worker", "exited", "alpine", ""),
                        Container("cache", "paused", "redis", "6379->6379/tcp"),
                        Container("metrics", "restarting", "prometheus", "9090->9090/tcp"),
                        Container("queued", "created", "busybox", ""),
                        Container("gone", "dead", "alpine", ""),
                        Container("custom", "unhealthy", "example", ""),
                        Container("pod-init", "initialized", "alpine", ""),
                        Container("pod-stop", "stopped", "alpine", ""),
                        Container("pod-wait", "stopping", "alpine", ""),
                    ])));
            try
            {
                viewModel.SyncSession(
                    SshSessionState.Connected,
                    7);

                await viewModel.OpenWindowAsync();

                Assert.IsTrue(viewModel.IsAvailable);
                Assert.IsFalse(viewModel.IsLoading);
                Assert.IsFalse(viewModel.IsStatusVisible);
                Assert.AreEqual(10, viewModel.Containers.Count);
                Assert.AreEqual("10 containers", viewModel.ContainerCountText);
                Assert.AreEqual("1 running", viewModel.RunningCountText);
                Assert.AreEqual("5 stopped", viewModel.StoppedCountText);
                Assert.AreEqual("Stopping", viewModel.Containers[9].StateText);
                Assert.AreEqual(
                    "Running",
                    viewModel.Containers[0].StateText);
                Assert.AreEqual(
                    "Stopped",
                    viewModel.Containers[1].StateText);
                Assert.AreEqual(
                    "Paused",
                    viewModel.Containers[2].StateText);
                Assert.AreEqual(
                    "Restarting",
                    viewModel.Containers[3].StateText);
                Assert.AreEqual(
                    "Stopped",
                    viewModel.Containers[4].StateText);
                Assert.AreEqual(
                    "Stopped",
                    viewModel.Containers[5].StateText);
                Assert.AreEqual(
                    "unhealthy",
                    viewModel.Containers[6].StateText);
                Assert.AreEqual(
                    DockerContainerDisplayState.Other,
                    viewModel.Containers[6].DisplayState);
                Assert.AreEqual(
                    "Not mapped",
                    viewModel.Containers[1].PortsText);
                Assert.AreEqual(
                    "0.0.0.0:8080->80/tcp",
                    viewModel.Containers[0].Ports);
                Assert.AreEqual(
                    "0.0.0.0:8080 → 80/tcp",
                    viewModel.Containers[0].PortsText);
                CollectionAssert.AreEqual(
                    new object[] { viewModel.Containers[0].Id },
                    viewModel.SelectedKeys.ToArray());
            }
            finally
            {
                viewModel.Dispose();
            }
        });
    }

    [TestMethod]
    public async Task RuntimeStatuses_UseOnlyLocalizedMessages()
    {
        await RunUiAsync(async () =>
        {
            UseCulture("en");
            var cases = new[]
            {
                (SshDockerListStatus.SessionUnavailable, "DockerSessionUnavailable"),
                (SshDockerListStatus.Unsupported, "DockerUnsupported"),
                (SshDockerListStatus.DockerUnavailable, "DockerUnavailable"),
                (SshDockerListStatus.PermissionDenied, "DockerPermissionDenied"),
                (SshDockerListStatus.TimedOut, "DockerTimedOut"),
                (SshDockerListStatus.MalformedOutput, "DockerMalformedOutput"),
                (SshDockerListStatus.Failed, "DockerFailed"),
            };

            foreach (var (status, resourceKey) in cases)
            {
                var sessionId = Guid.NewGuid();
                var viewModel = CreateViewModel(
                    sessionId,
                    1,
                    (_, _) => Task.FromResult(
                        new SshDockerListResult(
                            sessionId,
                            1,
                            status,
                            [])));
                try
                {
                    viewModel.SyncSession(
                        SshSessionState.Connected,
                        1);

                    await viewModel.OpenWindowAsync();

                    Assert.IsFalse(viewModel.IsAvailable);
                    Assert.IsFalse(viewModel.IsLoading);
                    Assert.IsTrue(viewModel.IsStatusVisible);
                    Assert.AreEqual(
                        Strings.Get(resourceKey),
                        viewModel.StatusText);
                    Assert.AreEqual(0, viewModel.Containers.Count);
                }
                finally
                {
                    viewModel.Dispose();
                }
            }
        });
    }

    [TestMethod]
    public async Task UnexpectedFailure_DoesNotExposeRemoteText()
    {
        await RunUiAsync(async () =>
        {
            UseCulture("en");
            var sessionId = Guid.NewGuid();
            var viewModel = CreateViewModel(
                sessionId,
                1,
                (_, _) => Task.FromException<SshDockerListResult>(
                    new InvalidOperationException(
                        "permission denied in remote stderr")));
            try
            {
                viewModel.SyncSession(
                    SshSessionState.Connected,
                    1);

                await viewModel.OpenWindowAsync();

                Assert.AreEqual(
                    Strings.Get("DockerFailed"),
                    viewModel.StatusText);
                Assert.IsFalse(viewModel.StatusText.Contains(
                    "permission denied",
                    StringComparison.OrdinalIgnoreCase));
                Assert.AreEqual(0, viewModel.Containers.Count);
            }
            finally
            {
                viewModel.Dispose();
            }
        });
    }

    [TestMethod]
    public async Task Reconnect_DropsLateResultFromPreviousGeneration()
    {
        await RunUiAsync(async () =>
        {
            UseCulture("en");
            var sessionId = Guid.NewGuid();
            var firstResult =
                new TaskCompletionSource<SshDockerListResult>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
            var firstStarted =
                new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously);
            var calls = 0;
            var generations = new List<long>();
            var viewModel = CreateViewModel(
                sessionId,
                10,
                (generation, _) =>
                {
                    lock (generations)
                    {
                        calls++;
                        generations.Add(generation);
                    }

                    if (calls == 1)
                    {
                        firstStarted.TrySetResult();
                        return firstResult.Task;
                    }

                    return Task.FromResult(
                        new SshDockerListResult(
                            sessionId,
                            generation,
                            SshDockerListStatus.Available,
                            [
                                Container(
                                    "replacement",
                                    "running",
                                    "nginx:new",
                                    "8080->80/tcp"),
                            ]));
                });
            try
            {
                viewModel.SyncSession(
                    SshSessionState.Connected,
                    10);
                var opening = viewModel.OpenWindowAsync();
                await firstStarted.Task.WaitAsync(WaitTimeout);

                viewModel.SyncSession(
                    SshSessionState.Connected,
                    11);
                await WaitUntilAsync(
                    () => viewModel.IsAvailable &&
                        viewModel.Containers.Any(
                            row => row.Name == "replacement"),
                    "The newer generation did not replace the list.");

                firstResult.SetResult(
                    new SshDockerListResult(
                        sessionId,
                        10,
                        SshDockerListStatus.Available,
                        [
                            Container(
                                "stale",
                                "running",
                                "old:image",
                                "80->80/tcp"),
                        ]));
                await opening.WaitAsync(WaitTimeout);

                Assert.AreEqual(1, viewModel.Containers.Count);
                Assert.AreEqual(
                    "replacement",
                    viewModel.Containers[0].Name);
                CollectionAssert.AreEqual(
                    new long[] { 10, 11 },
                    generations.ToArray());
            }
            finally
            {
                viewModel.Dispose();
            }
        });
    }

    [TestMethod]
    public async Task CloseWindow_IgnoresUncooperativeLateResult()
    {
        await RunUiAsync(async () =>
        {
            UseCulture("en");
            var sessionId = Guid.NewGuid();
            var firstResult =
                new TaskCompletionSource<SshDockerListResult>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
            var secondResult =
                new TaskCompletionSource<SshDockerListResult>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
            var firstStarted =
                new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously);
            var secondStarted =
                new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously);
            var calls = 0;
            var viewModel = CreateViewModel(
                sessionId,
                20,
                (_, _) =>
                {
                    calls++;
                    if (calls == 1)
                    {
                        firstStarted.TrySetResult();
                        return firstResult.Task;
                    }

                    secondStarted.TrySetResult();
                    return secondResult.Task;
                });
            try
            {
                viewModel.SyncSession(
                    SshSessionState.Connected,
                    20);
                var opening = viewModel.OpenWindowAsync();
                await firstStarted.Task.WaitAsync(WaitTimeout);
                var status = viewModel.StatusText;
                var isLoading = viewModel.IsLoading;
                var isAvailable = viewModel.IsAvailable;

                viewModel.CloseWindow();
                firstResult.SetResult(
                    new SshDockerListResult(
                        sessionId,
                        20,
                        SshDockerListStatus.Available,
                        [
                            Container(
                                "late",
                                "running",
                                "nginx",
                                ""),
                        ]));
                await opening.WaitAsync(WaitTimeout);

                Assert.AreEqual(0, viewModel.Containers.Count);
                Assert.AreEqual(status, viewModel.StatusText);
                Assert.AreEqual(isLoading, viewModel.IsLoading);
                Assert.AreEqual(isAvailable, viewModel.IsAvailable);

                var reopened = viewModel.OpenWindowAsync();
                await secondStarted.Task.WaitAsync(WaitTimeout);
                secondResult.SetResult(
                    new SshDockerListResult(
                        sessionId,
                        20,
                        SshDockerListStatus.Available,
                        [
                            Container(
                                "fresh",
                                "running",
                                "nginx",
                                ""),
                        ]));
                await reopened.WaitAsync(WaitTimeout);

                Assert.AreEqual(1, viewModel.Containers.Count);
                Assert.AreEqual(
                    "fresh",
                    viewModel.Containers[0].Name);
            }
            finally
            {
                viewModel.Dispose();
            }
        });
    }

    [DataTestMethod]
    [DataRow(SshDockerListStatus.Available, true)]
    [DataRow(SshDockerListStatus.Failed, false)]
    public async Task EmptyList_IsShownOnlyForAvailableResult(
        SshDockerListStatus status,
        bool available)
    {
        await RunUiAsync(async () =>
        {
            UseCulture("en");
            var sessionId = Guid.NewGuid();
            var viewModel = CreateViewModel(
                sessionId,
                1,
                (_, _) => Task.FromResult(
                    new SshDockerListResult(
                        sessionId,
                        1,
                        status,
                        [])));
            var window = new DockerWindow(viewModel);
            try
            {
                viewModel.SyncSession(
                    SshSessionState.Connected,
                    1);
                window.Show();
                await window.LoadAsync();
                Dispatcher.UIThread.RunJobs();

                var table = window.GetControl<Arc.TreeTable>(
                    "DockerTable");
                Assert.AreEqual(
                    available,
                    window.GetControl<Arc.ScrollArea>(
                        "DockerTableScroll").IsVisible);
                Assert.AreEqual(
                    available,
                    window.GetControl<TextBlock>(
                        "DockerContainerCount").IsVisible);
                Assert.AreEqual(
                    Strings.Get("DockerEmpty"),
                    table.EmptyMessage);
                Assert.AreEqual(
                    available,
                    ReferenceEquals(TopLevel.GetTopLevel(table), window));
                Assert.AreEqual(0, viewModel.Containers.Count);
                Assert.AreEqual(available, viewModel.IsAvailable);
                Assert.AreEqual(!available, viewModel.IsStatusVisible);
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
    public async Task MismatchedSessionOrGeneration_IsRejected()
    {
        await RunUiAsync(async () =>
        {
            UseCulture("en");
            var sessionId = Guid.NewGuid();
            var wrongSession = CreateViewModel(
                sessionId,
                1,
                (_, _) => Task.FromResult(
                    new SshDockerListResult(
                        Guid.NewGuid(),
                        1,
                        SshDockerListStatus.Available,
                        [Container("wrong", "running", "nginx", "")])));
            var wrongGeneration = CreateViewModel(
                sessionId,
                2,
                (_, _) => Task.FromResult(
                    new SshDockerListResult(
                        sessionId,
                        1,
                        SshDockerListStatus.Available,
                        [Container("wrong", "running", "nginx", "")])));
            try
            {
                wrongSession.SyncSession(
                    SshSessionState.Connected,
                    1);
                wrongGeneration.SyncSession(
                    SshSessionState.Connected,
                    2);

                await wrongSession.OpenWindowAsync();
                await wrongGeneration.OpenWindowAsync();

                Assert.AreEqual(
                    Strings.Get("DockerFailed"),
                    wrongSession.StatusText);
                Assert.AreEqual(
                    Strings.Get("DockerFailed"),
                    wrongGeneration.StatusText);
                Assert.AreEqual(0, wrongSession.Containers.Count);
                Assert.AreEqual(0, wrongGeneration.Containers.Count);
            }
            finally
            {
                wrongSession.Dispose();
                wrongGeneration.Dispose();
            }
        });
    }

    [DataTestMethod]
    [DataRow(false, "light")]
    [DataRow(true, "dark")]
    public async Task DockerWindow_RendersArcLayoutAndScreenshots(
        bool dark,
        string theme)
    {
        var screenshotDirectory =
            GetScreenshotDirectory("r06-docker-list");
        Directory.CreateDirectory(screenshotDirectory);

        await RunUiAsync(async () =>
        {
            UseCulture("zh-Hans");
            Palette.Apply(dark);
            var sessionId = Guid.NewGuid();
            var viewModel = CreateViewModel(
                sessionId,
                1,
                (_, _) => Task.FromResult(
                    new SshDockerListResult(
                        sessionId,
                        1,
                        SshDockerListStatus.Available,
                        PrototypeContainers())));
            var window = new DockerWindow(viewModel);
            try
            {
                viewModel.SyncSession(
                    SshSessionState.Connected,
                    1);
                window.Show();
                await window.LoadAsync();
                await WaitUntilAsync(
                    () => window.FindControl<Arc.TreeTable>(
                              "DockerTable") is { Bounds.Width: > 0 },
                    "The Docker table did not render.");

                Assert.AreEqual(1160d, window.Width, 0.01);
                Assert.AreEqual(720d, window.Height, 0.01);
                Assert.AreEqual(680d, window.MinWidth, 0.01);
                Assert.AreEqual(345d, window.MinHeight, 0.01);
                Assert.AreEqual(
                    Strings.Format("DockerWindowTitle", "atlas-prod-01"),
                    window.Title);
                Assert.AreEqual(
                    Strings.Format("DockerWindowTitle", "atlas-prod-01"),
                    FindNamed<Arc.TitleBar>(
                        window,
                        "DockerTitleBar").Title);
                Assert.AreEqual(
                    new Thickness(14, 10, 14, 0),
                    FindNamed<Grid>(
                        window,
                        "DockerBody").Margin);

                var table = window.GetControl<Arc.TreeTable>(
                    "DockerTable");
                Assert.AreEqual(6, table.Columns.Count);
                Assert.AreEqual(
                    1.25,
                    table.Columns[0].Width.Value,
                    0.01);
                Assert.AreEqual(
                    GridUnitType.Star,
                    table.Columns[0].Width.GridUnitType);
                Assert.AreEqual(
                    95,
                    table.Columns[1].Width.Value,
                    0.01);
                Assert.AreEqual(
                    GridUnitType.Pixel,
                    table.Columns[1].Width.GridUnitType);
                Assert.AreEqual(
                    1.55,
                    table.Columns[2].Width.Value,
                    0.01);
                Assert.AreEqual(
                    GridUnitType.Star,
                    table.Columns[2].Width.GridUnitType);
                Assert.AreEqual(
                    1.1,
                    table.Columns[3].Width.Value,
                    0.01);
                Assert.AreEqual(
                    GridUnitType.Star,
                    table.Columns[3].Width.GridUnitType);
                Assert.IsFalse(table.IsStriped);
                Assert.IsNotNull(table.ItemsSource);
                Assert.AreEqual(
                    5,
                    table.ItemsSource!.Cast<object>().Count());
                Assert.IsTrue(HasText(window, "edge-proxy"));
                Assert.IsTrue(HasText(window, "backup-job"));
                Assert.IsTrue(HasText(window, "运行中"));
                Assert.IsTrue(HasText(window, "已停止"));

                Assert.AreEqual(
                    "5 个",
                    FindNamed<TextBlock>(
                        window,
                        "DockerContainerCount").Text);
                Assert.AreEqual(
                    "4 运行中",
                    FindNamed<Arc.Badge>(
                        window,
                        "DockerRunningCount").Content);
                Assert.AreEqual(
                    "1 已停止",
                    FindNamed<Arc.Badge>(
                        window,
                        "DockerStoppedCount").Content);
                Assert.IsFalse(
                    FindNamed<TextBlock>(
                        window,
                        "DockerStatus").IsVisible);

                var selectedKey = viewModel.Containers[2].Id;
                table.SelectedKeys = [selectedKey];
                Dispatcher.UIThread.RunJobs();
                CollectionAssert.AreEqual(
                    new object[] { selectedKey },
                    viewModel.SelectedKeys.ToArray());
                viewModel.SelectedKeys = [];
                Dispatcher.UIThread.RunJobs();
                Assert.IsFalse(viewModel.CanOpenDockerDetails);
                Assert.IsFalse(viewModel.CanOpenDockerLogs);

                AssertDisabledButton(
                    window,
                    "DockerEnterButton",
                    "DockerEnter",
                    Arc.ButtonVariant.Primary);
                AssertDisabledButton(
                    window,
                    "DockerDetailsButton",
                    "DockerDetails",
                    Arc.ButtonVariant.Secondary);
                AssertDisabledButton(
                    window,
                    "DockerLogsButton",
                    "DockerLogs",
                    Arc.ButtonVariant.Secondary);
                AssertDisabledButton(
                    window,
                    "DockerStartButton",
                    "DockerStart",
                    Arc.ButtonVariant.Secondary);
                AssertDisabledButton(
                    window,
                    "DockerStopButton",
                    "DockerStop",
                    Arc.ButtonVariant.Secondary);
                AssertDisabledButton(
                    window,
                    "DockerRestartButton",
                    "DockerRestart",
                    Arc.ButtonVariant.Secondary);
                AssertDisabledButton(
                    window,
                    "DockerDeleteButton",
                    "DockerDelete",
                    Arc.ButtonVariant.Danger);

                CaptureScreenshot(
                    window,
                    screenshotDirectory,
                    $"docker-list-{theme}.png",
                    1160,
                    720);

                window.Width = 680;
                window.Height = 345;
                await WaitUntilAsync(
                    () =>
                        Math.Abs(window.ClientSize.Width - 680) <= 0.5 &&
                        Math.Abs(window.ClientSize.Height - 345) <= 0.5,
                    "The Docker window did not reach its minimum size.");
                Dispatcher.UIThread.RunJobs();
                AssertButtonsInsideBody(window);
                CaptureScreenshot(
                    window,
                    screenshotDirectory,
                    $"docker-list-minimum-{theme}.png",
                    680,
                    345);
            }
            finally
            {
                window.Close();
                viewModel.Dispose();
                Dispatcher.UIThread.RunJobs();
                Palette.Apply(dark: false);
                UseCulture("en");
            }
        });
    }

    [DataTestMethod]
    [DataRow(false, "light")]
    [DataRow(true, "dark")]
    public async Task DockerWindow_ActionStatesAndScreenshots(
        bool dark,
        string theme)
    {
        var screenshotDirectory =
            GetScreenshotDirectory("r06-docker-lifecycle");
        Directory.CreateDirectory(screenshotDirectory);

        await RunUiAsync(async () =>
        {
            UseCulture("zh-Hans");
            Palette.Apply(dark);
            var sessionId = Guid.NewGuid();
            var running = Container(
                "edge-proxy",
                "running",
                "nginx:1.27-alpine",
                "8080->80/tcp");
            var stopped = Container(
                "backup-job",
                "exited",
                "alpine:3.22",
                string.Empty);
            var viewModel = new SshDockerListViewModel(
                sessionId,
                1,
                "atlas-prod-01",
                (_, _) => Task.FromResult(
                    new SshDockerListResult(
                        sessionId,
                        1,
                        SshDockerListStatus.Available,
                        [running, stopped])),
                (generation, containerId, _) => Task.FromResult(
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
                (generation, containerId, _) => Task.FromResult(
                    new SshDockerLogsResult(
                        sessionId,
                        generation,
                        containerId,
                        SshDockerReadStatus.Available,
                        string.Empty,
                        Truncated: false)),
                (generation, containerId, action, _) =>
                    Task.FromResult(
                        new SshDockerActionResult(
                            sessionId,
                            generation,
                            containerId,
                            action,
                            SshDockerActionStatus.Succeeded)));
            var window = new DockerWindow(viewModel);
            try
            {
                viewModel.SyncSession(
                    SshSessionState.Connected,
                    1);
                window.Show();
                await window.LoadAsync();
                await WaitUntilAsync(
                    () => window.FindControl<Arc.TreeTable>(
                              "DockerTable") is { Bounds.Width: > 0 },
                    "The Docker table did not render.");

                var table = window.GetControl<Arc.TreeTable>(
                    "DockerTable");
                Assert.AreEqual(running.Id, viewModel.SelectedContainer?.Id);
                AssertDisabledButton(
                    window,
                    "DockerEnterButton",
                    "DockerEnter",
                    Arc.ButtonVariant.Primary);
                AssertEnabledButton(
                    window,
                    "DockerDetailsButton",
                    "DockerDetails",
                    Arc.ButtonVariant.Secondary);
                AssertEnabledButton(
                    window,
                    "DockerLogsButton",
                    "DockerLogs",
                    Arc.ButtonVariant.Secondary);
                AssertDisabledButton(
                    window,
                    "DockerStartButton",
                    "DockerStart",
                    Arc.ButtonVariant.Secondary);
                AssertEnabledButton(
                    window,
                    "DockerStopButton",
                    "DockerStop",
                    Arc.ButtonVariant.Secondary);
                AssertEnabledButton(
                    window,
                    "DockerRestartButton",
                    "DockerRestart",
                    Arc.ButtonVariant.Secondary);
                AssertEnabledButton(
                    window,
                    "DockerDeleteButton",
                    "DockerDelete",
                    Arc.ButtonVariant.Danger);

                await WaitUntilAsync(
                    () => window
                        .GetVisualDescendants()
                        .OfType<Arc.WindowCaptionButtons>()
                        .Any(buttons =>
                            buttons.IsEffectivelyVisible),
                    "The Docker window caption buttons did not render.");
                var captionButtons = window
                    .GetVisualDescendants()
                    .OfType<Arc.WindowCaptionButtons>()
                    .Single(buttons =>
                        buttons.IsEffectivelyVisible);
                Assert.IsTrue(captionButtons.ShowCloseButton);
                Assert.IsTrue(captionButtons.IsEffectivelyVisible);
                Assert.IsTrue(captionButtons.IsEnabled);
                Assert.IsTrue(
                    FindNamed<Arc.TitleBar>(
                        window,
                        "DockerTitleBar").ShowCloseButton);

                CaptureScreenshot(
                    window,
                    screenshotDirectory,
                    $"docker-lifecycle-running-{theme}.png",
                    1160,
                    720);

                table.SelectedKeys = [stopped.Id];
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(stopped.Id, viewModel.SelectedContainer?.Id);
                AssertDisabledButton(
                    window,
                    "DockerEnterButton",
                    "DockerEnter",
                    Arc.ButtonVariant.Primary);
                AssertEnabledButton(
                    window,
                    "DockerDetailsButton",
                    "DockerDetails",
                    Arc.ButtonVariant.Secondary);
                AssertEnabledButton(
                    window,
                    "DockerLogsButton",
                    "DockerLogs",
                    Arc.ButtonVariant.Secondary);
                AssertEnabledButton(
                    window,
                    "DockerStartButton",
                    "DockerStart",
                    Arc.ButtonVariant.Secondary);
                AssertDisabledButton(
                    window,
                    "DockerStopButton",
                    "DockerStop",
                    Arc.ButtonVariant.Secondary);
                AssertDisabledButton(
                    window,
                    "DockerRestartButton",
                    "DockerRestart",
                    Arc.ButtonVariant.Secondary);
                AssertEnabledButton(
                    window,
                    "DockerDeleteButton",
                    "DockerDelete",
                    Arc.ButtonVariant.Danger);

                CaptureScreenshot(
                    window,
                    screenshotDirectory,
                    $"docker-lifecycle-stopped-{theme}.png",
                    1160,
                    720);

                window.Width = 680;
                window.Height = 345;
                await WaitUntilAsync(
                    () =>
                        Math.Abs(window.ClientSize.Width - 680) <= 0.5 &&
                        Math.Abs(window.ClientSize.Height - 345) <= 0.5,
                    "The Docker window did not reach its minimum size.");
                Dispatcher.UIThread.RunJobs();
                AssertButtonsInsideBody(window);
                CaptureScreenshot(
                    window,
                    screenshotDirectory,
                    $"docker-lifecycle-minimum-{theme}.png",
                    680,
                    345);
            }
            finally
            {
                window.Close();
                viewModel.Dispose();
                Dispatcher.UIThread.RunJobs();
                Palette.Apply(dark: false);
                UseCulture("en");
            }
        });
    }

    [DataTestMethod]
    [DataRow(false, "light")]
    [DataRow(true, "dark")]
    public async Task DockerWindow_DeleteConfirmationArcDialogScreenshots(
        bool dark,
        string theme)
    {
        var screenshotDirectory =
            GetScreenshotDirectory("r06-docker-lifecycle");
        Directory.CreateDirectory(screenshotDirectory);

        await RunUiAsync(async () =>
        {
            UseCulture("zh-Hans");
            Palette.Apply(dark);
            var sessionId = Guid.NewGuid();
            var target = Container(
                "backup-job",
                "exited",
                "alpine:3.22",
                string.Empty);
            var actionCalls = 0;
            var viewModel = new SshDockerListViewModel(
                sessionId,
                1,
                "atlas-prod-01",
                (_, _) => Task.FromResult(
                    new SshDockerListResult(
                        sessionId,
                        1,
                        SshDockerListStatus.Available,
                        [target])),
                detailsLoader: null,
                logsLoader: null,
                actionRunner: (generation, containerId, action, _) =>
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
            var window = new DockerWindow(viewModel);
            try
            {
                viewModel.SyncSession(
                    SshSessionState.Connected,
                    1);
                window.Show();
                await window.LoadAsync();
                await WaitUntilAsync(
                    () => window.FindControl<Arc.TreeTable>(
                              "DockerTable") is { Bounds.Width: > 0 },
                    "The Docker table did not render.");

                await ClickButtonAsync(
                    window,
                    FindNamed<Arc.Button>(
                        window,
                        "DockerDeleteButton"));
                await WaitUntilAsync(
                    () =>
                    {
                        Dispatcher.UIThread.RunJobs();
                        return FindVisibleDialog(window) is not null;
                    },
                    "The native Arc delete dialog did not open.");

                var dialog = FindVisibleDialog(window) ??
                    throw new AssertFailedException(
                        "The native Arc delete dialog was not found.");
                var cancel = dialog.GetVisualDescendants()
                    .OfType<Arc.Button>()
                    .SingleOrDefault(button =>
                        button.IsEffectivelyVisible &&
                        Equals(
                            button.Content,
                            Strings.Get("Cancel")))
                    ?? throw new AssertFailedException(
                        "The Arc delete dialog cancel button was not found.");
                Assert.AreEqual(
                    Strings.Format(
                        "DockerDeleteTitle",
                        target.Name),
                    dialog.Title);

                CaptureScreenshot(
                    window,
                    screenshotDirectory,
                    $"docker-delete-confirmation-{theme}.png",
                    1160,
                    720);

                window.Width = 680;
                window.Height = 345;
                await WaitUntilAsync(
                    () =>
                        Math.Abs(window.ClientSize.Width - 680) <= 0.5 &&
                        Math.Abs(window.ClientSize.Height - 345) <= 0.5,
                    "The Docker window did not reach its minimum size.");
                Dispatcher.UIThread.RunJobs();
                CaptureScreenshot(
                    window,
                    screenshotDirectory,
                    $"docker-delete-confirmation-minimum-{theme}.png",
                    680,
                    345);

                await ClickButtonAsync(window, cancel);
                await WaitUntilAsync(
                    () => FindVisibleDialog(window) is null,
                    "The native Arc delete dialog did not close.");
                Assert.AreEqual(0, actionCalls);
            }
            finally
            {
                window.Close();
                viewModel.Dispose();
                Dispatcher.UIThread.RunJobs();
                Palette.Apply(dark: false);
                UseCulture("en");
            }
        });
    }

    [DataTestMethod]
    [DataRow(false, "light")]
    [DataRow(true, "dark")]
    public async Task DockerWindow_UnavailableStateDisablesActionsAndScreenshots(
        bool dark,
        string theme)
    {
        var screenshotDirectory =
            GetScreenshotDirectory("r06-docker-lifecycle");
        Directory.CreateDirectory(screenshotDirectory);

        await RunUiAsync(async () =>
        {
            UseCulture("zh-Hans");
            Palette.Apply(dark);
            var sessionId = Guid.NewGuid();
            var viewModel = new SshDockerListViewModel(
                sessionId,
                1,
                "atlas-prod-01",
                (_, _) => Task.FromResult(
                    new SshDockerListResult(
                        sessionId,
                        1,
                        SshDockerListStatus.PermissionDenied,
                        [])),
                detailsLoader: null,
                logsLoader: null,
                actionRunner: (_, _, action, _) => Task.FromResult(
                    new SshDockerActionResult(
                        sessionId,
                        1,
                        new string('a', 64),
                        action,
                        SshDockerActionStatus.PermissionDenied)));
            var window = new DockerWindow(viewModel);
            try
            {
                viewModel.SyncSession(
                    SshSessionState.Connected,
                    1);
                window.Show();
                await window.LoadAsync();
                await WaitUntilAsync(
                    () => FindNamed<TextBlock>(
                        window,
                        "DockerStatus").IsVisible,
                    "The Docker unavailable status did not render.");

                Assert.IsFalse(
                    FindNamed<Arc.ScrollArea>(
                        window,
                        "DockerTableScroll").IsVisible);
                Assert.IsFalse(
                    FindNamed<TextBlock>(
                        window,
                        "DockerContainerCount").IsVisible);
                Assert.AreEqual(
                    Strings.Get("DockerPermissionDenied"),
                    viewModel.StatusText);
                AssertDisabledButton(
                    window,
                    "DockerEnterButton",
                    "DockerEnter",
                    Arc.ButtonVariant.Primary);
                AssertDisabledButton(
                    window,
                    "DockerDetailsButton",
                    "DockerDetails",
                    Arc.ButtonVariant.Secondary);
                AssertDisabledButton(
                    window,
                    "DockerLogsButton",
                    "DockerLogs",
                    Arc.ButtonVariant.Secondary);
                AssertDisabledButton(
                    window,
                    "DockerStartButton",
                    "DockerStart",
                    Arc.ButtonVariant.Secondary);
                AssertDisabledButton(
                    window,
                    "DockerStopButton",
                    "DockerStop",
                    Arc.ButtonVariant.Secondary);
                AssertDisabledButton(
                    window,
                    "DockerRestartButton",
                    "DockerRestart",
                    Arc.ButtonVariant.Secondary);
                AssertDisabledButton(
                    window,
                    "DockerDeleteButton",
                    "DockerDelete",
                    Arc.ButtonVariant.Danger);
                await WaitUntilAsync(
                    () => window
                        .GetVisualDescendants()
                        .OfType<Arc.WindowCaptionButtons>()
                        .Any(buttons =>
                            buttons.IsEffectivelyVisible),
                    "The Docker window caption buttons did not render.");
                var captionButtons = window
                    .GetVisualDescendants()
                    .OfType<Arc.WindowCaptionButtons>()
                    .Single(buttons =>
                        buttons.IsEffectivelyVisible);
                Assert.IsTrue(captionButtons.ShowCloseButton);
                Assert.IsTrue(captionButtons.IsEffectivelyVisible);
                Assert.IsTrue(captionButtons.IsEnabled);
                Assert.IsTrue(
                    FindNamed<Arc.TitleBar>(
                        window,
                        "DockerTitleBar").ShowCloseButton);

                CaptureScreenshot(
                    window,
                    screenshotDirectory,
                    $"docker-lifecycle-unavailable-{theme}.png",
                    1160,
                    720);

                window.Width = 680;
                window.Height = 345;
                await WaitUntilAsync(
                    () =>
                        Math.Abs(window.ClientSize.Width - 680) <= 0.5 &&
                        Math.Abs(window.ClientSize.Height - 345) <= 0.5,
                    "The Docker window did not reach its minimum size.");
                Dispatcher.UIThread.RunJobs();
                AssertButtonsInsideBody(window);
                CaptureScreenshot(
                    window,
                    screenshotDirectory,
                    $"docker-lifecycle-unavailable-minimum-{theme}.png",
                    680,
                    345);
            }
            finally
            {
                window.Close();
                viewModel.Dispose();
                Dispatcher.UIThread.RunJobs();
                Palette.Apply(dark: false);
                UseCulture("en");
            }
        });
    }

    [TestMethod]
    public async Task WorkspaceDockerButton_ReusesOneWindowAndKeepsTerminalWritable()
    {
        var testDirectory = Path.Combine(
            Path.GetTempPath(),
            "NestDeck.UI.Tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(testDirectory);
        var service = HostLibraryService.CreateDefault(
            Path.Combine(testDirectory, "remote.db"));
        try
        {
            await RunUiAsync(async () =>
            {
                UseCulture("en");
                var channel = new FakeSshTerminalChannel(
                    "operator@atlas:~$ ");
                var host = await service.CreateAsync(
                    CreateHost(
                        "atlas-prod-01",
                        "192.0.2.201"));
                var factory = new UiSshConnectionFactory();
                factory.EnqueueConnection(
                    new FakeSshSessionConnection(channel));
                var workspace = new WorkspaceViewModel(
                    service,
                    factory);
                var window = new WorkspaceWindow(workspace)
                {
                    Width = 1440,
                    Height = 900,
                };
                try
                {
                    window.Show();
                    Dispatcher.UIThread.RunJobs();
                    await workspace.ConnectHostAsync(host);
                    await WaitUntilAsync(
                        () => workspace.SelectedSession?.IsConnected == true,
                        "The SSH session did not connect.");

                    var dockerButton = FindNamed<Arc.Button>(
                        window,
                        "SessionDockerButton");
                    Assert.IsTrue(dockerButton.IsEnabled);
                    Assert.AreEqual(
                        Strings.Get("SessionDocker"),
                        AutomationProperties.GetName(dockerButton));

                    await ClickButtonAsync(window, dockerButton);
                    await WaitUntilAsync(
                        () => window.ActiveDockerWindow is
                        {
                            IsVisible: true
                        },
                        "The Docker window did not open.");
                    var docker = window.ActiveDockerWindow!;
                    Assert.AreSame(
                        workspace.SelectedSession!.Docker,
                        docker.ViewModel);

                    await window.OpenDockerWindowAsync();
                    Assert.AreSame(docker, window.ActiveDockerWindow);

                    var session = workspace.SelectedSession!;
                    var writes = channel.Writes.Count;
                    await session.SendTextInputAsync(
                        session.Panes[0],
                        "echo still-live");
                    Assert.AreEqual(writes + 1, channel.Writes.Count);
                    CollectionAssert.AreEqual(
                        Encoding.UTF8.GetBytes("echo still-live"),
                        channel.Writes[^1]);

                    workspace.IsSftpVisible = true;
                    Dispatcher.UIThread.RunJobs();
                    await WaitUntilAsync(
                        () => window.ActiveDockerWindow is null &&
                            !docker.IsVisible,
                        "Switching to SFTP did not close the Docker window.");

                    workspace.IsSftpVisible = false;
                    Dispatcher.UIThread.RunJobs();
                    await window.OpenDockerWindowAsync();
                    var reopened = window.ActiveDockerWindow!;
                    Assert.AreNotSame(docker, reopened);
                    Assert.AreSame(session.Docker, reopened.ViewModel);

                    var emptySession = new SshSessionTabViewModel(
                        CreateHost(
                            "second",
                            "192.0.2.202"),
                        factory);
                    workspace.AddSession(emptySession);
                    workspace.SelectedSession = emptySession;
                    Dispatcher.UIThread.RunJobs();
                    await WaitUntilAsync(
                        () => window.ActiveDockerWindow is null &&
                            !reopened.IsVisible,
                        "Changing tabs did not close the Docker window.");

                    await window.OpenDockerWindowAsync();
                    await WaitUntilAsync(
                        () => window.ActiveDockerWindow is not null,
                        "The second tab did not open its own Docker window.");
                    var second = window.ActiveDockerWindow!;
                    Assert.AreNotSame(reopened, second);
                    Assert.AreSame(emptySession.Docker, second.ViewModel);
                second.Close();
                await ClickButtonAsync(window, FindNamed<Arc.Button>(window, "WorkspaceToolsButton"));
                Dispatcher.UIThread.RunJobs();
                Assert.IsTrue(workspace.IsToolsVisible);
                Assert.IsFalse(workspace.IsHostLibraryVisible);
                Assert.IsFalse(workspace.IsSessionVisible);
                Assert.AreSame(session, workspace.ToolSession);
                Assert.IsTrue(FindNamed<Control>(window, "ToolsHost").IsEffectivelyVisible);
                Assert.IsFalse(FindNamed<Control>(window, "DockerConnectPrompt").IsEffectivelyVisible);
                CaptureScreenshot(window, GetScreenshotDirectory("r06-docker-list"), "tools.png", 1440, 900);
                workspace.ShowHostsCommand.Execute(null);
                Assert.IsTrue(workspace.IsHostLibraryVisible);
                Assert.IsFalse(workspace.IsToolsVisible);
                Assert.IsNull(workspace.ToolSession);
                }
                finally
                {
                    window.ActiveDockerWindow?.Close();
                    await workspace.DisposeAsync();
                    window.Close();
                    Dispatcher.UIThread.RunJobs();
                }
            });
        }
        finally
        {
            service.Dispose();
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(testDirectory))
            {
                Directory.Delete(testDirectory, recursive: true);
            }
        }
    }

    private static void AssertDisabledButton(
        Window window,
        string controlName,
        string resourceKey,
        Arc.ButtonVariant? variant)
    {
        var button = FindNamed<Arc.Button>(window, controlName);
        Assert.IsFalse(button.IsEnabled);
        if (variant is { } expected)
        {
            Assert.AreEqual(expected, button.Variant);
        }

        Assert.AreEqual(
            Strings.Get(resourceKey),
            AutomationProperties.GetName(button));
        Assert.AreEqual(
            Strings.Get(resourceKey),
            ToolTip.GetTip(button));
        Assert.IsTrue(button.Bounds.Width > 0.5);
        Assert.IsTrue(button.Bounds.Height > 0.5);
    }

    private static void AssertEnabledButton(
        Window window,
        string controlName,
        string resourceKey,
        Arc.ButtonVariant? variant)
    {
        var button = FindNamed<Arc.Button>(window, controlName);
        Assert.IsTrue(button.IsEnabled);
        if (variant is { } expected)
        {
            Assert.AreEqual(expected, button.Variant);
        }

        Assert.AreEqual(
            Strings.Get(resourceKey),
            AutomationProperties.GetName(button));
        Assert.AreEqual(
            Strings.Get(resourceKey),
            ToolTip.GetTip(button));
        Assert.IsTrue(button.Bounds.Width > 0.5);
        Assert.IsTrue(button.Bounds.Height > 0.5);
    }

    private static void AssertButtonsInsideBody(Window window)
    {
        var body = FindNamed<Grid>(window, "DockerBody");
        var bodyBounds = BoundsIn(body, window);
        foreach (var name in new[]
                 {
                     "DockerEnterButton",
                     "DockerDetailsButton",
                     "DockerLogsButton",
                     "DockerStartButton",
                     "DockerStopButton",
                     "DockerRestartButton",
                     "DockerDeleteButton",
                 })
        {
            var bounds = BoundsIn(
                FindNamed<Control>(window, name),
                window);
            Assert.IsTrue(
                bounds.Left >= bodyBounds.Left - 0.5 &&
                bounds.Top >= bodyBounds.Top - 0.5 &&
                bounds.Right <= bodyBounds.Right + 0.5 &&
                bounds.Bottom <= bodyBounds.Bottom + 0.5,
                $"{name} bounds {bounds} exceed {bodyBounds}.");
        }
    }

    private static Rect BoundsIn(Control control, Visual ancestor)
    {
        var origin = control.TranslatePoint(new Point(), ancestor)
            ?? throw new AssertFailedException(
                $"The control '{control.Name}' is not in the visual tree.");
        return new Rect(origin, control.Bounds.Size);
    }

    private static Arc.DialogSurface? FindVisibleDialog(Window window)
    {
        return window.GetVisualDescendants()
            .OfType<Arc.DialogSurface>()
            .SingleOrDefault(surface =>
                surface.IsEffectivelyVisible);
    }

    private static string GetScreenshotDirectory(string fallbackName)
    {
        var overrideDirectory =
            Environment.GetEnvironmentVariable(
                "REMOTE_UI_SCREENSHOT_DIR");
        return string.IsNullOrWhiteSpace(overrideDirectory)
            ? Path.Combine(
                FindRepositoryRoot(),
                "artifacts",
                "verify",
                fallbackName)
            : overrideDirectory;
    }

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
            Avalonia.Input.MouseButton.Left,
            Avalonia.Input.RawInputModifiers.None);
        window.MouseUp(
            point,
            Avalonia.Input.MouseButton.Left,
            Avalonia.Input.RawInputModifiers.None);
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

    private static SshDockerListViewModel CreateViewModel(
        Guid sessionId,
        long generation,
        Func<long, CancellationToken, Task<SshDockerListResult>>
            loader)
    {
        return new SshDockerListViewModel(
            sessionId,
            generation,
            "atlas-prod-01",
            loader);
    }

    private static SshDockerContainer Container(
        string name,
        string state,
        string image,
        string ports)
    {
        return new SshDockerContainer(
            $"{name}-id",
            name,
            state,
            image,
            ports,
            string.Equals(
                state,
                "running",
                StringComparison.OrdinalIgnoreCase));
    }

    private static SshDockerContainer[] PrototypeContainers() =>
    [
        Container(
            "edge-proxy",
            "running",
            "nginx:1.27-alpine",
            "8080->80/tcp"),
        Container(
            "atlas-api",
            "running",
            "atlas/api:2.8.1",
            "8081->8080/tcp"),
        Container(
            "cache-main",
            "running",
            "redis:7.4-alpine",
            "6379->6379/tcp"),
        Container(
            "metrics",
            "running",
            "prom/prometheus:v3.0.0",
            "9090->9090/tcp"),
        Container(
            "backup-job",
            "exited",
            "alpine:3.22",
            ""),
    ];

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
