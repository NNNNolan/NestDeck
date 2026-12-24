using System.Diagnostics;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.Core.Hosts;
using NestDeck.Data.Hosts;
using NestDeck.Services.Hosts;
using NestDeck.Resources;
using NestDeck.Styles;
using NestDeck.ViewModels.Launcher;
using NestDeck.Views.Launcher;
using TKCode.Arc;
using Arc = TKCode.Arc;

namespace NestDeck.UI.Tests;

[TestClass]
public sealed class QuickLauncherUiTests
{
    private string _testDirectory = null!;
    private SqliteHostStore _hostStore = null!;
    private UiMemorySecretStore _secretStore = null!;
    private HostLibraryService _service = null!;

    [TestInitialize]
    public void Initialize()
    {
        Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
        _testDirectory = Path.Combine(
            Path.GetTempPath(),
            "NestDeck.UI.Tests",
            Guid.NewGuid().ToString("N"));
        _hostStore = new SqliteHostStore(Path.Combine(_testDirectory, "remote.db"));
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
    public async Task Search_ReusesMatchesAndScrollsToUnrealizedResult()
    {
        for (var index = 0; index < 80; index++)
        {
            await CreateHostAsync($"node-{index:D2}", $"node-{index}.test");
        }

        await RunUiAsync(async () =>
        {
            Palette.Apply(dark: true);
            var model = new QuickLauncherViewModel(_service);
            var window = new QuickLauncherWindow(model);
            try
            {
                window.Show();
                await WaitUntilAsync(() => model.Results.Count == 80, "Hosts did not load.");
                var original = model.Results;
                var watch = Stopwatch.StartNew();
                foreach (var text in new[] { "n", "no", "nod", "node" })
                {
                    model.Query = text;
                    Dispatcher.UIThread.RunJobs();
                }

                Console.WriteLine($"4 launcher searches with layout: {watch.ElapsedMilliseconds} ms");
                Assert.AreSame(original, model.Results);
                var list = FindNamed<ItemsControl>(window, "ResultsList");
                Assert.IsNull(list.ContainerFromIndex(79));
                model.MoveSelection(-1);
                await WaitUntilAsync(() => list.ContainerFromIndex(79) is { IsEffectivelyVisible: true }, "Last match was not brought into view.");
                Assert.AreEqual("node-79", model.SelectedResult?.Name);
                model.Query = "node-0";
                Assert.AreEqual(10, model.Results.Count);
                Assert.AreSame(original[0], model.SelectedResult);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [TestMethod]
    public async Task EmptyLibrary_FocusesSearchShowsEmptyStateAndEscapeDismisses()
    {
        await RunUiAsync(async () =>
        {
            Palette.Apply(dark: false);
            var viewModel = new QuickLauncherViewModel(_service);
            var window = new QuickLauncherWindow(viewModel);
            try
            {
                window.Show();
                await WaitUntilAsync(
                    () => viewModel.IsLoaded && viewModel.ShowEmptyState,
                    "The empty launcher did not finish loading.");

                var search = FindNamed<SearchField>(window, "HostSearch");
                await WaitUntilAsync(
                    () => FocusIsWithin(window, search),
                    "The launcher search field did not receive focus.");
                Assert.AreEqual(
                    Strings.Get("QuickLauncherNoHosts"),
                    viewModel.EmptyTitle);

                window.KeyTextInput("missing");
                Dispatcher.UIThread.RunJobs();
                await WaitUntilAsync(
                    () => viewModel.Query == "missing",
                    "Typing did not reach the launcher search field.");

                PressKey(window, Key.Escape, PhysicalKey.Escape);
                await WaitUntilAsync(
                    () => !window.IsVisible,
                    "Escape did not dismiss the launcher.");
            }
            finally
            {
                if (window.IsVisible)
                {
                    window.Close();
                }
            }
        });
    }

    [TestMethod]
    public async Task RealDatabase_ShowsRecentHostFieldsSelectionAndRetainsQuery()
    {
        var older = await CreateHostAsync("Alpha", "192.0.2.10");
        var newer = await CreateHostAsync("Beta", "192.0.2.11");
        _ = await CreateHostAsync("Gamma", "192.0.2.12");
        _ = await _service.RecordSuccessfulConnectionAsync(
            older,
            new DateTimeOffset(2026, 1, 1, 8, 0, 0, TimeSpan.Zero));
        _ = await _service.RecordSuccessfulConnectionAsync(
            newer,
            new DateTimeOffset(2026, 1, 2, 8, 0, 0, TimeSpan.Zero));

        await RunUiAsync(async () =>
        {
            Palette.Apply(dark: false);
            var viewModel = new QuickLauncherViewModel(_service);
            var window = new QuickLauncherWindow(viewModel);
            try
            {
                window.Show();
                await WaitUntilAsync(
                    () => viewModel.IsLoaded && viewModel.Results.Count == 2,
                    "The recent hosts did not load.");

                Assert.AreEqual(Strings.Get("QuickLauncherRecentHeading"), viewModel.Heading);
                Assert.AreEqual(newer.Id, viewModel.SelectedResult?.HostId);
                var selectedRow = FindResultRow(window, newer.Id);
                await WaitUntilAsync(
                    () => selectedRow.Classes.Contains("selected"),
                    "The first result was not marked as selected.");
                Assert.IsTrue(HasVisibleText(selectedRow, "Beta"));
                Assert.IsTrue(HasVisibleText(selectedRow, "operator@192.0.2.11"));
                Assert.IsTrue(HasVisibleText(selectedRow, "Lab"));
                Assert.IsTrue(HasVisibleText(selectedRow, "SSH"));

                var search = FindNamed<SearchField>(window, "HostSearch");
                await WaitUntilAsync(
                    () => FocusIsWithin(window, search),
                    "The launcher search field did not receive focus.");
                window.KeyTextInput("gamma");
                Dispatcher.UIThread.RunJobs();
                await WaitUntilAsync(
                    () => viewModel.Results.Count == 1 &&
                          viewModel.SelectedResult?.Name == "Gamma",
                    "The launcher did not search the whole host library.");

                window.Activate();
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual("gamma", viewModel.Query);
                Assert.AreEqual("Gamma", viewModel.SelectedResult?.Name);

                viewModel.Query = "missing";
                await WaitUntilAsync(
                    () => viewModel.ShowEmptyState,
                    "No-match state was not shown.");
                Assert.AreEqual(Strings.Get("QuickLauncherNoMatches"), viewModel.EmptyTitle);
            }
            finally
            {
                if (window.IsVisible)
                {
                    window.Close();
                }
            }
        });
    }

    [TestMethod]
    public async Task ReopenedWindow_ReloadsHostsAndAllowsAnotherCommit()
    {
        _ = await CreateHostAsync("Alpha", "192.0.2.10");

        await RunUiAsync(async () =>
        {
            Palette.Apply(dark: false);
            var viewModel = new QuickLauncherViewModel(_service);
            var first = new QuickLauncherWindow(viewModel);
            var firstCommits = 0;
            first.HostCommitted += _ => firstCommits++;
            try
            {
                first.Show();
                await WaitUntilAsync(
                    () => viewModel.IsLoaded && viewModel.Results.Count == 1,
                    "The first launcher window did not load.");

                PressKey(first, Key.Enter, PhysicalKey.Enter);
                await WaitUntilAsync(
                    () => !first.IsVisible,
                    "The first launcher window did not close on commit.");
                Assert.AreEqual(1, firstCommits);
            }
            finally
            {
                if (first.IsVisible)
                {
                    first.Close();
                }
            }

            var beta = await CreateHostAsync("Beta", "192.0.2.11");
            viewModel.Query = "beta";
            var second = new QuickLauncherWindow(viewModel);
            Guid? committed = null;
            var secondCommits = 0;
            second.HostCommitted += hostId =>
            {
                secondCommits++;
                committed = hostId;
            };
            try
            {
                second.Show();
                await WaitUntilAsync(
                    () => viewModel.IsLoaded &&
                          viewModel.Results.Count == 1 &&
                          viewModel.SelectedResult?.HostId == beta.Id,
                    "The reopened launcher did not reload the host library.");

                PressKey(second, Key.Enter, PhysicalKey.Enter);
                await WaitUntilAsync(
                    () => !second.IsVisible,
                    "The reopened launcher window did not close on commit.");
                Assert.AreEqual(1, secondCommits);
                Assert.AreEqual(beta.Id, committed);
            }
            finally
            {
                if (second.IsVisible)
                {
                    second.Close();
                }
            }
        });
    }

    [TestMethod]
    public async Task ArrowKeysWrapAndSimulatedImePreeditDefersEnterCommit()
    {
        var alpha = await CreateHostAsync("Alpha", "192.0.2.10");
        var beta = await CreateHostAsync("Beta", "192.0.2.11");
        var gamma = await CreateHostAsync("Gamma", "192.0.2.12");

        await RunUiAsync(async () =>
        {
            Palette.Apply(dark: false);
            var viewModel = new QuickLauncherViewModel(_service);
            var window = new QuickLauncherWindow(viewModel);
            Guid? committed = null;
            var commits = 0;
            window.HostCommitted += hostId =>
            {
                commits++;
                committed = hostId;
            };

            try
            {
                window.Show();
                await WaitUntilAsync(
                    () => viewModel.IsLoaded && viewModel.Results.Count == 3,
                    "The launcher hosts did not load.");
                Assert.AreEqual(alpha.Id, viewModel.SelectedResult?.HostId);

                PressKey(window, Key.Down, PhysicalKey.ArrowDown);
                Assert.AreEqual(beta.Id, viewModel.SelectedResult?.HostId);
                PressKey(window, Key.Down, PhysicalKey.ArrowDown);
                Assert.AreEqual(gamma.Id, viewModel.SelectedResult?.HostId);
                PressKey(window, Key.Down, PhysicalKey.ArrowDown);
                Assert.AreEqual(alpha.Id, viewModel.SelectedResult?.HostId);
                PressKey(window, Key.Up, PhysicalKey.ArrowUp);
                Assert.AreEqual(gamma.Id, viewModel.SelectedResult?.HostId);

                var presenter = window
                    .GetVisualDescendants()
                    .OfType<TextPresenter>()
                    .First(presenter =>
                        presenter.FindAncestorOfType<SearchField>() is not null);
                presenter.PreeditText = "候";
                PressKey(window, Key.Enter, PhysicalKey.Enter);
                Dispatcher.UIThread.RunJobs();

                Assert.IsTrue(window.IsVisible);
                Assert.AreEqual(0, commits);

                presenter.PreeditText = null;
                PressKey(window, Key.Enter, PhysicalKey.Enter);
                await WaitUntilAsync(
                    () => !window.IsVisible,
                    "Enter did not close the launcher after simulated preedit ended.");

                Assert.AreEqual(1, commits);
                Assert.AreEqual(gamma.Id, committed);
            }
            finally
            {
                if (window.IsVisible)
                {
                    window.Close();
                }
            }
        });
    }

    [TestMethod]
    public async Task RdpResult_CommitsWithoutUnavailableNotice()
    {
        var rdp = await CreateHostAsync(
            "Windows QA",
            "198.51.100.32",
            ConnectionProtocol.Rdp);

        await RunUiAsync(async () =>
        {
            Palette.Apply(dark: false);
            var viewModel = new QuickLauncherViewModel(_service);
            var window = new QuickLauncherWindow(viewModel);
            Guid? committed = null;
            window.HostCommitted += hostId => committed = hostId;
            try
            {
                window.Show();
                await WaitUntilAsync(
                    () => viewModel.IsLoaded &&
                          viewModel.SelectedResult?.HostId == rdp.Id,
                    "The RDP result did not load.");

                PressKey(window, Key.Enter, PhysicalKey.Enter);
                await WaitUntilAsync(
                    () => !window.IsVisible && committed == rdp.Id,
                    "The RDP result was not committed.");
                Assert.IsFalse(viewModel.HasNotice);
            }
            finally
            {
                if (window.IsVisible)
                {
                    window.Close();
                }
            }
        });
    }

    [TestMethod]
    public async Task ClickingSshResult_UsesSingleCommitAfterClosing()
    {
        var ssh = await CreateHostAsync("Atlas", "192.0.2.10");

        await RunUiAsync(async () =>
        {
            Palette.Apply(dark: false);
            var viewModel = new QuickLauncherViewModel(_service);
            var window = new QuickLauncherWindow(viewModel);
            Guid? committed = null;
            var commits = 0;
            var closedBeforeCommit = false;
            window.HostCommitted += hostId =>
            {
                commits++;
                committed = hostId;
                closedBeforeCommit = !window.IsVisible;
            };

            try
            {
                window.Show();
                await WaitUntilAsync(
                    () => viewModel.IsLoaded && viewModel.Results.Count == 1,
                    "The SSH result did not load.");
                var row = FindResultRow(window, ssh.Id);
                row.BringIntoView();
                Dispatcher.UIThread.RunJobs();
                var point = row.TranslatePoint(
                    new Point(row.Bounds.Width / 2, row.Bounds.Height / 2),
                    window);
                Assert.IsNotNull(point);

                window.MouseDown(point.Value, MouseButton.Left, RawInputModifiers.None);
                window.MouseUp(point.Value, MouseButton.Left, RawInputModifiers.None);
                await WaitUntilAsync(
                    () => !window.IsVisible,
                    "Clicking the SSH result did not close the launcher.");

                Assert.AreEqual(1, commits);
                Assert.AreEqual(ssh.Id, committed);
                Assert.IsTrue(closedBeforeCommit);
            }
            finally
            {
                if (window.IsVisible)
                {
                    window.Close();
                }
            }
        });
    }

    [TestMethod]
    public async Task Screenshots_RecentAndLightDarkSearchStates()
    {
        Strings.UseCulture(CultureInfo.GetCultureInfo("zh-Hans"));
        try
        {
            var build = await CreateHostAsync("构建服务器", "10.20.0.15");
            var design = await CreateHostAsync("设计工作站", "10.20.0.26");
            _ = await CreateHostAsync("发布网关", "10.20.0.31");
            var desktop = await CreateHostAsync(
                "图形工作站",
                "10.20.0.44",
                ConnectionProtocol.Rdp);
            _ = await _service.RecordSuccessfulConnectionAsync(
                build,
                new DateTimeOffset(2026, 1, 1, 8, 0, 0, TimeSpan.Zero));
            _ = await _service.RecordSuccessfulConnectionAsync(
                design,
                new DateTimeOffset(2026, 1, 2, 8, 0, 0, TimeSpan.Zero));
            _ = await _service.RecordSuccessfulConnectionAsync(
                desktop,
                new DateTimeOffset(2025, 12, 31, 8, 0, 0, TimeSpan.Zero));

            await RunUiAsync(async () =>
            {
                Palette.Apply(dark: false);
                var viewModel = new QuickLauncherViewModel(_service);
                var window = new QuickLauncherWindow(viewModel);
                try
                {
                    window.Show();
                    await WaitUntilAsync(
                        () => viewModel.IsLoaded &&
                              viewModel.Results.Count == 3 &&
                              viewModel.SelectedResult?.Name == "设计工作站",
                        "The recent hosts did not load for screenshots.");
                    CaptureScreenshot(window, "quick-launcher-light.png");

                    viewModel.Query = "设计";
                    await WaitUntilAsync(
                        () => viewModel.Results.Count == 1 &&
                              viewModel.SelectedResult?.Name == "设计工作站",
                        "The launcher search state did not render.");
                    CaptureScreenshot(window, "quick-launcher-search-light.png");

                    Palette.Apply(dark: true);
                    await WaitUntilAsync(
                        () => viewModel.Results.Count == 1,
                        "The dark launcher search state did not render.");
                    CaptureScreenshot(window, "quick-launcher-search-dark.png");

                    viewModel.Query = string.Empty;
                    await WaitUntilAsync(
                        () => viewModel.Results.Count == 3 &&
                              viewModel.SelectedResult?.Name == "设计工作站",
                        "The dark recent state did not render.");
                    CaptureScreenshot(window, "quick-launcher-dark.png");
                }
                finally
                {
                    if (window.IsVisible)
                    {
                        window.Close();
                    }
                }
            });
        }
        finally
        {
            Palette.Apply(dark: false);
            Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
        }
    }

    private async Task<HostProfile> CreateHostAsync(
        string name,
        string address,
        ConnectionProtocol protocol = ConnectionProtocol.Ssh)
    {
        return await _service.CreateAsync(new HostProfile
        {
            Name = name,
            Address = address,
            Port = HostProfileRules.GetDefaultPort(protocol),
            Username = "operator",
            Protocol = protocol,
            GroupPath = "Lab",
            Tags = ["launcher"],
            Notes = string.Empty
        });
    }

    private static void PressKey(Window window, Key key, PhysicalKey physicalKey)
    {
        window.KeyPress(
            key,
            RawInputModifiers.None,
            physicalKey,
            string.Empty);
        if (window.IsVisible)
        {
            window.KeyRelease(
                key,
                RawInputModifiers.None,
                physicalKey,
                string.Empty);
            Dispatcher.UIThread.RunJobs();
        }
    }

    private static T FindNamed<T>(Window window, string name)
        where T : Control
    {
        return window
            .GetVisualDescendants()
            .OfType<T>()
            .Single(control => control.Name == name);
    }

    private static Arc.Button FindResultRow(Window window, Guid hostId)
    {
        return window
            .GetVisualDescendants()
            .OfType<Arc.Button>()
            .Single(button =>
                button.Classes.Contains("launcher-result") &&
                button.DataContext is LauncherHostItemViewModel item &&
                item.HostId == hostId);
    }

    private static bool FocusIsWithin(Window window, Visual root)
    {
        var focused = window.FocusManager?.GetFocusedElement() as Visual;
        return focused is not null &&
               (ReferenceEquals(focused, root) ||
                root.GetVisualDescendants()
                    .Any(descendant => ReferenceEquals(descendant, focused)));
    }

    private static bool HasVisibleText(Visual root, string text)
    {
        return root
            .GetVisualDescendants()
            .OfType<TextBlock>()
            .Any(block => block.IsEffectivelyVisible && block.Text == text);
    }

    private static void CaptureScreenshot(Window window, string fileName)
    {
        Dispatcher.UIThread.RunJobs();
        using var frame = window.CaptureRenderedFrame();
        if (frame is null)
        {
            Assert.Fail($"No rendered frame was captured for {fileName}.");
            return;
        }

        Assert.AreEqual(610, frame.PixelSize.Width, $"{fileName} width");
        Assert.IsTrue(frame.PixelSize.Height > 0, $"{fileName} height");
        var directory = Path.Combine(
            FindRepositoryRoot(),
            "artifacts",
            "ui-snapshots");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, fileName);
        frame.Save(path);
        Assert.IsTrue(
            new FileInfo(path).Length > 1024,
            $"{fileName} should contain rendered content.");
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "NestDeck.slnx")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException("The repository root was not found.");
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

    private static Task RunUiAsync(Func<Task> action)
    {
        return UiTestRunner.RunAsync(action);
    }
}
