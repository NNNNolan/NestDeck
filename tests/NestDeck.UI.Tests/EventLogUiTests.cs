using System.Diagnostics;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.Core.Connections;
using NestDeck.Core.Events;
using NestDeck.Core.Files;
using NestDeck.Core.Hosts;
using NestDeck.Data.Hosts;
using NestDeck.Services.Hosts;
using NestDeck.Sftp;
using NestDeck.Models.EventLogs;
using NestDeck.Resources;
using NestDeck.Styles;
using NestDeck.ViewModels.EventLogs;
using NestDeck.ViewModels.Sftp;
using NestDeck.ViewModels.Workspace;
using NestDeck.Views.EventLogs;
using NestDeck.Views.Workspace;
using Arc = TKCode.Arc;
using EventLogEntry = NestDeck.Core.Events.EventLogEntry;

namespace NestDeck.UI.Tests;

[TestClass]
public sealed class EventLogUiTests
{
    private const double PrototypeWidth = 1440;
    private const double PrototypeHeight = 900;
    private const double MinimumWidth = 900;
    private const double MinimumHeight = 600;

    private static readonly TimeZoneInfo UtcPlus8 =
        TimeZoneInfo.CreateCustomTimeZone(
            "EventLogTestUtcPlus8",
            TimeSpan.FromHours(8),
            "UTC+08",
            "UTC+08");

    private string _testDirectory = null!;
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

    [TestMethod]
    public async Task Activate_UsesLocalDayBoundsAndCombinesDateAndKeyword()
    {
        await RunUiAsync(async () =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("zh-Hans"));
            Palette.Apply(dark: false);
            var now = Utc(2026, 12, 6, 2, 0, 0);
            var clock = new MutableTimeProvider(now, UtcPlus8);
            var atlas = await CreateHostAsync("atlas-prod-01");
            var db = await CreateHostAsync("db-primary");
            var fake = new FakeEventLogService(
            [
                Entry(
                    1,
                    Utc(2026, 12, 5, 16, 0, 0),
                    EventProtocol.Ssh,
                    EventCategory.Connection,
                    EventStage.Succeeded,
                    atlas.Id),
                Entry(
                    2,
                    Utc(2026, 12, 6, 4, 0, 0),
                    EventProtocol.Sftp,
                    EventCategory.SftpTransfer,
                    EventStage.Cancelled,
                    atlas.Id),
                Entry(
                    3,
                    Utc(2026, 12, 6, 15, 59, 59),
                    EventProtocol.Rdp,
                    EventCategory.AiOperation,
                    EventStage.Denied,
                    db.Id,
                    EventFailureReason.Authentication),
                Entry(
                    4,
                    Utc(2026, 12, 5, 15, 59, 59),
                    EventProtocol.Sftp,
                    EventCategory.SftpTransfer,
                    EventStage.Failed,
                    atlas.Id,
                    EventFailureReason.Timeout),
                Entry(
                    5,
                    Utc(2026, 12, 6, 16, 0, 0),
                    EventProtocol.Ssh,
                    EventCategory.Authentication,
                    EventStage.Failed,
                    db.Id,
                    EventFailureReason.Authentication),
            ]);
            using var log = new EventLogViewModel(fake, _service, clock);

            await log.ActivateAsync();

            var query = fake.LastQuery!;
            Assert.AreEqual(
                Utc(2026, 12, 5, 16, 0, 0),
                query.FromUtc);
            Assert.AreEqual(
                Utc(2026, 12, 6, 16, 0, 0),
                query.ToUtcExclusive);
            CollectionAssert.AreEquivalent(
                new long[] { 1, 2, 3 },
                log.Rows.Select(row => row.Id).ToArray());
            Assert.AreEqual(
                "2026-12-06 00:00:00",
                log.Rows.Single(row => row.Id == 1).Timestamp);
            Assert.IsFalse(log.HasLoadError);

            log.FilterIndex = 2;
            Assert.AreEqual(2L, log.VisibleRows.Single().Id);
            Assert.AreEqual(2L, log.SelectedRow!.Id);
            Assert.AreEqual(1L, log.RelatedRows.Single().Id);
            log.FilterIndex = 3;
            Assert.AreEqual(0, log.VisibleRows.Count);
            Assert.IsNull(log.SelectedRow);
            log.FilterIndex = 0;
            Assert.AreEqual(3, log.VisibleRows.Count);

            await log.SetSearchTextAsync("SFTP");
            CollectionAssert.AreEquivalent(
                new long[] { 2 },
                log.Rows.Select(row => row.Id).ToArray());
            Assert.AreEqual(
                Utc(2026, 12, 5, 16, 0, 0),
                fake.LastQuery!.FromUtc);

            await log.SetSearchTextAsync("认证错误");
            CollectionAssert.AreEquivalent(
                new long[] { 3 },
                log.Rows.Select(row => row.Id).ToArray());

            await log.SetSearchTextAsync("no-match");
            Assert.AreEqual(0, log.Rows.Count);
            Assert.IsFalse(log.HasLoadError);
        });
    }

    [TestMethod]
    public async Task Search_MapsHostTermsAndUsesEmptyHostSetForUnknownNames()
    {
        await RunUiAsync(async () =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
            Palette.Apply(dark: false);
            var clock = new MutableTimeProvider(
                Utc(2026, 12, 6, 2, 0, 0),
                UtcPlus8);
            var atlas = await CreateHostAsync("atlas-prod-01");
            var db = await CreateHostAsync("db-primary");
            var fake = new FakeEventLogService(
            [
                Entry(
                    1,
                    Utc(2026, 12, 6, 4, 0, 0),
                    EventProtocol.Ssh,
                    EventCategory.Connection,
                    EventStage.Succeeded,
                    atlas.Id),
                Entry(
                    2,
                    Utc(2026, 12, 6, 4, 1, 0),
                    EventProtocol.Ssh,
                    EventCategory.Connection,
                    EventStage.Succeeded,
                    db.Id),
            ]);
            using var log = new EventLogViewModel(fake, _service, clock);

            await log.SetSearchTextAsync("atlas SSH");

            Assert.IsNotNull(fake.LastQuery!.HostIds);
            CollectionAssert.AreEqual(
                new[] { atlas.Id },
                fake.LastQuery.HostIds.ToArray());
            Assert.AreEqual(1, log.Rows.Count);
            Assert.AreEqual(atlas.Name, log.Rows[0].HostName);

            await log.SetSearchTextAsync("missing-host SSH");

            Assert.IsNotNull(fake.LastQuery!.HostIds);
            Assert.AreEqual(0, fake.LastQuery.HostIds.Count);
            Assert.AreEqual(0, log.Rows.Count);

            await log.SetSearchTextAsync("SSH");

            Assert.IsNull(fake.LastQuery!.HostIds);
            Assert.AreEqual(2, log.Rows.Count);
        });
    }

    [TestMethod]
    public async Task Activate_AdvancesDefaultTodayButKeepsExplicitRanges()
    {
        await RunUiAsync(async () =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
            Palette.Apply(dark: false);
            var clock = new MutableTimeProvider(
                Utc(2026, 12, 6, 2, 0, 0),
                UtcPlus8);
            var fake = new FakeEventLogService([]);
            using var log = new EventLogViewModel(fake, _service, clock);

            await log.ActivateAsync();

            Assert.AreEqual(new DateOnly(2026, 12, 6), log.Today);
            Assert.AreEqual(
                new EventLogDateRange(
                    new DateOnly(2026, 12, 6),
                    new DateOnly(2026, 12, 6)),
                log.SelectedRange);

            clock.SetUtcNow(Utc(2026, 12, 7, 1, 0, 0));
            await log.ActivateAsync();

            Assert.AreEqual(new DateOnly(2026, 12, 7), log.Today);
            Assert.AreEqual(
                new EventLogDateRange(
                    new DateOnly(2026, 12, 7),
                    new DateOnly(2026, 12, 7)),
                log.SelectedRange);
            Assert.AreEqual(
                Utc(2026, 12, 6, 16, 0, 0),
                fake.LastQuery!.FromUtc);
            Assert.AreEqual(
                Utc(2026, 12, 7, 16, 0, 0),
                fake.LastQuery.ToUtcExclusive);

            var explicitRange = new EventLogDateRange(
                new DateOnly(2026, 12, 1),
                new DateOnly(2026, 12, 5));
            await log.SetDateRangeAsync(explicitRange);
            clock.SetUtcNow(Utc(2026, 12, 10, 1, 0, 0));
            await log.ActivateAsync();

            Assert.AreEqual(explicitRange, log.SelectedRange);

            await log.SetDateRangeAsync(null);
            clock.SetUtcNow(Utc(2026, 12, 12, 1, 0, 0));
            await log.ActivateAsync();

            Assert.IsNull(log.SelectedRange);
            Assert.AreEqual(DateTimeOffset.MinValue, fake.LastQuery!.FromUtc);
            Assert.AreEqual(
                DateTimeOffset.MaxValue,
                fake.LastQuery.ToUtcExclusive);
        });
    }

    [TestMethod]
    public async Task RapidQueriesAndCancelPending_NeverApplyStaleOrDisposedState()
    {
        await RunUiAsync(async () =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
            Palette.Apply(dark: false);
            var clock = new MutableTimeProvider(
                Utc(2026, 12, 6, 2, 0, 0),
                UtcPlus8);
            var slowStarted = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var slowRelease = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var thirdStarted = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var thirdRelease = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var calls = 0;
            var slow = Entry(
                1,
                Utc(2026, 12, 6, 4, 0, 0),
                EventProtocol.Ssh,
                EventCategory.Connection,
                EventStage.Succeeded);
            var latest = Entry(
                2,
                Utc(2026, 12, 6, 4, 1, 0),
                EventProtocol.Rdp,
                EventCategory.Connection,
                EventStage.Succeeded);
            var third = Entry(
                3,
                Utc(2026, 12, 6, 4, 2, 0),
                EventProtocol.Sftp,
                EventCategory.SftpTransfer,
                EventStage.Succeeded);
            var final = Entry(
                4,
                Utc(2026, 12, 6, 4, 3, 0),
                EventProtocol.Ssh,
                EventCategory.Connection,
                EventStage.Succeeded);
            var fake = new FakeEventLogService([])
            {
                QueryHandler = async (_, cancellationToken) =>
                {
                    switch (Interlocked.Increment(ref calls))
                    {
                        case 1:
                            slowStarted.TrySetResult();
                            await slowRelease.Task;
                            return [slow];
                        case 2:
                            return [latest];
                        case 3:
                            thirdStarted.TrySetResult();
                            await thirdRelease.Task.WaitAsync(cancellationToken);
                            return [third];
                        default:
                            return [final];
                    }
                },
            };
            using var log = new EventLogViewModel(fake, _service, clock);

            var slowTask = log.SetSearchTextAsync("SSH");
            await slowStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await log.SetSearchTextAsync("RDP");

            Assert.AreEqual(2, log.Rows.Single().Id);

            slowRelease.TrySetResult();
            await slowTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.AreEqual(2, log.Rows.Single().Id);
            Assert.IsFalse(log.HasLoadError);

            var thirdTask = log.SetSearchTextAsync("SFTP");
            await thirdStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            log.CancelPending();
            thirdRelease.TrySetResult();
            await thirdTask.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.IsFalse(log.IsLoading);
            await log.SetSearchTextAsync("SSH");
            Assert.AreEqual(4, log.Rows.Single().Id);
            Assert.IsFalse(log.HasLoadError);
        });
    }

    [TestMethod]
    public async Task LoadFailure_RetryAndWriteFailureRemainExplicit()
    {
        await RunUiAsync(async () =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
            Palette.Apply(dark: false);
            var clock = new MutableTimeProvider(
                Utc(2026, 12, 6, 2, 0, 0),
                UtcPlus8);
            var calls = 0;
            var recovered = Entry(
                1,
                Utc(2026, 12, 6, 4, 0, 0),
                EventProtocol.Ssh,
                EventCategory.Connection,
                EventStage.Succeeded);
            var fake = new FakeEventLogService([])
            {
                QueryHandler = (_, _) =>
                {
                    if (Interlocked.Increment(ref calls) == 1)
                    {
                        throw new EventLogException(
                            EventLogError.StorageUnavailable,
                            "The event log is unavailable.");
                    }

                    return Task.FromResult<IReadOnlyList<EventLogEntry>>(
                        [recovered]);
                },
            };
            using var log = new EventLogViewModel(fake, _service, clock);

            await log.ActivateAsync();

            Assert.IsTrue(log.HasLoadError);
            Assert.AreEqual(0, log.Rows.Count);

            await log.RetryCommand.ExecuteAsync(null);

            Assert.IsFalse(log.HasLoadError);
            Assert.AreEqual(recovered.Id, log.Rows.Single().Id);

            await Task.Run(() =>
                fake.RaiseWriteFailure(Utc(2026, 12, 6, 5, 0, 0)));
            await WaitUntilAsync(
                () => log.HasWriteFailure,
                "The write failure was not posted to the log view model.");

            var workspace = new WorkspaceViewModel(
                _service,
                new UiSshConnectionFactory(),
                eventLog: log);
            var window = new WorkspaceWindow(workspace);
            var closed = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            window.Closed += (_, _) => closed.TrySetResult();

            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                Assert.IsTrue(workspace.HasEventLogWriteFailure);
                await WaitUntilAsync(
                    () => HasVisibleText(
                        window,
                        Strings.Get("EventLogWriteUnavailable")),
                    "The workspace did not show the write failure alert.");

                workspace.HasEventLogWriteFailure = false;
                Dispatcher.UIThread.RunJobs();

                Assert.IsFalse(log.HasWriteFailure);
                Assert.IsFalse(HasVisibleText(
                    window,
                    Strings.Get("EventLogWriteUnavailable")));
            }
            finally
            {
                window.Close();
                await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await workspace.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task LogsRoundTrip_KeepsSshAndSftpSessionsAlive()
    {
        await RunUiAsync(async () =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
            Palette.Apply(dark: false);
            var localDirectory = Path.Combine(_testDirectory, "local");
            Directory.CreateDirectory(localDirectory);
            var host = await CreateHostAsync("atlas-prod-01");
            var clock = new MutableTimeProvider(
                Utc(2026, 12, 6, 2, 0, 0),
                UtcPlus8);
            var sshFactory = new UiSshConnectionFactory();
            var sshConnection = new FakeSshSessionConnection(
                new FakeSshTerminalChannel());
            sshFactory.EnqueueConnection(sshConnection);
            var sftpFactory = new FakeSftpConnectionFactory();
            var browser = new SftpBrowserViewModel(
                _service,
                new LocalFileSystem(),
                sftpFactory,
                localDirectory);
            var fakeLog = new FakeEventLogService([]);
            using var log = new EventLogViewModel(fakeLog, _service, clock);
            var workspace = new WorkspaceViewModel(
                _service,
                sshFactory,
                sftpBrowser: browser,
                eventLog: log);

            try
            {
                await workspace.ConnectHostAsync(host);
                var session = workspace.SelectedSession!;
                Assert.IsTrue(session.IsConnected);

                await workspace.ShowSftpCommand.ExecuteAsync(null);
                Assert.IsTrue(await browser.OpenHostAsync(host));
                await WaitUntilAsync(
                    () => browser.Panes.Any(
                        pane => pane.IsReady && pane.Host?.Id == host.Id),
                    "The SFTP session did not become ready.");
                var remoteSession = sftpFactory.LastSession!;

                await workspace.ShowLogsCommand.ExecuteAsync(null);

                Assert.IsTrue(workspace.IsLogsVisible);
                Assert.IsFalse(workspace.IsSftpVisible);
                Assert.IsTrue(session.IsConnected);
                Assert.IsFalse(sshConnection.IsDisposed);
                Assert.IsTrue(remoteSession.IsConnected);
                Assert.IsTrue(fakeLog.QueryCount > 0);

                workspace.SelectedSession = session;
                Dispatcher.UIThread.RunJobs();

                Assert.IsTrue(workspace.IsSessionVisible);
                Assert.IsFalse(workspace.IsLogsVisible);
                Assert.IsTrue(session.IsConnected);
                Assert.IsFalse(sshConnection.IsDisposed);
                Assert.IsTrue(remoteSession.IsConnected);
            }
            finally
            {
                await workspace.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task LanguageSwitch_RefreshesExistingLogPageWithoutRequery()
    {
        await RunUiAsync(async () =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
            Palette.Apply(dark: false);
            var clock = new MutableTimeProvider(
                Utc(2026, 12, 6, 2, 0, 0),
                UtcPlus8);
            var atlas = await CreateHostAsync("atlas-prod-01");
            var known = Entry(
                1,
                Utc(2026, 12, 6, 4, 0, 0),
                EventProtocol.Ssh,
                EventCategory.Connection,
                EventStage.Succeeded,
                atlas.Id);
            var noHost = Entry(
                2,
                Utc(2026, 12, 6, 4, 1, 0),
                EventProtocol.Ssh,
                EventCategory.Authentication,
                EventStage.Failed,
                failureReason: EventFailureReason.Authentication);
            var fake = new FakeEventLogService([known, noHost]);
            using var log = new EventLogViewModel(fake, _service, clock);
            var workspace = new WorkspaceViewModel(
                _service,
                new UiSshConnectionFactory(),
                eventLog: log);
            var window = new WorkspaceWindow(workspace);
            var closed = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            window.Closed += (_, _) => closed.TrySetResult();

            try
            {
                window.Show();
                await workspace.ShowLogsCommand.ExecuteAsync(null);
                var range = new EventLogDateRange(
                    new DateOnly(2026, 12, 6),
                    new DateOnly(2026, 12, 6));
                await log.SetDateRangeAsync(range);
                await log.SetSearchTextAsync("SSH");
                await WaitUntilAsync(
                    () => log.Rows.Count == 2 &&
                          log.Rows.All(row =>
                              row.ProtocolText == "SSH"),
                    "The filtered event log page did not render.");

                var logView = window.GetVisualDescendants()
                    .OfType<EventLogView>()
                    .Single(view => view.IsEffectivelyVisible);
                var table = FindNamed<Arc.Table>(window, "EventTable");
                var dates = FindNamed<Arc.DateRangePicker>(
                    window,
                    "DateRange");
                var search = FindNamed<Arc.SearchField>(
                    window,
                    "Search");
                var rowsBefore = log.Rows.ToArray();
                var queryCount = fake.QueryCount;
                var english = CultureInfo.GetCultureInfo("en");
                var chinese = CultureInfo.GetCultureInfo("zh-Hans");

                Assert.AreEqual(2, rowsBefore.Length);
                Assert.AreEqual(
                    EventLogText.Event(known, english),
                    rowsBefore.Single(row => row.Id == known.Id).EventText);
                Assert.AreEqual(
                    atlas.Name,
                    rowsBefore.Single(row => row.Id == known.Id).HostName);
                Assert.AreEqual(
                    EventLogText.NoHost(english),
                    rowsBefore.Single(row => row.Id == noHost.Id).HostName);
                AssertLogChrome(table, dates, search, english);

                Strings.UseCulture(chinese);
                await WaitUntilAsync(
                    () =>
                    {
                        Dispatcher.UIThread.RunJobs();
                        return table.Columns[1].Header ==
                                   Strings.Get("EventLogColumnEvent", chinese) &&
                               table.EmptyMessage ==
                                   Strings.Get("EventLogEmpty", chinese) &&
                               table.ItemsSource?.OfType<EventLogRow>()
                                   .Single(row => row.Id == noHost.Id)
                                   .HostName ==
                               EventLogText.NoHost(chinese);
                    },
                    "The existing event log page did not refresh.");

                Assert.AreSame(
                    logView,
                    window.GetVisualDescendants()
                        .OfType<EventLogView>()
                        .Single(view => view.IsEffectivelyVisible));
                AssertLogChrome(table, dates, search, chinese);
                Assert.AreEqual(
                    EventLogText.Event(known, chinese),
                    rowsBefore.Single(row => row.Id == known.Id).EventText);
                Assert.AreEqual(
                    EventLogText.NoHost(chinese),
                    rowsBefore.Single(row => row.Id == noHost.Id).HostName);
                Assert.AreEqual(
                    "SSH",
                    rowsBefore[0].ProtocolText);
                Assert.AreEqual(
                    "SSH",
                    rowsBefore[1].ProtocolText);

                var rowsAfter = table.ItemsSource!
                    .OfType<EventLogRow>()
                    .ToArray();
                CollectionAssert.AreEqual(
                    rowsBefore.Select(row => row.Id).ToArray(),
                    rowsAfter.Select(row => row.Id).ToArray());
                Assert.AreSame(rowsBefore[0], rowsAfter[0]);
                Assert.AreSame(rowsBefore[1], rowsAfter[1]);
                Assert.AreEqual(range, log.SelectedRange);
                Assert.AreEqual("SSH", log.SearchText);
                Assert.AreEqual("SSH", search.Text);
                Assert.AreEqual(queryCount, fake.QueryCount);
            }
            finally
            {
                log.CancelPending();
                window.Close();
                await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await workspace.DisposeAsync();
                Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
            }
        });
    }

    [DataTestMethod]
    [DataRow(false, "light")]
    [DataRow(true, "dark")]
    public async Task LogsPage_RendersPrototypeStatesAndFitsMinimumWindow(
        bool dark,
        string theme)
    {
        var now = Utc(2026, 12, 5, 10, 55, 0);
        var atlas = await CreateHostAsync("atlas-prod-01");
        var database = await CreateHostAsync("db-primary");
        var desktop = await CreateHostAsync("win-design-01");
        var desktopQa = await CreateHostAsync("win-qa-02");
        var gateway = await CreateHostAsync("edge-gateway");
        var build = await CreateHostAsync("build-runner");
        var release = await CreateHostAsync("release-cache");
        var lab = await CreateHostAsync("lab-linux");
        var entries = new List<EventLogEntry>
        {
            Entry(40, Utc(2026, 12, 5, 10, 46, 41), EventProtocol.Sftp,
                EventCategory.SftpTransfer, EventStage.Succeeded, atlas.Id),
            Entry(39, Utc(2026, 12, 5, 10, 46, 12), EventProtocol.Rdp,
                EventCategory.Connection, EventStage.Succeeded, desktop.Id),
            Entry(38, Utc(2026, 12, 5, 10, 45, 38), EventProtocol.Ssh,
                EventCategory.Connection, EventStage.Succeeded, database.Id),
            Entry(37, Utc(2026, 12, 5, 10, 45, 10), EventProtocol.Sftp,
                EventCategory.Sftp, EventStage.Succeeded, atlas.Id),
            Entry(36, Utc(2026, 12, 5, 10, 44, 23), EventProtocol.Sftp,
                EventCategory.SftpTransfer, EventStage.Succeeded, database.Id),
            Entry(35, Utc(2026, 12, 5, 10, 42, 54), EventProtocol.Rdp,
                EventCategory.Connection, EventStage.Failed, desktopQa.Id,
                EventFailureReason.Disconnected),
            Entry(34, Utc(2026, 12, 5, 10, 41, 37), EventProtocol.Ssh,
                EventCategory.HostTrust, EventStage.Succeeded, gateway.Id),
            Entry(33, Utc(2026, 12, 5, 10, 39, 11), EventProtocol.Ssh,
                EventCategory.Connection, EventStage.Succeeded, build.Id),
            Entry(32, Utc(2026, 12, 5, 10, 37, 8), EventProtocol.Sftp,
                EventCategory.SftpTransfer, EventStage.Succeeded, build.Id),
            Entry(31, Utc(2026, 12, 5, 10, 34, 26), EventProtocol.Rdp,
                EventCategory.Connection, EventStage.Succeeded, desktopQa.Id),
            Entry(30, Utc(2026, 12, 5, 10, 32, 59), EventProtocol.Ssh,
                EventCategory.Connection, EventStage.Succeeded, atlas.Id),
            Entry(29, Utc(2026, 12, 5, 10, 30, 17), EventProtocol.Sftp,
                EventCategory.SftpTransfer, EventStage.Succeeded, gateway.Id),
            Entry(28, Utc(2026, 12, 5, 10, 25, 21), EventProtocol.Ssh,
                EventCategory.Connection, EventStage.Failed, lab.Id,
                EventFailureReason.Timeout),
            Entry(27, Utc(2026, 12, 5, 10, 18, 49), EventProtocol.Ssh,
                EventCategory.Connection, EventStage.Succeeded, build.Id),
            Entry(26, Utc(2026, 12, 5, 10, 12, 4), EventProtocol.Sftp,
                EventCategory.SftpTransfer, EventStage.Succeeded, release.Id),
            Entry(25, Utc(2026, 12, 4, 10, 46, 12), EventProtocol.Rdp,
                EventCategory.Connection, EventStage.Succeeded, desktop.Id),
            Entry(24, Utc(2026, 12, 3, 9, 14, 5), EventProtocol.Rdp,
                EventCategory.Connection, EventStage.Failed, desktopQa.Id,
                EventFailureReason.Network),
            Entry(23, Utc(2026, 12, 1, 8, 12, 0), EventProtocol.Rdp,
                EventCategory.Connection, EventStage.Succeeded, desktop.Id),
            Entry(22, Utc(2026, 11, 29, 7, 30, 0), EventProtocol.Rdp,
                EventCategory.Connection, EventStage.Failed, desktopQa.Id,
                EventFailureReason.Disconnected),
        };
        var fake = new FakeEventLogService(entries);
        var screenshotDirectory = Path.Combine(
            FindRepositoryRoot(),
            "artifacts",
            "ui-snapshots");
        Directory.CreateDirectory(screenshotDirectory);

        await RunUiAsync(async () =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("zh-Hans"));
            Palette.Apply(dark);
            var clock = new MutableTimeProvider(now, UtcPlus8);
            var log = new EventLogViewModel(fake, _service, clock);
            var workspace = new WorkspaceViewModel(
                _service,
                new UiSshConnectionFactory(),
                eventLog: log);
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
                await workspace.ShowLogsCommand.ExecuteAsync(null);
                await WaitUntilAsync(
                    () => workspace.IsLogsVisible &&
                          log.Rows.Count == 15 &&
                          TableContainsRow(
                              window,
                              "EventTable",
                              row => row.HostName == "win-design-01"),
                    "The event log page did not render its initial state.");

                CaptureScreenshot(
                    window,
                    screenshotDirectory,
                    $"logs-{theme}.png",
                    PrototypeWidth,
                    PrototypeHeight);

                var dates = FindNamed<Arc.DateRangePicker>(
                    window,
                    "DateRange");
                dates.IsDropDownOpen = true;
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(100);

                Assert.IsTrue(dates.IsDropDownOpen);
                CaptureScreenshot(
                    window,
                    screenshotDirectory,
                    $"logs-range-{theme}.png",
                    PrototypeWidth,
                    PrototypeHeight);

                dates.IsDropDownOpen = false;
                Dispatcher.UIThread.RunJobs();
                await log.SetDateRangeAsync(new EventLogDateRange(
                    new DateOnly(2026, 11, 29),
                    new DateOnly(2026, 12, 5)));
                await log.SetSearchTextAsync("RDP");
                await WaitUntilAsync(
                    () => log.Rows.Count == 7 &&
                          log.Rows.All(row => row.ProtocolText == "RDP"),
                    "The filtered event log state did not render.");

                CaptureScreenshot(
                    window,
                    screenshotDirectory,
                    $"logs-search-{theme}.png",
                    PrototypeWidth,
                    PrototypeHeight);

                await log.SetSearchTextAsync(null);
                await log.SetDateRangeAsync(
                    EventLogDateRange.ForDay(new DateOnly(2026, 12, 5)));
                window.Width = MinimumWidth;
                window.Height = MinimumHeight;
                await WaitUntilAsync(
                    () => Math.Abs(window.ClientSize.Width - MinimumWidth) <= 0.5 &&
                          Math.Abs(window.ClientSize.Height - MinimumHeight) <= 0.5,
                    "The log workspace did not reach 900x600.");
                Dispatcher.UIThread.RunJobs();

                AssertCoreControlsFit(window);
                Assert.IsFalse(HasVisibleText(
                    window,
                    Strings.Get("EventLogWriteUnavailable")));
                CaptureScreenshot(
                    window,
                    screenshotDirectory,
                    $"logs-minimum-{theme}.png",
                    MinimumWidth,
                    MinimumHeight);
            }
            finally
            {
                log.CancelPending();
                window.Close();
                await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await workspace.DisposeAsync();
                log.Dispose();
            }
        });
    }

    private async Task<HostProfile> CreateHostAsync(string name)
    {
        return await _service.CreateAsync(new HostProfile
        {
            Name = name,
            Address = "192.0.2.80",
            Port = 22,
            Username = "operator",
            Protocol = ConnectionProtocol.Ssh,
            Tags = [],
            Notes = string.Empty,
        });
    }

    private static EventLogEntry Entry(
        long id,
        DateTimeOffset occurredUtc,
        EventProtocol protocol,
        EventCategory category,
        EventStage stage,
        Guid? hostId = null,
        EventFailureReason? failureReason = null)
    {
        return new EventLogEntry
        {
            Id = id,
            OccurredUtc = occurredUtc,
            Protocol = protocol,
            Category = category,
            Stage = stage,
            FailureReason = failureReason,
            HostId = hostId,
        };
    }

    private static DateTimeOffset Utc(
        int year,
        int month,
        int day,
        int hour,
        int minute,
        int second)
    {
        return new DateTimeOffset(
            year,
            month,
            day,
            hour,
            minute,
            second,
            TimeSpan.Zero);
    }

    private static void AssertCoreControlsFit(Window window)
    {
        var windowBounds = new Rect(new Point(0, 0), window.ClientSize);
        var controls = new Control[]
        {
            FindNamed<Control>(window, "LogsTitle"),
            FindNamed<Control>(window, "DateRange"),
            FindNamed<Control>(window, "Search"),
            FindNamed<Control>(window, "EventTable"),
        };
        var logView = window.GetVisualDescendants()
            .OfType<EventLogView>()
            .Single(view => view.IsEffectivelyVisible);
        var viewBounds = GetWindowBounds(logView, window);

        AssertRectInside(viewBounds, windowBounds, "Event log view");
        foreach (var control in controls)
        {
            Assert.IsTrue(
                control.IsEffectivelyVisible,
                $"The event log control '{control.Name}' is not visible at 900x600.");
            Assert.IsTrue(
                control.Bounds.Width > 0.5 && control.Bounds.Height > 0.5,
                $"The event log control '{control.Name}' has no rendered size.");
            var bounds = GetWindowBounds(control, window);
            AssertRectInside(bounds, viewBounds, control.Name ?? "control");
            AssertRectInside(bounds, windowBounds, control.Name ?? "control");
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
        Assert.IsNotNull(frame, $"No rendered frame was captured for {fileName}.");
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

    private static bool HasVisibleText(Visual root, string text)
    {
        return root.GetVisualDescendants()
            .OfType<TextBlock>()
            .Any(block => block.IsEffectivelyVisible && block.Text == text);
    }

    private static void AssertLogChrome(
        Arc.Table table,
        Arc.DateRangePicker dates,
        Arc.SearchField search,
        CultureInfo culture)
    {
        Assert.AreEqual(
            Strings.Get("EventLogColumnEvent", culture),
            table.Columns[1].Header);
        Assert.AreEqual(
            Strings.Get("EventLogEmpty", culture),
            table.EmptyMessage);
        Assert.AreEqual(
            Strings.Get("EventLogSearchLabel", culture),
            search.Label);
        Assert.AreEqual(
            Strings.Get("EventLogSearchPlaceholder", culture),
            search.Placeholder);
        Assert.AreEqual(
            Strings.Get("EventLogDateRange", culture),
            dates.Label);
        Assert.AreEqual(culture.Name, dates.Culture.Name);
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

    private static bool TableContainsRow(
        Visual root,
        string tableName,
        Func<EventLogRow, bool> predicate)
    {
        var tables = root.GetVisualDescendants()
            .OfType<Arc.Table>()
            .Where(control => control.Name == tableName)
            .ToArray();
        if (tables.Length == 0)
        {
            return false;
        }

        Assert.AreEqual(
            1,
            tables.Length,
            $"Expected exactly one control named '{tableName}'.");
        return tables[0].ItemsSource?.OfType<EventLogRow>().Any(predicate) == true;
    }

    private static Rect GetWindowBounds(Control control, Window window)
    {
        var origin = control.TranslatePoint(new Point(0, 0), window);
        Assert.IsNotNull(
            origin,
            $"{control.GetType().Name} is not attached to the window.");
        return new Rect(origin.Value, control.Bounds.Size);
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

    private sealed class MutableTimeProvider : TimeProvider
    {
        private DateTimeOffset _utcNow;

        public MutableTimeProvider(
            DateTimeOffset utcNow,
            TimeZoneInfo localTimeZone)
        {
            _utcNow = utcNow.ToUniversalTime();
            LocalTimeZone = localTimeZone;
        }

        public override TimeZoneInfo LocalTimeZone { get; }

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void SetUtcNow(DateTimeOffset utcNow)
        {
            _utcNow = utcNow.ToUniversalTime();
        }
    }

    private sealed class FakeEventLogService : IEventLogService
    {
        private readonly IReadOnlyList<EventLogEntry> _entries;
        private readonly object _queryLock = new();
        private readonly List<EventLogQuery> _queries = [];

        public FakeEventLogService(IReadOnlyList<EventLogEntry> entries)
        {
            _entries = entries;
        }

        public event EventHandler<EventLogWriteFailedEventArgs>? WriteFailed;

        public Func<
            EventLogQuery,
            CancellationToken,
            Task<IReadOnlyList<EventLogEntry>>>? QueryHandler { get; init; }

        public int QueryCount
        {
            get
            {
                lock (_queryLock)
                {
                    return _queries.Count;
                }
            }
        }

        public EventLogQuery? LastQuery
        {
            get
            {
                lock (_queryLock)
                {
                    return _queries.Count == 0 ? null : _queries[^1];
                }
            }
        }

        public Task<IReadOnlyList<EventLogEntry>> QueryAsync(
            EventLogQuery query,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(query);
            lock (_queryLock)
            {
                _queries.Add(query);
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (QueryHandler is { } handler)
            {
                return handler(query, cancellationToken);
            }

            IEnumerable<EventLogEntry> results = _entries.Where(entry =>
                entry.OccurredUtc >= query.FromUtc &&
                entry.OccurredUtc < query.ToUtcExclusive);
            if (query.HostIds is { } hostIds)
            {
                results = results.Where(entry =>
                    entry.HostId is { } id && hostIds.Contains(id));
            }

            if (query.Protocols is { } protocols)
            {
                results = results.Where(entry =>
                    protocols.Contains(entry.Protocol));
            }

            if (query.Categories is { } categories)
            {
                results = results.Where(entry =>
                    categories.Contains(entry.Category));
            }

            if (query.Stages is { } stages)
            {
                results = results.Where(entry =>
                    stages.Contains(entry.Stage));
            }

            IReadOnlyList<EventLogEntry> ordered = results
                .OrderByDescending(entry => entry.OccurredUtc)
                .ThenByDescending(entry => entry.Id)
                .ToArray();
            return Task.FromResult(ordered);
        }

        public ValueTask<EventLogWriteResult> RecordAsync(
            EventLogDraft draft,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(draft);
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(EventLogWriteResult.Recorded);
        }

        public Task<int> PurgeExpiredAsync(
            int retentionDays,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(0);
        }

        public void RaiseWriteFailure(DateTimeOffset occurredUtc)
        {
            WriteFailed?.Invoke(
                this,
                new EventLogWriteFailedEventArgs(
                    occurredUtc,
                    EventLogError.StorageUnavailable));
        }
    }

    private sealed class FakeSftpConnectionFactory : ISftpConnectionFactory
    {
        public FakeSftpDirectorySession? LastSession { get; private set; }

        public ValueTask<ISftpDirectorySession> ConnectSftpAsync(
            HostProfile host,
            ISshConnectionInteraction interaction,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(host);
            ArgumentNullException.ThrowIfNull(interaction);
            cancellationToken.ThrowIfCancellationRequested();
            LastSession = new FakeSftpDirectorySession();
            return ValueTask.FromResult<ISftpDirectorySession>(LastSession);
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
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult<IReadOnlyList<FileEntry>>([]);
        }

        public ValueTask DisposeAsync()
        {
            Interlocked.Exchange(ref _disposed, 1);
            return ValueTask.CompletedTask;
        }
    }
}
