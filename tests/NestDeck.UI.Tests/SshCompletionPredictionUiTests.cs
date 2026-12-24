using System.Diagnostics;
using System.Globalization;
using System.Text;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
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
using TKCode.Terminal.Core;

namespace NestDeck.UI.Tests;

[TestClass]
public sealed class SshCompletionPredictionUiTests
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
    public async Task Prediction_RightArrowInsertsOnlyTheSuggestionWithoutEnter()
    {
        await RunPredictionAsync(async harness =>
        {
            await ShowPredictionAsync(harness);

            var writesBefore = harness.Channel.Writes.Count;
            harness.Window.KeyPress(
                Key.Right,
                RawInputModifiers.None,
                PhysicalKey.ArrowRight,
                string.Empty);
            harness.Window.KeyRelease(
                Key.Right,
                RawInputModifiers.None,
                PhysicalKey.ArrowRight,
                string.Empty);
            await WaitUntilAsync(
                () => harness.Channel.Writes.Count > writesBefore,
                "Right arrow did not insert the prediction.");

            Assert.AreEqual(
                "git status",
                Encoding.UTF8.GetString(
                    harness.Channel.Writes
                        .Skip(writesBefore)
                        .SelectMany(static write => write)
                        .ToArray()));
            Assert.IsFalse(
                Encoding.UTF8.GetString(
                        harness.Channel.Writes
                            .Skip(writesBefore)
                            .SelectMany(static write => write)
                            .ToArray())
                    .Contains('\r'));
            Assert.IsNull(harness.View.InlineCompletionSuffix);
            Assert.IsFalse(
                harness.Pane.GetInlineCompletionRequest()?.IsPrediction == true,
                "The accepted prediction remained pending.");
        });
    }

    [TestMethod]
    public async Task Prediction_EscapeDismissesWithoutWritingToTheShell()
    {
        await RunPredictionAsync(async harness =>
        {
            await ShowPredictionAsync(harness);

            var writesBefore = harness.Channel.Writes.Count;
            harness.Window.KeyPress(
                Key.Escape,
                RawInputModifiers.None,
                PhysicalKey.Escape,
                string.Empty);
            harness.Window.KeyRelease(
                Key.Escape,
                RawInputModifiers.None,
                PhysicalKey.Escape,
                string.Empty);
            await WaitUntilAsync(
                () => harness.View.InlineCompletionSuffix is null,
                "Escape did not dismiss the prediction.");
            await Task.Delay(150);

            Assert.AreEqual(writesBefore, harness.Channel.Writes.Count);
            Assert.IsFalse(
                harness.Pane.GetInlineCompletionRequest()?.IsPrediction == true,
                "The dismissed prediction remained pending.");
        }, enterAndLeaveSettings: true);
    }

    [TestMethod]
    public async Task MissingCommandEnd_DoesNotAttributeTheOldCommandToTheNextPrompt()
    {
        await RunPredictionAsync(async harness =>
        {
            harness.Pane.TrackCompletionText("git status");
            var enter = new KeyInput(
                TerminalKey.Enter,
                KeyAction.Press,
                KeyMods.None);
            harness.Pane.TrackCompletionKey(in enter);

            harness.Channel.EmitOutput(
                "\u001b]133;A\a$ \u001b]133;B\a");
            await Task.Delay(100);
            harness.Channel.EmitOutput(
                "\u001b]133;D;1\a" +
                "\u001b]133;A\a$ \u001b]133;B\a");
            await Task.Delay(650);

            Assert.IsFalse(
                harness.Pane.GetInlineCompletionRequest()?.IsPrediction == true,
                "A command without CommandEnd was reused for the next prediction.");
            Assert.AreEqual(0, harness.Streamer.Requests.Count);
        });
    }

    private async Task RunPredictionAsync(
        Func<PredictionHarness, Task> test,
        bool enterAndLeaveSettings = false)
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
                string.Join('-', "prediction", "test", "key"));
            await settings.SaveAsync(
                new AiSettingsEdit(
                    "https://ai.example.test/v1",
                    "prediction-test",
                    AiProtocol.OpenAiChatCompletions,
                    enablePredictNext: true),
                AiKeyChange.Replace,
                key);
            var streamer = new PredictionStreamer();
            var chat = new AiChatService(
                settings,
                streamer,
                redactor,
                new ConversationAliasRegistry());
            using var aiSettings = new AiSettingsViewModel(settings);
            if (enterAndLeaveSettings)
            {
                aiSettings.BeginSettings();
                await aiSettings.ActivateAsync();
                aiSettings.EndSettings();
            }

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

                await test(new PredictionHarness(
                    window,
                    view,
                    pane,
                    channel,
                    streamer));
            }
            finally
            {
                window?.Close();
                await workspace.DisposeAsync();
            }
        });
    }

    private static async Task ShowPredictionAsync(PredictionHarness harness)
    {
        harness.Pane.TrackCompletionText("git status");
        var enter = new KeyInput(
            TerminalKey.Enter,
            KeyAction.Press,
            KeyMods.None);
        harness.Pane.TrackCompletionKey(in enter);
        harness.Channel.EmitOutput(
            "\u001b]133;C\a" +
            "\u001b]133;D;0\a" +
            "\u001b]133;A\a$ \u001b]133;B\a");
        await WaitUntilAsync(
            () => harness.View.InlineCompletionSuffix == "git status",
            "The next-command prediction did not render.");
    }

    private static HostProfile CreateHost()
    {
        return new HostProfile
        {
            Name = "Prediction",
            Address = "192.0.2.91",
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

    private sealed record PredictionHarness(
        Window Window,
        SshTerminalPaneView View,
        SshTerminalPaneViewModel Pane,
        FakeSshTerminalChannel Channel,
        PredictionStreamer Streamer);

    private sealed class PredictionStreamer : IAiChatStreamer
    {
        internal List<AiRequest> Requests { get; } = [];

        public async IAsyncEnumerable<string> StreamAsync(
            AiRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation]
            CancellationToken cancellationToken)
        {
            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            Requests.Add(request);
            yield return "git status";
        }
    }
}
