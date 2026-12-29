using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.AI;
using NestDeck.Core.AI;
using NestDeck.Core.Connections;
using NestDeck.Core.Hosts;
using NestDeck.Core.Security;
using NestDeck.Data.Hosts;
using NestDeck.Security;
using NestDeck.Services.Hosts;
using NestDeck.Services.Ai;
using NestDeck.Platform;
using NestDeck.Resources;
using NestDeck.Styles;
using NestDeck.ViewModels.Settings;
using NestDeck.ViewModels.Workspace;
using NestDeck.Views.Ai;
using NestDeck.Views.Settings;
using NestDeck.Views.Workspace;
using TKCode.Arc;
using DesignTokens = TKCode.Arc.DesignTokens;

namespace NestDeck.UI.Tests;

[TestClass]
public sealed class AiSettingsUiTests
{
    private const string SavedBaseAddress =
        "https://api.example.test/v1";
    private const string SavedKey = "saved-test-key";
    private const string SavedModel = "saved-model";
    private const string ModelsJson =
        """
        {"data":[{"id":"model-a"},{"id":"model-b"}]}
        """;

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
    public Task AiTab_IsDisabledWithoutSettingsAndLoadsOnlyWhenSelected()
    {
        return UiTestRunner.RunAsync(async () =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("zh-Hans"));
            Palette.Apply(dark: false);

            var appearanceWithoutAi = new AppearanceSettingsViewModel(
                new AppearanceSettingsStore(AppearancePath));
            using var windowWithoutAi = ShowSettings(appearanceWithoutAi);
            var disabledPage = FindSettingsPage(windowWithoutAi);
            var disabledAi = FindSection(disabledPage, "ai");
            await WaitUntilAsync(
                () => disabledPage.GetVisualDescendants()
                    .OfType<SettingsPageNavItem>()
                    .Count() == 9,
                "The native settings navigation did not render.");
            var disabledNav = disabledPage.GetVisualDescendants()
                .OfType<SettingsPageNavItem>()
                .ElementAt(6);

            Assert.IsFalse(disabledAi.IsEnabled);
            Assert.IsNotNull(disabledNav);
            Assert.IsFalse(disabledNav.IsEnabled);
            windowWithoutAi.Close();
            Dispatcher.UIThread.RunJobs();

            using var secretStoreWithAi = new UiMemorySecretStore();
            using var handlerWithAi = new StubHttpMessageHandler(
                static (_, _) => Task.FromResult(JsonResponse(ModelsJson)));
            using var catalogWithAi = new AiModelCatalogClient(handlerWithAi);
            var serviceWithAi = CreateService(
                secretStoreWithAi,
                catalogWithAi);
            await SaveSettingsAsync(serviceWithAi);
            using var ai = new AiSettingsViewModel(serviceWithAi);
            var appearance = new AppearanceSettingsViewModel(
                new AppearanceSettingsStore(AppearancePath),
                ai);
            appearance.BeginEdit();
            using var window = ShowSettings(appearance);

            var page = FindSettingsPage(window);
            var aiSection = FindSection(page, "ai");
            await WaitUntilAsync(
                () => page.GetVisualDescendants()
                    .OfType<SettingsPageNavItem>()
                    .Count() == 9,
                "The native settings navigation did not render.");
            var aiNav = page.GetVisualDescendants()
                .OfType<SettingsPageNavItem>()
                .ElementAt(6);
            var themeChoices = FindNamed<RadioCards>(
                window,
                "ThemeChoices");
            var languageChoices = FindNamed<RadioCards>(
                window,
                "LanguageChoices");

            Assert.IsNotNull(aiNav);
            Assert.IsTrue(aiNav.IsEnabled);
            Assert.IsTrue(
                VerticalPosition(themeChoices, window) <
                VerticalPosition(languageChoices, window));
            Assert.AreEqual("appearance", page.SelectedValue);
            Assert.IsFalse(ai.IsLoaded);
            Assert.AreEqual(0, handlerWithAi.Requests.Count);

            SelectSection(page, "ai");
            await WaitUntilAsync(
                () => ai.IsLoaded,
                "The AI settings did not load.");

            Assert.IsTrue(ai.IsLoaded);
            Assert.AreEqual("ai", page.SelectedValue);
            Assert.AreSame(aiSection, page.SelectedSection);
            Assert.AreEqual(
                SavedBaseAddress,
                FindNamed<TKCode.Arc.Input>(
                    window,
                    "AiBaseAddressInput").Text);
            Assert.AreEqual(
                Strings.Get("SettingsAiBaseAddress"),
                SettingsRowHeaderFor(
                    FindNamed<TKCode.Arc.Input>(
                        window,
                        "AiBaseAddressInput")));
            Assert.AreEqual(
                Strings.Get("SettingsAiApiKey"),
                SettingsRowHeaderFor(
                    FindNamed<PasswordField>(
                        window,
                        "AiApiKeyField")));
            Assert.AreEqual(
                Strings.Get("SettingsAiProtocol"),
                SettingsRowHeaderFor(
                    FindNamed<Select>(
                        window,
                        "AiProtocolSelect")));
            Assert.AreEqual(
                Strings.Get("SettingsAiModel"),
                SettingsRowHeaderFor(
                    FindNamed<Select>(
                        window,
                        "AiModelSelect")));
            Assert.AreEqual(0, handlerWithAi.Requests.Count);
        });
    }

    [TestMethod]
    public Task AiTab_CancellingHttpWarningKeepsDraftAndSavedAddress()
    {
        return UiTestRunner.RunAsync(async () =>
        {
            Palette.Apply(dark: false);
            using var secretStore = new UiMemorySecretStore();
            using var handler = new StubHttpMessageHandler(
                static (_, _) => Task.FromResult(JsonResponse(ModelsJson)));
            using var catalog = new AiModelCatalogClient(handler);
            var service = CreateService(secretStore, catalog);
            await SaveSettingsAsync(service);
            using var ai = new AiSettingsViewModel(service);
            var appearance = new AppearanceSettingsViewModel(new AppearanceSettingsStore(AppearancePath), ai);
            appearance.BeginEdit();
            using var window = ShowSettings(appearance);
            SelectSection(FindSettingsPage(window), "ai");
            await WaitUntilAsync(() => ai.IsLoaded, "The AI settings did not load.");
            ai.BaseAddress = "http://gateway.test:3425/v1";
            ai.NewApiKey = "draft-test-key";
            await ai.GetModelsCommand.ExecuteAsync(null);
            ai.SelectedModel = "model-a";
            var saving = ai.SaveCommand.ExecuteAsync(null);
            await WaitUntilAsync(() => window.GetVisualDescendants().OfType<DialogSurface>()
                .Any(dialog => dialog.IsEffectivelyVisible && dialog.Title == Strings.Get("SettingsAiHttpTitle")),
                "The HTTP warning did not open.");
            window.KeyPress(Avalonia.Input.Key.Escape, Avalonia.Input.RawInputModifiers.None,
                Avalonia.Input.PhysicalKey.Escape, string.Empty);
            await saving.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.AreEqual(SavedBaseAddress, (await service.LoadAsync()).BaseAddress);
            Assert.AreEqual("http://gateway.test:3425/v1", ai.BaseAddress);
            Assert.IsTrue(ai.CanSave);
        });
    }

    [TestMethod]
    public Task AiTab_FetchesModelsFromCurrentEndpointAndKeepsSavedModelSeparate()
    {
        return UiTestRunner.RunAsync(async () =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("zh-Hans"));
            Palette.Apply(dark: false);
            using var secretStore = new UiMemorySecretStore();
            using var handler = new StubHttpMessageHandler(
                static (_, _) => Task.FromResult(JsonResponse(ModelsJson)));
            using var catalog = new AiModelCatalogClient(handler);
            var service = CreateService(secretStore, catalog);
            await SaveSettingsAsync(service);
            using var ai = new AiSettingsViewModel(service);
            var appearance = new AppearanceSettingsViewModel(
                new AppearanceSettingsStore(AppearancePath),
                ai);
            appearance.BeginEdit();
            using var window = ShowSettings(appearance);
            var page = FindSettingsPage(window);
            SelectSection(page, "ai");
            await WaitUntilAsync(
                () => ai.IsLoaded,
                "The AI settings did not load.");

            var password = FindNamed<PasswordField>(
                window,
                "AiApiKeyField");
            var modelSelect = FindNamed<Select>(
                window,
                "AiModelSelect");
            var getModelsButton = FindNamed<TKCode.Arc.Button>(
                window,
                "AiGetModelsButton");

            Assert.AreEqual(string.Empty, password.Text);
            Assert.AreEqual(string.Empty, ai.SelectedModel);
            Assert.AreEqual(SavedModel, ai.SavedModel);
            Assert.IsTrue(ai.ShowSavedModel);
            Assert.AreEqual(
                Strings.Get("SettingsAiKeySaved"),
                FindNamed<TextBlock>(window, "AiApiKeyStatus").Text);
            Assert.IsTrue(ai.CanSave);
            Assert.AreSame(ai.GetModelsCommand, getModelsButton.Command);
            Assert.AreEqual(0, modelSelect.ItemsSource!.Cast<string>().Count());

            await ai.GetModelsCommand.ExecuteAsync(null);

            Assert.AreEqual(1, handler.Requests.Count);
            var request = handler.Requests.Single();
            Assert.AreEqual(
                new Uri(SavedBaseAddress + "/models"),
                request.Uri);
            Assert.AreEqual(
                new AuthenticationHeaderValue(
                    "Bearer",
                    SavedKey),
                request.Authorization);
            CollectionAssert.AreEqual(
                new[] { "model-a", "model-b" },
                ai.AvailableModels.ToArray());
            CollectionAssert.AreEqual(
                new[] { "model-a", "model-b" },
                modelSelect.ItemsSource!.Cast<string>().ToArray());
            Assert.AreEqual(string.Empty, ai.SelectedModel);
            Assert.IsTrue(ai.ShowSavedModel);
            Assert.AreEqual(SavedModel, modelSelect.Placeholder);
            Assert.IsNull(modelSelect.SelectedItem);
            Assert.IsFalse(
                modelSelect.ItemsSource!
                    .Cast<string>()
                    .Contains(SavedModel));
            Assert.AreEqual(
                Strings.Format("SettingsAiModelsFetched", 2),
                FindNamed<TextBlock>(window, "AiModelStatus").Text);

            modelSelect.SelectedItem = "model-a";
            Dispatcher.UIThread.RunJobs();
            Assert.AreEqual("model-a", ai.SelectedModel);
            Assert.IsTrue(ai.ShowSavedModel);
            Assert.IsTrue(ai.CanSave);

            var protocol = FindNamed<Select>(
                window,
                "AiProtocolSelect");
            protocol.SelectedItem = ai.ProtocolOptions[1];
            Dispatcher.UIThread.RunJobs();
            Assert.AreEqual(
                AiProtocol.OpenAiResponses,
                ai.SelectedProtocol.Value);
            Assert.AreEqual("ai", page.SelectedValue);
            Assert.AreEqual(string.Empty, ai.SelectedModel);
            Assert.AreEqual(0, ai.AvailableModels.Count);
            protocol.SelectedItem = ai.ProtocolOptions[0];
            Dispatcher.UIThread.RunJobs();
            Assert.AreEqual("ai", page.SelectedValue);

            await ai.GetModelsCommand.ExecuteAsync(null);
            Assert.AreEqual(2, handler.Requests.Count);
            modelSelect.SelectedItem = "model-a";
            Dispatcher.UIThread.RunJobs();
            await ai.SaveCommand.ExecuteAsync(null);

            Assert.IsFalse(ai.IsStatusError);
            Assert.AreEqual(
                Strings.Get("SettingsAiSaved"),
                FindNamed<TextBlock>(window, "AiStatusText").Text);
            Assert.AreEqual(
                "model-a",
                (await service.LoadAsync()).Model);
            Assert.AreEqual(string.Empty, password.Text);
        });
    }

    [TestMethod]
    public Task AiTab_ChangingBaseAddressCancelsLateModelResult()
    {
        return UiTestRunner.RunAsync(async () =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("zh-Hans"));
            Palette.Apply(dark: false);
            var requestStarted = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseRequest = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            using var secretStore = new UiMemorySecretStore();
            using var handler = new StubHttpMessageHandler(
                async (_, cancellationToken) =>
                {
                    requestStarted.TrySetResult();
                    await releaseRequest.Task
                        .WaitAsync(cancellationToken)
                        .ConfigureAwait(false);
                    return JsonResponse(ModelsJson);
                });
            using var catalog = new AiModelCatalogClient(handler);
            var service = CreateService(secretStore, catalog);
            await SaveSettingsAsync(service);
            using var ai = new AiSettingsViewModel(service);
            var appearance = new AppearanceSettingsViewModel(
                new AppearanceSettingsStore(AppearancePath),
                ai);
            appearance.BeginEdit();
            using var window = ShowSettings(appearance);
            var page = FindSettingsPage(window);
            SelectSection(page, "ai");
            await WaitUntilAsync(
                () => ai.IsLoaded,
                "The AI settings did not load.");

            var command = ai.GetModelsCommand.ExecuteAsync(null);
            await requestStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.IsTrue(ai.IsGettingModels);
            Assert.IsTrue(ai.IsFormEnabled);
            Assert.AreEqual(
                ai.IsFormEnabled,
                FindNamed<TKCode.Arc.Input>(
                    window,
                    "AiBaseAddressInput").IsEffectivelyEnabled);
            Assert.IsTrue(ai.CanEditApiKey);
            Assert.AreEqual(
                ai.CanEditApiKey,
                FindNamed<PasswordField>(
                    window,
                    "AiApiKeyField").IsEffectivelyEnabled);

            ai.BaseAddress = SavedBaseAddress + "/v2";
            releaseRequest.TrySetResult();
            await command.WaitAsync(TimeSpan.FromSeconds(5));
            Dispatcher.UIThread.RunJobs();

            Assert.AreEqual(0, ai.AvailableModels.Count);
            Assert.AreEqual(string.Empty, ai.SelectedModel);
            Assert.IsFalse(ai.HasModelListStatus);
            Assert.AreEqual(SavedModel, ai.SavedModel);
            Assert.IsTrue(ai.ShowSavedModel);
            Assert.AreEqual("ai", page.SelectedValue);
        });
    }

    [TestMethod]
    public Task AiTab_UsesSemanticModelFailureWithoutEchoingProviderBody()
    {
        return UiTestRunner.RunAsync(async () =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("zh-Hans"));
            Palette.Apply(dark: false);
            const string providerBody =
                "provider diagnostic with a secret";
            using var secretStore = new UiMemorySecretStore();
            using var handler = new StubHttpMessageHandler(
                (_, _) => Task.FromResult(
                    new HttpResponseMessage(HttpStatusCode.Unauthorized)
                    {
                        Content = new StringContent(
                            providerBody,
                            Encoding.UTF8,
                            "application/json"),
                    }));
            using var catalog = new AiModelCatalogClient(handler);
            var service = CreateService(secretStore, catalog);
            await SaveSettingsAsync(service);
            using var ai = new AiSettingsViewModel(service);
            var appearance = new AppearanceSettingsViewModel(
                new AppearanceSettingsStore(AppearancePath),
                ai);
            appearance.BeginEdit();
            using var window = ShowSettings(appearance);
            var page = FindSettingsPage(window);
            SelectSection(page, "ai");
            await WaitUntilAsync(
                () => ai.IsLoaded,
                "The AI settings did not load.");

            await ai.GetModelsCommand.ExecuteAsync(null);

            Assert.IsTrue(ai.HasModelListStatus);
            Assert.IsTrue(ai.IsModelListError);
            Assert.AreEqual(
                Strings.Get(
                    "SettingsAiModelsAuthenticationFailed"),
                ai.ModelListStatus);
            Assert.IsFalse(
                ai.ModelListStatus.Contains(
                    providerBody,
                    StringComparison.Ordinal));
            Assert.IsFalse(
                FindNamed<TextBlock>(window, "AiModelStatus")
                    .Text!
                    .Contains(providerBody, StringComparison.Ordinal));
            Assert.IsTrue(
                FindNamed<TextBlock>(window, "AiModelStatus")
                    .Classes
                    .Contains("error"));
        });
    }

    [TestMethod]
    public Task AiTab_KeyDraftClearAndRevealStayBoundToSecurityState()
    {
        return UiTestRunner.RunAsync(async () =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("zh-Hans"));
            Palette.Apply(dark: false);
            using var secretStore = new UiMemorySecretStore();
            using var handler = new StubHttpMessageHandler(
                static (_, _) => Task.FromResult(JsonResponse(ModelsJson)));
            using var catalog = new AiModelCatalogClient(handler);
            var service = CreateService(secretStore, catalog);
            await SaveSettingsAsync(service);
            using var ai = new AiSettingsViewModel(service);
            var appearance = new AppearanceSettingsViewModel(
                new AppearanceSettingsStore(AppearancePath),
                ai);
            appearance.BeginEdit();
            using var window = ShowSettings(appearance);
            var page = FindSettingsPage(window);
            SelectSection(page, "ai");
            await WaitUntilAsync(
                () => ai.IsLoaded,
                "The AI settings did not load.");

            var password = FindNamed<PasswordField>(
                window,
                "AiApiKeyField");
            var clearButton = FindNamed<TKCode.Arc.Button>(
                window,
                "AiClearKeyButton");
            password.Text = "replacement-test-key";
            Dispatcher.UIThread.RunJobs();
            Assert.AreEqual("replacement-test-key", ai.NewApiKey);
            Assert.AreEqual(
                Strings.Get("SettingsAiKeyWillReplace"),
                FindNamed<TextBlock>(window, "AiApiKeyStatus").Text);

            password.IsRevealed = true;
            SelectSection(page, "appearance");
            Dispatcher.UIThread.RunJobs();
            Assert.IsFalse(password.IsRevealed);
            Assert.AreEqual(string.Empty, ai.NewApiKey);

            SelectSection(page, "ai");
            Dispatcher.UIThread.RunJobs();
            Assert.IsTrue(ai.IsLoaded);
            Assert.AreEqual(string.Empty, password.Text);
            Assert.IsTrue(clearButton.Command!.CanExecute(null));

            clearButton.Command.Execute(null);
            Dispatcher.UIThread.RunJobs();
            Assert.IsTrue(ai.IsClearKeyPending);
            Assert.AreEqual(
                Strings.Get("SettingsAiKeyWillClear"),
                FindNamed<TextBlock>(window, "AiApiKeyStatus").Text);
            Assert.IsTrue(ai.CanSave);
            Assert.IsFalse(ai.CanEditApiKey);
            Assert.IsFalse(ai.CanGetModels);
            Assert.IsFalse(
                FindNamed<PasswordField>(window, "AiApiKeyField")
                    .IsEffectivelyEnabled);

            await ai.SaveCommand.ExecuteAsync(null);

            Assert.IsFalse(ai.IsClearKeyPending);
            Assert.IsFalse(ai.HasSavedApiKey);
            Assert.IsFalse((await service.LoadAsync()).HasApiKey);
            Assert.IsTrue(ai.HasStatus);
            Assert.IsFalse(ai.IsStatusError);
        });
    }

    [TestMethod]
    public Task AiTab_AdvancedAccordionsRevealAndPersistExcludedHosts()
    {
        return UiTestRunner.RunAsync(async () =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("zh-Hans"));
            Palette.Apply(dark: false);
            using var secretStore = new UiMemorySecretStore();
            using var handler = new StubHttpMessageHandler(
                static (_, _) => Task.FromResult(JsonResponse(ModelsJson)));
            using var catalog = new AiModelCatalogClient(handler);
            var service = CreateService(secretStore, catalog);
            await SaveSettingsAsync(service);
            using var ai = new AiSettingsViewModel(service);
            var appearance = new AppearanceSettingsViewModel(
                new AppearanceSettingsStore(AppearancePath),
                ai);
            appearance.BeginEdit();
            using var window = ShowSettings(appearance);
            var page = FindSettingsPage(window);
            SelectSection(page, "ai");
            await WaitUntilAsync(
                () => ai.IsLoaded,
                "The AI settings did not load.");

            var inlineAccordion = FindNamed<Accordion>(
                window,
                "AiInlineTaskAdvancedAccordion");
            var completionAccordion = FindNamed<Accordion>(
                window,
                "AiCompletionAdvancedAccordion");
            Assert.IsTrue(inlineAccordion.IsEffectivelyVisible);
            Assert.IsTrue(completionAccordion.IsEffectivelyVisible);
            Assert.AreEqual(-1, inlineAccordion.ExpandedIndex);
            Assert.AreEqual(-1, completionAccordion.ExpandedIndex);

            inlineAccordion.Toggle(0);
            await WaitUntilAsync(
                () =>
                    FindOptionalNamed<Input>(
                        window,
                        "AiInlineExcludedHostsInput")
                    is { IsEffectivelyVisible: true },
                "The inline task advanced settings did not expand.");
            completionAccordion.Toggle(0);
            await WaitUntilAsync(
                () =>
                    FindOptionalNamed<Input>(
                        window,
                        "AiCompletionExcludedHostsInput")
                    is { IsEffectivelyVisible: true },
                "The completion advanced settings did not expand.");

            var inlineHost = Guid.NewGuid();
            var completionHost = Guid.NewGuid();
            var inlineInput = FindNamed<Input>(
                window,
                "AiInlineExcludedHostsInput");
            var completionInput = FindNamed<Input>(
                window,
                "AiCompletionExcludedHostsInput");
            inlineInput.Text = inlineHost.ToString();
            completionInput.Text = completionHost.ToString();
            Dispatcher.UIThread.RunJobs();

            Assert.AreEqual(
                inlineInput.Text,
                ai.InlineExcludedHostIds);
            Assert.AreEqual(
                completionInput.Text,
                ai.CompletionExcludedHostIds);
            Assert.IsTrue(ai.CanSave);

            await ai.SaveCommand.ExecuteAsync(null);

            var saved = await service.LoadAsync();
            CollectionAssert.AreEqual(
                new[] { inlineHost },
                saved.InlineExcludedHosts.ToArray());
            CollectionAssert.AreEqual(
                new[] { completionHost },
                saved.CompletionExcludedHosts.ToArray());
            Assert.IsFalse(ai.IsStatusError);
        });
    }

    [TestMethod]
    public Task SettingsView_PreservesSelectedTabAcrossVisibilityChanges()
    {
        return UiTestRunner.RunAsync(async () =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("zh-Hans"));
            Palette.Apply(dark: false);
            using var secretStore = new UiMemorySecretStore();
            using var handler = new StubHttpMessageHandler(
                static (_, _) => Task.FromResult(JsonResponse(ModelsJson)));
            using var catalog = new AiModelCatalogClient(handler);
            var service = CreateService(secretStore, catalog);
            await SaveSettingsAsync(service);
            using var ai = new AiSettingsViewModel(service);
            var appearance = new AppearanceSettingsViewModel(
                new AppearanceSettingsStore(AppearancePath),
                ai);
            appearance.BeginEdit();
            using var window = ShowSettings(appearance);
            var view = (SettingsView)window.Content!;
            var page = FindSettingsPage(window);
            SelectSection(page, "ai");
            await WaitUntilAsync(
                () => ai.IsLoaded,
                "The AI settings did not load.");
            var password = FindNamed<PasswordField>(
                window,
                "AiApiKeyField");
            password.IsRevealed = true;

            view.IsVisible = false;
            Dispatcher.UIThread.RunJobs();
            Assert.IsFalse(password.IsRevealed);

            view.IsVisible = true;
            Dispatcher.UIThread.RunJobs();
            Assert.AreEqual("ai", page.SelectedValue);
            Assert.IsFalse(password.IsRevealed);
            Assert.IsTrue(ai.IsLoaded);
        });
    }

    [TestMethod]
    public Task AiSettings_SharedViewModelSavesAndReloadsFromStore()
    {
        return UiTestRunner.RunAsync(async () =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("zh-Hans"));
            Palette.Apply(dark: false);
            using var secretStore = new UiMemorySecretStore();
            using var handler = new StubHttpMessageHandler(
                static (_, _) => Task.FromResult(JsonResponse(ModelsJson)));
            using var catalog = new AiModelCatalogClient(handler);
            var service = CreateService(secretStore, catalog);
            using var ai = new AiSettingsViewModel(service);
            var appearance = new AppearanceSettingsViewModel(
                new AppearanceSettingsStore(AppearancePath),
                ai);
            using var hostStore = new SqliteHostStore(
                Path.Combine(_testDirectory, "workspace.db"));
            using var workspaceSecretStore = new UiMemorySecretStore();
            using var hostLibrary = new HostLibraryService(
                hostStore,
                workspaceSecretStore);
            var workspace = new WorkspaceViewModel(
                hostLibrary,
                new UiSshConnectionFactory(),
                appearanceSettings: appearance);
            var window = new WorkspaceWindow(workspace)
            {
                Width = 1440,
                Height = 900
            };

            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                workspace.ShowSettingsCommand.Execute(null);
                await WaitUntilAsync(
                    () => workspace.IsSettingsVisible &&
                          window.GetVisualDescendants()
                              .OfType<SettingsView>()
                              .Any(view => view.IsEffectivelyVisible),
                    "The settings page did not render.");
                var page = FindSettingsPage(window);
                var settingsView = window.GetVisualDescendants()
                    .OfType<SettingsView>()
                    .Single(view => view.IsEffectivelyVisible);
                Assert.IsTrue(((Grid)settingsView.Content!).Background is Avalonia.Media.ISolidColorBrush { Color.A: 255 });
                SelectSection(page, "ai");
                await WaitUntilAsync(
                    () => ai.IsLoaded,
                    "The AI settings did not load.");

                ai.BaseAddress = SavedBaseAddress;
                ai.NewApiKey = SavedKey;
                await ai.GetModelsCommand.ExecuteAsync(null);
                ai.SelectedModel = "model-a";
                await ai.SaveCommand.ExecuteAsync(null);

                Assert.IsFalse(ai.IsDirty);
                Assert.IsTrue(ai.HasSavedApiKey);
                var persisted = await service.LoadAsync();
                Assert.AreEqual(SavedBaseAddress, persisted.BaseAddress);
                Assert.AreEqual("model-a", persisted.Model);
                Assert.IsTrue(persisted.HasApiKey);

                workspace.ShowHostsCommand.Execute(null);
                Dispatcher.UIThread.RunJobs();
                Assert.IsFalse(workspace.IsSettingsVisible);

                workspace.ShowSettingsCommand.Execute(null);
                Dispatcher.UIThread.RunJobs();
                page = FindSettingsPage(window);
                SelectSection(page, "appearance");
                SelectSection(page, "ai");
                await WaitUntilAsync(
                    () => workspace.IsSettingsVisible && ai.IsLoaded,
                    "The shared AI settings did not reload.");

                Assert.AreSame(appearance.Ai, ai);
                Assert.AreEqual(SavedBaseAddress, ai.BaseAddress);
                Assert.AreEqual("model-a", ai.SavedModel);
                Assert.IsTrue(ai.HasSavedApiKey);
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
        });
    }

    [TestMethod]
    public Task AiSettingsDialog_ClosesAfterSuccessfulSave()
    {
        return UiTestRunner.RunAsync(async () =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("zh-Hans"));
            Palette.Apply(dark: false);
            using var secretStore = new UiMemorySecretStore();
            using var handler = new StubHttpMessageHandler(
                static (_, _) => Task.FromResult(JsonResponse(ModelsJson)));
            using var catalog = new AiModelCatalogClient(handler);
            var service = CreateService(secretStore, catalog);
            await SaveSettingsAsync(service);
            using var ai = new AiSettingsViewModel(service);
            var appearance = new AppearanceSettingsViewModel(
                new AppearanceSettingsStore(AppearancePath),
                ai);
            using var hostStore = new SqliteHostStore(
                Path.Combine(_testDirectory, "workspace.db"));
            using var workspaceSecretStore = new UiMemorySecretStore();
            using var hostLibrary = new HostLibraryService(
                hostStore,
                workspaceSecretStore);
            var workspace = new WorkspaceViewModel(
                hostLibrary,
                new UiSshConnectionFactory(),
                appearanceSettings: appearance);
            var window = new WorkspaceWindow(workspace)
            {
                Width = 1440,
                Height = 900,
            };

            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                var dialog = await OpenAiSettingsDialogAsync(
                    workspace,
                    window,
                    ai);

                ai.AvailableModels = ["model-a"];
                ai.SelectedModel = "model-a";
                Assert.IsTrue(ai.CanSave);

                await ai.SaveCommand.ExecuteAsync(null);
                Dispatcher.UIThread.RunJobs();

                Assert.IsFalse(dialog.IsOpen);
                Assert.IsFalse(ai.IsDirty);
                Assert.IsFalse(ai.IsStatusError);
                Assert.AreEqual("model-a", (await service.LoadAsync()).Model);

                dialog = await OpenAiSettingsDialogAsync(
                    workspace,
                    window,
                    ai);
                ai.AvailableModels = ["model-b"];
                ai.SelectedModel = "model-b";

                await ai.SaveCommand.ExecuteAsync(null);
                Dispatcher.UIThread.RunJobs();

                Assert.IsFalse(dialog.IsOpen);
                Assert.AreEqual("model-b", (await service.LoadAsync()).Model);
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
        });
    }

    [TestMethod]
    public Task AiSettingsDialog_StaysOpenWhenKeyCleanupFails()
    {
        return UiTestRunner.RunAsync(async () =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("zh-Hans"));
            Palette.Apply(dark: false);
            using var secretStore = new UiMemorySecretStore();
            using var handler = new StubHttpMessageHandler(
                static (_, _) => Task.FromResult(JsonResponse(ModelsJson)));
            using var catalog = new AiModelCatalogClient(handler);
            var service = CreateService(secretStore, catalog);
            await SaveSettingsAsync(service);
            using var ai = new AiSettingsViewModel(service);
            var appearance = new AppearanceSettingsViewModel(
                new AppearanceSettingsStore(AppearancePath),
                ai);
            using var hostStore = new SqliteHostStore(
                Path.Combine(_testDirectory, "workspace.db"));
            using var workspaceSecretStore = new UiMemorySecretStore();
            using var hostLibrary = new HostLibraryService(
                hostStore,
                workspaceSecretStore);
            var workspace = new WorkspaceViewModel(
                hostLibrary,
                new UiSshConnectionFactory(),
                appearanceSettings: appearance);
            var window = new WorkspaceWindow(workspace)
            {
                Width = 1440,
                Height = 900,
            };

            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                var dialog = await OpenAiSettingsDialogAsync(
                    workspace,
                    window,
                    ai);
                secretStore.DeleteFailure = new SecretStoreException(
                    SecretStoreError.Delete,
                    "synthetic cleanup failure");

                ai.ClearApiKeyCommand.Execute(null);
                await ai.SaveCommand.ExecuteAsync(null);
                Dispatcher.UIThread.RunJobs();

                Assert.IsTrue(dialog.IsOpen);
                Assert.IsTrue(ai.IsStatusError);
                Assert.AreEqual(
                    Strings.Get("SettingsAiSavedKeyCleanupFailed"),
                    ai.StatusText);
                Assert.IsFalse(ai.HasSavedApiKey);
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
        });
    }

    [DataTestMethod]
    [DataRow(false, "light")]
    [DataRow(true, "dark")]
    public Task AiSettings_RendersAtPrototypeAndMinimumSizes(
        bool dark,
        string themeName)
    {
        var screenshotDirectory = Path.Combine(
            FindRepositoryRoot(),
            "artifacts",
            "verify",
            "r13-ai",
            "screenshots");
        Directory.CreateDirectory(screenshotDirectory);

        return UiTestRunner.RunAsync(async () =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("zh-Hans"));
            Palette.Apply(dark);
            using var secretStore = new UiMemorySecretStore();
            using var handler = new StubHttpMessageHandler(
                static (_, _) => Task.FromResult(JsonResponse(ModelsJson)));
            using var catalog = new AiModelCatalogClient(handler);
            var service = CreateService(secretStore, catalog);
            await SaveSettingsAsync(service);
            using var ai = new AiSettingsViewModel(service);
            var appearance = new AppearanceSettingsViewModel(
                new AppearanceSettingsStore(AppearancePath),
                ai);
            using var hostStore = new SqliteHostStore(
                Path.Combine(_testDirectory, "workspace.db"));
            using var workspaceSecretStore = new UiMemorySecretStore();
            using var hostLibrary = new HostLibraryService(
                hostStore,
                workspaceSecretStore);
            var workspace = new WorkspaceViewModel(
                hostLibrary,
                new UiSshConnectionFactory(),
                appearanceSettings: appearance);
            var window = new WorkspaceWindow(workspace)
            {
                Width = 1440,
                Height = 900
            };

            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                workspace.ShowSettingsCommand.Execute(null);
                await WaitUntilAsync(
                    () => workspace.IsSettingsVisible &&
                          window.GetVisualDescendants()
                              .OfType<SettingsView>()
                              .Any(view => view.IsEffectivelyVisible),
                    "The settings page did not render.");
                var page = FindSettingsPage(window);
                SelectSection(page, "ai");
                await WaitUntilAsync(
                    () => ai.IsLoaded,
                    "The AI settings did not load.");
                await ai.GetModelsCommand.ExecuteAsync(null);
                ai.SelectedModel = "model-a";
                Dispatcher.UIThread.RunJobs();

                Assert.AreEqual(
                    "设置",
                    FindSettingsPage(window).Title);
                Assert.IsTrue(
                    FindNamed<Select>(window, "AiModelSelect")
                        .IsEffectivelyVisible);
                var saveButton = FindNamed<TKCode.Arc.Button>(
                    window,
                    "PART_SaveButton");
                Assert.IsTrue(saveButton.IsEffectivelyVisible);
                Assert.IsTrue(
                    FindNamed<TextBlock>(window, "AiModelStatus")
                        .IsEffectivelyVisible);
                CaptureScreenshot(
                    window,
                    screenshotDirectory,
                    $"settings-ai-{themeName}.png",
                    1440,
                    900);

                window.Width = 900;
                window.Height = 600;
                await WaitUntilAsync(
                    () =>
                        Math.Abs(window.ClientSize.Width - 900) <= 0.5 &&
                        Math.Abs(window.ClientSize.Height - 600) <= 0.5,
                    "The AI settings page did not reach 900x600.");
                Dispatcher.UIThread.RunJobs();

                var settingsView = window.GetVisualDescendants()
                    .OfType<SettingsView>()
                    .Single(view => view.IsEffectivelyVisible);
                var aiPanel = FindNamed<StackPanel>(
                    window,
                    "AiSettingsPanel");
                var scrollViewer = aiPanel.GetVisualAncestors()
                    .OfType<ScrollViewer>()
                    .First();
                Assert.IsTrue(
                    scrollViewer.Extent.Width <=
                    scrollViewer.Viewport.Width + 0.5,
                    "The AI settings page overflows horizontally.");
                var saveBarBottom = saveButton.TranslatePoint(
                    new Point(0, saveButton.Bounds.Height),
                    settingsView)?.Y ?? double.MaxValue;
                CaptureScreenshot(
                    window,
                    screenshotDirectory,
                    $"settings-ai-minimum-{themeName}.png",
                    900,
                    600);
                Assert.IsTrue(
                    saveBarBottom <=
                    settingsView.Bounds.Height + 0.5,
                    $"The native save bar bottom is " +
                    $"{saveBarBottom:0.##} DIP.");
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
        });
    }

    private string AppearancePath =>
        Path.Combine(_testDirectory, "appearance.json");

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

    private static async Task SaveSettingsAsync(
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

    private static SettingsTestWindow ShowSettings(
        AppearanceSettingsViewModel appearance,
        double width = 900,
        double height = 600)
    {
        var window = new SettingsTestWindow(
            appearance,
            width,
            height);
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return window;
    }

    private static async Task<TKCode.Arc.Dialog> OpenAiSettingsDialogAsync(
        WorkspaceViewModel workspace,
        WorkspaceWindow window,
        AiSettingsViewModel ai)
    {
        if (!workspace.IsAssistantOpen)
        {
            workspace.ToggleAssistantCommand.Execute(null);
        }

        await WaitUntilAsync(
            () => workspace.IsAssistantOpen &&
                  window.GetVisualDescendants()
                      .OfType<AiAssistantView>()
                      .Any(view => view.Name == "AssistantPanel"),
            "The assistant dock did not open.");
        var assistant = FindNamed<AiAssistantView>(
            window,
            "AssistantPanel");
        await WaitUntilAsync(
            () => assistant.GetVisualDescendants()
                .OfType<TKCode.Arc.Button>()
                .Any(button => button.Name == "SettingsButton"),
            "The assistant settings button did not render.");
        var settingsButton = FindNamed<TKCode.Arc.Button>(
            assistant,
            "SettingsButton");
        var dialog = FindNamed<TKCode.Arc.Dialog>(
            window,
            "AiSettingsDialog");

        settingsButton.Command!.Execute(null);
        await WaitUntilAsync(
            () => dialog.IsOpen && ai.IsLoaded,
            "The AI settings dialog did not load.");
        return dialog;
    }

    private static double VerticalPosition(
        Visual control,
        Visual relativeTo)
    {
        return control.TranslatePoint(
            new Point(0, 0),
            relativeTo)?.Y ?? double.MaxValue;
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
        return root.GetVisualDescendants()
            .OfType<T>()
            .Single(control => control.Name == name);
    }

    private static T? FindOptionalNamed<T>(Visual root, string name)
        where T : Control
    {
        return root.GetVisualDescendants()
            .OfType<T>()
            .SingleOrDefault(control => control.Name == name);
    }

    private static SettingsPage FindSettingsPage(Visual root)
    {
        var view = root as SettingsView ??
            root.GetVisualDescendants()
                .OfType<SettingsView>()
                .Single(candidate => candidate.IsEffectivelyVisible);
        var page = view.FindControl<SettingsPage>("SettingsPageHost");
        Assert.IsNotNull(page, "The native settings page was not found.");
        return page;
    }

    private static SettingsSection FindSection(
        SettingsPage page,
        string value)
    {
        return page.Items
            .OfType<SettingsSection>()
            .Single(section =>
                string.Equals(
                    section.Value as string,
                    value,
                    StringComparison.Ordinal));
    }

    private static void SelectSection(SettingsPage page, string value)
    {
        var section = FindSection(page, value);
        Assert.IsTrue(
            page.Select(section),
            $"The {value} settings section could not be selected.");
        Dispatcher.UIThread.RunJobs();
    }

    private static string SettingsRowHeaderFor(Control control)
    {
        var row = control.GetVisualAncestors()
            .OfType<TKCode.Arc.SettingsRow>()
            .FirstOrDefault() ??
            control.GetLogicalAncestors()
                .OfType<TKCode.Arc.SettingsRow>()
                .FirstOrDefault();
        Assert.IsNotNull(row, $"No SettingsRow contains {control.Name}.");
        return row.Header as string ??
               row.Header?.ToString() ??
               string.Empty;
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

    private sealed record CapturedRequest(
        Uri? Uri,
        AuthenticationHeaderValue? Authorization);

    private sealed class SettingsTestWindow : Window, IDisposable
    {
        public SettingsTestWindow(
            AppearanceSettingsViewModel appearance,
            double width,
            double height)
        {
            Width = width;
            Height = height;
            Background = Application.Current?.Resources["Canvas"]
                as IBrush;
            Content = new SettingsView
            {
                DataContext = appearance,
            };
        }

        public void Dispose()
        {
            Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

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

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
        }
    }
}
