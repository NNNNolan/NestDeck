using System.Diagnostics;
using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.Core.Connections;
using NestDeck.Core.Hosts;
using NestDeck.Models.Sessions;
using NestDeck.Resources;
using NestDeck.Services.Sessions;
using NestDeck.Ssh;
using NestDeck.Styles;
using NestDeck.ViewModels.Sessions;
using NestDeck.Views.Sessions;
using TKCode.Terminal.Avalonia;
using Arc = TKCode.Arc;
using TerminalSize = TKCode.Terminal.Core.TerminalSize;
using ViewportPoint = TKCode.Terminal.Core.ViewportPoint;

namespace NestDeck.UI.Tests;

[TestClass]
public sealed class DockerShellTerminalUiTests
{
    private static readonly TimeSpan WaitTimeout =
        TimeSpan.FromSeconds(5);

    [TestMethod]
    public async Task ContainerTerminal_DragSelectsCopiesAndPastesUntilExit()
    {
        await RunUiAsync(async () =>
        {
            UseCulture("en");
            await using var harness = await ContainerTerminalHarness.OpenAsync(
                "first\r\nsecond");
            var terminal = harness.Terminal;
            var pane = harness.Pane;
            await WaitUntilAsync(
                () => terminal.IsFocused &&
                      pane.Snapshot is { Rows.Length: > 1 } frame &&
                      frame.Rows[1].TextAt(0) == "s",
                "The container terminal did not render its output.");

            var start = terminal.TranslatePoint(
                terminal.CellBounds(5, 1, 1).Center,
                harness.Shell)!.Value;
            var outside = terminal.TranslatePoint(
                new Point(-8, -8),
                harness.Shell)!.Value;
            harness.Shell.MouseDown(start, MouseButton.Left);
            harness.Shell.MouseMove(outside, RawInputModifiers.LeftMouseButton);
            harness.Shell.MouseUp(outside, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();

            Assert.AreEqual("first\nsecond", pane.GetSelectedText());
            var clipboard = TopLevel.GetTopLevel(harness.Shell)!.Clipboard!;
            var writesBeforeCopy = harness.Connection.ContainerChannel.Writes.Count;
            await clipboard.SetTextAsync("before");
            harness.Shell.KeyPress(
                Key.C,
                RawInputModifiers.Control,
                PhysicalKey.C,
                string.Empty);
            harness.Shell.KeyRelease(
                Key.C,
                RawInputModifiers.Control,
                PhysicalKey.C,
                string.Empty);
            await WaitForClipboardTextAsync(
                clipboard,
                "first\nsecond",
                "Ctrl+C did not copy the container selection.");
            Assert.AreEqual(
                writesBeforeCopy,
                harness.Connection.ContainerChannel.Writes.Count,
                "Copying sent input to the container.");

            await clipboard.SetTextAsync("before");
            var copyPoint = terminal.TranslatePoint(
                terminal.CellBounds(2, 1, 1).Center,
                harness.Shell)!.Value;
            harness.Shell.MouseDown(copyPoint, MouseButton.Right);
            harness.Shell.MouseUp(copyPoint, MouseButton.Right);
            await WaitForClipboardTextAsync(
                clipboard,
                "first\nsecond",
                "Right click did not copy the container selection.");

            pane.ClearSelection();
            await clipboard.SetTextAsync("echo copied");
            var writesBeforePaste = harness.Connection.ContainerChannel.Writes.Count;
            harness.Shell.KeyPress(
                Key.V,
                RawInputModifiers.Control,
                PhysicalKey.V,
                string.Empty);
            harness.Shell.KeyRelease(
                Key.V,
                RawInputModifiers.Control,
                PhysicalKey.V,
                string.Empty);
            await WaitUntilAsync(
                () => harness.Connection.ContainerChannel.Writes.Count > writesBeforePaste,
                "Pasting did not write to the container channel.");
            Assert.AreEqual(
                "echo copied",
                WrittenSince(
                    harness.Connection.ContainerChannel,
                    writesBeforePaste));
            Assert.AreEqual(0, harness.Connection.HostChannel.Writes.Count);

            harness.Connection.ContainerChannel.CompleteOutput();
            await WaitUntilAsync(
                () => !pane.IsConnected,
                "The container terminal did not observe its shell exit.");
            Assert.IsTrue(
                FindNamed<TextBlock>(harness.Shell, "ShellStatus").IsVisible);
            Assert.AreEqual(
                Strings.Get("DockerTerminalEnded"),
                FindNamed<TextBlock>(harness.Shell, "ShellStatus").Text);

            pane.SelectText(new ViewportPoint(0, 0), new ViewportPoint(4, 0));
            terminal.Focus();
            await clipboard.SetTextAsync("before");
            var writesAfterExit = harness.Connection.ContainerChannel.Writes.Count;
            harness.Shell.KeyPress(
                Key.C,
                RawInputModifiers.Control,
                PhysicalKey.C,
                string.Empty);
            harness.Shell.KeyRelease(
                Key.C,
                RawInputModifiers.Control,
                PhysicalKey.C,
                string.Empty);
            await WaitForClipboardTextAsync(
                clipboard,
                "first",
                "A finished container shell could not copy selected output.");

            await clipboard.SetTextAsync("should not paste");
            harness.Shell.KeyPress(
                Key.V,
                RawInputModifiers.Control,
                PhysicalKey.V,
                string.Empty);
            harness.Shell.KeyRelease(
                Key.V,
                RawInputModifiers.Control,
                PhysicalKey.V,
                string.Empty);
            Dispatcher.UIThread.RunJobs();
            Assert.AreEqual(
                writesAfterExit,
                harness.Connection.ContainerChannel.Writes.Count,
                "Paste was still sent after the container shell exited.");
        });
    }

    [TestMethod]
    public async Task ContainerTerminal_MouseTrackingRequiresShiftForSelection()
    {
        await RunUiAsync(async () =>
        {
            UseCulture("en");
            await using var harness = await ContainerTerminalHarness.OpenAsync(
                "\u001b[?1000h\u001b[?1006hready");
            var terminal = harness.Terminal;
            var pane = harness.Pane;
            await WaitUntilAsync(
                () => pane.IsMouseTracking &&
                      pane.Snapshot is { Rows.Length: > 0 } frame &&
                      frame.Rows[0].TextAt(0) == "r",
                "The container terminal did not enter mouse tracking.");

            var start = terminal.TranslatePoint(
                terminal.CellBounds(0, 0, 1).Center,
                harness.Shell)!.Value;
            var end = terminal.TranslatePoint(
                terminal.CellBounds(4, 0, 1).Center,
                harness.Shell)!.Value;
            var writesBefore = harness.Connection.ContainerChannel.Writes.Count;
            harness.Shell.MouseDown(start, MouseButton.Left);
            harness.Shell.MouseMove(end, RawInputModifiers.LeftMouseButton);
            harness.Shell.MouseUp(end, MouseButton.Left);
            await WaitUntilAsync(
                () => harness.Connection.ContainerChannel.Writes.Count > writesBefore,
                "Mouse tracking did not receive the drag.");
            Assert.IsNull(pane.GetSelectedText());

            var writesBeforeSelection = harness.Connection.ContainerChannel.Writes.Count;
            harness.Shell.MouseDown(
                start,
                MouseButton.Left,
                RawInputModifiers.Shift);
            harness.Shell.MouseMove(
                end,
                RawInputModifiers.Shift | RawInputModifiers.LeftMouseButton);
            harness.Shell.MouseUp(
                end,
                MouseButton.Left,
                RawInputModifiers.Shift);
            Dispatcher.UIThread.RunJobs();
            Assert.AreEqual("ready", pane.GetSelectedText());
            Assert.AreEqual(
                writesBeforeSelection,
                harness.Connection.ContainerChannel.Writes.Count,
                "Shift selection leaked mouse input to the container application.");
        });
    }

    [TestMethod]
    public async Task ContainerTerminal_SelectsHistoryWithoutJumpingToBottom()
    {
        await RunUiAsync(async () =>
        {
            UseCulture("en");
            await using var harness = await ContainerTerminalHarness.OpenAsync(
                string.Join(
                    "\r\n",
                    Enumerable.Range(0, 60).Select(index =>
                        $"history {index:D2}")));
            var terminal = harness.Terminal;
            var pane = harness.Pane;
            await WaitUntilAsync(
                () => terminal.IsFocused &&
                      pane.Snapshot is { Rows.Length: > 10 },
                "The container terminal did not render its history.");

            var wheel = terminal.TranslatePoint(
                terminal.CellBounds(2, 2, 1).Center,
                harness.Shell)!.Value;
            harness.Shell.MouseWheel(
                wheel,
                new Vector(0, 1),
                RawInputModifiers.None);
            await WaitUntilAsync(
                () => pane.IsViewingHistory,
                "The container terminal did not scroll into history.");

            var row = Array.FindIndex(
                pane.Snapshot!.Rows,
                item => item.TextAt(0) == "h");
            Assert.IsTrue(
                row >= 0,
                "The scrolled viewport did not contain history text.");
            var start = terminal.TranslatePoint(
                terminal.CellBounds(0, row, 1).Center,
                harness.Shell)!.Value;
            var end = terminal.TranslatePoint(
                terminal.CellBounds(6, row, 1).Center,
                harness.Shell)!.Value;
            harness.Shell.MouseDown(start, MouseButton.Left);
            harness.Shell.MouseMove(
                end,
                RawInputModifiers.LeftMouseButton);
            harness.Shell.MouseUp(end, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();

            Assert.IsTrue(
                pane.IsViewingHistory,
                "Pressing in history jumped back to the bottom.");
            Assert.AreEqual("history", pane.GetSelectedText());
        });
    }

    [TestMethod]
    public async Task ContainerTerminal_PreservesPixelDimensionsWhenResized()
    {
        await RunUiAsync(async () =>
        {
            UseCulture("en");
            await using var harness = await ContainerTerminalHarness.OpenAsync(
                "\u001b]7;file:///work\a\u001b]133;A\a$ \u001b]133;B\a");
            var pane = harness.Pane;
            var channel = harness.Connection.ContainerChannel;
            var before = channel.Resizes.Count;

            pane.Resize(new TerminalSize(90, 30, 9, 18));
            await WaitUntilAsync(
                () => channel.Resizes.Count > before,
                "Changing columns and rows did not reach the container PTY.");
            Assert.AreEqual(
                new PtySize(90, 30, 810, 540),
                channel.Resizes[^1]);

            var beforePixelOnly = channel.Resizes.Count;
            pane.Resize(new TerminalSize(90, 30, 10, 20));
            await WaitUntilAsync(
                () => channel.Resizes.Count > beforePixelOnly,
                "Changing cell pixels without changing columns or rows did not reach the container PTY.");
            Assert.AreEqual(
                new PtySize(90, 30, 900, 600),
                channel.Resizes[^1]);
        });
    }

    [TestMethod]
    public async Task ContainerTerminal_CompletesCatalogCommandsWithoutInlineAi()
    {
        await RunUiAsync(async () =>
        {
            UseCulture("en");
            await using var harness = await ContainerTerminalHarness.OpenAsync(
                "\u001b]7;file:///work\a\u001b]133;A\a$ \u001b]133;B\a");
            var terminal = harness.Terminal;
            var pane = harness.Pane;
            await WaitUntilAsync(
                () => pane.CanCompleteInput && terminal.IsFocused,
                "The container terminal did not observe its primary command prompt.");
            Assert.AreEqual(
                2,
                pane.Snapshot!.Cursor.Column,
                "The prompt snapshot did not place the completion anchor after the prompt.");

            harness.Shell.KeyTextInput("gi");
            var panel = FindNamed<Border>(harness.Shell, "CompletionPanel");
            Assert.IsTrue(
                pane.CanCompleteInput,
                "Typing invalidated the command prompt state.");
            Assert.IsNotEmpty(
                pane.GetCompletions(),
                "The offline catalog did not produce a git completion.");
            Assert.IsTrue(
                panel.IsVisible,
                "Typing did not render the completion panel.");
            await WaitUntilAsync(
                () => panel.IsVisible &&
                      harness.Shell.GetVisualDescendants()
                          .OfType<TextBlock>()
                          .Any(text => text.Text == "git"),
                "Typing did not show the offline git completion.");
            Assert.IsFalse(
                harness.Shell.GetVisualDescendants()
                    .OfType<Control>()
                    .Any(control =>
                        control.Name is "InlineTaskButton" or
                            "InlineCompletionStatus"),
                "The container terminal exposed an inline AI control.");

            var writesBeforeAccept = harness.Connection.ContainerChannel.Writes.Count;
            harness.Shell.KeyPress(
                Key.Tab,
                RawInputModifiers.None,
                PhysicalKey.Tab,
                string.Empty);
            await WaitUntilAsync(
                () => harness.Connection.ContainerChannel.Writes.Count > writesBeforeAccept,
                "Tab did not accept the git completion.");
            Assert.AreEqual(
                "t",
                WrittenSince(
                    harness.Connection.ContainerChannel,
                    writesBeforeAccept));
            Assert.IsFalse(panel.IsVisible);
            var writesBeforeRepeat = WrittenSinceCount(
                harness.Connection.ContainerChannel,
                writesBeforeAccept);
            harness.Shell.KeyPress(
                Key.Tab,
                RawInputModifiers.None,
                PhysicalKey.Tab,
                string.Empty);
            Dispatcher.UIThread.RunJobs();
            Assert.AreEqual(
                writesBeforeRepeat,
                WrittenSinceCount(
                    harness.Connection.ContainerChannel,
                    writesBeforeAccept),
                "A repeated Tab leaked into the container PTY.");
            harness.Shell.KeyRelease(
                Key.Tab,
                RawInputModifiers.None,
                PhysicalKey.Tab,
                string.Empty);

            harness.Shell.KeyTextInput(" st");
            await WaitUntilAsync(
                () => panel.IsVisible &&
                      harness.Shell.GetVisualDescendants()
                          .OfType<TextBlock>()
                          .Any(text => text.Text == "status"),
                "The git subcommand completion was not shown.");
            Press(harness.Shell, Key.Down, PhysicalKey.ArrowDown);
            Press(harness.Shell, Key.Down, PhysicalKey.ArrowDown);
            var writesBeforeSubcommand = harness.Connection.ContainerChannel.Writes.Count;
            Press(harness.Shell, Key.Tab, PhysicalKey.Tab);
            await WaitUntilAsync(
                () => harness.Connection.ContainerChannel.Writes.Count > writesBeforeSubcommand,
                "Tab did not accept the git subcommand.");
            Assert.AreEqual(
                "atus",
                WrittenSince(
                    harness.Connection.ContainerChannel,
                    writesBeforeSubcommand));

            var writesBeforeHistory = harness.Connection.ContainerChannel.Writes.Count;
            Press(harness.Shell, Key.Up, PhysicalKey.ArrowUp);
            Press(harness.Shell, Key.Down, PhysicalKey.ArrowDown);
            await WaitUntilAsync(
                () => WrittenSinceCount(
                    harness.Connection.ContainerChannel,
                    writesBeforeHistory) >= 2,
                "Normal history keys were not sent after closing completion.");
            Assert.AreEqual(
                "\u001b[A\u001b[B",
                WrittenSince(
                    harness.Connection.ContainerChannel,
                    writesBeforeHistory));
        });
    }

    private static void Press(Window window, Key key, PhysicalKey physicalKey)
    {
        window.KeyPress(
            key,
            RawInputModifiers.None,
            physicalKey,
            string.Empty);
        window.KeyRelease(
            key,
            RawInputModifiers.None,
            physicalKey,
            string.Empty);
    }

    private static string WrittenSince(
        FakeSshTerminalChannel channel,
        int start) =>
        Encoding.UTF8.GetString(
            channel.Writes.Skip(start).SelectMany(bytes => bytes).ToArray());

    private static int WrittenSinceCount(
        FakeSshTerminalChannel channel,
        int start) =>
        channel.Writes.Skip(start).Sum(write => write.Length);

    private static async Task WaitForClipboardTextAsync(
        Avalonia.Input.Platform.IClipboard clipboard,
        string expected,
        string failureMessage)
    {
        var stopwatch = Stopwatch.StartNew();
        while (true)
        {
            using var data = await clipboard.TryGetDataAsync();
            if (data is not null &&
                await data.TryGetTextAsync() == expected)
            {
                return;
            }

            if (stopwatch.Elapsed > WaitTimeout)
            {
                Assert.Fail(failureMessage);
            }

            await Task.Delay(25);
        }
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

    private static Task RunUiAsync(Func<Task> action) =>
        UiTestRunner.RunAsync(action);

    private sealed class ContainerTerminalHarness : IAsyncDisposable
    {
        private ContainerTerminalHarness(
            DockerTerminalConnection connection,
            SshSessionRuntime runtime,
            SshDockerListViewModel viewModel,
            DockerWindow list,
            DockerShellWindow shell,
            TerminalPaneView view,
            TerminalView terminal)
        {
            Connection = connection;
            Runtime = runtime;
            ViewModel = viewModel;
            List = list;
            Shell = shell;
            View = view;
            Terminal = terminal;
            Pane = (TerminalPaneViewModel)view.DataContext!;
        }

        public DockerTerminalConnection Connection { get; }

        public SshSessionRuntime Runtime { get; }

        public SshDockerListViewModel ViewModel { get; }

        public DockerWindow List { get; }

        public DockerShellWindow Shell { get; }

        public TerminalPaneView View { get; }

        public TerminalView Terminal { get; }

        public TerminalPaneViewModel Pane { get; }

        public static async Task<ContainerTerminalHarness> OpenAsync(
            string output)
        {
            var connection = new DockerTerminalConnection(output);
            var factory = new UiSshConnectionFactory();
            factory.Enqueue(
                (_, _, _, _) =>
                    ValueTask.FromResult<ISshSessionConnection>(connection));
            var host = new HostProfile
            {
                Id = Guid.NewGuid(),
                Name = "Docker terminal test",
                Address = "192.0.2.70",
                Port = 22,
                Username = "operator",
                Protocol = ConnectionProtocol.Ssh,
            };
            var runtime = new SshSessionRuntime(
                host,
                factory,
                new SshConnectionInteractionViewModel());
            SshDockerListViewModel? viewModel = null;
            DockerWindow? list = null;
            try
            {
                _ = await runtime.StartAsync(new PtySize(), default);
                viewModel = new SshDockerListViewModel(runtime, host);
                viewModel.SyncSession(
                    SshSessionState.Connected,
                    runtime.Generation);
                viewModel.SyncSession(
                    SshSessionState.Connected,
                    runtime.Generation);
                list = new DockerWindow(viewModel);
                list.Show();
                await list.LoadAsync();
                viewModel.SelectedKeys =
                    [DockerTerminalConnection.RunningId];
                Dispatcher.UIThread.RunJobs();
                await ClickButtonAsync(
                    list,
                    FindNamed<Arc.Button>(list, "DockerEnterButton"));
                var shell = list.ChildWindows
                    .OfType<DockerShellWindow>()
                    .Single();
                var view = shell.GetVisualDescendants()
                    .OfType<TerminalPaneView>()
                    .Single();
                var terminal = shell.GetVisualDescendants()
                    .OfType<TerminalView>()
                    .Single();
                var pane = (TerminalPaneViewModel)view.DataContext!;
                await WaitUntilAsync(
                    () => connection.ContainerOpened &&
                          pane.IsConnected &&
                          terminal.IsFocused &&
                          pane.Snapshot is not null,
                    "The container terminal did not open.");
                return new ContainerTerminalHarness(
                    connection,
                    runtime,
                    viewModel,
                    list,
                    shell,
                    view,
                    terminal);
            }
            catch
            {
                list?.Close();
                viewModel?.Dispose();
                await runtime.DisposeAsync();
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            List.Close();
            var stopwatch = Stopwatch.StartNew();
            while (!Connection.ContainerChannel.IsDisposed &&
                   stopwatch.Elapsed < WaitTimeout)
            {
                await Task.Delay(10);
            }

            ViewModel.Dispose();
            await Runtime.DisposeAsync();
        }
    }

    private sealed class DockerTerminalConnection(
        string? containerOutput)
        : ISshFixedCommandSession, ISshDockerTerminalSession
    {
        public const string RunningId =
            "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

        public FakeSshTerminalChannel HostChannel { get; } = new();

        public FakeSshTerminalChannel ContainerChannel { get; } =
            new(containerOutput);

        public bool ContainerOpened { get; private set; }

        public bool IsConnected => true;

        public bool CanRunFixedCommands => true;

        public bool CanOpenDockerTerminal => true;

        public ValueTask<ISshTerminalChannel> OpenTerminalAsync(
            PtySize size,
            CancellationToken cancellationToken) =>
            ValueTask.FromResult<ISshTerminalChannel>(HostChannel);

        public ValueTask<ISshTerminalChannel> OpenDockerTerminalAsync(
            string containerId,
            PtySize size,
            CancellationToken cancellationToken)
        {
            Assert.AreEqual(RunningId, containerId);
            ContainerOpened = true;
            return ValueTask.FromResult<ISshTerminalChannel>(ContainerChannel);
        }

        public ValueTask<SshCommandResult> RunFixedAsync(
            SshFixedAction action,
            CancellationToken cancellationToken)
        {
            if (action == SshFixedAction.DetectContainerEngine)
            {
                return ValueTask.FromResult(
                    new SshCommandResult(
                        0,
                        string.Empty,
                        string.Empty,
                        null,
                        false)
                    {
                        ContainerEngine = SshContainerEngine.Podman,
                    });
            }

            if (action == SshFixedAction.ListDockerVolumes)
            {
                return ValueTask.FromResult(
                    new SshCommandResult(
                        0,
                        "data|local|local",
                        string.Empty,
                        null,
                        false));
            }

            if (action == SshFixedAction.ContainerUsage)
            {
                return ValueTask.FromResult(
                    new SshCommandResult(
                        0,
                        RunningId + "|3.25%|128MiB / 1GiB",
                        string.Empty,
                        null,
                        false));
            }

            Assert.AreEqual(
                SshFixedAction.ListContainers,
                action);
            var lines =
                "{\"Id\":\"" + RunningId +
                "\",\"Name\":\"web\",\"State\":\"running\"," +
                "\"Image\":\"nginx\",\"Ports\":\"\"}\n";
            return ValueTask.FromResult(
                new SshCommandResult(
                    0,
                    lines,
                    string.Empty,
                    null,
                    false));
        }

        public ValueTask DisposeAsync() =>
            ValueTask.CompletedTask;
    }

    private static async Task ClickButtonAsync(
        Window window,
        Button button)
    {
        await WaitUntilAsync(
            () =>
            {
                Dispatcher.UIThread.RunJobs();
                return button.IsEffectivelyVisible &&
                    button.IsEnabled &&
                    button.Bounds.Width > 0.5 &&
                    button.Bounds.Height > 0.5;
            },
            "The Docker enter button did not become clickable.");
        window.UpdateLayout();
        var center = button.TranslatePoint(
            new Point(
                button.Bounds.Width / 2,
                button.Bounds.Height / 2),
            window)!.Value;
        window.MouseDown(
            center,
            MouseButton.Left,
            RawInputModifiers.None);
        window.MouseUp(
            center,
            MouseButton.Left,
            RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();
    }
}
