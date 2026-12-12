using System.Diagnostics;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Remote.Core.Hosts;
using Remote.Rdp;
using Remote.Services.Hosts;
using Remote.UI.Models.Sessions;
using Remote.UI.Resources;
using Remote.UI.Styles;
using Remote.UI.ViewModels.Sessions;
using Remote.UI.ViewModels.Workspace;
using Remote.UI.Views.Sessions;
using Remote.UI.Views.Workspace;
using Arc = TKCode.Arc;

namespace Remote.UI.Tests;

[TestClass]
public sealed class RdpFullscreenUiTests
{
    private const double WindowWidth = 1440;
    private const double WindowHeight = 900;
    private string _testDirectory = null!;
    private HostLibraryService _service = null!;

    [TestInitialize]
    public void Initialize()
    {
        _testDirectory = Path.Combine(
            Path.GetTempPath(),
            "Remote.UI.Tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_testDirectory);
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

    [DataTestMethod]
    [DataRow("Normal")]
    [DataRow("Maximized")]
    public async Task RdpFullscreen_UsesSameViewportAndRestoresWindowState(
        string initialState)
    {
        var expectedState = Enum.Parse<WindowState>(initialState);
        var host = await CreateRdpHostAsync("Fullscreen state", "198.51.100.61");
        var connection = new FakeRdpSessionConnection();
        var factory = new UiRdpConnectionFactory();
        factory.EnqueueConnection(connection);

        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var workspace = new WorkspaceViewModel(
                _service,
                new UiSshConnectionFactory(),
                rdpFactory: factory);
            var window = new WorkspaceWindow(workspace)
            {
                Width = WindowWidth,
                Height = WindowHeight,
            };
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                await ConnectHostAsync(workspace, host);
                var session = workspace.SelectedRdpSession!;
                var viewport = FindVisibleViewport(window);

                window.WindowState = expectedState;
                Dispatcher.UIThread.RunJobs();
                var fullscreenButton = FindNamed<Arc.Button>(
                    window,
                    "RdpFullscreenButton");
                await WaitUntilHittableAsync(window, fullscreenButton);

                Assert.IsFalse(window.GetVisualDescendants()
                    .OfType<Control>()
                    .Any(control => control.Name == "SoftwareFullscreenButton"));
                Assert.IsTrue(FindNamed<Arc.Button>(
                    window,
                    "RdpKeysButton").IsEnabled);

                ClickButton(window, fullscreenButton);
                await WaitUntilAsync(
                    () => window.WindowState == WindowState.FullScreen &&
                          FindNamed<Grid>(
                              window,
                              "RdpFullscreenOverlay").IsVisible,
                    "The RDP workspace did not enter fullscreen.");
                Dispatcher.UIThread.RunJobs();

                AssertSameViewportAndSession(
                    workspace,
                    window,
                    viewport,
                    session,
                    factory,
                    connection);
                AssertFullBleed(window, viewport);
                AssertStatusRail(window, visible: false);
                Assert.IsFalse(FindNamed<Control>(
                    window,
                    "WorkspaceTitleBar").IsEffectivelyVisible);
                Assert.IsTrue(FindNamed<Border>(
                    window,
                    "NavigationRail").Bounds.Width <= 0.5);
                Assert.IsTrue(FindNamed<Border>(
                    window,
                    "AssistantDock").Bounds.Width <= 0.5);

                await WaitForToolbarHiddenAsync(window);
                await RevealToolbarAsync(window);
                await OpenToolbarMenuAsync(window);
                MovePointerToWindowCenter(window);
                await Task.Delay(800);
                Dispatcher.UIThread.RunJobs();
                Assert.IsTrue(
                    FindNamed<Border>(
                        window,
                        "RdpFullscreenToolbar").Opacity > 0.5,
                    "The open toolbar menu did not keep the toolbar visible.");

                await ExitThroughToolbarMenuAsync(window);
                await WaitUntilAsync(
                    () => window.WindowState == expectedState &&
                          !FindNamed<Grid>(
                              window,
                              "RdpFullscreenOverlay").IsVisible,
                    "The workspace did not restore its window state.");

                AssertSameViewportAndSession(
                    workspace,
                    window,
                    viewport,
                    session,
                    factory,
                    connection);
                Assert.AreEqual(1, factory.CreateCount);
                Assert.AreEqual(1, connection.StartCount);
                AssertStatusRail(window, visible: true);
            }
            finally
            {
                window.WindowState = WindowState.Normal;
                await workspace.DisposeAsync();
                window.Close();
                Dispatcher.UIThread.RunJobs();
                ResetTestTheme();
            }
        });
    }

    [TestMethod]
    public async Task RdpFullscreenToolbar_HidesAndRevealsWithoutSwallowingDesktopInput()
    {
        var host = await CreateRdpHostAsync("Fullscreen toolbar", "198.51.100.62");
        var connection = new FakeRdpSessionConnection();
        var factory = new UiRdpConnectionFactory();
        factory.EnqueueConnection(connection);

        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var workspace = new WorkspaceViewModel(
                _service,
                new UiSshConnectionFactory(),
                rdpFactory: factory);
            var window = new WorkspaceWindow(workspace)
            {
                Width = WindowWidth,
                Height = WindowHeight,
            };
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                await ConnectHostAsync(workspace, host);
                var viewport = FindVisibleViewport(window);
                var fullscreenButton = FindNamed<Arc.Button>(
                    window,
                    "RdpFullscreenButton");
                await WaitUntilHittableAsync(window, fullscreenButton);
                ClickButton(window, fullscreenButton);
                await WaitUntilAsync(
                    () => window.WindowState == WindowState.FullScreen,
                    "The RDP workspace did not enter fullscreen.");
                Dispatcher.UIThread.RunJobs();

                await WaitForToolbarHiddenAsync(window);
                Assert.IsFalse(
                    FindNamed<Border>(
                        window,
                        "RdpFullscreenToolbar").IsHitTestVisible);

                var sessionView = window.GetVisualDescendants()
                    .OfType<RdpSessionView>()
                    .Single(view => view.IsEffectivelyVisible);
                AssertRemoteDesktopHit(
                    window,
                    sessionView,
                    new Point(24, Math.Max(24, window.Bounds.Height / 3)));
                AssertRemoteDesktopHit(
                    window,
                    sessionView,
                    new Point(
                        window.Bounds.Width / 2,
                        window.Bounds.Height / 2));
                AssertRemoteDesktopHit(
                    window,
                    sessionView,
                    new Point(
                        window.Bounds.Width - 24,
                        window.Bounds.Height - 24));

                await RevealToolbarAsync(window);
                Assert.IsTrue(
                    FindNamed<Border>(
                        window,
                        "RdpFullscreenToolbar").IsHitTestVisible);

                MovePointerToWindowCenter(window);
                await Task.Delay(800);
                Dispatcher.UIThread.RunJobs();
                await WaitForToolbarHiddenAsync(window);

                await ExitThroughToolbarMenuAsync(
                    window,
                    revealFirst: true);
                await WaitUntilAsync(
                    () => window.WindowState == WindowState.Normal,
                    "The RDP fullscreen toolbar did not exit to the workspace.");
            }
            finally
            {
                window.WindowState = WindowState.Normal;
                await workspace.DisposeAsync();
                window.Close();
                Dispatcher.UIThread.RunJobs();
                ResetTestTheme();
            }
        });
    }

    [TestMethod]
    public async Task RdpFullscreen_MinimizeRestoresSameSessionAndViewport()
    {
        var host = await CreateRdpHostAsync("Fullscreen minimize", "198.51.100.63");
        var connection = new FakeRdpSessionConnection();
        var factory = new UiRdpConnectionFactory();
        factory.EnqueueConnection(connection);

        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var workspace = new WorkspaceViewModel(
                _service,
                new UiSshConnectionFactory(),
                rdpFactory: factory);
            var window = new WorkspaceWindow(workspace)
            {
                Width = WindowWidth,
                Height = WindowHeight,
            };
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                await ConnectHostAsync(workspace, host);
                var session = workspace.SelectedRdpSession!;
                connection.EmitFrame(
                    new RdpFrameInfo(800, 600, 3200, 1, 1, null),
                    FrameBytes(800, 600, 3200));
                await WaitUntilAsync(
                    () => session.HasRemoteFrame,
                    "The RDP frame did not render before fullscreen minimize.");
                Dispatcher.UIThread.RunJobs();
                var viewport = FindVisibleViewport(window);
                var assistantDock = FindNamed<Border>(
                    window,
                    "AssistantDock");
                workspace.ToggleAssistantCommand.Execute(null);
                await WaitUntilAsync(
                    () => workspace.IsAssistantOpen &&
                          assistantDock.IsEffectivelyVisible &&
                          assistantDock.IsHitTestVisible &&
                          assistantDock.Bounds.Width > 0.5,
                    "The assistant did not open before fullscreen minimize.");
                var fullscreenButton = FindNamed<Arc.Button>(
                    window,
                    "RdpFullscreenButton");
                await WaitUntilHittableAsync(window, fullscreenButton);
                ClickButton(window, fullscreenButton);
                await WaitUntilAsync(
                    () => window.WindowState == WindowState.FullScreen,
                    "The RDP workspace did not enter fullscreen.");
                Assert.IsTrue(workspace.IsAssistantOpen);
                Assert.IsFalse(assistantDock.IsHitTestVisible);
                await WaitUntilAsync(
                    () => ReferenceEquals(
                        window.FocusManager?.GetFocusedElement(),
                        viewport),
                    "Entering RDP fullscreen did not focus the viewport.");

                var minimize = FindNamed<Arc.Button>(
                    window,
                    "RdpFullscreenMinimizeButton");
                await RevealToolbarAsync(window);
                await WaitUntilHittableAsync(window, minimize);
                ClickButton(window, minimize);
                await WaitUntilAsync(
                    () => window.WindowState == WindowState.Minimized,
                    "The RDP fullscreen workspace did not minimize.");

                AssertSameViewportAndSession(
                    workspace,
                    window,
                    viewport,
                    session,
                    factory,
                    connection);
                Assert.IsTrue(FindNamed<Grid>(
                    window,
                    "RdpFullscreenOverlay").IsVisible);

                window.WindowState = WindowState.Normal;
                window.Activate();
                await WaitUntilAsync(
                    () => window.WindowState == WindowState.FullScreen &&
                          FindNamed<Grid>(
                              window,
                              "RdpFullscreenOverlay").IsVisible,
                    "Restoring from minimize lost RDP fullscreen.");
                Dispatcher.UIThread.RunJobs();

                AssertSameViewportAndSession(
                    workspace,
                    window,
                    viewport,
                    session,
                    factory,
                    connection);

                var restoredFocus = window.FocusManager?.GetFocusedElement();
                var inputStart = connection.InputEvents.Count;
                window.KeyPress(
                    Key.A,
                    RawInputModifiers.None,
                    PhysicalKey.A,
                    "a");
                window.KeyRelease(
                    Key.A,
                    RawInputModifiers.None,
                    PhysicalKey.A,
                    "a");
                Dispatcher.UIThread.RunJobs();
                var keyEvents = connection.InputEvents
                    .Skip(inputStart)
                    .ToArray();
                var sentInput = string.Join(
                    ", ",
                    keyEvents.Select(input =>
                        $"{input.Type}:0x{input.Flags:X4}:0x{input.Code:X2}"));
                Assert.AreSame(
                    viewport,
                    restoredFocus,
                    $"Restoring from minimize left focus on " +
                    $"{restoredFocus?.GetType().Name ?? "null"}; " +
                    $"the original connection received [{sentInput}].");
                Assert.AreEqual(
                    2,
                    keyEvents.Length,
                    $"Expected A down and release, received [{sentInput}].");
                Assert.AreEqual(RdpInputType.Keyboard, keyEvents[0].Type);
                Assert.AreEqual(0x1E, keyEvents[0].Code);
                Assert.AreEqual(
                    RdpKeyboardFlags.None,
                    (RdpKeyboardFlags)keyEvents[0].Flags);
                Assert.AreEqual(RdpInputType.Keyboard, keyEvents[1].Type);
                Assert.AreEqual(0x1E, keyEvents[1].Code);
                Assert.AreEqual(
                    RdpKeyboardFlags.Release,
                    (RdpKeyboardFlags)keyEvents[1].Flags);

                await ExitThroughToolbarMenuAsync(
                    window,
                    revealFirst: true);
                await WaitUntilAsync(
                    () => window.WindowState == WindowState.Normal,
                    "The restored RDP fullscreen did not exit.");
            }
            finally
            {
                window.WindowState = WindowState.Normal;
                await workspace.DisposeAsync();
                window.Close();
                Dispatcher.UIThread.RunJobs();
                ResetTestTheme();
            }
        });
    }

    [TestMethod]
    public async Task RdpFullscreen_CloseEndsOnlyCurrentTabAndDisconnectCanExit()
    {
        var firstHost = await CreateRdpHostAsync(
            "Fullscreen first",
            "198.51.100.64");
        var secondHost = await CreateRdpHostAsync(
            "Fullscreen second",
            "198.51.100.65");
        var firstConnection = new FakeRdpSessionConnection();
        var secondConnection = new FakeRdpSessionConnection();
        var factory = new UiRdpConnectionFactory();
        factory.EnqueueConnection(firstConnection);
        factory.EnqueueConnection(secondConnection);

        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var workspace = new WorkspaceViewModel(
                _service,
                new UiSshConnectionFactory(),
                rdpFactory: factory);
            var window = new WorkspaceWindow(workspace)
            {
                Width = WindowWidth,
                Height = WindowHeight,
            };
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                await ConnectHostAsync(workspace, firstHost);
                var first = workspace.SelectedRdpSession!;
                await ConnectHostAsync(workspace, secondHost);
                var second = workspace.SelectedRdpSession!;
                Assert.AreNotSame(first, second);
                Assert.AreEqual(2, workspace.Tabs.Count);

                workspace.SelectedTab = first;
                Dispatcher.UIThread.RunJobs();
                var fullscreenButton = FindNamed<Arc.Button>(
                    window,
                    "RdpFullscreenButton");
                await WaitUntilHittableAsync(window, fullscreenButton);
                ClickButton(window, fullscreenButton);
                await WaitUntilAsync(
                    () => window.WindowState == WindowState.FullScreen,
                    "The first RDP workspace did not enter fullscreen.");

                var close = FindNamed<Arc.Button>(
                    window,
                    "RdpFullscreenCloseButton");
                await RevealToolbarAsync(window);
                await WaitUntilHittableAsync(window, close);
                ClickButton(window, close);
                await WaitUntilAsync(
                    () => workspace.Tabs.Count == 1 &&
                          firstConnection.IsDisposed &&
                          window.WindowState == WindowState.Normal,
                    "Closing RDP fullscreen did not end only the current tab.");

                Assert.IsTrue(workspace.Tabs.Contains(second));
                Assert.IsTrue(second.IsConnected);
                Assert.AreEqual(1, firstConnection.DisposeCount);
                Assert.AreEqual(0, secondConnection.DisposeCount);
                Assert.AreEqual(2, factory.CreateCount);

                workspace.SelectedTab = second;
                Dispatcher.UIThread.RunJobs();
                await ConnectFullscreenAsync(window, fullscreenButton);
                secondConnection.EmitDisconnected("test-disconnect");
                await WaitUntilAsync(
                    () => !workspace.SelectedRdpSession!.IsConnected,
                    "The RDP session did not enter its disconnected state.");
                Assert.AreEqual(WindowState.FullScreen, window.WindowState);
                Assert.IsTrue(FindNamed<Grid>(
                    window,
                    "RdpFullscreenOverlay").IsVisible);

                await ExitThroughToolbarMenuAsync(
                    window,
                    revealFirst: true);
                await WaitUntilAsync(
                    () => window.WindowState == WindowState.Normal &&
                          !FindNamed<Grid>(
                              window,
                              "RdpFullscreenOverlay").IsVisible,
                    "A disconnected RDP fullscreen could not be exited.");
            }
            finally
            {
                window.WindowState = WindowState.Normal;
                await workspace.DisposeAsync();
                window.Close();
                Dispatcher.UIThread.RunJobs();
                ResetTestTheme();
            }
        });
    }

    [TestMethod]
    public async Task RdpFullscreen_HeadlessRendersLightAndDarkEvidence()
    {
        var host = await CreateRdpHostAsync("Fullscreen evidence", "198.51.100.66");
        var connection = new FakeRdpSessionConnection();
        var factory = new UiRdpConnectionFactory();
        factory.EnqueueConnection(connection);

        await RunUiAsync(async () =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("zh-Hans"));
            Palette.Apply(dark: false);
            var workspace = new WorkspaceViewModel(
                _service,
                new UiSshConnectionFactory(),
                rdpFactory: factory);
            var window = new WorkspaceWindow(workspace)
            {
                Width = WindowWidth,
                Height = WindowHeight,
            };
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                await ConnectHostAsync(workspace, host);
                var session = workspace.SelectedRdpSession!;
                connection.EmitFrame(
                    new RdpFrameInfo(640, 360, 2560, 1, 1, null),
                    FrameBytes(640, 360, 2560));
                await WaitUntilAsync(
                    () => session.HasRemoteFrame,
                    "The RDP frame did not render.");

                var fullscreenButton = FindNamed<Arc.Button>(
                    window,
                    "RdpFullscreenButton");
                await WaitUntilHittableAsync(window, fullscreenButton);
                ClickButton(window, fullscreenButton);
                await WaitUntilAsync(
                    () => window.WindowState == WindowState.FullScreen,
                    "The RDP workspace did not enter fullscreen for evidence.");
                Dispatcher.UIThread.RunJobs();

                await RevealToolbarAsync(window);
                await WaitUntilAsync(
                    () =>
                    {
                        var toolbar = FindNamed<Border>(
                            window,
                            "RdpFullscreenToolbar");
                        return toolbar.Bounds.Width > 200 &&
                               toolbar.Bounds.Height > 20 &&
                               FindNamed<TextBlock>(
                                   window,
                                   "RdpFullscreenEndpoint").Bounds.Width > 0.5 &&
                               FindNamed<Arc.Button>(
                                   window,
                                   "RdpFullscreenMinimizeButton").Bounds.Width > 0.5 &&
                               FindNamed<Arc.Button>(
                                   window,
                                   "RdpFullscreenMenuButton").Bounds.Width > 0.5 &&
                               FindNamed<Arc.Button>(
                                   window,
                                   "RdpFullscreenCloseButton").Bounds.Width > 0.5;
                    },
                    "The RDP fullscreen toolbar did not complete layout for evidence.");

                var directory = GetEvidenceDirectory();
                var lightPath = Path.Combine(
                    directory,
                    "rdp-fullscreen-light.png");
                var darkPath = Path.Combine(
                    directory,
                    "rdp-fullscreen-dark.png");
                SaveRenderedFrame(window, lightPath);

                Palette.Apply(dark: true);
                Dispatcher.UIThread.RunJobs();
                SaveRenderedFrame(window, darkPath);

                var light = await File.ReadAllBytesAsync(lightPath);
                var dark = await File.ReadAllBytesAsync(darkPath);
                Assert.IsFalse(
                    light.AsSpan().SequenceEqual(dark),
                    "The light and dark RDP fullscreen evidence are identical.");
            }
            finally
            {
                window.WindowState = WindowState.Normal;
                await workspace.DisposeAsync();
                window.Close();
                Dispatcher.UIThread.RunJobs();
                ResetTestTheme();
            }
        });
    }

    private async Task ConnectHostAsync(
        WorkspaceViewModel workspace,
        HostProfile host)
    {
        await workspace.ConnectHostAsync(host);
        await WaitUntilAsync(
            () => workspace.SelectedRdpSession is { IsConnected: true } &&
                  workspace.IsRdpSessionVisible,
            "The RDP tab did not connect.");
        Dispatcher.UIThread.RunJobs();
    }

    private static async Task ConnectFullscreenAsync(
        Window window,
        Arc.Button fullscreenButton)
    {
        await WaitUntilHittableAsync(window, fullscreenButton);
        ClickButton(window, fullscreenButton);
        await WaitUntilAsync(
            () => window.WindowState == WindowState.FullScreen,
            "The RDP workspace did not enter fullscreen.");
    }

    private static async Task ExitThroughToolbarMenuAsync(
        Window window,
        bool revealFirst = false)
    {
        if (revealFirst)
        {
            await RevealToolbarAsync(window);
        }

        var menu = FindNamed<Arc.DropdownMenu>(
            window,
            "RdpFullscreenMenu");
        if (!menu.IsOpen)
        {
            var trigger = FindNamed<Arc.Button>(
                window,
                "RdpFullscreenMenuButton");
            ClickButton(window, trigger);
            await WaitUntilAsync(
                () => menu.IsOpen,
                "The RDP fullscreen menu did not open.");
        }

        menu.Items.OfType<Arc.MenuEntry>()
            .Single(entry => entry.Name == "RdpFullscreenExitMenuItem")
            .PerformClick();
        Dispatcher.UIThread.RunJobs();
    }

    private static async Task OpenToolbarMenuAsync(Window window)
    {
        var menu = FindNamed<Arc.DropdownMenu>(
            window,
            "RdpFullscreenMenu");
        var trigger = FindNamed<Arc.Button>(
            window,
            "RdpFullscreenMenuButton");
        await WaitUntilHittableAsync(window, trigger);
        ClickButton(window, trigger);
        await WaitUntilAsync(
            () => menu.IsOpen,
            "The RDP fullscreen menu did not open.");
    }

    private static void MovePointerToWindowCenter(Window window)
    {
        window.MouseMove(
            new Point(
                window.Bounds.Width / 2,
                window.Bounds.Height / 2),
            RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();
    }

    private static async Task RevealToolbarAsync(Window window)
    {
        RevealToolbar(window);
        await WaitUntilAsync(
            () => FindNamed<Border>(
                      window,
                      "RdpFullscreenToolbar").IsHitTestVisible,
            "The RDP fullscreen toolbar did not reveal.");
    }

    private static void RevealToolbar(Window window)
    {
        window.MouseMove(
            new Point(
                window.Bounds.Width / 2,
                1),
            RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();
    }

    private static async Task WaitForToolbarHiddenAsync(Window window)
    {
        await WaitUntilAsync(
            () => !FindNamed<Border>(
                      window,
                      "RdpFullscreenToolbar").IsHitTestVisible &&
                  FindNamed<Border>(
                      window,
                      "RdpFullscreenToolbar").Opacity <= 0.01,
            "The RDP fullscreen toolbar did not hide.");
    }

    private static void AssertSameViewportAndSession(
        WorkspaceViewModel workspace,
        Window window,
        RdpViewportView viewport,
        RdpSessionTabViewModel session,
        UiRdpConnectionFactory factory,
        FakeRdpSessionConnection connection)
    {
        Assert.AreSame(session, workspace.SelectedRdpSession);
        Assert.AreSame(session, workspace.SelectedTab);
        Assert.AreSame(session, viewport.DataContext);
        Assert.IsTrue(window.GetVisualDescendants()
            .OfType<RdpViewportView>()
            .Any(view => ReferenceEquals(view, viewport)));
        Assert.AreEqual(1, factory.CreateCount);
        Assert.AreEqual(1, connection.StartCount);
    }

    private static void AssertFullBleed(
        Window window,
        RdpViewportView viewport)
    {
        Dispatcher.UIThread.RunJobs();
        var origin = viewport.TranslatePoint(new Point(0, 0), window);
        Assert.IsNotNull(origin);
        Assert.IsTrue(
            Math.Abs(origin.Value.X) <= 0.5 &&
            Math.Abs(origin.Value.Y) <= 0.5,
            "The RDP viewport did not start at the fullscreen edge.");
        Assert.AreEqual(
            window.Bounds.Width,
            viewport.Bounds.Width,
            1,
            "The RDP viewport left a horizontal gap in fullscreen.");
        Assert.AreEqual(
            window.Bounds.Height,
            viewport.Bounds.Height,
            1,
            "The RDP viewport left a vertical gap in fullscreen.");
    }

    private static void AssertStatusRail(Window window, bool visible)
    {
        var sessionView = window.GetVisualDescendants()
            .OfType<RdpSessionView>()
            .Single(view => view.IsEffectivelyVisible);
        var rail = FindNamed<Border>(sessionView, "RdpStatusRail");
        var layout = FindNamed<Grid>(sessionView, "RdpLayout");

        Assert.AreEqual(visible, rail.IsVisible);
        Assert.AreEqual(!visible, layout.RowDefinitions[1].Height.IsAbsolute &&
                                layout.RowDefinitions[1].Height.Value == 0);
        Assert.AreEqual(visible, layout.RowDefinitions[1].Height.IsAuto);
    }

    private static RdpViewportView FindVisibleViewport(Window window)
    {
        return window.GetVisualDescendants()
            .OfType<RdpViewportView>()
            .Single(view => view.IsEffectivelyVisible);
    }

    private static void AssertRemoteDesktopHit(
        Window window,
        RdpSessionView sessionView,
        Point point)
    {
        var hit = window.InputHitTest(point) as Visual;
        Assert.IsNotNull(
            hit,
            $"No remote desktop target was found at {point}.");
        Assert.IsTrue(
            ReferenceEquals(hit, sessionView) ||
            hit.GetVisualAncestors().Any(ancestor =>
                ReferenceEquals(ancestor, sessionView)),
            $"The hidden fullscreen chrome intercepted desktop input at {point}.");
    }

    private async Task<HostProfile> CreateRdpHostAsync(
        string name,
        string address)
    {
        return await _service.CreateAsync(new HostProfile
        {
            Name = name,
            Address = address,
            Port = 3389,
            Username = "administrator",
            Protocol = ConnectionProtocol.Rdp,
            Tags = [],
            Notes = string.Empty,
        });
    }

    private static byte[] FrameBytes(
        int width,
        int height,
        int stride)
    {
        var bytes = new byte[stride * height];
        for (var row = 0; row < height; row++)
        {
            for (var column = 0; column < width; column++)
            {
                var offset = row * stride + column * 4;
                bytes[offset] = 36;
                bytes[offset + 1] = 112;
                bytes[offset + 2] = 210;
                bytes[offset + 3] = 255;
            }
        }

        return bytes;
    }

    private static void SaveRenderedFrame(Window window, string path)
    {
        Dispatcher.UIThread.RunJobs();
        using var frame = window.CaptureRenderedFrame();
        Assert.IsNotNull(frame, $"No rendered frame was captured for {path}.");
        frame.Save(path);
        Assert.IsTrue(
            new FileInfo(path).Length > 1_024,
            $"{path} should contain rendered content.");
    }

    private static async Task WaitUntilHittableAsync(
        Window window,
        Control control)
    {
        await WaitUntilAsync(
            () => TryGetHittableControlPoint(window, control, out _),
            $"The {control.Name} control did not become hittable.");
    }

    private static void ClickButton(Window window, Control control)
    {
        Dispatcher.UIThread.RunJobs();
        Assert.IsTrue(
            TryGetHittableControlPoint(window, control, out var point),
            $"The {control.Name} control is not hittable.");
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

    private static bool TryGetHittableControlPoint(
        Window window,
        Control control,
        out Point point)
    {
        point = default;
        if (!control.IsEffectivelyVisible ||
            !control.IsEnabled ||
            !control.IsHitTestVisible ||
            control.Bounds.Width <= 0.5 ||
            control.Bounds.Height <= 0.5 ||
            control.TranslatePoint(
                new Point(
                    control.Bounds.Width / 2,
                    control.Bounds.Height / 2),
                window) is not { } center)
        {
            return false;
        }

        point = center;
        var hit = window.InputHitTest(point) as Visual;
        return hit is not null &&
               (ReferenceEquals(hit, control) ||
                hit.GetVisualAncestors().Any(ancestor =>
                    ReferenceEquals(ancestor, control)));
    }

    private static T FindNamed<T>(Visual root, string name)
        where T : Control
    {
        return root.GetVisualDescendants()
            .OfType<T>()
            .Single(control => control.Name == name);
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

    private static void UseTestTheme()
    {
        Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
        Palette.Apply(dark: false);
    }

    private static void ResetTestTheme()
    {
        Palette.Apply(dark: false);
        Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
    }

    private static string GetEvidenceDirectory()
    {
        var directory = Path.Combine(
            FindRepositoryRoot().FullName,
            "artifacts",
            "verify",
            "session-polish");
        Directory.CreateDirectory(directory);
        return directory;
    }

    private static DirectoryInfo FindRepositoryRoot()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null &&
               !File.Exists(Path.Combine(
                   directory.FullName,
                   "Remote.slnx")))
        {
            directory = directory.Parent;
        }

        return directory
            ?? throw new AssertFailedException(
                "The repository root was not found.");
    }

    private static Task RunUiAsync(Func<Task> action)
    {
        return UiTestRunner.RunAsync(action);
    }
}
