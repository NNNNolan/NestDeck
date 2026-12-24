using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Threading.Channels;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.Core.Connections;
using NestDeck.Core.Hosts;
using NestDeck.Services.Hosts;
using NestDeck.Models.Hosts;
using NestDeck.Resources;
using NestDeck.Styles;
using NestDeck.ViewModels.Hosts;
using NestDeck.ViewModels.Launcher;
using NestDeck.ViewModels.Sessions;
using NestDeck.ViewModels.Workspace;
using NestDeck.Views.Sessions;
using NestDeck.Views.Workspace;
using Arc = TKCode.Arc;
using TKCode.Terminal.Avalonia;

namespace NestDeck.UI.Tests;

[TestClass]
public sealed class TerminalSessionUiTests
{
    private string _testDirectory = null!;
    private HostLibraryService _service = null!;

    [TestInitialize]
    public void Initialize()
    {
        _testDirectory = Path.Combine(
            Path.GetTempPath(),
            "NestDeck.UI.Tests",
            Guid.NewGuid().ToString("N"));
        _service = HostLibraryService.CreateDefault(
            Path.Combine(_testDirectory, "remote.db"));
    }

    [TestCleanup]
    public void Cleanup()
    {
        _service.Dispose();
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_testDirectory))
        {
            Directory.Delete(_testDirectory, recursive: true);
        }
    }

    [TestMethod]
    public async Task TerminalTab_ManualAndNaturalDisconnectReleaseSession()
    {
        await RunUiAsync(async () =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
            var manualSession = new FakeTerminalSession();
            var manual = new TerminalSessionTabViewModel(
                CreateHost("Manual Telnet", "telnet.example.test", ConnectionProtocol.Telnet, 23),
                new UiTerminalConnectionFactory(manualSession));
            try
            {
                await manual.ConnectAsync();
                Assert.IsTrue(manual.IsConnected);
                Assert.IsNotNull(manual.Pane);

                await manual.DisconnectCommand.ExecuteAsync(null);

                Assert.AreEqual(TerminalSessionUiState.Disconnected, manual.State);
                Assert.IsNull(manual.Pane);
                Assert.AreEqual(1, manualSession.DisposeCount);
                Assert.IsFalse(manualSession.IsConnected);
            }
            finally
            {
                await manual.DisposeAsync();
            }

            var remoteSession = new FakeTerminalSession();
            var remote = new TerminalSessionTabViewModel(
                CreateHost("Remote Telnet", "telnet.example.test", ConnectionProtocol.Telnet, 23),
                new UiTerminalConnectionFactory(remoteSession));
            try
            {
                await remote.ConnectAsync();
                remoteSession.CloseFromRemote();
                await WaitUntilAsync(
                    () => remote.State == TerminalSessionUiState.Disconnected &&
                          remote.Pane is null,
                    "A remote terminal close did not release the session.");

                Assert.AreEqual(1, remoteSession.DisposeCount);
            }
            finally
            {
                await remote.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task TerminalView_SelectionHighlightCopiesWithShortcutsAndRightClick()
    {
        await RunUiAsync(async () =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
            Palette.Apply(dark: false);
            var session = new EmittingTerminalSession("first\r\nsecond");
            var host = CreateHost("Selection Telnet", "telnet.example.test", ConnectionProtocol.Telnet, 23);
            var tab = new TerminalSessionTabViewModel(
                host,
                new UiTerminalConnectionFactory(session));
            var view = new TerminalPaneView();
            var window = new Window { Width = 900, Height = 600, Content = view };
            try
            {
                await tab.ConnectAsync();
                var pane = tab.Pane!;
                view.DataContext = pane;
                window.Show();
                var terminal = view.GetVisualDescendants().OfType<TerminalView>().Single();
                await WaitUntilAsync(
                    () => terminal.IsFocused &&
                          pane.Snapshot is { Rows.Length: > 1 } snapshot &&
                          snapshot.Rows[1].TextAt(0) == "s",
                    "Telnet terminal did not display its output.");

                var selectedCell = terminal.CellBounds(3, 0, 1);
                var selectedSample = new Rect(
                    selectedCell.X + 1,
                    selectedCell.Y + 1,
                    1,
                    1);
                var unselectedCell = terminal.CellBounds(12, 0, 1);
                var unselectedSample = new Rect(
                    unselectedCell.X + 1,
                    unselectedCell.Y + 1,
                    1,
                    1);
                var before = RenderedFrameSampler.Sample(terminal, selectedSample);
                var unselectedBefore = RenderedFrameSampler.Sample(terminal, unselectedSample);

                var startPoint = terminal.TranslatePoint(
                    terminal.CellBounds(0, 0, 1).Center,
                    window)!.Value;
                var endPoint = terminal.TranslatePoint(
                    terminal.CellBounds(4, 0, 1).Center,
                    window)!.Value;
                window.MouseDown(startPoint, MouseButton.Left);
                window.MouseMove(endPoint, RawInputModifiers.LeftMouseButton);
                window.MouseUp(endPoint, MouseButton.Left);
                Dispatcher.UIThread.RunJobs();

                Assert.AreEqual("first", pane.GetSelectedText());
                var after = RenderedFrameSampler.Sample(terminal, selectedSample);
                Assert.IsTrue(before != after, "Selected terminal cell was not highlighted.");
                Assert.IsTrue(
                    unselectedBefore == RenderedFrameSampler.Sample(terminal, unselectedSample),
                    "Selection highlight leaked outside the selection.");

                var clipboard = TopLevel.GetTopLevel(window)!.Clipboard!;
                var writesBeforeCopy = session.Writes.Count;
                await clipboard.SetTextAsync("before");
                window.KeyPress(Key.C, RawInputModifiers.Control, PhysicalKey.C, string.Empty);
                window.KeyRelease(Key.C, RawInputModifiers.Control, PhysicalKey.C, string.Empty);
                await WaitForClipboardTextAsync(
                    clipboard,
                    "first",
                    "Ctrl+C did not copy the terminal selection.");
                Assert.AreEqual(
                    writesBeforeCopy,
                    session.Writes.Count,
                    "Ctrl+C sent input while copying.");

                await clipboard.SetTextAsync("before");
                var point = terminal.TranslatePoint(
                    terminal.CellBounds(2, 0, 1).Center,
                    window)!.Value;
                window.MouseDown(point, MouseButton.Right);
                window.MouseUp(point, MouseButton.Right);
                await WaitForClipboardTextAsync(
                    clipboard,
                    "first",
                    "Right click did not copy the terminal selection.");
                Assert.AreEqual(
                    writesBeforeCopy,
                    session.Writes.Count,
                    "Right click copy sent terminal input.");
                Assert.IsFalse(Arc.ContextMenu.GetMenu(terminal)!.IsOpen);

                window.MouseDown(
                    point,
                    MouseButton.Right,
                    RawInputModifiers.Shift);
                window.MouseUp(
                    point,
                    MouseButton.Right,
                    RawInputModifiers.Shift);
                Dispatcher.UIThread.RunJobs();
                var menu = Arc.ContextMenu.GetMenu(terminal)!;
                Assert.IsTrue(
                    menu.IsOpen,
                    "Shift right-click did not open the terminal context menu.");
                menu.Close(false);
            }
            finally
            {
                window.Close();
                await tab.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task TerminalTab_DisposeRetryClosesFailedSessionWithoutRepeatingCompletedDispose()
    {
        await RunUiAsync(async () =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
            var failingSession = new FakeTerminalSession
            {
                DisposeFailuresRemaining = 1
            };
            var retrying = new TerminalSessionTabViewModel(
                CreateHost("Retry Telnet", "telnet.example.test", ConnectionProtocol.Telnet, 23),
                new UiTerminalConnectionFactory(failingSession));
            await retrying.ConnectAsync();

            await Assert.ThrowsExactlyAsync<AggregateException>(
                async () => await retrying.DisposeAsync());
            Assert.AreEqual(1, failingSession.DisposeCount);
            Assert.IsNull(retrying.Pane);

            await retrying.DisposeAsync();
            Assert.AreEqual(2, failingSession.DisposeCount);

            var stableSession = new FakeTerminalSession();
            var stable = new TerminalSessionTabViewModel(
                CreateHost("Stable Telnet", "telnet.example.test", ConnectionProtocol.Telnet, 23),
                new UiTerminalConnectionFactory(stableSession));
            await stable.ConnectAsync();
            await stable.DisposeAsync();
            await stable.DisposeAsync();
            Assert.AreEqual(
                1,
                stableSession.DisposeCount,
                "A completed terminal dispose was repeated.");
        });
    }

    [TestMethod]
    public async Task SerialTab_DisablesUnsupportedRtsSignalsAndRunsSupportedActions()
    {
        await RunUiAsync(async () =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
            var session = new FakeSerialTerminalSession
            {
                PortName = "COM7",
                CanControlRts = false
            };
            var host = CreateHost(
                "Serial lab",
                "COM7",
                ConnectionProtocol.Serial,
                1) with
            {
                SerialOptions = new SerialOptions
                {
                    BaudRate = 57600,
                    DataBits = 7,
                    Parity = SerialParity.Even,
                    StopBits = SerialStopBits.Two
                }
            };
            var tab = new TerminalSessionTabViewModel(
                host,
                new UiTerminalConnectionFactory(session));
            try
            {
                await tab.ConnectAsync();

                Assert.AreEqual("SERIAL", tab.ProtocolLabel);
                Assert.AreEqual("57600 7E2", tab.ConnectionDetail);
                Assert.IsTrue(tab.CanUseSerialSignals);
                Assert.IsFalse(tab.CanControlRts);
                Assert.IsTrue(tab.SendBreakCommand.CanExecute(null));
                Assert.IsTrue(tab.PulseDtrCommand.CanExecute(null));

                await tab.SendBreakCommand.ExecuteAsync(null);
                await tab.PulseDtrCommand.ExecuteAsync(null);
                Assert.AreEqual(1, session.BreakCount);
                Assert.AreEqual(1, session.PulseCount);

                await tab.PulseRtsCommand.ExecuteAsync(null);
                Assert.AreEqual(2, session.PulseCount);
                Assert.AreEqual(Strings.Get("SerialSignalFailed"), tab.Notice);
            }
            finally
            {
                await tab.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task SerialTab_OldBreakResultCannotReplaceStatusAfterReconnect()
    {
        await RunUiAsync(async () =>
        {
            var pending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var previous = new FakeSerialTerminalSession { BreakResult = pending.Task };
            await using var tab = new TerminalSessionTabViewModel(
                CreateHost("Serial", "COM3", ConnectionProtocol.Serial, 1),
                new UiTerminalConnectionFactory(previous, new FakeSerialTerminalSession()));
            await tab.ConnectAsync();
            var sending = tab.SendBreakCommand.ExecuteAsync(null);
            Assert.AreEqual(1, previous.BreakCount);
            await tab.DisconnectCommand.ExecuteAsync(null);
            await tab.ReconnectCommand.ExecuteAsync(null);
            pending.SetResult(false);
            await sending;
            Assert.IsTrue(tab.IsConnected);
            Assert.IsFalse(tab.HasNotice);
        });
    }

    [TestMethod]
    public async Task Workspace_SerialReconnectReloadsSettingsAndRejectsChangedOrDeletedDevices()
    {
        var host = await CreateHostAsync("Console", "COM3", ConnectionProtocol.Serial, 1);
        var factory = new UiTerminalConnectionFactory(
            new FakeSerialTerminalSession(),
            new FakeSerialTerminalSession());

        await RunUiAsync(async () =>
        {
            await using var workspace = new WorkspaceViewModel(
                _service,
                new UiSshConnectionFactory(),
                terminalFactory: factory);
            await workspace.ConnectHostAsync(host);
            var tab = workspace.SelectedTerminalSession;
            Assert.IsNotNull(tab);
            await tab.DisconnectCommand.ExecuteAsync(null);

            var current = await _service.GetAsync(host.Id);
            Assert.IsNotNull(current);
            var saved = await _service.UpdateAsync(current with
            {
                Name = "Updated console",
                SerialOptions = current.SerialOptions with
                {
                    BaudRate = 57600,
                    Parity = SerialParity.Even,
                    FlowControl = SerialFlowControl.RtsCts
                }
            });
            await tab.ReconnectCommand.ExecuteAsync(null);
            Assert.IsTrue(tab.IsConnected);
            Assert.AreEqual(saved.SerialOptions, factory.LastHost?.SerialOptions);
            Assert.AreEqual(saved.Name, tab.TabTitle);
            Assert.AreEqual("57600 8E1", tab.ConnectionDetail);
            await tab.DisconnectCommand.ExecuteAsync(null);

            current = await _service.GetAsync(host.Id);
            Assert.IsNotNull(current);
            var moved = await _service.UpdateAsync(current with { Address = "COM4" });
            await tab.ReconnectCommand.ExecuteAsync(null);
            Assert.AreEqual(TerminalSessionUiState.Failed, tab.State);
            Assert.AreEqual(Strings.Get("ReconnectTargetChanged"), tab.StatusDescription);
            Assert.AreEqual("COM3", tab.Endpoint);
            Assert.AreEqual(2, factory.ConnectCount);

            await _service.DeleteAsync(moved.Id, moved.Revision);
            await tab.ReconnectCommand.ExecuteAsync(null);
            Assert.AreEqual(TerminalSessionUiState.Failed, tab.State);
            Assert.AreEqual(Strings.Get("HostDeleted"), tab.StatusDescription);
            Assert.AreEqual(2, factory.ConnectCount);
        });
    }

    [TestMethod]
    public async Task VncReconnectReplacesRemovedCredentialAndCertificateWithCurrentProfile()
    {
        var host = CreateHost("VNC", "console.example.test", ConnectionProtocol.Vnc, 5900) with
        {
            CredentialStrategy = CredentialStrategy.StoredReference,
            CredentialReference = "old-reference",
            VncOptions = new VncOptions { CertificateSha256 = new string('A', 64) }
        };
        var updated = host with
        {
            CredentialStrategy = CredentialStrategy.AskEveryTime,
            CredentialReference = null,
            VncOptions = new VncOptions { TextClipboardEnabled = false }
        };
        await RunUiAsync(async () =>
        {
            var factory = new UiVncSessionFactory(new FakeVncSession(), new FakeVncSession());
            await using var tab = new VncSessionTabViewModel(
                host, factory, reloadHost: (_, _) => Task.FromResult<HostProfile?>(updated));
            await tab.ConnectAsync();
            Assert.AreSame(host, factory.LastHost);
            await tab.DisconnectCommand.ExecuteAsync(null);
            await tab.ReconnectCommand.ExecuteAsync(null);
            Assert.IsTrue(tab.IsConnected);
            Assert.AreSame(updated, factory.LastHost);
            Assert.IsFalse(tab.IsTextClipboardEnabled);
        });
    }

    [TestMethod]
    public async Task Workspace_RoutesTelnetSerialAndVncTabsAndDisposesOnClose()
    {
        var telnetHost = await CreateHostAsync(
            "Telnet lab",
            "telnet.example.test",
            ConnectionProtocol.Telnet,
            23);
        var serialHost = await CreateHostAsync(
            "Serial lab",
            "COM7",
            ConnectionProtocol.Serial,
            1);
        var vncHost = await CreateHostAsync(
            "VNC lab",
            "vnc.example.test",
            ConnectionProtocol.Vnc,
            5900);
        var telnetSession = new FakeTerminalSession();
        var serialSession = new FakeSerialTerminalSession
        {
            PortName = "COM7",
            CanControlRts = true
        };
        var vncSession = new FakeVncSession();
        var terminalFactory = new UiTerminalConnectionFactory(
            telnetSession,
            serialSession);
        var vncFactory = new UiVncSessionFactory(vncSession);

        await RunUiAsync(async () =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
            var workspace = new WorkspaceViewModel(
                _service,
                new UiSshConnectionFactory(),
                terminalFactory: terminalFactory,
                vncFactory: vncFactory);
            var window = new WorkspaceWindow(workspace);
            try
            {
                window.Show();
                window.Activate();
                Assert.IsFalse(window.GetVisualDescendants().Any(view => view is TerminalSessionView or VncSessionView));
                await workspace.ConnectHostAsync(telnetHost);
                Assert.IsInstanceOfType<TerminalSessionTabViewModel>(
                    workspace.SelectedTerminalSession);
                Assert.IsTrue(workspace.IsTerminalSessionVisible);
                Assert.IsFalse(workspace.IsVncSessionVisible);
                Assert.AreEqual("TELNET", workspace.SelectedTerminalSession!.ProtocolLabel);
                await WaitUntilAsync(
                    () => window.GetVisualDescendants().OfType<TerminalPaneView>()
                        .Any(view => view.DataContext == workspace.SelectedTerminalSession.Pane),
                    "The Telnet terminal was not loaded.");
                Assert.AreEqual(1, workspace.Tabs.Count);
                Assert.AreEqual(0, workspace.Sessions.Count);

                await workspace.ConnectHostAsync(serialHost);
                Assert.IsTrue(workspace.SelectedTerminalSession!.IsSerial);
                Assert.AreEqual(2, workspace.Tabs.Count);
                Assert.AreEqual("COM7", workspace.SelectedTerminalSession.Endpoint);
                await WaitUntilAsync(
                    () => window.GetVisualDescendants().OfType<TerminalPaneView>()
                        .Any(view => view.DataContext == workspace.SelectedTerminalSession.Pane),
                    "Switching from Telnet did not bind the serial pane.");

                await workspace.ConnectHostAsync(vncHost);
                var vncTab = workspace.SelectedVncSession;
                Assert.IsNotNull(vncTab);
                Assert.IsTrue(vncTab.IsConnected);
                Assert.IsTrue(workspace.IsVncSessionVisible);
                Assert.IsFalse(workspace.IsTerminalSessionVisible);
                Assert.AreEqual(3, workspace.Tabs.Count);
                Assert.AreEqual(vncHost.Id, vncTab.Host.Id);
                await WaitUntilAsync(
                    () => vncSession.DisplayUpdatesEnabled && vncSession.FullFrameCopyCount > 0,
                    "The VNC session did not present a full frame.");
                Assert.IsFalse(window.GetVisualDescendants().OfType<TerminalSessionView>().Any());
                var view = window.GetVisualDescendants().OfType<VncSessionView>().Single();
                var frames = vncSession.FullFrameCopyCount;
                window.HideTrayWindows();
                Assert.IsFalse(view.HasFrameBitmap);
                Assert.IsTrue(vncTab.IsConnected);
                await WaitUntilAsync(() => !vncSession.DisplayUpdatesEnabled, "The hidden VNC session kept refreshing.");
                window.Show();
                window.Activate();
                window.RestoreTrayWindows();
                await WaitUntilAsync(
                    () => vncSession.DisplayUpdatesEnabled && vncSession.FullFrameCopyCount > frames,
                    "The VNC session did not redraw after returning from the tray.");

                var telnetTab = workspace.Tabs
                    .OfType<TerminalSessionTabViewModel>()
                    .Single(tab => tab.IsTelnet);
                workspace.SelectedTab = telnetTab;
                Assert.IsTrue(workspace.IsTerminalSessionVisible);
                Assert.IsFalse(workspace.IsVncSessionVisible);
                Assert.IsFalse(window.GetVisualDescendants().OfType<VncSessionView>().Any());

                await workspace.CloseSessionAsync(vncTab);
                Assert.AreEqual(1, vncSession.DisposeCount);
                Assert.AreEqual(2, workspace.Tabs.Count);

                var serialTab = workspace.Tabs
                    .OfType<TerminalSessionTabViewModel>()
                    .Single(tab => tab.IsSerial);
                await workspace.CloseSessionAsync(serialTab);
                await workspace.CloseSessionAsync(telnetTab);
                Assert.AreEqual(1, telnetSession.DisposeCount);
                Assert.AreEqual(1, serialSession.DisposeCount);
                Assert.AreEqual(0, workspace.Tabs.Count);
                Assert.IsNull(workspace.SelectedTab);
                Assert.IsFalse(window.GetVisualDescendants().Any(view => view is TerminalSessionView or VncSessionView));
            }
            finally
            {
                window.Close();
                await workspace.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task Workspace_LocalHostSavesFiltersOpensAndClosesInteractiveShell()
    {
        var shell = OperatingSystem.IsWindows() ? "CMD" : "sh";
        await CreateHostAsync("Telnet", "test.example", ConnectionProtocol.Telnet, 23);
        await RunUiAsync(async () =>
        {
            await using var provider = new ServiceCollection()
                .AddNestDeckApplication(Path.Combine(_testDirectory, "remote.db"))
                .BuildServiceProvider();
            var factory = provider.GetRequiredService<ITerminalConnectionFactory>();
            await using var workspace = new WorkspaceViewModel(
                _service, new UiSshConnectionFactory(), terminalFactory: factory);
            var library = workspace.HostLibrary;
            await library.InitializeAsync();
            library.NewHostCommand.Execute(null);
            var editor = library.Editor;
            Assert.IsNotNull(editor);
            editor.Name = "Local test";
            editor.Username = "network-user";
            editor.PortText = "invalid";
            editor.ProtocolIndex = 5;
            Assert.IsTrue(editor.IsLocal);
            Assert.IsFalse(editor.ShowPort || editor.ShowCredentialOptions || editor.ShowUsername);
            Assert.Contains(shell, editor.LocalShellChoices);
            editor.SelectedLocalShell = shell;
            await editor.SaveCommand.ExecuteAsync(null);
            Assert.IsFalse(editor.IsOpen, $"{editor.SaveError} {editor.OptionsError}");

            library.SelectProtocol(ConnectionProtocol.Local);
            var card = library.Hosts.Single();
            Assert.AreEqual("Local", card.ProtocolLabel);
            Assert.AreEqual(shell, card.Endpoint);
            Assert.AreEqual(string.Empty, card.Profile.Username);
            Assert.IsTrue(new LauncherHostItemViewModel(card.Profile).CanOpen);
            card.EditCommand.Execute(null);
            Assert.AreEqual(shell, library.Editor?.SelectedLocalShell);
            library.Editor!.CancelCommand.Execute(null);

            await card.ConnectCommand.ExecuteAsync(null);
            var tab = workspace.SelectedTerminalSession;
            Assert.IsNotNull(tab, library.ErrorMessage);
            Assert.IsTrue(tab.IsConnected && tab.IsLocal && tab.ShowsTerminalIcon, tab.StatusDescription);
            Assert.AreEqual(shell, tab.Endpoint);

            workspace.ShowHostsCommand.Execute(null);
            var connectedCard = library.Hosts.Single();
            Assert.IsTrue(connectedCard.IsConnected);
            Assert.AreEqual(Strings.Get("Connect", Strings.Culture), connectedCard.ConnectLabel);
            Assert.AreEqual(Strings.Format("ConnectHost", connectedCard.Name), connectedCard.ConnectAccessibleName);
            await connectedCard.ConnectCommand.ExecuteAsync(null);
            var second = workspace.SelectedTerminalSession;
            Assert.IsNotNull(second, library.ErrorMessage);
            Assert.AreNotSame(tab, second);
            Assert.IsTrue(second.IsConnected, second.StatusDescription);

            await workspace.OpenHostFromLauncherAsync(card.HostId);
            var launched = workspace.SelectedTerminalSession;
            Assert.IsNotNull(launched, library.ErrorMessage);
            Assert.AreEqual(3, workspace.Tabs.Count);
            Assert.AreEqual(3, workspace.Tabs.Select(session => session.SessionId).Distinct().Count());
            Assert.IsTrue(workspace.Tabs.All(session => session.IsConnected && session.Host.Id == card.HostId));
            await workspace.CloseSessionAsync(second);
            Assert.AreSame(launched, workspace.SelectedTab);
            Assert.IsTrue(tab.IsConnected && launched.IsConnected);
            await workspace.CloseSessionAsync(launched);
            Assert.AreSame(tab, workspace.SelectedTab);

            await tab.SendTextAsync("exit\r");
            await WaitUntilAsync(() => tab.State == TerminalSessionUiState.Disconnected,
                "The local shell did not exit after receiving input.");
            await tab.ReconnectCommand.ExecuteAsync(null);
            Assert.IsTrue(tab.IsConnected, tab.StatusDescription);
            await workspace.CloseSessionAsync(tab);
            Assert.AreEqual(TerminalSessionUiState.Closed, tab.State);
            Assert.IsEmpty(workspace.Tabs);
        });
    }

    [TestMethod]
    public async Task HostEditor_SerialPortsRefreshSelectionAndSave()
    {
        var ports = new List<SerialPortInfo>
        {
            new("COM3", "USB UART"),
            new("COM5", "FTDI"),
            new(OperatingSystem.IsWindows() ? "com3" : "COM3", "Duplicate")
        };

        await RunUiAsync(async () =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
            var editor = new HostEditorViewModel(
                _service,
                Array.Empty<string>(),
                original: null,
                saved: static () => Task.CompletedTask,
                serialPorts: () => ports.ToArray());
            editor.Name = "Console serial";
            editor.Protocol = ConnectionProtocol.Serial;

            Assert.IsTrue(editor.IsSerial);
            Assert.AreEqual(2, editor.SerialPortChoices.Count);
            Assert.IsFalse(editor.ShowPort);
            Assert.IsFalse(editor.ShowUsername);

            editor.SelectedSerialPortChoice = editor.SerialPortChoices
                .Single(choice => choice.PortName == "COM5");
            Assert.AreEqual("COM5", editor.Address);

            editor.SerialBaudRateText = "57600";
            editor.SerialDataBitsText = "7";
            editor.SerialStopBits = SerialStopBits.Two;
            editor.SerialParity = SerialParity.Even;
            editor.SerialFlowControl = SerialFlowControl.RtsCts;
            editor.SerialDtr = false;
            editor.SerialRts = false;
            editor.SerialEnterMode = SerialEnterMode.Lf;
            editor.SerialLocalEcho = true;
            editor.SerialImplicitLf = true;
            editor.SerialImplicitCr = true;
            editor.SerialTxDelayPerByteText = "2";
            editor.SerialTxDelayPerLineText = "5";

            ports.Add(new SerialPortInfo("COM7", "CP210x"));
            editor.RefreshSerialPortsCommand.Execute(null);
            Assert.AreEqual(3, editor.SerialPortChoices.Count);
            Assert.AreEqual("COM5", editor.SelectedSerialPortChoice?.PortName);

            editor.SelectedSerialPortChoice = editor.SerialPortChoices
                .Single(choice => choice.PortName == "COM7");
            Assert.AreEqual("COM7", editor.Address);

            await editor.SaveCommand.ExecuteAsync(null);
            Assert.IsFalse(
                editor.IsOpen,
                $"{editor.SaveError} {editor.AddressError} {editor.OptionsError}");
            var saved = (await _service.ListAsync())
                .Single(host => host.Name == "Console serial");
            Assert.AreEqual(ConnectionProtocol.Serial, saved.Protocol);
            Assert.AreEqual("COM7", saved.Address);
            Assert.AreEqual(1, saved.Port);
            var options = saved.SerialOptions!;
            Assert.AreEqual(57600, options.BaudRate);
            Assert.AreEqual(7, options.DataBits);
            Assert.AreEqual(SerialStopBits.Two, options.StopBits);
            Assert.AreEqual(SerialParity.Even, options.Parity);
            Assert.AreEqual(SerialFlowControl.RtsCts, options.FlowControl);
            Assert.IsFalse(options.Dtr);
            Assert.IsFalse(options.Rts);
            Assert.AreEqual(SerialEnterMode.Lf, options.EnterMode);
            Assert.IsTrue(options.LocalEcho);
            Assert.IsTrue(options.ImplicitLf);
            Assert.IsTrue(options.ImplicitCr);
            Assert.AreEqual(2, options.TxDelayPerByteMs);
            Assert.AreEqual(5, options.TxDelayPerLineMs);
        });
    }

    [TestMethod]
    public async Task HostEditor_SerialPortLookupCanRecoverWithoutLosingTheManualAddress()
    {
        await RunUiAsync(() =>
        {
            var fail = true;
            var editor = new HostEditorViewModel(
                _service, [], original: null, saved: static () => Task.CompletedTask,
                serialPorts: () => fail
                    ? throw new UnauthorizedAccessException()
                    : [new("COM5", "UART"), new("com5", "UART")])
            {
                Address = "COM5",
                Protocol = ConnectionProtocol.Serial
            };

            Assert.IsTrue(editor.SerialPortsReadFailed);
            Assert.AreEqual("COM5", editor.Address);
            Assert.AreEqual(Strings.Get("SerialPortsReadFailed"), editor.SerialPortsPlaceholder);
            fail = false;
            editor.RefreshSerialPortsCommand.Execute(null);
            Assert.IsFalse(editor.SerialPortsReadFailed);
            Assert.AreEqual(OperatingSystem.IsWindows() ? 1 : 2, editor.SerialPortChoices.Count);
            Assert.AreEqual("COM5", editor.SelectedSerialPortChoice?.PortName);
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public async Task HostEditor_SerialProfileLoadsChoiceAndPreservesManualDevicePath()
    {
        var ports = new[]
        {
            new SerialPortInfo("COM4", "Prolific"),
            new SerialPortInfo("COM6", "CH340")
        };
        var created = await _service.CreateAsync(new HostProfile
        {
            Name = "Existing serial",
            Address = "COM4",
            Port = 1,
            Protocol = ConnectionProtocol.Serial,
            SerialOptions = new SerialOptions
            {
                BaudRate = 9600,
                DataBits = 8,
                Parity = SerialParity.Odd,
                StopBits = SerialStopBits.One,
                LocalEcho = true
            }
        });

        await RunUiAsync(async () =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
            var editor = new HostEditorViewModel(
                _service,
                Array.Empty<string>(),
                created,
                saved: static () => Task.CompletedTask,
                serialPorts: () => ports);

            Assert.IsTrue(editor.IsSerial);
            Assert.AreEqual(2, editor.SerialPortChoices.Count);
            Assert.AreEqual("COM4", editor.SelectedSerialPortChoice?.PortName);
            Assert.AreEqual("9600", editor.SerialBaudRateText);
            Assert.AreEqual(SerialParity.Odd, editor.SerialParity);
            Assert.IsTrue(editor.SerialLocalEcho);

            editor.Address = "/dev/ttyUSB9";
            Assert.IsNull(editor.SelectedSerialPortChoice);
            editor.RefreshSerialPortsCommand.Execute(null);
            Assert.IsNull(editor.SelectedSerialPortChoice);
            Assert.AreEqual("/dev/ttyUSB9", editor.Address);

            await editor.SaveCommand.ExecuteAsync(null);
            Assert.IsFalse(editor.IsOpen, $"{editor.SaveError} {editor.AddressError}");
            var saved = await _service.GetAsync(created.Id);
            Assert.IsNotNull(saved);
            Assert.AreEqual("/dev/ttyUSB9", saved.Address);
            Assert.AreEqual(9600, saved.SerialOptions?.BaudRate);
        });
    }

    private async Task<HostProfile> CreateHostAsync(
        string name,
        string address,
        ConnectionProtocol protocol,
        int port) =>
        await _service.CreateAsync(
            CreateHost(name, address, protocol, port));

    private static HostProfile CreateHost(
        string name,
        string address,
        ConnectionProtocol protocol,
        int port) =>
        new()
        {
            Id = Guid.NewGuid(),
            Name = name,
            Address = address,
            Port = port,
            Protocol = protocol,
            Revision = 1
        };

    private static Task RunUiAsync(Func<Task> action) =>
        UiTestRunner.RunAsync(action);

    private static async Task WaitUntilAsync(
        Func<bool> condition,
        string failureMessage)
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            if (stopwatch.Elapsed > TimeSpan.FromSeconds(5))
            {
                Assert.Fail(failureMessage);
            }

            await Task.Delay(25);
        }
    }

    private static async Task WaitForClipboardTextAsync(
        IClipboard clipboard,
        string expected,
        string failureMessage)
    {
        var stopwatch = Stopwatch.StartNew();
        while (true)
        {
            using var data = await clipboard.TryGetDataAsync();
            if (data is not null && await data.TryGetTextAsync() == expected)
            {
                return;
            }

            if (stopwatch.Elapsed > TimeSpan.FromSeconds(5))
            {
                Assert.Fail(failureMessage);
            }

            await Task.Delay(25);
        }
    }

    private sealed class EmittingTerminalSession : ITerminalSession
    {
        private readonly Channel<byte[]> _output = Channel.CreateUnbounded<byte[]>();
        private int _closed;

        public EmittingTerminalSession(string text)
        {
            _output.Writer.TryWrite(Encoding.UTF8.GetBytes(text));
        }

        public bool IsConnected => Volatile.Read(ref _closed) == 0;

        public List<byte[]> Writes { get; } = [];

        public async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            if (!await _output.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false) ||
                !_output.Reader.TryRead(out var data))
            {
                return 0;
            }

            if (data.Length > buffer.Length)
            {
                throw new InvalidOperationException("Test output exceeded the terminal read buffer.");
            }

            data.CopyTo(buffer.Span);
            return data.Length;
        }

        public ValueTask WriteAsync(
            ReadOnlyMemory<byte> data,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Writes.Add(data.ToArray());
            return ValueTask.CompletedTask;
        }

        public ValueTask ResizeAsync(
            int columns,
            int rows,
            CancellationToken cancellationToken = default) =>
            ValueTask.CompletedTask;

        public ValueTask DisposeAsync()
        {
            Interlocked.Exchange(ref _closed, 1);
            _output.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }
    }
}
