using System.Diagnostics;
using System.Globalization;
using System.Text;
using Avalonia;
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
using NestDeck.Resources;
using NestDeck.Styles;
using NestDeck.ViewModels.Workspace;
using NestDeck.Views.Sessions;
using TKCode.Terminal.Avalonia;

namespace NestDeck.UI.Tests;

[TestClass]
public sealed class SshTerminalCompletionRegressionTests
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
    [DataRow(false)]
    [DataRow(true)]
    public Task NormalCompletion_StaysVisibleWhenShellHidesCursor(bool dark) =>
        CheckCompletionAfterEchoAsync(dark, "do", "docker", hideCursor: true);

    [TestMethod]
    public Task NormalCompletion_ShowsCatAfterSeparateKeysAndShellEcho() =>
        CheckCompletionAfterEchoAsync(true, "ca", "cat", hideCursor: false);

    [TestMethod]
    [DataRow("ls --co", "--color", "auto", "ls --color=auto")]
    [DataRow("journalc", "journalctl", "-p debug", "journalctl -p debug")]
    [DataRow("docker com", "compose", "up --detach", "docker compose up --detach")]
    public async Task BrowsedArgumentsAppendWithTheirShellSyntax(
        string draft, string first, string further, string expected)
    {
        var host = await _service.CreateAsync(CreateHost());
        var channel = new FakeSshTerminalChannel("\u001b]133;A\a$ \u001b]133;B\a");
        var factory = new UiSshConnectionFactory();
        factory.EnqueueConnection(new FakeSshSessionConnection(channel));
        await UiTestRunner.RunAsync(async () =>
        {
            await using var workspace = new WorkspaceViewModel(_service, factory);
            await workspace.ConnectHostAsync(host);
            var pane = workspace.SelectedSession!.Panes[0];
            await WaitUntilAsync(() => pane.CanCompleteInput, "No active prompt.");
            pane.TrackCompletionText(draft);
            var item = pane.GetCompletions().Single(candidate => candidate.DisplayText == first);
            foreach (var token in further.Split(' '))
            {
                item = pane.GetCompletionChildren(item, out _).Single(candidate => candidate.DisplayText == token);
            }

            Assert.AreEqual(expected, draft + item.InsertText);
            Assert.AreEqual(0, pane.GetCompletionChildren(item, out _).Count);
        });
    }

    [TestMethod]
    [DataRow(Key.Tab, PhysicalKey.Tab)]
    [DataRow(Key.Enter, PhysicalKey.Enter)]
    public async Task CompletionArrowsBrowseAndRestoreSelectionBeforeInsertingTheSuffix(Key key, PhysicalKey physical)
    {
        var host = await _service.CreateAsync(CreateHost());
        var channel = new FakeSshTerminalChannel("\u001b]133;A\a$ \u001b]133;B\a");
        var factory = new UiSshConnectionFactory();
        factory.EnqueueConnection(new FakeSshSessionConnection(channel));
        await UiTestRunner.RunAsync(async () =>
        {
            var workspace = new WorkspaceViewModel(_service, factory);
            var view = new SshTerminalPaneView();
            var window = new Window { Width = 900, Height = 600, Content = view };
            try
            {
                await workspace.ConnectHostAsync(host);
                var pane = workspace.SelectedSession!.Panes[0];
                view.DataContext = pane;
                window.Show();
                var terminal = window.GetVisualDescendants().OfType<TerminalView>().Single();
                terminal.Focus();
                await WaitUntilAsync(() => pane.CanCompleteInput && terminal.IsFocused, "No active prompt.");
                var rows = view.FindControl<StackPanel>("CompletionRows")!;
                string[] Names() => rows.Children.OfType<TKCode.Arc.Button>()
                    .Select(row => row.GetVisualDescendants().OfType<TextBlock>().First().Text!).ToArray();
                void Press(Key key, PhysicalKey physical)
                {
                    window.KeyPress(key, RawInputModifiers.None, physical, string.Empty);
                    window.KeyRelease(key, RawInputModifiers.None, physical, string.Empty);
                    Dispatcher.UIThread.RunJobs();
                }

                var before = channel.Writes.Count;
                window.KeyTextInput("do");
                channel.EmitOutput("do");
                await WaitUntilAsync(() => channel.Writes.Count > before, "Prefix did not reach SSH.");
                Dispatcher.UIThread.RunJobs();
                var docker = Array.IndexOf(Names(), "docker");
                Assert.IsTrue(docker >= 0);
                for (var index = 0; index <= docker; index++)
                {
                    Press(Key.Down, PhysicalKey.ArrowDown);
                }

                Press(Key.Right, PhysicalKey.ArrowRight);
                var subcommands = Names();
                CollectionAssert.Contains(subcommands, "attach");
                var stats = Array.IndexOf(subcommands, "stats");
                Assert.IsTrue(stats >= 8, "Later subcommands must be reachable in the scrollable list.");
                Press(Key.Left, PhysicalKey.ArrowLeft);
                Press(Key.Right, PhysicalKey.ArrowRight);
                CollectionAssert.AreEqual(subcommands, Names());
                for (var index = 0; index < stats; index++)
                {
                    Press(Key.Down, PhysicalKey.ArrowDown);
                }

                Press(Key.Right, PhysicalKey.ArrowRight);
                var options = Names();
                var noStream = Array.IndexOf(options, "--no-stream");
                Assert.IsTrue(noStream >= 0);
                Press(Key.Left, PhysicalKey.ArrowLeft);
                Press(Key.Right, PhysicalKey.ArrowRight);
                CollectionAssert.AreEqual(options, Names());
                for (var index = 0; index < noStream; index++)
                {
                    Press(Key.Down, PhysicalKey.ArrowDown);
                }

                Assert.AreEqual("do", pane.GetInlineTaskDraft());
                Assert.AreEqual(before + 1, channel.Writes.Count, "Browsing wrote to SSH.");
                Press(key, physical);
                await WaitUntilAsync(() => channel.Writes.Count > before + 1, $"{key} did not fill the command.");
                Assert.AreEqual("docker stats --no-stream",
                    Encoding.UTF8.GetString(channel.Writes.Skip(before).SelectMany(bytes => bytes).ToArray()));
            }
            finally
            {
                window.Close();
                await workspace.DisposeAsync();
            }
        });
    }

    private async Task CheckCompletionAfterEchoAsync(bool dark, string prefix, string candidate, bool hideCursor)
    {
        var host = await _service.CreateAsync(CreateHost());
        var channel = new FakeSshTerminalChannel(
            "\u001b]133;D;0\a\u001b]7;file:///root\a\u001b]133;A\aroot@fixture:~# \u001b]133;B\a" +
            (hideCursor ? "\u001b[?25l" : string.Empty));
        var factory = new UiSshConnectionFactory();
        factory.EnqueueConnection(new FakeSshSessionConnection(channel));

        await UiTestRunner.RunAsync(async () =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
            Palette.Apply(dark);
            var workspace = new WorkspaceViewModel(_service, factory);
            var view = new SshTerminalPaneView();
            var window = new Window { Width = 900, Height = 600, Content = view };
            try
            {
                await workspace.ConnectHostAsync(host);
                var pane = ((NestDeck.ViewModels.Sessions.SshSessionTabViewModel)workspace.SelectedSession!)
                    .Panes[0];
                view.DataContext = pane;
                window.Show();

                var terminal = window.GetVisualDescendants().OfType<TerminalView>().Single();
                terminal.Focus();
                await WaitUntilAsync(
                    () => pane.CanCompleteInput &&
                          terminal.IsFocused &&
                          terminal.Snapshot is { } frame && frame.Cursor.Visible == !hideCursor,
                    "The terminal did not expose the command input.");

                var panel = view.FindControl<Avalonia.Controls.Border>("CompletionPanel")!;
                var rows = view.FindControl<StackPanel>("CompletionRows")!;
                var writesBefore = channel.Writes.Count;
                foreach (var character in prefix)
                {
                    var text = character.ToString();
                    var key = Enum.Parse<Key>(text, ignoreCase: true);
                    var physical = Enum.Parse<PhysicalKey>(text, ignoreCase: true);
                    var column = terminal.Snapshot!.Cursor.Column;
                    var writeCount = channel.Writes.Count;
                    window.KeyPress(key, RawInputModifiers.None, physical, text);
                    window.KeyTextInput(text);
                    window.KeyRelease(key, RawInputModifiers.None, physical, text);
                    await WaitUntilAsync(() => channel.Writes.Count > writeCount, "The typed key did not reach SSH.");
                    channel.EmitOutput(text);
                    await WaitUntilAsync(() => terminal.Snapshot!.Cursor.Column == column + 1, "The shell echo was not rendered.");
                }

                Assert.AreEqual(prefix, Encoding.UTF8.GetString(channel.Writes.Skip(writesBefore).SelectMany(bytes => bytes).ToArray()));
                Assert.IsTrue(panel.IsEffectivelyVisible);
                Assert.IsTrue(rows.GetVisualDescendants().OfType<TextBlock>().Any(label => label.Text == candidate));
                Assert.IsTrue(
                    panel.Bounds.Width > 0 &&
                    panel.Bounds.Height > 0,
                    "The completion panel had no rendered size.");
                Assert.IsTrue(
                    panel.Margin.Top >= terminal.CursorRectangle.Bottom,
                    "The completion panel was not anchored to the terminal cursor.");
                var panelOrigin = panel.TranslatePoint(
                    new Point(0, 0),
                    window);
                Assert.IsNotNull(
                    panelOrigin,
                    "The completion panel was not attached to the window.");
                AssertRectInside(
                    new Rect(panelOrigin.Value, panel.Bounds.Size),
                    new Rect(new Point(0, 0), window.ClientSize),
                    "completion panel");
                CaptureScreenshot(
                    window,
                    CurrentRequestScreenshotDirectory(),
                    $"ssh-completion-{prefix}-{(dark ? "dark" : "light")}-900x600.png",
                    900,
                    600);
            }
            finally
            {
                window.Close();
                await workspace.DisposeAsync();
                Palette.Apply(dark: false);
                Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
            }
        });
    }

    private static HostProfile CreateHost()
    {
        return new HostProfile
        {
            Name = "Completion regression",
            Address = "192.0.2.90",
            Port = 22,
            Username = "operator",
            Protocol = ConnectionProtocol.Ssh,
            Tags = [],
            Notes = string.Empty
        };
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string failureMessage)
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

    private static void CaptureScreenshot(
        Window window,
        string directory,
        string fileName,
        double expectedWidth,
        double expectedHeight)
    {
        Dispatcher.UIThread.RunJobs();
        using var frame = window.CaptureRenderedFrame();
        Assert.IsNotNull(
            frame,
            $"No rendered frame was captured for {fileName}.");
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
            $"{fileName} did not contain a rendered frame.");
    }

    private static string CurrentRequestScreenshotDirectory()
    {
        var directory = Path.Combine(
            FindRepositoryRoot(),
            "artifacts",
            "verify",
            "current-request-20261209",
            "screenshots");
        Directory.CreateDirectory(directory);
        return directory;
    }

    private static string FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory);
             directory is not null;
             directory = directory.Parent)
        {
            if (File.Exists(
                    Path.Combine(directory.FullName, "NestDeck.slnx")))
            {
                return directory.FullName;
            }
        }

        throw new DirectoryNotFoundException(
            "Could not locate the repository root.");
    }
}
