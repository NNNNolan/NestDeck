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
using NestDeck.Core.Hosts;
using NestDeck.Rdp;
using NestDeck.Services.Hosts;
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
public sealed class RdpCombinationMenuAcceptanceUiTests
{
    private static readonly string[] ExpectedActions =
    [
        "RdpCopyMenuItem",
        "RdpPasteMenuItem",
        "RdpAutotypeMenuItem",
        "RdpCtrlAltDelMenuItem",
        "RdpControlEscapeMenuItem",
        "RdpAltTabMenuItem",
        "RdpWindowsLockMenuItem",
        "RdpSaveClipboardFilesMenuItem",
        "RdpCaptureShortcutsMenuItem",
    ];

    private string _testDirectory = null!;
    private HostLibraryService _service = null!;

    [TestInitialize]
    public void Initialize()
    {
        _testDirectory = Path.Combine(
            Path.GetTempPath(),
            "NestDeck.UI.Tests",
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

    [TestMethod]
    public async Task CombinationMenu_ExposesNineActions()
    {
        var host = await CreateRdpHostAsync(
            "Combination actions",
            "198.51.100.130");
        var connection = new FakeRdpSessionConnection();
        var factory = new UiRdpConnectionFactory();
        factory.EnqueueConnection(connection);

        await RunUiAsync(async () =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
            Palette.Apply(dark: false);
            var workspace = new WorkspaceViewModel(
                _service,
                new UiSshConnectionFactory(),
                rdpFactory: factory);
            var window = new WorkspaceWindow(workspace)
            {
                Width = 1000,
                Height = 700,
            };
            try
            {
                window.Show();
                var session = await ConnectAsync(workspace, host);
                await PresentFrameAsync(connection, session);
                var keysButton = FindNamed<Arc.Button>(
                    window,
                    "RdpKeysButton");
                await WaitUntilHittableAsync(window, keysButton);
                ClickButton(window, keysButton);
                var menu = FindNamed<Arc.DropdownMenu>(
                    window,
                    "RdpKeysMenu");
                await WaitUntilAsync(
                    () => menu.IsOpen,
                    "The RDP combination menu did not open.");

                var actions = menu.Items
                    .OfType<Arc.MenuEntry>()
                    .ToArray();
                CollectionAssert.AreEqual(
                    ExpectedActions,
                    actions.Select(entry => entry.Name).ToArray(),
                    "The RDP combination menu does not expose the nine actions.");
                AssertActionLabel(actions, "RdpCopyMenuItem", "RdpCopy");
                AssertActionLabel(actions, "RdpPasteMenuItem", "RdpPaste");
                AssertActionLabel(
                    actions,
                    "RdpAutotypeMenuItem",
                    "RdpAutotype");
                AssertActionLabel(
                    actions,
                    "RdpCtrlAltDelMenuItem",
                    "RdpCtrlAltDel");
                AssertActionLabel(
                    actions,
                    "RdpCaptureShortcutsMenuItem",
                    "RdpCaptureShortcuts");
                var save = actions.Single(entry =>
                    entry.Name == "RdpSaveClipboardFilesMenuItem");
                Assert.IsFalse(
                    string.IsNullOrWhiteSpace(save.Header?.ToString()),
                    "The save-files action has no label.");
                Assert.IsFalse(
                    save.IsEnabled,
                    "Save files was enabled without a valid remote file clipboard list.");
                Assert.IsTrue(
                    session.IsKeyboardCaptureEnabled,
                    "Keyboard capture was disabled by default.");
            }
            finally
            {
                window.Close();
                await workspace.DisposeAsync();
                ResetTestState();
            }
        });
    }

    [TestMethod]
    public async Task FullscreenMenu_ExposesNineActions()
    {
        var host = await CreateRdpHostAsync(
            "Fullscreen combination actions",
            "198.51.100.131");
        var connection = new FakeRdpSessionConnection();
        var factory = new UiRdpConnectionFactory();
        factory.EnqueueConnection(connection);

        await RunUiAsync(async () =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
            Palette.Apply(dark: false);
            var workspace = new WorkspaceViewModel(
                _service,
                new UiSshConnectionFactory(),
                rdpFactory: factory);
            var window = new WorkspaceWindow(workspace)
            {
                Width = 1000,
                Height = 700,
            };
            try
            {
                window.Show();
                var session = await ConnectAsync(workspace, host);
                await PresentFrameAsync(connection, session);
                var fullscreenButton = FindNamed<Arc.Button>(
                    window,
                    "RdpFullscreenButton");
                await WaitUntilHittableAsync(window, fullscreenButton);
                ClickButton(window, fullscreenButton);
                await WaitUntilAsync(
                    () => window.WindowState == WindowState.FullScreen,
                    "The RDP workspace did not enter fullscreen.");

                window.MouseMove(
                    new Point(window.Bounds.Width / 2, 1),
                    RawInputModifiers.None);
                Dispatcher.UIThread.RunJobs();
                var menuButton = FindNamed<Arc.Button>(
                    window,
                    "RdpFullscreenMenuButton");
                await WaitUntilHittableAsync(window, menuButton);
                ClickButton(window, menuButton);
                var menu = FindNamed<Arc.DropdownMenu>(
                    window,
                    "RdpFullscreenMenu");
                await WaitUntilAsync(
                    () => menu.IsOpen,
                    "The RDP fullscreen menu did not open.");

                var entries = menu.Items.OfType<Arc.MenuEntry>().ToArray();
                var actions = entries
                    .Where(entry => entry.Name != "RdpFullscreenExitMenuItem")
                    .ToArray();
                string[] expected = ExpectedActions
                    .Select(name => name.Replace(
                        "Rdp",
                        "RdpFullscreen",
                        StringComparison.Ordinal))
                    .ToArray();
                CollectionAssert.AreEqual(
                    expected,
                    actions.Select(entry => entry.Name).ToArray(),
                    "The RDP fullscreen menu does not expose the nine actions.");
                Assert.IsTrue(
                    entries.Any(entry =>
                        entry.Name == "RdpFullscreenExitMenuItem"),
                    "The fullscreen menu lost its exit action.");
            }
            finally
            {
                window.WindowState = WindowState.Normal;
                window.Close();
                await workspace.DisposeAsync();
                ResetTestState();
            }
        });
    }

    [TestMethod]
    public async Task CaptureIsOnByDefault_AndCanBeDisabledFromTheMenu()
    {
        var host = await CreateRdpHostAsync(
            "Capture defaults",
            "198.51.100.132");
        var connection = new FakeRdpSessionConnection();
        var factory = new UiRdpConnectionFactory();
        factory.EnqueueConnection(connection);
        var grab = new FakeKeyboardGrab();

        await RunUiAsync(async () =>
        {
            Palette.Apply(dark: false);
            var workspace = new WorkspaceViewModel(
                _service,
                new UiSshConnectionFactory(),
                rdpFactory: factory);
            var window = new WorkspaceWindow(workspace, grab)
            {
                Width = 1000,
                Height = 700,
            };
            try
            {
                window.Show();
                var session = await ConnectAsync(workspace, host);
                await PresentFrameAsync(connection, session);
                window.Activate();
                Dispatcher.UIThread.RunJobs();
                var viewport = FindViewport(window);
                viewport.Focus();
                Dispatcher.UIThread.RunJobs();

                Assert.IsTrue(session.IsKeyboardCaptureEnabled);
                await WaitUntilAsync(
                    () => grab.IsEngaged,
                    "Keyboard capture did not engage by default.");
                connection.InputEvents.Clear();

                Assert.IsTrue(grab.Intercept(0x12, 0x38, false, false));
                Assert.IsTrue(grab.Intercept(0x09, 0x0F, false, false));
                Assert.IsTrue(grab.Intercept(0x09, 0x0F, false, true));
                Assert.IsTrue(grab.Intercept(0x12, 0x38, false, true));
                Assert.IsTrue(grab.Intercept(0xA2, 0x1D, false, false));
                Assert.IsTrue(grab.Intercept(0x1B, 0x01, false, false));
                Assert.IsTrue(grab.Intercept(0x1B, 0x01, false, true));
                Assert.IsTrue(grab.Intercept(0xA2, 0x1D, false, true));
                Dispatcher.UIThread.RunJobs();

                AssertKeyboard(connection.InputEvents[0], 0x38, false);
                AssertKeyboard(connection.InputEvents[1], 0x0F, false);
                AssertKeyboard(
                    connection.InputEvents[2],
                    0x0F,
                    release: true);
                AssertKeyboard(
                    connection.InputEvents[3],
                    0x38,
                    release: true);
                AssertKeyboard(connection.InputEvents[4], 0x1D, false);
                AssertKeyboard(connection.InputEvents[5], 0x01, false);
                AssertKeyboard(
                    connection.InputEvents[6],
                    0x01,
                    release: true);
                AssertKeyboard(
                    connection.InputEvents[7],
                    0x1D,
                    release: true);

                var keysButton = FindNamed<Arc.Button>(
                    window,
                    "RdpKeysButton");
                await WaitUntilHittableAsync(window, keysButton);
                ClickButton(window, keysButton);
                var menu = FindNamed<Arc.DropdownMenu>(
                    window,
                    "RdpKeysMenu");
                await WaitUntilAsync(
                    () => menu.IsOpen,
                    "The RDP combination menu did not open.");
                var capture = menu.Items
                    .OfType<Arc.MenuEntry>()
                    .Single(entry =>
                        entry.Name == "RdpCaptureShortcutsMenuItem");
                Assert.IsTrue(capture.IsChecked);
                capture.PerformClick();
                await WaitUntilAsync(
                    () => !session.IsKeyboardCaptureEnabled && !menu.IsOpen && viewport.IsFocused,
                    "The capture menu did not disable keyboard capture and return focus.");
                Assert.IsFalse(grab.IsEngaged);
                Assert.IsFalse(
                    grab.Intercept(0x09, 0x0F, extended: false, isUp: false),
                    "Alt+Tab was intercepted after capture was disabled.");
            }
            finally
            {
                window.Close();
                await workspace.DisposeAsync();
            }
        });
    }

    private static void AssertActionLabel(
        IReadOnlyList<Arc.MenuEntry> actions,
        string name,
        string resourceKey)
    {
        var action = actions.Single(entry => entry.Name == name);
        Assert.AreEqual(
            Strings.Get(resourceKey),
            action.Header?.ToString(),
            $"The {name} label does not use {resourceKey}.");
    }

    private static void AssertKeyboard(
        RdpInputEvent input,
        ushort code,
        bool release)
    {
        Assert.AreEqual(RdpInputType.Keyboard, input.Type);
        Assert.AreEqual(code, input.Code);
        Assert.AreEqual(
            release
                ? RdpKeyboardFlags.Release
                : RdpKeyboardFlags.None,
            (RdpKeyboardFlags)input.Flags);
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

    private static async Task<RdpSessionTabViewModel> ConnectAsync(
        WorkspaceViewModel workspace,
        HostProfile host)
    {
        await workspace.ConnectHostAsync(host);
        await WaitUntilAsync(
            () => workspace.SelectedRdpSession is { IsConnected: true } &&
                  workspace.IsRdpSessionVisible,
            "The RDP tab did not connect.");
        Dispatcher.UIThread.RunJobs();
        return workspace.SelectedRdpSession
            ?? throw new AssertFailedException(
                "The selected host was not RDP.");
    }

    private static async Task PresentFrameAsync(
        FakeRdpSessionConnection connection,
        RdpSessionTabViewModel session)
    {
        var frame = new RdpFrameInfo(800, 600, 3200, 1, 1, null);
        connection.EmitFrame(
            frame,
            FrameBytes(frame.Width, frame.Height, frame.Stride));
        await WaitUntilAsync(
            () => session.HasRemoteFrame,
            "The RDP frame did not render.");
        Dispatcher.UIThread.RunJobs();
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

    private static async Task WaitUntilHittableAsync(
        Window window,
        Control control)
    {
        await WaitUntilAsync(
            () => TryGetHittableControlPoint(window, control, out _),
            $"The {control.Name} control did not become hittable.");
    }

    private static T FindNamed<T>(Visual root, string name)
        where T : Control
    {
        return root.GetVisualDescendants()
            .OfType<T>()
            .Single(control => control.Name == name);
    }

    private static RdpViewportView FindViewport(Visual root)
    {
        return root.GetVisualDescendants()
            .OfType<RdpViewportView>()
            .Single(view => view.IsEffectivelyVisible);
    }

    private static Task RunUiAsync(Func<Task> action)
    {
        return UiTestRunner.RunAsync(action);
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

    private static void ResetTestState()
    {
        Palette.Apply(dark: false);
        Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
    }
}
