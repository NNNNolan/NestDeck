using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.AI;
using NestDeck.Core.AI;
using NestDeck.Core.Security;
using NestDeck.Data.Hosts;
using NestDeck.Security;
using NestDeck.Services.Ai;
using NestDeck.Services.Hosts;
using NestDeck.Platform;
using NestDeck.Resources;
using NestDeck.Styles;
using NestDeck.ViewModels.Settings;
using NestDeck.ViewModels.Workspace;
using NestDeck.Views.Ai;
using NestDeck.Views.Settings;
using NestDeck.Views.Workspace;
using Arc = TKCode.Arc;

namespace NestDeck.UI.Tests;

[TestClass]
public sealed class AiSettingsDialogLayoutUiTests
{
    private const string SavedBaseAddress =
        "https://api.example.test/v1";
    private const string SavedKey = "saved-test-key";
    private const string SavedModel = "saved-model";
    private const string DialogKey = "dialog-test-key";
    private const string ModelsJson =
        """
        {"data":[{"id":"model-a"},{"id":"model-b"}]}
        """;

    private static readonly (
        double Width,
        double Height,
        string Label)[] LogicalViewports =
    [
        (1440, 900, "1440x900"),
        (900, 600, "900x600-minimum"),
        (1152, 720, "1152x720-125pct-logical"),
        (960, 600, "960x600-150pct-logical"),
    ];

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

    [DataTestMethod]
    [DataRow(false, "light")]
    [DataRow(true, "dark")]
    public Task AiSettingsDialog_FromSidebarGearCommand_FitsNativeDialogAtLogicalViewports(
        bool dark,
        string themeName)
    {
        var screenshotDirectory = CurrentRequestScreenshotDirectory();

        return UiTestRunner.RunAsync(async () =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("zh-Hans"));
            Palette.Apply(dark);
            using var secretStore = new UiMemorySecretStore();
            using var handler = new StubHttpMessageHandler(
                static (_, _) => Task.FromResult(JsonResponse(ModelsJson)));
            using var catalog = new AiModelCatalogClient(handler);
            var service = CreateService(secretStore, catalog);
            await SeedSettingsAsync(service);
            using var ai = new AiSettingsViewModel(service);
            var appearance = new AppearanceSettingsViewModel(
                new AppearanceSettingsStore(AppearancePath),
                ai);
            await using var context = new SettingsDialogWorkspace(
                _testDirectory,
                appearance);

            context.Window.Show();
            Dispatcher.UIThread.RunJobs();
            await OpenAssistantAsync(
                context.Window,
                context.ViewModel);
            var assistant = FindNamed<AiAssistantView>(
                context.Window,
                "AssistantPanel");
            var gear = FindNamed<Arc.Button>(
                assistant,
                "SettingsButton");

            foreach (var viewport in LogicalViewports)
            {
                context.Window.Width = viewport.Width;
                context.Window.Height = viewport.Height;
                await WaitUntilAsync(
                    () =>
                        Math.Abs(
                            context.Window.ClientSize.Width -
                            viewport.Width) <= 0.5 &&
                        Math.Abs(
                            context.Window.ClientSize.Height -
                            viewport.Height) <= 0.5,
                    $"The workspace did not reach {viewport.Label}.");
                Dispatcher.UIThread.RunJobs();

                var parts = await OpenDialogAsync(
                    context.Window,
                    gear,
                    ai);
                var geometry = await WaitForStableDialogGeometryAsync(
                    context.Window,
                    parts,
                    viewport.Label);
                AssertInitialScrollOffset(
                    geometry.ScrollViewer,
                    viewport.Label);
                CaptureScreenshot(
                    context.Window,
                    screenshotDirectory,
                    $"ai-settings-dialog-{themeName}-{viewport.Label}.png",
                    viewport.Width,
                    viewport.Height);
                if (viewport.Label == "1440x900")
                {
                    CaptureAiSelectStates(
                        context.Window,
                        parts.Settings,
                        screenshotDirectory,
                        themeName,
                        viewport.Width,
                        viewport.Height);
                }
                AssertDialogLayout(
                    context.Window,
                    parts,
                    geometry,
                    viewport.Label);
                await CloseDialogAsync(context.Window, parts.Dialog);
            }
        });
    }

    [DataTestMethod]
    [DataRow(false, "light")]
    [DataRow(true, "dark")]
    public Task AiSettingsDialog_LoadsFetchesAndSavesThroughBoundControls(
        bool dark,
        string themeName)
    {
        var screenshotDirectory = CurrentRequestScreenshotDirectory();

        return UiTestRunner.RunAsync(async () =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("zh-Hans"));
            Palette.Apply(dark);
            using var secretStore = new UiMemorySecretStore();
            using var handler = new StubHttpMessageHandler(
                static (_, _) => Task.FromResult(JsonResponse(ModelsJson)));
            using var catalog = new AiModelCatalogClient(handler);
            var service = CreateService(secretStore, catalog);
            await SeedSettingsAsync(service);
            using var ai = new AiSettingsViewModel(service);
            var appearance = new AppearanceSettingsViewModel(
                new AppearanceSettingsStore(AppearancePath),
                ai);
            await using var context = new SettingsDialogWorkspace(
                _testDirectory,
                appearance);

            context.Window.Show();
            Dispatcher.UIThread.RunJobs();
            context.Window.Width = 900;
            context.Window.Height = 600;
            await WaitUntilAsync(
                () =>
                    Math.Abs(context.Window.ClientSize.Width - 900) <= 0.5 &&
                    Math.Abs(context.Window.ClientSize.Height - 600) <= 0.5,
                "The workspace did not reach 900x600 for the bound save test.");
            await OpenAssistantAsync(
                context.Window,
                context.ViewModel);
            var assistant = FindNamed<AiAssistantView>(
                context.Window,
                "AssistantPanel");
            var gear = FindNamed<Arc.Button>(
                assistant,
                "SettingsButton");
            var parts = await OpenDialogAsync(
                context.Window,
                gear,
                ai);

            var baseAddress = FindNamed<Arc.Input>(
                parts.Settings,
                "AiBaseAddressInput");
            var apiKey = FindNamed<Arc.PasswordField>(
                parts.Settings,
                "AiApiKeyField");
            var protocol = FindNamed<Arc.Select>(
                parts.Settings,
                "AiProtocolSelect");
            var model = FindNamed<Arc.Select>(
                parts.Settings,
                "AiModelSelect");
            var reviewModel = FindNamed<Arc.Select>(
                parts.Settings,
                "AiReviewModelSelect");
            var reasoningEffort = FindNamed<Arc.Select>(
                parts.Settings,
                "AiReasoningEffortSelect");
            var contextWindow = FindNamed<Arc.Select>(
                parts.Settings,
                "AiContextWindowSelect");
            var inlineTaskModel = FindNamed<Arc.Select>(
                parts.Settings,
                "AiInlineTaskModelSelect");
            var completionModel = FindNamed<Arc.Select>(
                parts.Settings,
                "AiCompletionModelSelect");
            var getModels = FindNamed<Arc.Button>(
                parts.Settings,
                "AiGetModelsButton");
            var pauseEverySteps = FindNamed<Arc.Select>(
                parts.Settings,
                "AiPauseEveryStepsSelect");
            var maxToolsPerReply = FindNamed<Arc.Select>(
                parts.Settings,
                "AiMaxToolsPerReplySelect");

            Assert.AreEqual(SavedBaseAddress, baseAddress.Text);
            Assert.AreEqual(
                Strings.Get("SettingsAiBaseAddress"),
                SettingsRowHeaderFor(baseAddress));
            Assert.AreEqual(
                Strings.Get("SettingsAiBaseAddressHint"),
                SettingsRowDescriptionFor(baseAddress));
            Assert.AreEqual(
                Strings.Get("SettingsAiApiKey"),
                SettingsRowHeaderFor(apiKey));
            Assert.AreEqual(string.Empty, apiKey.Text);
            Assert.AreEqual(
                Strings.Get("SettingsAiKeySaved"),
                FindNamed<TextBlock>(
                    parts.Settings,
                    "AiApiKeyStatus").Text);
            Assert.AreEqual(
                Strings.Get("SettingsAiProtocol"),
                SettingsRowHeaderFor(protocol));
            Assert.AreEqual(
                Strings.Get("SettingsAiModel"),
                SettingsRowHeaderFor(model));
            Assert.AreSame(ai.SelectedProtocol, protocol.SelectedItem);
            Assert.AreEqual(
                AiProtocol.OpenAiChatCompletions,
                ai.SelectedProtocol.Value);
            Assert.AreEqual(SavedModel, ai.SavedModel);
            Assert.IsTrue(ai.ShowSavedModel);
            Assert.AreEqual(SavedModel, model.Placeholder);
            Assert.IsNull(model.SelectedItem);
            Assert.AreSame(ai.GetModelsCommand, getModels.Command);
            AssertArcSelect(
                pauseEverySteps,
                Strings.Get("SettingsAiPauseNever"),
                Strings.Get("SettingsAiPauseNever"),
                "20",
                "50",
                "100",
                "200");
            AssertArcSelect(
                maxToolsPerReply,
                "25",
                "8",
                "16",
                "25",
                "50",
                "100");
            AssertArcSelect(
                protocol,
                Strings.Get("SettingsAiProtocolOpenAiChatCompletions"),
                Strings.Get("SettingsAiProtocolOpenAiChatCompletions"),
                Strings.Get("SettingsAiProtocolOpenAiResponses"),
                Strings.Get("SettingsAiProtocolAnthropicMessages"));
            AssertArcSelect(
                reasoningEffort,
                Strings.Get("SettingsAiReasoningModelDefault"),
                Strings.Get("SettingsAiReasoningModelDefault"),
                Strings.Get("SettingsAiReasoningOff"),
                Strings.Get("SettingsAiReasoningLow"),
                Strings.Get("SettingsAiReasoningMedium"),
                Strings.Get("SettingsAiReasoningHigh"));
            AssertArcSelect(
                contextWindow,
                Strings.Get("SettingsAiContext1M"),
                Strings.Get("SettingsAiContext1M"),
                Strings.Get("SettingsAiContext256K"),
                Strings.Get("SettingsAiContextCustom"));
            AssertArcSelect(
                reviewModel,
                Strings.Get("SettingsAiFollowDefaultModel"),
                Strings.Get("SettingsAiFollowDefaultModel"),
                SavedModel);
            AssertArcSelect(
                inlineTaskModel,
                Strings.Get("SettingsAiFollowDefaultModel"),
                Strings.Get("SettingsAiFollowDefaultModel"),
                SavedModel);
            AssertArcSelect(
                completionModel,
                Strings.Get("SettingsAiFollowDefaultModel"),
                Strings.Get("SettingsAiFollowDefaultModel"),
                SavedModel);

            protocol.SelectedItem = ai.ProtocolOptions[1];
            Dispatcher.UIThread.RunJobs();
            Assert.AreEqual(
                AiProtocol.OpenAiResponses,
                ai.SelectedProtocol.Value);
            protocol.SelectedItem = ai.ProtocolOptions[0];
            Dispatcher.UIThread.RunJobs();
            Assert.AreEqual(
                AiProtocol.OpenAiChatCompletions,
                ai.SelectedProtocol.Value);
            ai.SelectedReasoningEffort =
                ai.ReasoningEffortOptions.Single(option =>
                    option.Value == AiReasoningEffort.Medium);
            ai.SelectedContextWindow =
                ai.ContextWindowOptions.Single(option =>
                    option.Value == 256 * 1024);
            ai.PauseEverySteps = 50;
            ai.MaxToolsPerReply = 16;
            Dispatcher.UIThread.RunJobs();
            Assert.AreEqual(
                Strings.Get("SettingsAiReasoningMedium"),
                reasoningEffort.SelectedText);
            Assert.AreEqual(
                Strings.Get("SettingsAiContext256K"),
                contextWindow.SelectedText);
            Assert.AreEqual("50", pauseEverySteps.SelectedText);
            Assert.AreEqual("16", maxToolsPerReply.SelectedText);
            AssertArcSelect(
                reasoningEffort,
                Strings.Get("SettingsAiReasoningMedium"),
                Strings.Get("SettingsAiReasoningModelDefault"),
                Strings.Get("SettingsAiReasoningOff"),
                Strings.Get("SettingsAiReasoningLow"),
                Strings.Get("SettingsAiReasoningMedium"),
                Strings.Get("SettingsAiReasoningHigh"));
            AssertArcSelect(
                contextWindow,
                Strings.Get("SettingsAiContext256K"),
                Strings.Get("SettingsAiContext1M"),
                Strings.Get("SettingsAiContext256K"),
                Strings.Get("SettingsAiContextCustom"));

            apiKey.Text = DialogKey;
            Dispatcher.UIThread.RunJobs();
            Assert.AreEqual(DialogKey, ai.NewApiKey);

            await ai.GetModelsCommand.ExecuteAsync(null);
            Dispatcher.UIThread.RunJobs();
            Assert.AreEqual(1, handler.Requests.Count);
            Assert.AreEqual(
                new Uri(SavedBaseAddress + "/models"),
                handler.Requests[0].Uri);
            Assert.AreEqual(
                new AuthenticationHeaderValue("Bearer", DialogKey),
                handler.Requests[0].Authorization);
            Assert.AreEqual(2, ai.AvailableModels.Count);

            await WaitUntilAsync(
                () =>
                    model.ItemsSource?.Cast<string>()
                        .Contains("model-a") == true,
                "The fetched model choices did not bind to the dialog.");
            model.SelectedItem = "model-a";
            Dispatcher.UIThread.RunJobs();
            AssertArcSelect(
                model,
                "model-a",
                "model-a",
                "model-b");
            Assert.AreEqual("model-a", ai.SelectedModel);
            Assert.IsTrue(ai.CanSave);

            var populatedGeometry = await WaitForStableDialogGeometryAsync(
                context.Window,
                parts,
                $"900x600-populated-{themeName}");
            AssertInitialScrollOffset(
                populatedGeometry.ScrollViewer,
                $"900x600-populated-{themeName}");
            CaptureScreenshot(
                context.Window,
                screenshotDirectory,
                $"ai-settings-dialog-{themeName}-900x600-populated.png",
                900,
                600);
            AssertDialogLayout(
                context.Window,
                parts,
                populatedGeometry,
                $"900x600-populated-{themeName}");
            var save = FindNamed<Arc.Button>(
                parts.Settings,
                "PART_SaveButton");
            var discard = FindNamed<Arc.Button>(
                parts.Settings,
                "PART_DiscardButton");
            AssertControlFits(
                context.Window,
                parts.Surface,
                discard,
                "discard");
            AssertControlFits(
                context.Window,
                parts.Surface,
                save,
                "save");
            await ClickButtonAsync(context.Window, save);
            await WaitUntilAsync(
                () => !parts.Dialog.IsOpen,
                "The native save button did not close the AI settings dialog.");
            Assert.IsFalse(parts.Dialog.IsOpen);
            Assert.IsFalse(ai.IsStatusError);

            var persisted = await service.LoadAsync();
            Assert.AreEqual(SavedBaseAddress, persisted.BaseAddress);
            Assert.AreEqual("model-a", persisted.Model);
            Assert.AreEqual(
                AiProtocol.OpenAiChatCompletions,
                persisted.Protocol);
            Assert.AreEqual(50, persisted.PauseEverySteps);
            Assert.AreEqual(16, persisted.MaxToolsPerReply);
            Assert.IsTrue(persisted.HasApiKey);

            context.ViewModel.ShowSettingsCommand.Execute(null);
            await WaitUntilAsync(
                () =>
                    context.ViewModel.IsSettingsVisible &&
                    FindNamed<SettingsView>(
                        context.Window,
                        "SettingsPage").IsEffectivelyVisible,
                "The normal AI settings page did not reopen.");
            var page = FindNamed<SettingsView>(
                context.Window,
                "SettingsPage");
            SelectAiSection(page);
            await WaitUntilAsync(
                () => ai.IsLoaded,
                "The normal AI settings page did not load.");
            Dispatcher.UIThread.RunJobs();
            AssertPageHasNoHorizontalOverflow(page);
        });
    }

    private static async Task<DialogParts> OpenDialogAsync(
        Window window,
        Arc.Button gear,
        AiSettingsViewModel ai)
    {
        var dialog = FindNamed<Arc.Dialog>(
            window,
            "AiSettingsDialog");
        gear.Command!.Execute(null);

        Arc.DialogSurface? surface = null;
        SettingsView? settings = null;
        var aiRendered = false;
        try
        {
            await WaitUntilAsync(
                () =>
                {
                    Dispatcher.UIThread.RunJobs();
                    surface = FindVisibleDialogSurface(window);
                    settings = window.GetVisualDescendants()
                        .OfType<SettingsView>()
                        .FirstOrDefault(view =>
                            view.Name == "AiSettingsDialogContent" &&
                            view.IsEffectivelyVisible);
                    aiRendered =
                        settings?.GetVisualDescendants()
                            .Any(control =>
                                control.Name == "AiSettingsPanel") == true;
                    return dialog.IsOpen &&
                           ai.IsLoaded &&
                           surface is not null &&
                           settings is not null &&
                           aiRendered;
                },
                "The AI settings dialog did not open from the sidebar gear.");
        }
        catch (AssertFailedException)
        {
            var currentPage = settings?.FindControl<Arc.SettingsPage>(
                "SettingsPageHost");
            var selectedSection = currentPage?.SelectedSection;
            var sectionParent = selectedSection?
                .GetVisualParent()?
                .GetType()
                .Name;
            var pageParent = currentPage?
                .GetVisualParent()?
                .GetType()
                .Name;
            var settingsChildren = settings is null
                ? string.Empty
                : string.Join(
                    ",",
                    settings.GetVisualDescendants()
                        .Take(40)
                        .Select(control =>
                            $"{control.GetType().Name}:{control.Name}"));
            var pageChildren = currentPage is null
                ? string.Empty
                : string.Join(
                    ",",
                    currentPage.GetVisualDescendants()
                        .Take(40)
                        .Select(control =>
                            $"{control.GetType().Name}:{control.Name}"));
            Assert.Fail(
                $"The AI settings dialog did not open. " +
                $"dialog={dialog.IsOpen} loaded={ai.IsLoaded} " +
                $"surface={surface is not null} " +
                $"settings={settings is not null} " +
                $"aiRendered={aiRendered} " +
                $"selected={currentPage?.SelectedSection?.Value} " +
                $"index={currentPage?.SelectedIndex} " +
                $"items={currentPage?.ItemCount} " +
                $"sectionParent={sectionParent} " +
                $"pageParent={pageParent} " +
                $"settingsChildren={settingsChildren} " +
                $"children={pageChildren}.");
        }

        Dispatcher.UIThread.RunJobs();

        var page = FindSettingsPage(settings!);
        Assert.AreEqual("ai", page.SelectedValue);
        Assert.AreEqual("ai", page.SelectedSection?.Value);
        Assert.AreEqual(string.Empty, page.Title);
        return new DialogParts(dialog, surface!, settings!);
    }

    private static async Task CloseDialogAsync(
        Window window,
        Arc.Dialog dialog)
    {
        dialog.IsOpen = false;
        await WaitUntilAsync(
            () =>
            {
                Dispatcher.UIThread.RunJobs();
                return !dialog.IsOpen &&
                       FindVisibleDialogSurface(window) is null;
            },
            "The AI settings dialog did not close.");
    }

    private static async Task OpenAssistantAsync(
        Window window,
        WorkspaceViewModel workspace)
    {
        var aiNavigation = FindNamed<Arc.Button>(
            window,
            "NavAiButton");
        aiNavigation.Command!.Execute(null);
        window.UpdateLayout();
        await WaitUntilAsync(
            () =>
                workspace.IsAssistantOpen &&
                FindNamed<AiAssistantView>(
                    window,
                    "AssistantPanel").IsEffectivelyVisible,
            "The sidebar AI assistant did not open.");
    }

    private static void AssertDialogLayout(
        Window window,
        DialogParts parts,
        DialogGeometry geometry,
        string viewport)
    {
        var surfaceBounds = GetWindowBounds(
            parts.Surface,
            window);
        Assert.AreEqual(
            440d,
            surfaceBounds.Width,
            0.5,
            $"The native Arc dialog width changed at {viewport}.");

        var content = FindNamed<Arc.SettingsPage>(
            parts.Settings,
            "SettingsPageHost");
        var contentBounds = GetWindowBounds(content, window);
        Assert.IsTrue(
            contentBounds.Left >= surfaceBounds.Left - 0.5 &&
            contentBounds.Right <= surfaceBounds.Right + 0.5,
            $"Settings content at {viewport} exceeds the dialog " +
            $"horizontally. Content {contentBounds}, surface " +
            $"{surfaceBounds}.");
        var contentFootprint =
            content.Bounds.Width +
            content.Margin.Left +
            content.Margin.Right;
        Assert.IsTrue(
            contentFootprint <= surfaceBounds.Width + 0.5,
            $"Settings content footprint {contentFootprint:0.##} " +
            $"exceeds {surfaceBounds.Width:0.##} at {viewport}.");

        var scrollViewer = geometry.ScrollViewer;
        Assert.IsTrue(
            scrollViewer.Extent.Width <=
            scrollViewer.Viewport.Width + 0.5,
            $"AI settings overflow horizontally at {viewport}. " +
            $"Extent {scrollViewer.Extent.Width}, " +
            $"viewport {scrollViewer.Viewport.Width}.");

        AssertControlFits(
            window,
            parts.Surface,
            geometry.BaseAddress,
            "Base URL");
        AssertControlFits(
            window,
            parts.Surface,
            geometry.ApiKey,
            "API key");
        AssertControlFits(
            window,
            parts.Surface,
            geometry.Protocol,
            "protocol");
        AssertControlFits(
            window,
            parts.Surface,
            geometry.Model,
            "model");
        AssertControlFits(
            window,
            parts.Surface,
            geometry.GetModels,
            "get models");
    }

    private static void AssertControlFits(
        Window window,
        Arc.DialogSurface surface,
        Control control,
        string label)
    {
        Assert.IsTrue(
            control.IsEffectivelyVisible,
            $"{label} is not visible.");
        Assert.IsTrue(
            control.Bounds.Width > 0.5 &&
            control.Bounds.Height > 0.5,
            $"{label} has no rendered size.");
        AssertNotClipped(
            window,
            surface,
            control,
            label);
    }

    private static async Task<DialogGeometry> WaitForStableDialogGeometryAsync(
        Window window,
        DialogParts parts,
        string viewport)
    {
        var content = FindNamed<Arc.SettingsPage>(
            parts.Settings,
            "SettingsPageHost");
        var aiPanel = FindNamed<StackPanel>(
            parts.Settings,
            "AiSettingsPanel");
        var scrollViewer = aiPanel.GetVisualAncestors()
            .OfType<ScrollViewer>()
            .FirstOrDefault();
        Assert.IsNotNull(
            scrollViewer,
            "The native settings content scroll was not found.");
        var geometry = new DialogGeometry(
            FindNamed<Arc.Input>(
                parts.Settings,
                "AiBaseAddressInput"),
            FindNamed<Arc.PasswordField>(
                parts.Settings,
                "AiApiKeyField"),
            FindNamed<Arc.Select>(
                parts.Settings,
                "AiProtocolSelect"),
            FindNamed<Arc.Select>(
                parts.Settings,
                "AiModelSelect"),
            FindNamed<Arc.Button>(
                parts.Settings,
                "AiGetModelsButton"),
            scrollViewer);
        var controls = new Control[]
        {
            parts.Surface,
            content,
            aiPanel,
            scrollViewer,
            geometry.BaseAddress,
            geometry.ApiKey,
            geometry.Protocol,
            geometry.Model,
            geometry.GetModels,
        };
        var detached = controls
            .Where(control =>
                control.TranslatePoint(new Point(0, 0), window) is null)
            .Select(control =>
            {
                var parents = new List<string>();
                for (var parent = control.GetVisualParent();
                     parent is not null && parents.Count < 8;
                     parent = parent.GetVisualParent())
                {
                    parents.Add(
                        $"{parent.GetType().Name}:{parent.Name}");
                }

                var instances = parts.Settings
                    .GetVisualDescendants()
                    .Count(candidate =>
                        candidate.Name == control.Name);
                return $"{control.GetType().Name}:{control.Name}" +
                       $" instances={instances} parents=" +
                       string.Join(">", parents);
            })
            .ToArray();
        Assert.AreEqual(
            0,
            detached.Length,
            $"Native dialog controls are detached at {viewport}. " +
            string.Join(" | ", detached));
        Rect[]? previousRects = null;
        Vector? previousOffset = null;
        var stableFrames = 0;
        for (var attempt = 0;
             attempt < 100 && stableFrames < 3;
             attempt++)
        {
            Dispatcher.UIThread.RunJobs();
            var currentRects = controls
                .Select(control => GetWindowBounds(control, window))
                .ToArray();
            var currentOffset = scrollViewer.Offset;
            stableFrames =
                previousRects is not null &&
                previousOffset is not null &&
                currentRects.Select((bounds, index) =>
                    bounds == previousRects[index]).All(equal => equal) &&
                currentOffset == previousOffset.Value
                    ? stableFrames + 1
                    : 0;
            previousRects = currentRects;
            previousOffset = currentOffset;
            await Task.Delay(50);
        }

        Assert.IsTrue(
            stableFrames >= 3,
            $"The AI settings geometry did not settle at {viewport}.");
        Assert.IsTrue(
            scrollViewer.Viewport.Width > 0.5 &&
            scrollViewer.Viewport.Height > 0.5 &&
            scrollViewer.Extent.Width > 0.5 &&
            scrollViewer.Extent.Height > 0.5,
            $"The AI settings ScrollArea did not measure at {viewport}.");
        return geometry;
    }

    private static void AssertInitialScrollOffset(
        ScrollViewer scrollViewer,
        string viewport)
    {
        Assert.AreEqual(
            0d,
            scrollViewer.Offset.X,
            0.5,
            $"The AI settings scroll offset was changed horizontally " +
            $"before capture at {viewport}.");
        Assert.AreEqual(
            0d,
            scrollViewer.Offset.Y,
            0.5,
            $"The AI settings scroll offset was changed vertically " +
            $"before capture at {viewport}.");
    }

    private static async Task ClickButtonAsync(
        Window window,
        Arc.Button button)
    {
        try
        {
            await WaitUntilAsync(
                () =>
                {
                    Dispatcher.UIThread.RunJobs();
                    return TryGetHittableButtonPoint(
                        window,
                        button,
                        out _);
                },
                "The native AI save button did not become hittable.");
        }
        catch (AssertFailedException)
        {
            AssertHittableButton(window, button);
        }
        if (!TryGetHittableButtonPoint(window, button, out var point))
        {
            AssertHittableButton(window, button);
        }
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

    private static void AssertHittableButton(
        Window window,
        Arc.Button button)
    {
        var centre = button.TranslatePoint(
            new Point(
                button.Bounds.Width / 2,
                button.Bounds.Height / 2),
            window);
        var hit = centre is { } hitPoint
            ? window.InputHitTest(hitPoint) as Control
            : null;
        var ancestors = button.GetVisualAncestors()
            .OfType<Control>()
            .Take(20)
            .Select(ancestor =>
            {
                var origin = ancestor.TranslatePoint(
                    new Point(0, 0),
                    window);
                return $"{ancestor.GetType().Name}:{ancestor.Name}" +
                       $"={origin}:{ancestor.Bounds}";
            });
        Assert.Fail(
            $"The native AI save button is not hittable at its centre. " +
            $"visible={button.IsEffectivelyVisible} " +
            $"enabled={button.IsEnabled} " +
            $"hitTestVisible={button.IsHitTestVisible} " +
            $"bounds={button.Bounds} " +
            $"centre={centre} " +
            $"hit={hit?.GetType().Name}:{hit?.Name} " +
            $"ancestors={string.Join(">", ancestors)}");
    }

    private static bool TryGetHittableButtonPoint(
        Window window,
        Arc.Button button,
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

    private static void AssertPageHasNoHorizontalOverflow(
        SettingsView page)
    {
        var aiPanel = FindNamed<StackPanel>(
            page,
            "AiSettingsPanel");
        var scrollViewer = aiPanel.GetVisualAncestors()
            .OfType<ScrollViewer>()
            .First();
        Assert.IsTrue(
            scrollViewer.Extent.Width <=
            scrollViewer.Viewport.Width + 0.5,
            "The normal AI settings page overflows horizontally.");
    }

    private static void SelectAiSection(SettingsView settingsView)
    {
        var page = FindSettingsPage(settingsView);
        var section = page.Items
            .OfType<Arc.SettingsSection>()
            .Single(candidate =>
                string.Equals(
                    candidate.Value as string,
                    "ai",
                    StringComparison.Ordinal));
        Assert.IsTrue(
            page.Select(section),
            "The AI settings section could not be selected.");
        Dispatcher.UIThread.RunJobs();
    }

    private static Arc.SettingsPage FindSettingsPage(
        SettingsView settingsView)
    {
        var page = settingsView.FindControl<Arc.SettingsPage>(
            "SettingsPageHost");
        Assert.IsNotNull(page, "The native settings page was not found.");
        return page;
    }

    private static void AssertNotClipped(
        Window window,
        Arc.DialogSurface surface,
        Control control,
        string label)
    {
        var bounds = GetWindowBounds(control, window);
        var scrollAncestors = control.GetVisualAncestors()
            .OfType<ScrollContentPresenter>()
            .ToArray();
        AssertRectInside(
            bounds,
            GetWindowBounds(surface, window),
            label,
            horizontalOnly: scrollAncestors.Length > 0);
        foreach (var ancestor in control.GetVisualAncestors()
                     .OfType<Control>()
                     .TakeWhile(ancestor =>
                         !ReferenceEquals(ancestor, window)))
        {
            if (!ancestor.ClipToBounds)
            {
                continue;
            }

            var ancestorBounds = GetWindowBounds(ancestor, window);
            if (scrollAncestors.Length > 0 ||
                ancestor is ScrollContentPresenter or ScrollViewer)
            {
                AssertRectInside(
                    bounds,
                    ancestorBounds,
                    $"{label} clipped by {ancestor.GetType().Name}",
                    horizontalOnly: true);
                continue;
            }

            AssertRectInside(
                bounds,
                ancestorBounds,
                $"{label} clipped by {ancestor.GetType().Name}");
        }
    }

    private static Rect GetWindowBounds(
        Control control,
        Window window)
    {
        var origin = control.TranslatePoint(
            new Point(0, 0),
            window);
        Assert.IsNotNull(
            origin,
            $"{control.GetType().Name} is not attached to the window.");
        return new Rect(origin.Value, control.Bounds.Size);
    }

    private static void AssertRectInside(
        Rect inner,
        Rect outer,
        string label,
        bool horizontalOnly = false)
    {
        const double tolerance = 0.5;
        if (horizontalOnly)
        {
            Assert.IsTrue(
                inner.Left >= outer.Left - tolerance &&
                inner.Right <= outer.Right + tolerance,
                $"{label} bounds {inner} exceed {outer} horizontally.");
            return;
        }

        Assert.IsTrue(
            inner.Left >= outer.Left - tolerance &&
            inner.Top >= outer.Top - tolerance &&
            inner.Right <= outer.Right + tolerance &&
            inner.Bottom <= outer.Bottom + tolerance,
            $"{label} bounds {inner} exceed {outer}.");
    }

    private static Arc.DialogSurface? FindVisibleDialogSurface(
        Window window)
    {
        return window.GetVisualDescendants()
            .OfType<Arc.DialogSurface>()
            .SingleOrDefault(surface =>
                surface.IsEffectivelyVisible);
    }

    private AiSettingsService CreateService(
        UiMemorySecretStore secretStore,
        AiModelCatalogClient catalog)
    {
        return new AiSettingsService(
            Path.Combine(_testDirectory, "remote.db"),
            secretStore,
            catalog,
            new SensitiveTextRedactor());
    }

    private static async Task SeedSettingsAsync(
        AiSettingsService service)
    {
        using var key = SecretMaterial.FromString(SavedKey);
        await service.SaveAsync(
            SavedBaseAddress,
            SavedModel,
            AiProtocol.OpenAiChatCompletions,
            AiKeyChange.Replace,
            key);
    }

    private static HttpResponseMessage JsonResponse(string json)
    {
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                json,
                Encoding.UTF8,
                "application/json"),
        };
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

    private static void CaptureAiSelectStates(
        Window window,
        Control settings,
        string directory,
        string themeName,
        double width,
        double height)
    {
        var protocol = FindNamed<Arc.Select>(
            settings,
            "AiProtocolSelect");
        CaptureScreenshot(
            window,
            directory,
            $"ai-settings-select-collapsed-{themeName}-1440x900.png",
            width,
            height);

        protocol.Open();
        Dispatcher.UIThread.RunJobs();
        try
        {
            Assert.IsTrue(
                protocol.IsOpen,
                "The AI protocol select did not open for the expanded screenshot.");
            CaptureScreenshot(
                window,
                directory,
                $"ai-settings-select-expanded-{themeName}-1440x900.png",
                width,
                height);
        }
        finally
        {
            protocol.Close();
            Dispatcher.UIThread.RunJobs();
        }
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

    private static T FindNamed<T>(
        Visual root,
        string name)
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

    private static void AssertArcSelect(
        Arc.Select select,
        string expectedSelectedText,
        params string[] expectedOptionTexts)
    {
        select.Open();
        Dispatcher.UIThread.RunJobs();
        try
        {
            Assert.IsTrue(
                select.IsOpen,
                $"{select.Name} did not open.");
            Assert.AreEqual(
                expectedSelectedText,
                select.SelectedText,
                $"{select.Name} selected text");
            CollectionAssert.AreEqual(
                expectedOptionTexts,
                GetArcSelectOptionTexts(select),
                $"{select.Name} option text");
        }
        finally
        {
            select.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    private static string[] GetArcSelectOptionTexts(Arc.Select select)
    {
        var optionHostType = select.GetType()
            .GetInterfaces()
            .Single(type => type.Name == "ISelectOptionHost");
        var entries = optionHostType
            .GetProperty("Entries")
            ?.GetValue(select) ??
            throw new InvalidOperationException(
                $"{select.Name} did not expose Arc option entries.");
        var count = (int)(entries.GetType()
            .GetProperty("Count")
            ?.GetValue(entries) ??
            throw new InvalidOperationException(
                $"{select.Name} did not expose an Arc option count."));
        var textAt = entries.GetType().GetMethod("TextAt") ??
            throw new InvalidOperationException(
                $"{select.Name} did not expose Arc option text.");
        return Enumerable.Range(0, count)
            .Select(index =>
                textAt.Invoke(entries, [index]) as string ??
                string.Empty)
            .ToArray();
    }

    private static string SettingsRowHeaderFor(Control control)
    {
        var row = control.GetVisualAncestors()
            .OfType<Arc.SettingsRow>()
            .FirstOrDefault() ??
            control.GetLogicalAncestors()
                .OfType<Arc.SettingsRow>()
                .FirstOrDefault();
        Assert.IsNotNull(row, $"No SettingsRow contains {control.Name}.");
        return row.Header as string ??
               row.Header?.ToString() ??
               string.Empty;
    }

    private static string SettingsRowDescriptionFor(Control control)
    {
        var row = control.GetVisualAncestors()
            .OfType<Arc.SettingsRow>()
            .FirstOrDefault() ??
            control.GetLogicalAncestors()
                .OfType<Arc.SettingsRow>()
                .FirstOrDefault();
        Assert.IsNotNull(row, $"No SettingsRow contains {control.Name}.");
        return row.Description as string ??
               row.Description?.ToString() ??
               string.Empty;
    }

    private static string FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(
                 AppContext.BaseDirectory);
             directory is not null;
             directory = directory.Parent)
        {
            if (File.Exists(
                    Path.Combine(
                        directory.FullName,
                        "NestDeck.slnx")))
            {
                return directory.FullName;
            }
        }

        throw new DirectoryNotFoundException(
            "Could not locate the repository root.");
    }

    private string AppearancePath =>
        Path.Combine(_testDirectory, "appearance.json");

    private sealed record DialogParts(
        Arc.Dialog Dialog,
        Arc.DialogSurface Surface,
        SettingsView Settings);

    private sealed record DialogGeometry(
        Arc.Input BaseAddress,
        Arc.PasswordField ApiKey,
        Arc.Select Protocol,
        Arc.Select Model,
        Arc.Button GetModels,
        ScrollViewer ScrollViewer);

    private sealed record CapturedRequest(
        Uri? Uri,
        AuthenticationHeaderValue? Authorization);

    private sealed class StubHttpMessageHandler :
        HttpMessageHandler,
        IDisposable
    {
        private readonly Func<
            HttpRequestMessage,
            CancellationToken,
            Task<HttpResponseMessage>> _handler;
        private readonly List<CapturedRequest> _requests = [];

        public StubHttpMessageHandler(
            Func<
                HttpRequestMessage,
                CancellationToken,
                Task<HttpResponseMessage>> handler)
        {
            _handler = handler;
        }

        public IReadOnlyList<CapturedRequest> Requests
        {
            get
            {
                lock (_requests)
                {
                    return _requests.ToArray();
                }
            }
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            lock (_requests)
            {
                _requests.Add(
                    new CapturedRequest(
                        request.RequestUri,
                        request.Headers.Authorization));
            }

            return _handler(request, cancellationToken);
        }
    }

    private sealed class SettingsDialogWorkspace :
        IAsyncDisposable
    {
        public SettingsDialogWorkspace(
            string directory,
            AppearanceSettingsViewModel appearance)
        {
            HostStore = new SqliteHostStore(
                Path.Combine(directory, "workspace.db"));
            Secrets = new UiMemorySecretStore();
            HostLibrary = new HostLibraryService(
                HostStore,
                Secrets);
            ViewModel = new WorkspaceViewModel(
                HostLibrary,
                new UiSshConnectionFactory(),
                appearanceSettings: appearance);
            Window = new WorkspaceWindow(ViewModel)
            {
                Width = 1440,
                Height = 900,
            };
        }

        public SqliteHostStore HostStore { get; }

        public UiMemorySecretStore Secrets { get; }

        public HostLibraryService HostLibrary { get; }

        public WorkspaceViewModel ViewModel { get; }

        public WorkspaceWindow Window { get; }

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
}
