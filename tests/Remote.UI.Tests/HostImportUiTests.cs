using System.Diagnostics;
using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Remote.Core.Hosts;
using Remote.Core.Importing;
using Remote.Core.Security;
using Remote.Data.Hosts;
using Remote.Importers;
using Remote.Services.Hosts;
using Remote.Services.Importing;
using Remote.UI.Resources;
using Remote.UI.Styles;
using Remote.UI.ViewModels.Imports;
using Remote.UI.ViewModels.Workspace;
using Remote.UI.Views.Workspace;
using TKCode.Arc;

namespace Remote.UI.Tests;

[TestClass]
public sealed class HostImportUiTests
{
    private static readonly string[] SourceNames =
    [
        "OpenSSH",
        "PuTTY",
        "MobaXterm",
        "SecureCRT",
        "Xshell",
        "FinalShell",
        "Tabby",
        "Netcatty",
        "1Remote"
    ];

    private string _testDirectory = null!;
    private string _databasePath = null!;
    private SqliteHostStore _hostStore = null!;
    private UiMemorySecretStore _secretStore = null!;
    private HostLibraryService _service = null!;
    private HostImportService _importService = null!;

    [TestInitialize]
    public void Initialize()
    {
        Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
        _testDirectory = Path.Combine(
            Path.GetTempPath(),
            "Remote.UI.Tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_testDirectory);
        _databasePath = Path.Combine(_testDirectory, "remote.db");
        _hostStore = new SqliteHostStore(_databasePath);
        _secretStore = new UiMemorySecretStore();
        _service = new HostLibraryService(_hostStore, _secretStore);
        _importService = new HostImportService(new ImportEngine(), _hostStore, _secretStore);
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
    public async Task Dialog_ShowsNativeSourceGridAndCapturesBothThemes()
    {
        _ = await _service.CreateAsync(
            CreateHost("Build runner", "192.0.2.10", "Operations"));
        _ = await _service.CreateAsync(
            CreateHost("Release host", "192.0.2.11", "Operations"));
        _ = await _service.CreateAsync(
            CreateHost("Design workstation", "192.0.2.12", "Office"));
        _ = await _service.CreateAsync(
            CreateHost("Reporting host", "192.0.2.13", "Office"));

        var screenshotDirectory = Path.Combine(
            FindRepositoryRoot(),
            "artifacts",
            "ui-snapshots");
        Directory.CreateDirectory(screenshotDirectory);

        await RunUiAsync(async () =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("zh-Hans"));
            Palette.Apply(dark: false);
            var workspace = new WorkspaceViewModel(
                _service,
                new UiSshConnectionFactory(),
                _importService);
            var window = new WorkspaceWindow(workspace);
            try
            {
                window.Show();
                await WaitUntilAsync(
                    () => workspace.HostLibrary.Hosts.Count == 4,
                    "The workspace hosts did not render before opening import.");

                var dialog = await OpenImportAsync(window);
                await WaitUntilAsync(
                    () => SourceNames.All(name =>
                        FindSourceButton(window, name) is
                        {
                            IsEffectivelyVisible: true
                        } button &&
                        button.Bounds.Width > 0),
                    "The import source grid did not render.");

                var sourceButtons = SourceNames
                    .Select(name => FindSourceButton(window, name))
                    .ToArray();
                Assert.IsFalse(sourceButtons.Any(button => button is null));
                var buttons = sourceButtons.Cast<TKCode.Arc.Button>().ToArray();
                var itemsControl = buttons[0]
                    .GetVisualAncestors()
                    .OfType<ItemsControl>()
                    .First();
                var positions = buttons
                    .Select(button => button.TranslatePoint(
                        new Point(0, 0),
                        itemsControl) ?? throw new AssertFailedException(
                        $"Could not locate {AutomationProperties.GetName(button)}."))
                    .ToArray();

                for (var row = 0; row < 3; row++)
                {
                    Assert.AreEqual(
                        positions[row * 3].Y,
                        positions[row * 3 + 1].Y,
                        0.5);
                    Assert.AreEqual(
                        positions[row * 3].Y,
                        positions[row * 3 + 2].Y,
                        0.5);
                    Assert.IsTrue(positions[row * 3].X < positions[row * 3 + 1].X);
                    Assert.IsTrue(positions[row * 3 + 1].X < positions[row * 3 + 2].X);
                }

                foreach (var button in buttons)
                {
                    var image = button
                        .GetVisualDescendants()
                        .OfType<Image>()
                        .Single();
                    Assert.IsNotNull(image.Source);
                    Assert.IsTrue(image.IsEffectivelyVisible);
                    Assert.AreEqual(28d, image.Bounds.Width, 0.5);
                    Assert.AreEqual(28d, image.Bounds.Height, 0.5);
                }

                Dispatcher.UIThread.RunJobs();
                var iconOffsets = buttons
                    .Select(button => button
                        .GetVisualDescendants()
                        .OfType<Image>()
                        .Single()
                        .TranslatePoint(new Point(0, 0), button)!
                        .Value.X)
                    .ToArray();
                foreach (var offset in iconOffsets)
                {
                    Assert.AreEqual(iconOffsets[0], offset, 0.5);
                }

                var netcatty = FindSourceButton(window, "Netcatty");
                Assert.IsNotNull(netcatty);
                Assert.AreEqual(
                    ".csv",
                    AutomationProperties.GetHelpText(netcatty));
                var mobaXterm = FindSourceButton(window, "MobaXterm");
                Assert.IsNotNull(mobaXterm);
                Assert.AreEqual(
                    "MobaXterm.ini / .mxtsessions",
                    AutomationProperties.GetHelpText(mobaXterm));
                var secureCrt = FindSourceButton(window, "SecureCRT");
                Assert.IsNotNull(secureCrt);
                Assert.AreEqual(
                    "Sessions",
                    AutomationProperties.GetHelpText(secureCrt));

                var surface = dialog.Surface;
                Assert.IsNotNull(surface);
                Assert.IsNull(surface.BackdropEffect);
                var hostPage = FindNamed<Grid>(window, "HostPageSurface");
                var pageBlur = hostPage.Effect as BlurEffect;
                Assert.IsNotNull(pageBlur);
                Assert.AreEqual(22d, pageBlur.Radius);

                CaptureScreenshot(
                    window,
                    screenshotDirectory,
                    "hosts-import-light.png");
                Palette.Apply(dark: true);
                Dispatcher.UIThread.RunJobs();
                CaptureScreenshot(
                    window,
                    screenshotDirectory,
                    "hosts-import-dark.png");
            }
            finally
            {
                window.Close();
            }
        });
    }

    [TestMethod]
    public async Task Preview_TargetGroupUpdatesOnlySelectedExistingFields()
    {
        var tagsOnly = await _service.CreateAsync(
            CreateHost(
                "Tags only",
                "tags.example.com",
                "Keep",
                "old"));
        var groupOnly = await _service.CreateAsync(
            CreateHost(
                "Group only",
                "group.example.com",
                "Keep/Original",
                "same"));
        var csvPath = WriteCsv(
            """
            Name,Address,Port,Protocol,User,Group,Tags
            Tags only,tags.example.com,22,ssh,operator,Keep,new
            Group only,group.example.com,22,ssh,operator,Imported/Group,same
            New host,new.example.com,22,ssh,operator,Source/New,first
            """);

        await RunUiAsync(async () =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
            Palette.Apply(dark: false);
            var screenshotDirectory = Path.Combine(
                FindRepositoryRoot(),
                "artifacts",
                "ui-snapshots");
            Directory.CreateDirectory(screenshotDirectory);
            var workspace = new WorkspaceViewModel(
                _service,
                new UiSshConnectionFactory(),
                _importService);
            var window = new WorkspaceWindow(workspace);
            try
            {
                window.Width = 900;
                window.Height = 600;
                window.Show();
                await WaitUntilAsync(
                    () => workspace.HostLibrary.Hosts.Count == 2,
                    "The existing hosts did not render.");
                var dialog = await OpenImportAsync(window);
                var importer = workspace.HostLibrary.Importer!;
                await importer.PreviewAsync([csvPath], ImportFormat.Csv);
                await WaitUntilAsync(
                    () => importer.IsPreviewState && importer.Rows.Count == 3,
                    "The CSV preview did not render.");

                var targetGroupInput =
                    FindNamed<TKCode.Arc.Input>(window, "HostImportTargetGroupInput");
                Assert.AreEqual(
                    Strings.Get("ImportTargetGroup"),
                    targetGroupInput.Label);
                Assert.IsTrue(targetGroupInput.IsEffectivelyVisible);

                var tagsRow = importer.Rows.Single(row => row.Name == "Tags only");
                var groupRow = importer.Rows.Single(row => row.Name == "Group only");
                var newRow = importer.Rows.Single(row => row.Name == "New host");
                Assert.IsTrue(newRow.IsSelected);
                Assert.IsFalse(tagsRow.IsSelected);
                Assert.IsFalse(groupRow.IsSelected);
                Assert.AreEqual(1, importer.PendingAddCount);
                Assert.AreEqual(0, importer.PendingUpdateCount);

                tagsRow.Differences.Single(
                    difference => difference.Field == ImportUpdateFields.Tags)
                    .IsSelected = true;
                groupRow.Differences.Single(
                    difference => difference.Field == ImportUpdateFields.Group)
                    .IsSelected = true;

                importer.TargetGroupText = new string('x', 513);
                Assert.IsNotNull(importer.TargetGroupError);
                Assert.IsFalse(importer.CanCommit);

                importer.TargetGroupText = "Override/Team";
                Assert.IsNull(importer.TargetGroupError);
                Assert.AreEqual(3, importer.PendingCount);
                Assert.AreEqual(2, importer.PendingUpdateCount);
                Assert.IsTrue(importer.CanCommit);
                Dispatcher.UIThread.RunJobs();
                CaptureScreenshot(
                    window,
                    screenshotDirectory,
                    "hosts-import-preview-900x600.png",
                    expectedWidth: 900,
                    expectedHeight: 600);
                AssertImportFitsWindow(window, dialog, importer, isResultState: false);
                Assert.AreEqual(
                    1,
                    window.GetVisualDescendants()
                        .OfType<TKCode.Arc.Button>()
                        .Count(button =>
                            button.IsEffectivelyVisible &&
                            Equals(
                                button.Content,
                                Strings.Get("ImportBackToSources"))));

                await importer.CommitCommand.ExecuteAsync(null);
                await WaitUntilAsync(
                    () => importer.IsResultState,
                    "The import did not finish.");
                Dispatcher.UIThread.RunJobs();
                CaptureScreenshot(
                    window,
                    screenshotDirectory,
                    "hosts-import-result-900x600.png",
                    expectedWidth: 900,
                    expectedHeight: 600);
                AssertImportFitsWindow(window, dialog, importer, isResultState: true);
                Assert.AreEqual(1, importer.ResultAdded);
                Assert.AreEqual(2, importer.ResultUpdated);
                Assert.AreEqual(0, importer.ResultFailed);
                await WaitUntilAsync(
                    () => workspace.HostLibrary.Hosts.Count == 3,
                    "The host library did not refresh after import.");

                var updatedTags = await _service.GetAsync(tagsOnly.Id);
                Assert.IsNotNull(updatedTags);
                Assert.AreEqual("Keep", updatedTags.GroupPath);
                CollectionAssert.AreEqual(
                    new[] { "new" },
                    updatedTags.Tags.ToArray());
                var updatedGroup = await _service.GetAsync(groupOnly.Id);
                Assert.IsNotNull(updatedGroup);
                Assert.AreEqual("Override/Team", updatedGroup.GroupPath);
                var imported = (await _service.ListAsync(
                    new HostLibraryQuery { SearchText = "New host" })).Single();
                Assert.AreEqual("Override/Team", imported.GroupPath);

                await importer.PreviewAsync([csvPath], ImportFormat.Csv);
                await WaitUntilAsync(
                    () => importer.IsPreviewState &&
                          importer.Rows.Count == 3 &&
                          importer.Rows.All(row =>
                              row.Row.State == ImportPlanState.Existing),
                    "The second preview did not match all imported hosts.");
                Assert.AreEqual(0, importer.PendingAddCount);
                Assert.AreEqual(0, importer.PendingUpdateCount);
                Assert.IsFalse(importer.CanCommit);
                Assert.AreEqual(3, (await _service.ListAsync()).Count);

                var clearedRow = importer.Rows.Single(row => row.Name == "Group only");
                clearedRow.Differences.Single(
                    difference => difference.Field == ImportUpdateFields.Group)
                    .IsSelected = true;
                importer.IsClearTargetGroup = true;
                Assert.AreEqual(1, importer.PendingUpdateCount);
                Assert.IsFalse(targetGroupInput.IsEnabled);
                await importer.CommitCommand.ExecuteAsync(null);
                await WaitUntilAsync(
                    () => importer.IsResultState,
                    "The ungrouped import did not finish.");

                var cleared = await _service.GetAsync(groupOnly.Id);
                Assert.IsNotNull(cleared);
                Assert.AreEqual(string.Empty, cleared.GroupPath);
                Assert.AreEqual(3, (await _service.ListAsync()).Count);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [TestMethod]
    public async Task CultureSwitch_RefreshesImportWithoutReplanningOrResubmitting()
    {
        var existing = await _service.CreateAsync(
            CreateHost(
                "Existing host",
                "existing.example.test",
                "Office",
                "old"));
        var csvPath = WriteCsv(
            """
            Name,Address,Port,Protocol,User,Group,Tags,Proxy
            Existing host,existing.example.test,22,ssh,operator,Imported/Existing,new,
            New host,new.example.test,22,ssh,operator,Source/New,added,
            Blocked host,blocked.example.test,22,ssh,operator,Source/Blocked,ignored,socks5://proxy.example.test:1080
            """);
        var invalidPath = WriteCsv(
            """
            Name,Port
            Invalid,22
            """);

        await RunUiAsync(async () =>
        {
            var english = CultureInfo.GetCultureInfo("en");
            var chinese = CultureInfo.GetCultureInfo("zh-Hans");
            Strings.UseCulture(english);
            Palette.Apply(dark: false);
            var workspace = new WorkspaceViewModel(
                _service,
                new UiSshConnectionFactory(),
                _importService);
            var window = new WorkspaceWindow(workspace);
            try
            {
                window.Show();
                await WaitUntilAsync(
                    () => workspace.HostLibrary.Hosts.Count == 1,
                    "The existing host did not render before opening import.");
                _ = await OpenImportAsync(window);
                var importer = workspace.HostLibrary.Importer!;

                await importer.PreviewAsync(
                    [invalidPath],
                    ImportFormat.Csv);
                await WaitUntilAsync(
                    () => importer.IsSourceState && importer.HasError,
                    "The invalid CSV did not produce a source error.");
                Assert.AreEqual(
                    LocalizedFormat(
                        "ImportPreviewFailedReason",
                        english,
                        Strings.Get(
                            "ImportReasonNeedsReview",
                            english)),
                    importer.ErrorMessage);
                Assert.IsTrue(
                    HasText(window, importer.ErrorMessage!),
                    "The preview error did not render.");

                Strings.UseCulture(chinese);
                await SettleAsync();
                Assert.AreEqual(
                    LocalizedFormat(
                        "ImportPreviewFailedReason",
                        chinese,
                        Strings.Get(
                            "ImportReasonNeedsReview",
                            chinese)),
                    importer.ErrorMessage);
                Assert.IsTrue(
                    HasText(window, importer.ErrorMessage!),
                    "The preview error did not refresh.");

                Strings.UseCulture(english);
                await SettleAsync();
                await importer.PreviewAsync([csvPath], ImportFormat.Csv);
                await WaitUntilAsync(
                    () => importer.IsPreviewState &&
                          importer.Rows.Count == 3,
                    "The valid CSV preview did not render.");

                importer.TargetGroupText = "Override/Team";
                var existingRow = importer.Rows.Single(
                    row => row.Name == "Existing host");
                var newRow = importer.Rows.Single(
                    row => row.Name == "New host");
                var blockedRow = importer.Rows.Single(
                    row => row.Name == "Blocked host");
                existingRow.Differences.Single(
                    difference => difference.Field == ImportUpdateFields.Group)
                    .IsSelected = true;
                existingRow.Differences.Single(
                    difference => difference.Field == ImportUpdateFields.Tags)
                    .IsSelected = true;
                existingRow.IsExpanded = true;

                var plan = importer.CurrentPlan;
                var rows = importer.Rows;
                var hostCountBeforeCommit =
                    (await _service.ListAsync()).Count;
                Assert.IsNotNull(plan);
                Assert.AreEqual(1, importer.PendingAddCount);
                Assert.AreEqual(1, importer.PendingUpdateCount);
                Assert.AreEqual(1, importer.PendingSkipCount);
                AssertLocalizedPreview(
                    importer,
                    csvPath,
                    english);

                Strings.UseCulture(chinese);
                await SettleAsync();
                AssertLocalizedPreview(
                    importer,
                    csvPath,
                    chinese);
                await AssertImportStateUnchangedAsync(
                    importer,
                    plan,
                    rows,
                    hostCountBeforeCommit);
                Assert.IsTrue(
                    HasText(window, newRow.ConnectionLabel),
                    "The connection summary did not refresh.");
                Assert.IsTrue(
                    HasText(window, importer.PlanSummaryLabel),
                    "The plan summary did not refresh.");

                Strings.UseCulture(english);
                await SettleAsync();
                AssertLocalizedPreview(
                    importer,
                    csvPath,
                    english);
                await AssertImportStateUnchangedAsync(
                    importer,
                    plan,
                    rows,
                    hostCountBeforeCommit);

                importer.TargetGroupText = new string('x', 513);
                Assert.AreEqual(
                    Strings.Get("ValueTooLong", english),
                    importer.TargetGroupError);
                Assert.IsFalse(importer.CanCommit);
                Strings.UseCulture(chinese);
                await SettleAsync();
                Assert.AreEqual(
                    Strings.Get("ValueTooLong", chinese),
                    importer.TargetGroupError);
                Assert.IsFalse(importer.CanCommit);
                Strings.UseCulture(english);
                await SettleAsync();
                Assert.AreEqual(
                    Strings.Get("ValueTooLong", english),
                    importer.TargetGroupError);

                importer.TargetGroupText = "Override/Team";
                Assert.IsNull(importer.TargetGroupError);
                Assert.IsTrue(importer.CanCommit);
                await importer.CommitCommand.ExecuteAsync(null);
                await WaitUntilAsync(
                    () => importer.IsResultState &&
                          !importer.IsBusy,
                    "The import did not finish.");
                await WaitUntilAsync(
                    () => workspace.HostLibrary.Hosts.Count == 2,
                    "The host library did not refresh after import.");

                Assert.AreEqual(1, importer.ResultAdded);
                Assert.AreEqual(1, importer.ResultUpdated);
                Assert.AreEqual(1, importer.ResultSkipped);
                Assert.AreEqual(0, importer.ResultFailed);
                var resultLocation = new ImportSourceLocation(
                    csvPath,
                    4);
                importer.ResultDiagnostics =
                [
                    new HostImportDiagnosticViewModel(
                        new ImportDiagnostic(
                            ImportDiagnosticSeverity.Error,
                            "proxy-blocked",
                            "stale diagnostic",
                            resultLocation))
                ];
                Dispatcher.UIThread.RunJobs();
                await WaitUntilAsync(
                    () => importer.HasResultDiagnostics &&
                          HasText(
                              window,
                              importer.ResultDiagnostics.Single().Message),
                    "The result diagnostic did not render.");
                AssertLocalizedResult(
                    importer,
                    csvPath,
                    english);

                var resultPlan = importer.CurrentPlan;
                var resultRows = importer.Rows;
                var resultDiagnostics = importer.ResultDiagnostics;
                var hostsAfterCommit =
                    await SnapshotHostsAsync();
                Assert.AreEqual(2, hostsAfterCommit.Length);
                var updated = hostsAfterCommit.Single(
                    host => host.Id == existing.Id);
                Assert.AreEqual("Override/Team", updated.GroupPath);
                CollectionAssert.AreEqual(
                    new[] { "new" },
                    updated.Tags.ToArray());

                Strings.UseCulture(chinese);
                await SettleAsync();
                AssertLocalizedResult(
                    importer,
                    csvPath,
                    chinese);
                await AssertImportStateUnchangedAsync(
                    importer,
                    resultPlan,
                    resultRows,
                    hostsAfterCommit.Length);
                Assert.AreSame(
                    resultDiagnostics,
                    importer.ResultDiagnostics);
                Assert.IsTrue(
                    HasText(
                        window,
                        Strings.Get("ImportResultTitle", chinese)),
                    "The result title did not refresh.");
                Assert.IsTrue(
                    HasText(
                        window,
                        importer.ResultDiagnostics.Single().Origin),
                    "The result diagnostic origin did not refresh.");
                await AssertHostsUnchangedAsync(hostsAfterCommit);

                Strings.UseCulture(english);
                await SettleAsync();
                AssertLocalizedResult(
                    importer,
                    csvPath,
                    english);
                await AssertImportStateUnchangedAsync(
                    importer,
                    resultPlan,
                    resultRows,
                    hostsAfterCommit.Length);
                Assert.AreSame(
                    resultDiagnostics,
                    importer.ResultDiagnostics);
                await AssertHostsUnchangedAsync(hostsAfterCommit);
            }
            finally
            {
                window.Close();
                Strings.UseCulture(english);
            }
        });
    }

    [TestMethod]
    public async Task Preview_StalePlanReloadsWithoutReportingSuccess()
    {
        var csvPath = WriteCsv(
            """
            Name,Address,Port,Protocol,User,Group
            Race host,race.example.com,22,ssh,operator,Imported
            """);

        await RunUiAsync(async () =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
            Palette.Apply(dark: false);
            var workspace = new WorkspaceViewModel(
                _service,
                new UiSshConnectionFactory(),
                _importService);
            var window = new WorkspaceWindow(workspace);
            try
            {
                window.Show();
                await WaitUntilAsync(
                    () => workspace.HostLibrary.ShowEmptyLibrary,
                    "The empty host library did not render.");
                _ = await OpenImportAsync(window);
                var importer = workspace.HostLibrary.Importer!;
                await importer.PreviewAsync([csvPath], ImportFormat.Csv);
                await WaitUntilAsync(
                    () => importer.IsPreviewState &&
                          importer.Rows.Count == 1 &&
                          importer.PendingAddCount == 1,
                    "The initial preview did not contain the new host.");

                _ = await _service.CreateAsync(
                    CreateHost(
                        "Concurrent host",
                        "race.example.com",
                        "Concurrent"));
                await importer.CommitCommand.ExecuteAsync(null);
                await WaitUntilAsync(
                    () => importer.Notice == Strings.Get("ImportPreviewExpired"),
                    "The stale import did not return the refreshed preview.");

                Assert.IsTrue(importer.IsPreviewState);
                Assert.AreEqual(0, importer.ResultAdded);
                Assert.AreEqual(
                    ImportPlanState.Existing,
                    importer.Rows.Single().Row.State);
                Assert.AreEqual(0, importer.PendingAddCount);
                Assert.AreEqual(0, importer.PendingUpdateCount);
                Assert.AreEqual(1, (await _service.ListAsync()).Count);
            }
            finally
            {
                window.Close();
                await workspace.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task Preview_MottyUnverifiedRouteRequiresExplicitSelection()
    {
        var mottyPath = Path.Combine(_testDirectory, "motty.json");
        await File.WriteAllTextAsync(
            mottyPath,
            """
            {
              "format": "motty-host-catalog",
              "version": 4,
              "hosts": [
                {
                  "id": "prod-1",
                  "label": "Production",
                  "address": "prod.example.com",
                  "user": "operator",
                  "port": 22
                }
              ]
            }
            """);

        await RunUiAsync(async () =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("zh-Hans"));
            using var importer = new HostImportViewModel(_importService);
            await importer.PreviewAsync([mottyPath], ImportFormat.Motty);

            var row = importer.Rows.Single();
            Assert.AreEqual(
                Strings.Get("ImportReasonMottyRouteUnverified"),
                row.DetailLabel);
            Assert.IsFalse(row.IsSelected);
            Assert.AreEqual(0, importer.PendingAddCount);
        });
    }

    [TestMethod]
    public async Task Preview_NetcattyProxyUsesUnsupportedRouteReason()
    {
        var csvPath = WriteCsv(
            "Hostname/IP,Protocol,Port,Username,Proxy\r\n" +
            "proxy.example.test,ssh,22,guest,socks5://synthetic-proxy.example.test:1080\r\n");

        await RunUiAsync(async () =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
            Palette.Apply(dark: false);
            var workspace = new WorkspaceViewModel(
                _service,
                new UiSshConnectionFactory(),
                _importService);
            var window = new WorkspaceWindow(workspace);
            try
            {
                window.Show();
                await WaitUntilAsync(
                    () => workspace.HostLibrary.ShowEmptyLibrary,
                    "The empty host library did not render.");
                _ = await OpenImportAsync(window);
                var importer = workspace.HostLibrary.Importer!;
                await importer.PreviewAsync([csvPath], ImportFormat.Netcatty);
                await WaitUntilAsync(
                    () => importer.IsPreviewState && importer.Rows.Count == 1,
                    "The Netcatty preview did not render.");

                var row = importer.Rows.Single();
                Assert.AreEqual(ImportPlanState.Blocked, row.Row.State);
                Assert.IsTrue(
                    row.Row.Candidate.Diagnostics.Any(
                        diagnostic => diagnostic.Code == "proxy-blocked"));
                Assert.AreEqual(
                    Strings.Get("ImportReasonUnsupportedRoute"),
                    row.ReasonLabel);
                Assert.AreNotEqual(
                    Strings.Get("ImportReasonNeedsReview"),
                    row.ReasonLabel);
                Dispatcher.UIThread.RunJobs();
                Assert.IsTrue(
                    window.GetVisualDescendants()
                        .OfType<TextBlock>()
                        .Any(textBlock =>
                            textBlock.IsEffectivelyVisible &&
                            textBlock.Text == row.ReasonLabel),
                    "The unsupported route reason was not rendered.");
            }
            finally
            {
                window.Close();
            }
        });
    }

    [TestMethod]
    public async Task Preview_MobaXtermProxyUsesUnsupportedRouteReason()
    {
        var path = Path.Combine(_testDirectory, "sessions.mxtsessions");
        await File.WriteAllTextAsync(
            path,
            MobaSshSession("Proxy", "proxy.example.test", proxyType: "2"));

        await RunUiAsync(async () =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
            using var importer = new HostImportViewModel(_importService);
            await importer.PreviewAsync([path], ImportFormat.MobaXterm);

            var row = importer.Rows.Single();
            Assert.AreEqual(ImportPlanState.Blocked, row.Row.State);
            Assert.AreEqual(
                Strings.Get("ImportReasonUnsupportedRoute"),
                row.ReasonLabel);
            Assert.AreEqual(0, importer.PendingAddCount);
        });
    }

    [TestMethod]
    [DataRow("default")]
    [DataRow("opt-in")]
    [DataRow("source-changed")]
    public async Task OneRemoteCredentials_OptInStaysBoundToCurrentPreview(string mode)
    {
        var marker = $"fixture-only-{Guid.NewGuid():N}";
        var json = """
            [
              {
                "Protocol": "SSH",
                "ClassVersion": "Putty.SSH.V1",
                "DisplayName": "Fixture host",
                "Address": "migration.example.test",
                "Port": "22",
                "UserName": "operator",
                "Password": "__PASSWORD__"
              }
            ]
            """.Replace("__PASSWORD__", marker, StringComparison.Ordinal);
        var path = Path.Combine(_testDirectory, "1remote.json");
        await File.WriteAllTextAsync(path, json);

        await RunUiAsync(async () =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
            Palette.Apply(dark: false);
            var workspace = new WorkspaceViewModel(_service, new UiSshConnectionFactory(), _importService);
            var window = new WorkspaceWindow(workspace) { Width = 900, Height = 600 };
            try
            {
                window.Show();
                var dialog = await OpenImportAsync(window);
                var importer = workspace.HostLibrary.Importer!;
                await importer.PreviewAsync([path], ImportFormat.OneRemoteJson);
                await SettleAsync();
                var consent = FindNamed<TKCode.Arc.Checkbox>(window, "HostImportMigrateCredentials");
                Assert.IsTrue(consent.IsEffectivelyVisible && consent.IsEnabled);
                Assert.IsFalse(consent.IsChecked == true);
                AssertInsideWindow(window, consent, "password migration checkbox");
                AssertImportFitsWindow(window, dialog, importer, isResultState: false);
                Assert.IsFalse(HasText(window, marker));

                consent.IsChecked = true;
                Assert.IsTrue(importer.MigrateCredentials);
                var row = importer.Rows.Single();
                row.IsSelected = false;
                Assert.IsFalse(importer.MigrateCredentials);
                Assert.IsFalse(importer.CanMigrateSelectedCredentials);
                row.IsSelected = true;
                consent.IsChecked = true;
                await importer.PreviewAsync([path], ImportFormat.OneRemoteJson);
                Assert.IsFalse(importer.MigrateCredentials);
                Assert.AreEqual(0, _secretStore.SaveCount);

                if (mode != "default")
                {
                    importer.MigrateCredentials = true;
                }

                if (mode == "source-changed")
                {
                    await File.WriteAllTextAsync(path, json.Replace(marker, $"{marker}-edited", StringComparison.Ordinal));
                }

                await importer.CommitCommand.ExecuteAsync(null);
                if (mode == "source-changed")
                {
                    Assert.IsTrue(importer.IsPreviewState);
                    Assert.IsFalse(importer.CanCommit);
                    Assert.IsFalse(importer.MigrateCredentials);
                    Assert.AreEqual(Strings.Format("ImportCommitFailedReason",
                        Strings.Get("ImportReasonCredentialSourceChanged")), importer.ErrorMessage);
                    Assert.AreEqual(0, (await _service.ListAsync()).Count);
                    Assert.AreEqual(0, _secretStore.SaveCount);
                    return;
                }

                Assert.IsTrue(importer.IsResultState);
                var host = (await _service.ListAsync()).Single();
                if (mode == "opt-in")
                {
                    Assert.IsNotNull(host.CredentialReference);
                    Assert.AreEqual(1, _secretStore.SaveCount);
                    Assert.IsTrue(await _secretStore.ExistsAsync(new SecretReference(host.CredentialReference), default));
                }
                else
                {
                    Assert.IsNull(host.CredentialReference);
                    Assert.AreEqual(0, _secretStore.SaveCount);
                }
            }
            finally
            {
                window.Close();
                await workspace.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task Picker_ResultFromClosedRoundIsRejected()
    {
        await RunUiAsync(() =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
            using var importer = new HostImportViewModel(_importService);
            HostImportPickRequest? request = null;
            importer.PickRequested += (_, args) => request = args;
            importer.OpenCommand.Execute(null);
            var source = importer.Sources.Single(source => source.Name == "1Remote");
            Assert.AreEqual(".json", source.Hint);
            source.ChooseCommand.Execute(null);

            Assert.IsNotNull(request);
            Assert.AreEqual(ImportFormat.OneRemoteJson, request.Format);
            CollectionAssert.AreEqual(
                new[] { "*.json" },
                request.Patterns.ToArray());
            importer.CloseCommand.Execute(null);
            importer.OpenCommand.Execute(null);
            Assert.IsFalse(
                importer.IsPickerResultCurrent(request!.Generation));
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public async Task Picker_AutoDoesNotOfferLegacyOneRemoteDatabases()
    {
        await RunUiAsync(() =>
        {
            using var importer = new HostImportViewModel(_importService);
            HostImportPickRequest? request = null;
            importer.PickRequested += (_, args) => request = args;
            importer.OpenCommand.Execute(null);
            importer.ChooseAutoCommand.Execute(null);

            Assert.IsNotNull(request);
            CollectionAssert.Contains(request.Patterns.ToArray(), "*.json");
            Assert.IsFalse(request.Patterns.Any(pattern =>
                pattern is "*.db" or "*.sqlite"));
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    [DataRow("Xshell", ImportFormat.Xshell, "*.xsh")]
    [DataRow("FinalShell", ImportFormat.FinalShell, "*_connect_config.json")]
    public async Task Picker_SessionSourcesSelectFolders(
        string name,
        ImportFormat format,
        string pattern)
    {
        await RunUiAsync(() =>
        {
            using var importer = new HostImportViewModel(_importService);
            HostImportPickRequest? request = null;
            importer.PickRequested += (_, args) => request = args;
            importer.OpenCommand.Execute(null);

            importer.Sources.Single(source => source.Name == name).ChooseCommand.Execute(null);

            Assert.IsNotNull(request);
            Assert.AreEqual(format, request.Format);
            Assert.IsTrue(request.IsFolder);
            Assert.AreEqual(pattern, request.Patterns.Single());
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    [DataRow(ImportFormat.Xshell, "Sessions/Lab/demo.xsh",
        "[CONNECTION]\nProtocol=SSH\nHost=lab.example.test\nPort=2200\n[CONNECTION:AUTHENTICATION]\nUserName=operator")]
    [DataRow(ImportFormat.FinalShell, "conn/Lab/demo_connect_config.json",
        "{\"type\":1,\"host\":\"lab.example.test\",\"port\":2200,\"user_name\":\"operator\"}")]
    public async Task SessionSource_ReimportUsesExistingHost(
        ImportFormat format,
        string relativePath,
        string content)
    {
        var fixture = Path.Combine(_testDirectory, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(fixture)!);
        await File.WriteAllTextAsync(fixture, content);

        await RunUiAsync(async () =>
        {
            using var importer = new HostImportViewModel(_importService);
            importer.OpenCommand.Execute(null);

            await importer.PreviewAsync([_testDirectory], format);

            Assert.AreEqual(ImportPlanState.New, importer.Rows.Single().Row.State);
            Assert.AreEqual(1, importer.PendingAddCount);
            await importer.CommitCommand.ExecuteAsync(null);
            Assert.AreEqual(1, importer.ResultAdded);

            importer.CloseCommand.Execute(null);
            importer.OpenCommand.Execute(null);
            await importer.PreviewAsync([_testDirectory], format);

            Assert.AreEqual(ImportPlanState.Existing, importer.Rows.Single().Row.State);
            Assert.AreEqual(0, importer.PendingAddCount);
            Assert.AreEqual(1, (await _service.ListAsync()).Count);
        });
    }

    [TestMethod]
    public async Task Picker_MobaXtermUsesItsOwnPatterns()
    {
        await RunUiAsync(() =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
            using var importer = new HostImportViewModel(_importService);
            HostImportPickRequest? request = null;
            importer.PickRequested += (_, args) => request = args;
            importer.OpenCommand.Execute(null);
            importer.Sources
                .Single(source => source.Name == "MobaXterm")
                .ChooseCommand
                .Execute(null);

            Assert.IsNotNull(request);
            Assert.AreEqual(ImportFormat.MobaXterm, request!.Format);
            CollectionAssert.AreEqual(
                new[] { "*.ini", "*.mxtsessions" },
                request.Patterns.ToArray());
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public async Task Picker_TabbyUsesYamlPatterns()
    {
        await RunUiAsync(() =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
            using var importer = new HostImportViewModel(_importService);
            HostImportPickRequest? request = null;
            importer.PickRequested += (_, args) => request = args;
            importer.OpenCommand.Execute(null);
            var tabby = importer.Sources
                .Single(source => source.Name == "Tabby");
            Assert.IsTrue(tabby.IsAvailable);
            tabby.ChooseCommand.Execute(null);

            Assert.IsNotNull(request);
            Assert.AreEqual(ImportFormat.Tabby, request!.Format);
            Assert.IsFalse(request.IsFolder);
            CollectionAssert.AreEqual(
                new[] { "*.yaml", "*.yml" },
                request.Patterns.ToArray());
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public async Task Preview_TabbyEncryptedConfigUsesLocalizedReason()
    {
        var path = Path.Combine(_testDirectory, "config.yaml");
        await File.WriteAllTextAsync(
            path,
            """
            encrypted: true
            vault: synthetic-vault-content
            """);

        await RunUiAsync(async () =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("zh-Hans"));
            using var importer = new HostImportViewModel(_importService);
            await importer.PreviewAsync([path], ImportFormat.Auto);

            Assert.IsTrue(importer.IsSourceState);
            Assert.AreEqual(
                Strings.Format(
                    "ImportPreviewFailedReason",
                    Strings.Get("ImportReasonNeedsReview")),
                importer.ErrorMessage);
        });
    }

    [TestMethod]
    public async Task Preview_TabbyRouteUsesUnsupportedRouteReason()
    {
        var path = Path.Combine(_testDirectory, "config.yaml");
        await File.WriteAllTextAsync(
            path,
            """
            profiles:
              - id: ssh:custom:routed
                type: ssh
                name: Routed
                options:
                  host: routed.example.test
                  user: operator
                  auth: "password"
                  jumpHost: ssh:custom:bastion
            """);

        await RunUiAsync(async () =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
            using var importer = new HostImportViewModel(_importService);
            await importer.PreviewAsync([path], ImportFormat.Tabby);

            var row = importer.Rows.Single();
            Assert.AreEqual(ImportPlanState.Blocked, row.Row.State);
            Assert.AreEqual(
                Strings.Get("ImportReasonUnsupportedRoute"),
                row.ReasonLabel);
            Assert.IsTrue(row.Row.Candidate.Diagnostics.Any(
                diagnostic => diagnostic.Code == "proxy-blocked"));
        });
    }

    [TestMethod]
    public async Task Preview_TabbyUnsupportedKeyUsesNeedsKeyReason()
    {
        var path = Path.Combine(_testDirectory, "config.yaml");
        await File.WriteAllTextAsync(
            path,
            """
            profiles:
              - id: ssh:custom:unsupported-key
                type: ssh
                name: Unsupported key
                options:
                  host: unsupported-key.example.test
                  user: operator
                  auth: publicKey
                  privateKeys:
                    - 'vault://identity'
            """);

        await RunUiAsync(async () =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
            using var importer = new HostImportViewModel(_importService);
            await importer.PreviewAsync([path], ImportFormat.Tabby);

            var row = importer.Rows.Single();
            Assert.AreEqual(ImportPlanState.Blocked, row.Row.State);
            Assert.AreEqual(
                Strings.Get("ImportReasonNeedsKey"),
                row.ReasonLabel);
            Assert.IsTrue(row.Row.Candidate.Diagnostics.Any(
                diagnostic => diagnostic.Code == "tabby-key-unsupported"));
        });
    }

    [TestMethod]
    public async Task UnsupportedAuthenticationExplainsTheSourceCannotBeImported()
    {
        var path = Path.Combine(_testDirectory, "config.yaml");
        await File.WriteAllTextAsync(path,
            "profiles:\n  - type: ssh\n    name: Agent identity\n    options:\n      host: agent.example.test\n      user: alice\n      auth: agent\n");

        await RunUiAsync(async () =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("zh-Hans"));
            using var importer = new HostImportViewModel(_importService);
            await importer.PreviewAsync([path], ImportFormat.Tabby);

            var row = importer.Rows.Single();
            Assert.IsFalse(row.IsSelectable);
            Assert.AreEqual(Strings.Get("ImportReasonUnsupportedAuthentication"), row.ReasonLabel);
        });
    }

    [TestMethod]
    public async Task Preview_TabbyMalformedConfigUsesGenericLocalizedReason()
    {
        var path = Path.Combine(_testDirectory, "config.yaml");
        await File.WriteAllTextAsync(
            path,
            "profiles:\n  - id: ssh:broken\n   options: [");

        await RunUiAsync(async () =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("zh-Hans"));
            using var importer = new HostImportViewModel(_importService);
            await importer.PreviewAsync([path], ImportFormat.Tabby);

            Assert.IsTrue(importer.IsSourceState);
            Assert.AreEqual(
                Strings.Format(
                    "ImportPreviewFailedReason",
                    Strings.Get("ImportReasonFormatUnknown")),
                importer.ErrorMessage);
        });
    }

    [TestMethod]
    public async Task Picker_SecureCrtUsesItsSessionFolder()
    {
        await RunUiAsync(() =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
            using var importer = new HostImportViewModel(_importService);
            HostImportPickRequest? request = null;
            importer.PickRequested += (_, args) => request = args;
            importer.OpenCommand.Execute(null);
            importer.Sources
                .Single(source => source.Name == "SecureCRT")
                .ChooseCommand
                .Execute(null);

            Assert.IsNotNull(request);
            Assert.AreEqual(ImportFormat.SecureCrt, request!.Format);
            Assert.IsTrue(request.IsFolder);
            Assert.AreEqual("SecureCRT", request.Title);
            CollectionAssert.AreEqual(
                new[] { "*.ini" },
                request.Patterns.ToArray());
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public async Task Preview_SecureCrtKeepsGroupsAndBlocksFirewallRoutes()
    {
        var sessionsPath = Path.Combine(_testDirectory, "Sessions");
        var directPath = Path.Combine(
            sessionsPath,
            "Production",
            "Web",
            "web.ini");
        var routedPath = Path.Combine(
            sessionsPath,
            "Production",
            "routed.ini");
        Directory.CreateDirectory(Path.GetDirectoryName(directPath)!);
        await File.WriteAllTextAsync(
            directPath,
            """
            S:"Protocol Name"=SSH2
            S:"Hostname"=web.example.test
            D:"[SSH2] Port"=00000898
            S:"Username"=deploy
            """);
        await File.WriteAllTextAsync(
            routedPath,
            """
            S:"Protocol Name"=SSH2
            S:"Hostname"=routed.example.test
            S:"Username"=operator
            S:"Firewall Name"=Office proxy
            """);

        await RunUiAsync(async () =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
            using var importer = new HostImportViewModel(_importService);
            await importer.PreviewAsync([sessionsPath], ImportFormat.SecureCrt);

            var direct = importer.Rows.Single(row => row.Name == "web");
            Assert.AreEqual(ImportPlanState.New, direct.Row.State);
            Assert.AreEqual(
                "Production/Web",
                direct.Row.Candidate.Host.GroupPath);

            var routed = importer.Rows.Single(row => row.Name == "routed");
            Assert.AreEqual(ImportPlanState.Blocked, routed.Row.State);
            Assert.AreEqual(
                Strings.Get("ImportReasonUnsupportedRoute"),
                routed.ReasonLabel);
        });
    }

    private static HostProfile CreateHost(
        string name,
        string address,
        string groupPath,
        params string[] tags)
    {
        return new HostProfile
        {
            Name = name,
            Address = address,
            Port = 22,
            Username = "operator",
            Protocol = ConnectionProtocol.Ssh,
            GroupPath = groupPath,
            Tags = tags
        };
    }

    private string WriteCsv(string content)
    {
        var path = Path.Combine(
            _testDirectory,
            $"{Guid.NewGuid():N}.csv");
        File.WriteAllText(path, content);
        return path;
    }

    private static string MobaSshSession(
        string name,
        string address,
        string proxyType)
    {
        var fields = Enumerable
            .Repeat(string.Empty, 27)
            .ToArray();
        fields[0] = "0";
        fields[1] = address;
        fields[2] = "22";
        fields[3] = "operator";
        fields[19] = proxyType;
        return $"[Bookmarks]\r\n{name}=#109#{string.Join('%', fields)}";
    }

    private static async Task<TKCode.Arc.Dialog> OpenImportAsync(Window window)
    {
        var tools = FindNamed<TKCode.Arc.DropdownMenu>(window, "HostToolsMenu");
        tools.IsOpen = true;
        await WaitUntilAsync(() => tools.Menu.IsOpen, "Host actions did not open.");
        tools.Items.OfType<TKCode.Arc.MenuEntry>().Single(entry =>
            entry.Header?.ToString() == Strings.Get("ImportHosts")).PerformClick();
        await WaitUntilAsync(
            () => FindNamedOrDefault<TKCode.Arc.Dialog>(
                window,
                "HostImportDialog") is { IsOpen: true },
            "The host import dialog did not open.");
        return FindNamed<TKCode.Arc.Dialog>(window, "HostImportDialog");
    }

    private static TKCode.Arc.Button? FindSourceButton(
        Visual root,
        string sourceName)
    {
        return root
            .GetVisualDescendants()
            .OfType<TKCode.Arc.Button>()
            .SingleOrDefault(button =>
                AutomationProperties.GetName(button) == sourceName);
    }

    private static void AssertLocalizedPreview(
        HostImportViewModel importer,
        string sourcePath,
        CultureInfo culture)
    {
        var fileName = Path.GetFileName(sourcePath);
        var existingRow = importer.Rows.Single(
            row => row.Name == "Existing host");
        var newRow = importer.Rows.Single(
            row => row.Name == "New host");
        var blockedRow = importer.Rows.Single(
            row => row.Name == "Blocked host");

        Assert.AreEqual(
            Strings.Get("ImportStateExisting", culture),
            existingRow.StatusLabel);
        Assert.AreEqual(
            Strings.Get("ImportReasonExistingDiff", culture),
            existingRow.ReasonLabel);
        Assert.AreEqual(
            LocalizedFormat(
                "ImportGroupSummaryExisting",
                culture,
                "Office",
                "Override/Team"),
            existingRow.GroupLabel);
        Assert.AreEqual(
            Strings.Get("ImportHideDifferences", culture),
            existingRow.DetailsLabel);
        Assert.AreEqual(
            Strings.Get("Group", culture),
            existingRow.Differences.Single(
                difference =>
                    difference.Field == ImportUpdateFields.Group).Label);
        Assert.AreEqual(
            Strings.Get("Tags", culture),
            existingRow.Differences.Single(
                difference =>
                    difference.Field == ImportUpdateFields.Tags).Label);

        Assert.AreEqual(
            Strings.Get("ImportStateNew", culture),
            newRow.StatusLabel);
        Assert.AreEqual(
            Strings.Get("ImportReasonNew", culture),
            newRow.ReasonLabel);
        Assert.AreEqual(
            Strings.Get("ImportSelectToAdd", culture),
            newRow.SelectLabel);
        Assert.AreEqual(
            LocalizedFormat(
                "ImportConnectionSummary",
                culture,
                "SSH",
                "new.example.test",
                "22",
                "operator"),
            newRow.ConnectionLabel);
        Assert.AreEqual(
            LocalizedFormat(
                "ImportGroupSummaryNew",
                culture,
                "Override/Team"),
            newRow.GroupLabel);
        Assert.AreEqual(
            ExpectedOrigin(
                newRow.Row.Candidate.Location,
                culture),
            newRow.OriginLabel);

        Assert.AreEqual(
            Strings.Get("ImportStateBlocked", culture),
            blockedRow.StatusLabel);
        Assert.AreEqual(
            Strings.Get("ImportReasonUnsupportedRoute", culture),
            blockedRow.ReasonLabel);
        Assert.IsFalse(blockedRow.IsSelected);

        var diagnostic = importer.PlanDiagnostics.Single();
        Assert.AreEqual(
            Strings.Get("ImportReasonUnsupportedRoute", culture),
            diagnostic.Message);
        Assert.AreEqual(
            ExpectedOrigin(diagnostic.Location, culture),
            diagnostic.Origin);
        Assert.AreEqual(
            LocalizedFormat(
                "ImportSourceSummary",
                culture,
                fileName),
            importer.SourceSummaryLabel);
        Assert.AreEqual(
            LocalizedFormat(
                "ImportPlanSummary",
                culture,
                3,
                2),
            importer.PlanSummaryLabel);
        Assert.AreEqual(
            Strings.Get("ImportPendingTitle", culture),
            importer.PendingTitle);
        Assert.AreEqual(
            LocalizedFormat(
                "ImportCountAdded",
                culture,
                1),
            importer.PendingAddLabel);
        Assert.AreEqual(
            LocalizedFormat(
                "ImportCountUpdated",
                culture,
                1),
            importer.PendingUpdateLabel);
        Assert.AreEqual(
            LocalizedFormat(
                "ImportCountSkipped",
                culture,
                1),
            importer.PendingSkipLabel);
        Assert.AreEqual(
            LocalizedFormat(
                "ImportConfirmCount",
                culture,
                2),
            importer.CommitLabel);
    }

    private static void AssertLocalizedResult(
        HostImportViewModel importer,
        string sourcePath,
        CultureInfo culture)
    {
        Assert.AreEqual(
            LocalizedFormat(
                "ImportResultAdded",
                culture,
                1),
            importer.ResultAddedLabel);
        Assert.AreEqual(
            LocalizedFormat(
                "ImportResultUpdated",
                culture,
                1),
            importer.ResultUpdatedLabel);
        Assert.AreEqual(
            LocalizedFormat(
                "ImportResultSkipped",
                culture,
                1),
            importer.ResultSkippedLabel);
        Assert.AreEqual(
            LocalizedFormat(
                "ImportResultFailed",
                culture,
                0),
            importer.ResultFailedLabel);
        Assert.AreEqual(
            LocalizedFormat(
                "ImportResultSkippedDetail",
                culture,
                0,
                1),
            importer.ResultSkippedDetail);
        Assert.AreEqual(
            Strings.Get("ImportDiagnosticsTitle", culture),
            importer.DiagnosticsTitle);

        var diagnostic = importer.ResultDiagnostics.Single();
        Assert.AreEqual(
            Strings.Get("ImportReasonUnsupportedRoute", culture),
            diagnostic.Message);
        Assert.AreEqual(
            ExpectedOrigin(
                new ImportSourceLocation(
                    sourcePath,
                    4),
                culture),
            diagnostic.Origin);
    }

    private static string ExpectedOrigin(
        ImportSourceLocation location,
        CultureInfo culture)
    {
        var fileName = Path.GetFileName(location.SourceName);
        var origin = location.Line is { } line
            ? LocalizedFormat(
                "ImportOriginLine",
                culture,
                fileName,
                line)
            : fileName;
        return LocalizedFormat(
            "ImportOriginLabel",
            culture,
            origin);
    }

    private static string LocalizedFormat(
        string key,
        CultureInfo culture,
        params object?[] arguments)
    {
        return string.Format(
            culture,
            Strings.Get(key, culture),
            arguments);
    }

    private async Task AssertImportStateUnchangedAsync(
        HostImportViewModel importer,
        HostImportPlan? plan,
        IReadOnlyList<HostImportRowViewModel> rows,
        int hostCount)
    {
        Assert.AreSame(plan, importer.CurrentPlan);
        Assert.AreSame(rows, importer.Rows);
        Assert.IsTrue(importer.Rows.Single(
            row => row.Name == "New host").IsSelected);
        Assert.AreEqual(
            2,
            importer.Rows.Single(
                row => row.Name == "Existing host")
                .Differences.Count(
                    difference => difference.IsSelected));
        Assert.IsTrue(
            importer.Rows.Single(
                row => row.Name == "Existing host").IsExpanded);
        Assert.AreEqual(
            hostCount,
            (await _service.ListAsync()).Count);
    }

    private async Task<HostSnapshot[]> SnapshotHostsAsync()
    {
        return (await _service.ListAsync())
            .Select(host => new HostSnapshot(
                host.Id,
                host.Revision,
                host.Name,
                host.Address,
                host.GroupPath,
                host.Tags.ToArray()))
            .OrderBy(host => host.Id)
            .ToArray();
    }

    private async Task AssertHostsUnchangedAsync(
        IReadOnlyList<HostSnapshot> expected)
    {
        var actual = await SnapshotHostsAsync();
        Assert.AreEqual(expected.Count, actual.Length);
        for (var index = 0; index < expected.Count; index++)
        {
            Assert.AreEqual(
                expected[index].Id,
                actual[index].Id);
            Assert.AreEqual(
                expected[index].Revision,
                actual[index].Revision);
            Assert.AreEqual(
                expected[index].Name,
                actual[index].Name);
            Assert.AreEqual(
                expected[index].Address,
                actual[index].Address);
            Assert.AreEqual(
                expected[index].GroupPath,
                actual[index].GroupPath);
            CollectionAssert.AreEqual(
                expected[index].Tags.ToArray(),
                actual[index].Tags.ToArray());
        }
    }

    private static bool HasText(
        Visual root,
        string text)
    {
        return root.GetVisualDescendants()
            .OfType<TextBlock>()
            .Any(textBlock =>
                textBlock.IsEffectivelyVisible &&
                string.Equals(
                    textBlock.Text,
                    text,
                    StringComparison.Ordinal));
    }

    private static async Task SettleAsync()
    {
        Dispatcher.UIThread.RunJobs();
        await Task.Delay(20);
        Dispatcher.UIThread.RunJobs();
    }

    private static void CaptureScreenshot(
        Window window,
        string directory,
        string fileName,
        int expectedWidth = 1440,
        int expectedHeight = 900)
    {
        Dispatcher.UIThread.RunJobs();
        using var frame = window.CaptureRenderedFrame();
        if (frame is null)
        {
            Assert.Fail($"No rendered frame was captured for {fileName}.");
            return;
        }

        Assert.AreEqual(expectedWidth, frame.PixelSize.Width, $"{fileName} width");
        Assert.AreEqual(expectedHeight, frame.PixelSize.Height, $"{fileName} height");
        var path = Path.Combine(directory, fileName);
        frame.Save(path);
        Assert.IsTrue(
            new FileInfo(path).Length > 1024,
            $"{fileName} should contain rendered content.");
    }

    private static void AssertImportFitsWindow(
        Window window,
        TKCode.Arc.Dialog dialog,
        HostImportViewModel importer,
        bool isResultState)
    {
        Assert.AreEqual(900d, window.ClientSize.Width, 0.5);
        Assert.AreEqual(600d, window.ClientSize.Height, 0.5);
        Assert.IsTrue(dialog.IsOpen);
        var surface = dialog.Surface;
        Assert.IsNotNull(surface);
        Assert.IsTrue(surface.IsEffectivelyVisible);
        AssertInsideWindow(window, surface, "import dialog");

        var buttons = window
            .GetVisualDescendants()
            .OfType<TKCode.Arc.Button>()
            .Where(button => button.IsEffectivelyVisible)
            .ToArray();
        if (isResultState)
        {
            Assert.IsTrue(importer.IsResultState);
            AssertInsideWindow(
                window,
                buttons.Single(button => Equals(button.Content, Strings.Get("Close"))),
                "result close button");
            return;
        }

        Assert.IsTrue(importer.IsPreviewState);
        Assert.IsTrue(importer.HasPendingSummary);
        AssertInsideWindow(
            window,
            buttons.Single(button => Equals(button.Content, importer.CommitLabel)),
            "commit button");
        AssertInsideWindow(
            window,
            buttons.Single(button => Equals(button.Content, Strings.Get("Cancel"))),
            "cancel button");
        var pendingTitle = window
            .GetVisualDescendants()
            .OfType<TextBlock>()
            .Single(textBlock =>
                textBlock.IsEffectivelyVisible &&
                textBlock.Text == importer.PendingTitle);
        AssertInsideWindow(window, pendingTitle, "pending summary");
    }

    private static void AssertInsideWindow(
        Window window,
        Control control,
        string label)
    {
        var origin = control.TranslatePoint(new Point(0, 0), window);
        Assert.IsNotNull(origin, $"{label} is not attached to the window.");
        Assert.IsTrue(control.Bounds.Width > 0, $"{label} has no width.");
        Assert.IsTrue(control.Bounds.Height > 0, $"{label} has no height.");
        Assert.IsTrue(origin.Value.X >= -0.5, $"{label} starts left of the window.");
        Assert.IsTrue(origin.Value.Y >= -0.5, $"{label} starts above the window.");
        var right = origin.Value.X + control.Bounds.Width;
        var bottom = origin.Value.Y + control.Bounds.Height;
        Assert.IsTrue(
            right <= window.ClientSize.Width + 0.5,
            $"{label} extends past the window's right edge. " +
            $"Bounds=({origin.Value.X:0.##},{origin.Value.Y:0.##}) " +
            $"{control.Bounds.Width:0.##}x{control.Bounds.Height:0.##}, " +
            $"window={window.ClientSize.Width:0.##}x{window.ClientSize.Height:0.##}.");
        Assert.IsTrue(
            bottom <= window.ClientSize.Height + 0.5,
            $"{label} extends past the window's bottom edge. " +
            $"Bounds=({origin.Value.X:0.##},{origin.Value.Y:0.##}) " +
            $"{control.Bounds.Width:0.##}x{control.Bounds.Height:0.##}, " +
            $"window={window.ClientSize.Width:0.##}x{window.ClientSize.Height:0.##}.");
    }

    private static T FindNamed<T>(Visual root, string name)
        where T : Control
    {
        return FindNamedOrDefault<T>(root, name)
            ?? throw new AssertFailedException(
                $"The control '{name}' was not found.");
    }

    private static T? FindNamedOrDefault<T>(Visual root, string name)
        where T : Control
    {
        return root.GetVisualDescendants()
            .OfType<T>()
            .SingleOrDefault(control => control.Name == name);
    }

    private static async Task WaitUntilAsync(
        Func<bool> condition,
        string failureMessage)
    {
        var stopwatch = Stopwatch.StartNew();
        while (!condition())
        {
            if (stopwatch.Elapsed > TimeSpan.FromSeconds(10))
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
            if (File.Exists(Path.Combine(directory.FullName, "Remote.slnx")))
            {
                return directory.FullName;
            }
        }

        throw new DirectoryNotFoundException(
            "Could not locate the repository root.");
    }

    private static Task RunUiAsync(Func<Task> action)
    {
        return UiTestRunner.RunAsync(action);
    }

    private sealed record HostSnapshot(
        Guid Id,
        long Revision,
        string Name,
        string Address,
        string GroupPath,
        IReadOnlyList<string> Tags);
}
