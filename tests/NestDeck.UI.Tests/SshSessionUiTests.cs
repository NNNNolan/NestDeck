using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.AI;
using NestDeck.Core.AI;
using NestDeck.Core.Connections;
using NestDeck.Core.Files;
using NestDeck.Core.Hosts;
using NestDeck.Core.Security;
using NestDeck.Data.Hosts;
using NestDeck.Security;
using NestDeck.Services.Ai;
using NestDeck.Services.Hosts;
using NestDeck.Services.Sessions;
using NestDeck.Ssh.OhMyPosh;
using NestDeck.Models.Settings;
using NestDeck.Models.Sessions;
using NestDeck.Platform;
using NestDeck.Resources;
using NestDeck.Styles;
using NestDeck.ViewModels.Hosts;
using NestDeck.ViewModels.Sessions;
using NestDeck.ViewModels.Settings;
using NestDeck.ViewModels.Workspace;
using NestDeck.Views.Sessions;
using NestDeck.Views.Workspace;
using SkiaSharp;
using Arc = TKCode.Arc;
using TKCode.Arc;
using TKCode.Terminal.Avalonia;
using TKCode.Terminal.Core;

namespace NestDeck.UI.Tests;

[TestClass]
public sealed class SshSessionUiTests
{
    private const double PrototypeWindowWidth = 1440;
    private const double PrototypeWindowHeight = 900;
    private const int PrototypeWindowMargin = 24;
    private const int OverflowWindowWidth = 900;
    private const int OverflowWindowHeight = 600;
    private const string ScreenshotTerminalLightOutput =
        "Last login: Sat Dec  5 10:42:00 2026 from 192.0.2.12\r\n" +
        "\u001b[38;2;23;109;100mops@atlas-prod-01:~$ \u001b[0m";
    private const string ScreenshotTerminalDarkOutput =
        "Last login: Sat Dec  5 10:42:00 2026 from 192.0.2.12\r\n" +
        "\u001b[38;2;141;224;193mops@atlas-prod-01:~$ \u001b[0m";
    private const string AnsiTerminalOutput =
        "CONTAINER ID   IMAGE          STATUS\r\n" +
        "8d3f1a2c9b70   nginx:stable   \u001b[48;2;18;52;86m        UP 4 HOURS        \u001b[0m\r\n" +
        "ops@atlas-prod-01:~$ ";
    private static readonly PixelSize PrototypeDesktopSize = new(1488, 948);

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
    public async Task Tunnels_UseOneConnectionAcrossPanesAndRestartAfterReconnect()
    {
        var host = await _service.CreateAsync(CreateHost("Tunnels", "tunnel.test") with
        {
            SshOptions = new SshOptions
            {
                Tunnels = [new(SshTunnelKind.Local, "127.0.0.1", 8080, "app.test", 80, AutoStart: true, Name: "应用预览")]
            }
        });
        var first = new TunnelConnection();
        var second = new TunnelConnection();
        var reopened = new TunnelConnection();
        var factory = new UiSshConnectionFactory();
        factory.EnqueueConnection(first);
        factory.EnqueueConnection(second);
        factory.EnqueueConnection(reopened);

        await RunUiAsync(async () =>
        {
            UseScreenshotTheme();
            var workspace = new WorkspaceViewModel(_service, factory);
            var window = new WorkspaceWindow(workspace) { Width = 900, Height = 600 };
            try
            {
                window.Show();
                await workspace.ConnectHostAsync(host);
                var session = workspace.SelectedSession!;
                var tunnels = session.Tunnels;
                var rule = tunnels.Items.Single();
                await WaitUntilAsync(() => rule.IsRunning, "Tunnel did not autostart.");
                await session.SplitRightCommand.ExecuteAsync(null);
                Assert.AreEqual(1, first.Listeners.Count);
                var button = FindNamed<Arc.Button>(window, "SessionTunnelsButton");
                Assert.IsTrue(button.IsEnabled);
                button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Arc.Button.ClickEvent));
                var popover = window.FindControl<Arc.Popover>("TunnelsPopover")!;
                await WaitUntilAsync(() => popover.Surface?.IsEffectivelyVisible == true, "Tunnel menu is hidden.");
                var surface = popover.Surface!;
                var add = FindNamed<Arc.Button>(surface, "AddTunnelButton");
                Assert.IsTrue(add.IsEffectivelyEnabled);
                Assert.IsTrue(add.GetVisualDescendants().OfType<TextBlock>()
                    .Any(label => label.Text == Strings.Get("SshAddTunnel", Strings.Culture)));
                var view = surface.GetVisualDescendants().OfType<SshTunnelsView>().Single();
                await WaitUntilAsync(() => view.Bounds.Width > 400 && view.Bounds.Width < surface.Bounds.Width,
                    "Tunnel menu clipped its content.");
                add.Command!.Execute(null);
                Assert.IsNotNull(tunnels.Draft);
                await WaitUntilAsync(() => view.GetVisualDescendants().OfType<Arc.Input>()
                    .Any(input => input.Name == "TunnelName" && input.IsEffectivelyVisible), "The tunnel name field did not render.");
                var name = FindNamed<Arc.Input>(view, "TunnelName");
                Assert.IsTrue(string.IsNullOrEmpty(name.Text));
                var autoStart = FindNamed<Arc.Switch>(view, "TunnelAutoStart");
                Assert.IsTrue(autoStart.IsEffectivelyVisible);
                var save = FindNamed<Arc.Button>(view, "SaveTunnelButton");
                Assert.AreSame(tunnels.SaveAndStartCommand, save.Command);
                CaptureCurrentRequestScreenshot(window, "ssh-tunnels-create.png", window.ClientSize.Width, window.ClientSize.Height);
                tunnels.Draft.Kind = SshTunnelKind.Dynamic;
                tunnels.Draft.BindPort = "8080";
                name.Text = new string('a', SshTunnel.MaxNameLength + 1);
                await tunnels.SaveAndStartCommand.ExecuteAsync(null);
                Assert.AreEqual(Strings.Format("SshTunnelNameInvalid", SshTunnel.MaxNameLength), tunnels.Error);
                name.Text = "  开发环境  ";
                await tunnels.SaveAndStartCommand.ExecuteAsync(null);
                Assert.AreEqual(Strings.Get("SshTunnelDuplicate", Strings.Culture), tunnels.Error);
                Assert.AreEqual(1, first.Listeners.Count);
                Assert.AreEqual(1, (await _service.GetAsync(host.Id))!.SshOptions.Tunnels.Count);
                tunnels.Draft.BindPort = "1080";
                autoStart.IsChecked = true;
                await tunnels.SaveAndStartCommand.ExecuteAsync(null);
                Assert.IsNull(tunnels.Error);
                Assert.IsNull(tunnels.Draft);
                Assert.AreEqual(2, first.Listeners.Count);
                Assert.AreEqual(1, factory.ConnectCount);
                var added = tunnels.Items.Last();
                Assert.AreEqual(new SshTunnel(SshTunnelKind.Dynamic, "127.0.0.1", 1080, AutoStart: true, Name: "开发环境"), added.Rule);
                Assert.AreEqual(added.Rule, (await _service.GetAsync(host.Id))!.SshOptions.Tunnels[^1]);
                Assert.AreEqual(added.Rule, workspace.HostLibrary.Hosts.Single().Profile.SshOptions.Tunnels[^1]);
                await WaitUntilAsync(() => view.GetVisualDescendants().OfType<TextBlock>()
                    .Any(label => label.IsEffectivelyVisible && label.Text == "开发环境"), "The saved tunnel name was missing.");
                CaptureCurrentRequestScreenshot(window, "ssh-tunnels.png", window.ClientSize.Width, window.ClientSize.Height);
                await added.ToggleCommand.ExecuteAsync(null);
                Assert.IsTrue(first.Listeners.Last().IsDisposed);
                await rule.ToggleCommand.ExecuteAsync(null);
                Assert.IsTrue(first.Listeners.First().IsDisposed);
                await rule.ToggleCommand.ExecuteAsync(null);
                await session.DisconnectCommand.ExecuteAsync(null);
                await WaitUntilAsync(() => !rule.IsRunning && first.Listeners.All(lease => lease.IsDisposed),
                    "Disconnect leaked a listener.");
                Assert.IsFalse(tunnels.SaveAndStartCommand.CanExecute(null));
                var saved = (await _service.GetAsync(host.Id))!;
                var renamed = new string('长', SshTunnel.MaxNameLength);
                await _service.UpdateAsync(saved with
                {
                    SshOptions = saved.SshOptions with { Tunnels = [rule.Rule with { Name = renamed }, added.Rule] }
                });
                await session.ReconnectCommand.ExecuteAsync(null);
                await WaitUntilAsync(() => rule.IsRunning, "Tunnel did not follow the new connection.");
                Assert.AreEqual(renamed, rule.Title);
                button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Arc.Button.ClickEvent));
                await WaitUntilAsync(() => popover.Surface?.GetVisualDescendants().OfType<TextBlock>()
                    .Any(label => label.Text == renamed && label.Bounds.Width > 0) == true, "The renamed tunnel did not render.");
                var updatedSurface = popover.Surface!;
                var label = updatedSurface.GetVisualDescendants().OfType<TextBlock>().Single(block => block.Text == renamed);
                Assert.IsTrue(label.Bounds.Width < updatedSurface.Bounds.Width);
                Assert.AreEqual(renamed, ToolTip.GetTip(label));
                Assert.AreEqual(1, second.Listeners.Count);
                Assert.IsFalse(added.IsRunning);
                await workspace.CloseSessionAsync(session);
                Assert.IsTrue(second.Listeners.Single().IsDisposed);
                await workspace.ConnectHostAsync(host);
                await WaitUntilAsync(() => reopened.Listeners.Count == 2, "Saved listeners were missing from a new session.");
                var fresh = workspace.SelectedSession!;
                Assert.AreEqual(added.Rule, fresh.Tunnels.Items[^1].Rule);

                workspace.ShowHostsCommand.Execute(null);
                workspace.HostLibrary.Hosts.Single().EditCommand.Execute(null);
                var editor = workspace.HostLibrary.Editor!;
                Assert.AreEqual(added.Rule.Name, editor.TunnelRules[^1].Name);
                editor.TunnelRules[^1].AutoStart = false;
                await editor.SaveCommand.ExecuteAsync(null);
                Assert.IsFalse(editor.IsOpen, editor.SaveError);
                Assert.IsFalse(fresh.Tunnels.Items[^1].Rule.AutoStart);
                Assert.IsTrue(fresh.Tunnels.Items[^1].IsRunning);
                Assert.IsFalse(reopened.Listeners[^1].IsDisposed);

                workspace.HostLibrary.Hosts.Single().EditCommand.Execute(null);
                editor = workspace.HostLibrary.Editor!;
                editor.RemoveTunnelCommand.Execute(editor.TunnelRules[^1]);
                await editor.SaveCommand.ExecuteAsync(null);
                Assert.IsFalse(editor.IsOpen, editor.SaveError);
                Assert.IsTrue(reopened.Listeners[^1].IsDisposed);
                Assert.IsTrue(fresh.Tunnels.Items.Single().IsRunning);
            }
            finally
            {
                await workspace.DisposeAsync();
                window.Close();
                Dispatcher.UIThread.RunJobs();
                UseTestTheme();
            }
        });
    }

    [TestMethod]
    public async Task SavingATunnelUpdatesOtherTabsWithoutStartingDuplicateListeners()
    {
        var host = await _service.CreateAsync(CreateHost("Shared", "shared.test"));
        var first = new TunnelConnection();
        var second = new TunnelConnection();
        var reopened = new TunnelConnection();
        var factory = new UiSshConnectionFactory();
        factory.EnqueueConnection(first);
        factory.EnqueueConnection(second);
        factory.EnqueueConnection(reopened);

        await RunUiAsync(async () =>
        {
            await using var workspace = new WorkspaceViewModel(_service, factory);
            await workspace.ConnectHostAsync(host);
            var original = workspace.SelectedSession!.Tunnels;
            await workspace.ConnectHostAsync(host);
            var sibling = workspace.SelectedSession!.Tunnels;

            original.ToggleEditorCommand.Execute(null);
            original.Draft!.Kind = SshTunnelKind.Dynamic;
            original.Draft.BindPort = "1080";
            await original.SaveAndStartCommand.ExecuteAsync(null);
            Assert.IsNull(original.Error);
            var added = original.Items.Single();
            Assert.IsFalse(added.Rule.AutoStart);
            Assert.IsTrue(added.IsRunning);
            Assert.AreEqual(added.Rule, sibling.Items.Single().Rule);
            Assert.IsEmpty(second.Listeners);
            await added.ToggleCommand.ExecuteAsync(null);
            Assert.IsTrue(first.Listeners.Single().IsDisposed);
            await sibling.Items.Single().ToggleCommand.ExecuteAsync(null);
            Assert.AreEqual(1, second.Listeners.Count);

            await workspace.ConnectHostAsync(host);
            Assert.AreEqual(added.Rule, workspace.SelectedSession!.Tunnels.Items.Single().Rule);
            Assert.IsEmpty(reopened.Listeners);

            var latest = (await _service.GetAsync(host.Id))!;
            await _service.UpdateAsync(latest with { Address = "changed.test" });
            original.ToggleEditorCommand.Execute(null);
            original.Draft!.Kind = SshTunnelKind.Dynamic;
            original.Draft.BindPort = "1081";
            await original.SaveAndStartCommand.ExecuteAsync(null);
            Assert.AreEqual(Strings.Get("ReconnectTargetChanged", Strings.Culture), original.Error);
            Assert.AreEqual("1081", original.Draft.BindPort);
            Assert.AreEqual(1, first.Listeners.Count);
            Assert.AreEqual(added.Rule, (await _service.GetAsync(host.Id))!.SshOptions.Tunnels.Single());
        });
    }

    [TestMethod]
    public async Task TunnelStartFailureKeepsTheSavedRule()
    {
        var host = await _service.CreateAsync(CreateHost("App", "app.test"));
        var factory = new UiSshConnectionFactory();
        factory.EnqueueConnection(new FakeSshSessionConnection(new FakeSshTerminalChannel()));
        await RunUiAsync(async () =>
        {
            await using var workspace = new WorkspaceViewModel(_service, factory);
            await workspace.ConnectHostAsync(host);
            var tunnels = workspace.SelectedSession!.Tunnels;
            tunnels.ToggleEditorCommand.Execute(null);
            tunnels.Draft!.BindPort = "8081";
            tunnels.Draft.TargetPort = "80";
            await tunnels.SaveAndStartCommand.ExecuteAsync(null);

            Assert.IsNull(tunnels.Draft);
            var added = tunnels.Items.Single();
            Assert.IsFalse(added.IsRunning);
            Assert.IsTrue(added.HasError);
            Assert.AreEqual(added.Rule, (await _service.GetAsync(host.Id))!.SshOptions.Tunnels.Single());
        });
    }

    private sealed class TunnelConnection() : FakeSshSessionConnection(new FakeSshTerminalChannel(), new FakeSshTerminalChannel()),
        NestDeck.Ssh.ISshTunnelSession
    {
        public List<FakeSshTerminalChannel> Listeners { get; } = [];

        public ValueTask<IAsyncDisposable> OpenTunnelAsync(
            SshTunnel rule, Action? onForwardError, CancellationToken cancellationToken)
        {
            var lease = new FakeSshTerminalChannel();
            Listeners.Add(lease);
            return ValueTask.FromResult<IAsyncDisposable>(lease);
        }
    }

    [TestMethod]
    public async Task TerminalPaste_EncodesMultilineInBracketedModeAndRejectsControlCharacters()
    {
        var host = await _service.CreateAsync(CreateHost("Paste", "192.0.2.40"));
        var factory = new UiSshConnectionFactory();
        factory.EnqueueConnection(new FakeSshSessionConnection(new FakeSshTerminalChannel("$ ")));
        factory.EnqueueConnection(new FakeSshSessionConnection(
            new FakeSshTerminalChannel("\u001b[?2004h$ bracketed")));

        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var workspace = new WorkspaceViewModel(_service, factory);
            try
            {
                await workspace.ConnectHostAsync(host);
                var plainPane = ((SshSessionTabViewModel)workspace.SelectedSession!).Panes[0];
                Assert.AreEqual(PasteOutcome.Written, plainPane.EncodePaste("ordinary", out var single));
                Assert.AreEqual("ordinary", Encoding.UTF8.GetString(single));
                const string multiline = "first\r\n\r\nsecond\n";
                Assert.AreEqual(PasteOutcome.RequiresConfirmation, plainPane.EncodePaste(multiline, out var pending));
                Assert.IsEmpty(pending);
                Assert.AreEqual(PasteOutcome.Written, plainPane.EncodePaste(multiline, out var confirmed, confirmed: true));
                Assert.AreEqual("first\r\rsecond\r", Encoding.UTF8.GetString(confirmed));
                Assert.AreEqual(PasteOutcome.Empty, plainPane.EncodePaste("first\u0003second", out _, confirmed: true));

                await workspace.ConnectHostAsync(host);
                var bracketedPane = ((SshSessionTabViewModel)workspace.SelectedSession!).Panes[0];
                await WaitUntilAsync(
                    () => bracketedPane.EncodePaste("first\nsecond", out _) == PasteOutcome.Written,
                    "The SSH pane did not observe the bracketed-paste mode.");
                Assert.AreEqual(PasteOutcome.Written, bracketedPane.EncodePaste(multiline, out var encoded));
                Assert.AreEqual("\u001b[200~first\n\nsecond\n\u001b[201~", Encoding.UTF8.GetString(encoded));
                Assert.AreEqual(PasteOutcome.Empty, bracketedPane.EncodePaste("first\u001b[201~second\n", out _));
                Assert.AreEqual(PasteOutcome.Empty, bracketedPane.EncodePaste("first\u0003second", out _));
            }
            finally
            {
                await workspace.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task InlineNote_ScrollsBeforeTheWholeStyledPromptAndKeepsTheDraftEditable()
    {
        var host = await _service.CreateAsync(CreateHost("Terminal notes", "192.0.2.42"));
        var channel = new FakeSshTerminalChannel();
        var factory = new UiSshConnectionFactory();
        factory.EnqueueConnection(new FakeSshSessionConnection(channel));

        await RunUiAsync(async () =>
        {
            var workspace = new WorkspaceViewModel(_service, factory);
            try
            {
                await workspace.ConnectHostAsync(host);
                var pane = workspace.SelectedSession!.Panes[0];
                pane.Resize(new TerminalSize(18, 5, 8, 16));
                channel.EmitOutput("one\r\ntwo\r\nthree\r\nfour\r\n\u001b]133;A\a\u001b[31mcolored prompt\u001b[0m\r\n$ \u001b]133;B\a");
                await WaitUntilAsync(() => pane.CanCompleteInput, "No multi-line shell prompt.");
                pane.TrackCompletionText("gi");
                channel.EmitOutput("\u001b[1;1H\u001b7\u001b[5;3H\u001b[34mgi");
                await WaitUntilAsync(() => RowText(pane.Snapshot!.Rows[^1]).StartsWith("$ gi", StringComparison.Ordinal),
                    "Missing echoed draft.");
                var original = pane.Snapshot!;
                var before = channel.Writes.Count;
                var note = string.Join('\n', Enumerable.Range(1, 12).Select(i => $"测试 {i:D2}"));
                Assert.IsTrue(pane.TryWriteInlineTaskNote(note));
                var live = pane.Snapshot!;
                Assert.AreEqual(original.Cursor, live.Cursor);
                Assert.AreEqual(RowText(original.Rows[^2]), RowText(live.Rows[^2]));
                Assert.AreEqual(RowText(original.Rows[^1]), RowText(live.Rows[^1]));
                Assert.AreEqual(original.Rows[^2].Styles[TCell.StyleIndex(original.Rows[^2].Cells[0])],
                    live.Rows[^2].Styles[TCell.StyleIndex(live.Rows[^2].Cells[0])]);
                Assert.AreEqual("gi", pane.GetInlineTaskDraft());
                Assert.AreEqual(before, channel.Writes.Count);

                pane.ScrollViewport(ViewportScroll.ToRow(4));
                pane.SelectText(new(0, 0), new(17, 2));
                StringAssert.Contains(pane.GetSelectedText()!, "✦ 测试 01\n  测试 02\n  测试 03");
                pane.ClearSelection();
                pane.ScrollViewport(ViewportScroll.Bottom);
                pane.TrackCompletionText("t");
                channel.EmitOutput("t");
                await WaitUntilAsync(() => pane.GetInlineCompletionDraft() == "git", "Draft and cursor fell out of sync.");
                var edited = pane.Snapshot!.Rows[^1];
                Assert.AreEqual(original.Rows[^1].Styles[TCell.StyleIndex(original.Rows[^1].Cells[3])],
                    edited.Styles[TCell.StyleIndex(edited.Cells[4])]);
                channel.EmitOutput("\u001b8");
                await WaitUntilAsync(() => pane.Snapshot?.Cursor.Column == 0, "The shell's saved cursor was overwritten.");
            }
            finally
            {
                await workspace.DisposeAsync();
            }
        });
    }

    [TestMethod]
    [DataRow("abcdef", true)]
    [DataRow("abcdef", false)]
    [DataRow("abcd界", true)]
    [DataRow("abcd界", false)]
    [DataRow("abcde ", true)]
    [DataRow("\u001b]8;;https://example.test/\u001b\\abcdef\u001b]8;;\u001b\\", true)]
    public async Task InlineNote_RightMarginPreservesTheNextEchoPosition(string draft, bool wrap)
    {
        var host = await _service.CreateAsync(CreateHost("Right margin", "192.0.2.42"));
        var channel = new FakeSshTerminalChannel();
        var factory = new UiSshConnectionFactory();
        factory.EnqueueConnection(new FakeSshSessionConnection(channel));
        await RunUiAsync(async () =>
        {
            await using var workspace = new WorkspaceViewModel(_service, factory);
            await workspace.ConnectHostAsync(host);
            var pane = workspace.SelectedSession!.Panes[0];
            pane.Resize(new TerminalSize(8, 5, 8, 16));
            channel.EmitOutput("\u001b]133;A\a$ \u001b]133;B\a\u001b[32m" + draft +
                "\u001b[34m" + (wrap ? string.Empty : "\u001b[1;8H"));
            await WaitUntilAsync(() => pane.CanCompleteInput && pane.Snapshot?.Cursor.Column == 7,
                "The draft did not reach the right margin.");
            var original = pane.Snapshot!.Rows[0];
            var writes = channel.Writes.Count;
            Assert.IsTrue(pane.TryWriteInlineTaskNote("note"));
            Assert.AreEqual(writes, channel.Writes.Count);
            var moved = pane.Snapshot!.Rows[1];
            Assert.AreEqual(RowText(original), RowText(moved));
            for (var i = 0; i < original.Cells.Length; i++)
            {
                Assert.AreEqual(original.Styles[TCell.StyleIndex(original.Cells[i])],
                    moved.Styles[TCell.StyleIndex(moved.Cells[i])]);
            }

            channel.EmitOutput("!");
            await WaitUntilAsync(() => pane.Snapshot!.Rows.Any(r => RowText(r).Contains('!')),
                "The next shell character was not rendered.");
            var echoedRow = pane.Snapshot!.Rows[wrap ? 2 : 1];
            var echoedColumn = wrap ? 0 : 7;
            Assert.AreEqual("!", echoedRow.TextAt(echoedColumn));
            Assert.AreEqual(TerminalColor.Palette(4), echoedRow.Styles[TCell.StyleIndex(echoedRow.Cells[echoedColumn])].Foreground);
        });
    }

    [TestMethod]
    public async Task TerminalPaste_ClassicShellSendsOnlyTheReviewedTextToTheCurrentPrompt()
    {
        var host = await _service.CreateAsync(CreateHost("Classic paste", "192.0.2.40"));
        var channel = new FakeSshTerminalChannel("$ ");
        var factory = new UiSshConnectionFactory();
        factory.EnqueueConnection(new FakeSshSessionConnection(channel));

        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var workspace = new WorkspaceViewModel(_service, factory);
            var view = new SshTerminalPaneView();
            var window = new Window { Width = 900, Height = 600, Content = view };
            try
            {
                await workspace.ConnectHostAsync(host);
                var pane = workspace.SelectedSession!.Panes[0];
                view.DataContext = pane;
                window.Show();
                var terminal = FindTerminalView(window);
                bool ScreenContains(string text) => pane.Snapshot?.Rows.Any(row =>
                    RowText(row).Contains(text, StringComparison.Ordinal)) == true;
                await WaitUntilAsync(() => terminal.IsFocused && ScreenContains("$ "), "Missing SSH prompt.");
                var start = channel.Writes.Count;
                string Sent() => Encoding.UTF8.GetString(channel.Writes.Skip(start).SelectMany(x => x).ToArray())
                    .Replace("\u001b[I", string.Empty, StringComparison.Ordinal)
                    .Replace("\u001b[O", string.Empty, StringComparison.Ordinal);
                async Task<Arc.Textarea> OpenPreviewAsync()
                {
                    terminal.Focus();
                    await window.Clipboard!.SetTextAsync("first\r\nsecond\r\n");
                    window.KeyPress(Key.Insert, RawInputModifiers.Shift, PhysicalKey.Insert, string.Empty);
                    window.KeyRelease(Key.Insert, RawInputModifiers.Shift, PhysicalKey.Insert, string.Empty);
                    await WaitUntilAsync(() => window.GetVisualDescendants().OfType<Arc.Textarea>()
                        .Any(x => x.IsEffectivelyVisible), "The pasted block did not open for review.");
                    return window.GetVisualDescendants().OfType<Arc.Textarea>().Single(x => x.IsEffectivelyVisible);
                }
                void Click(string key) => window.GetVisualDescendants().OfType<Arc.Button>()
                    .Single(x => x.IsEffectivelyVisible && Equals(x.Content, Strings.Get(key)))
                    .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));

                _ = await OpenPreviewAsync();
                Click("Cancel");
                await WaitUntilAsync(() => terminal.IsFocused, "Cancel did not return focus to the terminal.");
                Assert.AreEqual(string.Empty, Sent());

                _ = await OpenPreviewAsync();
                channel.EmitOutput("\r\nchanged$ ");
                await WaitUntilAsync(() => ScreenContains("changed$ "), "The prompt did not change.");
                Click("SshTerminalPasteSend");
                await WaitUntilAsync(() => pane.Session.Notice == Strings.Get("SshTerminalPasteStale"),
                    "Confirmation used the old prompt.");
                Assert.AreEqual(string.Empty, Sent());

                var editor = await OpenPreviewAsync();
                Assert.AreEqual("first\nsecond\n", editor.Text!.ReplaceLineEndings("\n"));
                editor.Text = "edited first\n\nsecond";
                channel.EmitOutput("\a\u001b]0;refresh\a\u001b7\u001b[6;1Hbackground update\u001b8");
                await WaitUntilAsync(() => ScreenContains("background update"), "The background did not refresh.");
                Assert.AreEqual(string.Empty, Sent());
                Click("SshTerminalPasteSend");
                await WaitUntilAsync(() => Sent() == "edited first\r\rsecond",
                    "The review did not send the edited lines exactly once.");
            }
            finally
            {
                window.Close();
                await workspace.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task TerminalFontSave_ResizesOpenPtyAndPreservesSession()
    {
        var host = await _service.CreateAsync(CreateHost("Font resize", "192.0.2.41"));
        var channel = new FakeSshTerminalChannel("keep-session$ ");
        var factory = new UiSshConnectionFactory();
        factory.EnqueueConnection(new FakeSshSessionConnection(channel));

        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var workspace = new WorkspaceViewModel(_service, factory);
            var view = new SshTerminalPaneView();
            var window = new Window { Width = 800, Height = 600, Content = view };
            try
            {
                await workspace.ConnectHostAsync(host);
                var session = workspace.SelectedSession!;
                var pane = session.Panes.Single();
                view.DataContext = pane;
                window.Show();
                var terminal = FindTerminalView(window);
                await WaitUntilAsync(
                    () => terminal.IsFocused && channel.Resizes.Count > 0 &&
                        pane.Snapshot is { } snapshot && snapshot.Rows.Any(row =>
                            RowText(row).Contains("keep-session$", StringComparison.Ordinal)),
                    "The opened terminal did not report its initial size and content.");
                var originalSize = channel.Resizes[^1];
                var originalBounds = terminal.Bounds.Size;
                var appearance = new AppearanceSettingsViewModel(
                    new AppearanceSettingsStore(Path.Combine(_testDirectory, "font-appearance.json")));
                appearance.BeginEdit();
                appearance.TerminalFontSize = 23;

                await appearance.SaveCommand.ExecuteAsync(null);

                await WaitUntilAsync(
                    () => terminal.FontSize == 23 && channel.Resizes[^1] != originalSize,
                    "The existing SSH channel did not receive the new terminal size.");
                Assert.IsFalse(appearance.HasError, appearance.ErrorMessage);
                Assert.AreEqual(originalBounds, terminal.Bounds.Size);
                Assert.AreSame(session, workspace.SelectedSession);
                Assert.AreSame(pane, session.Panes.Single());
                Assert.IsTrue(terminal.IsFocused);
                Assert.IsTrue(pane.Snapshot!.Rows.Any(row =>
                    RowText(row).Contains("keep-session$", StringComparison.Ordinal)));
                Assert.AreEqual(1, factory.ConnectCount);
                Assert.IsFalse(channel.IsDisposed);
            }
            finally
            {
                window.Close();
                await workspace.DisposeAsync();
                UseTestTheme();
            }
        });
    }

    [TestMethod]
    public async Task TerminalCompletion_SelectedCandidateAppendsTextWithoutSubmitting()
    {
        var host = await _service.CreateAsync(CreateHost("Completion", "192.0.2.40"));
        var channel = new FakeSshTerminalChannel("\u001b]133;A\a$ \u001b]133;B\a");
        var factory = new UiSshConnectionFactory();
        factory.EnqueueConnection(new FakeSshSessionConnection(channel));

        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var workspace = new WorkspaceViewModel(_service, factory);
            var view = new SshTerminalPaneView();
            var window = new Window { Width = 800, Height = 600, Content = view };
            try
            {
                await workspace.ConnectHostAsync(host);
                var pane = ((SshSessionTabViewModel)workspace.SelectedSession!).Panes[0];
                view.DataContext = pane;
                window.Show();
                var terminal = FindTerminalView(window);
                terminal.Focus();
                await WaitUntilAsync(() => pane.CanCompleteInput && terminal.IsFocused,
                    "The terminal did not observe its primary command-input marker.");

                var initialWrites = channel.Writes.Count;
                window.KeyTextInput("l");
                var panel = view.FindControl<Avalonia.Controls.Border>("CompletionPanel")!;
                Assert.IsTrue(panel.IsVisible);
                Assert.IsTrue(panel.Margin.Top >= terminal.CursorRectangle.Bottom,
                    "The completion panel was not anchored to the terminal cursor.");
                window.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, string.Empty);
                window.KeyRelease(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, string.Empty);
                window.KeyPress(Key.Tab, RawInputModifiers.None, PhysicalKey.Tab, string.Empty);
                window.KeyRelease(Key.Tab, RawInputModifiers.None, PhysicalKey.Tab, string.Empty);
                await WaitUntilAsync(() => channel.Writes.Count >= initialWrites + 2,
                    "The selected candidate was not inserted.");
                Assert.AreEqual("ls", Encoding.UTF8.GetString(channel.Writes.Skip(initialWrites).SelectMany(bytes => bytes).ToArray()));
                Assert.IsFalse(panel.IsVisible);

                var completedWrites = channel.Writes.Count;
                window.KeyPress(Key.Up, RawInputModifiers.None, PhysicalKey.ArrowUp, string.Empty);
                window.KeyRelease(Key.Up, RawInputModifiers.None, PhysicalKey.ArrowUp, string.Empty);
                window.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, string.Empty);
                window.KeyRelease(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, string.Empty);
                await WaitUntilAsync(() => channel.Writes.Count >= completedWrites + 2,
                    "The native history keys did not reach the SSH pane.");
                Assert.AreEqual("\u001b[A\u001b[B",
                    Encoding.UTF8.GetString(channel.Writes.Skip(completedWrites).SelectMany(bytes => bytes).ToArray()));
            }
            finally
            {
                window.Close();
                await workspace.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task TerminalCompletion_KeepsOptionsAfterAnUnknownSubcommandToken()
    {
        var host = await _service.CreateAsync(CreateHost("Completion options", "192.0.2.40"));
        var channel = new FakeSshTerminalChannel("\u001b]133;A\a$ \u001b]133;B\a");
        var factory = new UiSshConnectionFactory();
        factory.EnqueueConnection(new FakeSshSessionConnection(channel));

        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var workspace = new WorkspaceViewModel(_service, factory);
            try
            {
                await workspace.ConnectHostAsync(host);
                var pane = ((SshSessionTabViewModel)workspace.SelectedSession!).Panes[0];
                await WaitUntilAsync(() => pane.CanCompleteInput,
                    "The primary prompt did not become active.");

                pane.TrackCompletionText("ls /tmp -");
                var completions = pane.GetCompletions();

                Assert.IsTrue(completions.Any(candidate =>
                        candidate.DisplayText == "-l" && candidate.InsertText == "l"),
                    "A path argument incorrectly hid the ls options.");
            }
            finally
            {
                await workspace.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task InlineCompletion_RequiresEchoAndRightArrowInsertsOnlyCurrentSuffix()
    {
        var host = await _service.CreateAsync(CreateHost("Inline completion", "192.0.2.40"));
        var channel = new FakeSshTerminalChannel("\u001b]133;A\a$ \u001b]133;B\a");
        var factory = new UiSshConnectionFactory();
        factory.EnqueueConnection(new FakeSshSessionConnection(channel));

        await RunUiAsync(async () =>
        {
            UseTestTheme();
            using var secrets = new UiMemorySecretStore();
            using var models = new AiModelCatalogClient();
            var redactor = new SensitiveTextRedactor();
            var settings = new AiSettingsService(Path.Combine(_testDirectory, "remote.db"), secrets, models, redactor);
            using var key = SecretMaterial.FromString(string.Join('-', "inline", "test", "key"));
            await settings.SaveAsync("https://ai.example.test/v1", "inline-test", AiProtocol.OpenAiChatCompletions,
                AiKeyChange.Replace, key, enableSshInlineCompletion: true);
            var streamer = new SelectionTranslationStreamer { Reply = "tus" };
            var chat = new AiChatService(settings, streamer, redactor, new ConversationAliasRegistry());
            var workspace = new WorkspaceViewModel(_service, factory, aiChatService: chat)
            {
                AiRuntimeSettingsService = settings,
            };
            var window = new WorkspaceWindow(workspace) { Width = 1200, Height = 800 };
            try
            {
                window.Show();
                await workspace.ConnectHostAsync(host);
                var pane = workspace.SelectedSession!.Panes[0];
                await WaitUntilAsync(() => pane.CanCompleteInput &&
                    window.GetVisualDescendants().OfType<TerminalView>().Any(view => view.IsFocused),
                    "A trusted terminal prompt did not become active.");
                var view = window.GetVisualDescendants().OfType<SshTerminalPaneView>().Single();

                var writesBefore = channel.Writes.Count;
                window.KeyTextInput("git sta");
                await WaitUntilAsync(() => channel.Writes.Count > writesBefore, "The draft did not reach the terminal.");
                Assert.IsNull(pane.GetInlineCompletionDraft());
                Assert.AreEqual(0, streamer.Requests.Count);
                channel.EmitOutput("git sta");
                await WaitUntilAsync(() => view.InlineCompletionSuffix == "tus", "The echoed draft did not receive an inline completion.");
                Assert.AreEqual(1, streamer.Requests.Count);
                window.KeyPress(Key.Space, RawInputModifiers.Control, PhysicalKey.Space, string.Empty);
                window.KeyRelease(Key.Space, RawInputModifiers.Control, PhysicalKey.Space, string.Empty);
                Assert.AreEqual("tus", view.InlineCompletionSuffix);
                window.KeyPress(Key.Right, RawInputModifiers.None, PhysicalKey.ArrowRight, string.Empty);
                window.KeyRelease(Key.Right, RawInputModifiers.None, PhysicalKey.ArrowRight, string.Empty);
                await WaitUntilAsync(() => channel.Writes.Count >= writesBefore + 2, "Right arrow did not insert the suffix.");
                Assert.AreEqual("git status", Encoding.UTF8.GetString(channel.Writes.Skip(writesBefore).SelectMany(bytes => bytes).ToArray()));

                channel.EmitOutput("\r\n\u001b]133;C\aPassword: ");
                await WaitUntilAsync(() => !pane.CanCompleteInput, "Password input retained the completion context.");
                window.KeyTextInput("l");
                await Task.Delay(550);
                Assert.AreEqual(1, streamer.Requests.Count);
                Assert.IsNull(view.InlineCompletionSuffix);
            }
            finally
            {
                window.Close();
                await workspace.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task InlineCompletion_LateSuffixAfterDraftChangeIsNotShown()
    {
        var host = await _service.CreateAsync(CreateHost("Inline completion", "192.0.2.40"));
        var channel = new FakeSshTerminalChannel("\u001b]133;A\a$ \u001b]133;B\a");
        var factory = new UiSshConnectionFactory();
        factory.EnqueueConnection(new FakeSshSessionConnection(channel));

        await RunUiAsync(async () =>
        {
            UseTestTheme();
            using var secrets = new UiMemorySecretStore();
            using var models = new AiModelCatalogClient();
            var redactor = new SensitiveTextRedactor();
            var settings = new AiSettingsService(
                Path.Combine(_testDirectory, "remote.db"),
                secrets,
                models,
                redactor);
            using var key = SecretMaterial.FromString(string.Join('-', "inline", "late", "key"));
            await settings.SaveAsync(
                "https://ai.example.test/v1",
                "inline-test",
                AiProtocol.OpenAiChatCompletions,
                AiKeyChange.Replace,
                key,
                enableSshInlineCompletion: true);
            var streamer = new GatedInlineStreamer();
            var chat = new AiChatService(
                settings,
                streamer,
                redactor,
                new ConversationAliasRegistry());
            var workspace = new WorkspaceViewModel(_service, factory, aiChatService: chat)
            {
                AiRuntimeSettingsService = settings,
            };
            var window = new WorkspaceWindow(workspace) { Width = 1200, Height = 800 };
            try
            {
                window.Show();
                await workspace.ConnectHostAsync(host);
                var pane = workspace.SelectedSession!.Panes[0];
                await WaitUntilAsync(
                    () => pane.CanCompleteInput &&
                          window.GetVisualDescendants().OfType<TerminalView>()
                              .Any(view => view.IsFocused),
                    "A trusted terminal prompt did not become active.");
                var view = window.GetVisualDescendants()
                    .OfType<SshTerminalPaneView>()
                    .Single();

                var writesBefore = channel.Writes.Count;
                window.KeyTextInput("git sta");
                await WaitUntilAsync(
                    () => channel.Writes.Count > writesBefore,
                    "The draft did not reach the terminal.");
                channel.EmitOutput("git sta");
                await streamer.FirstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

                window.KeyTextInput("x");
                await WaitUntilAsync(
                    () => channel.Writes.Count >= writesBefore + 2,
                    "The changed draft did not reach the terminal.");
                channel.EmitOutput("x");
                streamer.ReleaseFirst.TrySetResult();
                await Task.Delay(350);

                Assert.IsNull(view.InlineCompletionSuffix);
            }
            finally
            {
                streamer.ReleaseFirst.TrySetResult();
                window.Close();
                await workspace.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task InlineCompletion_RapidTypingRequestsOnlyFinalDraft()
    {
        var host = await _service.CreateAsync(CreateHost("Inline debounce", "[REDACTED]"));
        var channel = new FakeSshTerminalChannel("\u001b]133;A\a$ \u001b]133;B\a");
        var factory = new UiSshConnectionFactory();
        factory.EnqueueConnection(new FakeSshSessionConnection(channel));

        await RunUiAsync(async () =>
        {
            UseTestTheme();
            using var secrets = new UiMemorySecretStore();
            using var models = new AiModelCatalogClient();
            var redactor = new SensitiveTextRedactor();
            var settings = new AiSettingsService(
                Path.Combine(_testDirectory, "remote.db"),
                secrets,
                models,
                redactor);
            using var key = SecretMaterial.FromString(string.Join('-', "inline", "rapid", "key"));
            await settings.SaveAsync(
                "https://ai.example.test/v1",
                "inline-test",
                AiProtocol.OpenAiChatCompletions,
                AiKeyChange.Replace,
                key,
                enableSshInlineCompletion: true);
            var streamer = new SelectionTranslationStreamer { Reply = "tatus" };
            var chat = new AiChatService(settings, streamer, redactor, new ConversationAliasRegistry());
            var workspace = new WorkspaceViewModel(_service, factory, aiChatService: chat)
            {
                AiRuntimeSettingsService = settings,
            };
            var window = new WorkspaceWindow(workspace) { Width = 1200, Height = 800 };
            try
            {
                window.Show();
                await workspace.ConnectHostAsync(host);
                var pane = workspace.SelectedSession!.Panes[0];
                await WaitUntilAsync(
                    () => pane.CanCompleteInput &&
                          window.GetVisualDescendants().OfType<TerminalView>()
                              .Any(view => view.IsFocused),
                    "A trusted terminal prompt did not become active.");
                var view = window.GetVisualDescendants()
                    .OfType<SshTerminalPaneView>()
                    .Single();

                foreach (var character in "git s")
                {
                    var text = character.ToString();
                    var writesBefore = channel.Writes.Count;
                    window.KeyTextInput(text);
                    await WaitUntilAsync(
                        () => channel.Writes.Count > writesBefore,
                        "The typed character did not reach SSH.");
                    channel.EmitOutput(text);
                    Dispatcher.UIThread.RunJobs();
                    await Task.Delay(100);
                }

                await WaitUntilAsync(
                    () => view.InlineCompletionSuffix == "tatus",
                    "The final draft did not receive its inline completion.");
                Assert.AreEqual(1, streamer.Requests.Count);
            }
            finally
            {
                window.Close();
                await workspace.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task InlineCompletion_SettingSavedAfterDialogClosesAppliesToOpenPane()
    {
        var host = await _service.CreateAsync(CreateHost("Inline completion settings", "192.0.2.40"));
        var channel = new FakeSshTerminalChannel("\u001b]133;A\a$ \u001b]133;B\a");
        var factory = new UiSshConnectionFactory();
        factory.EnqueueConnection(new FakeSshSessionConnection(channel));

        await RunUiAsync(async () =>
        {
            UseTestTheme();
            using var secrets = new UiMemorySecretStore();
            using var models = new AiModelCatalogClient();
            var redactor = new SensitiveTextRedactor();
            var settings = new AiSettingsService(
                Path.Combine(_testDirectory, "remote.db"),
                secrets,
                models,
                redactor);
            using var key = SecretMaterial.FromString(
                string.Join('-', "inline", "settings", "test", "key"));
            await settings.SaveAsync(
                "https://ai.example.test/v1",
                "inline-test",
                AiProtocol.OpenAiChatCompletions,
                AiKeyChange.Replace,
                key,
                enableSshInlineCompletion: false);
            var streamer = new SelectionTranslationStreamer { Reply = "tus" };
            var chat = new AiChatService(
                settings,
                streamer,
                redactor,
                new ConversationAliasRegistry());
            using var aiSettings = new AiSettingsViewModel(settings);
            var appearance = new AppearanceSettingsViewModel(
                new AppearanceSettingsStore(
                    Path.Combine(_testDirectory, "appearance.json")),
                aiSettings);
            var workspace = new WorkspaceViewModel(
                _service,
                factory,
                appearanceSettings: appearance,
                aiChatService: chat)
            {
                AiRuntimeSettingsService = settings,
            };
            var window = new WorkspaceWindow(workspace) { Width = 1200, Height = 800 };
            try
            {
                window.Show();
                await workspace.ConnectHostAsync(host);
                var pane = workspace.SelectedSession!.Panes[0];
                await WaitUntilAsync(
                    () => pane.CanCompleteInput &&
                          window.GetVisualDescendants().OfType<TerminalView>()
                              .Any(view => view.IsFocused),
                    "A trusted terminal prompt did not become active.");
                var view = window.GetVisualDescendants()
                    .OfType<SshTerminalPaneView>()
                    .Single();
                await WaitUntilAsync(
                    () => view.InlineRuntimeSettings is
                    {
                        Enabled: true,
                        EnableSshInlineCompletion: false,
                    },
                    "The disabled inline completion setting did not load.");

                aiSettings.BeginSettings();
                await aiSettings.ActivateAsync();
                aiSettings.EnableSshInlineCompletion = true;
                Assert.IsTrue(aiSettings.CanSave);
                await aiSettings.SaveCommand.ExecuteAsync(null);
                aiSettings.EndSettings();
                await WaitUntilAsync(
                    () => view.InlineRuntimeSettings is
                    {
                        EnableSshInlineCompletion: true,
                    },
                    "The saved inline completion setting did not reload.");

                var writesBefore = channel.Writes.Count;
                window.KeyTextInput("git sta");
                await WaitUntilAsync(
                    () => channel.Writes.Count > writesBefore,
                    "The draft did not reach the terminal.");
                channel.EmitOutput("git sta");
                await WaitUntilAsync(
                    () => view.InlineCompletionSuffix == "tus",
                    "The saved inline completion setting did not enable the open pane.");
            }
            finally
            {
                window.Close();
                await workspace.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task TerminalCompletion_ListsOnlyShellDirectoryAndQuotesPathSuffix()
    {
        var host = await _service.CreateAsync(CreateHost("Paths", "192.0.2.40"));
        var channel = new FakeSshTerminalChannel("\u001b]7;file://example.test/work\a\u001b]133;A\a$ \u001b]133;B\a");
        var factory = new UiSshConnectionFactory();
        factory.EnqueueConnection(new FakeSshSessionConnection(channel));
        var files = new UiSftpDirectorySession { WorkingDirectory = "/home/example" };
        files.SetEntries("/home/example");
        files.SetEntries("/work",
            new FileEntry("/work/report good.txt", "report good.txt", FileEntryKind.File, 0, null),
            new FileEntry("/work/report\nbad.txt", "report\nbad.txt", FileEntryKind.File, 0, null));
        var filesFactory = new UiSftpConnectionFactory();
        filesFactory.EnqueueSession(files);

        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var workspace = new WorkspaceViewModel(_service, factory, filesFactory: filesFactory);
            try
            {
                await workspace.ConnectHostAsync(host);
                var session = (SshSessionTabViewModel)workspace.SelectedSession!;
                var pane = session.Panes[0];
                await session.Files!.EnsureOpenAsync(session.Generation);
                await WaitUntilAsync(() => pane.CanCompleteInput && session.Files?.Pane.IsReady == true,
                    "The primary prompt or SFTP session was unavailable.");
                pane.TrackCompletionText("cat rep");
                var paths = await pane.GetPathCompletionsAsync(explicitlyRequested: true, CancellationToken.None);

                Assert.AreEqual("/work", files.ListedPaths.Last());
                Assert.AreEqual(1, paths.Count);
                Assert.AreEqual("report good.txt", paths[0].DisplayText);
                Assert.AreEqual("'ort good.txt'", paths[0].InsertText);

                var readGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                files.ListGatePath = "/work";
                files.ListGate = readGate;
                var numberOfReads = files.ListedPaths.Count;
                var pending = pane.GetPathCompletionsAsync(explicitlyRequested: true, CancellationToken.None);
                try
                {
                    await WaitUntilAsync(() => files.ListedPaths.Count > numberOfReads,
                        "The SFTP request did not reach the current shell directory.");
                    pane.TrackCompletionText("x");
                    var backspace = new KeyInput(TerminalKey.Backspace, KeyAction.Press, KeyMods.None);
                    pane.TrackCompletionKey(in backspace);
                }
                finally
                {
                    readGate.TrySetResult();
                }

                Assert.AreEqual(0, (await pending).Count);
            }
            finally
            {
                await workspace.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task TerminalCompletion_RedrawnPathAfterNativeTabDoesNotStartANewCommand()
    {
        const string prompt = "\u001b]133;A\a$ \u001b]133;B\a";
        var host = await _service.CreateAsync(CreateHost("Shell completion", "[REDACTED]"));
        var channel = new FakeSshTerminalChannel(prompt);
        var factory = new UiSshConnectionFactory();
        factory.EnqueueConnection(new FakeSshSessionConnection(channel));

        await RunUiAsync(async () =>
        {
            await using var workspace = new WorkspaceViewModel(_service, factory);
            await workspace.ConnectHostAsync(host);
            var pane = workspace.SelectedSession!.Panes[0];
            await WaitUntilAsync(() => pane.CanCompleteInput, "No primary prompt.");
            pane.TrackCompletionText("cp dsh-");
            var tab = new KeyInput(TerminalKey.Tab, KeyAction.Press, KeyMods.None);
            pane.TrackCompletionKey(in tab);
            channel.EmitOutput("cp dsh-\r\ndsh-config  dsh-data\r\n" + prompt + "cp dsh-");
            await WaitUntilAsync(() => pane.Snapshot!.Cursor.Column == "$ cp dsh-".Length,
                "The shell did not redraw the partial command.");

            Assert.AreEqual(0, pane.GetCompletions().Count);
            pane.TrackCompletionText("c");
            Assert.AreEqual(0, pane.GetCompletions().Count);

            channel.EmitOutput("c^C\r\n" + prompt);
            await WaitUntilAsync(() => pane.CanCompleteInput, "No new prompt after interrupt.");
            pane.TrackCompletionText("c");
            Assert.IsTrue(pane.GetCompletions().Any(item => item.DisplayText == "cat"));
        });
    }

    [TestMethod]
    [DataRow("cd ", true)]
    [DataRow("cp -r source.txt ", false)]
    [DataRow("vi ", false)]
    [DataRow("vim ", false)]
    [DataRow("nano ", false)]
    [DataRow("sudo mv ", false, true)]
    public async Task TerminalCompletion_TabOnDirectoryShowsItsChildren(
        string command, bool directoriesOnly, bool earlyTab = false)
    {
        var host = await _service.CreateAsync(CreateHost("Nested completion", "[REDACTED]"));
        var channel = new FakeSshTerminalChannel("\u001b]7;file:///work\a\u001b]133;A\a$ \u001b]133;B\a");
        var factory = new UiSshConnectionFactory();
        var name = earlyTab ? "dsh-config John's" : "dsh-config";
        var directory = "/work/" + name;
        var inserted = earlyTab ? "dsh-c'onfig John'\\''s'/" : "dsh-config/";
        UiSftpDirectorySession CreateFiles()
        {
            var files = new UiSftpDirectorySession { WorkingDirectory = "/work" };
            files.SetEntries("/work",
                new FileEntry(directory, name, FileEntryKind.Directory, 0, null),
                new FileEntry("/work/dsh-data", "dsh-data", FileEntryKind.Directory, 0, null));
            files.SetEntries(directory,
                new FileEntry(directory + "/logs", "logs", FileEntryKind.Directory, 0, null),
                new FileEntry(directory + "/local.txt", "local.txt", FileEntryKind.File, 0, null));
            return files;
        }

        var shared = new SharedSftpConnection(channel, CreateFiles);
        factory.EnqueueConnection(shared);
        var filesFactory = new UiSftpConnectionFactory();
        filesFactory.EnqueueSession(CreateFiles());

        await RunUiAsync(async () =>
        {
            UseTestTheme();
            await using var workspace = new WorkspaceViewModel(_service, factory, filesFactory: filesFactory);
            await workspace.ConnectHostAsync(host);
            var session = (SshSessionTabViewModel)workspace.SelectedSession!;
            var pane = session.Panes[0];
            if (!earlyTab)
            {
                await session.Files!.EnsureOpenAsync(session.Generation);
            }

            var view = new SshTerminalPaneView { DataContext = pane };
            var window = new Window { Width = 800, Height = 600, Content = view };
            try
            {
                window.Show();
                var terminal = FindTerminalView(window);
                terminal.Focus();
                await WaitUntilAsync(() => pane.CanCompleteInput && terminal.IsFocused, "No primary prompt.");
                var rows = view.FindControl<StackPanel>("CompletionRows")!;
                string[] Names() => rows.Children.OfType<Arc.Button>()
                    .Select(row => AutomationProperties.GetName(row)!.TrimEnd()).ToArray();

                var before = channel.Writes.Count;
                window.KeyTextInput(command + "dsh-");
                window.KeyTextInput("c");
                if (!earlyTab)
                {
                    await WaitUntilAsync(() => Names().Contains(name + "/"), "Missing path candidate.");
                    CollectionAssert.AreEqual(new[] { name + "/" }, Names());
                }

                window.KeyPress(Key.Tab, RawInputModifiers.None, PhysicalKey.Tab, string.Empty);
                window.KeyRelease(Key.Tab, RawInputModifiers.None, PhysicalKey.Tab, string.Empty);
                await WaitUntilAsync(() => channel.Writes.Count >= before + 3, "Missing insert after Tab.");
                channel.EmitOutput(command + inserted);
                await WaitUntilAsync(() => Names().Contains("logs/"), "Missing child directory after Tab.");
                CollectionAssert.AreEqual(directoriesOnly ? new[] { "logs/" } : new[] { "local.txt", "logs/" }, Names());
                Assert.AreEqual(command + inserted,
                    Encoding.UTF8.GetString(channel.Writes.Skip(before).SelectMany(bytes => bytes).ToArray()));
                Assert.AreEqual(earlyTab ? 0 : 1, filesFactory.ConnectCount);
                Assert.AreEqual(earlyTab ? 2 : 0, shared.Sessions.Count);
                Assert.IsTrue(shared.Sessions.All(session => session.IsDisposed));

                if (!directoriesOnly)
                {
                    window.KeyPress(Key.Tab, RawInputModifiers.None, PhysicalKey.Tab, string.Empty);
                    window.KeyRelease(Key.Tab, RawInputModifiers.None, PhysicalKey.Tab, string.Empty);
                    await WaitUntilAsync(() => channel.Writes.Count >= before + 4, "Missing file insert.");
                    Assert.AreEqual("local.txt", Encoding.UTF8.GetString(channel.Writes.Last()));
                    Assert.AreEqual(0, rows.Children.Count);
                }
            }
            finally
            {
                window.Close();
            }
        });
    }

    [TestMethod]
    public async Task TerminalCompletion_CdAutomaticallyListsOnlyDirectories()
    {
        var host = await _service.CreateAsync(CreateHost("Directory completion", "192.0.2.40"));
        var channel = new FakeSshTerminalChannel(
            "\u001b]7;file://example.test/work\a\u001b]133;A\a$ \u001b]133;B\a");
        var factory = new UiSshConnectionFactory();
        factory.EnqueueConnection(new FakeSshSessionConnection(channel));
        var files = new UiSftpDirectorySession { WorkingDirectory = "/home/example" };
        files.SetEntries("/home/example");
        files.SetEntries("/work",
            new FileEntry("/work/folder", "folder", FileEntryKind.Directory, 0, null),
            new FileEntry("/work/foo.txt", "foo.txt", FileEntryKind.File, 0, null),
            new FileEntry("/work/foobar", "foobar", FileEntryKind.Directory, 0, null));
        var filesFactory = new UiSftpConnectionFactory();
        filesFactory.EnqueueSession(files);

        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var workspace = new WorkspaceViewModel(_service, factory, filesFactory: filesFactory);
            try
            {
                await workspace.ConnectHostAsync(host);
                var session = (SshSessionTabViewModel)workspace.SelectedSession!;
                var pane = session.Panes[0];
                await session.Files!.EnsureOpenAsync(session.Generation);
                await WaitUntilAsync(() => pane.CanCompleteInput && session.Files?.Pane.IsReady == true,
                    "The primary prompt or SFTP session was unavailable.");

                pane.TrackCompletionText("cd ");
                var currentDirectory = await pane.GetPathCompletionsAsync(
                    explicitlyRequested: false, CancellationToken.None);
                CollectionAssert.AreEqual(
                    new[] { "folder/", "foobar/" },
                    currentDirectory.Select(candidate => candidate.DisplayText).ToArray());

                pane.TrackCompletionText("fo");
                var partialDirectory = await pane.GetPathCompletionsAsync(
                    explicitlyRequested: false, CancellationToken.None);
                CollectionAssert.AreEqual(
                    new[] { "folder/", "foobar/" },
                    partialDirectory.Select(candidate => candidate.DisplayText).ToArray());
                Assert.AreEqual("lder/", partialDirectory[0].InsertText);
                Assert.AreEqual("obar/", partialDirectory[1].InsertText);
                Assert.AreEqual("/work", files.ListedPaths.Last());
            }
            finally
            {
                await workspace.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task TerminalCompletion_CdReusesDirectoryListingWhileTyping()
    {
        var host = await _service.CreateAsync(CreateHost("Directory cache", "[REDACTED]"));
        var channel = new FakeSshTerminalChannel(
            "\u001b]7;file://example.test/work\a\u001b]133;A\a$ \u001b]133;B\a");
        var factory = new UiSshConnectionFactory();
        factory.EnqueueConnection(new FakeSshSessionConnection(channel));
        var files = new UiSftpDirectorySession { WorkingDirectory = "/home/example" };
        files.SetEntries("/home/example");
        files.SetEntries("/work",
            new FileEntry("/work/folder", "folder", FileEntryKind.Directory, 0, null),
            new FileEntry("/work/foobar", "foobar", FileEntryKind.Directory, 0, null));
        var filesFactory = new UiSftpConnectionFactory();
        filesFactory.EnqueueSession(files);

        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var workspace = new WorkspaceViewModel(_service, factory, filesFactory: filesFactory);
            try
            {
                await workspace.ConnectHostAsync(host);
                var session = (SshSessionTabViewModel)workspace.SelectedSession!;
                var pane = session.Panes[0];
                await session.Files!.EnsureOpenAsync(session.Generation);
                await WaitUntilAsync(() => pane.CanCompleteInput && session.Files?.Pane.IsReady == true,
                    "The primary prompt or SFTP session was unavailable.");

                pane.TrackCompletionText("cd ");
                var currentDirectory = await pane.GetPathCompletionsAsync(
                    explicitlyRequested: false, CancellationToken.None);
                var reads = files.ListedPaths.Count;
                var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                files.ListGatePath = "/work";
                files.ListGate = gate;

                pane.TrackCompletionText("fo");
                var partialDirectoryTask = pane.GetPathCompletionsAsync(
                    explicitlyRequested: false, CancellationToken.None);
                Assert.IsTrue(
                    partialDirectoryTask.IsCompletedSuccessfully,
                    "Typing inside the cached directory waited for another SFTP request.");
                var partialDirectory = await partialDirectoryTask;

                CollectionAssert.AreEqual(
                    new[] { "folder/", "foobar/" },
                    currentDirectory.Select(candidate => candidate.DisplayText).ToArray());
                CollectionAssert.AreEqual(
                    new[] { "folder/", "foobar/" },
                    partialDirectory.Select(candidate => candidate.DisplayText).ToArray());
                Assert.AreEqual("lder/", partialDirectory[0].InsertText);
                Assert.AreEqual("obar/", partialDirectory[1].InsertText);
                Assert.AreEqual(reads, files.ListedPaths.Count);
            }
            finally
            {
                files.ListGate?.TrySetResult();
                await workspace.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task TerminalCompletion_CdCancellationKeepsSharedDirectoryRequest()
    {
        var host = await _service.CreateAsync(CreateHost("Directory coalescing", "[REDACTED]"));
        var channel = new FakeSshTerminalChannel(
            "\u001b]7;file://example.test/work\a\u001b]133;A\a$ \u001b]133;B\a");
        var factory = new UiSshConnectionFactory();
        factory.EnqueueConnection(new FakeSshSessionConnection(channel));
        var files = new UiSftpDirectorySession { WorkingDirectory = "/home/example" };
        files.SetEntries("/home/example");
        files.SetEntries("/work",
            new FileEntry("/work/folder", "folder", FileEntryKind.Directory, 0, null));
        var filesFactory = new UiSftpConnectionFactory();
        filesFactory.EnqueueSession(files);

        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var workspace = new WorkspaceViewModel(_service, factory, filesFactory: filesFactory);
            try
            {
                await workspace.ConnectHostAsync(host);
                var session = (SshSessionTabViewModel)workspace.SelectedSession!;
                var pane = session.Panes[0];
                await session.Files!.EnsureOpenAsync(session.Generation);
                await WaitUntilAsync(() => pane.CanCompleteInput && session.Files?.Pane.IsReady == true,
                    "The primary prompt or SFTP session was unavailable.");

                pane.TrackCompletionText("cd ");
                var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                files.ListGatePath = "/work";
                files.ListGate = gate;
                var reads = files.ListedPaths.Count;
                using var cancellation = new CancellationTokenSource();
                var canceled = pane.GetPathCompletionsAsync(
                    explicitlyRequested: false, cancellation.Token);
                await WaitUntilAsync(
                    () => files.ListedPaths.Count > reads,
                    "The shared SFTP directory request did not start.");
                var joined = pane.GetPathCompletionsAsync(
                    explicitlyRequested: false, CancellationToken.None);

                cancellation.Cancel();
                try
                {
                    await canceled;
                    Assert.Fail("Canceling the caller did not stop its completion request.");
                }
                catch (OperationCanceledException)
                {
                }

                Assert.IsFalse(joined.IsCompleted);

                gate.SetResult();
                var paths = await joined;

                Assert.AreEqual(1, paths.Count);
                Assert.AreEqual("folder/", paths[0].DisplayText);
                Assert.AreEqual(reads + 1, files.ListedPaths.Count);
            }
            finally
            {
                files.ListGate?.TrySetResult();
                await workspace.DisposeAsync();
            }
        });
    }

    [TestMethod]
    [DataRow(true, false)]
    [DataRow(true, true)]
    [DataRow(false, false)]
    public async Task CompletionTranslation_UpdatesVisibleDescriptionOrShowsFailure(
        bool succeeds,
        bool dark)
    {
        var host = await _service.CreateAsync(CreateHost("Completion translation", "192.0.2.40"));
        var factory = new UiSshConnectionFactory();
        factory.EnqueueConnection(new FakeSshSessionConnection(
            new FakeSshTerminalChannel("\u001b]133;A\a$ \u001b]133;B\a")));

        await RunUiAsync(async () =>
        {
            if (succeeds)
            {
                UseScreenshotTheme();
            }
            else
            {
                UseTestTheme();
            }

            var database = Path.Combine(_testDirectory, "remote.db");
            using var store = new SqliteHostStore(database);
            using var secrets = new UiMemorySecretStore();
            using var models = new AiModelCatalogClient();
            var redactor = new SensitiveTextRedactor();
            var settings = new AiSettingsService(database, secrets, models, redactor);
            var chat = new AiChatService(settings, new SelectionTranslationStreamer(), redactor, new ConversationAliasRegistry());
            var responseGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var handler = new CompletionTranslationHandler(succeeds, responseGate.Task);
            using var translations = new PublicDescriptionTranslationService(store, chat, settings, handler);
            var appearance = new AppearanceSettingsViewModel(new AppearanceSettingsStore(
                Path.Combine(_testDirectory, "translation-appearance.json")));
            appearance.TranslatePublicDescriptionsDraft = true;
            await appearance.SaveCommand.ExecuteAsync(null);
            if (succeeds)
            {
                Palette.Apply(dark);
            }

            var workspace = new WorkspaceViewModel(_service, factory, appearanceSettings: appearance)
            {
                PublicTranslations = translations
            };
            var window = new WorkspaceWindow(workspace) { Width = 1200, Height = 800 };
            try
            {
                window.Show();
                await workspace.ConnectHostAsync(host);
                await WaitUntilAsync(
                    () => workspace.SelectedSession?.ActivePane?.CanCompleteInput == true &&
                          window.GetVisualDescendants().OfType<TerminalView>().Any(terminal => terminal.IsFocused),
                    "The completion terminal did not receive focus and a prompt marker.");

                window.KeyTextInput("docker pu");
                var completionRows = FindNamed<StackPanel>(window, "CompletionRows");
                await WaitUntilAsync(
                    () => completionRows.Children.Count == 1 &&
                          completionRows.Children[0].Bounds.Height > 0,
                    "The Docker pull completion row did not render.");
                var description = completionRows.Children[0]
                    .GetVisualDescendants()
                    .OfType<TextBlock>()
                    .Single(text => text.Text == "Download an image.");
                var status = FindNamed<TextBlock>(window, "CompletionTranslationStatus");
                Assert.IsTrue(description.IsVisible);
                Assert.AreEqual("Download an image.", description.Text);
                await WaitUntilAsync(() => handler.Request is not null, "The public description was not requested.");
                Assert.AreEqual(
                    "?q=Download%20an%20image.&langpair=en%7Czh-CN&mt=1",
                    handler.Request.Query);
                responseGate.TrySetResult();

                if (succeeds)
                {
                    await WaitUntilAsync(
                        () => description.Text == "下载镜像。",
                        "The translated description did not replace the visible English text.");
                    Assert.IsFalse(status.IsVisible);
                    Assert.AreEqual(dark, Palette.IsDark);
                    await WaitUntilAsync(
                        () => Math.Abs(window.ClientSize.Width - 1200) < 0.5 &&
                              Math.Abs(window.ClientSize.Height - 800) < 0.5,
                        "The completion translation capture did not reach 1200x800.");
                    CaptureCurrentRequestScreenshot(
                        window,
                        $"ssh-assistance-completion-translation-{(dark ? "dark" : "light")}-1200x800.png",
                        1200,
                        800);
                }
                else
                {
                    await WaitUntilAsync(() => status.IsVisible, "The unavailable status did not render.");
                    Assert.AreEqual("Download an image.", description.Text);
                    Assert.IsTrue(status.Text!.Contains("MyMemory", StringComparison.Ordinal));
                }
            }
            finally
            {
                responseGate.TrySetResult();
                window.Close();
                await workspace.DisposeAsync();
            }
        });
    }

    private sealed class CompletionTranslationHandler(bool succeeds, Task responseGate) : HttpMessageHandler
    {
        public Uri? Request { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Request = request.RequestUri;
            await responseGate.WaitAsync(cancellationToken);
            return succeeds
                ? new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"responseStatus":200,"responseData":{"translatedText":"下载镜像。"}}""")
                }
                : new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        }
    }

    [TestMethod]
    public async Task SelectionTranslation_ReviewsEditsAndDiscardsSelectionFromAnotherRevision()
    {
        var host = await _service.CreateAsync(CreateHost("Translation", "192.0.2.40"));
        var factory = new UiSshConnectionFactory();
        factory.EnqueueConnection(new FakeSshSessionConnection(new FakeSshTerminalChannel("Host 192.0.2.40 is ready")));

        await RunUiAsync(async () =>
        {
            UseTestTheme();
            using var secrets = new UiMemorySecretStore();
            using var models = new AiModelCatalogClient();
            var redactor = new SensitiveTextRedactor();
            var settings = new AiSettingsService(Path.Combine(_testDirectory, "remote.db"), secrets, models, redactor);
            using var key = SecretMaterial.FromString(string.Join('-', "selection", "test", "key"));
            await settings.SaveAsync("https://ai.example.test/v1", "translation-test", AiProtocol.OpenAiChatCompletions,
                AiKeyChange.Replace, key);
            var streamer = new SelectionTranslationStreamer();
            var chat = new AiChatService(settings, streamer, redactor, new ConversationAliasRegistry());
            var workspace = new WorkspaceViewModel(_service, factory, aiChatService: chat);
            var window = new WorkspaceWindow(workspace) { Width = 1200, Height = 800 };
            try
            {
                window.Show();
                await workspace.ConnectHostAsync(host);
                var session = (SshSessionTabViewModel)workspace.SelectedSession!;
                var pane = session.Panes[0];
                await WaitUntilAsync(() => pane.Snapshot is { Rows.Length: > 0 } snapshot &&
                    RowText(snapshot.Rows[0]).StartsWith("Host 192.0.2.40 is ready", StringComparison.Ordinal),
                    "The SSH selection text did not render.");

                pane.SelectText(new ViewportPoint(0, 0), new ViewportPoint(22, 0));
                await workspace.TranslateTerminalSelectionAsync(pane);
                await WaitUntilAsync(() => workspace.Assistant.HasTranslationReview,
                    "The selected text did not reach the translation review.");
                var preview = workspace.Assistant.TranslationText!;
                Assert.IsTrue(preview.Contains("REMOTE_", StringComparison.Ordinal));
                Assert.AreEqual(0, streamer.Requests.Count);

                workspace.Assistant.TranslationText = $"{preview}\npassword=private-value";
                await workspace.Assistant.ConfirmSelectionTranslationCommand.ExecuteAsync(null);
                Assert.AreEqual(0, streamer.Requests.Count);
                Assert.IsTrue(workspace.Assistant.HasTranslationReview);
                var sanitized = workspace.Assistant.TranslationText!;
                Assert.IsFalse(sanitized.Contains("private-value", StringComparison.Ordinal));

                await workspace.Assistant.ConfirmSelectionTranslationCommand.ExecuteAsync(null);
                Assert.AreEqual(1, streamer.Requests.Count);
                Assert.AreEqual(sanitized, streamer.Requests.Single().Messages.Single().Content);
                Assert.AreEqual("主机已就绪。", workspace.Assistant.Messages[^1].Text);

                await workspace.TranslateTerminalSelectionAsync(pane);
                Assert.IsTrue(workspace.Assistant.HasTranslationReview);
                pane.ClearSelection();
                await workspace.Assistant.ConfirmSelectionTranslationCommand.ExecuteAsync(null);
                Assert.IsFalse(workspace.Assistant.HasTranslationReview);
                Assert.AreEqual(1, streamer.Requests.Count);
            }
            finally
            {
                window.Close();
                await workspace.DisposeAsync();
            }
        });
    }

    private sealed class SelectionTranslationStreamer : IAiChatStreamer
    {
        internal List<AiRequest> Requests { get; } = [];

        internal string Reply { get; init; } = "主机已就绪。";

        public async IAsyncEnumerable<string> StreamAsync(
            AiRequest request, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            Requests.Add(request);
            yield return Reply;
        }
    }

    private sealed class GatedInlineStreamer : IAiChatStreamer
    {
        internal List<AiRequest> Requests { get; } = [];

        internal TaskCompletionSource FirstStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TaskCompletionSource ReleaseFirst { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async IAsyncEnumerable<string> StreamAsync(
            AiRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Requests.Add(request);
            if (Requests.Count == 1)
            {
                FirstStarted.TrySetResult();
                await ReleaseFirst.Task.ConfigureAwait(false);
                yield return "tus";
                yield break;
            }

            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task TerminalHistory_ShowsScrollbarOnOverflowAndTracksWheelAndDrag(bool holdSelection, bool extend)
    {
        var host = await _service.CreateAsync(CreateHost("History", "127.0.0.1"));
        var channel = new FakeSshTerminalChannel("first");
        var factory = new UiSshConnectionFactory();
        factory.EnqueueConnection(new FakeSshSessionConnection(channel));

        await RunUiAsync(async () =>
        {
            UseTestTheme();
            await using var workspace = new WorkspaceViewModel(_service, factory);
            var window = new WorkspaceWindow(workspace) { Width = 1200, Height = 800 };
            try
            {
                window.Show();
                await workspace.ConnectHostAsync(host);
                var pane = ((SshSessionTabViewModel)workspace.SelectedSession!).Panes[0];
                var terminal = FindTerminalView(window);
                var scroll = window.GetVisualDescendants().OfType<Arc.ScrollArea>()
                    .Single(area => area.Name == "HistoryScroll");
                await WaitUntilAsync(() => terminal.IsFocused && pane.Snapshot is { } frame &&
                    RowText(frame.Rows[0]).StartsWith("first", StringComparison.Ordinal), "No terminal output.");
                var rows = pane.Snapshot!.Rows.Length;
                channel.EmitOutput(string.Concat(Enumerable.Repeat("\r\nline", rows - 1)));
                await WaitUntilAsync(() => pane.Snapshot!.Cursor.Row == rows - 1, "Page did not fill.");
                Assert.IsFalse(scroll.IsVisible);

                channel.EmitOutput("\r\nextra");
                await WaitUntilAsync(() => scroll.IsEffectivelyVisible && scroll.Offset.Y > 0,
                    "The first history row should reveal the scrollbar.");
                channel.EmitOutput(string.Concat(Enumerable.Range(0, rows).Select(i => $"\r\nmore{i:D2}")));
                await WaitUntilAsync(() => scroll.Offset.Y >= scroll.Viewport.Height &&
                    scroll.Offset.Y == scroll.Extent.Height - scroll.Viewport.Height, "Not at bottom.");
                var startCell = terminal.TranslatePoint(terminal.CellBounds(0, 1, 1).Center, window)!.Value;
                var endCell = terminal.TranslatePoint(terminal.CellBounds(5, 2, 1).Center, window)!.Value;
                window.MouseDown(startCell, Avalonia.Input.MouseButton.Left);
                window.MouseMove(endCell, RawInputModifiers.LeftMouseButton);
                if (!holdSelection)
                {
                    window.MouseUp(endCell, Avalonia.Input.MouseButton.Left);
                }
                var selected = "more01\nmore02";
                Assert.AreEqual(selected, pane.GetSelectedText());
                window.MouseWheel(endCell, new Vector(0, 1),
                    holdSelection ? RawInputModifiers.LeftMouseButton : RawInputModifiers.None);
                await WaitUntilAsync(() => pane.IsViewingHistory &&
                    scroll.Offset.Y < scroll.Extent.Height - scroll.Viewport.Height, "Wheel did not move the thumb.");
                if (extend)
                {
                    endCell = terminal.TranslatePoint(terminal.CellBounds(5, 6, 1).Center, window)!.Value;
                    window.MouseMove(endCell, RawInputModifiers.LeftMouseButton);
                    selected += "\nmore03";
                }
                if (holdSelection)
                {
                    window.MouseUp(endCell, Avalonia.Input.MouseButton.Left);
                }
                Assert.AreEqual(selected, pane.GetSelectedText());
                Assert.AreEqual(4, pane.Snapshot!.Selection[0].Row);
                Assert.AreEqual(extend ? 6 : 5, pane.Snapshot.Selection[^1].Row);

                var start = scroll.TranslatePoint(new Point(5, scroll.Bounds.Height * 0.7), window)!.Value;
                var top = scroll.TranslatePoint(new Point(5, 1), window)!.Value;
                window.MouseDown(start, Avalonia.Input.MouseButton.Left);
                window.MouseMove(top, RawInputModifiers.LeftMouseButton);
                window.MouseUp(top, Avalonia.Input.MouseButton.Left);
                await WaitUntilAsync(() => pane.Snapshot!.Scrollbar.Offset == 0, "Dragging did not reach history start.");
                StringAssert.StartsWith(RowText(pane.Snapshot!.Rows[0]), "first");
                Assert.AreEqual(selected, pane.GetSelectedText());
                Assert.IsEmpty(pane.Snapshot.Selection);
                await WaitUntilAsync(() => terminal.IsFocused, "Dragging lost keyboard focus.");
                window.KeyPress(Key.LeftAlt, RawInputModifiers.Alt, PhysicalKey.AltLeft, string.Empty);
                Assert.AreEqual(0L, pane.Snapshot!.Scrollbar.Offset);
                window.KeyRelease(Key.LeftAlt, RawInputModifiers.None, PhysicalKey.AltLeft, string.Empty);
                Assert.AreEqual(selected, pane.GetSelectedText());
                var clipboard = TopLevel.GetTopLevel(window)!.Clipboard!;
                await clipboard.SetTextAsync("before");
                window.KeyPress(Key.C, RawInputModifiers.Control, PhysicalKey.C, string.Empty);
                window.KeyRelease(Key.C, RawInputModifiers.Control, PhysicalKey.C, string.Empty);
                await WaitForClipboardTextAsync(clipboard, selected, "Scrolling changed the copied text.");

                window.KeyTextInput("x");
                await WaitUntilAsync(() => !pane.IsViewingHistory &&
                    scroll.Offset.Y == scroll.Extent.Height - scroll.Viewport.Height,
                    "Thumb did not return to bottom.");
                channel.EmitOutput("\u001b[?1049h");
                await WaitUntilAsync(() => !scroll.IsVisible, "Alternate screen showed shell history.");
                channel.EmitOutput("\u001b[?1049l");
                await WaitUntilAsync(() => scroll.IsVisible, "Shell history was not restored.");
            }
            finally
            {
                window.Close();
            }
        });
    }

    [TestMethod]
    public async Task TerminalInput_IgnoresPointerEventsWhileDisposedPaneIsStillVisible()
    {
        var host = await _service.CreateAsync(CreateHost("Closing", "192.0.2.20"));
        var channel = new FakeSshTerminalChannel("\u001b[?1000h\u001b[?1006hready");
        var factory = new UiSshConnectionFactory();
        factory.EnqueueConnection(new FakeSshSessionConnection(channel));

        await RunUiAsync(async () =>
        {
            UseTestTheme();
            await using var workspace = new WorkspaceViewModel(_service, factory);
            var window = new WorkspaceWindow(workspace) { Width = 1200, Height = 800 };
            try
            {
                window.Show();
                await workspace.ConnectHostAsync(host);
                var pane = ((SshSessionTabViewModel)workspace.SelectedSession!).Panes[0];
                await WaitUntilAsync(() => pane.IsMouseTracking, "Mouse reporting did not start.");
                var terminal = FindTerminalView(window);
                var point = terminal.TranslatePoint(terminal.CellBounds(2, 0, 1).Center, window)!.Value;
                var before = channel.Writes.Count;
                window.MouseWheel(point, new Vector(0, 1), RawInputModifiers.None);
                await WaitUntilAsync(() => channel.Writes.Count > before, "The terminal did not receive the wheel.");

                await pane.DisposeAsync();
                Assert.IsTrue(terminal.IsEffectivelyVisible);
                var after = channel.Writes.Count;
                window.MouseMove(point + new Vector(10, 0), RawInputModifiers.None);
                window.MouseWheel(point, new Vector(0, 1), RawInputModifiers.None);
                window.MouseDown(point, Avalonia.Input.MouseButton.Left);
                window.MouseUp(point, Avalonia.Input.MouseButton.Left);
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(after, channel.Writes.Count);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    public async Task DoubleClick_ConnectsHostAndSelectsTerminalFields(int viewIndex)
    {
        var host = await _service.CreateAsync(CreateHost("DoubleClick", "[REDACTED]"));
        var channel = new FakeSshTerminalChannel("c59285321c39   redis:latest   Up");
        var factory = new UiSshConnectionFactory();
        factory.EnqueueConnection(new FakeSshSessionConnection(channel));

        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var workspace = new WorkspaceViewModel(_service, factory);
            var window = new WorkspaceWindow(workspace) { Width = 1200, Height = 800 };
            void Click(Point point)
            {
                window.MouseDown(point, Avalonia.Input.MouseButton.Left);
                window.MouseUp(point, Avalonia.Input.MouseButton.Left);
            }

            try
            {
                window.Show();
                await WaitUntilAsync(() => workspace.HostLibrary.Hosts.Count == 1, "Host did not load.");
                workspace.HostLibrary.ViewIndex = viewIndex;
                Dispatcher.UIThread.RunJobs();
                var name = window.GetVisualDescendants().OfType<TextBlock>()
                    .First(text => text.IsEffectivelyVisible && text.Text == host.Name &&
                                   text.DataContext is HostCardViewModel);
                var target = name.TranslatePoint(new Point(5, name.Bounds.Height / 2), window)!.Value;
                Click(target);
                Assert.IsNull(workspace.SelectedSession);
                Click(target);
                await WaitUntilAsync(() => workspace.SelectedSession is SshSessionTabViewModel,
                    "Double click did not open the SSH session.");
                var pane = ((SshSessionTabViewModel)workspace.SelectedSession!).Panes[0];
                await WaitUntilAsync(() => pane.Snapshot is { Rows.Length: > 0 } frame &&
                    RowText(frame.Rows[0]).Contains("redis:latest"), "Terminal output did not load.");
                var terminal = FindTerminalView(window);
                foreach (var (column, expected) in new[] { (4, "c59285321c39"), (20, "redis:latest") })
                {
                    var point = terminal.TranslatePoint(terminal.CellBounds(column, 0, 1).Center, window)!.Value;
                    Click(point);
                    Click(point);
                    Assert.AreEqual(expected, pane.GetSelectedText());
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
    public async Task TerminalSelection_WorksInsideWorkspaceScrollArea()
    {
        var host = await _service.CreateAsync(CreateHost("Selection", "[REDACTED]"));
        var channel = new FakeSshTerminalChannel("\u001b[?2004hfirst\r\nsecond");
        var factory = new UiSshConnectionFactory();
        factory.EnqueueConnection(new FakeSshSessionConnection(channel));

        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var workspace = new WorkspaceViewModel(_service, factory);
            var window = new WorkspaceWindow(workspace) { Width = 1200, Height = 800 };
            try
            {
                window.Show();
                await workspace.ConnectHostAsync(host);
                var pane = ((SshSessionTabViewModel)workspace.SelectedSession!).Panes[0];
                await WaitUntilAsync(
                    () => pane.Snapshot is { Rows.Length: > 1 } snapshot &&
                          RowText(snapshot.Rows[1]).StartsWith("second", StringComparison.Ordinal),
                    "Terminal output did not display two rows.");

                var terminal = FindTerminalView(window);
                var start = terminal.CellBounds(0, 0, 1).Center;
                var end = terminal.CellBounds(5, 1, 1).Center;
                var startPoint = terminal.TranslatePoint(start, window)!.Value;
                var endPoint = terminal.TranslatePoint(end, window)!.Value;
                window.MouseDown(startPoint, Avalonia.Input.MouseButton.Left);
                window.MouseMove(endPoint, RawInputModifiers.LeftMouseButton);
                window.MouseUp(endPoint, Avalonia.Input.MouseButton.Left);

                Assert.AreEqual("first\nsecond", pane.GetSelectedText());
            }
            finally
            {
                window.Close();
                await workspace.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task TerminalSelection_ContinuesOutsideGridAndCopies()
    {
        var host = await _service.CreateAsync(CreateHost("Selection outside", "[REDACTED]"));
        var channel = new FakeSshTerminalChannel("\u001b[?2004hfirst\r\nsecond");
        var factory = new UiSshConnectionFactory();
        factory.EnqueueConnection(new FakeSshSessionConnection(channel));

        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var workspace = new WorkspaceViewModel(_service, factory);
            var window = new WorkspaceWindow(workspace) { Width = 1200, Height = 800 };
            try
            {
                window.Show();
                await workspace.ConnectHostAsync(host);
                var pane = ((SshSessionTabViewModel)workspace.SelectedSession!).Panes[0];
                await WaitUntilAsync(
                    () => pane.Snapshot is { Rows.Length: > 1 } snapshot &&
                          RowText(snapshot.Rows[1]).StartsWith("second", StringComparison.Ordinal),
                    "Terminal output did not display two rows.");

                var terminal = FindTerminalView(window);
                var start = terminal.CellBounds(5, 1, 1).Center;
                var outside = terminal.TranslatePoint(new Point(-8, -8), window)!.Value;
                window.MouseDown(
                    terminal.TranslatePoint(start, window)!.Value,
                    Avalonia.Input.MouseButton.Left);
                window.MouseMove(outside, RawInputModifiers.LeftMouseButton);
                window.MouseUp(outside, Avalonia.Input.MouseButton.Left);

                Assert.AreEqual("first\nsecond", pane.GetSelectedText());
                var clipboard = TopLevel.GetTopLevel(window)!.Clipboard!;
                await clipboard.SetTextAsync("before");
                window.KeyPress(Key.C, RawInputModifiers.Control, PhysicalKey.C, string.Empty);
                window.KeyRelease(Key.C, RawInputModifiers.Control, PhysicalKey.C, string.Empty);
                using var copied = await clipboard.TryGetDataAsync();
                Assert.AreEqual("first\nsecond", await copied!.TryGetTextAsync());
            }
            finally
            {
                window.Close();
                await workspace.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task TerminalSelection_RendersHighlightAndCopiesWithShortcutsAndRightClick()
    {
        var host = await _service.CreateAsync(CreateHost("Selection feedback", "[REDACTED]"));
        var channel = new FakeSshTerminalChannel("\u001b[?2004hfirst\r\nsecond");
        var factory = new UiSshConnectionFactory();
        factory.EnqueueConnection(new FakeSshSessionConnection(channel));

        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var workspace = new WorkspaceViewModel(_service, factory);
            var window = new WorkspaceWindow(workspace) { Width = 1000, Height = 700 };
            try
            {
                window.Show();
                await workspace.ConnectHostAsync(host);
                var pane = ((SshSessionTabViewModel)workspace.SelectedSession!).Panes[0];
                await WaitUntilAsync(
                    () => pane.Snapshot is { Rows.Length: > 1 } snapshot &&
                          RowText(snapshot.Rows[1]).StartsWith("second", StringComparison.Ordinal),
                    "Terminal output did not display two rows.");

                var terminal = FindTerminalView(window);
                var selectedCell = terminal.CellBounds(3, 0, 1);
                var selectedSample = new Rect(selectedCell.X + 1, selectedCell.Y + 1, 1, 1);
                var unselectedCell = terminal.CellBounds(12, 0, 1);
                var unselectedSample = new Rect(unselectedCell.X + 1, unselectedCell.Y + 1, 1, 1);
                var before = RenderedFrameSampler.Sample(terminal, selectedSample);
            Assert.AreEqual(byte.MaxValue, before.Alpha);

                var startPoint = terminal.TranslatePoint(
                    terminal.CellBounds(0, 0, 1).Center,
                    window)!.Value;
                var endPoint = terminal.TranslatePoint(
                    terminal.CellBounds(4, 0, 1).Center,
                    window)!.Value;
                window.MouseDown(startPoint, Avalonia.Input.MouseButton.Left);
                window.MouseMove(endPoint, RawInputModifiers.LeftMouseButton);
                window.MouseUp(endPoint, Avalonia.Input.MouseButton.Left);
                Dispatcher.UIThread.RunJobs();

                Assert.AreEqual("first", pane.GetSelectedText());
                Assert.IsTrue(terminal.IsFocused, "Dragging terminal text did not retain keyboard focus.");
                var after = RenderedFrameSampler.Sample(terminal, selectedSample);
            Assert.AreNotEqual(before, after, "Selected terminal cell was not highlighted.");
                var unselected = RenderedFrameSampler.Sample(terminal, unselectedSample);
            Assert.AreEqual(before, unselected, "Selection highlight leaked outside the selection.");

                var clipboard = TopLevel.GetTopLevel(window)!.Clipboard!;
                var writesBeforeCopy = channel.Writes.Count;
                await clipboard.SetTextAsync("before");
                window.KeyPress(Key.C, RawInputModifiers.Control, PhysicalKey.C, string.Empty);
                window.KeyRelease(Key.C, RawInputModifiers.Control, PhysicalKey.C, string.Empty);
                await WaitForClipboardTextAsync(clipboard, "first", "Ctrl+C did not copy the terminal selection.");
                Assert.AreEqual(writesBeforeCopy, channel.Writes.Count, "Ctrl+C sent input while copying.");

                Assert.IsTrue(string.IsNullOrEmpty(pane.GetSelectedText()));
                pane.SelectText(new(0, 0), new(4, 0));
                await clipboard.SetTextAsync("before");
                var menuPoint = terminal.TranslatePoint(
                    terminal.CellBounds(2, 0, 1).Center,
                    window)!.Value;
                window.MouseDown(menuPoint, Avalonia.Input.MouseButton.Right);
                window.MouseUp(menuPoint, Avalonia.Input.MouseButton.Right);
                await WaitForClipboardTextAsync(clipboard, "first", "Right click did not copy the terminal selection.");
                Assert.AreEqual(writesBeforeCopy, channel.Writes.Count, "Right click copy sent terminal input.");
                Assert.IsFalse(Arc.ContextMenu.GetMenu(terminal)!.IsOpen);
                Assert.IsTrue(terminal.IsFocused);
                window.MouseDown(menuPoint, Avalonia.Input.MouseButton.Right);
                window.MouseUp(menuPoint, Avalonia.Input.MouseButton.Right);
                await WaitUntilAsync(() => channel.Writes.Count > writesBeforeCopy, "Second right click did not paste.");
                StringAssert.Contains(Encoding.UTF8.GetString(channel.Writes.Last().ToArray()), "first");

                window.MouseDown(
                    menuPoint,
                    Avalonia.Input.MouseButton.Right,
                    RawInputModifiers.Shift);
                window.MouseUp(
                    menuPoint,
                    Avalonia.Input.MouseButton.Right,
                    RawInputModifiers.Shift);
                Dispatcher.UIThread.RunJobs();
                var menu = Arc.ContextMenu.GetMenu(terminal)!;
                Assert.IsTrue(menu.IsOpen, "Shift right-click did not open the terminal context menu.");
                menu.Close(false);
            }
            finally
            {
                window.Close();
                await workspace.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task TerminalClipboard_CopyAndPastePreservesHardLineBreak()
    {
        var host = await _service.CreateAsync(CreateHost("Clipboard", "192.0.2.40"));
        var channel = new FakeSshTerminalChannel("\u001b[?2004hfirst\r\nsecond");
        var factory = new UiSshConnectionFactory();
        factory.EnqueueConnection(new FakeSshSessionConnection(channel));

        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var workspace = new WorkspaceViewModel(_service, factory);
            var view = new SshTerminalPaneView();
            var window = new Window { Width = 800, Height = 600, Content = view };
            try
            {
                await workspace.ConnectHostAsync(host);
                var pane = ((SshSessionTabViewModel)workspace.SelectedSession!).Panes[0];
                view.DataContext = pane;
                window.Show();
                var terminal = FindTerminalView(window);
                terminal.Focus();
                await WaitUntilAsync(() => terminal.IsFocused && pane.Snapshot is { Rows.Length: > 1 } snapshot &&
                    RowText(snapshot.Rows[1]).StartsWith("second", StringComparison.Ordinal),
                    "Terminal output did not display two rows.");

                var start = terminal.CellBounds(0, 0, 1).Center;
                var end = terminal.CellBounds(5, 1, 1).Center;
                window.MouseDown(terminal.TranslatePoint(start, window)!.Value, Avalonia.Input.MouseButton.Left);
                window.MouseMove(terminal.TranslatePoint(end, window)!.Value, RawInputModifiers.LeftMouseButton);
                window.MouseUp(terminal.TranslatePoint(end, window)!.Value, Avalonia.Input.MouseButton.Left);
                Assert.AreEqual("first\nsecond", pane.GetSelectedText());

                var clipboard = TopLevel.GetTopLevel(window)!.Clipboard!;
                await clipboard.SetTextAsync("before");
                var beforeCopy = channel.Writes.Count;
                window.KeyPress(Key.C, RawInputModifiers.Control, PhysicalKey.C, string.Empty);
                window.KeyRelease(Key.C, RawInputModifiers.Control, PhysicalKey.C, string.Empty);
                using (var copied = await clipboard.TryGetDataAsync())
                {
                    Assert.AreEqual("first\nsecond", await copied!.TryGetTextAsync());
                }
                Assert.AreEqual(beforeCopy, channel.Writes.Count);
                pane.SelectText(new(0, 0), new(5, 1));
                await clipboard.SetTextAsync("before");
                var modifiers = RawInputModifiers.Control | RawInputModifiers.Shift;
                window.KeyPress(Key.C, modifiers, PhysicalKey.C, string.Empty);
                window.KeyRelease(Key.C, modifiers, PhysicalKey.C, string.Empty);
                using (var content = await clipboard.TryGetDataAsync())
                {
                    Assert.IsNotNull(content);
                    Assert.AreEqual("first\nsecond", await content.TryGetTextAsync());
                }

                var initialWrites = channel.Writes.Count;
                window.KeyPress(Key.V, modifiers, PhysicalKey.V, string.Empty);
                window.KeyRelease(Key.V, modifiers, PhysicalKey.V, string.Empty);
                await WaitUntilAsync(() => channel.Writes.Count > initialWrites, "Clipboard text did not reach the SSH pane.");
                Assert.AreEqual("\u001b[200~first\nsecond\u001b[201~",
                    Encoding.UTF8.GetString(channel.Writes.Skip(initialWrites).SelectMany(bytes => bytes).ToArray()));

                pane.ClearSelection();
                await clipboard.SetTextAsync("粘贴");
                initialWrites = channel.Writes.Count;
                window.KeyPress(Key.V, RawInputModifiers.Control, PhysicalKey.V, string.Empty);
                window.KeyRelease(Key.V, RawInputModifiers.Control, PhysicalKey.V, string.Empty);
                await WaitUntilAsync(() => channel.Writes.Count > initialWrites, "Ctrl+V did not paste.");
                var point = terminal.TranslatePoint(start, window)!.Value;
                window.MouseDown(point, Avalonia.Input.MouseButton.Right);
                window.MouseUp(point, Avalonia.Input.MouseButton.Right);
                await WaitUntilAsync(() => channel.Writes.Count > initialWrites + 1, "Right click did not paste.");
                Assert.IsFalse(Arc.ContextMenu.GetMenu(terminal)!.IsOpen);
                Assert.AreEqual("\u001b[200~粘贴\u001b[201~\u001b[200~粘贴\u001b[201~",
                    Encoding.UTF8.GetString(channel.Writes.Skip(initialWrites).SelectMany(bytes => bytes).ToArray()));

                initialWrites = channel.Writes.Count;
                window.KeyPress(Key.C, RawInputModifiers.Control, PhysicalKey.C, string.Empty);
                window.KeyRelease(Key.C, RawInputModifiers.Control, PhysicalKey.C, string.Empty);
                await WaitUntilAsync(() => channel.Writes.Count > initialWrites, "Interrupt was swallowed.");
                Assert.AreEqual("\u0003", Encoding.UTF8.GetString(channel.Writes.Last()));

                channel.EmitOutput("\u001b[?1049h\u001b[?1h\u001b[Hnano");
                await WaitUntilAsync(() => pane.IsAlternateScreenActive, "Alternate screen did not open.");
                initialWrites = channel.Writes.Count;
                await pane.Session.SendFocusAsync(pane, false);
                await pane.Session.SendFocusAsync(pane, true);
                Assert.AreEqual(initialWrites, channel.Writes.Count);
                window.MouseWheel(point, new Vector(0, -1), RawInputModifiers.None);
                await WaitUntilAsync(() => channel.Writes.Count > initialWrites, "Wheel did not reach nano.");
                Assert.AreEqual("\u001bOB\u001bOB\u001bOB", Encoding.UTF8.GetString(channel.Writes.Last()));
                channel.EmitOutput("\u001b[?1000h\u001b[?1006h");
                await WaitUntilAsync(() => pane.IsMouseTracking, "Mouse reporting did not start.");
                initialWrites = channel.Writes.Count;
                window.MouseWheel(point, new Vector(0, 1), RawInputModifiers.None);
                await WaitUntilAsync(() => channel.Writes.Count > initialWrites, "Wheel report was swallowed.");
                StringAssert.StartsWith(Encoding.UTF8.GetString(channel.Writes.Last()), "\u001b[<64;");
                initialWrites = channel.Writes.Count;
                var last = terminal.TranslatePoint(terminal.CellBounds(3, 0, 1).Center, window)!.Value;
                window.MouseDown(point, Avalonia.Input.MouseButton.Left, RawInputModifiers.Shift);
                window.MouseMove(last, RawInputModifiers.Shift | RawInputModifiers.LeftMouseButton);
                window.MouseUp(last, Avalonia.Input.MouseButton.Left, RawInputModifiers.Shift);
                Assert.AreEqual("nano", pane.GetSelectedText());
                Assert.AreEqual(initialWrites, channel.Writes.Count);
                channel.EmitOutput("\u001b[?1004h");
                await WaitUntilAsync(() => pane.EncodeFocus(true).Length != 0, "Focus tracking did not start.");
                Assert.AreEqual("\u001b[I", Encoding.UTF8.GetString(pane.EncodeFocus(true)));
            }
            finally
            {
                window.Close();
                await workspace.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task SameHost_OpensIndependentSessions()
    {
        var host = await _service.CreateAsync(
            CreateHost("Independent sessions", "192.0.2.40"));
        var factory = new UiSshConnectionFactory();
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
                await workspace.ConnectHostAsync(host);
                await workspace.ConnectHostAsync(host);

                Assert.AreEqual(2, factory.ConnectCount);
                Assert.AreEqual(2, workspace.Sessions.Count);
                Assert.AreNotEqual(
                    workspace.Sessions[0].SessionId,
                    workspace.Sessions[1].SessionId);
                Assert.AreSame(workspace.Sessions[1], workspace.SelectedSession);
                Assert.IsTrue(workspace.Sessions.All(session => session.IsConnected));
            }
            finally
            {
                await workspace.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task SplittingRightThenDown_BuildsThreePanesAndClosingLeafPromotesSibling()
    {
        var host = CreateHost("Split layout", "192.0.2.41");
        var firstChannel = new FakeSshTerminalChannel();
        var secondChannel = new FakeSshTerminalChannel();
        var thirdChannel = new FakeSshTerminalChannel();
        var factory = new UiSshConnectionFactory();
        factory.EnqueueConnection(
            new FakeSshSessionConnection(firstChannel, secondChannel, thirdChannel));

        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var session = new SshSessionTabViewModel(host, factory);
            try
            {
                await session.ConnectAsync();
                var firstPane = session.Panes.Single();

                await session.SplitRightCommand.ExecuteAsync(null);
                Assert.AreEqual(2, session.PaneCount);
                var secondPane = session.ActivePane;
                Assert.IsNotNull(secondPane);
                Assert.AreNotSame(firstPane, secondPane);

                await session.SplitDownCommand.ExecuteAsync(null);
                Assert.AreEqual(3, session.PaneCount);
                var thirdPane = session.ActivePane;
                Assert.IsNotNull(thirdPane);
                Assert.AreNotSame(secondPane, thirdPane);

                Assert.IsInstanceOfType(session.RootLayout, typeof(SessionSplitNode));
                var root = (SessionSplitNode)session.RootLayout;
                Assert.AreEqual(SessionSplitDirection.Right, root.Direction);
                Assert.IsInstanceOfType(root.Second, typeof(SessionSplitNode));
                var down = (SessionSplitNode)root.Second;
                Assert.AreEqual(SessionSplitDirection.Down, down.Direction);
                CollectionAssert.AreEquivalent(
                    new[] { firstPane, secondPane, thirdPane },
                    session.Panes.ToArray());

                await session.ClosePaneAsync(thirdPane);

                Assert.AreEqual(2, session.PaneCount);
                Assert.IsInstanceOfType(session.RootLayout, typeof(SessionSplitNode));
                root = (SessionSplitNode)session.RootLayout;
                Assert.AreEqual(SessionSplitDirection.Right, root.Direction);
                CollectionAssert.AreEquivalent(
                    new[] { firstPane, secondPane },
                    session.Panes.ToArray());
                Assert.IsTrue(thirdChannel.IsDisposed);
            }
            finally
            {
                await session.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task SwitchingTabs_DoesNotReconnectAndRoutesInputOnlyToSelectedSession()
    {
        var host = await _service.CreateAsync(
            CreateHost("Input routing", "192.0.2.42"));
        var firstChannel = new FakeSshTerminalChannel();
        var secondChannel = new FakeSshTerminalChannel();
        var factory = new UiSshConnectionFactory();
        factory.EnqueueConnection(new FakeSshSessionConnection(firstChannel));
        factory.EnqueueConnection(new FakeSshSessionConnection(secondChannel));

        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var workspace = new WorkspaceViewModel(_service, factory);
            try
            {
                await workspace.ConnectHostAsync(host);
                await workspace.ConnectHostAsync(host);
                var first = workspace.Sessions[0];
                var second = workspace.Sessions[1];
                Assert.AreSame(second, workspace.SelectedSession);

                var firstWritesBeforeInactiveInput = firstChannel.Writes.Count;
                await first.SendTextInputAsync(first.Panes[0], "inactive");
                Assert.AreEqual(
                    firstWritesBeforeInactiveInput,
                    firstChannel.Writes.Count);

                await second.SendTextInputAsync(second.Panes[0], "active");
                CollectionAssert.AreEqual(
                    Encoding.UTF8.GetBytes("active"),
                    secondChannel.Writes[^1]);

                workspace.SelectedSession = first;

                Assert.AreEqual(2, factory.ConnectCount);
                var firstWritesBeforeInput = firstChannel.Writes.Count;
                var secondWritesBeforeInactiveInput = secondChannel.Writes.Count;

                await first.SendTextInputAsync(first.Panes[0], "first");
                await second.SendTextInputAsync(second.Panes[0], "inactive again");

                Assert.AreEqual(firstWritesBeforeInput + 1, firstChannel.Writes.Count);
                CollectionAssert.AreEqual(
                    Encoding.UTF8.GetBytes("first"),
                    firstChannel.Writes[^1]);
                Assert.AreEqual(
                    secondWritesBeforeInactiveInput,
                    secondChannel.Writes.Count);
            }
            finally
            {
                await workspace.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task ResizeAndReconnect_UseLatestChannelsAndPreservePaneIdsAndLayout()
    {
        var host = CreateHost("Reconnect layout", "192.0.2.43");
        var initialFirst = new FakeSshTerminalChannel();
        var initialSecond = new FakeSshTerminalChannel();
        var replacementFirst = new FakeSshTerminalChannel();
        var replacementSecond = new FakeSshTerminalChannel();
        var factory = new UiSshConnectionFactory();
        factory.EnqueueConnection(
            new FakeSshSessionConnection(initialFirst, initialSecond));
        factory.EnqueueConnection(
            new FakeSshSessionConnection(replacementFirst, replacementSecond));

        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var session = new SshSessionTabViewModel(host, factory);
            try
            {
                await session.ConnectAsync();
                await session.SplitRightCommand.ExecuteAsync(null);
                var secondPane = session.ActivePane;
                Assert.IsNotNull(secondPane);
                secondPane.Resize(new TerminalSize(100, 40, 8, 16));
                Assert.AreEqual(
                    new PtySize(100, 40, 800, 640),
                    initialSecond.Resizes[^1]);

                var initialGeneration = session.Generation;
                var initialLayout = session.RootLayout;
                var paneIds = session.Panes
                    .Select(pane => pane.RuntimePaneId)
                    .ToArray();
                Assert.IsTrue(paneIds.All(id => id.HasValue));

                var runtime = GetRuntime(session);
                await runtime.DisconnectAsync();
                await WaitUntilAsync(
                    () => session.State == SshSessionState.Disconnected,
                    "The session did not enter the disconnected state.");

                await session.ReconnectCommand.ExecuteAsync(null);

                Assert.IsTrue(session.IsConnected);
                Assert.AreEqual(initialGeneration + 1, session.Generation);
                Assert.AreSame(initialLayout, session.RootLayout);
                CollectionAssert.AreEqual(
                    paneIds,
                    session.Panes.Select(pane => pane.RuntimePaneId).ToArray());
                Assert.IsTrue(initialFirst.IsDisposed);
                Assert.IsTrue(initialSecond.IsDisposed);
                Assert.IsFalse(replacementFirst.IsDisposed);
                Assert.IsFalse(replacementSecond.IsDisposed);
                Assert.AreEqual(
                    new PtySize(100, 40, 800, 640),
                    replacementSecond.Resizes[^1]);

                secondPane.Resize(new TerminalSize(90, 30, 8, 16));
                Assert.AreEqual(
                    new PtySize(90, 30, 720, 480),
                    replacementSecond.Resizes[^1]);
                Assert.IsFalse(
                    replacementFirst.Resizes.Contains(new PtySize(90, 30, 720, 480)));
            }
            finally
            {
                await session.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task PrivateKeyPassphrase_FileDockReusesTerminalPrompt()
    {
        var host = CreateHost("Key session", "192.0.2.45") with
        {
            PrivateKeyReference = "id_test",
            SshOptions = new SshOptions { AuthenticationMethod = SshAuthenticationMethod.PrivateKey }
        };
        var factory = new UiSshConnectionFactory();
        factory.Enqueue(async (currentHost, interaction, _, token) =>
        {
            using var secret = await interaction.RequestCredentialAsync(
                new SshCredentialRequest(currentHost, SshCredentialKind.PrivateKeyPassphrase), token);
            Assert.IsNotNull(secret);
            return new FakeSshSessionConnection(new FakeSshTerminalChannel());
        });
        var filesFactory = new UiSftpConnectionFactory();
        filesFactory.Enqueue(async (currentHost, interaction, token) =>
        {
            using var secret = await interaction.RequestCredentialAsync(
                new SshCredentialRequest(currentHost, SshCredentialKind.PrivateKeyPassphrase), token);
            Assert.AreEqual(new string('p', 24), secret?.CopyAsString());
            var directory = new UiSftpDirectorySession { WorkingDirectory = "/home/example" };
            directory.SetEntries("/home/example");
            return directory;
        });

        await RunUiAsync(async () =>
        {
            UseTestTheme();
            // The desktop records a successful login before the user opens the file dock.
            var latest = host with { Revision = 2, LastConnectedUtc = DateTimeOffset.UtcNow };
            await using var session = new SshSessionTabViewModel(host, factory, filesFactory: filesFactory,
                reloadHost: (_, _) => Task.FromResult<HostProfile?>(latest));
            var connect = session.ConnectAsync();
            await WaitUntilAsync(() => session.Interaction.IsCredentialDialogOpen, "Missing terminal prompt");
            session.Interaction.CredentialValue = new string('p', 24);
            session.Interaction.ConfirmCredentialCommand.Execute(null);
            await connect;
            await session.Files!.EnsureOpenAsync(session.Generation).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.IsTrue(session.Files.Pane.IsReady);
            Assert.IsFalse(session.Files.Pane.Interaction.IsCredentialDialogOpen);
            Assert.AreEqual(latest.Revision, filesFactory.LastHost?.Revision);

            var interaction = session.Files.Pane.Interaction;
            var changed = latest with { PrivateKeyReference = "different_key" };
            var next = interaction.RequestCredentialAsync(
                new SshCredentialRequest(changed, SshCredentialKind.PrivateKeyPassphrase), CancellationToken.None);
            await WaitUntilAsync(() => interaction.IsCredentialDialogOpen, "A different key reused the previous passphrase.");
            interaction.CancelCredentialCommand.Execute(null);
            Assert.IsNull(await next);
        });
    }

    [TestMethod]
    public async Task CredentialCancel_LeavesReconnectAvailableAndRetrySucceeds()
    {
        var host = CreateHost("Credential prompt", "192.0.2.44");
        var factory = new UiSshConnectionFactory();
        factory.Enqueue(async (currentHost, interaction, _, token) =>
        {
            using var secret = await interaction.RequestCredentialAsync(
                new SshCredentialRequest(currentHost, SshCredentialKind.Password),
                token);
            if (secret is null)
            {
                throw new HostConnectionException(
                    HostConnectionError.Authentication,
                    "Credential entry was canceled.");
            }

            return new FakeSshSessionConnection(new FakeSshTerminalChannel());
        });

        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var session = new SshSessionTabViewModel(host, factory);
            try
            {
                var connectTask = session.ConnectAsync();
                await WaitUntilAsync(
                    () => session.Interaction.IsCredentialDialogOpen,
                    "The credential dialog did not open.");

                Assert.IsTrue(session.Interaction.IsCredentialValueRequired);
                Assert.IsFalse(session.Interaction.ConfirmCredentialCommand.CanExecute(null));

                session.Interaction.CancelCredentialCommand.Execute(null);
                await connectTask.WaitAsync(TimeSpan.FromSeconds(5));

                Assert.AreEqual(SshSessionState.Failed, session.State);
                Assert.AreEqual(
                    Strings.Get("ConnectionAuthenticationFailed"),
                    session.StatusDescription);
                Assert.IsTrue(session.CanReconnect);
                Assert.IsFalse(session.Interaction.IsCredentialDialogOpen);
                Assert.AreEqual(string.Empty, session.Interaction.CredentialValue);

                factory.EnqueueConnection(
                    new FakeSshSessionConnection(new FakeSshTerminalChannel()));
                await session.ReconnectCommand.ExecuteAsync(null);

                Assert.IsTrue(session.IsConnected);
                Assert.AreEqual(2, factory.ConnectCount);
            }
            finally
            {
                await session.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task HostKeyReject_ReportsFailureAndChangedKeyCanBeApprovedOnRetry()
    {
        var host = CreateHost("Host key prompt", "192.0.2.45");
        var unknown = new HostKeyChallenge(
            NetworkEndpoint.Create(host.Address, host.Port),
            "ssh-ed25519",
            "SHA256:unknown",
            null,
            HostKeyTrustState.Unknown);
        var changed = unknown with
        {
            Sha256Fingerprint = "SHA256:changed",
            PreviousSha256Fingerprint = "SHA256:unknown",
            State = HostKeyTrustState.Changed
        };
        var factory = new UiSshConnectionFactory();
        factory.Enqueue(async (_, interaction, _, token) =>
        {
            var decision = await interaction.ApproveAsync(unknown, token);
            if (decision == HostKeyDecision.Reject)
            {
                throw new HostKeyRejectedException(unknown, "The host key was rejected.");
            }

            return new FakeSshSessionConnection(new FakeSshTerminalChannel());
        });

        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var session = new SshSessionTabViewModel(host, factory);
            try
            {
                var connectTask = session.ConnectAsync();
                await WaitUntilAsync(
                    () => session.Interaction.IsHostKeyDialogOpen,
                    "The host key dialog did not open.");

                Assert.AreEqual(unknown.Endpoint.Authority, session.Interaction.HostKeyEndpoint);
                Assert.AreEqual(unknown.Algorithm, session.Interaction.HostKeyAlgorithm);
                Assert.AreEqual(unknown.Sha256Fingerprint, session.Interaction.HostKeyFingerprint);
                Assert.AreEqual(
                    Strings.Get("TrustHostKey"),
                    session.Interaction.HostKeyActionLabel);
                Assert.IsTrue(session.Interaction.CanTrustHostKeyOnce);

                session.Interaction.RejectHostKeyCommand.Execute(null);
                await connectTask.WaitAsync(TimeSpan.FromSeconds(5));

                Assert.AreEqual(SshSessionState.Failed, session.State);
                Assert.AreEqual(
                    Strings.Get("ConnectionHostKeyRejected"),
                    session.StatusDescription);
                Assert.IsTrue(session.CanReconnect);

                factory.Enqueue(async (_, interaction, _, token) =>
                {
                    var decision = await interaction.ApproveAsync(changed, token);
                    if (decision != HostKeyDecision.Replace)
                    {
                        throw new HostKeyRejectedException(
                            changed,
                            "The changed host key was not replaced.");
                    }

                    return new FakeSshSessionConnection(new FakeSshTerminalChannel());
                });

                var reconnectTask = session.ReconnectCommand.ExecuteAsync(null);
                await WaitUntilAsync(
                    () => session.Interaction.IsHostKeyDialogOpen,
                    "The changed host key dialog did not open.");

                Assert.AreEqual(
                    Strings.Get("HostKeyChangedTitle"),
                    session.Interaction.HostKeyTitle);
                Assert.AreEqual(
                    changed.PreviousSha256Fingerprint,
                    session.Interaction.PreviousHostKeyFingerprint);
                Assert.AreEqual(
                    Strings.Get("ReplaceHostKey"),
                    session.Interaction.HostKeyActionLabel);
                Assert.IsFalse(session.Interaction.CanTrustHostKeyOnce);

                session.Interaction.ConfirmHostKeyCommand.Execute(null);
                await reconnectTask;

                Assert.IsTrue(session.IsConnected);
                Assert.AreEqual(2, factory.ConnectCount);
            }
            finally
            {
                await session.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task HostKeyUnknown_TrustOnceConnectsWithoutRemembering()
    {
        var host = CreateHost("One-time host key", "192.0.2.56");
        var unknown = new HostKeyChallenge(
            NetworkEndpoint.Create(host.Address, host.Port),
            "ssh-ed25519",
            "SHA256:one-time",
            null,
            HostKeyTrustState.Unknown);
        var decision = HostKeyDecision.Reject;
        var factory = new UiSshConnectionFactory();
        factory.Enqueue(async (_, interaction, _, token) =>
        {
            decision = await interaction.ApproveAsync(unknown, token);
            if (decision != HostKeyDecision.TrustOnce)
            {
                throw new HostKeyRejectedException(
                    unknown,
                    "The host key was not trusted for this connection.");
            }

            return new FakeSshSessionConnection(new FakeSshTerminalChannel());
        });

        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var session = new SshSessionTabViewModel(host, factory);
            try
            {
                var connectTask = session.ConnectAsync();
                await WaitUntilAsync(
                    () => session.Interaction.IsHostKeyDialogOpen,
                    "The one-time host key dialog did not open.");

                Assert.IsTrue(session.Interaction.CanTrustHostKeyOnce);
                session.Interaction.TrustHostKeyOnceCommand.Execute(null);
                await connectTask.WaitAsync(TimeSpan.FromSeconds(5));

                Assert.AreEqual(HostKeyDecision.TrustOnce, decision);
                Assert.IsTrue(session.IsConnected);
                Assert.IsFalse(session.Interaction.CanTrustHostKeyOnce);
            }
            finally
            {
                await session.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task LastConnectedTime_UpdatesOnlyAfterAuthenticationSucceeds()
    {
        var host = await _service.CreateAsync(
            CreateHost("Connection history", "192.0.2.46"));
        var connectedAt = new DateTimeOffset(2026, 12, 6, 4, 30, 0, TimeSpan.Zero);
        var factory = new UiSshConnectionFactory();
        factory.EnqueueFailure(
            new HostConnectionException(
                HostConnectionError.Authentication,
                "Authentication failed."));

        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var workspace = new WorkspaceViewModel(
                _service,
                factory,
                new FixedTimeProvider(connectedAt));
            try
            {
                await workspace.ConnectHostAsync(host);

                Assert.AreEqual(SshSessionState.Failed, workspace.SelectedSession!.State);
                var before = await _service.GetAsync(host.Id);
                Assert.IsNotNull(before);
                Assert.IsNull(before.LastConnectedUtc);

                factory.EnqueueConnection(
                    new FakeSshSessionConnection(new FakeSshTerminalChannel()));
                await workspace.SelectedSession.ReconnectCommand.ExecuteAsync(null);

                Assert.IsTrue(workspace.SelectedSession.IsConnected);
                var after = await _service.GetAsync(host.Id);
                Assert.IsNotNull(after);
                Assert.AreEqual(connectedAt, after.LastConnectedUtc);
            }
            finally
            {
                await workspace.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task HostEditor_ReusesStoredLoginPasswordOnlyForSameTarget()
    {
        var host = await _service.CreateAsync(
            CreateHost("Reference editor", "192.0.2.47"));
        var reference = HostSecretReferences
            .CreateSshLogin(host.Id, Guid.NewGuid())
            .Value;
        host = await _service.UpdateAsync(host with
        {
            CredentialStrategy = CredentialStrategy.StoredReference,
            CredentialReference = reference
        });
        var keyHost = await _service.CreateAsync(
            CreateHost("Reference private key", "192.0.2.61"));
        var passphraseReference = HostSecretReferences
            .CreateSshPrivateKeyPassphrase(keyHost.Id, Guid.NewGuid())
            .Value;
        keyHost = await _service.UpdateAsync(keyHost with
        {
            CredentialStrategy = CredentialStrategy.StoredReference,
            PrivateKeyReference = "C:\\keys\\id_ed25519",
            SshOptions = new SshOptions
            {
                AuthenticationMethod = SshAuthenticationMethod.PrivateKey,
                PrivateKeyPassphraseReference = passphraseReference
            }
        });

        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var newEditor = new HostEditorViewModel(
                _service,
                Array.Empty<string>(),
                null,
                static () => Task.CompletedTask);
            Assert.AreEqual(
                CredentialStrategy.AskEveryTime,
                newEditor.CredentialStrategy);
            Assert.IsFalse(newEditor.ShowLoginPassword);
            newEditor.CredentialStrategy = CredentialStrategy.StoredReference;
            Assert.IsTrue(newEditor.ShowLoginPassword);
            Assert.AreEqual(string.Empty, newEditor.LoginPasswordPlaceholder);

            var editor = new HostEditorViewModel(
                _service,
                Array.Empty<string>(),
                host,
                static () => Task.CompletedTask);
            Assert.AreEqual(
                CredentialStrategy.StoredReference,
                editor.CredentialStrategy);
            Assert.IsTrue(editor.ShowLoginPassword);
            Assert.AreEqual(
                Strings.Get("LoginPasswordKeep"),
                editor.LoginPasswordPlaceholder);

            await editor.SaveCommand.ExecuteAsync(null);

            Assert.IsFalse(editor.IsOpen);
            Assert.IsNull(editor.SaveError);
            var saved = await _service.GetAsync(host.Id);
            Assert.IsNotNull(saved);
            Assert.AreEqual(reference, saved.CredentialReference);
            Assert.AreEqual(CredentialStrategy.StoredReference, saved.CredentialStrategy);
            Assert.IsNull(saved.PrivateKeyReference);
            Assert.AreEqual(
                SshAuthenticationMethod.Password,
                saved.SshOptions.AuthenticationMethod);

            var changedTargetEditor = new HostEditorViewModel(
                _service,
                Array.Empty<string>(),
                saved,
                static () => Task.CompletedTask);
            Assert.AreEqual(
                Strings.Get("LoginPasswordKeep"),
                changedTargetEditor.LoginPasswordPlaceholder);
            changedTargetEditor.Address = "192.0.2.62";
            Assert.AreEqual(string.Empty, changedTargetEditor.LoginPasswordPlaceholder);

            await changedTargetEditor.SaveCommand.ExecuteAsync(null);

            Assert.IsTrue(changedTargetEditor.IsOpen);
            Assert.AreEqual(
                Strings.Get("LoginPasswordRequired"),
                changedTargetEditor.LoginPasswordError);
            var unchangedTarget = await _service.GetAsync(host.Id);
            Assert.IsNotNull(unchangedTarget);
            Assert.AreEqual(host.Address, unchangedTarget.Address);
            Assert.AreEqual(reference, unchangedTarget.CredentialReference);

            var keyEditor = new HostEditorViewModel(
                _service,
                Array.Empty<string>(),
                keyHost,
                static () => Task.CompletedTask);
            Assert.IsTrue(keyEditor.UsesPrivateKeyAuthentication);
            Assert.IsTrue(keyEditor.ShowPrivateKeyPassphrase);

            await keyEditor.SaveCommand.ExecuteAsync(null);

            var savedKeyHost = await _service.GetAsync(keyHost.Id);
            Assert.IsNotNull(savedKeyHost);
            Assert.AreEqual("C:\\keys\\id_ed25519", savedKeyHost.PrivateKeyReference);
            Assert.AreEqual(
                passphraseReference,
                savedKeyHost.SshOptions.PrivateKeyPassphraseReference);
        });
    }

    [TestMethod]
    public async Task CloseSession_RemovesTabOnlyAfterShutdownCompletes()
    {
        var host = await _service.CreateAsync(
            CreateHost("Closing session", "192.0.2.57"));
        var channel = new FakeSshTerminalChannel();
        var connection = new FakeSshSessionConnection(channel);
        var disposeStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDispose = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        connection.DisposeAsyncCallback = () =>
        {
            disposeStarted.TrySetResult();
            return new ValueTask(releaseDispose.Task);
        };
        var factory = new UiSshConnectionFactory();
        factory.EnqueueConnection(connection);

        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var workspace = new WorkspaceViewModel(_service, factory);
            try
            {
                await workspace.ConnectHostAsync(host);
                var session = workspace.SelectedSession;
                Assert.IsNotNull(session);

                var closeTask = workspace.CloseSessionAsync(session);
                await disposeStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

                Assert.IsTrue(workspace.Sessions.Contains(session));
                Assert.AreSame(session, workspace.SelectedSession);
                Assert.IsTrue(workspace.IsSessionVisible);

                releaseDispose.TrySetResult();
                await closeTask.WaitAsync(TimeSpan.FromSeconds(5));

                Assert.AreEqual(0, workspace.Sessions.Count);
                Assert.IsNull(workspace.SelectedSession);
                Assert.IsTrue(workspace.IsHostLibraryVisible);
                Assert.IsFalse(workspace.HasCloseError);
            }
            finally
            {
                releaseDispose.TrySetResult();
                await workspace.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task CloseSession_WhenShutdownFails_KeepsTabAndReportsError()
    {
        var host = await _service.CreateAsync(
            CreateHost("Failed close", "192.0.2.58"));
        var connection = new FakeSshSessionConnection(new FakeSshTerminalChannel())
        {
            DisposeAsyncCallback = () =>
                ValueTask.FromException(new IOException("shutdown failed"))
        };
        var factory = new UiSshConnectionFactory();
        factory.EnqueueConnection(connection);

        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var workspace = new WorkspaceViewModel(_service, factory);
            try
            {
                await workspace.ConnectHostAsync(host);
                var session = workspace.SelectedSession;
                Assert.IsNotNull(session);

                await workspace.CloseSessionAsync(session);

                Assert.IsTrue(workspace.Sessions.Contains(session));
                Assert.AreSame(session, workspace.SelectedSession);
                Assert.IsTrue(workspace.HasCloseError);
            }
            finally
            {
                try
                {
                    await workspace.DisposeAsync();
                }
                catch (AggregateException)
                {
                }
            }
        });
    }

    [TestMethod]
    public async Task DeletingHost_ClosesAllActiveSessionsBeforeDeletingRecord()
    {
        var host = await _service.CreateAsync(
            CreateHost("Delete active sessions", "192.0.2.59"));
        var firstChannel = new FakeSshTerminalChannel();
        var secondChannel = new FakeSshTerminalChannel();
        var factory = new UiSshConnectionFactory();
        factory.EnqueueConnection(new FakeSshSessionConnection(firstChannel));
        factory.EnqueueConnection(new FakeSshSessionConnection(secondChannel));

        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var workspace = new WorkspaceViewModel(_service, factory);
            try
            {
                await workspace.ConnectHostAsync(host);
                await workspace.ConnectHostAsync(host);
                await workspace.HostLibrary.InitializeAsync();

                var card = workspace.HostLibrary.Hosts.Single(
                    candidate => candidate.Profile.Id == host.Id);
                card.DeleteCommand.Execute(null);
                Assert.AreEqual(2, workspace.HostLibrary.ActiveSessionCount);
                Assert.AreEqual(
                    Strings.Format("DeleteActiveSessions", 2),
                    workspace.HostLibrary.DeleteSessionSummary);

                await workspace.HostLibrary.ConfirmDeleteCommand.ExecuteAsync(null);

                Assert.IsFalse(workspace.HostLibrary.IsDeleteDialogOpen);
                Assert.AreEqual(0, workspace.Sessions.Count);
                Assert.IsNull(workspace.SelectedSession);
                Assert.IsTrue(firstChannel.IsDisposed);
                Assert.IsTrue(secondChannel.IsDisposed);
                Assert.IsNull(await _service.GetAsync(host.Id));
                Assert.AreEqual(0, workspace.HostLibrary.Hosts.Count);
            }
            finally
            {
                await workspace.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task RdpEntry_OpensRdpTabWithoutStartingSshSession()
    {
        var rdp = await _service.CreateAsync(new HostProfile
        {
            Name = "RDP host",
            Address = "192.0.2.48",
            Port = 3389,
            Username = "operator",
            Protocol = ConnectionProtocol.Rdp,
            Tags = [],
            Notes = string.Empty
        });
        var sftp = await _service.CreateAsync(CreateHost(
            "SFTP host",
            "192.0.2.49") with
        {
            SshOptions = new SshOptions { DefaultEntry = SshDefaultEntry.Sftp }
        });
        var factory = new UiSshConnectionFactory();
        var rdpConnection = new FakeRdpSessionConnection();
        var rdpFactory = new UiRdpConnectionFactory();
        rdpFactory.EnqueueConnection(rdpConnection);

        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var connected = 0;
            var library = new HostLibraryViewModel(
                _service,
                _ =>
                {
                    connected++;
                    return Task.CompletedTask;
                });
            try
            {
                await library.InitializeAsync();
                var rdpCard = library.Hosts.Single(card => card.Profile.Id == rdp.Id);
                var sftpCard = library.Hosts.Single(card => card.Profile.Id == sftp.Id);
                Assert.IsTrue(rdpCard.CanConnect);
                Assert.IsTrue(sftpCard.CanConnect);
                Assert.IsTrue(rdpCard.ConnectCommand.CanExecute(null));
                Assert.IsTrue(sftpCard.ConnectCommand.CanExecute(null));
                Assert.AreEqual(0, connected);
            }
            finally
            {
                library.Dispose();
            }

            var workspace = new WorkspaceViewModel(
                _service,
                factory,
                rdpFactory: rdpFactory);
            try
            {
                await workspace.ConnectHostAsync(rdp);
                await WaitUntilAsync(
                    () => workspace.SelectedRdpSession?.IsConnected == true,
                    "The RDP tab did not connect.");
                var sftpError = await CaptureExceptionAsync(
                    () => workspace.ConnectHostAsync(sftp));

                Assert.AreEqual(HostConnectionError.Configuration, sftpError.Error);
                Assert.AreEqual(0, workspace.Sessions.Count);
                Assert.AreEqual(1, workspace.Tabs.Count);
                Assert.IsTrue(workspace.IsRdpSessionVisible);
                Assert.AreEqual(1, rdpFactory.CreateCount);
                Assert.AreEqual(1, rdpConnection.StartCount);
                Assert.AreEqual(0, factory.ConnectCount);
            }
            finally
            {
                await workspace.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task Workspace_HeadlessRendersTerminalPaneAndSplitLayout()
    {
        var host = await _service.CreateAsync(
            CreateHost("Rendered terminal", "192.0.2.50"));
        var factory = new UiSshConnectionFactory();
        factory.EnqueueConnection(
            new FakeSshSessionConnection(
                new FakeSshTerminalChannel(),
                new FakeSshTerminalChannel(),
                new FakeSshTerminalChannel()));

        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var workspace = new WorkspaceViewModel(_service, factory);
            var window = new WorkspaceWindow(workspace);
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                await workspace.ConnectHostAsync(host);
                await WaitUntilAsync(
                    () => window.GetVisualDescendants()
                        .OfType<SshTerminalPaneView>()
                        .Count() == 1,
                    "The initial terminal pane did not render.");
                Assert.IsTrue(
                    window.GetVisualDescendants().OfType<SshSessionView>().Any());

                var session = workspace.SelectedSession!;
                var firstPane = session.Panes.Single();
                var initialView = window.GetVisualDescendants()
                    .OfType<SshTerminalPaneView>()
                    .Single();
                Assert.IsFalse(FindNamed<Control>(initialView, "PaneHeader").IsVisible);
                var initialTerminal = FindTerminalView(initialView);
                Assert.AreEqual(
                    12d,
                    initialTerminal.Padding);
                await WaitUntilAsync(
                    () => initialTerminal.IsFocused,
                    "The initial terminal did not receive focus.");

                await session.SplitRightCommand.ExecuteAsync(null);
                await WaitUntilAsync(
                    () => window.GetVisualDescendants()
                        .OfType<SshTerminalPaneView>()
                        .Count() == 2,
                    "The split terminal panes did not render.");
                var rightPane = session.ActivePane;
                Assert.IsNotNull(rightPane);
                Assert.AreNotSame(firstPane, rightPane);
                Assert.IsTrue(window.GetVisualDescendants()
                    .OfType<SshTerminalPaneView>()
                    .All(view => FindNamed<Control>(view, "PaneHeader").IsVisible));
                var horizontal = TerminalSplits(window).Single();
                Assert.AreEqual(Orientation.Horizontal, horizontal.Orientation);
                Assert.AreEqual(1, horizontal.Gap);

                window.Width = 900;
                await workspace.ToggleAssistantCommand.ExecuteAsync(null);
                await WaitUntilAsync(() => horizontal.Orientation == Orientation.Vertical,
                    "The compact terminal did not stack the panes.");
                Assert.AreSame(rightPane, session.ActivePane);
                await workspace.ToggleAssistantCommand.ExecuteAsync(null);
                window.Width = PrototypeWindowWidth;
                await WaitUntilAsync(() => horizontal.Orientation == Orientation.Horizontal,
                    "The wide terminal did not restore the requested split.");

                session.ActivatePane(firstPane);
                await session.SplitDownCommand.ExecuteAsync(null);
                await WaitUntilAsync(
                    () => window.GetVisualDescendants()
                        .OfType<SshTerminalPaneView>()
                        .Count() == 3 &&
                          TerminalSplits(window).Count() == 2,
                    "The nested terminal panes did not render.");

                var lowerLeftPane = session.ActivePane;
                Assert.IsNotNull(lowerLeftPane);
                Assert.AreNotSame(firstPane, lowerLeftPane);
                Assert.AreNotSame(rightPane, lowerLeftPane);
                var root = (SessionSplitNode)session.RootLayout;
                Assert.AreEqual(SessionSplitDirection.Right, root.Direction);
                var left = (SessionSplitNode)root.First;
                Assert.AreEqual(SessionSplitDirection.Down, left.Direction);
                Assert.AreSame(firstPane, left.First.Panes.Single());
                Assert.AreSame(lowerLeftPane, left.Second.Panes.Single());
                Assert.AreSame(rightPane, root.Second.Panes.Single());

                var panels = TerminalSplits(window).ToArray();
                Assert.IsTrue(panels.All(panel => panel.Gap == 1));
                var vertical = panels.Single(
                    panel => panel.Orientation == Orientation.Vertical);
                var horizontalGroup = panels.Single(
                    panel => panel.Orientation == Orientation.Horizontal);
                Assert.IsTrue(vertical.GetVisualAncestors()
                    .OfType<ResizablePanels>()
                    .Contains(horizontalGroup));

                var paneViews = window.GetVisualDescendants()
                    .OfType<SshTerminalPaneView>()
                    .ToArray();
                Assert.IsTrue(paneViews.All(
                    view => FindNamed<Control>(view, "PaneHeader").IsVisible));
                Assert.IsTrue(paneViews.All(
                    view => FindTerminalView(view).Padding == 12d));
                var activeView = paneViews.Single(
                    view => ReferenceEquals(view.DataContext, lowerLeftPane));
                Assert.IsTrue(
                    FindNamed<Control>(activeView, "ActiveIndicator").IsVisible);
                Assert.IsTrue(paneViews
                    .Where(view => !ReferenceEquals(view, activeView))
                    .All(view => !FindNamed<Control>(
                        view,
                        "ActiveIndicator").IsVisible));
                var activeTerminal = FindTerminalView(activeView);
                await WaitUntilAsync(
                    () => activeTerminal.IsFocused,
                    "The active split terminal did not receive focus.");
                Assert.AreEqual(TerminalCursorBlink.Never, activeTerminal.CursorBlink);
                Assert.IsTrue(paneViews
                    .Where(view => !ReferenceEquals(view, activeView))
                    .All(view => !FindTerminalView(view).IsFocused));
            }
            finally
            {
                await workspace.DisposeAsync();
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
        });
    }

    [TestMethod]
    [DataRow(Arc.Motion.ArcMotionLevel.Full)]
    [DataRow(Arc.Motion.ArcMotionLevel.Off)]
    public async Task WorkspaceTabStrip_DragKeepsTheSelectedSessionConnectedAndClosable(Arc.Motion.ArcMotionLevel motion)
    {
        var factory = new UiSshConnectionFactory();
        factory.EnqueueConnection(new FakeSshSessionConnection(new FakeSshTerminalChannel()));
        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var workspace = new WorkspaceViewModel(_service, factory);
            var window = new WorkspaceWindow(workspace);
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                var sessions = Enumerable.Range(1, 3).Select(index => new SshSessionTabViewModel(
                    CreateHost($"host-{index}", $"192.0.2.{index}"), factory)).ToArray();
                foreach (var session in sessions)
                {
                    workspace.AddSession(session);
                }

                var dragged = sessions[0];
                workspace.SelectedTab = dragged;
                await dragged.ConnectAsync();
                var tabs = FindNamed<Arc.Tabs>(window, "SessionTabs");
                workspace.SelectedTab = sessions[1];
                await WaitUntilSelectedTabAsync(tabs, sessions[1]);

                Point Centre(int index)
                {
                    var tab = tabs.ContainerFromIndex(index)!;
                    return tab.TranslatePoint(new Rect(tab.Bounds.Size).Center, window)!.Value;
                }

                window.Resources[Arc.DesignTokens.ArcDesignTokens.Key(Arc.DesignTokens.ArcDesignTokenKind.MotionMode)] = motion;
                var clock = new Arc.Motion.ManualFrameClock();
                using var frames = clock.Install();
                var indicator = tabs.GetVisualDescendants().OfType<Arc.Primitives.GlidingIndicator>()
                    .Single(control => control.Name == Arc.Tabs.SelectionPillPart);
                async Task WaitForDropAsync()
                {
                    clock.Advance(TimeSpan.FromSeconds(1));
                    await WaitUntilAsync(() => indicator.Opacity == 1, "The native selection did not return after dragging.");
                    Dispatcher.UIThread.RunJobs();
                    await WaitUntilSelectedTabAsync(tabs, dragged);
                    Assert.AreEqual(FindSelectedTab(tabs).Bounds.Center.X, indicator.CurrentRect.Center.X, 0.5);
                }

                var left = Centre(0);
                var neighbour = Centre(1);
                var right = Centre(2) - new Vector(20, 0);
                window.MouseDown(left, Avalonia.Input.MouseButton.Left);
                Assert.AreSame(dragged, workspace.SelectedTab);
                var selectionChanges = 0;
                workspace.PropertyChanged += (_, change) =>
                {
                    if (change.PropertyName == nameof(workspace.SelectedTab))
                    {
                        selectionChanges++;
                    }
                };

                window.MouseMove(left + new Vector(24, 0), RawInputModifiers.LeftMouseButton);
                Assert.AreEqual(left.X + 24, Centre(0).X, 0.5);
                window.MouseMove(right, RawInputModifiers.LeftMouseButton);
                clock.Advance(TimeSpan.FromMilliseconds(35));
                Assert.IsTrue(Centre(1).X < neighbour.X);
                if (motion == Arc.Motion.ArcMotionLevel.Full)
                {
                    Assert.IsTrue(Centre(1).X > left.X, "The neighbour should slide into the gap over several frames.");
                }
                CollectionAssert.AreEqual(sessions, workspace.Tabs.ToArray());
                window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, string.Empty);
                window.KeyRelease(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, string.Empty);
                window.MouseUp(right, Avalonia.Input.MouseButton.Left);
                await WaitForDropAsync();
                CollectionAssert.AreEqual(sessions, workspace.Tabs.ToArray());
                Assert.AreEqual(left, Centre(0));
                Assert.AreEqual(neighbour, Centre(1));

                window.MouseDown(left, Avalonia.Input.MouseButton.Left);
                window.MouseMove(right, RawInputModifiers.LeftMouseButton);
                clock.Advance(TimeSpan.FromMilliseconds(35));
                var beforeDrop = Centre(2);
                window.MouseUp(right, Avalonia.Input.MouseButton.Left);
                Dispatcher.UIThread.RunJobs();
                CollectionAssert.AreEqual(new[] { sessions[1], sessions[2], dragged }, workspace.Tabs.ToArray());
                Assert.AreEqual(beforeDrop.X, Centre(1).X, 0.5);

                // Grab the card again before the first release has finished settling.
                var middle = neighbour - new Vector(15, 0);
                window.MouseDown(Centre(2), Avalonia.Input.MouseButton.Left);
                window.MouseMove(middle, RawInputModifiers.LeftMouseButton);
                clock.Advance(TimeSpan.FromSeconds(1));
                await Task.Yield();
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(middle.X, Centre(2).X, 0.5);
                window.MouseUp(middle, Avalonia.Input.MouseButton.Left);
                Dispatcher.UIThread.RunJobs();
                CollectionAssert.AreEqual(new[] { sessions[1], dragged, sessions[2] }, workspace.Tabs.ToArray());
                await WaitForDropAsync();
                Assert.AreEqual(0, selectionChanges);
                Assert.AreSame(dragged, workspace.SelectedTab);
                Assert.IsTrue(dragged.IsConnected);
                Assert.AreEqual(1, factory.ConnectCount);

                ClickButton(window, FindSelectedTabCloseButton(tabs)!);
                await WaitUntilAsync(() => workspace.Tabs.Count == 2, "The moved tab did not close.");
                CollectionAssert.AreEqual(new[] { sessions[1], sessions[2] }, workspace.Tabs.ToArray());
            }
            finally
            {
                await workspace.DisposeAsync();
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
        });
    }

    [TestMethod]
    public async Task WorkspaceTabStrip_OverflowScrollsRevealsAndKeepsNativeEntriesUsable()
    {
        var factory = new UiSshConnectionFactory();
        factory.EnqueueConnection(
            new FakeSshSessionConnection(
                new FakeSshTerminalChannel(ScreenshotTerminalLightOutput)));
        var sessions = Enumerable.Range(0, 10)
            .Select(index => new SshSessionTabViewModel(
                CreateHost(
                    $"overflow-session-{index + 1:00}-very-long-name",
                    $"192.0.2.{100 + index}"),
                factory))
            .ToArray();

        await RunUiAsync(async () =>
        {
            UseScreenshotTheme();
            var workspace = new WorkspaceViewModel(_service, factory);
            var window = new WorkspaceWindow(workspace)
            {
                Width = OverflowWindowWidth,
                Height = OverflowWindowHeight
            };
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                await WaitUntilAsync(
                    () => Math.Abs(window.ClientSize.Width - OverflowWindowWidth) <= 0.5 &&
                          Math.Abs(window.ClientSize.Height - OverflowWindowHeight) <= 0.5,
                    "The workspace did not reach 900x600.");

                foreach (var session in sessions)
                {
                    workspace.AddSession(session);
                }

                workspace.SelectedSession = sessions[5];
                await sessions[5].ConnectAsync();
                var tabs = FindNamed<Arc.Tabs>(window, "SessionTabs");
                await WaitUntilAsync(
                    () => tabs.GetVisualDescendants()
                              .OfType<Arc.TabItem>()
                              .Count() == sessions.Length,
                    "The overflow tab strip did not render every session.");
                await WaitUntilSelectedTabAsync(tabs, sessions[5]);
                await WaitUntilAsync(
                    () => TerminalTextRendered(
                        window,
                        workspace,
                        1,
                        "ops@atlas-prod-01"),
                    "The connected overflow session did not render.");

                var left = FindNamed<Avalonia.Controls.Button>(
                    tabs,
                    Arc.Tabs.ScrollLeftPart);
                var right = FindNamed<Avalonia.Controls.Button>(
                    tabs,
                    Arc.Tabs.ScrollRightPart);
                var add = FindNamed<Avalonia.Controls.Button>(
                    tabs,
                    Arc.Tabs.AddButtonPart);

                var snapshotDirectory = GetSnapshotDirectory();
                CaptureTabOverflowScreenshot(
                    window,
                    snapshotDirectory,
                    "ssh-tab-overflow-900-light.png");
                Palette.Apply(dark: true);
                Dispatcher.UIThread.RunJobs();
                CaptureTabOverflowScreenshot(
                    window,
                    snapshotDirectory,
                    "ssh-tab-overflow-900-dark.png");
                Palette.Apply(dark: false);
                Dispatcher.UIThread.RunJobs();

                var viewport = FindNamed<ScrollViewer>(
                    tabs,
                    Arc.Tabs.ListViewportPart);
                var beforeScroll = viewport.Offset.X;
                ClickButton(window, right);
                await WaitUntilAsync(
                    () => viewport.Offset.X > beforeScroll + 0.5,
                    "The native right tab-scroll button did not move the tab strip.");
                var afterScroll = viewport.Offset.X;
                ClickButton(window, left);
                await WaitUntilAsync(
                    () => viewport.Offset.X < afterScroll - 0.5,
                    "The native left tab-scroll button did not move the tab strip.");

                workspace.SelectedSession = sessions[0];
                await WaitUntilSelectedTabAsync(tabs, sessions[0]);

                workspace.SelectedSession = sessions[^1];
                await WaitUntilSelectedTabAsync(tabs, sessions[^1]);

                var closing = sessions[5];
                workspace.SelectedSession = closing;
                await WaitUntilSelectedTabAsync(tabs, closing);
                var lastOffset = double.NaN;
                var stableSamples = 0;
                await WaitUntilAsync(
                    () =>
                    {
                        var viewport = FindNamed<ScrollViewer>(
                            tabs,
                            Arc.Tabs.ListViewportPart);
                        var closeButton = FindSelectedTabCloseButton(tabs);
                        var hittable =
                            closeButton is not null &&
                            TryGetHittableButtonPoint(
                                window,
                                closeButton,
                                out _);
                        var stable =
                            hittable &&
                            !double.IsNaN(lastOffset) &&
                            Math.Abs(viewport.Offset.X - lastOffset) <= 0.1;
                        stableSamples = stable ? stableSamples + 1 : 0;
                        lastOffset = viewport.Offset.X;
                        return stableSamples >= 2;
                    },
                    "The active tab close button did not become stable and hittable.");
                var close = FindSelectedTabCloseButton(tabs);
                Assert.IsNotNull(close, "The active tab did not expose a close button.");
                ClickButton(window, close);
                await WaitUntilAsync(
                    () => workspace.Sessions.Count == sessions.Length - 1 &&
                          !workspace.Sessions.Contains(closing),
                    "The native tab close button did not remove only the requested session.");
                Assert.AreEqual(sessions.Length - 1, workspace.Sessions.Count);
                Assert.IsTrue(workspace.Sessions.Contains(sessions[4]));
                Assert.IsTrue(workspace.Sessions.Contains(sessions[6]));

                ClickButton(window, add);
                await WaitUntilAsync(
                    () => workspace.IsHostLibraryVisible,
                    "The native add-host tab button did not open the host library.");
            }
            finally
            {
                await workspace.DisposeAsync();
                window.Close();
                Dispatcher.UIThread.RunJobs();
                Palette.Apply(dark: false);
                Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
            }
        });
    }

    [TestMethod]
    public void TerminalColors_HighlightPlainTextWithoutChangingRemoteStylesOrCells()
    {
        using var terminal = TerminalCore.Create(new TerminalCoreOptions(new TerminalSize(90, 6, 8, 16)));
        terminal.Write("ops@node:/srv/app$ status=ok\r\n429 POST /status\r\n\u001b[31mhealthy\u001b[0m\r\n\u001b[38;2;17;34;51m200 GET /"u8);
        var frame = terminal.CaptureFrame(force: true)!;
        var result = SshTerminalColors.Highlight(frame);
        static TerminalColor ColorAt(RowSnapshot row, int column) => row.Styles[TCell.StyleIndex(row.Cells[column])].Foreground;
        Assert.AreEqual(TerminalColor.Default, ColorAt(frame.Rows[0], 0));
        Assert.AreEqual(TerminalColor.Palette(12), ColorAt(result.Rows[0], 0));
        Assert.AreEqual(TerminalColor.Palette(5), ColorAt(result.Rows[0], 9));
        Assert.AreEqual(TerminalColor.Palette(2), ColorAt(result.Rows[0], 19));
        Assert.AreEqual(TerminalColor.Palette(3), ColorAt(result.Rows[1], 0));
        Assert.AreSame(frame.Rows[2], result.Rows[2]);
        Assert.AreSame(frame.Rows[3], result.Rows[3]);
        Assert.AreSame(result.Rows[0], SshTerminalColors.Highlight(frame).Rows[0]);
        Assert.AreEqual(frame.Cursor, result.Cursor);
        CollectionAssert.AreEqual(frame.Rows[0].Cells.Select(TCell.Codepoint).ToArray(), result.Rows[0].Cells.Select(TCell.Codepoint).ToArray());
    }

    [TestMethod]
    public async Task ThemeChange_RefreshesEveryTerminalPane()
    {
        var host = await _service.CreateAsync(
            CreateHost("Theme refresh", "192.0.2.51"));
        var factory = new UiSshConnectionFactory();
        factory.EnqueueConnection(
            new FakeSshSessionConnection(
                new FakeSshTerminalChannel(),
                new FakeSshTerminalChannel()));

        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var workspace = new WorkspaceViewModel(_service, factory);
            try
            {
                await workspace.ConnectHostAsync(host);
                await workspace.SelectedSession!.SplitRightCommand.ExecuteAsync(null);
                var panes = workspace.SelectedSession.Panes;
                Assert.AreEqual(2, panes.Count);
                Assert.IsTrue(panes.All(pane =>
                    pane.Snapshot?.Palette.Background == ReadTerminalColor("TerminalSurface")));

                Palette.Apply(dark: true);

                var expectedForeground = ReadTerminalColor("TerminalInk");
                var expectedBackground = ReadTerminalColor("TerminalSurface");
                var expectedCursor = ReadTerminalColor("TerminalCursor");
                Assert.IsTrue(panes.All(pane =>
                    pane.Snapshot is { } snapshot &&
                    snapshot.Palette.Foreground == expectedForeground &&
                    snapshot.Palette.Background == expectedBackground &&
                    snapshot.Palette.Cursor == expectedCursor));
            }
            finally
            {
                await workspace.DisposeAsync();
                Palette.Apply(dark: false);
            }
        });
    }

    [TestMethod]
    public async Task WindowClose_WaitsForSessionShutdownBeforeClosing()
    {
        var host = await _service.CreateAsync(
            CreateHost("Closing workspace", "192.0.2.52"));
        var channel = new FakeSshTerminalChannel();
        var connection = new FakeSshSessionConnection(channel);
        var disposeStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDispose = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        connection.DisposeAsyncCallback = () =>
        {
            disposeStarted.TrySetResult();
            return new ValueTask(releaseDispose.Task);
        };
        var factory = new UiSshConnectionFactory();
        factory.EnqueueConnection(connection);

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

                window.Close();
                await disposeStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

                Assert.IsFalse(closed.Task.IsCompleted);
                Assert.IsTrue(window.IsVisible);

                releaseDispose.TrySetResult();
                await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));

                Assert.IsTrue(connection.IsDisposed);
                Assert.IsTrue(channel.IsDisposed);
            }
            finally
            {
                releaseDispose.TrySetResult();
                await workspace.DisposeAsync();
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
        });
    }

    [TestMethod]
    [DataRow(1.0)]
    [DataRow(1.25)]
    [DataRow(1.5)]
    public Task TerminalPrompts_AlignMixedTextBackgroundAndFocusedCursor(double scale) => RunUiAsync(() =>
    {
        Palette.Apply(dark: true);
        var pane = new SshTerminalPaneView();
        pane.FindControl<Grid>("PaneHeader")!.IsVisible = false;
        var window = new Window
        {
            Content = pane, Width = 520, Height = 100,
            Background = (IBrush)Application.Current!.Resources["OpaqueFallback"]!
        };
        try
        {
            window.Show();
            window.SetRenderScaling(scale);
            Dispatcher.UIThread.RunJobs();
            var terminal = FindTerminalView(pane);
            terminal.FontSize = 16;
            Assert.IsTrue(terminal.Focus());
            var themes = OhMyPoshThemeStore.CreateDefault(_testDirectory);
            var powerline = themes.TryLoad(AppearancePreferences.PowerlinePromptTheme);
            var simple = themes.TryLoad(AppearancePreferences.SimplePromptTheme);
            Assert.IsNotNull(powerline);
            Assert.IsNotNull(simple);
            var prompt = new OhMyPoshPromptContext("甲骨文212 首尔", "root", "/root", 0);
            using var core = TerminalCore.Create(new TerminalCoreOptions(new TerminalSize(40, 3, 8, 16)));
            core.SetDefaultColors(SshTerminalColors.Apply(core.CaptureFrame(force: true)!.Palette), ColorScheme.Dark);
            core.Write(powerline.Render(prompt));
            core.Write("\r\n\r\n"u8);
            core.Write(simple.Render(prompt with { ExitCode = 127 }));
            terminal.Snapshot = core.CaptureFrame(force: true)!;
            var cells = terminal.Snapshot.Rows[0].Cells;
            var separator = Array.FindIndex(cells, cell => TCell.Codepoint(cell) == 0xE0B0);
            var lastSeparator = Array.FindLastIndex(cells, cell => TCell.Codepoint(cell) == 0xE0B0);
            Assert.IsTrue(separator > 1 && lastSeparator > separator + 1);

            using var frame = new RenderTargetBitmap(PixelSize.FromSize(window.ClientSize, scale), new Vector(96, 96) * scale);
            frame.Render(window);
            var screenshot = Path.Combine(GetSnapshotDirectory(), $"terminal-prompts-{scale * 100}.png");
            frame.Save(screenshot, PngBitmapEncoderOptions.Default);
            using var bitmap = SKBitmap.Decode(screenshot);
            Assert.IsNotNull(bitmap);
            AssertSegment(0, separator, new SKColor(23, 109, 100));
            AssertSegment(separator + 1, lastSeparator - separator - 1, new SKColor(53, 85, 104));
            var cursor = terminal.Snapshot.Cursor;
            Assert.AreEqual(2, cursor.Row);
            Assert.AreEqual("$", terminal.Snapshot.Rows[cursor.Row].TextAt(cursor.Column - 2));
            var block = PixelRect.FromRect(terminal.CursorRectangle, scale);
            var cursorColor = ((ISolidColorBrush)Application.Current.Resources["TerminalCursor"]!).Color;
            var blue = new SKColor(cursorColor.R, cursorColor.G, cursorColor.B);
            var pixels = Enumerable.Range(0, bitmap.Height)
                .Where(row => bitmap.GetPixel(block.X + block.Width / 2, row) == blue).ToArray();
            Assert.IsNotEmpty(pixels);
            var text = InkRows(PixelRect.FromRect(terminal.CellBounds(0, cursor.Row, cursor.Column), scale));
            Assert.IsNotEmpty(text);
            var offset = (pixels[0] + pixels[^1] - text[0] - text[^1]) / 2d;
            Assert.IsTrue(Math.Abs(offset) <= 2 * scale, $"Cursor center offset {offset}px at {scale}x.");
            Assert.IsTrue(pixels.Length <= Math.Ceiling(terminal.FontSize * scale * 1.2),
                $"Cursor is {pixels.Length}px tall at {scale}x.");

            int[] InkRows(PixelRect bounds) => Enumerable.Range(bounds.Y, bounds.Height)
                .Where(row => Enumerable.Range(bounds.X, bounds.Width).Any(column =>
                    bitmap.GetPixel(column, row) is { Alpha: > 128, Red: > 185, Green: > 185, Blue: > 185 }))
                .ToArray();

            void AssertSegment(int start, int length, SKColor background)
            {
                var bounds = PixelRect.FromRect(terminal.CellBounds(start, 0, length), scale);
                Assert.AreEqual(background, bitmap.GetPixel(bounds.X + 2, bounds.Y + bounds.Height / 2));
                var ink = InkRows(bounds);
                Assert.IsNotEmpty(ink);
                Assert.IsEmpty(InkRows(PixelRect.FromRect(terminal.CellBounds(start, 1, length), scale)),
                    $"Text at column {start} spills into the next row.");
                var offset = (ink[0] + ink[^1] + 1 - bounds.Y - bounds.Bottom) / 2d;
                Assert.IsTrue(Math.Abs(offset) <= bounds.Height * 0.2,
                    $"Text at column {start} was offset by {offset}px within a {bounds.Height}px background.");
            }
        }
        finally
        {
            window.Close();
            Palette.Apply(dark: false);
        }
        return Task.CompletedTask;
    });

    [TestMethod]
    public async Task Terminal_KeepsDefaultOpaqueAndPreservesAnsiBackground()
    {
        var host = await _service.CreateAsync(
            CreateHost("atlas-prod-01", "192.0.2.61") with { Username = "ops" });
        var factory = new UiSshConnectionFactory();
        factory.EnqueueConnection(
            new FakeSshSessionConnection(
                new FakeSshTerminalChannel(AnsiTerminalOutput)));

        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var workspace = new WorkspaceViewModel(_service, factory);
            var window = new WorkspaceWindow(workspace);
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                await workspace.ConnectHostAsync(host);
                await WaitUntilAsync(
                    () => TerminalTextRendered(
                        window,
                        workspace,
                        1,
                        "UP 4 HOURS"),
                    "The ANSI terminal sample did not render.");

                var session = workspace.SelectedSession!;
                var paneView = window.GetVisualDescendants()
                    .OfType<SshTerminalPaneView>()
                    .Single();
                var terminal = FindTerminalView(paneView);
                await WaitUntilAsync(
                    () => terminal is
                        { Snapshot: not null } &&
                        terminal.Bounds.Width > 32 &&
                        terminal.Bounds.Height > 32,
                    "The terminal view was not laid out for the color sample.");
                Assert.IsNotNull(paneView.DataContext);
                Assert.AreSame(session.Panes.Single(), paneView.DataContext);
                var opacityMask = terminal.OpacityMask as ISolidColorBrush;
                Assert.IsNotNull(opacityMask);
                Assert.AreEqual(Colors.White, opacityMask.Color);
                Assert.IsTrue(terminal.Layers.Any(layer =>
                    layer.Placement == TerminalLayerPlacement.BelowText));

                var snapshot = session.Panes.Single().Snapshot!;
                var explicitRow = snapshot.Rows
                    .Select((row, index) => (Row: row, Index: index))
                    .Single(entry => RowText(entry.Row).Contains(
                        "UP 4 HOURS",
                        StringComparison.Ordinal));
                var upColumn = RowText(explicitRow.Row).IndexOf(
                    "UP 4 HOURS",
                    StringComparison.Ordinal);
                Assert.IsTrue(
                    upColumn > 2,
                    "The ANSI background run did not have leading cells.");

                var blankRow = snapshot.Rows[0];
                var blankBounds = terminal.CellBounds(
                    blankRow.Cells.Length - 1,
                    0,
                    1);
                var backgroundBounds = terminal.CellBounds(
                    upColumn - 2,
                    explicitRow.Index,
                    1);

                using var frame = new RenderTargetBitmap(
                    new PixelSize(
                        (int)Math.Ceiling(terminal.Bounds.Width),
                        (int)Math.Ceiling(terminal.Bounds.Height)));
                frame.Render(terminal);
                using var bitmap = DecodeFrame(frame);

                var padding = SampleCenter(bitmap, new Rect(0, 0, 8, 8));
                var blank = SampleCenter(bitmap, blankBounds);
                var background = SampleCenter(bitmap, backgroundBounds);
                Assert.AreEqual(255, (int)padding.Alpha, "Terminal padding alpha");
                Assert.AreEqual(255, (int)blank.Alpha, "Default terminal background alpha");
                Assert.AreEqual(255, (int)background.Alpha, "ANSI background alpha");
                AssertRgb(background, 18, 52, 86, "ANSI background");
            }
            finally
            {
                await workspace.DisposeAsync();
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
        });
    }

    [TestMethod]
    public async Task Screenshots_TerminalThemesSplitAndDialogs()
    {
        var lightTerminalHost = await _service.CreateAsync(
            CreateHost("atlas-prod-01", "192.0.2.24") with { Username = "ops" });
        var darkTerminalHost = await _service.CreateAsync(
            CreateHost("atlas-prod-01", "192.0.2.25") with { Username = "ops" });
        var credentialHost = await _service.CreateAsync(
            CreateHost("credential-host", "192.0.2.54"));
        var changedKeyHost = await _service.CreateAsync(
            CreateHost("changed-key-host", "192.0.2.55"));
        var factory = new UiSshConnectionFactory();
        factory.EnqueueConnection(
            new FakeSshSessionConnection(
                new FakeSshTerminalChannel(ScreenshotTerminalLightOutput),
                new FakeSshTerminalChannel(ScreenshotTerminalLightOutput),
                new FakeSshTerminalChannel(ScreenshotTerminalLightOutput)));
        factory.EnqueueConnection(
            new FakeSshSessionConnection(
                new FakeSshTerminalChannel(ScreenshotTerminalDarkOutput),
                new FakeSshTerminalChannel(ScreenshotTerminalDarkOutput),
                new FakeSshTerminalChannel(ScreenshotTerminalDarkOutput)));
        factory.Enqueue(async (currentHost, interaction, _, token) =>
        {
            using var secret = await interaction.RequestCredentialAsync(
                new SshCredentialRequest(currentHost, SshCredentialKind.Password),
                token);
            if (secret is null)
            {
                throw new HostConnectionException(
                    HostConnectionError.Authentication,
                    "Credential entry was canceled.");
            }

            return new FakeSshSessionConnection(new FakeSshTerminalChannel());
        });
        var changed = new HostKeyChallenge(
            NetworkEndpoint.Create(changedKeyHost.Address, changedKeyHost.Port),
            "ssh-ed25519",
            "SHA256:changed",
            "SHA256:previous",
            HostKeyTrustState.Changed);
        factory.Enqueue(async (_, interaction, _, token) =>
        {
            var decision = await interaction.ApproveAsync(changed, token);
            if (decision != HostKeyDecision.Replace)
            {
                throw new HostKeyRejectedException(
                    changed,
                    "The changed host key was not replaced.");
            }

            return new FakeSshSessionConnection(new FakeSshTerminalChannel());
        });

        await RunUiAsync(async () =>
        {
            UseScreenshotTheme();
            using var desktop = RenderScreenshotDesktop();
            using var blurredDesktop = BlurScreenshotDesktop(desktop);
            var workspace = new WorkspaceViewModel(_service, factory);
            var window = new WorkspaceWindow(workspace);
            try
            {
                window.Width = PrototypeWindowWidth;
                window.Height = PrototypeWindowHeight;
                window.Show();
                Dispatcher.UIThread.RunJobs();
                var snapshotDirectory = GetSnapshotDirectory();

                await workspace.ConnectHostAsync(lightTerminalHost);
                await WaitUntilAsync(
                    () => TerminalTextRendered(
                        window,
                        workspace,
                        1,
                        "ops@atlas-prod-01"),
                    "The terminal pane did not render for the light screenshot.");
                var paneView = window.GetVisualDescendants()
                    .OfType<SshTerminalPaneView>()
                    .Single();
                Assert.IsFalse(FindNamed<Control>(paneView, "PaneHeader").IsVisible);
                var terminal = FindTerminalView(paneView);
                Assert.AreEqual(
                    12d,
                    terminal.Padding);
                await WaitUntilAsync(
                    () => terminal.IsFocused,
                    "The screenshot terminal did not receive focus.");
                SaveScreenshot(
                    window,
                    snapshotDirectory,
                    "ssh-terminal-light",
                    desktop,
                    blurredDesktop);

                var session = workspace.SelectedSession!;
                var firstPane = session.Panes.Single();
                await session.SplitRightCommand.ExecuteAsync(null);
                var rightPane = session.ActivePane;
                Assert.IsNotNull(rightPane);
                session.ActivatePane(firstPane);
                await session.SplitDownCommand.ExecuteAsync(null);
                var lowerLeftPane = session.ActivePane;
                Assert.IsNotNull(lowerLeftPane);
                Assert.AreNotSame(firstPane, lowerLeftPane);
                Assert.AreNotSame(rightPane, lowerLeftPane);
                await WaitUntilAsync(
                    () => TerminalTextRendered(
                        window,
                        workspace,
                        3,
                        "ops@atlas-prod-01") &&
                          TerminalSplits(window).Count() == 2,
                    "The nested split panes did not render for the screenshot.");
                var nestedPanels = TerminalSplits(window).ToArray();
                Assert.IsTrue(nestedPanels.All(panel => panel.Gap == 1));
                Assert.AreEqual(
                    1,
                    nestedPanels.Count(
                        panel => panel.Orientation == Orientation.Horizontal));
                Assert.AreEqual(
                    1,
                    nestedPanels.Count(
                        panel => panel.Orientation == Orientation.Vertical));
                var activeView = window.GetVisualDescendants()
                    .OfType<SshTerminalPaneView>()
                    .Single(view =>
                        ReferenceEquals(view.DataContext, lowerLeftPane));
                Assert.IsTrue(
                    FindNamed<Control>(activeView, "ActiveIndicator").IsVisible);
                await WaitUntilAsync(
                    () => FindTerminalView(activeView).IsFocused,
                    "The active split terminal did not receive focus.");
                SaveScreenshot(
                    window,
                    snapshotDirectory,
                    "ssh-split-nested-light",
                    desktop,
                    blurredDesktop);

                await workspace.CloseSessionAsync(session);
                Palette.Apply(dark: true);
                await workspace.ConnectHostAsync(darkTerminalHost);
                await WaitUntilAsync(
                    () => TerminalTextRendered(
                        window,
                        workspace,
                        1,
                        "ops@atlas-prod-01"),
                    "The terminal pane did not render for the dark screenshot.");
                var darkPaneView = window.GetVisualDescendants()
                    .OfType<SshTerminalPaneView>()
                    .Single();
                Assert.IsFalse(FindNamed<Control>(darkPaneView, "PaneHeader").IsVisible);
                var darkTerminal = FindTerminalView(darkPaneView);
                Assert.AreEqual(12d, darkTerminal.Padding);
                await WaitUntilAsync(
                    () => darkTerminal.IsFocused,
                    "The dark screenshot terminal did not receive focus.");
                SaveScreenshot(
                    window,
                    snapshotDirectory,
                    "ssh-terminal-dark",
                    desktop,
                    blurredDesktop);

                var darkSession = workspace.SelectedSession!;
                var darkFirstPane = darkSession.Panes.Single();
                await darkSession.SplitRightCommand.ExecuteAsync(null);
                var darkRightPane = darkSession.ActivePane;
                Assert.IsNotNull(darkRightPane);
                darkSession.ActivatePane(darkFirstPane);
                await darkSession.SplitDownCommand.ExecuteAsync(null);
                var darkLowerLeftPane = darkSession.ActivePane;
                Assert.IsNotNull(darkLowerLeftPane);
                Assert.AreNotSame(darkFirstPane, darkLowerLeftPane);
                Assert.AreNotSame(darkRightPane, darkLowerLeftPane);
                await WaitUntilAsync(
                    () => TerminalTextRendered(
                        window,
                        workspace,
                        3,
                        "ops@atlas-prod-01") &&
                          TerminalSplits(window).Count() == 2,
                    "The nested split panes did not render for the dark screenshot.");
                var darkNestedPanels = TerminalSplits(window).ToArray();
                Assert.IsTrue(darkNestedPanels.All(panel => panel.Gap == 1));
                Assert.AreEqual(
                    1,
                    darkNestedPanels.Count(
                        panel => panel.Orientation == Orientation.Horizontal));
                Assert.AreEqual(
                    1,
                    darkNestedPanels.Count(
                        panel => panel.Orientation == Orientation.Vertical));
                var darkActiveView = window.GetVisualDescendants()
                    .OfType<SshTerminalPaneView>()
                    .Single(view =>
                        ReferenceEquals(view.DataContext, darkLowerLeftPane));
                Assert.IsTrue(
                    FindNamed<Control>(darkActiveView, "ActiveIndicator").IsVisible);
                await WaitUntilAsync(
                    () => FindTerminalView(darkActiveView).IsFocused,
                    "The active dark split terminal did not receive focus.");
                SaveScreenshot(
                    window,
                    snapshotDirectory,
                    "ssh-split-nested-dark",
                    desktop,
                    blurredDesktop);

                Palette.Apply(dark: false);

                var credentialTask = workspace.ConnectHostAsync(credentialHost);
                await WaitUntilAsync(
                    () => workspace.SelectedSession?.Interaction.IsCredentialDialogOpen == true,
                    "The credential dialog did not open for the screenshot.");
                Dispatcher.UIThread.RunJobs();
                SaveScreenshot(
                    window,
                    snapshotDirectory,
                    "ssh-credential-dialog",
                    desktop,
                    blurredDesktop);
                workspace.SelectedSession!.Interaction.CancelCredentialCommand.Execute(null);
                await credentialTask.WaitAsync(TimeSpan.FromSeconds(5));

                var changedKeyTask = workspace.ConnectHostAsync(changedKeyHost);
                await WaitUntilAsync(
                    () => workspace.SelectedSession?.Interaction.IsHostKeyDialogOpen == true,
                    "The changed host key dialog did not open for the screenshot.");
                Dispatcher.UIThread.RunJobs();
                SaveScreenshot(
                    window,
                    snapshotDirectory,
                    "ssh-host-key-dialog",
                    desktop,
                    blurredDesktop);
                workspace.SelectedSession!.Interaction.ConfirmHostKeyCommand.Execute(null);
                await changedKeyTask.WaitAsync(TimeSpan.FromSeconds(5));
            }
            finally
            {
                try
                {
                    await workspace.DisposeAsync();
                    window.Close();
                    Dispatcher.UIThread.RunJobs();
                }
                finally
                {
                    Palette.Apply(dark: false);
                    Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
                }
            }
        });
    }

    private static async Task<HostConnectionException> CaptureExceptionAsync(
        Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (HostConnectionException exception)
        {
            return exception;
        }

        throw new AssertFailedException("The expected host connection exception was not thrown.");
    }

    private static HostProfile CreateHost(string name, string address)
    {
        return new HostProfile
        {
            Name = name,
            Address = address,
            Port = 22,
            Username = "operator",
            Protocol = ConnectionProtocol.Ssh,
            Tags = [],
            Notes = string.Empty
        };
    }

    private static SshSessionRuntime GetRuntime(SshSessionTabViewModel session)
    {
        var field = typeof(SshSessionTabViewModel).GetField(
            "_runtime",
            BindingFlags.Instance | BindingFlags.NonPublic);
        return field?.GetValue(session) as SshSessionRuntime
            ?? throw new AssertFailedException("The SSH runtime was not available.");
    }

    private static void UseTestTheme()
    {
        Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
        Palette.Apply(dark: false);
    }

    private static void UseScreenshotTheme()
    {
        Strings.UseCulture(CultureInfo.GetCultureInfo("zh-Hans"));
        Palette.Apply(dark: false);
    }

    private static TerminalRgb ReadTerminalColor(string key)
    {
        var brush = (ISolidColorBrush)Application.Current!.Resources[key]!;
        return new TerminalRgb(brush.Color.R, brush.Color.G, brush.Color.B);
    }

    private static IEnumerable<ResizablePanels> TerminalSplits(Window window) =>
        FindNamed<ContentControl>(window, "LayoutHost").GetVisualDescendants().OfType<ResizablePanels>();

    private static T FindNamed<T>(Control root, string name)
        where T : Control
    {
        return root.GetVisualDescendants()
            .OfType<T>()
            .Single(control => control.Name == name);
    }

    private static Arc.TabItem FindSelectedTab(Arc.Tabs tabs)
    {
        var selected = tabs.GetVisualDescendants()
            .OfType<Arc.TabItem>()
            .SingleOrDefault(tab => tab.IsSelected);
        if (selected is null)
        {
            throw new AssertFailedException(
                "The native tabs have no selected tab.");
        }

        Assert.IsTrue(
            ReferenceEquals(selected.DataContext, tabs.SelectedItem),
            "The selected native tab does not match the selected session.");
        return selected;
    }

    private static Avalonia.Controls.Button? FindSelectedTabCloseButton(
        Arc.Tabs tabs)
    {
        return FindSelectedTab(tabs)
            .GetVisualDescendants()
            .OfType<Avalonia.Controls.Button>()
            .SingleOrDefault(button => button.Name == Arc.TabItem.CloseButtonPart);
    }

    private static bool IsSelectedTabFullyVisible(Arc.Tabs tabs)
    {
        var selected = tabs.GetVisualDescendants()
            .OfType<Arc.TabItem>()
            .SingleOrDefault(tab => tab.IsSelected);
        var viewport = tabs.GetVisualDescendants()
            .OfType<ScrollViewer>()
            .SingleOrDefault(control => control.Name == Arc.Tabs.ListViewportPart);
        if (selected is null ||
            viewport is null ||
            !selected.IsEffectivelyVisible ||
            !viewport.IsEffectivelyVisible ||
            selected.Bounds.Width <= 0 ||
            viewport.Viewport.Width <= 0 ||
            selected.TranslatePoint(new Point(0, 0), viewport) is not { } origin)
        {
            return false;
        }

        var left = origin.X;
        var right = left + selected.Bounds.Width;
        return left >= -1 &&
            right <= viewport.Viewport.Width + 1;
    }

    private static async Task WaitUntilSelectedTabAsync(
        Arc.Tabs tabs,
        SshSessionTabViewModel expected)
    {
        await WaitUntilAsync(
            () => ReferenceEquals(tabs.SelectedItem, expected) &&
                tabs.GetVisualDescendants()
                    .OfType<Arc.TabItem>()
                    .Any(tab =>
                        tab.IsSelected &&
                        ReferenceEquals(tab.DataContext, expected)) &&
                IsSelectedTabFullyVisible(tabs),
            $"The native tabs did not select and reveal '{expected.TabTitle}'.");
    }

    private static void ClickButton(
        Window window,
        Avalonia.Controls.Button button)
    {
        Dispatcher.UIThread.RunJobs();
        Assert.IsTrue(
            TryGetHittableButtonPoint(window, button, out var point),
            "The native button is not hittable at its centre.");
        window.MouseDown(
            point,
            Avalonia.Input.MouseButton.Left,
            RawInputModifiers.None);
        window.MouseUp(
            point,
            Avalonia.Input.MouseButton.Left,
            RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();
    }

    private static bool TryGetHittableButtonPoint(
        Window window,
        Avalonia.Controls.Button button,
        out Point point)
    {
        point = default;
        if (!button.IsEffectivelyVisible ||
            !button.IsEnabled ||
            !button.IsHitTestVisible ||
            button.Bounds.Width <= 0.5 ||
            button.Bounds.Height <= 0.5 ||
            button.TranslatePoint(
                new Point(
                    button.Bounds.Width / 2,
                    button.Bounds.Height / 2),
                window) is not { } centre)
        {
            return false;
        }

        point = centre;
        var hit = window.InputHitTest(point) as Visual;
        return hit is not null &&
            (ReferenceEquals(hit, button) ||
             hit.GetVisualAncestors().Any(ancestor =>
                 ReferenceEquals(ancestor, button)));
    }

    private static void CaptureTabOverflowScreenshot(
        Window window,
        string directory,
        string fileName)
    {
        Dispatcher.UIThread.RunJobs();
        using var frame = window.CaptureRenderedFrame();
        if (frame is null)
        {
            Assert.Fail($"No rendered frame was captured for {fileName}.");
            return;
        }

        Assert.AreEqual(OverflowWindowWidth, frame.PixelSize.Width, $"{fileName} width");
        Assert.AreEqual(OverflowWindowHeight, frame.PixelSize.Height, $"{fileName} height");
        var path = Path.Combine(directory, fileName);
        frame.Save(path);
        Assert.IsTrue(
            new FileInfo(path).Length > 1_024,
            $"{fileName} should contain rendered content.");
    }

    private static TerminalView FindTerminalView(Control root)
    {
        return root.GetVisualDescendants().OfType<TerminalView>().Single();
    }

    private static string RowText(RowSnapshot row)
    {
        var text = new StringBuilder(row.Cells.Length);
        for (var column = 0; column < row.Cells.Length; column++)
        {
            text.Append(row.TextAt(column) ?? " ");
        }

        return text.ToString();
    }

    private static bool TerminalTextRendered(
        Window window,
        WorkspaceViewModel workspace,
        int paneCount,
        string text)
    {
        return workspace.SelectedSession is { } session &&
            session.Panes.Count == paneCount &&
            window.GetVisualDescendants()
                .OfType<SshTerminalPaneView>()
                .Count() == paneCount &&
            session.Panes.All(pane =>
                pane.Snapshot is { } snapshot &&
                snapshot.Rows.Any(row => RowText(row).Contains(
                    text,
                    StringComparison.Ordinal)));
    }

    private static DirectoryInfo FindRepositoryRoot()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null &&
               !File.Exists(Path.Combine(directory.FullName, "NestDeck.slnx")))
        {
            directory = directory.Parent;
        }

        return directory
            ?? throw new AssertFailedException("The repository root was not found.");
    }

    private static string GetSnapshotDirectory()
    {
        var snapshotDirectory = Path.Combine(
            FindRepositoryRoot().FullName,
            "artifacts",
            "ui-snapshots");
        Directory.CreateDirectory(snapshotDirectory);
        return snapshotDirectory;
    }

    private static void CaptureCurrentRequestScreenshot(
        Window window,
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
        var directory = Path.Combine(
            FindRepositoryRoot().FullName,
            "artifacts",
            "verify",
            "current-request-20261209",
            "screenshots");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, fileName);
        frame.Save(path);
        Assert.IsTrue(
            new FileInfo(path).Length > 1_024,
            $"{fileName} did not contain a rendered frame.");
    }

    private static Bitmap? TryLoadPrototypeWallpaper()
    {
        var path = Path.Combine(
            FindRepositoryRoot().FullName,
            "docs",
            "dev",
            "newui",
            "assets",
            "rdp-desktop.jpg");
        if (!File.Exists(path))
        {
            return null;
        }

        using var stream = File.OpenRead(path);
        return new Bitmap(stream);
    }

    private static void SaveScreenshot(
        Window window,
        string directory,
        string name,
        Bitmap desktop,
        Bitmap blurredDesktop)
    {
        Dispatcher.UIThread.RunJobs();
        var frameSize = new PixelSize(
            (int)Math.Round(window.ClientSize.Width),
            (int)Math.Round(window.ClientSize.Height));
        Assert.AreEqual(
            (int)PrototypeWindowWidth,
            frameSize.Width,
            $"{name} width");
        Assert.AreEqual(
            (int)PrototypeWindowHeight,
            frameSize.Height,
            $"{name} height");

        using var frame = new RenderTargetBitmap(frameSize);
        frame.Render(window);
        frame.Save(
            Path.Combine(directory, $"{name}-raw.png"),
            PngBitmapEncoderOptions.Default);

        using var composite = new RenderTargetBitmap(PrototypeDesktopSize);
        var bounds = new Rect(desktop.Size);
        var destination = new Rect(
            PrototypeWindowMargin,
            PrototypeWindowMargin,
            frameSize.Width,
            frameSize.Height);
        using (var draw = composite.CreateDrawingContext())
        {
            draw.DrawImage(desktop, bounds);
            draw.DrawRectangle(Brushes.Transparent, null, destination, 9, 9,
                BoxShadows.Parse("0 5 15 0 #5F091322"));
            using (draw.PushClip(new RoundedRect(destination, 9)))
            {
                draw.DrawImage(blurredDesktop, bounds);
                draw.DrawImage(frame, destination);
            }

            draw.DrawRectangle(null, new Pen(SolidColorBrush.Parse("#80AEC0D0"), 1),
                destination, 9, 9);
        }

        composite.Save(
            Path.Combine(directory, $"{name}-desktop.png"),
            PngBitmapEncoderOptions.Default);
    }

    private static RenderTargetBitmap RenderScreenshotDesktop()
    {
        using var wallpaper = TryLoadPrototypeWallpaper();
        var desktop = new RenderTargetBitmap(PrototypeDesktopSize);
        var bounds = new Rect(desktop.Size);
        using var draw = desktop.CreateDrawingContext();
        if (wallpaper is not null)
        {
            draw.DrawImage(wallpaper, new Rect(144, 20, 1240, 790), bounds);
        }
        else
        {
            draw.FillRectangle(SolidColorBrush.Parse("#D8EAF3"), bounds);
        }

        return desktop;
    }

    private static RenderTargetBitmap BlurScreenshotDesktop(Bitmap desktop)
    {
        var background = new Image
        {
            Source = desktop,
            Width = desktop.Size.Width,
            Height = desktop.Size.Height,
            Stretch = Stretch.Fill,
            Effect = new BlurEffect { Radius = 26 }
        };
        background.Measure(desktop.Size);
        background.Arrange(new Rect(desktop.Size));
        var blurred = new RenderTargetBitmap(PrototypeDesktopSize);
        blurred.Render(background);
        return blurred;
    }

    private static SKBitmap DecodeFrame(RenderTargetBitmap frame)
    {
        using var stream = new MemoryStream();
        frame.Save(stream, PngBitmapEncoderOptions.Default);
        stream.Position = 0;
        return SKBitmap.Decode(stream)
            ?? throw new AssertFailedException("The rendered frame could not be decoded.");
    }

    private static SKColor SampleCenter(SKBitmap bitmap, Rect bounds)
    {
        var x = Math.Clamp(
            (int)Math.Round(bounds.Center.X),
            0,
            bitmap.Width - 1);
        var y = Math.Clamp(
            (int)Math.Round(bounds.Center.Y),
            0,
            bitmap.Height - 1);
        return bitmap.GetPixel(x, y);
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

    private static void AssertRgb(
        SKColor color,
        byte red,
        byte green,
        byte blue,
        string label)
    {
        Assert.IsTrue(
            Math.Abs(color.Red - red) <= 2 &&
            Math.Abs(color.Green - green) <= 2 &&
            Math.Abs(color.Blue - blue) <= 2,
            $"{label} RGB was {color.Red},{color.Green},{color.Blue}.");
    }

    private static async Task RunUiAsync(Func<Task> action)
    {
        await UiTestRunner.RunAsync(action);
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

    private sealed class SharedSftpConnection(FakeSshTerminalChannel channel, Func<UiSftpDirectorySession> create)
        : FakeSshSessionConnection(channel), ISshFileSessionConnection
    {
        public List<UiSftpDirectorySession> Sessions { get; } = [];

        public ValueTask<ISftpDirectorySession> OpenSftpAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var session = create();
            Sessions.Add(session);
            return ValueTask.FromResult<ISftpDirectorySession>(session);
        }
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }
}
