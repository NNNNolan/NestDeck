using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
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
using NestDeck.Resources;
using NestDeck.Models.Sftp;
using NestDeck.Platform;
using NestDeck.Styles;
using NestDeck.ViewModels.Sftp;
using NestDeck.ViewModels.Workspace;
using NestDeck.Views.Launcher;
using NestDeck.Views.Workspace;
using TKCode.Terminal.Avalonia;

namespace NestDeck.UI.Tests;

[TestClass]
public sealed class QuickLauncherIntegrationTests
{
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
    public async Task HostPageEntry_OpensOneLauncherAndWorkspaceCloseClosesIt()
    {
        var host = await CreateSshHostAsync("Atlas", "192.0.2.20");

        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var workspace = new WorkspaceViewModel(_service, new UiSshConnectionFactory());
            var window = new WorkspaceWindow(workspace);
            var closed = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            window.Closed += (_, _) => closed.TrySetResult();

            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();

                workspace.HostLibrary.ShowQuickLauncherCommand.Execute(null);
                workspace.HostLibrary.ShowQuickLauncherCommand.Execute(null);
                var launcher = window.LauncherWindow;
                Assert.IsNotNull(launcher);
                await WaitUntilAsync(
                    () => workspace.QuickLauncher.IsLoaded &&
                          workspace.QuickLauncher.Results.Count == 1 &&
                          workspace.QuickLauncher.SelectedResult?.HostId == host.Id,
                    "The launcher did not load the host.");

                workspace.QuickLauncher.Query = "atlas";
                window.Position = new PixelPoint(127, 105);
                launcher.Position = new PixelPoint(14, 24);
                workspace.HostLibrary.ShowQuickLauncherCommand.Execute(null);
                Assert.AreSame(launcher, window.LauncherWindow);
                var screen = window.Screens.Primary!;
                var area = screen.WorkingArea;
                Assert.AreEqual(area.X + (int)Math.Round((area.Width - launcher.Width * screen.Scaling) / 2),
                    launcher.Position.X);
                Assert.AreEqual(string.Empty, workspace.QuickLauncher.Query);
                await WaitUntilAsync(
                    () => HasFocusedEmptySearch(launcher),
                    "The repeated launcher entry did not clear and focus search.");

                window.Close();
                await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.IsFalse(launcher.IsVisible);
                Assert.IsNull(window.LauncherWindow);
            }
            finally
            {
                await workspace.DisposeAsync();
                if (window.IsVisible)
                {
                    window.Close();
                    await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
                }
            }
        });
    }

    [TestMethod]
    public async Task LauncherCommit_RestoresWorkspaceAndConnectsSelectedHost()
    {
        var host = await CreateSshHostAsync("Atlas", "192.0.2.21");
        var factory = new UiSshConnectionFactory();
        factory.EnqueueConnection(
            new FakeSshSessionConnection(new FakeSshTerminalChannel()));

        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var workspace = new WorkspaceViewModel(_service, factory);
            var window = new WorkspaceWindow(workspace);
            var closed = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            window.Closed += (_, _) => closed.TrySetResult();

            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                workspace.HostLibrary.ShowQuickLauncherCommand.Execute(null);
                var launcher = window.LauncherWindow;
                Assert.IsNotNull(launcher);
                await WaitUntilAsync(
                    () => workspace.QuickLauncher.IsLoaded &&
                          workspace.QuickLauncher.SelectedResult?.HostId == host.Id,
                    "The launcher did not select the host.");

                PressKey(launcher, Key.Enter, PhysicalKey.Enter);
                await WaitUntilAsync(
                    () => factory.ConnectCount == 1 &&
                          workspace.SelectedSession?.IsConnected == true,
                    "The launcher did not run the shared SSH connection flow.");

                Assert.IsTrue(window.IsVisible);
                Assert.AreEqual(host.Id, workspace.SelectedSession!.Host.Id);
                Assert.IsTrue(workspace.IsSessionVisible);
                Assert.IsFalse(launcher.IsVisible);
            }
            finally
            {
                await workspace.DisposeAsync();
                if (window.IsVisible)
                {
                    window.Close();
                    await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
                }
            }
        });
    }

    [TestMethod]
    public async Task LauncherOpen_OpensIndependentSshTabsAndReplacesChangedEndpoint()
    {
        var host = await CreateSshHostAsync("Atlas", "192.0.2.22");
        var factory = new UiSshConnectionFactory();
        factory.EnqueueConnection(
            new FakeSshSessionConnection(new FakeSshTerminalChannel()));
        factory.EnqueueConnection(
            new FakeSshSessionConnection(new FakeSshTerminalChannel()));
        factory.EnqueueConnection(
            new FakeSshSessionConnection(new FakeSshTerminalChannel()));

        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var workspace = new WorkspaceViewModel(_service, factory);
            try
            {
                await workspace.OpenHostFromLauncherAsync(host.Id);
                var first = workspace.SelectedSession;
                Assert.IsNotNull(first);
                Assert.AreEqual(1, factory.ConnectCount);

                await workspace.OpenHostFromLauncherAsync(host.Id);
                var second = workspace.SelectedSession;
                Assert.IsNotNull(second);
                Assert.AreNotSame(first, second);
                Assert.AreEqual(2, factory.ConnectCount);
                Assert.AreEqual(2, workspace.Sessions.Count);
                Assert.IsTrue(first.IsConnected);
                Assert.IsTrue(second.IsConnected);

                var current = await _service.GetAsync(host.Id);
                Assert.IsNotNull(current);
                var changed = await _service.UpdateAsync(current with
                {
                    Address = "192.0.2.23"
                });
                await workspace.OpenHostFromLauncherAsync(changed.Id);

                var third = workspace.SelectedSession;
                Assert.IsNotNull(third);
                Assert.AreNotSame(first, third);
                Assert.AreNotSame(second, third);
                Assert.AreEqual(3, factory.ConnectCount);
                Assert.AreEqual(3, workspace.Sessions.Count);
            }
            finally
            {
                await workspace.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task LauncherOpen_WhileConnecting_OpensSecondSshTab()
    {
        var host = await CreateSshHostAsync("Atlas", "192.0.2.26");
        var firstRelease = new TaskCompletionSource<ISshSessionConnection>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var secondRelease = new TaskCompletionSource<ISshSessionConnection>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = new UiSshConnectionFactory();
        factory.Enqueue((_, _, _, _) => new ValueTask<ISshSessionConnection>(firstRelease.Task));
        factory.Enqueue((_, _, _, _) => new ValueTask<ISshSessionConnection>(secondRelease.Task));

        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var workspace = new WorkspaceViewModel(_service, factory);
            try
            {
                var firstOpen = workspace.OpenHostFromLauncherAsync(host.Id);
                await WaitUntilAsync(
                    () => workspace.Sessions.Count == 1 &&
                          workspace.Sessions[0].IsBusy,
                    "The first launcher connection did not start.");
                var first = workspace.Sessions[0];

                var secondOpen = workspace.OpenHostFromLauncherAsync(host.Id);
                await WaitUntilAsync(
                    () => workspace.Sessions.Count == 2 &&
                          workspace.Sessions[1].IsBusy,
                    "The second launcher connection did not start.");
                var second = workspace.Sessions[1];

                Assert.AreNotSame(first, second);
                Assert.AreSame(second, workspace.SelectedSession);
                Assert.AreEqual(2, factory.ConnectCount);

                firstRelease.SetResult(
                    new FakeSshSessionConnection(new FakeSshTerminalChannel()));
                secondRelease.SetResult(
                    new FakeSshSessionConnection(new FakeSshTerminalChannel()));
                await firstOpen;
                await secondOpen;
                Assert.IsTrue(first.IsConnected);
                Assert.IsTrue(second.IsConnected);
            }
            finally
            {
                firstRelease.TrySetCanceled();
                secondRelease.TrySetCanceled();
                await workspace.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task LauncherOpen_ReusesRdpVncTelnetAndSerialSessions()
    {
        var rdp = await CreateHostAsync("Desktop", "rdp.test", 3389, ConnectionProtocol.Rdp);
        var vnc = await CreateHostAsync("Console", "vnc.test", 5900, ConnectionProtocol.Vnc);
        var telnet = await CreateHostAsync("Switch", "telnet.test", 23, ConnectionProtocol.Telnet);
        var serial = await CreateHostAsync("Serial", "COM7", 1, ConnectionProtocol.Serial);
        var rdpFactory = new UiRdpConnectionFactory();
        rdpFactory.EnqueueConnection(new FakeRdpSessionConnection());
        var vncFactory = new UiVncSessionFactory(new FakeVncSession());
        var terminalFactory = new UiTerminalConnectionFactory(
            new FakeTerminalSession(),
            new FakeSerialTerminalSession { PortName = "COM7" });

        await RunUiAsync(async () =>
        {
            UseTestTheme();
            await using var workspace = new WorkspaceViewModel(
                _service,
                new UiSshConnectionFactory(),
                rdpFactory: rdpFactory,
                terminalFactory: terminalFactory,
                vncFactory: vncFactory);

            await workspace.OpenHostFromLauncherAsync(rdp.Id);
            var rdpSession = workspace.SelectedRdpSession;
            Assert.IsNotNull(rdpSession);
            await workspace.OpenHostFromLauncherAsync(rdp.Id);
            Assert.AreSame(rdpSession, workspace.SelectedRdpSession);
            Assert.AreEqual(1, rdpFactory.CreateCount);

            await workspace.OpenHostFromLauncherAsync(vnc.Id);
            var vncSession = workspace.SelectedVncSession;
            Assert.IsNotNull(vncSession);
            await workspace.OpenHostFromLauncherAsync(vnc.Id);
            Assert.AreSame(vncSession, workspace.SelectedVncSession);
            Assert.AreEqual(1, vncFactory.ConnectCount);

            await workspace.OpenHostFromLauncherAsync(telnet.Id);
            var telnetSession = workspace.SelectedTerminalSession;
            Assert.IsNotNull(telnetSession);
            await workspace.OpenHostFromLauncherAsync(telnet.Id);
            Assert.AreSame(telnetSession, workspace.SelectedTerminalSession);

            await workspace.OpenHostFromLauncherAsync(serial.Id);
            var serialSession = workspace.SelectedTerminalSession;
            Assert.IsNotNull(serialSession);
            await workspace.OpenHostFromLauncherAsync(serial.Id);
            Assert.AreSame(serialSession, workspace.SelectedTerminalSession);
            Assert.AreEqual(2, terminalFactory.ConnectCount);
            Assert.AreEqual(4, workspace.Tabs.Count);
        });
    }

    [TestMethod]
    public async Task LauncherOpen_ReusesMatchingSftpPane()
    {
        var localDirectory = Path.Combine(_testDirectory, "sftp-local");
        Directory.CreateDirectory(localDirectory);
        var host = await CreateSshHostAsync(
            "Files",
            "192.0.2.24",
            new SshOptions
            {
                DefaultEntry = SshDefaultEntry.Sftp,
                SftpStartupPath = "/srv/app"
            });
        var factory = new LauncherTestSftpFactory();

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
            try
            {
                await workspace.OpenHostFromLauncherAsync(host.Id);
                var pane = browser.Panes.Single(
                    candidate => candidate.Host?.Id == host.Id);
                var session = factory.LastSession;
                Assert.IsNotNull(session);
                Assert.IsTrue(pane.IsReady);
                Assert.IsFalse(session.IsDisposed);

                await workspace.OpenHostFromLauncherAsync(host.Id);

                Assert.AreEqual(1, factory.ConnectCount);
                Assert.IsTrue(pane.IsReady);
                Assert.IsFalse(session.IsDisposed);
            }
            finally
            {
                await workspace.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task LauncherOpen_SameEndpointDifferentHostIds_UsesSeparateSftpPanes()
    {
        var localDirectory = Path.Combine(_testDirectory, "sftp-local-distinct");
        Directory.CreateDirectory(localDirectory);
        var firstHost = await CreateSshHostAsync(
            "First files",
            "192.0.2.28",
            new SshOptions
            {
                DefaultEntry = SshDefaultEntry.Sftp,
                SftpStartupPath = "/srv/app"
            });
        var secondHost = await CreateSshHostAsync(
            "Second files",
            "192.0.2.28",
            new SshOptions
            {
                DefaultEntry = SshDefaultEntry.Sftp,
                SftpStartupPath = "/srv/app"
            });
        var factory = new LauncherTestSftpFactory();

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
            try
            {
                await workspace.OpenHostFromLauncherAsync(firstHost.Id);
                var firstPane = browser.Panes.Single(
                    pane => pane.Host?.Id == firstHost.Id);

                await workspace.OpenHostFromLauncherAsync(secondHost.Id);
                var secondPane = browser.Panes.Single(
                    pane => pane.Host?.Id == secondHost.Id);

                Assert.AreNotSame(firstPane, secondPane);
                Assert.AreEqual(2, factory.ConnectCount);
                Assert.IsTrue(firstPane.IsReady);
                Assert.IsTrue(secondPane.IsReady);
            }
            finally
            {
                await workspace.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task LauncherOpen_WhenSftpPanesFull_KeepsSessionsAndShowsNotice()
    {
        var localDirectory = Path.Combine(_testDirectory, "sftp-local-full");
        Directory.CreateDirectory(localDirectory);
        var hosts = new List<HostProfile>();
        for (var index = 0; index < 4; index++)
        {
            hosts.Add(await CreateSshHostAsync(
                $"Files {index + 1}",
                $"192.0.2.{40 + index}",
                new SshOptions
                {
                    DefaultEntry = SshDefaultEntry.Sftp,
                    SftpStartupPath = "/srv/app"
                }));
        }

        var factory = new LauncherTestSftpFactory();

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
            try
            {
                await workspace.OpenHostFromLauncherAsync(hosts[0].Id);
                await workspace.OpenHostFromLauncherAsync(hosts[1].Id);
                await workspace.OpenHostFromLauncherAsync(hosts[2].Id);

                Assert.AreEqual(3, factory.ConnectCount);
                Assert.AreEqual(4, browser.Panes.Count);
                var sessions = factory.Sessions.ToArray();
                var remotePanes = browser.Panes
                    .Where(pane => pane.Host is not null)
                    .ToArray();
                Assert.AreEqual(3, remotePanes.Length);
                Assert.IsTrue(remotePanes.All(pane => pane.IsReady));
                Assert.IsTrue(sessions.All(session => !session.IsDisposed));

                await workspace.OpenHostFromLauncherAsync(hosts[3].Id);

                Assert.AreEqual(3, factory.ConnectCount);
                Assert.AreEqual(4, browser.Panes.Count);
                Assert.AreEqual(SftpText.PaneLimit, browser.Notice);
                Assert.IsTrue(remotePanes.All(pane => pane.IsReady));
                Assert.IsTrue(sessions.All(session => !session.IsDisposed));
                Assert.IsFalse(browser.Panes.Any(pane => pane.Host?.Id == hosts[3].Id));
            }
            finally
            {
                await workspace.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task DeletedLauncherHost_ReturnsToHostPageWithNotice()
    {
        var host = await CreateSshHostAsync("Atlas", "192.0.2.25");

        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var workspace = new WorkspaceViewModel(_service, new UiSshConnectionFactory());
            try
            {
                await workspace.HostLibrary.InitializeAsync();
                await _service.DeleteAsync(host.Id, host.Revision);

                await workspace.OpenHostFromLauncherAsync(host.Id);

                Assert.IsTrue(workspace.IsHostLibraryVisible);
                Assert.AreEqual(
                    Strings.Get("HostDeleted"),
                    workspace.HostLibrary.ErrorMessage);
                Assert.AreEqual(0, workspace.Sessions.Count);
            }
            finally
            {
                await workspace.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task AltM_FromFocusedTerminal_ClearsAndFocusesLauncherSearchWithoutTerminalInput()
    {
        var host = await CreateSshHostAsync("Atlas", "192.0.2.27");
        var channel = new FakeSshTerminalChannel();
        var factory = new UiSshConnectionFactory();
        factory.EnqueueConnection(new FakeSshSessionConnection(channel));

        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var workspace = new WorkspaceViewModel(_service, factory);
            var window = new WorkspaceWindow(workspace);
            var closed = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            window.Closed += (_, _) => closed.TrySetResult();

            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                await workspace.ConnectHostAsync(host);
                await WaitUntilAsync(
                    () => workspace.SelectedSession?.IsConnected == true &&
                          window.GetVisualDescendants()
                              .OfType<TerminalView>()
                              .Any(terminal => terminal.IsFocused),
                    "The terminal did not receive focus.");
                var writesBefore = channel.Writes.Count;

                workspace.QuickLauncher.Query = "previous search";
                PressKey(
                    window,
                    Key.M,
                    PhysicalKey.M,
                    RawInputModifiers.Alt,
                    string.Empty);
                await WaitUntilAsync(
                    () => window.LauncherWindow?.IsVisible == true &&
                          workspace.QuickLauncher.IsLoaded,
                    "Alt+M did not open the launcher.");
                var launcher = window.LauncherWindow;
                Assert.IsNotNull(launcher);
                Assert.AreEqual(string.Empty, workspace.QuickLauncher.Query);
                await WaitUntilAsync(
                    () => HasFocusedEmptySearch(launcher),
                    "The shortcut did not clear and focus the launcher search.");
                AssertOnlyFocusReportsSince(channel, writesBefore);

                workspace.QuickLauncher.Query = "missing";
                var content = launcher.Content as Grid;
                Assert.IsNotNull(content);
                var otherInput = new TextBox();
                content.Children.Add(otherInput);
                Dispatcher.UIThread.RunJobs();
                Assert.IsTrue(otherInput.Focus());
                PressKey(
                    launcher,
                    Key.M,
                    PhysicalKey.M,
                    RawInputModifiers.Alt,
                    string.Empty);

                Assert.AreSame(launcher, window.LauncherWindow);
                Assert.AreEqual(string.Empty, workspace.QuickLauncher.Query);
                await WaitUntilAsync(
                    () => HasFocusedEmptySearch(launcher) &&
                          workspace.QuickLauncher.SelectedResult?.HostId == host.Id,
                    "The repeated shortcut did not reset the query, results and search focus.");
                content.Children.Remove(otherInput);
                workspace.QuickLauncher.Query = "atlas";
                PressKey(launcher, Key.Escape, PhysicalKey.Escape);
                await WaitUntilAsync(
                    () => window.LauncherWindow is null,
                    "Escape did not close the launcher.");
                PressKey(
                    window,
                    Key.M,
                    PhysicalKey.M,
                    RawInputModifiers.Alt,
                    string.Empty);
                await WaitUntilAsync(
                    () => window.LauncherWindow is { IsVisible: true } reopened &&
                          HasFocusedEmptySearch(reopened),
                    "The reopened launcher did not clear and focus search.");
                Assert.AreNotSame(launcher, window.LauncherWindow);
                Assert.AreEqual(string.Empty, workspace.QuickLauncher.Query);
                AssertOnlyFocusReportsSince(channel, writesBefore);
            }
            finally
            {
                await workspace.DisposeAsync();
                if (window.IsVisible)
                {
                    window.Close();
                    await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
                }
            }
        });
    }

    [TestMethod]
    public async Task ConfiguredForegroundShortcut_ReplacesDefault()
    {
        var host = await CreateSshHostAsync("Configured search", "192.0.2.28");
        var channel = new FakeSshTerminalChannel();
        var factory = new UiSshConnectionFactory();
        factory.EnqueueConnection(new FakeSshSessionConnection(channel));

        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var workspace = new WorkspaceViewModel(
                _service,
                factory);
            using var hotkey = new LauncherHotkeyService(
                registrar: null,
                isWindows: false);
            hotkey.ApplySaved("Ctrl+K");
            var window = new WorkspaceWindow(workspace, hotkey);
            var closed = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            window.Closed += (_, _) => closed.TrySetResult();

            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                await workspace.ConnectHostAsync(host);
                await WaitUntilAsync(
                    () => window.GetVisualDescendants()
                        .OfType<TerminalView>()
                        .Any(terminal => terminal.IsFocused),
                    "The terminal did not receive focus.");

                PressKey(
                    window,
                    Key.M,
                    PhysicalKey.M,
                    RawInputModifiers.Alt);
                Assert.IsNull(window.LauncherWindow);

                PressKey(
                    window,
                    Key.K,
                    PhysicalKey.K,
                    RawInputModifiers.Control);
                await WaitUntilAsync(
                    () => window.LauncherWindow?.IsVisible == true,
                    "The configured foreground shortcut did not open the launcher.");
                var launcher = window.LauncherWindow;
                Assert.IsNotNull(launcher);
                workspace.QuickLauncher.Query = "missing";
                launcher.FocusSearch();
                PressKey(
                    launcher,
                    Key.M,
                    PhysicalKey.M,
                    RawInputModifiers.Alt);
                Assert.AreEqual("missing", workspace.QuickLauncher.Query);

                PressKey(
                    launcher,
                    Key.K,
                    PhysicalKey.K,
                    RawInputModifiers.Control);
                Assert.IsNull(window.LauncherWindow);
                PressKey(window, Key.K, PhysicalKey.K, RawInputModifiers.Control);
                await WaitUntilAsync(
                    () => window.LauncherWindow is { } reopened && HasFocusedEmptySearch(reopened) &&
                          workspace.QuickLauncher.SelectedResult?.HostId == host.Id,
                    "The shortcut did not reopen the launcher with an empty search.");
            }
            finally
            {
                await workspace.DisposeAsync();
                if (window.IsVisible)
                {
                    window.Close();
                    await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
                }
            }
        });
    }

    private async Task<HostProfile> CreateSshHostAsync(
        string name,
        string address,
        SshOptions? sshOptions = null)
    {
        return await _service.CreateAsync(new HostProfile
        {
            Name = name,
            Address = address,
            Port = 22,
            Username = "operator",
            Protocol = ConnectionProtocol.Ssh,
            GroupPath = "Lab",
            Tags = ["launcher"],
            Notes = string.Empty,
            SshOptions = sshOptions ?? new SshOptions()
        });
    }

    private async Task<HostProfile> CreateHostAsync(
        string name,
        string address,
        int port,
        ConnectionProtocol protocol)
    {
        return await _service.CreateAsync(new HostProfile
        {
            Name = name,
            Address = address,
            Port = port,
            Username = protocol is ConnectionProtocol.Telnet or ConnectionProtocol.Serial
                ? string.Empty
                : "operator",
            Protocol = protocol,
            GroupPath = "Lab",
            Tags = ["launcher"],
            Notes = string.Empty
        });
    }

    private static void UseTestTheme()
    {
        Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
        Palette.Apply(dark: false);
    }

    private static bool HasFocusedEmptySearch(QuickLauncherWindow window)
    {
        var search = window.GetVisualDescendants()
            .OfType<TKCode.Arc.SearchField>()
            .Single(control => control.Name == "HostSearch");
        var focused = window.FocusManager?.GetFocusedElement() as Visual;
        return string.IsNullOrEmpty(search.Text) && focused is not null &&
               (ReferenceEquals(focused, search) ||
                search.GetVisualDescendants().Any(control => ReferenceEquals(control, focused)));
    }

    private static void PressKey(
        Window window,
        Key key,
        PhysicalKey physicalKey,
        RawInputModifiers modifiers = RawInputModifiers.None,
        string text = "")
    {
        window.KeyPress(key, modifiers, physicalKey, text);
        if (window.IsVisible)
        {
            window.KeyRelease(key, modifiers, physicalKey, text);
            Dispatcher.UIThread.RunJobs();
        }
    }

    private static void AssertOnlyFocusReportsSince(
        FakeSshTerminalChannel channel,
        int writesBefore)
    {
        var newWrites = channel.Writes.Skip(writesBefore).ToArray();
        Assert.IsTrue(
            newWrites.All(IsFocusReport),
            string.Join(
                " | ",
                newWrites.Select(write => BitConverter.ToString(write))));
    }

    private static bool IsFocusReport(byte[] write)
    {
        return write is [0x1B, 0x5B, 0x49] or [0x1B, 0x5B, 0x4F];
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

    private static Task RunUiAsync(Func<Task> action)
    {
        return UiTestRunner.RunAsync(action);
    }

    private sealed class LauncherTestSftpFactory : ISftpConnectionFactory
    {
        public int ConnectCount { get; private set; }

        public LauncherTestSftpSession? LastSession { get; private set; }

        public List<LauncherTestSftpSession> Sessions { get; } = [];

        public ValueTask<ISftpDirectorySession> ConnectSftpAsync(
            HostProfile host,
            ISshConnectionInteraction interaction,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ConnectCount++;
            LastSession = new LauncherTestSftpSession();
            Sessions.Add(LastSession);
            return ValueTask.FromResult<ISftpDirectorySession>(LastSession);
        }
    }

    private sealed class LauncherTestSftpSession : ISftpDirectorySession
    {
        public string WorkingDirectory => "/srv/app";

        public bool IsConnected => !IsDisposed;

        public bool IsDisposed { get; private set; }

        public ValueTask<IReadOnlyList<FileEntry>> ListAsync(
            string path,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult<IReadOnlyList<FileEntry>>([]);
        }

        public ValueTask DisposeAsync()
        {
            IsDisposed = true;
            return ValueTask.CompletedTask;
        }
    }
}
