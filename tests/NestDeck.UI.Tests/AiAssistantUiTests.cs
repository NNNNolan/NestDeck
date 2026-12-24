using System.Globalization;
using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.TextInput;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.AI;
using NestDeck.Core.AI;
using NestDeck.Core.Hosts;
using NestDeck.Core.Security;
using NestDeck.Data.Hosts;
using NestDeck.Security;
using NestDeck.Services.Ai;
using NestDeck.Services.Hosts;
using NestDeck.Platform;
using NestDeck.Resources;
using NestDeck.Styles;
using NestDeck.ViewModels.Ai;
using NestDeck.ViewModels.Sessions;
using NestDeck.ViewModels.Settings;
using NestDeck.ViewModels.Workspace;
using NestDeck.Views.Ai;
using NestDeck.Views.Workspace;
using Arc = TKCode.Arc;

namespace NestDeck.UI.Tests;

[TestClass]
public sealed class AiAssistantUiTests
{
    private const double ArcTableCompactBreakpoint = 620d;

    private string _testDirectory = null!;
    private CultureInfo _originalCulture = null!;

    [TestInitialize]
    public void Initialize()
    {
        _originalCulture = Strings.Culture;
        _testDirectory = Path.Combine(
            Path.GetTempPath(),
            "NestDeck.UI.Tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_testDirectory);
    }

    [TestCleanup]
    public void Cleanup()
    {
        Strings.UseCulture(_originalCulture);
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_testDirectory))
        {
            Directory.Delete(_testDirectory, recursive: true);
        }
    }

    [TestMethod]
    public Task AssistantDock_DragAndReopenKeepsWidth()
    {
        return UiTestRunner.RunAsync(async () =>
        {
            Palette.Apply(false);
            await using var context = CreateWorkspace();
            var window = context.Window;
            window.Show();
            Dispatcher.UIThread.RunJobs();
            var content = FindNamed<Grid>(window, "WorkspaceContent");
            var width = content.Bounds.Width;
            await context.ViewModel.ToggleAssistantCommand.ExecuteAsync(null);
            Dispatcher.UIThread.RunJobs();
            var dock = FindNamed<Border>(window, "AssistantDock");
            await WaitUntilAsync(() => dock.Bounds.Width > 0, "Assistant did not open.");
            var initial = dock.Bounds.Width;
            foreach (var delta in new[] { -80, 40 })
            {
                var expected = dock.Bounds.Width - delta;
                var start = dock.TranslatePoint(new Point(0, dock.Bounds.Height / 2), window)!.Value;
                var end = start + new Vector(delta, 0);
                window.MouseDown(start, MouseButton.Left);
                window.MouseMove(end, RawInputModifiers.LeftMouseButton);
                window.MouseUp(end, MouseButton.Left);
                await WaitUntilAsync(() => Math.Abs(dock.Bounds.Width - expected) <= 1, "Drag failed.");
            }

            await context.ViewModel.ToggleAssistantCommand.ExecuteAsync(null);
            await WaitUntilAsync(() => content.Bounds.Width == width, "Workspace did not expand.");
            await context.ViewModel.ToggleAssistantCommand.ExecuteAsync(null);
            await WaitUntilAsync(() => Math.Abs(width - content.Bounds.Width - initial - 41) <= 1,
                "Reopening lost the resized width.");
        });
    }

    [DataTestMethod]
    [DataRow(false, "light")]
    [DataRow(true, "dark")]
    public Task AssistantNavigationAndWelcome_RenderWithoutIllustration(
        bool dark,
        string themeName)
    {
        return UiTestRunner.RunAsync(async () =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("zh-Hans"));
            Palette.Apply(dark);
            await using var context = CreateWorkspace();
            context.Window.Show();
            Dispatcher.UIThread.RunJobs();

            await WaitUntilAsync(
                () => context.Window.GetVisualDescendants()
                    .OfType<Arc.Button>()
                    .Any(button => button.Name == "NavAiButton"),
                "The workspace navigation did not render.");

            var navigation = new[]
            {
                ("NavHostsButton", "NavHosts"),
                ("NavSftpButton", "NavSftp"),
                ("NavAiButton", "NavAi"),
                ("NavLogsButton", "NavLogs"),
                ("NavSettingsButton", "NavSettings"),
            };
            foreach (var (name, resourceKey) in navigation)
            {
                var button = FindNamed<Arc.Button>(context.Window, name);
                Assert.AreEqual(
                    1,
                    button.GetVisualDescendants().OfType<Arc.ArcGlyph>().Count(),
                    name);
                Assert.IsFalse(
                    button.GetVisualDescendants()
                        .OfType<TextBlock>()
                        .Any(text =>
                            text.IsEffectivelyVisible &&
                            !string.IsNullOrWhiteSpace(text.Text)),
                    name);
                Assert.AreEqual(
                    Strings.Get(resourceKey),
                    AutomationProperties.GetName(button));
                Assert.AreEqual(
                    Strings.Get(resourceKey),
                    ToolTip.GetTip(button));
            }

            var aiButton = FindNamed<Arc.Button>(
                context.Window,
                "NavAiButton");
            aiButton.Focus();
            Dispatcher.UIThread.RunJobs();
            Assert.IsTrue(ToolTip.GetIsOpen(aiButton));

            var wasHostLibraryVisible =
                context.ViewModel.IsHostLibraryVisible;
            var selectedTab = context.ViewModel.SelectedTab;
            aiButton.Command!.Execute(null);
            context.Window.UpdateLayout();
            await WaitUntilAsync(
                () => context.ViewModel.IsAssistantOpen &&
                      context.AssistantView.IsEffectivelyVisible,
                "The assistant dock did not open.");

            Assert.AreEqual(
                wasHostLibraryVisible,
                context.ViewModel.IsHostLibraryVisible);
            Assert.AreSame(selectedTab, context.ViewModel.SelectedTab);
            var surface = (Grid)context.AssistantView.Content!;
            Assert.IsTrue(surface.Background is Avalonia.Media.ISolidColorBrush { Color.A: 255 });
            var nativeChat = FindNamed<Arc.AiChat>(context.AssistantView, "Chat");
            await WaitUntilAsync(
                () => nativeChat.GetVisualDescendants().OfType<Control>()
                    .Any(control => control.Name == Arc.AiChat.EmptyPart &&
                                    control.IsEffectivelyVisible),
                "The native welcome template did not render.");
            var welcome = FindNamed<Control>(nativeChat, Arc.AiChat.EmptyPart);
            Assert.IsTrue(welcome.IsEffectivelyVisible);
            Assert.AreEqual(0, context.ViewModel.Assistant.Messages.Count);
            Assert.IsFalse(
                welcome.GetVisualDescendants().OfType<Image>().Any());
            Assert.IsTrue(
                HasText(welcome, Strings.Get("AssistantWelcome")));
            var greeting = welcome.GetVisualDescendants()
                .OfType<TextBlock>()
                .Single(text => text.Name == "PART_Greeting");
            Assert.IsTrue(
                double.IsNaN(greeting.LineHeight),
                "The welcome text must use the font's natural line height.");
            Assert.IsTrue(
                greeting.Bounds.Height >= greeting.FontSize * 1.3,
                $"The welcome text line height {greeting.Bounds.Height} clips a {greeting.FontSize}px font.");
            Assert.IsTrue(
                FindNamed<Arc.AiComposer>(nativeChat, Arc.AiChat.ComposerPart)
                    .IsEffectivelyVisible);
            Assert.IsFalse(nativeChat.IsAttachmentEnabled);
            Assert.AreEqual(
                2,
                context.ViewModel.Assistant.Suggestions.Count);

            var screenshotDirectory = ScreenshotDirectory;
            CaptureScreenshot(
                context.Window,
                screenshotDirectory,
                $"assistant-welcome-{themeName}.png",
                1440,
                900);

            context.Window.Width = 900;
            context.Window.Height = 600;
            await WaitUntilAsync(
                () => Math.Abs(context.Window.ClientSize.Width - 900) <= 0.5 &&
                      Math.Abs(context.Window.ClientSize.Height - 600) <= 0.5,
                "The assistant welcome state did not reach 900x600.");
            Dispatcher.UIThread.RunJobs();
            CaptureScreenshot(
                context.Window,
                screenshotDirectory,
                $"assistant-welcome-minimum-{themeName}.png",
                900,
                600);
        });
    }

    [DataTestMethod]
    [DataRow(false, "light")]
    [DataRow(true, "dark")]
    public Task AssistantHistory_UsesTwoColumnsAndRefreshesDates(
        bool dark,
        string themeName)
    {
        return UiTestRunner.RunAsync(async () =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("zh-Hans"));
            Palette.Apply(dark);
            await using var context = CreateWorkspace(
                CreateSeededHistory());
            context.Window.Show();
            Dispatcher.UIThread.RunJobs();
            context.OpenAssistant();
            await WaitUntilAsync(
                () => context.ViewModel.IsAssistantOpen &&
                      context.ViewModel.Assistant.Conversations.Count == 24,
                "The assistant history did not load.");

            var historyButton = FindNamed<Arc.Button>(
                context.AssistantView,
                "HistoryButton");
            historyButton.Command!.Execute(null);
            await WaitUntilAsync(
                () => FindNamed<Arc.Dialog>(
                    context.AssistantView,
                    "HistoryDialog").IsOpen,
                "The history dialog did not open.");
            await WaitUntilAsync(
                () => HasTextForItem(
                    FindNamed<Arc.Table>(
                        context.AssistantView,
                        "HistoryTable"),
                    context.ViewModel.Assistant.Conversations[0],
                    "deployment notes"),
                "The history rows did not render.");

            var table = FindNamed<Arc.Table>(
                context.AssistantView,
                "HistoryTable");
            Assert.AreEqual(2, table.Columns.Count);
            Assert.AreEqual(
                Strings.Get("AssistantHistoryConversation"),
                table.Columns[0].Header);
            Assert.AreEqual(
                Strings.Get("AssistantHistoryTime"),
                table.Columns[1].Header);
            Assert.IsFalse(
                table.GetVisualDescendants()
                    .OfType<CheckBox>()
                    .Any());
            Assert.AreSame(
                context.ViewModel.Assistant.Conversations,
                table.ItemsSource);
            Assert.AreEqual(
                24,
                table.ItemsSource?.Cast<object>().Count());
            await WaitUntilAsync(
                () => table.Bounds.Width > ArcTableCompactBreakpoint + 8,
                "The history table did not reach its two-column layout.");
            var first = context.ViewModel.Assistant.Conversations[0];
            var last = context.ViewModel.Assistant.Conversations[^1];
            AssertHistoryRowLayout(table, first);
            var zhTime = first.LastActivityLocalText;
            Assert.IsFalse(string.IsNullOrWhiteSpace(zhTime));
            Assert.IsTrue(
                HasTextForItem(table, first, zhTime),
                "The date column did not show the expected text.");

            CaptureScreenshot(
                context.Window,
                ScreenshotDirectory,
                $"assistant-history-{themeName}.png",
                1440,
                900);

            Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
            Dispatcher.UIThread.RunJobs();

            Assert.AreSame(
                first,
                context.ViewModel.Assistant.Conversations[0]);
            await WaitUntilAsync(
                () => first.LastActivityLocalText != zhTime &&
                      HasTextForItem(
                          table,
                          first,
                          first.LastActivityLocalText),
                "The date cell did not refresh after the language change.");
            Assert.IsFalse(
                HasTextForItem(table, first, zhTime),
                "The old date text was still visible.");
            AssertHistoryRowLayout(table, first);
            var enTime = first.LastActivityLocalText;

            Strings.UseCulture(CultureInfo.GetCultureInfo("zh-Hans"));
            Dispatcher.UIThread.RunJobs();
            await WaitUntilAsync(
                () => first.LastActivityLocalText != enTime &&
                      HasTextForItem(
                          table,
                          first,
                          first.LastActivityLocalText),
                "The date cell did not refresh after switching back to Chinese.");
            AssertHistoryRowLayout(table, first);

            var scroller = table.GetVisualDescendants()
                .OfType<ScrollViewer>()
                .FirstOrDefault(view =>
                    view.Extent.Height > view.Viewport.Height + 1);
            Assert.IsNotNull(
                scroller,
                "The history table did not expose a vertical scroller.");
            Assert.IsTrue(
                scroller.Extent.Height > scroller.Viewport.Height * 2,
                "The seeded history was not tall enough to scroll.");
            var startOffset = scroller.Offset.Y;
            scroller.Offset = new Vector(
                0,
                scroller.Extent.Height - scroller.Viewport.Height);
            Dispatcher.UIThread.RunJobs();
            await WaitUntilAsync(
                () => scroller.Offset.Y > startOffset + 1,
                "The history table did not scroll.");
            Assert.IsTrue(
                scroller.Offset.Y + scroller.Viewport.Height >=
                scroller.Extent.Height - 1,
                "The history table did not reach the end.");
            await WaitUntilAsync(
                () => HasTextForItem(table, last, last.Title),
                "The final history row did not render after scrolling.");
            AssertHistoryRowLayout(table, last);
            CaptureScreenshot(
                context.Window,
                ScreenshotDirectory,
                $"assistant-history-scrolled-{themeName}.png",
                1440,
                900);

            context.Window.Width = 900;
            context.Window.Height = 600;
            await WaitUntilAsync(
                () => Math.Abs(context.Window.ClientSize.Width - 900) <= 0.5 &&
                      Math.Abs(context.Window.ClientSize.Height - 600) <= 0.5,
                "The history state did not reach 900x600.");
            scroller.Offset = default;
            Dispatcher.UIThread.RunJobs();
            await WaitUntilAsync(
                () => HasTextForItem(table, first, first.Title),
                "The first history row did not return after scrolling.");
            Assert.IsTrue(
                table.Bounds.Width > ArcTableCompactBreakpoint + 8,
                $"The 900x600 history table was {table.Bounds.Width:F1}px wide.");
            AssertHistoryRowLayout(table, first);
            CaptureScreenshot(
                context.Window,
                ScreenshotDirectory,
                $"assistant-history-minimum-{themeName}.png",
                900,
                600);
        });
    }

    [TestMethod]
    public Task AssistantSettingsClose_DoesNotCancelAcceptedSend()
    {
        return UiTestRunner.RunAsync(async () =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("zh-Hans"));
            Palette.Apply(dark: false);
            var sendStarted = new TaskCompletionSource<CancellationToken>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseSend = new TaskCompletionSource<string>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var chat = new UiChatService
            {
                SendHandler = async (_, _, cancellationToken) =>
                {
                    sendStarted.TrySetResult(cancellationToken);
                    return await releaseSend.Task;
                },
            };
            await using var context = CreateWorkspace(chatService: chat);
            context.Window.Show();
            Dispatcher.UIThread.RunJobs();
            context.OpenAssistant();
            await WaitUntilAsync(
                () => context.ViewModel.IsAssistantOpen,
                "The assistant dock did not open.");

            var nativeChat = FindNamed<Arc.AiChat>(context.AssistantView, "Chat");
            nativeChat.Send("accepted question", []);
            var sendCancellation = await sendStarted.Task.WaitAsync(
                TimeSpan.FromSeconds(5));

            Assert.AreEqual(
                AssistantStatusKind.Sending,
                context.ViewModel.Assistant.StatusKind);
            var composer = FindNamed<Arc.AiComposer>(nativeChat, Arc.AiChat.ComposerPart);
            Assert.IsTrue(composer.IsGenerating);
            Dispatcher.UIThread.RunJobs();
            composer.Text = "next draft";

            var settingsButton = FindNamed<Arc.Button>(
                context.AssistantView,
                "SettingsButton");
            settingsButton.Command!.Execute(null);
            var settingsDialog = FindNamed<Arc.Dialog>(
                context.Window,
                "AiSettingsDialog");
            Assert.IsTrue(settingsDialog.IsOpen);

            settingsDialog.IsOpen = false;
            Dispatcher.UIThread.RunJobs();

            Assert.IsFalse(sendCancellation.IsCancellationRequested);
            Assert.AreEqual(
                AssistantStatusKind.Sending,
                context.ViewModel.Assistant.StatusKind);
            Assert.IsTrue(nativeChat.IsBusy);

            releaseSend.SetResult("answer");
            await WaitUntilAsync(() => !nativeChat.IsBusy, "The native reply did not complete.");
            Assert.AreEqual(2, context.ViewModel.Assistant.Messages.Count);
            Assert.AreEqual(
                AssistantStatusKind.Ready,
                context.ViewModel.Assistant.StatusKind);
            Assert.AreEqual("next draft", context.ViewModel.Assistant.Draft);
            Assert.AreEqual("next draft", composer.Text);

            context.ViewModel.Assistant.OpenHistoryCommand.Execute(null);
            var history = FindNamed<Arc.Table>(context.AssistantView, "HistoryTable");
            await WaitUntilAsync(() => HasText(history, Strings.Get("AssistantCurrent")),
                "The active conversation was not marked in history.");
            Assert.IsFalse(history.GetVisualDescendants().OfType<CheckBox>().Any());
            CaptureScreenshot(context.Window, ScreenshotDirectory, "assistant-history-current.png",
                context.Window.ClientSize.Width, context.Window.ClientSize.Height);
        });
    }

    [TestMethod]
    public Task AssistantSend_EnterSendsDirectlyAndShiftEnterKeepsNewline()
    {
        return UiTestRunner.RunAsync(async () =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("zh-Hans"));
            Palette.Apply(dark: false);
            var sendStarted = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseSend = new TaskCompletionSource<string>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var chat = new UiChatService
            {
                SendHandler = async (_, _, _) =>
                {
                    sendStarted.TrySetResult();
                    return await releaseSend.Task;
                },
            };
            await using var context = CreateWorkspace(chatService: chat);
            context.Window.Show();
            Dispatcher.UIThread.RunJobs();
            context.OpenAssistant();
            await WaitUntilAsync(
                () => context.ViewModel.IsAssistantOpen,
                "The assistant dock did not open.");

            context.AssistantView.FocusComposer();
            context.ViewModel.Assistant.Draft = "first line";
            Dispatcher.UIThread.RunJobs();
            PressKey(context.Window, Key.Enter, PhysicalKey.Enter);
            await sendStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.AreEqual(1, chat.SendRequests.Count);
            Assert.AreEqual(
                "first line",
                chat.SendRequests[0].Text);
            Assert.AreEqual(1, context.ViewModel.Assistant.Messages.Count);

            releaseSend.SetResult("answer");
            await WaitUntilAsync(
                () => context.ViewModel.Assistant.Messages.Count == 2,
                "The direct send did not complete.");

            var nativeChat = FindNamed<Arc.AiChat>(context.AssistantView, "Chat");
            await WaitUntilAsync(() => !nativeChat.IsBusy, "The native reply did not complete.");
            FindNamed<Arc.AiComposer>(nativeChat, Arc.AiChat.ComposerPart)
                .SetPrompt("second line");
            Dispatcher.UIThread.RunJobs();
            PressKey(
                context.Window,
                Key.Enter,
                PhysicalKey.Enter,
                RawInputModifiers.Shift);
            await Task.Delay(50);
            Dispatcher.UIThread.RunJobs();

            Assert.AreEqual(1, chat.SendRequests.Count);
            Assert.AreEqual(
                "second line\n",
                context.ViewModel.Assistant.Draft.Replace("\r\n", "\n", StringComparison.Ordinal));
        });
    }

    [TestMethod]
    public Task AssistantSend_EnterWaitsForImeCommit()
    {
        return UiTestRunner.RunAsync(async () =>
        {
            var chat = new UiChatService();
            await using var context = CreateWorkspace(chatService: chat);
            context.Window.Show();
            context.OpenAssistant();
            await WaitUntilAsync(
                () => context.ViewModel.Assistant.ModelName == chat.Settings.Model,
                "The assistant did not load its model setting.");

            context.AssistantView.FocusComposer();
            Dispatcher.UIThread.RunJobs();
            var nativeChat = FindNamed<Arc.AiChat>(context.AssistantView, "Chat");
            var composer = FindNamed<Arc.AiComposer>(nativeChat, Arc.AiChat.ComposerPart);
            var editor = FindNamed<Arc.TokenTextEditor>(composer, Arc.AiComposer.EditorPart);
            var textBox = FindNamed<TextBox>(editor, Arc.TokenTextEditor.TextBoxPart);
            Assert.IsTrue(textBox.Focus());
            context.Window.KeyTextInput("查看");

            var request = new TextInputMethodClientRequestedEventArgs
            {
                RoutedEvent = InputElement.TextInputMethodClientRequestedEvent,
            };
            textBox.RaiseEvent(request);
            Assert.IsNotNull(request.Client);
            request.Client.SetPreeditText("zhuangtai");
            Assert.IsTrue(editor.IsComposing);

            PressKey(context.Window, Key.Enter, PhysicalKey.Enter);
            Assert.HasCount(0, chat.SendRequests);
            Assert.IsTrue(textBox.IsFocused);
            Assert.AreEqual("查看", composer.Text);

            request.Client.SetPreeditText(string.Empty);
            context.Window.KeyTextInput("状态");
            Assert.IsFalse(editor.IsComposing);
            Assert.AreEqual("查看状态", composer.Text);
            Assert.HasCount(0, chat.SendRequests);

            PressKey(context.Window, Key.Enter, PhysicalKey.Enter);
            await WaitUntilAsync(() => chat.SendRequests.Count == 1, "The confirmed draft was not sent.");
            Assert.AreEqual("查看状态", chat.SendRequests[0].Text);
        });
    }

    [TestMethod]
    [DataRow("success")]
    [DataRow("failure")]
    [DataRow("cancel")]
    public Task AssistantNativeChat_ShowsPreviewBeforeConfirmingReply(string outcome)
    {
        return UiTestRunner.RunAsync(async () =>
        {
            const string first = "## First verified paragraph\n\n";
            const string final = first + "Second paragraph after validation.";
            var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var chat = new UiChatService
            {
                SendPreviewHandler = async (publish, token) =>
                {
                    publish(first);
                    await finish.Task.WaitAsync(token);
                    if (outcome == "failure")
                    {
                        throw new AiServiceException(AiErrorCategory.InvalidResponse, "invalid");
                    }

                    return final;
                },
            };
            await using var context = CreateWorkspace(chatService: chat);
            context.Window.Show();
            context.OpenAssistant();
            await WaitUntilAsync(
                () => context.ViewModel.Assistant.ModelName == chat.Settings.Model,
                "The assistant did not load its model setting.");
            var nativeChat = FindNamed<Arc.AiChat>(context.AssistantView, "Chat");
            nativeChat.Send("Show an early preview", []);
            await WaitUntilAsync(
                () => nativeChat.CurrentConversation?.Turns[0].SelectedVersion?.Reply.Text == first,
                "The native chat did not receive the first preview.");
            var renderDeadline = DateTimeOffset.UtcNow.AddSeconds(3);
            Arc.Markdown? rendered = null;
            while (rendered is null && DateTimeOffset.UtcNow < renderDeadline)
            {
                using var frame = context.Window.CaptureRenderedFrame();
                rendered = nativeChat.GetVisualDescendants().OfType<Arc.Markdown>()
                    .FirstOrDefault(markdown => markdown.IsEffectivelyVisible &&
                        markdown.Find("First verified paragraph", matchCase: true) > 0);
                if (rendered is null)
                {
                    await Task.Delay(25);
                }
            }

            Assert.IsNotNull(rendered, string.Join(", ", nativeChat.GetVisualDescendants()
                .OfType<Arc.Markdown>()
                .Select(markdown =>
                {
                    var document = markdown.Stream?.Document;
                    return $"visible={markdown.IsEffectivelyVisible} size={markdown.Bounds.Size} " +
                           $"length={document?.Length} version={document?.Version} " +
                           $"snapshot={document?.Latest.Version} source={document?.GetText(0, document.Length)} " +
                           $"outline={markdown.GetOutline().Count()}";
                })));
            Assert.IsTrue(nativeChat.IsBusy);
            Assert.HasCount(1, context.ViewModel.Assistant.Messages);

            if (outcome == "cancel")
            {
                nativeChat.StopReply();
            }
            else
            {
                finish.SetResult();
            }

            if (outcome == "success")
            {
                await WaitUntilAsync(() => !nativeChat.IsBusy, "The final reply did not complete.");
                Assert.AreEqual(final, nativeChat.CurrentConversation!.Turns[0].SelectedVersion!.Reply.Text);
                Assert.AreEqual(final, context.ViewModel.Assistant.Messages[1].Text);
            }
            else
            {
                await WaitUntilAsync(
                    () => !nativeChat.IsBusy &&
                          nativeChat.CurrentConversation?.Turns[0].SelectedVersion?.Reply.Text == "",
                    "A failed or cancelled reply left provisional Markdown in the chat.");
                Assert.HasCount(1, context.ViewModel.Assistant.Messages);
            }
        });
    }

    [TestMethod]
    public Task AssistantNativeChat_ShowsPreparedTextAndSeparatesDestinations()
    {
        return UiTestRunner.RunAsync(async () =>
        {
            var chat = new UiChatService { PrepareText = _ => "[user1] safe" };
            await using var context = CreateWorkspace(chatService: chat);
            context.Window.Show();
            context.OpenAssistant();
            await WaitUntilAsync(
                () => context.ViewModel.Assistant.CanEditDraft &&
                      context.ViewModel.Assistant.ModelName == chat.Settings.Model,
                "The assistant did not load its model setting.");
            var nativeChat = FindNamed<Arc.AiChat>(context.AssistantView, "Chat");

            nativeChat.Send("first private draft", []);
            await WaitUntilAsync(
                () => !nativeChat.IsBusy && chat.SendRequests.Count == 1,
                "The first native reply did not complete.");
            Assert.AreEqual("[user1] safe", nativeChat.CurrentConversation!.Turns[0]
                .SelectedVersion!.Prompt.Text);
            Assert.DoesNotContain("first private draft", nativeChat.CurrentConversation.Title);

            chat.RevisionIdentity = new object();
            nativeChat.Send("second private draft", []);
            await WaitUntilAsync(
                () => !nativeChat.IsBusy && chat.SendRequests.Count == 2,
                "The prompt did not complete after the model changed.");
            Assert.AreNotEqual(chat.SendRequests[0].ConversationId, chat.SendRequests[1].ConversationId);
            Assert.HasCount(1, nativeChat.CurrentConversation!.Turns);
            Assert.AreEqual("[user1] safe", nativeChat.CurrentConversation.Turns[0]
                .SelectedVersion!.Prompt.Text);
        });
    }

    [TestMethod]
    public Task AssistantHistory_DeleteButtonEnterDeletesWithoutOpeningConversation()
    {
        return UiTestRunner.RunAsync(async () =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("zh-Hans"));
            Palette.Apply(dark: false);
            await using var context = CreateWorkspace(CreateSeededHistory());
            context.Window.Show();
            Dispatcher.UIThread.RunJobs();
            context.OpenAssistant();
            await WaitUntilAsync(
                () => context.ViewModel.IsAssistantOpen &&
                      context.ViewModel.Assistant.Conversations.Count == 24,
                "The assistant history did not load.");

            context.ViewModel.Assistant.OpenHistoryCommand.Execute(null);
            var dialog = FindNamed<Arc.Dialog>(
                context.AssistantView,
                "HistoryDialog");
            await WaitUntilAsync(
                () => dialog.IsOpen,
                "The history dialog did not open.");
            var table = FindNamed<Arc.Table>(
                context.AssistantView,
                "HistoryTable");
            var first = context.ViewModel.Assistant.Conversations[0];
            await WaitUntilAsync(
                () => HasTextForItem(table, first, first.Title),
                "The first history row did not render.");

            var confirmationRequested =
                new TaskCompletionSource<AiConversationSummaryViewModel>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
            context.AssistantView.HistoryDeleteConfirmation = item =>
            {
                confirmationRequested.TrySetResult(item);
                return Task.FromResult(false);
            };
            var delete = FindHistoryDeleteButton(table, first);
            Dispatcher.UIThread.RunJobs();
            Assert.IsTrue(delete.Focus());
            Dispatcher.UIThread.RunJobs();
            var focused = TopLevel.GetTopLevel(context.AssistantView)?
                .FocusManager?
                .GetFocusedElement();
            Assert.AreSame(
                delete,
                focused,
                "The delete button did not keep keyboard focus.");
            PressKey(context.Window, Key.Enter, PhysicalKey.Enter);

            var requested = await confirmationRequested.Task.WaitAsync(
                TimeSpan.FromSeconds(5));
            Assert.AreSame(first, requested);
            Assert.AreEqual(
                24,
                context.ViewModel.Assistant.Conversations.Count);
            Assert.IsTrue(dialog.IsOpen);
            Assert.AreEqual(0, context.ViewModel.Assistant.Messages.Count);
        });
    }

    [TestMethod]
    public Task RdpComposer_SendsImageOnceAndClearsAttachmentsWhenLeavingTheTab()
    {
        return UiTestRunner.RunAsync(async () =>
        {
            const string imageName = "rdp-fixture.png";
            const string png = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAAEElEQVR4AQEFAPr/AKq7zP8HdQMxFRtf4wAAAABJRU5ErkJggg==";
            var path = Path.Combine(_testDirectory, imageName);
            await File.WriteAllBytesAsync(path, Convert.FromBase64String(png));
            using var secrets = new UiMemorySecretStore();
            using var models = new AiModelCatalogClient();
            var handler = new AiAssistantViewModelTests.ProtocolChatHandler();
            var redactor = new SensitiveTextRedactor();
            var aliases = new ConversationAliasRegistry();
            using var client = new OpenAiChatCompletionsClient(handler, secrets, redactor, aliases);
            var settings = new AiSettingsService(Path.Combine(_testDirectory, "ai.db"), secrets, models, redactor);
            using var key = SecretMaterial.FromString(Guid.NewGuid().ToString("N"));
            await settings.SaveAsync("https://ai.example.test/v1", "vision-fixture",
                AiProtocol.OpenAiChatCompletions, AiKeyChange.Replace, key);
            var history = new UiHistoryService();
            await using var context = CreateWorkspace(history, new AiChatService(settings, client, redactor, aliases));
            var workspace = context.ViewModel;
            var factory = new UiRdpConnectionFactory();
            var connection = new FakeRdpSessionConnection();
            factory.EnqueueConnection(connection);
            var session = new RdpSessionTabViewModel(new HostProfile
            {
                Id = Guid.NewGuid(), Name = "RDP fixture", Address = "192.0.2.10",
                Port = 3389, Protocol = ConnectionProtocol.Rdp,
            }, factory);
            context.Window.Show();
            workspace.AddSession(session);
            workspace.SelectedTab = session;
            await session.ConnectAsync();
            await workspace.ToggleAssistantCommand.ExecuteAsync(null);
            context.Window.UpdateLayout();
            var chat = FindNamed<Arc.AiChat>(context.AssistantView, "Chat");
            await WaitUntilAsync(() => chat.GetVisualDescendants().OfType<Arc.AiComposer>()
                .Any(control => control.IsEffectivelyVisible), "The RDP chat composer did not render.");
            var composer = FindNamed<Arc.AiComposer>(chat, Arc.AiChat.ComposerPart);
            await WaitUntilAsync(
                () => session.IsConnected && workspace.Assistant.CanAttachImage &&
                      chat.IsAttachmentEnabled,
                "The RDP assistant did not bind image attachments after connecting.");
            Assert.IsTrue(chat.IsAttachmentEnabled);
            var file = await context.Window.StorageProvider.TryGetFileFromPathAsync(path);
            Assert.IsNotNull(file);
            Assert.IsTrue(await composer.AddFilesAsync([file]));
            context.AssistantView.FocusComposer();
            PressKey(context.Window, Key.Enter, PhysicalKey.Enter);
            await WaitUntilAsync(() => !chat.IsBusy && workspace.Assistant.Messages.Count == 2,
                "The image turn did not finish.");
            Assert.HasCount(1, handler.Requests);
            using var first = JsonDocument.Parse(handler.Requests[0].Body);
            Assert.IsFalse(first.RootElement.TryGetProperty("tools", out _));
            var parts = first.RootElement.GetProperty("messages").EnumerateArray().Last().GetProperty("content");
            Assert.AreEqual(Strings.Get("AssistantImagePrompt"), parts[0].GetProperty("text").GetString());
            Assert.AreEqual("data:image/png;base64," + png, parts[1].GetProperty("image_url").GetProperty("url").GetString());
            var saved = await history.GetAsync(workspace.Assistant.ActiveConversationId);
            Assert.IsNotNull(saved);
            CollectionAssert.AreEqual(new[] { Strings.Get("AssistantImagePrompt"), "answer" },
                saved.Messages.Select(message => message.Content).ToArray());
            Assert.AreEqual(0, connection.QueueInputCalls);

            Assert.IsTrue(await composer.AddFilesAsync([file]));
            Assert.HasCount(1, composer.Attachments);
            workspace.SelectedTab = null;
            await WaitUntilAsync(() => !chat.IsAttachmentEnabled && composer.Attachments.Count == 0,
                "The pending image followed the user out of the RDP chat.");
            workspace.SelectedTab = session;
            composer.Text = "Please explain in more detail.";
            context.AssistantView.FocusComposer();
            PressKey(context.Window, Key.Enter, PhysicalKey.Enter);
            await WaitUntilAsync(() => !chat.IsBusy && workspace.Assistant.Messages.Count == 4,
                "The text follow-up did not finish.");
            Assert.HasCount(2, handler.Requests);
            using var followUp = JsonDocument.Parse(handler.Requests[1].Body);
            var messages = followUp.RootElement.GetProperty("messages").EnumerateArray().ToArray();
            Assert.IsTrue(messages.All(message => message.GetProperty("content").ValueKind == JsonValueKind.String));
            Assert.IsFalse(followUp.RootElement.ToString().Contains(imageName, StringComparison.Ordinal));
            Assert.IsFalse(followUp.RootElement.ToString().Contains(png, StringComparison.Ordinal));
            Assert.AreEqual("Please explain in more detail.", messages[^1].GetProperty("content").GetString());
        });
    }

    private AssistantUiWorkspace CreateWorkspace(
        IAiConversationHistoryService? historyService = null,
        IAiChatService? chatService = null)
    {
        return new AssistantUiWorkspace(
            _testDirectory,
            chatService ?? new UiChatService(),
            historyService);
    }

    private static UiHistoryService CreateSeededHistory()
    {
        var history = new UiHistoryService();
        string[] titles =
        [
            "deployment notes",
            "server triage",
            "nginx restart check",
            "disk usage review",
            "ssh key rotation",
            "database backup",
            "container logs",
            "firewall rules",
            "certificate renewal",
            "port conflict",
            "service restart",
            "log cleanup",
            "network latency",
            "package upgrade",
            "user permissions",
            "dns resolution",
            "swap usage",
            "time sync",
            "cron schedule",
            "file permissions",
            "systemd units",
            "kernel update",
            "backup verification",
            "incident review",
        ];
        var newest = new DateTimeOffset(
            2026,
            12,
            7,
            10,
            15,
            0,
            TimeSpan.Zero);
        for (var index = 0; index < titles.Length; index++)
        {
            history.Seed(
                Guid.NewGuid(),
                titles[index],
                newest.AddMinutes(-index * 37));
        }

        return history;
    }

    private static void AssertHistoryRowLayout(
        Arc.Table table,
        AiConversationSummaryViewModel item)
    {
        Dispatcher.UIThread.RunJobs();
        var blocks = table.GetVisualDescendants()
            .OfType<TextBlock>()
            .Where(block =>
                block.IsEffectivelyVisible &&
                ReferenceEquals(block.DataContext, item))
            .ToArray();
        var itemBlocks = table.GetVisualDescendants()
            .OfType<TextBlock>()
            .Where(block => ReferenceEquals(block.DataContext, item))
            .ToArray();
        var title = blocks.SingleOrDefault(block =>
            string.Equals(block.Text, item.Title, StringComparison.Ordinal));
        var time = blocks.SingleOrDefault(block =>
            string.Equals(
                block.Text,
                item.LastActivityLocalText,
                StringComparison.Ordinal));
        var archived = blocks.SingleOrDefault(block =>
            string.Equals(
                block.Text,
                Strings.Get("AssistantArchived"),
                StringComparison.Ordinal));
        var delete = FindHistoryDeleteButtonOrDefault(table, item);
        Assert.IsNotNull(title, $"The title cell for '{item.Title}' did not render.");
        Assert.IsNotNull(time, $"The time cell for '{item.Title}' did not render.");
        Assert.IsNotNull(
            archived,
            $"The archive flag for '{item.Title}' did not render. " +
            $"ReadOnly={item.IsReadOnly}; blocks=" +
            string.Join(
                " | ",
                itemBlocks.Select(block =>
                    $"{block.Text}[visible={block.IsEffectivelyVisible}," +
                    $"self={block.IsVisible}]")));
        Assert.IsNotNull(delete, $"The delete button for '{item.Title}' did not render.");

        var titleBounds = BoundsIn(title, table);
        var timeBounds = BoundsIn(time, table);
        var archiveBounds = BoundsIn(archived, table);
        var deleteBounds = BoundsIn(delete, table);
        Assert.AreEqual(
            CenterY(titleBounds),
            CenterY(timeBounds),
            1.5,
            $"The title and time for '{item.Title}' were not on one row.");
        Assert.AreEqual(
            CenterY(titleBounds),
            CenterY(archiveBounds),
            1.5,
            $"The title and archive flag for '{item.Title}' were not on one row.");
        Assert.AreEqual(
            CenterY(titleBounds),
            CenterY(deleteBounds),
            1.5,
            $"The title and delete button for '{item.Title}' were not on one row.");
        Assert.IsTrue(
            timeBounds.Left >= titleBounds.Left + 120,
            $"The time column for '{item.Title}' was not clearly separated.");
        Assert.IsTrue(
            titleBounds.Right <= archiveBounds.Left + 0.5,
            $"The title overlapped the archive flag for '{item.Title}'.");
        Assert.IsTrue(
            archiveBounds.Right + 2 <= deleteBounds.Left,
            $"The archive flag overlapped the delete button for '{item.Title}'.");
        Assert.IsTrue(
            deleteBounds.Right + 8 <= timeBounds.Left,
            $"The delete button overlapped the time column for '{item.Title}'.");
    }

    private static Rect BoundsIn(Visual visual, Visual ancestor)
    {
        var origin = visual.TranslatePoint(default, ancestor);
        Assert.IsNotNull(origin);
        return new Rect(origin.Value, visual.Bounds.Size);
    }

    private static Arc.Button FindHistoryDeleteButton(
        Arc.Table table,
        AiConversationSummaryViewModel item)
    {
        return FindHistoryDeleteButtonOrDefault(table, item)
            ?? throw new InvalidOperationException(
                $"The delete button for '{item.Title}' did not render.");
    }

    private static Arc.Button? FindHistoryDeleteButtonOrDefault(
        Arc.Table table,
        AiConversationSummaryViewModel item)
    {
        return table.GetVisualDescendants()
            .OfType<Arc.Button>()
            .SingleOrDefault(button =>
                button.IsEffectivelyVisible &&
                ReferenceEquals(button.DataContext, item) &&
                string.Equals(
                    AutomationProperties.GetName(button),
                    Strings.Get("AssistantHistoryDelete"),
                    StringComparison.Ordinal));
    }

    private static void PressKey(
        Window window,
        Key key,
        PhysicalKey physicalKey,
        RawInputModifiers modifiers = RawInputModifiers.None)
    {
        window.KeyPress(
            key,
            modifiers,
            physicalKey,
            string.Empty);
        if (window.IsVisible)
        {
            window.KeyRelease(
                key,
                modifiers,
                physicalKey,
                string.Empty);
        }

        Dispatcher.UIThread.RunJobs();
    }

    private static double CenterY(Rect bounds)
    {
        return bounds.Top + bounds.Height / 2;
    }

    private static bool HasTextForItem(
        Visual root,
        AiConversationSummaryViewModel item,
        string text)
    {
        return root.GetVisualDescendants()
            .OfType<TextBlock>()
            .Any(block =>
                block.IsEffectivelyVisible &&
                ReferenceEquals(block.DataContext, item) &&
                string.Equals(block.Text, text, StringComparison.Ordinal));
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
        Assert.IsTrue(new FileInfo(path).Length > 1_024);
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

    private static bool HasText(Visual root, string text)
    {
        return root.GetVisualDescendants()
            .OfType<TextBlock>()
            .Any(block =>
                block.IsEffectivelyVisible &&
                block.Text == text);
    }

    private static T FindNamed<T>(Visual root, string name)
        where T : Control
    {
        var found = root.GetVisualDescendants()
            .OfType<T>()
            .FirstOrDefault(control => control.Name == name);
        if (found is not null)
        {
            return found;
        }

        if (root is Control control &&
            control.FindControl<T>(name) is { } named)
        {
            return named;
        }

        throw new InvalidOperationException(
            $"Could not find control '{name}'.");
    }

    private string ScreenshotDirectory
    {
        get
        {
            var directory = Path.Combine(
                FindRepositoryRoot(),
                "artifacts",
                "verify",
                "r10-assistant",
                "20261207-r10-ui",
                "screenshots");
            Directory.CreateDirectory(directory);
            return directory;
        }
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

    private sealed class AssistantUiWorkspace : IAsyncDisposable
    {
        public AssistantUiWorkspace(
            string directory,
            IAiChatService chatService,
            IAiConversationHistoryService? historyService)
        {
            HostStore = new SqliteHostStore(
                Path.Combine(directory, "workspace.db"));
            Secrets = new UiMemorySecretStore();
            HostLibrary = new HostLibraryService(HostStore, Secrets);
            Appearance = new AppearanceSettingsViewModel(
                new AppearanceSettingsStore(
                    Path.Combine(directory, "appearance.json")));
            ViewModel = new WorkspaceViewModel(
                HostLibrary,
                new UiSshConnectionFactory(),
                appearanceSettings: Appearance,
                aiChatService: chatService,
                aiHistoryService: historyService);
            Window = new WorkspaceWindow(ViewModel)
            {
                Width = 1440,
                Height = 900,
            };
        }

        public SqliteHostStore HostStore { get; }

        public UiMemorySecretStore Secrets { get; }

        public HostLibraryService HostLibrary { get; }

        public AppearanceSettingsViewModel Appearance { get; }

        public WorkspaceViewModel ViewModel { get; }

        public WorkspaceWindow Window { get; }

        public void OpenAssistant()
        {
            ViewModel.ToggleAssistantCommand.Execute(null);
            Window.UpdateLayout();
        }

        public AiAssistantView AssistantView =>
            FindNamed<AiAssistantView>(Window, "AssistantPanel");

        public async ValueTask DisposeAsync()
        {
            Window.Close();
            Dispatcher.UIThread.RunJobs();
            await ViewModel.DisposeAsync();
            HostLibrary.Dispose();
            HostStore.Dispose();
            Secrets.Dispose();
        }
    }

    private sealed class UiChatService : IAiChatService
    {
        public object ServiceIdentity { get; } = new();

        public object RevisionIdentity { get; set; } = new();
        public Func<string, string>? PrepareText { get; init; }
        public Func<Action<string>, CancellationToken, Task<string>>? SendPreviewHandler { get; init; }

        public AiSettingsSnapshot Settings { get; } = new(
            "https://api.example.test/v1",
            "model-a",
            AiProtocol.OpenAiChatCompletions,
            HasApiKey: true);

        public Func<
            AiChatPreview,
            IReadOnlyList<AiMessage>,
            CancellationToken,
            Task<string>>? SendHandler { get; set; }

        public List<AiChatPreview> SendRequests { get; } = [];

        public Task<AiSettingsSnapshot> GetSettingsAsync(
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(Settings);
        }

        public Task<AiChatPreview> PrepareAsync(
            Guid conversationId,
            HostProfile? host,
            string draft,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(
                new AiChatPreview(
                    conversationId,
                    PrepareText?.Invoke(draft) ?? draft,
                    Settings.Model,
                    ServiceIdentity,
                    RevisionIdentity));
        }

        public Task<string> SendAsync(
            AiChatPreview preview,
            IReadOnlyList<AiMessage> earlierMessages,
            CancellationToken cancellationToken = default)
        {
            SendRequests.Add(preview);
            return SendHandler is null
                ? Task.FromResult("answer")
                : SendHandler(
                    preview,
                    earlierMessages,
                    cancellationToken);
        }

        public Task<string> SendWithPreviewAsync(
            AiChatPreview preview,
            IReadOnlyList<AiMessage> earlierMessages,
            Action<string> publishPreview,
            CancellationToken cancellationToken)
        {
            return SendPreviewHandler is null
                ? SendAsync(preview, earlierMessages, cancellationToken)
                : SendPreviewHandler(publishPreview, cancellationToken);
        }

        public void ForgetConversation(Guid conversationId)
        {
        }
    }

    private sealed class UiHistoryService :
        IAiConversationHistoryService
    {
        private readonly Dictionary<Guid, AiHistoryTranscript> _records = [];

        public void Seed(
            Guid conversationId,
            string title,
            DateTimeOffset lastActivityUtc)
        {
            var summary = new AiHistorySummary(
                conversationId,
                SessionId: null,
                HostId: null,
                Protocol: null,
                title,
                lastActivityUtc);
            _records[conversationId] = new AiHistoryTranscript(
                summary,
                [
                    new AiMessage(AiRole.User, title),
                    new AiMessage(AiRole.Assistant, "answer"),
                ]);
        }

        public Task<IReadOnlyList<AiHistorySummary>> ListAsync(
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult<IReadOnlyList<AiHistorySummary>>(
                _records.Values
                    .Select(static transcript => transcript.Summary)
                    .OrderByDescending(static summary =>
                        summary.LastActivityUtc)
                    .ToArray());
        }

        public Task<AiHistoryTranscript?> GetAsync(
            Guid conversationId,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(
                _records.GetValueOrDefault(conversationId));
        }

        public Task<AiHistoryWriteStatus> SaveAsync(
            AiHistoryTranscript transcript,
            CancellationToken cancellationToken = default)
        {
            _records[transcript.Summary.ConversationId] = transcript;
            return Task.FromResult(AiHistoryWriteStatus.Saved);
        }

        public Task DeleteAsync(
            Guid conversationId,
            CancellationToken cancellationToken = default)
        {
            _records.Remove(conversationId);
            return Task.CompletedTask;
        }
    }
}
