using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.TextInput;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.AI;
using NestDeck.Core.AI;
using NestDeck.Core.Connections;
using NestDeck.Core.Hosts;
using NestDeck.Core.Security;
using NestDeck.Security;
using NestDeck.Services.Ai;
using NestDeck.Services.Hosts;
using NestDeck.Models.Settings;
using NestDeck.Platform;
using NestDeck.Resources;
using NestDeck.Styles;
using NestDeck.ViewModels.Sessions;
using NestDeck.ViewModels.Settings;
using NestDeck.ViewModels.Workspace;
using NestDeck.Views.Sessions;
using TKCode.Terminal.Avalonia;

namespace NestDeck.UI.Tests;

[TestClass]
public sealed class SshInlineTaskUiTests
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
    [DataRow(0)]
    [DataRow(1)]
    public async Task InlineTask_FillsCommandWithoutExecutingAndContinuesAfterUserEnter(int pauseInterval)
    {
        var host = await _service.CreateAsync(CreateHost());
        var channel = new FakeSshTerminalChannel(
            "\u001b]133;A\a$ \u001b]133;B\a");
        var factory = new UiSshConnectionFactory();
        factory.EnqueueConnection(new FakeSshSessionConnection(channel));

        await UiTestRunner.RunAsync(async () =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("zh-Hans"));
            Palette.Apply(dark: pauseInterval == 0);
            using var secrets = new UiMemorySecretStore();
            using var models = new AiModelCatalogClient();
            var redactor = new SensitiveTextRedactor();
            var settings = new AiSettingsService(
                Path.Combine(_testDirectory, "ai.db"),
                secrets,
                models,
                redactor);
            using var key = SecretMaterial.FromString(
                string.Join('-', "inline", "task", "test", "key"));
            await settings.SaveAsync(
                new AiSettingsEdit(
                    "https://ai.example.test/v1",
                    "inline-task-test",
                    AiProtocol.OpenAiChatCompletions,
                    enableInlineTask: true,
                    pauseEverySteps: pauseInterval,
                    maxToolsPerReply: 5),
                AiKeyChange.Replace,
                key);
            var releaseAnalysis = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var streamer = new InlineTaskStreamer { SecondReplyGate = releaseAnalysis.Task };
            streamer.Replies.Enqueue(
                """{"explanation":"查看各容器当前的内存用量","command":"docker stats --no-stream"}""");
            streamer.Replies.Enqueue(
                """{"explanation":"worker uses the most memory at 612 MiB, compared with api at 128 MiB.","command":null}""");
            streamer.Replies.Enqueue(
                """{"explanation":"No further changes","command":null}""");
            streamer.Replies.Enqueue(
                """{"explanation":"The worker is using 612 MiB.","command":null}""");
            var chat = new AiChatService(
                settings,
                streamer,
                redactor,
                new ConversationAliasRegistry());
            using var aiSettings = new AiSettingsViewModel(settings);
            aiSettings.BeginSettings();
            await aiSettings.ActivateAsync();
            aiSettings.EndSettings();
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
            Window? window = null;
            try
            {
                await workspace.ConnectHostAsync(host);
                var pane = ((SshSessionTabViewModel)workspace.SelectedSession!)
                    .Panes[0];
                var view = new SshTerminalPaneView
                {
                    DataContext = pane,
                };
                window = new Window
                {
                    Width = 1200,
                    Height = 800,
                    DataContext = workspace,
                    Content = view,
                };
                window.Show();
                await WaitUntilAsync(
                    () => pane.CanCompleteInput &&
                          window.GetVisualDescendants().OfType<TerminalView>()
                              .Any(static terminal => terminal.IsFocused),
                    "The terminal did not receive focus at a primary prompt.");

                const string staleDraft = "stale";
                window.KeyTextInput(staleDraft);
                await WaitUntilAsync(
                    () => pane.GetInlineTaskDraft() == staleDraft,
                    "The terminal draft was not captured before opening the inline task.");
                window.KeyPress(
                    Key.Enter,
                    RawInputModifiers.Alt,
                    PhysicalKey.Enter,
                    string.Empty);
                window.KeyRelease(
                    Key.Enter,
                    RawInputModifiers.Alt,
                    PhysicalKey.Enter,
                    string.Empty);
                await WaitUntilAsync(
                    () => view.IsInlineTaskInputOpen &&
                          view.IsInlineTaskInputFocused,
                    "Alt+Enter did not open the inline task input.");

                var requestInput = view.FindControl<TKCode.Arc.Input>(
                    "InlineTaskInput")!;
                Assert.AreEqual(staleDraft, requestInput.Text);
                for (var index = 0; index < staleDraft.Length; index++)
                {
                    window.KeyPress(
                        Key.Back,
                        RawInputModifiers.None,
                        PhysicalKey.Backspace,
                        string.Empty);
                    window.KeyRelease(
                        Key.Back,
                        RawInputModifiers.None,
                        PhysicalKey.Backspace,
                        string.Empty);
                }

                await WaitUntilAsync(
                    () => string.IsNullOrEmpty(requestInput.Text),
                    "Normal keyboard input did not clear the terminal draft from the task input.");
                const string question = "哪个容器占用的内存最多？";
                window.KeyTextInput(question);
                await WaitUntilAsync(
                    () => requestInput.Text == question,
                    "Normal keyboard input did not reach the inline task.");
                var writesBeforeTask = channel.Writes.Count;
                window.KeyPress(
                    Key.Enter,
                    RawInputModifiers.None,
                    PhysicalKey.Enter,
                    string.Empty);
                window.KeyRelease(
                    Key.Enter,
                    RawInputModifiers.None,
                    PhysicalKey.Enter,
                    string.Empty);
                await WaitUntilAsync(
                    () => view.InlineTaskStateName == "WaitingForExecution",
                    "The generated command did not reach the approval state.");

                var beforeExecution = ScreenText(pane);
                StringAssert.Contains(beforeExecution, "✦ " + question);
                StringAssert.Contains(beforeExecution, "✦ 查看各容器当前的内存用量");
                Assert.AreEqual(1, streamer.Requests.Count);
                channel.EmitOutput("docker stats --no-stream");
                await WaitUntilAsync(
                    () => ScreenText(pane).Contains("$ docker stats --no-stream", StringComparison.Ordinal),
                    "The echoed command did not reach the terminal.");
                Assert.AreEqual(
                    "WaitingForExecution",
                    view.InlineTaskStateName,
                    "Remote command echo cleared the approval state.");
                AssertInlineStatusAtLine(view, "$ docker stats --no-stream", "AiSshInlineTaskWaiting", thinking: false);
                if (pauseInterval == 0)
                {
                    CaptureScreenshot(window, CurrentRequestScreenshotDirectory(),
                        "ssh-inline-press-enter.png", 1200, 800);
                    var terminal = view.FindControl<TerminalView>("Terminal")!;
                    var actions = view.FindControl<Grid>("InlineTaskActions")!;
                    bool GridFitsViewport()
                    {
                        var grid = terminal.GridSizeFor(terminal.Bounds.Size);
                        return Math.Abs(terminal.Bounds.Width - window.ClientSize.Width) <= 0.5 &&
                               terminal.Snapshot!.Columns == grid.Columns && terminal.Snapshot.Rows.Length == grid.Rows;
                    }

                    window.Width = 300;
                    await WaitUntilAsync(GridFitsViewport, "The narrow terminal did not finish resizing.");
                    Dispatcher.UIThread.RunJobs();
                    var origin = actions.TranslatePoint(default, terminal);
                    Assert.IsNotNull(origin);
                    var hint = new Rect(origin.Value, actions.Bounds.Size);
                    var commandRow = terminal.CellBounds(0, terminal.Snapshot!.Cursor.Row, terminal.Snapshot.Columns);
                    Assert.IsFalse(hint.Intersects(commandRow), $"The hint {hint} covers the command row {commandRow}.");
                    AssertRectInside(hint, new Rect(terminal.Bounds.Size), "narrow terminal hint");
                    window.Width = 1200;
                    await WaitUntilAsync(GridFitsViewport, "The terminal did not expand again.");
                    AssertInlineStatusAtLine(view, "$ docker stats --no-stream", "AiSshInlineTaskWaiting", thinking: false);
                }
                var recordId = pane.GetInlineTaskCommandRecordId();
                Assert.IsNotNull(recordId, "The terminal did not create a command record.");
                var taskWriteBytes = channel.Writes
                    .Skip(writesBeforeTask)
                    .SelectMany(static write => write)
                    .ToArray();
                Assert.AreEqual(
                    staleDraft.Length,
                    taskWriteBytes.Count(static value => value == 0x7f),
                    "The generated command did not backspace the existing terminal draft.");
                var firstCommandWrites = ChannelText(channel);
                StringAssert.EndsWith(
                    StripCsiSequences(firstCommandWrites),
                    "docker stats --no-stream");
                Assert.IsFalse(
                    firstCommandWrites.Contains('\r'),
                    "The generated command was executed before the user pressed Enter.");
                Assert.IsFalse(
                    firstCommandWrites.Contains(
                        "查看各容器当前的内存用量",
                        StringComparison.Ordinal),
                    "Local model explanation was sent to the remote terminal.");
                await WaitUntilAsync(
                    () => window.GetVisualDescendants().OfType<TerminalView>()
                        .Any(static terminal => terminal.IsFocused),
                    "The terminal did not regain focus after the task request.");

                var writesBeforeExecution = channel.Writes.Count;
                window.KeyPress(
                    Key.Enter,
                    RawInputModifiers.None,
                    PhysicalKey.Enter,
                    string.Empty);
                window.KeyRelease(
                    Key.Enter,
                    RawInputModifiers.None,
                    PhysicalKey.Enter,
                    string.Empty);
                await WaitUntilAsync(
                    () => channel.Writes.Count > writesBeforeExecution,
                    "The approved command did not reach the terminal.");
                Assert.AreEqual(
                    "\r",
                    Encoding.UTF8.GetString(
                        channel.Writes[writesBeforeExecution]
                            .ToArray()));
                await WaitUntilAsync(
                    () => view.InlineTaskStateName == "Observing",
                    "The terminal did not start observing the approved command.");
                Assert.IsFalse(view.FindControl<TextBlock>("InlineTaskReturnGlyph")!.IsEffectivelyVisible);

                var terminalView = view.FindControl<TerminalView>("Terminal")!;
                var point = terminalView.TranslatePoint(terminalView.CellBounds(0, 0, 1).Center, window)!.Value;
                window.MouseDown(point, MouseButton.Left);
                window.MouseUp(point, MouseButton.Left);
                Assert.AreEqual("Observing", view.InlineTaskStateName);

                channel.EmitOutput("\r\n\u001b]133;C\aNAME     MEM\r\napi      128 MiB\r\n");
                channel.EmitOutput("worker   612 MiB\r\n\u001b]133;D;0\a");
                await WaitUntilAsync(
                    () => pane.ReadCompletedInlineTaskCommand(recordId.Value, 6000) is not null,
                    "The shell did not finish the submitted command.");
                Assert.AreEqual("Observing", view.InlineTaskStateName);
                Assert.AreEqual(1, streamer.Requests.Count);
                channel.EmitOutput("\u001b]7;file:///work\a\u001b]133;A\a$ ");
                await WaitUntilAsync(() => pane.GetShellWorkingDirectory() == "/work", "Missing shell directory.");
                Assert.IsFalse(pane.CanCompleteInput);
                channel.EmitOutput("\u001b]133;B\a");

                if (pauseInterval > 0)
                {
                    await WaitUntilAsync(() => view.InlineTaskStateName == "Paused", "The task did not pause.");
                    var continueButton = view.FindControl<TKCode.Arc.Button>("InlineTaskContinueButton")!;
                    Assert.IsTrue(continueButton.IsVisible);
                    AssertInlineButtonTextFits(continueButton);
                    continueButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                }

                await WaitUntilAsync(() => streamer.Requests.Count == 2, "No request to analyze the completed command.");
                AssertInlineStatusAtLine(view, "worker   612 MiB", "AiSshInlineTaskAnalyzing", thinking: true);
                if (pauseInterval == 0)
                {
                    CaptureScreenshot(window, CurrentRequestScreenshotDirectory(),
                        "ssh-inline-analyzing.png", 1200, 800);
                }
                var stopButton = view.FindControl<TKCode.Arc.Button>("InlineTaskStopButton")!;
                AssertInlineButtonTextFits(stopButton);
                stopButton.Focus();
                Assert.IsTrue(stopButton.IsFocused);
                releaseAnalysis.SetResult();
                await WaitUntilAsync(
                    () => view.InlineTaskStateName == "Completed",
                    "The analysis did not reach the terminal while the Stop button had focus.");
                Assert.AreEqual(2, streamer.Requests.Count);
                var transcript = ScreenText(pane);
                const string conclusion = "✦ worker uses the most memory at 612 MiB, compared with api at 128 MiB.";
                StringAssert.Contains(transcript, conclusion);
                StringAssert.Contains(transcript, "worker   612 MiB");
                Assert.IsTrue(transcript.IndexOf("worker   612 MiB", StringComparison.Ordinal) <
                    transcript.IndexOf(conclusion, StringComparison.Ordinal));
                Assert.DoesNotContain("✦", pane.ReadCompletedInlineTaskCommand(recordId.Value, 6000)!.Output);
                Assert.IsFalse(view.FindControl<Grid>("InlineTaskActions")!.IsVisible);
                Assert.IsFalse(view.FindControl<TKCode.Arc.ProgressRing>("InlineTaskProgress")!.IsIndeterminate);
                var executionWrites = Encoding.UTF8.GetString(channel.Writes
                    .Skip(writesBeforeExecution).SelectMany(bytes => bytes).ToArray());
                Assert.AreEqual("\r", StripCsiSequences(executionWrites),
                    "Only the user's Enter and terminal focus reports may go to SSH.");
                using var observation = System.Text.Json.JsonDocument.Parse(
                    streamer.Requests[1].Messages[^1].Content);
                Assert.AreEqual(
                    "docker stats --no-stream",
                    observation.RootElement
                        .GetProperty("lastCommand")
                        .GetString());
                Assert.AreEqual(
                    0,
                    observation.RootElement
                        .GetProperty("exitCode")
                        .GetInt32());
                var output = observation.RootElement.GetProperty("lastOutput").GetString()!;
                StringAssert.Contains(output, "api      128 MiB");
                StringAssert.Contains(output, "worker   612 MiB");
                Assert.IsFalse(output.Contains('$') || output.Contains('\u001b'));
                await WaitUntilAsync(() => view.IsInlineTaskInputFocused, "The reply did not offer follow-up input.");
                Assert.AreEqual(conclusion[2..], view.FindControl<SelectableTextBlock>("InlineReplyText")!.Text);
                CaptureScreenshot(window, CurrentRequestScreenshotDirectory(),
                    $"ssh-inline-terminal-analysis-{(pauseInterval == 0 ? "dark" : "light")}.png", 1200, 800);
                window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, string.Empty);
                window.KeyRelease(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, string.Empty);
                await WaitUntilAsync(() => !view.IsInlineTaskInputOpen &&
                    view.FindControl<TerminalView>("Terminal")!.IsFocused, "Closing the reply did not restore focus.");
                pane.SelectText(new(0, 4), new(17, 5));

                window.KeyPress(
                    Key.Enter,
                    RawInputModifiers.Alt,
                    PhysicalKey.Enter,
                    string.Empty);
                window.KeyRelease(
                    Key.Enter,
                    RawInputModifiers.Alt,
                    PhysicalKey.Enter,
                    string.Empty);
                await WaitUntilAsync(
                    () => view.IsInlineTaskInputOpen &&
                          view.IsInlineTaskInputFocused,
                    "A completed inline task could not start a new request.");
                var quote = view.FindControl<TextBlock>("InlineQuoteText")!.Text!;
                StringAssert.Contains(quote, "worker");
                Assert.AreEqual(Strings.Format("AiInlineQuote", 2), view.FindControl<TextBlock>("InlineQuoteCount")!.Text);
                window.KeyTextInput("verify the files");
                window.KeyPress(
                    Key.Enter,
                    RawInputModifiers.None,
                    PhysicalKey.Enter,
                    string.Empty);
                window.KeyRelease(
                    Key.Enter,
                    RawInputModifiers.None,
                    PhysicalKey.Enter,
                    string.Empty);
                await WaitUntilAsync(
                    () => view.InlineTaskStateName == "Completed" &&
                          ScreenText(pane).Contains("✦ No further changes", StringComparison.Ordinal),
                    "The completed inline task did not restart with a fresh conversation.");
                Assert.AreEqual(3, streamer.Requests.Count);
                using var selected = System.Text.Json.JsonDocument.Parse(streamer.Requests[2].Messages[^1].Content);
                Assert.AreEqual(quote, selected.RootElement.GetProperty("quotedOutput").GetString());
                Assert.IsFalse(selected.RootElement.TryGetProperty("previousAnswer", out _));
                await WaitUntilAsync(() => view.IsInlineTaskInputFocused, "The quoted reply did not receive focus.");
                CaptureScreenshot(window, CurrentRequestScreenshotDirectory(),
                    $"ssh-inline-quote-{(pauseInterval == 0 ? "dark" : "light")}.png", 1200, 800);
                var shortcuts = view.FindControl<WrapPanel>("InlineShortcuts")!;
                shortcuts.Children.OfType<TKCode.Arc.Button>().First().RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.AreEqual(Strings.Get("AiInlineLogs"), requestInput.Text);
                Assert.AreEqual(3, streamer.Requests.Count);
                window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, string.Empty);
                window.KeyRelease(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, string.Empty);
                await WaitUntilAsync(() => streamer.Requests.Count == 4 && view.InlineTaskStateName == "Completed",
                    "The follow-up did not finish.");
                using var follow = System.Text.Json.JsonDocument.Parse(streamer.Requests[3].Messages[^1].Content);
                Assert.AreEqual(quote, follow.RootElement.GetProperty("quotedOutput").GetString());
                var history = streamer.Requests[3].Messages;
                Assert.AreEqual(7, history.Count);
                Assert.IsTrue(streamer.Requests.All(request => request.ConversationId == streamer.Requests[0].ConversationId));
                Assert.AreEqual(streamer.Requests[0].Messages[0], history[0]);
                StringAssert.Contains(history[1].Content, "docker stats --no-stream");
                StringAssert.Contains(history[5].Content, "No further changes");
            }
            finally
            {
                window?.Close();
                await workspace.DisposeAsync();
                UseTestTheme();
            }
        });
    }

    [TestMethod]
    public async Task SshAssistance_CapturesCompletionPopoverAndPausedTaskInBothThemes()
    {
        var lightHost = await _service.CreateAsync(CreateHost() with
        {
            Name = "atlas-prod-01",
            Username = "ops",
        });
        var darkHost = await _service.CreateAsync(CreateHost() with
        {
            Name = "atlas-prod-01",
            Address = "192.0.2.91",
            Username = "ops",
        });
        var factory = new UiSshConnectionFactory();
        var channels = new[]
        {
            new FakeSshTerminalChannel(
                "\u001b]133;A\aops@atlas-prod-01:~$ \u001b]133;B\a"),
            new FakeSshTerminalChannel(
                "\u001b]133;A\aops@atlas-prod-01:~$ \u001b]133;B\a"),
        };
        foreach (var channel in channels)
        {
            factory.EnqueueConnection(
                new FakeSshSessionConnection(channel));
        }

        await UiTestRunner.RunAsync(async () =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("zh-Hans"));
            using var secrets = new UiMemorySecretStore();
            using var models = new AiModelCatalogClient();
            var redactor = new SensitiveTextRedactor();
            var settings = new AiSettingsService(
                Path.Combine(_testDirectory, "ai.db"),
                secrets,
                models,
                redactor);
            using var key = SecretMaterial.FromString(
                string.Join('-', "inline", "task", "screenshot", "key"));
            await settings.SaveAsync(
                new AiSettingsEdit(
                    "https://ai.example.test/v1",
                    "inline-task-test",
                    AiProtocol.OpenAiChatCompletions,
                    enableInlineTask: true,
                    enableSshInlineCompletion: true,
                    pauseEverySteps: 1,
                    maxToolsPerReply: 5),
                AiKeyChange.Replace,
                key);
            var streamer = new InlineTaskStreamer();
            foreach (var _ in channels)
            {
                streamer.Replies.Enqueue("cker");
                streamer.Replies.Enqueue(
                    """{"explanation":"列出当前目录文件","command":"ls -la"}""");
            }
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
            Window? window = null;
            try
            {
                var view = new SshTerminalPaneView();
                var inlinePopover = view.FindControl<TKCode.Arc.Popover>(
                    "InlineTaskPopover")!;
                Assert.IsNull(view.Effect);
                window = new Window
                {
                    Width = 1200,
                    Height = 800,
                    DataContext = workspace,
                    Content = view,
                };
                window.Show();
                var screenshotDirectory = CurrentRequestScreenshotDirectory();

                for (var dark = 0; dark < 2; dark++)
                {
                    window.Width = 1200;
                    window.Height = 800;
                    Palette.Apply(dark: dark == 1);
                    await workspace.ConnectHostAsync(dark == 0 ? lightHost : darkHost);
                    var pane = ((SshSessionTabViewModel)workspace.SelectedSession!)
                        .Panes[0];
                    view.DataContext = pane;
                    await WaitUntilAsync(
                        () => pane.CanCompleteInput &&
                              window.GetVisualDescendants().OfType<TerminalView>()
                                  .Any(static terminal => terminal.IsFocused),
                        "The terminal did not become ready for screenshots.");
                    await WaitUntilAsync(
                        () => view.InlineRuntimeSettings is
                        {
                            Enabled: true,
                            EnableSshInlineCompletion: true,
                        },
                        "The inline completion settings did not load.");

                    var channel = channels[dark];
                    var writesBefore = channel.Writes.Count;
                    window.KeyTextInput("do");
                    await WaitUntilAsync(
                        () => view.FindControl<StackPanel>("CompletionRows")!
                            .Children.Count > 0,
                        "The command completion surface did not render.");
                    await WaitUntilAsync(
                        () => channel.Writes.Count > writesBefore,
                        "The screenshot draft did not reach the terminal.");
                    channel.EmitOutput("do");
                    await WaitUntilAsync(
                        () => view.InlineCompletionSuffix == "cker",
                        "The AI inline completion suffix did not render.");
                    Dispatcher.UIThread.RunJobs();
                    var completionRows =
                        view.FindControl<StackPanel>("CompletionRows")!;
                    Assert.IsTrue(
                        completionRows.Children
                            .SelectMany(row => row.GetVisualDescendants())
                            .OfType<TextBlock>()
                            .Any(text => text.Text == "适用于容器的自给式运行时"),
                        "The completion surface did not render the built-in Chinese description.");
                    CaptureScreenshot(
                        window,
                        screenshotDirectory,
                        $"ssh-assistance-completion-do-{(dark == 0 ? "light" : "dark")}-1200x800.png",
                        1200,
                        800);

                    window.KeyPress(
                        Key.Escape,
                        RawInputModifiers.None,
                        PhysicalKey.Escape,
                        string.Empty);
                    window.KeyRelease(
                        Key.Escape,
                        RawInputModifiers.None,
                        PhysicalKey.Escape,
                        string.Empty);
                    window.KeyPress(
                        Key.Enter,
                        RawInputModifiers.Alt,
                        PhysicalKey.Enter,
                        string.Empty);
                    window.KeyRelease(
                        Key.Enter,
                        RawInputModifiers.Alt,
                        PhysicalKey.Enter,
                        string.Empty);
                    await WaitUntilAsync(
                        () => view.IsInlineTaskInputOpen &&
                              view.IsInlineTaskInputFocused,
                        "The inline task popover did not open for screenshots.");
                    var inlineInput =
                        view.FindControl<TKCode.Arc.Input>("InlineTaskInput")!;
                    Assert.AreEqual("do", inlineInput.Text);
                    for (var index = 0; index < "do".Length; index++)
                    {
                        window.KeyPress(
                            Key.Back,
                            RawInputModifiers.None,
                            PhysicalKey.Backspace,
                            string.Empty);
                        window.KeyRelease(
                            Key.Back,
                            RawInputModifiers.None,
                            PhysicalKey.Backspace,
                            string.Empty);
                    }

                    await WaitUntilAsync(
                        () => string.IsNullOrEmpty(inlineInput.Text),
                        "Normal keyboard input did not clear the terminal draft.");
                    window.KeyTextInput("列出当前目录文件");
                    await WaitUntilAsync(
                        () => inlineInput.Text == "列出当前目录文件",
                        "Normal input did not reach the inline task.");
                    CaptureScreenshot(
                        window,
                        screenshotDirectory,
                        $"ssh-assistance-inline-popover-{(dark == 0 ? "light" : "dark")}-1200x800.png",
                        1200,
                        800);

                    window.Width = 900;
                    window.Height = 600;
                    await WaitUntilAsync(
                        () => Math.Abs(window.ClientSize.Width - 900) < 0.5 &&
                              Math.Abs(window.ClientSize.Height - 600) < 0.5,
                        "The inline task Popover capture did not reach 900x600.");
                    Dispatcher.UIThread.RunJobs();
                    Assert.IsNotNull(
                        inlinePopover.Surface,
                        "The inline task Popover did not create its surface.");
                    Assert.IsTrue(
                        inlinePopover.IsOpen &&
                        inlinePopover.Surface.IsEffectivelyVisible,
                        "The inline task Popover was not visible for its minimum-size capture.");
                    Assert.IsTrue(
                        inlinePopover.Surface.Bounds.Width > 0 &&
                        inlinePopover.Surface.Bounds.Height > 0,
                        "The inline task Popover surface had no rendered size.");
                    var popoverOrigin = inlinePopover.Surface.TranslatePoint(
                        new Point(0, 0),
                        window);
                    Assert.IsNotNull(
                        popoverOrigin,
                        "The inline task Popover was not attached to the window.");
                    AssertRectInside(
                        new Rect(popoverOrigin.Value, inlinePopover.Surface.Bounds.Size),
                        new Rect(new Point(0, 0), window.ClientSize),
                        "inline task Popover");
                    await WaitUntilAsync(
                        () => view.IsInlineTaskInputOpen &&
                              view.IsInlineTaskInputFocused,
                        "The inline task input lost focus at the minimum window size.");
                    CaptureScreenshot(
                        window,
                        screenshotDirectory,
                        $"ssh-assistance-inline-popover-{(dark == 0 ? "light" : "dark")}-900x600.png",
                        900,
                        600);

                    window.KeyPress(
                        Key.Enter,
                        RawInputModifiers.None,
                        PhysicalKey.Enter,
                        string.Empty);
                    window.KeyRelease(
                        Key.Enter,
                        RawInputModifiers.None,
                        PhysicalKey.Enter,
                        string.Empty);
                    await WaitUntilAsync(
                        () => view.InlineTaskStateName == "WaitingForExecution",
                        "The inline task command did not reach approval.");
                    await WaitUntilAsync(
                        () => window.GetVisualDescendants()
                            .OfType<TerminalView>()
                            .Any(static terminal => terminal.IsFocused),
                        "The terminal did not regain focus for command approval.");
                    window.KeyPress(
                        Key.Enter,
                        RawInputModifiers.None,
                        PhysicalKey.Enter,
                        string.Empty);
                    window.KeyRelease(
                        Key.Enter,
                        RawInputModifiers.None,
                        PhysicalKey.Enter,
                        string.Empty);
                    await WaitUntilAsync(
                        () => view.InlineTaskStateName == "Observing",
                        "The inline task did not start observing the approved command.");
                    channel.EmitOutput(
                        "\r\n\u001b]133;C\atotal 0\r\n" +
                        "\u001b]133;D;0\a" +
                        "\u001b]133;A\aops@atlas-prod-01:~$ \u001b]133;B\a");
                    await WaitUntilAsync(
                        () => view.InlineTaskStateName == "Paused",
                        "The inline task did not render the paused state.");
                    window.Width = 1200;
                    window.Height = 800;
                    Dispatcher.UIThread.RunJobs();
                    CaptureScreenshot(
                        window,
                        screenshotDirectory,
                        $"ssh-assistance-inline-paused-{(dark == 0 ? "light" : "dark")}-1200x800.png",
                        1200,
                        800);
                    window.Width = 900;
                    window.Height = 600;
                    await WaitUntilAsync(
                        () => Math.Abs(window.ClientSize.Width - 900) < 0.5 &&
                              Math.Abs(window.ClientSize.Height - 600) < 0.5,
                        "The paused inline task capture did not reach 900x600.");
                    Dispatcher.UIThread.RunJobs();
                    StringAssert.Contains(ScreenText(pane), "✦ 列出当前目录文件");
                    var inlineTaskPanel = view.FindControl<Grid>("InlineTaskActions")!;
                    Assert.IsTrue(
                        inlineTaskPanel.IsEffectivelyVisible,
                        "The inline task actions were not visible for their minimum-size capture.");
                    Assert.IsTrue(
                        inlineTaskPanel.Bounds.Width > 0 &&
                        inlineTaskPanel.Bounds.Height > 0,
                        "The inline task actions had no rendered size.");
                    var panelOrigin = inlineTaskPanel.TranslatePoint(
                        new Point(0, 0),
                        window);
                    Assert.IsNotNull(
                        panelOrigin,
                        "The inline task actions were not attached to the window.");
                    AssertRectInside(
                        new Rect(panelOrigin.Value, inlineTaskPanel.Bounds.Size),
                        new Rect(new Point(0, 0), window.ClientSize),
                        "inline task actions");
                    CaptureScreenshot(
                        window,
                        screenshotDirectory,
                        $"ssh-assistance-inline-paused-{(dark == 0 ? "light" : "dark")}-900x600.png",
                        900,
                        600);
                    await workspace.CloseSessionAsync(workspace.SelectedSession!);
                }
            }
            finally
            {
                window?.Close();
                await workspace.DisposeAsync();
                Palette.Apply(dark: false);
                Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
            }
        });
    }

    [DataTestMethod]
    [DataRow(true, false)]
    [DataRow(false, false)]
    [DataRow(false, true)]
    public async Task InlineTask_IgnoresImeAndDuplicateSubmitThenCancelsOnEditStopOrDetach(
        bool clickStop,
        bool detach)
    {
        var host = await _service.CreateAsync(CreateHost());
        var channel = new FakeSshTerminalChannel(
            "\u001b]133;A\a$ \u001b]133;B\a");
        var factory = new UiSshConnectionFactory();
        factory.EnqueueConnection(new FakeSshSessionConnection(channel));

        await UiTestRunner.RunAsync(async () =>
        {
            UseTestTheme();
            using var secrets = new UiMemorySecretStore();
            using var models = new AiModelCatalogClient();
            var redactor = new SensitiveTextRedactor();
            var settings = new AiSettingsService(
                Path.Combine(_testDirectory, "ai.db"),
                secrets,
                models,
                redactor);
            using var key = SecretMaterial.FromString(
                string.Join('-', "inline", "task", "guard", "key"));
            await settings.SaveAsync(
                new AiSettingsEdit(
                    "https://ai.example.test/v1",
                    "inline-task-test",
                    AiProtocol.OpenAiChatCompletions,
                    enableInlineTask: true,
                    maxToolsPerReply: 5),
                AiKeyChange.Replace,
                key);
            var streamer = new GuardedInlineTaskStreamer();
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
            Window? window = null;
            try
            {
                await workspace.ConnectHostAsync(host);
                var pane = ((SshSessionTabViewModel)workspace.SelectedSession!)
                    .Panes[0];
                var view = new SshTerminalPaneView
                {
                    DataContext = pane,
                };
                window = new Window
                {
                    Width = 1200,
                    Height = 800,
                    DataContext = workspace,
                    Content = view,
                };
                window.Show();
                await WaitUntilAsync(
                    () => pane.CanCompleteInput &&
                          window.GetVisualDescendants().OfType<TerminalView>()
                              .Any(static terminal => terminal.IsFocused),
                    "The terminal did not receive focus at a primary prompt.");
                channel.EmitOutput("\r\n[sudo] 密码：");
                await WaitUntilAsync(
                    () => pane.HasSensitivePrompt(),
                    "The localized password prompt was not detected.");
                window.KeyPress(
                    Key.Enter,
                    RawInputModifiers.Alt,
                    PhysicalKey.Enter,
                    string.Empty);
                window.KeyRelease(
                    Key.Enter,
                    RawInputModifiers.Alt,
                    PhysicalKey.Enter,
                    string.Empty);
                await Task.Delay(50);
                Assert.IsFalse(view.IsInlineTaskInputOpen);
                Assert.AreEqual(0, streamer.Requests.Count);

                channel.EmitOutput(
                    "\r\n\u001b]133;A\a$ \u001b]133;B\a");
                await WaitUntilAsync(
                    () => pane.CanCompleteInput &&
                          window.GetVisualDescendants().OfType<TerminalView>()
                              .Any(static terminal => terminal.IsFocused),
                    "The terminal did not recover after the password prompt.");
                var terminal = window.GetVisualDescendants()
                    .OfType<TerminalView>()
                    .Single();
                var textInput = new TextInputMethodClientRequestedEventArgs
                {
                    RoutedEvent = InputElement.TextInputMethodClientRequestedEvent,
                };
                terminal.RaiseEvent(textInput);
                Assert.IsNotNull(textInput.Client);
                textInput.Client.SetPreeditText("inspect");
                Assert.IsFalse(string.IsNullOrEmpty(terminal.Preedit));

                window.KeyPress(
                    Key.Enter,
                    RawInputModifiers.Alt,
                    PhysicalKey.Enter,
                    string.Empty);
                window.KeyRelease(
                    Key.Enter,
                    RawInputModifiers.Alt,
                    PhysicalKey.Enter,
                    string.Empty);
                await Task.Delay(50);
                Assert.IsFalse(view.IsInlineTaskInputOpen);
                Assert.AreEqual(0, streamer.Requests.Count);

                textInput.Client.SetPreeditText(string.Empty);
                window.KeyPress(
                    Key.Enter,
                    RawInputModifiers.Alt,
                    PhysicalKey.Enter,
                    string.Empty);
                window.KeyRelease(
                    Key.Enter,
                    RawInputModifiers.Alt,
                    PhysicalKey.Enter,
                    string.Empty);
                await WaitUntilAsync(
                    () => view.IsInlineTaskInputOpen &&
                          view.IsInlineTaskInputFocused,
                    "Alt+Enter did not open the inline task after IME commit.");

                window.KeyTextInput("inspect the files");
                var submit = view.FindControl<TKCode.Arc.Button>(
                    "InlineTaskSubmitButton")!;
                submit.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                submit.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await streamer.FirstStarted.Task.WaitAsync(
                    TimeSpan.FromSeconds(5));
                Assert.AreEqual(1, streamer.Requests.Count);
                AssertInlineStatusAtLine(view, "✦ inspect the files", "AiSshInlineTaskPlanning", thinking: true);

                await WaitUntilAsync(
                    () => window.GetVisualDescendants().OfType<TerminalView>()
                        .Any(static terminal => terminal.IsFocused),
                    "The terminal did not regain focus while planning.");
                var expectedState = clickStop ? "Stopped" : "Idle";
                if (detach)
                {
                    window.Close();
                }
                else if (clickStop)
                {
                    var point = terminal.TranslatePoint(terminal.CellBounds(0, 0, 1).Center, window)!.Value;
                    window.MouseDown(point, MouseButton.Left);
                    window.MouseUp(point, MouseButton.Left);
                    Assert.AreEqual("Planning", view.InlineTaskStateName);
                    window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, string.Empty);
                    window.KeyRelease(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, string.Empty);
                    Assert.AreEqual("Planning", view.InlineTaskStateName);
                    var stop = view.FindControl<TKCode.Arc.Button>("InlineTaskStopButton")!;
                    var center = stop.TranslatePoint(new Point(stop.Bounds.Width / 2, stop.Bounds.Height / 2), window);
                    Assert.IsNotNull(center);
                    window.MouseDown(center.Value, MouseButton.Left);
                    window.MouseUp(center.Value, MouseButton.Left);
                }
                else
                {
                    window.KeyTextInput("x");
                }

                await WaitUntilAsync(
                    () => view.InlineTaskStateName == expectedState,
                    "The pending inline task did not cancel on edit, stop, or detach.");
                streamer.ReleaseFirst.TrySetResult();
                await Task.Delay(150);

                Assert.AreEqual(1, streamer.Requests.Count);
                Assert.AreEqual(expectedState, view.InlineTaskStateName);
                Assert.AreEqual(clickStop, view.FindControl<Grid>("InlineTaskActions")!.IsEffectivelyVisible);
                Assert.IsFalse(view.FindControl<TKCode.Arc.ProgressRing>("InlineTaskProgress")!.IsIndeterminate);
                Assert.DoesNotContain("Unexpected reply", ScreenText(pane));
            }
            finally
            {
                streamer.ReleaseFirst.TrySetResult();
                window?.Close();
                await workspace.DisposeAsync();
            }
        });
    }

    [DataTestMethod]
    [DataRow("Escape")]
    [DataRow("Close")]
    [DataRow("Cancel")]
    [DataRow("Outside")]
    public async Task InlineTask_DismissingInputRestoresOnlyOwnedFocusWithoutSendingRequest(
        string closeAction)
    {
        var host = await _service.CreateAsync(CreateHost());
        var channel = new FakeSshTerminalChannel(
            "\u001b]133;A\a$ \u001b]133;B\a");
        var factory = new UiSshConnectionFactory();
        factory.EnqueueConnection(new FakeSshSessionConnection(channel));

        await UiTestRunner.RunAsync(async () =>
        {
            UseTestTheme();
            using var secrets = new UiMemorySecretStore();
            using var models = new AiModelCatalogClient();
            var redactor = new SensitiveTextRedactor();
            var settings = new AiSettingsService(
                Path.Combine(_testDirectory, "ai.db"),
                secrets,
                models,
                redactor);
            using var key = SecretMaterial.FromString(
                string.Join('-', "inline", "task", "close", "key"));
            await settings.SaveAsync(
                new AiSettingsEdit(
                    "https://ai.example.test/v1",
                    "inline-task-test",
                    AiProtocol.OpenAiChatCompletions,
                    enableInlineTask: true),
                AiKeyChange.Replace,
                key);
            var streamer = new InlineTaskStreamer();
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
            Window? window = null;
            try
            {
                await workspace.ConnectHostAsync(host);
                var pane = ((SshSessionTabViewModel)workspace.SelectedSession!)
                    .Panes[0];
                var view = new SshTerminalPaneView
                {
                    DataContext = pane,
                };
                var inlinePopover = view.FindControl<TKCode.Arc.Popover>(
                    "InlineTaskPopover")!;
                TKCode.Arc.Primitives.DismissReason? closeReason = null;
                inlinePopover.Closed += (_, args) => closeReason = args.Reason;
                var otherInput = new TextBox
                {
                    Name = "OtherInput",
                };
                var content = new Grid
                {
                    RowDefinitions = new RowDefinitions("*,Auto"),
                };
                Grid.SetRow(view, 0);
                Grid.SetRow(otherInput, 1);
                content.Children.Add(view);
                content.Children.Add(otherInput);
                window = new Window
                {
                    Width = 1200,
                    Height = 800,
                    DataContext = workspace,
                    Content = content,
                };
                window.Show();
                var terminal = view.FindControl<TerminalView>("Terminal")!;
                await WaitUntilAsync(
                    () => pane.CanCompleteInput && terminal.IsFocused,
                    "The terminal did not receive focus at a primary prompt.");

                window.KeyPress(
                    Key.Enter,
                    RawInputModifiers.Alt,
                    PhysicalKey.Enter,
                    string.Empty);
                window.KeyRelease(
                    Key.Enter,
                    RawInputModifiers.Alt,
                    PhysicalKey.Enter,
                    string.Empty);
                await WaitUntilAsync(
                    () => view.IsInlineTaskInputOpen &&
                          view.IsInlineTaskInputFocused,
                    "Alt+Enter did not open the inline task input.");

                if (closeAction == "Escape")
                {
                    window.KeyPress(
                        Key.Escape,
                        RawInputModifiers.None,
                        PhysicalKey.Escape,
                        string.Empty);
                    window.KeyRelease(
                        Key.Escape,
                        RawInputModifiers.None,
                        PhysicalKey.Escape,
                        string.Empty);
                }
                else if (closeAction == "Outside")
                {
                    var point = otherInput.TranslatePoint(
                        new Point(
                            otherInput.Bounds.Width / 2,
                            otherInput.Bounds.Height / 2),
                        window);
                    Assert.IsNotNull(point);
                    using var pointer = new Pointer(
                        Pointer.GetNextFreeId(),
                        PointerType.Mouse,
                        isPrimary: true);
                    otherInput.RaiseEvent(
                        new PointerPressedEventArgs(
                            otherInput,
                            pointer,
                            window,
                            point.Value,
                            (ulong)Environment.TickCount64,
                            new PointerPointProperties(
                                RawInputModifiers.LeftMouseButton,
                                PointerUpdateKind.LeftButtonPressed),
                            KeyModifiers.None));
                }
                else
                {
                    var button = view.FindControl<TKCode.Arc.Button>(
                        closeAction == "Close"
                            ? "InlineTaskCloseButton"
                            : "InlineTaskCancelButton")!;
                    button.RaiseEvent(
                        new RoutedEventArgs(Button.ClickEvent));
                }

                if (closeAction == "Outside")
                {
                    await WaitUntilAsync(
                        () => !view.IsInlineTaskInputOpen &&
                              closeReason ==
                              TKCode.Arc.Primitives.DismissReason.PressOutside,
                        "Outside press did not dismiss the inline task input.");

                    Assert.IsFalse(terminal.IsFocused);
                    terminal.Focus();
                }
                else
                {
                    await WaitUntilAsync(
                        () => !view.IsInlineTaskInputOpen && terminal.IsFocused,
                        "Closing the inline task input did not restore terminal focus.");
                }

                var expectedCloseReason = closeAction switch
                {
                    "Escape" => TKCode.Arc.Primitives.DismissReason.Escape,
                    "Outside" => TKCode.Arc.Primitives.DismissReason.PressOutside,
                    _ => TKCode.Arc.Primitives.DismissReason.Programmatic,
                };
                Assert.AreEqual(expectedCloseReason, closeReason);
                Assert.AreEqual("Idle", view.InlineTaskStateName);
                Assert.AreEqual(0, streamer.Requests.Count);

                await WaitUntilAsync(
                    () => terminal.IsFocused,
                    "The terminal did not regain focus for reopening the inline task.");
                var trigger = view.FindControl<TKCode.Arc.Button>("InlineTaskButton")!;
                Assert.IsTrue(trigger.IsEffectivelyVisible);
                var center = trigger.TranslatePoint(new Point(trigger.Bounds.Width / 2, trigger.Bounds.Height / 2), window);
                Assert.IsNotNull(center);
                window.MouseDown(center.Value, MouseButton.Left);
                window.MouseUp(center.Value, MouseButton.Left);
                await WaitUntilAsync(
                    () => view.IsInlineTaskInputOpen &&
                          view.IsInlineTaskInputFocused,
                    "Clicking the terminal sparkles did not reopen and focus the inline task input.");
                Assert.AreEqual(0, streamer.Requests.Count);
            }
            finally
            {
                window?.Close();
                await workspace.DisposeAsync();
            }
        });
    }

    [TestMethod]
    [DataRow(true, false, false)]
    [DataRow(false, false, false)]
    [DataRow(true, true, false)]
    [DataRow(false, false, true)]
    public async Task InlineTask_FollowsTrackedCommandsWithWrappedJson(
        bool reportsExit, bool partialEscape, bool redrawOnly)
    {
        var host = await _service.CreateAsync(CreateHost());
        var channel = new FakeSshTerminalChannel("\u001b]133;A\a$ \u001b]133;B\a");
        var factory = new UiSshConnectionFactory();
        factory.EnqueueConnection(new FakeSshSessionConnection(channel));

        await UiTestRunner.RunAsync(async () =>
        {
            UseTestTheme();
            using var secrets = new UiMemorySecretStore();
            using var models = new AiModelCatalogClient();
            var redactor = new SensitiveTextRedactor();
            var settings = new AiSettingsService(Path.Combine(_testDirectory, "ai.db"), secrets, models, redactor);
            using var key = SecretMaterial.FromString(string.Join('-', "inline", "task", "test", "key"));
            await settings.SaveAsync(new AiSettingsEdit("https://ai.example.test/v1", "inline-task-test",
                AiProtocol.OpenAiChatCompletions, enableInlineTask: true), AiKeyChange.Replace, key);
            var releaseReply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var streamer = new InlineTaskStreamer { ThirdReplyGate = releaseReply.Task };
            streamer.Replies.Enqueue("""{"explanation":"Read first value","command":"printf first"}""");
            streamer.Replies.Enqueue("""
                ```json
                {"explanation":"Read second value","command":"printf second"}
                ```
                """);
            streamer.Replies.Enqueue("""
                ```json
                {"explanation":"Both values received","command":null}
                ```
                """);
            var chat = new AiChatService(settings, streamer, redactor, new ConversationAliasRegistry());
            await using var workspace = new WorkspaceViewModel(_service, factory, aiChatService: chat)
            {
                AiRuntimeSettingsService = settings,
            };
            await workspace.ConnectHostAsync(host);
            var pane = workspace.SelectedSession!.Panes[0];
            var view = new SshTerminalPaneView { DataContext = pane };
            var window = new Window { Width = 800, Height = 600, DataContext = workspace, Content = view };
            try
            {
                window.Show();
                await WaitUntilAsync(() => pane.CanCompleteInput && view.InlineRuntimeSettings is not null &&
                    view.FindControl<TerminalView>("Terminal")!.IsFocused, "Terminal did not become ready.");
                window.KeyPress(Key.Enter, RawInputModifiers.Alt, PhysicalKey.Enter, string.Empty);
                window.KeyRelease(Key.Enter, RawInputModifiers.Alt, PhysicalKey.Enter, string.Empty);
                await WaitUntilAsync(() => view.IsInlineTaskInputFocused, "Task input did not open.");
                window.KeyTextInput("Read both values");
                Enter();
                foreach (var value in new[] { "first", "second" })
                {
                    if (value == "second" && partialEscape)
                    {
                        await WaitUntilAsync(() => streamer.Requests.Count == 2, "Missing first command result.");
                        Assert.AreEqual("printf first\r", StripCsiSequences(ChannelText(channel)));
                        channel.EmitOutput("0m");
                    }
                    await WaitUntilAsync(() => view.InlineTaskStateName is "WaitingForExecution" or "Failed",
                        $"No approval for {value}.");
                    Assert.AreEqual("WaitingForExecution", view.InlineTaskStateName, view.InlineTaskStatusText);
                    await WaitUntilAsync(() => ChannelText(channel).EndsWith("printf " + value, StringComparison.Ordinal),
                        "Only the proposed command should be sent before Enter.");
                    channel.EmitOutput("printf " + value);
                    await WaitUntilAsync(() => ScreenText(pane).Contains("$ printf " + value, StringComparison.Ordinal),
                        "The shell did not echo the command.");
                    var row = pane.Snapshot!.Cursor.Row;
                    Enter();
                    channel.EmitOutput("\r\n\u001b[?2004l\r");
                    await WaitUntilAsync(() => pane.Snapshot!.Cursor.Row != row, "Missing line break before command start.");
                    Assert.AreEqual("Observing", view.InlineTaskStateName, view.InlineTaskStatusText);
                    if (redrawOnly)
                    {
                        channel.EmitOutput("\u001b]133;A\a$ \u001b]133;B\a");
                        await WaitUntilAsync(() => pane.CanCompleteInput, "Missing redrawn prompt.");
                        Assert.AreEqual("Failed", view.InlineTaskStateName);
                        Assert.AreEqual(Strings.Get("AiSshInlineTaskUnknownResult"), view.InlineTaskStatusText);
                        Assert.AreEqual(1, streamer.Requests.Count);
                        return;
                    }
                    var end = reportsExit ? "\u001b]133;D;0\a" : "\r\n";
                    var split = partialEscape && value == "first" ? "\u001b[" : string.Empty;
                    channel.EmitOutput("\u001b]133;C\a" + value + end + "\u001b]133;A\a$ \u001b]133;B\a" + split);
                }

                await WaitUntilAsync(() => streamer.Requests.Count == 3, "The second result did not reach AI.");
                if (partialEscape)
                {
                    channel.EmitOutput("\u001b]7;file:///work\a\u001b[");
                    await WaitUntilAsync(() => pane.GetShellWorkingDirectory() == "/work", "Missing split SSH packet.");
                }
                releaseReply.SetResult();
                await WaitUntilAsync(() => view.InlineTaskStateName is "Completed" or "Failed", "No final answer.");
                Assert.AreEqual("Completed", view.InlineTaskStateName, view.InlineTaskStatusText);
                Assert.AreEqual("Both values received", view.FindControl<SelectableTextBlock>("InlineReplyText")!.Text);
                Assert.IsTrue(view.IsInlineTaskInputOpen);
                if (partialEscape)
                {
                    channel.EmitOutput("0mready");
                    await WaitUntilAsync(() => ScreenText(pane).Contains("$ ready", StringComparison.Ordinal),
                        "The local note broke the shell's pending escape sequence.");
                }
                else
                {
                    StringAssert.Contains(ScreenText(pane), "✦ Both values received");
                }
                Assert.AreEqual(3, streamer.Requests.Count);
                Assert.AreEqual("printf first\rprintf second\r", StripCsiSequences(ChannelText(channel)));
                for (var i = 1; i <= 2; i++)
                {
                    using var observation = System.Text.Json.JsonDocument.Parse(streamer.Requests[i].Messages[^1].Content);
                    Assert.AreEqual(i, observation.RootElement.GetProperty("completedSteps").GetInt32());
                    Assert.AreEqual(!reportsExit, observation.RootElement.GetProperty("resultUnknown").GetBoolean());
                    Assert.AreEqual(i == 1 ? "first" : "second", observation.RootElement.GetProperty("lastOutput").GetString());
                }

                void Enter()
                {
                    window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, string.Empty);
                    window.KeyRelease(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, string.Empty);
                }
            }
            finally
            {
                window.Close();
            }
        });
    }

    [TestMethod]
    public async Task InlineTask_InvalidResponseStopsWithoutWritingACommand()
    {
        var host = await _service.CreateAsync(CreateHost());
        var channel = new FakeSshTerminalChannel(
            "\u001b]133;A\a$ \u001b]133;B\a");
        var factory = new UiSshConnectionFactory();
        factory.EnqueueConnection(new FakeSshSessionConnection(channel));

        await UiTestRunner.RunAsync(async () =>
        {
            UseTestTheme();
            using var secrets = new UiMemorySecretStore();
            using var models = new AiModelCatalogClient();
            var redactor = new SensitiveTextRedactor();
            var settings = new AiSettingsService(
                Path.Combine(_testDirectory, "ai.db"),
                secrets,
                models,
                redactor);
            using var key = SecretMaterial.FromString(
                string.Join('-', "inline", "task", "invalid", "key"));
            await settings.SaveAsync(
                new AiSettingsEdit(
                    "https://ai.example.test/v1",
                    "inline-task-test",
                    AiProtocol.OpenAiChatCompletions,
                    enableInlineTask: true),
                AiKeyChange.Replace,
                key);
            var streamer = new InlineTaskStreamer();
            streamer.Replies.Enqueue("not json");
            streamer.Replies.Enqueue(
                """{"explanation":"Retry accepted","command":null}""");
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
            Window? window = null;
            try
            {
                await workspace.ConnectHostAsync(host);
                var pane = ((SshSessionTabViewModel)workspace.SelectedSession!)
                    .Panes[0];
                var view = new SshTerminalPaneView
                {
                    DataContext = pane,
                };
                window = new Window
                {
                    Width = 1200,
                    Height = 800,
                    DataContext = workspace,
                    Content = view,
                };
                window.Show();
                await WaitUntilAsync(
                    () => pane.CanCompleteInput &&
                          window.GetVisualDescendants().OfType<TerminalView>()
                              .Any(static terminal => terminal.IsFocused),
                    "The terminal did not receive focus at a primary prompt.");
                var writesBefore = channel.Writes.Count;

                window.KeyPress(
                    Key.Enter,
                    RawInputModifiers.Alt,
                    PhysicalKey.Enter,
                    string.Empty);
                window.KeyRelease(
                    Key.Enter,
                    RawInputModifiers.Alt,
                    PhysicalKey.Enter,
                    string.Empty);
                await WaitUntilAsync(
                    () => view.IsInlineTaskInputOpen &&
                          view.IsInlineTaskInputFocused,
                    "Alt+Enter did not open the inline task input.");
                window.KeyTextInput("delete everything");
                window.KeyPress(
                    Key.Enter,
                    RawInputModifiers.None,
                    PhysicalKey.Enter,
                    string.Empty);
                window.KeyRelease(
                    Key.Enter,
                    RawInputModifiers.None,
                    PhysicalKey.Enter,
                    string.Empty);

                await WaitUntilAsync(
                    () => view.InlineTaskStateName == "Failed",
                    "The unsafe response did not fail closed.");
                Assert.AreEqual(
                    Strings.Get("AiSshInlineTaskInvalidResponse"),
                    view.InlineTaskStatusText);
                StringAssert.Contains(ScreenText(pane), "not json");
                var writesAfter = Encoding.UTF8.GetString(
                    channel.Writes
                        .Skip(writesBefore)
                        .SelectMany(static write => write)
                        .ToArray());
                Assert.IsFalse(
                    writesAfter.Contains(
                        "delete everything",
                        StringComparison.Ordinal));

                window.KeyPress(
                    Key.Enter,
                    RawInputModifiers.Alt,
                    PhysicalKey.Enter,
                    string.Empty);
                window.KeyRelease(
                    Key.Enter,
                    RawInputModifiers.Alt,
                    PhysicalKey.Enter,
                    string.Empty);
                await WaitUntilAsync(
                    () => view.IsInlineTaskInputOpen &&
                          view.IsInlineTaskInputFocused,
                    "A failed inline task could not start a new request.");
                window.KeyTextInput("try again");
                window.KeyPress(
                    Key.Enter,
                    RawInputModifiers.None,
                    PhysicalKey.Enter,
                    string.Empty);
                window.KeyRelease(
                    Key.Enter,
                    RawInputModifiers.None,
                    PhysicalKey.Enter,
                    string.Empty);
                await WaitUntilAsync(
                    () => view.InlineTaskStateName == "Completed" &&
                          ScreenText(pane).Contains("✦ Retry accepted", StringComparison.Ordinal),
                    "The failed inline task did not restart with a valid response.");
            }
            finally
            {
                window?.Close();
                await workspace.DisposeAsync();
            }
        });
    }

    private static HostProfile CreateHost()
    {
        return new HostProfile
        {
            Name = "Inline task",
            Address = "192.0.2.90",
            Port = 22,
            Username = "operator",
            Protocol = ConnectionProtocol.Ssh,
            Tags = [],
            Notes = string.Empty,
        };
    }

    private static void UseTestTheme()
    {
        Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
        Palette.Apply(dark: false);
    }

    private static string ScreenText(SshTerminalPaneViewModel pane) =>
        string.Join('\n', pane.Snapshot!.Rows.Select(row =>
            string.Concat(Enumerable.Range(0, row.Cells.Length).Select(row.TextAt))));

    private static string ChannelText(FakeSshTerminalChannel channel)
    {
        return Encoding.UTF8.GetString(
            channel.Writes.SelectMany(static write => write).ToArray());
    }

    private static string StripCsiSequences(string value)
    {
        return Regex.Replace(
            value,
            @"\x1B\[[0-?]*[ -/]*[@-~]",
            string.Empty);
    }

    private static void AssertInlineStatusAtLine(SshTerminalPaneView view, string text, string statusKey, bool thinking)
    {
        Dispatcher.UIThread.RunJobs();
        var terminal = view.FindControl<TerminalView>("Terminal")!;
        var actions = view.FindControl<Grid>("InlineTaskActions")!;
        var ring = view.FindControl<TKCode.Arc.ProgressRing>("InlineTaskProgress")!;
        Assert.AreEqual(Strings.Get(statusKey), view.InlineTaskStatusText);
        Assert.AreEqual(thinking, ring.IsIndeterminate);
        Assert.AreEqual(thinking, ring.IsEffectivelyVisible);
        Assert.AreEqual(!thinking, view.FindControl<TextBlock>("InlineTaskReturnGlyph")!.IsEffectivelyVisible);
        var frame = terminal.Snapshot!;
        var row = Array.FindIndex(frame.Rows, line =>
            string.Concat(Enumerable.Range(0, frame.Columns).Select(line.TextAt)).Contains(text, StringComparison.Ordinal));
        Assert.IsTrue(row >= 0, $"Missing terminal row {text}");
        var lastColumn = Enumerable.Range(0, frame.Columns).Last(i => !string.IsNullOrEmpty(frame.Rows[row].TextAt(i)));
        var lastCell = terminal.CellBounds(lastColumn, row, 1);
        var origin = actions.TranslatePoint(default, terminal);
        Assert.IsNotNull(origin);
        var bounds = new Rect(origin.Value, actions.Bounds.Size);
        AssertRectInside(bounds, new Rect(terminal.Bounds.Size), "inline task hint");
        Assert.IsTrue(bounds.Left >= lastCell.Right && Math.Abs(bounds.Center.Y - lastCell.Center.Y) <= 2,
            $"Expected the hint after {lastCell}, got {bounds}.");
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

    private static void AssertInlineButtonTextFits(TKCode.Arc.Button button)
    {
        Dispatcher.UIThread.RunJobs();
        var label = button.GetVisualDescendants()
            .OfType<TextBlock>()
            .Single(text => !string.IsNullOrWhiteSpace(text.Text));
        Assert.IsTrue(
            label.Bounds.Height >= label.FontSize * 1.3,
            $"Inline AI button text '{label.Text}' has {label.Bounds.Height}px for a {label.FontSize}px font.");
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

    private sealed class InlineTaskStreamer : IAiChatStreamer
    {
        internal Task? SecondReplyGate { get; init; }

        internal Task? ThirdReplyGate { get; init; }

        internal Queue<string> Replies { get; } = new();

        internal List<AiRequest> Requests { get; } = [];

        public async IAsyncEnumerable<string> StreamAsync(
            AiRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation]
            CancellationToken cancellationToken)
        {
            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            Requests.Add(request);
            if (Requests.Count == 2 && SecondReplyGate is { } gate)
            {
                await gate.WaitAsync(cancellationToken);
            }
            if (Requests.Count == 3 && ThirdReplyGate is { } finalGate)
            {
                await finalGate.WaitAsync(cancellationToken);
            }

            Assert.IsTrue(
                Replies.TryDequeue(out var reply),
                "No inline task reply was configured.");
            yield return reply!;
        }
    }

    private sealed class GuardedInlineTaskStreamer : IAiChatStreamer
    {
        internal List<AiRequest> Requests { get; } = [];

        internal TaskCompletionSource FirstStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TaskCompletionSource ReleaseFirst { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async IAsyncEnumerable<string> StreamAsync(
            AiRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation]
            CancellationToken cancellationToken)
        {
            Requests.Add(request);
            FirstStarted.TrySetResult();
            await ReleaseFirst.Task
                .WaitAsync(cancellationToken)
                .ConfigureAwait(false);
            yield return """{"explanation":"Unexpected reply","command":"ls"}""";
        }
    }
}
