using System.Diagnostics;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.Core.Hosts;
using NestDeck.Rdp;
using NestDeck.Services.Hosts;
using NestDeck.Models.Settings;
using NestDeck.Platform;
using NestDeck.Resources;
using NestDeck.Styles;
using NestDeck.ViewModels.Sessions;
using NestDeck.ViewModels.Workspace;
using NestDeck.Views.Sessions;
using NestDeck.Views.Workspace;
using Arc = TKCode.Arc;

namespace NestDeck.UI.Tests;

[TestClass]
public sealed class RdpKeyboardCaptureUiTests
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
    public async Task Capture_EngagesOnRdpTabSelectionAndReleasesBeforeLocalFocus()
    {
        var host = await CreateRdpHostAsync("Capture focus", "198.51.100.81");
        var connection = new FakeRdpSessionConnection();
        var factory = new UiRdpConnectionFactory();
        factory.EnqueueConnection(connection);

        await RunUiAsync(async () =>
        {
            Palette.Apply(dark: false);
            var workspace = new WorkspaceViewModel(
                _service,
                new UiSshConnectionFactory(),
                rdpFactory: factory);
            var grab = new FakeKeyboardGrab();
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
                await WaitUntilAsync(
                    () => viewport.IsFocused,
                    "The active RDP tab did not focus the remote desktop.");
                Assert.AreEqual(1, grab.AttachCount);
                await WaitUntilAsync(
                    () => grab.IsEngaged,
                    "Keyboard capture did not engage.");
                connection.InputEvents.Clear();

                Assert.IsTrue(grab.Intercept(
                    0x5B,
                    0x5B,
                    extended: true,
                    isUp: false));
                Assert.IsTrue(grab.Intercept(
                    0x5B,
                    0x5B,
                    extended: true,
                    isUp: true));
                AssertKeyboard(
                    connection.InputEvents[0],
                    0x5B,
                    RdpKeyboardFlags.Extended);
                AssertKeyboard(
                    connection.InputEvents[1],
                    0x5B,
                    RdpKeyboardFlags.Extended | RdpKeyboardFlags.Release);
                connection.InputEvents.Clear();

                Assert.IsTrue(grab.Intercept(
                    0xA2,
                    0x1D,
                    extended: false,
                    isUp: false));
                FindNamed<Arc.Button>(
                    window,
                    "RdpFullscreenButton").Focus();
                Dispatcher.UIThread.RunJobs();

                await WaitUntilAsync(
                    () => !grab.IsEngaged,
                    "Keyboard capture did not release on local focus.");
                Assert.IsFalse(grab.IsInstalled);
                Assert.IsTrue(connection.InputEvents.Any(input =>
                    input.Type == RdpInputType.Keyboard &&
                    input.Code == 0x1D &&
                    ((RdpKeyboardFlags)input.Flags)
                        .HasFlag(RdpKeyboardFlags.Release)));

                workspace.ShowHostsCommand.Execute(null);
                Dispatcher.UIThread.RunJobs();
                var tab = FindNamed<Arc.Tabs>(window, "SessionTabs")
                    .GetVisualDescendants()
                    .OfType<Arc.TabItem>()
                    .Single(item => ReferenceEquals(item.DataContext, session));
                await WaitUntilHittableAsync(window, tab);
                ClickButton(window, tab);
                await WaitUntilAsync(
                    () => tab.IsSelected && viewport.IsFocused && grab.IsEngaged,
                    "Returning to the RDP tab did not restore remote desktop focus and capture.");
            }
            finally
            {
                window.Close();
                await workspace.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task CapturedKey_IsConsumedOnlyAfterSuccessfulEnqueue()
    {
        var host = await CreateRdpHostAsync("Capture queue", "198.51.100.82");
        var connection = new FakeRdpSessionConnection();
        var factory = new UiRdpConnectionFactory();
        factory.EnqueueConnection(connection);

        await RunUiAsync(async () =>
        {
            Palette.Apply(dark: false);
            var workspace = new WorkspaceViewModel(
                _service,
                new UiSshConnectionFactory(),
                rdpFactory: factory);
            var grab = new FakeKeyboardGrab();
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
                FindViewport(window).Focus();
                Dispatcher.UIThread.RunJobs();
                session.IsKeyboardCaptureEnabled = true;
                await WaitUntilAsync(
                    () => grab.IsEngaged,
                    "Keyboard capture did not engage.");
                connection.InputEvents.Clear();

                connection.QueueInputStatus = RdpOperationStatus.QueueFull;
                Assert.IsFalse(grab.Intercept(
                    0x5B,
                    0x5B,
                    extended: true,
                    isUp: false));
                Assert.AreEqual(0, connection.InputEvents.Count);

                connection.QueueInputStatus = RdpOperationStatus.Ok;
                Assert.IsTrue(grab.Intercept(
                    0x5B,
                    0x5B,
                    extended: true,
                    isUp: false));
                Assert.IsTrue(grab.Intercept(
                    0x5B,
                    0x5B,
                    extended: true,
                    isUp: true));
                Assert.AreEqual(2, connection.InputEvents.Count);
            }
            finally
            {
                window.Close();
                await workspace.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task AltM_ReleasesRemoteAltBeforeOpeningLauncher()
    {
        var host = await CreateRdpHostAsync("Capture search", "198.51.100.83");
        var connection = new FakeRdpSessionConnection();
        var factory = new UiRdpConnectionFactory();
        factory.EnqueueConnection(connection);

        await RunUiAsync(async () =>
        {
            Palette.Apply(dark: false);
            var workspace = new WorkspaceViewModel(
                _service,
                new UiSshConnectionFactory(),
                rdpFactory: factory);
            var grab = new FakeKeyboardGrab();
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
                FindViewport(window).Focus();
                Dispatcher.UIThread.RunJobs();
                session.IsKeyboardCaptureEnabled = true;
                await WaitUntilAsync(
                    () => grab.IsEngaged,
                    "Keyboard capture did not engage.");
                connection.InputEvents.Clear();

                Assert.IsTrue(grab.Intercept(
                    0x12,
                    0x38,
                    extended: false,
                    isUp: false));
                Assert.IsTrue(grab.Intercept(
                    0x4D,
                    0x32,
                    extended: false,
                    isUp: false));
                await WaitUntilAsync(
                    () => window.LauncherWindow is not null,
                    "The local search window did not open.");

                Assert.IsFalse(grab.IsEngaged);
                Assert.IsFalse(connection.InputEvents.Any(input =>
                    input.Code == 0x32));
                Assert.IsTrue(connection.InputEvents.Any(input =>
                    input.Code == 0x38 &&
                    ((RdpKeyboardFlags)input.Flags)
                        .HasFlag(RdpKeyboardFlags.Release)));
            }
            finally
            {
                window.Close();
                await workspace.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task ConfiguredShortcut_ReleasesRemoteModifiersBeforeLauncher()
    {
        var host = await CreateRdpHostAsync(
            "Capture configured shortcut",
            "198.51.100.91");
        var connection = new FakeRdpSessionConnection();
        var factory = new UiRdpConnectionFactory();
        factory.EnqueueConnection(connection);

        await RunUiAsync(async () =>
        {
            using var hotkey = new LauncherHotkeyService(
                registrar: null,
                isWindows: false);
            hotkey.ApplySaved("Ctrl+Shift+K");
            Palette.Apply(dark: false);
            var workspace = new WorkspaceViewModel(
                _service,
                new UiSshConnectionFactory(),
                rdpFactory: factory);
            var grab = new FakeKeyboardGrab();
            var window = new WorkspaceWindow(
                workspace,
                grab,
                hotkey)
            {
                Width = 1000,
                Height = 700,
            };
            try
            {
                window.Show();
                var session = await ConnectAsync(workspace, host);
                await PresentFrameAsync(connection, session);
                FindViewport(window).Focus();
                Dispatcher.UIThread.RunJobs();
                session.IsKeyboardCaptureEnabled = true;
                await WaitUntilAsync(
                    () => grab.IsEngaged,
                    "Keyboard capture did not engage.");
                connection.InputEvents.Clear();

                Assert.IsTrue(grab.Intercept(
                    0xA2,
                    0x1D,
                    extended: false,
                    isUp: false));
                Assert.IsTrue(grab.Intercept(
                    0xA0,
                    0x2A,
                    extended: false,
                    isUp: false));
                Assert.IsTrue(grab.Intercept(
                    0x4B,
                    0x25,
                    extended: false,
                    isUp: false));
                await WaitUntilAsync(
                    () => window.LauncherWindow is not null,
                    "The configured shortcut did not open the launcher.");

                Assert.IsFalse(grab.IsEngaged);
                Assert.IsFalse(connection.InputEvents.Any(input =>
                    input.Code == 0x25));
                Assert.IsTrue(connection.InputEvents.Any(input =>
                    input.Code == 0x1D &&
                    ((RdpKeyboardFlags)input.Flags)
                        .HasFlag(RdpKeyboardFlags.Release)));
                Assert.IsTrue(connection.InputEvents.Any(input =>
                    input.Code == 0x2A &&
                    ((RdpKeyboardFlags)input.Flags)
                        .HasFlag(RdpKeyboardFlags.Release)));
            }
            finally
            {
                window.Close();
                await workspace.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task FailedUnregister_KeepsOldShortcutActiveInWorkspaceCapture()
    {
        var host = await CreateRdpHostAsync(
            "Capture registered hotkey",
            "198.51.100.93");
        var connection = new FakeRdpSessionConnection();
        var factory = new UiRdpConnectionFactory();
        factory.EnqueueConnection(connection);

        await RunUiAsync(async () =>
        {
            Palette.Apply(dark: false);
            var workspace = new WorkspaceViewModel(
                _service,
                new UiSshConnectionFactory(),
                rdpFactory: factory);
            var grab = new FakeKeyboardGrab();
            var registrar = new FakeHotkeyRegistrar
            {
                RejectedUnregisterId = 1
            };
            using var hotkey = new LauncherHotkeyService(
                registrar,
                isWindows: true);
            var window = new WorkspaceWindow(workspace, grab, hotkey)
            {
                Width = 1000,
                Height = 700,
            };
            hotkey.Attach(window);
            hotkey.ApplySaved("Ctrl+Alt+M");
            using (var preparation = hotkey.PrepareChange("Ctrl+K"))
            {
                Assert.IsTrue(preparation.IsSuccess);
                Assert.IsFalse(preparation.Commit());
            }

            Assert.IsFalse(hotkey.State.IsAvailable);
            Assert.AreEqual(
                LauncherShortcut.Parse("Ctrl+Alt+M"),
                hotkey.ActiveShortcut);
            Assert.IsTrue(registrar.IsRegistered(1, "Ctrl+Alt+M"));
            Assert.IsFalse(registrar.IsRegistered(2, "Ctrl+K"));

            try
            {
                window.Show();
                var session = await ConnectAsync(workspace, host);
                await PresentFrameAsync(connection, session);
                FindViewport(window).Focus();
                Dispatcher.UIThread.RunJobs();
                session.IsKeyboardCaptureEnabled = true;
                await WaitUntilAsync(
                    () => grab.IsEngaged,
                    "Keyboard capture did not engage.");
                connection.InputEvents.Clear();

                Assert.IsTrue(grab.Intercept(
                    0xA2,
                    0x1D,
                    extended: false,
                    isUp: false));
                Assert.IsTrue(grab.Intercept(
                    0x4B,
                    0x25,
                    extended: false,
                    isUp: false));
                Assert.IsTrue(grab.Intercept(
                    0x4B,
                    0x25,
                    extended: false,
                    isUp: true));
                Assert.IsTrue(grab.Intercept(
                    0xA2,
                    0x1D,
                    extended: false,
                    isUp: true));
                Dispatcher.UIThread.RunJobs();

                Assert.IsNull(
                    window.LauncherWindow,
                    "The rejected shortcut became active.");
                Assert.IsTrue(grab.IsEngaged);
                connection.InputEvents.Clear();

                Assert.IsTrue(grab.Intercept(
                    0xA2,
                    0x1D,
                    extended: false,
                    isUp: false));
                Assert.IsTrue(grab.Intercept(
                    0xA0,
                    0x38,
                    extended: false,
                    isUp: false));
                Assert.IsTrue(grab.Intercept(
                    0x4D,
                    0x32,
                    extended: false,
                    isUp: false));
                await WaitUntilAsync(
                    () => window.LauncherWindow is not null,
                    "The prior active shortcut did not open the launcher.");

                Assert.IsFalse(grab.IsEngaged);
                Assert.IsFalse(connection.InputEvents.Any(input =>
                    input.Code == 0x4D));
                Assert.IsTrue(connection.InputEvents.Any(input =>
                    input.Code == 0x1D &&
                    ((RdpKeyboardFlags)input.Flags)
                        .HasFlag(RdpKeyboardFlags.Release)));
                Assert.IsTrue(connection.InputEvents.Any(input =>
                    input.Code == 0x38 &&
                    ((RdpKeyboardFlags)input.Flags)
                        .HasFlag(RdpKeyboardFlags.Release)));
            }
            finally
            {
                window.Close();
                await workspace.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task HookFault_SuspendsCaptureAndReportsFailure()
    {
        var host = await CreateRdpHostAsync(
            "Capture fault",
            "198.51.100.92");
        var connection = new FakeRdpSessionConnection();
        var factory = new UiRdpConnectionFactory();
        factory.EnqueueConnection(connection);

        await RunUiAsync(async () =>
        {
            Palette.Apply(dark: false);
            var workspace = new WorkspaceViewModel(
                _service,
                new UiSshConnectionFactory(),
                rdpFactory: factory);
            var grab = new FakeKeyboardGrab();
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
                FindViewport(window).Focus();
                Dispatcher.UIThread.RunJobs();
                session.IsKeyboardCaptureEnabled = true;
                await WaitUntilAsync(
                    () => grab.IsEngaged,
                    "Keyboard capture did not engage.");

                grab.ReportFailure("simulated hook failure");
                await WaitUntilAsync(
                    () => !grab.IsEngaged &&
                          session.Notice == Strings.Format(
                              "RdpKeyboardCaptureFailed",
                              "simulated hook failure"),
                    "A hook fault did not stop capture and notify the user.");
            }
            finally
            {
                window.Close();
                await workspace.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task DisposeFailure_IsReportedAsCloseError()
    {
        var host = await CreateRdpHostAsync(
            "Capture dispose",
            "198.51.100.93");
        var connection = new FakeRdpSessionConnection();
        var factory = new UiRdpConnectionFactory();
        factory.EnqueueConnection(connection);

        await RunUiAsync(async () =>
        {
            Palette.Apply(dark: false);
            var workspace = new WorkspaceViewModel(
                _service,
                new UiSshConnectionFactory(),
                rdpFactory: factory);
            var grab = new FakeKeyboardGrab();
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
                FindViewport(window).Focus();
                Dispatcher.UIThread.RunJobs();
                session.IsKeyboardCaptureEnabled = true;
                await WaitUntilAsync(
                    () => grab.IsEngaged,
                    "Keyboard capture did not engage.");

                grab.ReleaseSucceeds = false;
                await workspace.DisposeAsync();
                window.Close();
                await WaitUntilAsync(
                    () => workspace.CloseError == Strings.Format(
                        "RdpKeyboardCaptureReleaseFailed",
                        grab.ReleaseError),
                    "A keyboard hook dispose failure was not reported.");
                Assert.IsTrue(grab.IsInstalled);
            }
            finally
            {
                grab.ReleaseSucceeds = true;
                grab.Dispose();
                window.Close();
                await workspace.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task ConfiguredShortcut_ReleasesRemoteModifiersBeforeOpeningLauncher()
    {
        var host = await CreateRdpHostAsync(
            "Capture configured search",
            "198.51.100.87");
        var connection = new FakeRdpSessionConnection();
        var factory = new UiRdpConnectionFactory();
        factory.EnqueueConnection(connection);

        await RunUiAsync(async () =>
        {
            Palette.Apply(dark: false);
            var workspace = new WorkspaceViewModel(
                _service,
                new UiSshConnectionFactory(),
                rdpFactory: factory);
            var grab = new FakeKeyboardGrab();
            using var hotkey = new LauncherHotkeyService(
                registrar: null,
                isWindows: false);
            hotkey.ApplySaved("Ctrl+K");
            var window = new WorkspaceWindow(workspace, grab, hotkey)
            {
                Width = 1000,
                Height = 700,
            };
            try
            {
                window.Show();
                var session = await ConnectAsync(workspace, host);
                await PresentFrameAsync(connection, session);
                FindViewport(window).Focus();
                Dispatcher.UIThread.RunJobs();
                session.IsKeyboardCaptureEnabled = true;
                await WaitUntilAsync(
                    () => grab.IsEngaged,
                    "Keyboard capture did not engage.");
                connection.InputEvents.Clear();

                Assert.IsTrue(grab.Intercept(
                    0xA2,
                    0x1D,
                    extended: false,
                    isUp: false));
                Assert.IsTrue(grab.Intercept(
                    0x4B,
                    0x25,
                    extended: false,
                    isUp: false));
                await WaitUntilAsync(
                    () => window.LauncherWindow is not null,
                    "The configured search shortcut did not open.");

                Assert.IsFalse(grab.IsEngaged);
                Assert.IsFalse(connection.InputEvents.Any(input =>
                    input.Code == 0x25));
                Assert.IsTrue(connection.InputEvents.Any(input =>
                    input.Code == 0x1D &&
                    ((RdpKeyboardFlags)input.Flags)
                        .HasFlag(RdpKeyboardFlags.Release)));
            }
            finally
            {
                window.Close();
                await workspace.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task CaptureReleaseFailure_IsReportedAndKeepsHandle()
    {
        var host = await CreateRdpHostAsync("Capture release", "198.51.100.84");
        var connection = new FakeRdpSessionConnection();
        var factory = new UiRdpConnectionFactory();
        factory.EnqueueConnection(connection);

        await RunUiAsync(async () =>
        {
            Palette.Apply(dark: false);
            var workspace = new WorkspaceViewModel(
                _service,
                new UiSshConnectionFactory(),
                rdpFactory: factory);
            var grab = new FakeKeyboardGrab();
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
                FindViewport(window).Focus();
                Dispatcher.UIThread.RunJobs();
                session.IsKeyboardCaptureEnabled = true;
                await WaitUntilAsync(
                    () => grab.IsEngaged,
                    "Keyboard capture did not engage.");
                grab.ReleaseSucceeds = false;

                FindNamed<Arc.Button>(
                    window,
                    "RdpFullscreenButton").Focus();
                Dispatcher.UIThread.RunJobs();
                await WaitUntilAsync(
                    () => session.Notice == Strings.Format(
                        "RdpKeyboardCaptureReleaseFailed",
                        grab.ReleaseError),
                    "A failed unhook was not reported.");
                Assert.IsFalse(grab.IsEngaged);
                Assert.IsTrue(grab.IsInstalled);

                grab.ReleaseSucceeds = true;
                FindViewport(window).Focus();
                Dispatcher.UIThread.RunJobs();
                await WaitUntilAsync(
                    () => grab.IsEngaged,
                    "Keyboard capture did not reengage before the retry.");
                FindNamed<Arc.Button>(
                    window,
                    "RdpFullscreenButton").Focus();
                Dispatcher.UIThread.RunJobs();
                await WaitUntilAsync(
                    () => !grab.IsInstalled,
                    "Keyboard capture did not retry the unhook.");
                Assert.IsTrue(grab.ReleaseCount >= 2);
            }
            finally
            {
                grab.ReleaseSucceeds = true;
                window.Close();
                await workspace.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task CtrlAltDelMenu_SendsTheSixEventSequence()
    {
        var host = await CreateRdpHostAsync("Capture CAD", "198.51.100.85");
        var connection = new FakeRdpSessionConnection();
        var factory = new UiRdpConnectionFactory();
        factory.EnqueueConnection(connection);

        await RunUiAsync(async () =>
        {
            Palette.Apply(dark: false);
            var workspace = new WorkspaceViewModel(
                _service,
                new UiSshConnectionFactory(),
                rdpFactory: factory);
            var grab = new FakeKeyboardGrab();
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
                    "The combination menu did not open.");
                var paste = menu.Items
                    .OfType<Arc.MenuEntry>()
                    .Single(entry => entry.Name == "RdpPasteMenuItem");
                Assert.IsTrue(session.CanSendInput);
                Assert.AreEqual(session.CanSendInput, paste.IsEnabled);
                connection.InputEvents.Clear();

                var item = menu.Items
                    .OfType<Arc.MenuEntry>()
                    .Single(entry =>
                        entry.Name == "RdpCtrlAltDelMenuItem");
                item.PerformClick();
                await WaitUntilAsync(
                    () => connection.InputEvents.Count == 6,
                    "The secure attention sequence was not sent.");

                AssertKeyboard(
                    connection.InputEvents[0],
                    0x1D,
                    RdpKeyboardFlags.None);
                AssertKeyboard(
                    connection.InputEvents[1],
                    0x38,
                    RdpKeyboardFlags.None);
                AssertKeyboard(
                    connection.InputEvents[2],
                    0x53,
                    RdpKeyboardFlags.Extended);
                AssertKeyboard(
                    connection.InputEvents[3],
                    0x53,
                    RdpKeyboardFlags.Extended | RdpKeyboardFlags.Release);
                AssertKeyboard(
                    connection.InputEvents[4],
                    0x38,
                    RdpKeyboardFlags.Release);
                AssertKeyboard(
                    connection.InputEvents[5],
                    0x1D,
                    RdpKeyboardFlags.Release);
            }
            finally
            {
                window.Close();
                await workspace.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task AvaloniaCtrlAltEnd_SendsOnlyAnExtendedDeleteDownAndUp()
    {
        var host = await CreateRdpHostAsync("Capture CAE", "198.51.100.86");
        var connection = new FakeRdpSessionConnection();
        var factory = new UiRdpConnectionFactory();
        factory.EnqueueConnection(connection);

        await RunUiAsync(async () =>
        {
            Palette.Apply(dark: false);
            var workspace = new WorkspaceViewModel(
                _service,
                new UiSshConnectionFactory(),
                rdpFactory: factory);
            var grab = new FakeKeyboardGrab();
            var window = new WorkspaceWindow(workspace, grab)
            {
                Width = 1000,
                Height = 700,
            };
            try
            {
                window.Show();
                var session = await ConnectAsync(workspace, host);
                session.IsKeyboardCaptureEnabled = false;
                await PresentFrameAsync(connection, session);
                var viewport = FindViewport(window);
                viewport.Focus();
                Dispatcher.UIThread.RunJobs();
                connection.InputEvents.Clear();

                RaiseKey(viewport, Key.LeftCtrl, PhysicalKey.ControlLeft, false);
                RaiseKey(viewport, Key.LeftAlt, PhysicalKey.AltLeft, false);
                RaiseKey(viewport, Key.End, PhysicalKey.End, false);
                RaiseKey(viewport, Key.End, PhysicalKey.End, true);
                RaiseKey(viewport, Key.LeftAlt, PhysicalKey.AltLeft, true);
                RaiseKey(viewport, Key.LeftCtrl, PhysicalKey.ControlLeft, true);
                Dispatcher.UIThread.RunJobs();

                Assert.AreEqual(6, connection.InputEvents.Count);
                Assert.AreEqual(
                    0,
                    connection.InputEvents.Count(input =>
                        input.Code == 0x4F));
                AssertKeyboard(
                    connection.InputEvents[2],
                    0x53,
                    RdpKeyboardFlags.Extended);
                AssertKeyboard(
                    connection.InputEvents[3],
                    0x53,
                    RdpKeyboardFlags.Extended | RdpKeyboardFlags.Release);
            }
            finally
            {
                window.Close();
                await workspace.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task CapturedCtrlAltEnd_SendsOnlyAnExtendedDeleteDownAndUp()
    {
        var host = await CreateRdpHostAsync(
            "Capture hook CAE",
            "198.51.100.88");
        var connection = new FakeRdpSessionConnection();
        var factory = new UiRdpConnectionFactory();
        factory.EnqueueConnection(connection);

        await RunUiAsync(async () =>
        {
            Palette.Apply(dark: false);
            var workspace = new WorkspaceViewModel(
                _service,
                new UiSshConnectionFactory(),
                rdpFactory: factory);
            var grab = new FakeKeyboardGrab();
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
                FindViewport(window).Focus();
                Dispatcher.UIThread.RunJobs();
                session.IsKeyboardCaptureEnabled = true;
                await WaitUntilAsync(
                    () => grab.IsEngaged,
                    "Keyboard capture did not engage.");
                connection.InputEvents.Clear();

                Assert.IsTrue(grab.Intercept(
                    0xA2,
                    0x1D,
                    extended: false,
                    isUp: false));
                Assert.IsTrue(grab.Intercept(
                    0x12,
                    0x38,
                    extended: false,
                    isUp: false));
                Assert.IsTrue(grab.Intercept(
                    0x23,
                    0x4F,
                    extended: true,
                    isUp: false));
                Assert.IsTrue(grab.Intercept(
                    0x23,
                    0x4F,
                    extended: true,
                    isUp: true));
                Assert.IsTrue(grab.Intercept(
                    0x12,
                    0x38,
                    extended: false,
                    isUp: true));
                Assert.IsTrue(grab.Intercept(
                    0xA2,
                    0x1D,
                    extended: false,
                    isUp: true));
                Dispatcher.UIThread.RunJobs();

                Assert.AreEqual(6, connection.InputEvents.Count);
                Assert.AreEqual(
                    0,
                    connection.InputEvents.Count(input =>
                        input.Code == 0x4F));
                AssertKeyboard(
                    connection.InputEvents[2],
                    0x53,
                    RdpKeyboardFlags.Extended);
                AssertKeyboard(
                    connection.InputEvents[3],
                    0x53,
                    RdpKeyboardFlags.Extended | RdpKeyboardFlags.Release);
            }
            finally
            {
                window.Close();
                await workspace.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task EngageFailure_RetriesOnNextViewportFocus()
    {
        var host = await CreateRdpHostAsync(
            "Capture retry",
            "198.51.100.89");
        var connection = new FakeRdpSessionConnection();
        var factory = new UiRdpConnectionFactory();
        factory.EnqueueConnection(connection);

        await RunUiAsync(async () =>
        {
            Palette.Apply(dark: false);
            var workspace = new WorkspaceViewModel(
                _service,
                new UiSshConnectionFactory(),
                rdpFactory: factory);
            var grab = new FakeKeyboardGrab
            {
                EngageSucceeds = false,
            };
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
                var viewport = FindViewport(window);
                viewport.Focus();
                Dispatcher.UIThread.RunJobs();
                session.IsKeyboardCaptureEnabled = true;
                await WaitUntilAsync(
                    () => session.Notice == Strings.Format(
                        "RdpKeyboardCaptureFailed",
                        grab.EngageError),
                    "The engage failure was not reported.");
                Assert.IsFalse(grab.IsEngaged);
                var failedEngageCount = grab.EngageCount;
                Assert.IsTrue(failedEngageCount >= 1);

                grab.EngageSucceeds = true;
                FindNamed<Arc.Button>(
                    window,
                    "RdpFullscreenButton").Focus();
                Dispatcher.UIThread.RunJobs();
                viewport.Focus();
                Dispatcher.UIThread.RunJobs();

                await WaitUntilAsync(
                    () => grab.IsEngaged,
                    "Keyboard capture did not retry after focus returned.");
                Assert.IsTrue(grab.EngageCount > failedEngageCount);
            }
            finally
            {
                window.Close();
                await workspace.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task FullscreenLifecycle_SuspendsAndReengagesCapture()
    {
        var host = await CreateRdpHostAsync(
            "Capture fullscreen",
            "198.51.100.90");
        var connection = new FakeRdpSessionConnection();
        var factory = new UiRdpConnectionFactory();
        factory.EnqueueConnection(connection);

        await RunUiAsync(async () =>
        {
            Palette.Apply(dark: false);
            var workspace = new WorkspaceViewModel(
                _service,
                new UiSshConnectionFactory(),
                rdpFactory: factory);
            var grab = new FakeKeyboardGrab();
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
                FindViewport(window).Focus();
                Dispatcher.UIThread.RunJobs();
                session.IsKeyboardCaptureEnabled = true;
                await WaitUntilAsync(
                    () => grab.IsEngaged,
                    "Keyboard capture did not engage.");

                var fullscreen = FindNamed<Arc.Button>(
                    window,
                    "RdpFullscreenButton");
                await WaitUntilHittableAsync(window, fullscreen);
                ClickButton(window, fullscreen);
                await WaitUntilAsync(
                    () => window.WindowState == WindowState.FullScreen &&
                          grab.IsEngaged,
                    "Fullscreen did not reengage keyboard capture.");
                Assert.IsTrue(grab.EngageCount >= 2);

                window.WindowState = WindowState.Minimized;
                await WaitUntilAsync(
                    () => window.WindowState == WindowState.Minimized &&
                          !grab.IsEngaged,
                    "Minimizing fullscreen did not suspend keyboard capture.");

                window.WindowState = WindowState.Normal;
                window.Activate();
                await WaitUntilAsync(
                    () => window.WindowState == WindowState.FullScreen &&
                          grab.IsEngaged,
                    "Restoring fullscreen did not reengage keyboard capture.");
            }
            finally
            {
                window.WindowState = WindowState.Normal;
                window.Close();
                await workspace.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task AssistantFocus_SuspendsCapture()
    {
        var host = await CreateRdpHostAsync("Capture assistant", "198.51.100.87");
        var connection = new FakeRdpSessionConnection();
        var factory = new UiRdpConnectionFactory();
        factory.EnqueueConnection(connection);

        await RunUiAsync(async () =>
        {
            Palette.Apply(dark: false);
            var workspace = new WorkspaceViewModel(
                _service,
                new UiSshConnectionFactory(),
                rdpFactory: factory);
            var grab = new FakeKeyboardGrab();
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
                FindViewport(window).Focus();
                Dispatcher.UIThread.RunJobs();
                session.IsKeyboardCaptureEnabled = true;
                await WaitUntilAsync(
                    () => grab.IsEngaged,
                    "Keyboard capture did not engage.");

                workspace.ToggleAssistantCommand.Execute(null);
                await WaitUntilAsync(
                    () => workspace.IsAssistantOpen && !grab.IsEngaged,
                    "Assistant focus did not suspend keyboard capture.");
            }
            finally
            {
                window.Close();
                await workspace.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task CtrlV_PublishesTextBeforeSendingRemoteShortcut()
    {
        var host = await CreateRdpHostAsync(
            "Clipboard text",
            "198.51.100.91");
        var connection = new FakeRdpSessionConnection();
        var factory = new UiRdpConnectionFactory();
        factory.EnqueueConnection(connection);

        await RunUiAsync(async () =>
        {
            Palette.Apply(dark: false);
            var workspace = new WorkspaceViewModel(
                _service,
                new UiSshConnectionFactory(),
                rdpFactory: factory);
            var grab = new FakeKeyboardGrab();
            var window = new WorkspaceWindow(workspace, grab)
            {
                Width = 1000,
                Height = 700,
            };
            try
            {
                window.Show();
                var session = await ConnectAsync(workspace, host);
                session.IsKeyboardCaptureEnabled = false;
                await PresentFrameAsync(connection, session);
                window.Activate();
                Dispatcher.UIThread.RunJobs();
                var viewport = FindViewport(window);
                viewport.Focus();
                Dispatcher.UIThread.RunJobs();
                Assert.IsTrue(viewport.IsFocused);

                const string clipboardText = "clipboard text";
                await SetClipboardTextAsync(window, clipboardText);
                var acknowledgment =
                    new TaskCompletionSource<RdpClipboardPublicationResult>(
                        TaskCreationOptions.RunContinuationsAsynchronously);
                connection.PublishClipboardTextHandler =
                    (_, _) => acknowledgment.Task;
                connection.InputEvents.Clear();

                RaiseKey(
                    viewport,
                    Key.V,
                    PhysicalKey.V,
                    release: false,
                    KeyModifiers.Control);
                await WaitUntilAsync(
                    () => connection.PublishedClipboardTexts.Count == 1,
                    "The clipboard text was not published.");
                RaiseKey(
                    viewport,
                    Key.V,
                    PhysicalKey.V,
                    release: true,
                    KeyModifiers.Control);
                Dispatcher.UIThread.RunJobs();

                Assert.AreEqual(
                    0,
                    CountKeyboardInputs(connection, 0x2F),
                    "V was sent before clipboard publication completed.");
                acknowledgment.SetResult(new RdpClipboardPublicationResult(
                    1,
                    RdpClipboardStatus.Ok));
                await WaitUntilAsync(
                    () => CountKeyboardInputs(connection, 0x2F) == 2,
                    "The remote paste shortcut was not sent.");

                Assert.AreEqual(
                    clipboardText,
                    connection.PublishedClipboardTexts.Single());
                Assert.AreEqual(4, connection.InputEvents.Count);
                AssertKeyboard(
                    connection.InputEvents[0],
                    0x1D,
                    RdpKeyboardFlags.None);
                AssertKeyboard(
                    connection.InputEvents[1],
                    0x2F,
                    RdpKeyboardFlags.None);
                AssertKeyboard(
                    connection.InputEvents[2],
                    0x2F,
                    RdpKeyboardFlags.Release);
                AssertKeyboard(
                    connection.InputEvents[3],
                    0x1D,
                    RdpKeyboardFlags.Release);
            }
            finally
            {
                window.Close();
                await workspace.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task CtrlV_ConsumesKeyRepeatUntilPasteKeyRelease()
    {
        var host = await CreateRdpHostAsync(
            "Clipboard key repeat",
            "198.51.100.97");
        var connection = new FakeRdpSessionConnection();
        var factory = new UiRdpConnectionFactory();
        factory.EnqueueConnection(connection);

        await RunUiAsync(async () =>
        {
            Palette.Apply(dark: false);
            var workspace = new WorkspaceViewModel(
                _service,
                new UiSshConnectionFactory(),
                rdpFactory: factory);
            var grab = new FakeKeyboardGrab();
            var window = new WorkspaceWindow(workspace, grab)
            {
                Width = 1000,
                Height = 700,
            };
            try
            {
                window.Show();
                var session = await ConnectAsync(workspace, host);
                session.IsKeyboardCaptureEnabled = false;
                await PresentFrameAsync(connection, session);
                window.Activate();
                Dispatcher.UIThread.RunJobs();
                var viewport = FindViewport(window);
                viewport.Focus();
                Dispatcher.UIThread.RunJobs();
                Assert.IsTrue(viewport.IsFocused);

                await SetClipboardTextAsync(window, "repeat clipboard text");
                var acknowledgment =
                    new TaskCompletionSource<RdpClipboardPublicationResult>(
                        TaskCreationOptions.RunContinuationsAsynchronously);
                connection.PublishClipboardTextHandler =
                    (_, _) => acknowledgment.Task;
                connection.InputEvents.Clear();

                RaiseKey(
                    viewport,
                    Key.V,
                    PhysicalKey.V,
                    release: false,
                    KeyModifiers.Control);
                await WaitUntilAsync(
                    () => connection.PublishedClipboardTexts.Count == 1,
                    "The clipboard text was not published.");
                RaiseKey(
                    viewport,
                    Key.V,
                    PhysicalKey.V,
                    release: false,
                    KeyModifiers.Control | KeyModifiers.Shift);
                Dispatcher.UIThread.RunJobs();

                Assert.AreEqual(
                    0,
                    CountKeyboardInputs(connection, 0x2F),
                    "A repeated V-down leaked to the remote session.");
                Assert.AreNotEqual(
                    Strings.Get("RdpPasteBusy"),
                    session.Notice,
                    "A repeated V-down started another paste.");

                RaiseKey(
                    viewport,
                    Key.V,
                    PhysicalKey.V,
                    release: true,
                    KeyModifiers.Control | KeyModifiers.Shift);
                acknowledgment.SetResult(new RdpClipboardPublicationResult(
                    1,
                    RdpClipboardStatus.Ok));
                await WaitUntilAsync(
                    () => CountKeyboardInputs(connection, 0x2F) == 2,
                    "The remote paste shortcut was not sent.");
                Assert.AreEqual(
                    1,
                    connection.PublishedClipboardTexts.Count);
            }
            finally
            {
                window.Close();
                await workspace.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task CtrlV_PublishesFilesBeforeClipboardText()
    {
        var host = await CreateRdpHostAsync(
            "Clipboard files",
            "198.51.100.92");
        var filePath = Path.Combine(_testDirectory, "clipboard-file.txt");
        var folderPath = Path.Combine(_testDirectory, "clipboard-folder");
        await File.WriteAllTextAsync(filePath, "clipboard file");
        Directory.CreateDirectory(folderPath);
        var connection = new FakeRdpSessionConnection();
        var factory = new UiRdpConnectionFactory();
        factory.EnqueueConnection(connection);

        await RunUiAsync(async () =>
        {
            Palette.Apply(dark: false);
            var workspace = new WorkspaceViewModel(
                _service,
                new UiSshConnectionFactory(),
                rdpFactory: factory);
            var grab = new FakeKeyboardGrab();
            var window = new WorkspaceWindow(workspace, grab)
            {
                Width = 1000,
                Height = 700,
            };
            try
            {
                window.Show();
                var session = await ConnectAsync(workspace, host);
                session.IsKeyboardCaptureEnabled = false;
                await PresentFrameAsync(connection, session);
                window.Activate();
                Dispatcher.UIThread.RunJobs();
                var viewport = FindViewport(window);
                viewport.Focus();
                Dispatcher.UIThread.RunJobs();
                Assert.IsTrue(viewport.IsFocused);
                await SetClipboardFilesAndTextAsync(
                    window,
                    [filePath, folderPath],
                    "text fallback");
                connection.InputEvents.Clear();

                RaiseKey(
                    viewport,
                    Key.V,
                    PhysicalKey.V,
                    release: false,
                    KeyModifiers.Control);
                RaiseKey(
                    viewport,
                    Key.V,
                    PhysicalKey.V,
                    release: true,
                    KeyModifiers.Control);
                await WaitUntilAsync(
                    () => connection.PublishedClipboardFileBatches.Count == 1,
                    "The clipboard files were not published.");

                Assert.AreEqual(
                    0,
                    connection.PublishedClipboardTexts.Count,
                    "Text was published even though files were present.");
                var paths = connection.PublishedClipboardFileBatches.Single();
                Assert.AreEqual(2, paths.Count);
                Assert.IsTrue(paths.Any(path =>
                    string.Equals(
                        path,
                        Path.GetFullPath(filePath),
                        StringComparison.OrdinalIgnoreCase)));
                Assert.IsTrue(paths.Any(path =>
                    string.Equals(
                        path,
                        Path.GetFullPath(folderPath),
                        StringComparison.OrdinalIgnoreCase)));
                await WaitUntilAsync(
                    () => CountKeyboardInputs(connection, 0x2F) == 2,
                    "The remote paste shortcut was not sent.");
            }
            finally
            {
                window.Close();
                await workspace.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task InvalidLocalFiles_ShowInvalidFilesNotice()
    {
        var host = await CreateRdpHostAsync(
            "Clipboard invalid files",
            "198.51.100.98");
        var missingPath = Path.Combine(
            _testDirectory,
            "missing-clipboard-file.txt");
        var connection = new FakeRdpSessionConnection();
        var factory = new UiRdpConnectionFactory();
        factory.EnqueueConnection(connection);

        await RunUiAsync(async () =>
        {
            Palette.Apply(dark: false);
            var workspace = new WorkspaceViewModel(
                _service,
                new UiSshConnectionFactory(),
                rdpFactory: factory);
            var grab = new FakeKeyboardGrab();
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
                connection.PublishClipboardFilesHandler = (_, _) =>
                    Task.FromException<RdpClipboardPublicationResult>(
                        new IOException(
                            "The clipboard file no longer exists."));

                await session.StartClipboardPasteAsync(
                    _ => Task.FromResult<RdpClipboardPasteContent?>(
                        new RdpClipboardPasteContent(
                            [missingPath],
                            "text fallback",
                            HasFiles: true)),
                    () => true,
                    () => false);

                Assert.AreEqual(
                    Strings.Get("RdpPasteInvalidFiles"),
                    session.Notice);
                Assert.AreEqual(
                    0,
                    connection.PublishedClipboardTexts.Count);
                Assert.AreEqual(
                    0,
                    CountKeyboardInputs(connection, 0x2F));
            }
            finally
            {
                window.Close();
                await workspace.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task ClipboardPasteTimeout_CancelsPublicationWithoutPaste()
    {
        var host = await CreateRdpHostAsync(
            "Clipboard timeout",
            "198.51.100.100");
        var connection = new FakeRdpSessionConnection();
        var factory = new UiRdpConnectionFactory();
        factory.EnqueueConnection(connection);

        await RunUiAsync(async () =>
        {
            Palette.Apply(dark: false);
            var workspace = new WorkspaceViewModel(
                _service,
                new UiSshConnectionFactory(),
                rdpFactory: factory);
            var grab = new FakeKeyboardGrab();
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
                connection.PublishClipboardTextHandler = async (_, token) =>
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                    return new RdpClipboardPublicationResult(
                        1,
                        RdpClipboardStatus.Ok);
                };

                await session.StartClipboardPasteAsync(
                    _ => Task.FromResult<RdpClipboardPasteContent?>(
                        new RdpClipboardPasteContent(
                            null,
                            "timeout clipboard text",
                            HasFiles: false)),
                    () => true,
                    () => false,
                    TimeSpan.FromMilliseconds(100));

                Assert.AreEqual(
                    Strings.Get("RdpPasteTimedOut"),
                    session.Notice);
                Assert.IsTrue(
                    connection.CancelClipboardPublicationCount >= 1);
                Assert.AreEqual(
                    0,
                    CountKeyboardInputs(connection, 0x2F));
            }
            finally
            {
                window.Close();
                await workspace.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task ViewportFocusLoss_CancelsPendingClipboardPublication()
    {
        var host = await CreateRdpHostAsync(
            "Clipboard focus loss",
            "198.51.100.93");
        var connection = new FakeRdpSessionConnection();
        var factory = new UiRdpConnectionFactory();
        factory.EnqueueConnection(connection);

        await RunUiAsync(async () =>
        {
            Palette.Apply(dark: false);
            var workspace = new WorkspaceViewModel(
                _service,
                new UiSshConnectionFactory(),
                rdpFactory: factory);
            var grab = new FakeKeyboardGrab();
            var window = new WorkspaceWindow(workspace, grab)
            {
                Width = 1000,
                Height = 700,
            };
            try
            {
                window.Show();
                var session = await ConnectAsync(workspace, host);
                session.IsKeyboardCaptureEnabled = false;
                await PresentFrameAsync(connection, session);
                window.Activate();
                Dispatcher.UIThread.RunJobs();
                var viewport = FindViewport(window);
                viewport.Focus();
                Dispatcher.UIThread.RunJobs();
                Assert.IsTrue(viewport.IsFocused);

                await SetClipboardTextAsync(window, "pending clipboard text");
                connection.PublishClipboardTextHandler = async (_, token) =>
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                    return new RdpClipboardPublicationResult(
                        1,
                        RdpClipboardStatus.Ok);
                };
                connection.InputEvents.Clear();

                RaiseKey(
                    viewport,
                    Key.V,
                    PhysicalKey.V,
                    release: false,
                    KeyModifiers.Control);
                await WaitUntilAsync(
                    () => connection.PublishedClipboardTexts.Count == 1,
                    "The clipboard text was not published.");
                RaiseKey(
                    viewport,
                    Key.V,
                    PhysicalKey.V,
                    release: true,
                    KeyModifiers.Control);

                FindNamed<Arc.Button>(
                    window,
                    "RdpFullscreenButton").Focus();
                Dispatcher.UIThread.RunJobs();
                await WaitUntilAsync(
                    () => connection.CancelClipboardPublicationCount >= 1,
                    "Focus loss did not cancel the clipboard publication.");
                await Task.Delay(25);
                Dispatcher.UIThread.RunJobs();

                Assert.AreEqual(
                    0,
                    CountKeyboardInputs(connection, 0x2F),
                    "V was sent after the viewport lost focus.");
            }
            finally
            {
                window.Close();
                await workspace.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task ClipboardPublicationFailure_ShowsNoticeWithoutSendingPaste()
    {
        var host = await CreateRdpHostAsync(
            "Clipboard failure",
            "198.51.100.94");
        var connection = new FakeRdpSessionConnection();
        var factory = new UiRdpConnectionFactory();
        factory.EnqueueConnection(connection);

        await RunUiAsync(async () =>
        {
            Palette.Apply(dark: false);
            var workspace = new WorkspaceViewModel(
                _service,
                new UiSshConnectionFactory(),
                rdpFactory: factory);
            var grab = new FakeKeyboardGrab();
            var window = new WorkspaceWindow(workspace, grab)
            {
                Width = 1000,
                Height = 700,
            };
            try
            {
                window.Show();
                var session = await ConnectAsync(workspace, host);
                session.IsKeyboardCaptureEnabled = false;
                await PresentFrameAsync(connection, session);
                window.Activate();
                Dispatcher.UIThread.RunJobs();
                var viewport = FindViewport(window);
                viewport.Focus();
                Dispatcher.UIThread.RunJobs();
                Assert.IsTrue(viewport.IsFocused);

                await SetClipboardTextAsync(window, "rejected clipboard text");
                connection.PublishClipboardTextHandler = (_, _) =>
                    Task.FromResult(new RdpClipboardPublicationResult(
                        1,
                        RdpClipboardStatus.RemoteRejected));
                connection.InputEvents.Clear();

                RaiseKey(
                    viewport,
                    Key.V,
                    PhysicalKey.V,
                    release: false,
                    KeyModifiers.Control);
                RaiseKey(
                    viewport,
                    Key.V,
                    PhysicalKey.V,
                    release: true,
                    KeyModifiers.Control);
                await WaitUntilAsync(
                    () => session.Notice == Strings.Get("RdpPasteRejected"),
                    "The clipboard publication failure was not shown.");
                await WaitUntilAsync(
                    () => connection.CancelClipboardPublicationCount == 1,
                    "The failed publication was not abandoned.");

                Assert.AreEqual(
                    0,
                    CountKeyboardInputs(connection, 0x2F),
                    "V was sent after clipboard publication failed.");
            }
            finally
            {
                window.Close();
                await workspace.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task PasteMenus_StartTheSameClipboardOperation()
    {
        var host = await CreateRdpHostAsync(
            "Clipboard menus",
            "198.51.100.95");
        var connection = new FakeRdpSessionConnection();
        var factory = new UiRdpConnectionFactory();
        factory.EnqueueConnection(connection);

        await RunUiAsync(async () =>
        {
            Palette.Apply(dark: false);
            var workspace = new WorkspaceViewModel(
                _service,
                new UiSshConnectionFactory(),
                rdpFactory: factory);
            var grab = new FakeKeyboardGrab();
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
                await SetClipboardTextAsync(window, "menu clipboard text");
                var keysButton = FindNamed<Arc.Button>(
                    window,
                    "RdpKeysButton");
                await WaitUntilHittableAsync(window, keysButton);
                ClickButton(window, keysButton);
                var keysMenu = FindNamed<Arc.DropdownMenu>(
                    window,
                    "RdpKeysMenu");
                await WaitUntilAsync(
                    () => keysMenu.IsOpen,
                    "The combination menu did not open.");
                var paste = keysMenu.Items
                    .OfType<Arc.MenuEntry>()
                    .Single(entry => entry.Name == "RdpPasteMenuItem");
                Assert.IsTrue(paste.IsEnabled);
                paste.PerformClick();
                await WaitUntilAsync(
                    () => connection.PublishedClipboardTexts.Count == 1 &&
                          CountKeyboardInputs(connection, 0x2F) == 2,
                    "The normal Paste menu did not complete clipboard paste.");
                connection.InputEvents.Clear();

                var fullscreen = FindNamed<Arc.Button>(
                    window,
                    "RdpFullscreenButton");
                await WaitUntilHittableAsync(window, fullscreen);
                ClickButton(window, fullscreen);
                await WaitUntilAsync(
                    () => window.WindowState == WindowState.FullScreen,
                    "The RDP workspace did not enter fullscreen.");
                var fullscreenMenu = FindNamed<Arc.DropdownMenu>(
                    window,
                    "RdpFullscreenMenu");
                var fullscreenMenuButton = FindNamed<Arc.Button>(
                    window,
                    "RdpFullscreenMenuButton");
                await WaitUntilHittableAsync(window, fullscreenMenuButton);
                ClickButton(window, fullscreenMenuButton);
                await WaitUntilAsync(
                    () => fullscreenMenu.IsOpen,
                    "The fullscreen menu did not open.");
                var fullscreenPaste = fullscreenMenu.Items
                    .OfType<Arc.MenuEntry>()
                    .Single(entry =>
                        entry.Name == "RdpFullscreenPasteMenuItem");
                Assert.IsTrue(fullscreenPaste.IsEnabled);
                fullscreenPaste.PerformClick();
                await WaitUntilAsync(
                    () => connection.PublishedClipboardTexts.Count == 2 &&
                          CountKeyboardInputs(connection, 0x2F) == 2,
                    "The fullscreen Paste menu did not complete clipboard paste.");

                Assert.IsTrue(connection.PublishedClipboardTexts.All(text =>
                    text == "menu clipboard text"));
            }
            finally
            {
                window.WindowState = WindowState.Normal;
                window.Close();
                await workspace.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task PasteMenu_StaleInputGenerationDoesNotReadClipboard()
    {
        var host = await CreateRdpHostAsync(
            "Clipboard stale menu",
            "198.51.100.99");
        var connection = new FakeRdpSessionConnection();
        var factory = new UiRdpConnectionFactory();
        factory.EnqueueConnection(connection);

        await RunUiAsync(async () =>
        {
            Palette.Apply(dark: false);
            var workspace = new WorkspaceViewModel(
                _service,
                new UiSshConnectionFactory(),
                rdpFactory: factory);
            var grab = new FakeKeyboardGrab();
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
                await SetClipboardTextAsync(window, "stale menu clipboard");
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
                    "The combination menu did not open.");
                var paste = menu.Items
                    .OfType<Arc.MenuEntry>()
                    .Single(entry => entry.Name == "RdpPasteMenuItem");
                paste.PerformClick();

                var generationField = typeof(RdpSessionTabViewModel)
                    .GetField(
                        "_inputGeneration",
                        BindingFlags.Instance | BindingFlags.NonPublic)
                    ?? throw new AssertFailedException(
                        "The input generation field was not found.");
                var generation = (long)generationField.GetValue(session)!;
                generationField.SetValue(session, generation + 1);
                await Task.Delay(100);
                Dispatcher.UIThread.RunJobs();

                Assert.AreEqual(
                    0,
                    connection.PublishedClipboardTexts.Count,
                    "A delayed menu paste read the clipboard after generation changed.");
                Assert.AreEqual(
                    0,
                    CountKeyboardInputs(connection, 0x2F));
            }
            finally
            {
                window.Close();
                await workspace.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task CapturedCtrlV_DoesNotSendVBeforePublication()
    {
        var host = await CreateRdpHostAsync(
            "Clipboard captured paste",
            "198.51.100.96");
        var connection = new FakeRdpSessionConnection();
        var factory = new UiRdpConnectionFactory();
        factory.EnqueueConnection(connection);

        await RunUiAsync(async () =>
        {
            Palette.Apply(dark: false);
            var workspace = new WorkspaceViewModel(
                _service,
                new UiSshConnectionFactory(),
                rdpFactory: factory);
            var grab = new FakeKeyboardGrab();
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
                session.IsKeyboardCaptureEnabled = true;
                await WaitUntilAsync(
                    () => grab.IsEngaged,
                    "Keyboard capture did not engage.");

                await SetClipboardTextAsync(
                    window,
                    "captured clipboard text");
                var acknowledgment =
                    new TaskCompletionSource<RdpClipboardPublicationResult>(
                        TaskCreationOptions.RunContinuationsAsynchronously);
                connection.PublishClipboardTextHandler =
                    (_, _) => acknowledgment.Task;
                connection.InputEvents.Clear();

                Assert.IsTrue(grab.Intercept(
                    0xA2,
                    0x1D,
                    extended: false,
                    isUp: false));
                Assert.IsTrue(grab.Intercept(
                    0x56,
                    0x2F,
                    extended: false,
                    isUp: false));
                await WaitUntilAsync(
                    () => connection.PublishedClipboardTexts.Count == 1,
                    "The captured clipboard text was not published.");
                Assert.IsTrue(grab.Intercept(
                    0x56,
                    0x2F,
                    extended: false,
                    isUp: true));
                Dispatcher.UIThread.RunJobs();

                Assert.AreEqual(
                    0,
                    CountKeyboardInputs(connection, 0x2F),
                    "The captured V key leaked before publication completed.");
                acknowledgment.SetResult(new RdpClipboardPublicationResult(
                    1,
                    RdpClipboardStatus.Ok));
                await WaitUntilAsync(
                    () => CountKeyboardInputs(connection, 0x2F) == 2,
                    "The captured paste shortcut was not sent.");
                Assert.IsTrue(grab.Intercept(
                    0xA2,
                    0x1D,
                    extended: false,
                    isUp: true));
                Dispatcher.UIThread.RunJobs();

                Assert.AreEqual(4, connection.InputEvents.Count);
                AssertKeyboard(
                    connection.InputEvents[0],
                    0x1D,
                    RdpKeyboardFlags.None);
                AssertKeyboard(
                    connection.InputEvents[1],
                    0x2F,
                    RdpKeyboardFlags.None);
                AssertKeyboard(
                    connection.InputEvents[2],
                    0x2F,
                    RdpKeyboardFlags.Release);
                AssertKeyboard(
                    connection.InputEvents[3],
                    0x1D,
                    RdpKeyboardFlags.Release);
            }
            finally
            {
                window.Close();
                await workspace.DisposeAsync();
            }
        });
    }

    private async Task<RdpSessionTabViewModel> ConnectAsync(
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

    private static void RaiseKey(
        Control target,
        Key key,
        PhysicalKey physicalKey,
        bool release,
        KeyModifiers modifiers = KeyModifiers.None)
    {
        target.RaiseEvent(new KeyEventArgs
        {
            RoutedEvent = release
                ? InputElement.KeyUpEvent
                : InputElement.KeyDownEvent,
            Key = key,
            PhysicalKey = physicalKey,
            KeyModifiers = modifiers,
        });
    }

    private static async Task SetClipboardTextAsync(
        Window window,
        string text)
    {
        await GetClipboard(window).SetTextAsync(text);
    }

    private static async Task SetClipboardFilesAndTextAsync(
        Window window,
        IReadOnlyList<string> paths,
        string text)
    {
        var transfer = new DataTransfer();
        foreach (var path in paths)
        {
            IStorageItem? item = Directory.Exists(path)
                ? await window.StorageProvider.TryGetFolderFromPathAsync(path)
                : await window.StorageProvider.TryGetFileFromPathAsync(path);
            if (item is null)
            {
                throw new AssertFailedException(
                    $"The storage provider did not return {path}.");
            }

            transfer.Add(DataTransferItem.CreateFile(item));
        }

        transfer.Add(DataTransferItem.CreateText(text));
        await GetClipboard(window).SetDataAsync(transfer);
    }

    private static IClipboard GetClipboard(Window window)
    {
        return TopLevel.GetTopLevel(window)?.Clipboard
            ?? throw new AssertFailedException(
                "The headless window did not expose a clipboard.");
    }

    private static int CountKeyboardInputs(
        FakeRdpSessionConnection connection,
        ushort code)
    {
        return connection.InputEvents.Count(input =>
            input.Type == RdpInputType.Keyboard &&
            input.Code == code);
    }

    private static void AssertKeyboard(
        RdpInputEvent input,
        ushort code,
        RdpKeyboardFlags flags)
    {
        Assert.AreEqual(RdpInputType.Keyboard, input.Type);
        Assert.AreEqual(code, input.Code);
        Assert.AreEqual(flags, (RdpKeyboardFlags)input.Flags);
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
}
