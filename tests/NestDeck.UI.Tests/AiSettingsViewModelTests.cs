using System.Net;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.AI;
using NestDeck.Core.AI;
using NestDeck.Core.Security;
using NestDeck.Security;
using NestDeck.Services.Ai;
using NestDeck.Resources;
using NestDeck.Styles;
using NestDeck.ViewModels.Settings;

namespace NestDeck.UI.Tests;

[TestClass]
public sealed class AiSettingsViewModelTests
{
    private const string BaseAddress = "https://api.example.test/v1";
    private const string SavedModel = "saved-model";
    private const string OtherBaseAddress = "https://other.example.test/v1";
    private const string SyntheticKey = "synthetic-test-key";

    private string _testDirectory = null!;
    private TestWorkspace? _workspace;

    [TestInitialize]
    public void Initialize()
    {
        _testDirectory = Path.Combine(
            Path.GetTempPath(),
            "NestDeck.UI.Tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_testDirectory);
    }

    [TestCleanup]
    public void Cleanup()
    {
        _workspace?.Dispose();
        if (Directory.Exists(_testDirectory))
        {
            Directory.Delete(_testDirectory, recursive: true);
        }
    }

    [TestMethod]
    public async Task ActivateAsync_LoadsOnlyAfterSettingsAreEntered()
    {
        var workspace = CreateWorkspace();
        using var viewModel = workspace.CreateViewModel();

        viewModel.BeginSettings();

        Assert.IsFalse(viewModel.IsLoaded);
        Assert.AreEqual(0, workspace.CatalogHandler.SendCount);

        await viewModel.ActivateAsync();

        Assert.IsTrue(viewModel.IsLoaded);
        Assert.AreEqual(string.Empty, viewModel.BaseAddress);
        Assert.AreEqual(string.Empty, viewModel.SavedModel);
        Assert.AreEqual(string.Empty, viewModel.SelectedModel);
        Assert.AreEqual(0, viewModel.AvailableModels.Count);
        Assert.AreEqual(3, viewModel.ProtocolOptions.Count);
        Assert.IsFalse(viewModel.HasSavedApiKey);
        Assert.IsFalse(viewModel.CanSave);
        Assert.AreEqual(0, workspace.CatalogHandler.SendCount);
    }

    [TestMethod]
    public async Task ActivateAsync_KeepsSavedModelSeparateFromCandidates()
    {
        var workspace = CreateWorkspace();
        using var viewModel = await CreateLoadedViewModelAsync(workspace);

        Assert.AreEqual(BaseAddress, viewModel.BaseAddress);
        Assert.AreEqual(SavedModel, viewModel.SavedModel);
        Assert.AreEqual(string.Empty, viewModel.SelectedModel);
        Assert.AreEqual(0, viewModel.AvailableModels.Count);
        Assert.IsTrue(viewModel.HasSavedModel);
        Assert.IsTrue(viewModel.ShowSavedModel);
        Assert.IsTrue(viewModel.HasSavedApiKey);
        Assert.IsTrue(viewModel.CanSave);
        Assert.IsFalse(viewModel.IsDirty);
        Assert.AreEqual(string.Empty, viewModel.NewApiKey);
        Assert.AreEqual(
            AiProtocol.OpenAiChatCompletions,
            viewModel.SelectedProtocol.Value);
        Assert.AreEqual(0, workspace.CatalogHandler.SendCount);
        Assert.AreEqual(SavedModel, viewModel.ModelPlaceholder);
    }

    [TestMethod]
    public async Task AuxiliarySettings_SaveAndReloadPreserveEveryProfileField()
    {
        var workspace = CreateWorkspace();
        await workspace.Service.SaveAsync(
            BaseAddress,
            SavedModel,
            AiProtocol.OpenAiChatCompletions,
            AiKeyChange.Keep,
            replacementKey: null);
        using var viewModel = workspace.CreateViewModel();
        viewModel.BeginSettings();
        await viewModel.ActivateAsync();

        var excludedHost = Guid.NewGuid();
        var includedHost = Guid.NewGuid();
        viewModel.ReviewModel = SavedModel;
        viewModel.InlineTaskModel = SavedModel;
        viewModel.CompletionModel = SavedModel;
        viewModel.SelectedReasoningEffort =
            viewModel.ReasoningEffortOptions.Single(
                static option => option.Value == AiReasoningEffort.High);
        viewModel.SelectedContextWindow =
            viewModel.ContextWindowOptions.Single(
                static option => option.Value == 0);
        viewModel.CustomContextWindow = "64000";
        viewModel.MaxOutputTokens = "8192";
        viewModel.EnableInlineTask = true;
        viewModel.EnableSshInlineCompletion = true;
        viewModel.EnablePredictNext = true;
        viewModel.Rules = "Use podman instead of docker\r\nKeep answers brief";
        viewModel.PauseEverySteps = 50;
        viewModel.MaxToolsPerReply = 16;
        viewModel.InlineExcludedHostIds = excludedHost.ToString("D");
        viewModel.CompletionExcludedHostIds = excludedHost.ToString("D");

        Assert.IsTrue(viewModel.PauseStepChoices.Contains(50));
        Assert.IsTrue(viewModel.MaxToolChoices.Contains(16));
        Assert.IsTrue(viewModel.IsDirty);
        Assert.IsTrue(viewModel.CanSave);

        await viewModel.SaveCommand.ExecuteAsync(null);

        Assert.IsFalse(viewModel.IsStatusError);
        Assert.IsFalse(viewModel.IsDirty);
        Assert.AreEqual(50, viewModel.InlineTaskPauseEverySteps);
        Assert.AreEqual(16, viewModel.InlineTaskMaxTools);
        Assert.IsTrue(viewModel.IsInlineTaskAvailableFor(includedHost));
        Assert.IsFalse(viewModel.IsInlineTaskAvailableFor(excludedHost));

        var persisted = await workspace.Service.LoadAsync();
        Assert.AreEqual(SavedModel, persisted.ReviewModel);
        Assert.AreEqual(SavedModel, persisted.InlineTaskModel);
        Assert.AreEqual(SavedModel, persisted.CompletionModel);
        Assert.AreEqual(AiReasoningEffort.High, persisted.ReasoningEffort);
        Assert.AreEqual(64000, persisted.ContextWindow);
        Assert.AreEqual(8192, persisted.MaxOutputTokens);
        Assert.IsTrue(persisted.EnableInlineTask);
        Assert.IsTrue(persisted.EnableSshInlineCompletion);
        Assert.IsTrue(persisted.EnablePredictNext);
        Assert.AreEqual(
            "Use podman instead of docker\r\nKeep answers brief",
            persisted.Rules);
        Assert.AreEqual(50, persisted.PauseEverySteps);
        Assert.AreEqual(16, persisted.MaxToolsPerReply);
        CollectionAssert.AreEqual(
            new[] { excludedHost },
            persisted.InlineExcludedHosts.ToArray());
        CollectionAssert.AreEqual(
            new[] { excludedHost },
            persisted.CompletionExcludedHosts.ToArray());
    }

    [TestMethod]
    public async Task ChangedDestination_StopsShowingSavedModelAsPlaceholder()
    {
        var workspace = CreateWorkspace();
        using var viewModel = await CreateLoadedViewModelAsync(workspace);

        Assert.AreEqual(SavedModel, viewModel.ModelPlaceholder);

        viewModel.BaseAddress = OtherBaseAddress;

        Assert.AreEqual(
            Strings.Get("SettingsAiSelectModel"),
            viewModel.ModelPlaceholder);
        Assert.IsFalse(viewModel.CanSave);
    }

    [TestMethod]
    public async Task Save_ConfirmsChangedRemoteHttpAddressOnlyUntilSaved()
    {
        var workspace = CreateWorkspace();
        using var viewModel = workspace.CreateViewModel();
        viewModel.BeginSettings();
        await viewModel.ActivateAsync();
        var prompts = 0;
        viewModel.ConfirmHttpSaveAsync = () => Task.FromResult(++prompts == 2);
        viewModel.BaseAddress = "http://gateway.example.test:3425";
        await viewModel.GetModelsCommand.ExecuteAsync(null);
        viewModel.SelectedModel = "model-one";
        Assert.AreEqual(0, prompts);

        await viewModel.SaveCommand.ExecuteAsync(null);
        Assert.AreEqual(1, prompts);
        Assert.AreEqual(string.Empty, (await workspace.Service.LoadAsync()).BaseAddress);

        await viewModel.SaveCommand.ExecuteAsync(null);
        Assert.AreEqual("http://gateway.example.test:3425/v1", (await workspace.Service.LoadAsync()).BaseAddress);
        viewModel.NewApiKey = SyntheticKey;
        await viewModel.GetModelsCommand.ExecuteAsync(null);
        viewModel.SelectedModel = "model-one";
        await viewModel.SaveCommand.ExecuteAsync(null);
        Assert.IsTrue(viewModel.HasSavedApiKey);
        Assert.AreEqual(2, prompts);
    }

    [TestMethod]
    public async Task GetModels_UsesDraftKeyAndChangedDestinationRequiresSelection()
    {
        var workspace = CreateWorkspace();
        using var viewModel = workspace.CreateViewModel();
        viewModel.BeginSettings();
        await viewModel.ActivateAsync();
        viewModel.BaseAddress = BaseAddress;
        viewModel.NewApiKey = SyntheticKey;
        workspace.CatalogHandler.Responder =
            static (_, _, _) => Task.FromResult(
                JsonResponse("""
                    {"data":[{"id":"model-one"},{"id":"model-two"}]}
                    """));

        await viewModel.GetModelsCommand.ExecuteAsync(null);

        Assert.AreEqual(1, workspace.CatalogHandler.SendCount);
        Assert.AreEqual(
            SyntheticKey,
            workspace.CatalogHandler.Requests[0].AuthorizationParameter);
        CollectionAssert.AreEqual(
            new[] { "model-one", "model-two" },
            viewModel.AvailableModels.ToArray());
        Assert.AreEqual(string.Empty, viewModel.SelectedModel);
        Assert.AreEqual(
            Strings.Format("SettingsAiModelsFetched", 2),
            viewModel.ModelListStatus);
        Assert.IsFalse(viewModel.IsModelListError);
        Assert.IsFalse(viewModel.CanSave);

        viewModel.SelectedModel = "model-one";

        Assert.IsTrue(viewModel.CanSave);
        Assert.IsTrue(viewModel.IsDirty);

        await viewModel.SaveCommand.ExecuteAsync(null);

        Assert.IsFalse(viewModel.IsStatusError);
        Assert.IsFalse(viewModel.IsDirty);
        Assert.AreEqual(string.Empty, viewModel.NewApiKey);
        Assert.IsTrue(viewModel.HasSavedApiKey);
        Assert.AreEqual("model-one", viewModel.SavedModel);
        Assert.IsFalse(viewModel.ShowSavedModel);
        Assert.AreEqual(
            AiProtocol.OpenAiChatCompletions,
            (await workspace.Service.LoadAsync()).Protocol);
    }

    [TestMethod]
    public async Task GetModels_UsesSavedKeyWithoutInjectingSavedModel()
    {
        var workspace = CreateWorkspace();
        using var viewModel = await CreateLoadedViewModelAsync(workspace);
        workspace.CatalogHandler.Responder =
            static (_, _, _) => Task.FromResult(
                JsonResponse("""{"data":[{"id":"model-one"}]}"""));

        await viewModel.GetModelsCommand.ExecuteAsync(null);

        Assert.AreEqual(1, workspace.CatalogHandler.SendCount);
        Assert.AreEqual(
            SyntheticKey,
            workspace.CatalogHandler.Requests[0].AuthorizationParameter);
        CollectionAssert.AreEqual(
            new[] { "model-one" },
            viewModel.AvailableModels.ToArray());
        Assert.AreEqual(SavedModel, viewModel.SavedModel);
        Assert.IsFalse(
            viewModel.AvailableModels.Contains(
                SavedModel,
                StringComparer.Ordinal));
        Assert.AreEqual(string.Empty, viewModel.SelectedModel);
        Assert.IsTrue(viewModel.ShowSavedModel);
        Assert.IsTrue(viewModel.CanSave);
    }

    [TestMethod]
    public async Task GetModels_RefreshClearsOldCandidatesBeforeFailure()
    {
        var workspace = CreateWorkspace();
        using var viewModel = await CreateLoadedViewModelAsync(workspace);
        workspace.CatalogHandler.Responder =
            static (_, _, _) => Task.FromResult(
                JsonResponse("""{"data":[{"id":"model-one"}]}"""));
        await viewModel.GetModelsCommand.ExecuteAsync(null);
        viewModel.SelectedModel = "model-one";

        var release = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        workspace.CatalogHandler.Responder = async (_, _, cancellationToken) =>
        {
            await release.Task.WaitAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.Unauthorized);
        };
        workspace.CatalogHandler.ResetStarted();

        var refresh = viewModel.GetModelsCommand.ExecuteAsync(null);
        await workspace.CatalogHandler.Started.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.IsTrue(viewModel.IsGettingModels);
        Assert.AreEqual(0, viewModel.AvailableModels.Count);
        Assert.AreEqual(string.Empty, viewModel.SelectedModel);
        Assert.AreEqual(SavedModel, viewModel.SavedModel);
        Assert.IsTrue(viewModel.ShowSavedModel);

        release.SetResult();
        await refresh.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.IsTrue(viewModel.IsModelListError);
        Assert.AreEqual(
            Strings.Get("SettingsAiModelsAuthenticationFailed"),
            viewModel.ModelListStatus);
        Assert.AreEqual(0, viewModel.AvailableModels.Count);
        Assert.AreEqual(string.Empty, viewModel.SelectedModel);
        Assert.AreEqual(SavedModel, viewModel.SavedModel);
        Assert.IsTrue(viewModel.CanSave);
        Assert.IsFalse(viewModel.IsGettingModels);
    }

    [TestMethod]
    public async Task ChangingDestination_CancelsDiscoveryAndIgnoresLateException()
    {
        var workspace = CreateWorkspace();
        using var viewModel = await CreateLoadedViewModelAsync(workspace);
        workspace.CatalogHandler.Responder = static async (_, _, cancellationToken) =>
        {
            try
            {
                await Task.Delay(
                    Timeout.InfiniteTimeSpan,
                    cancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw new AiServiceException(
                    AiErrorCategory.Network,
                    "late request failure");
            }

            return JsonResponse("""{"data":[{"id":"late-model"}]}""");
        };
        workspace.CatalogHandler.ResetStarted();

        var discovery = viewModel.GetModelsCommand.ExecuteAsync(null);
        await workspace.CatalogHandler.Started.WaitAsync(TimeSpan.FromSeconds(5));
        viewModel.BaseAddress = OtherBaseAddress;

        await discovery.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.AreEqual(0, viewModel.AvailableModels.Count);
        Assert.AreEqual(string.Empty, viewModel.SelectedModel);
        Assert.IsFalse(viewModel.IsGettingModels);
        Assert.IsFalse(viewModel.HasModelListStatus);
        Assert.IsFalse(viewModel.HasStatus);
        Assert.AreEqual(OtherBaseAddress, viewModel.BaseAddress);
    }

    [TestMethod]
    public async Task GetModels_InvalidAddressShowsConfigurationError()
    {
        var workspace = CreateWorkspace();
        using var viewModel = workspace.CreateViewModel();
        viewModel.BeginSettings();
        await viewModel.ActivateAsync();
        viewModel.BaseAddress = "relative-address";

        await viewModel.GetModelsCommand.ExecuteAsync(null);

        Assert.AreEqual(0, workspace.CatalogHandler.SendCount);
        Assert.IsTrue(viewModel.IsModelListError);
        Assert.AreEqual(
            Strings.Get("SettingsAiInvalidConfiguration"),
            viewModel.ModelListStatus);
        Assert.AreEqual(0, viewModel.AvailableModels.Count);
        Assert.IsFalse(viewModel.IsGettingModels);
    }

    [TestMethod]
    public async Task ClearApiKey_KeepsSavedModelAndSavesWithoutDiscovery()
    {
        var workspace = CreateWorkspace();
        using var viewModel = await CreateLoadedViewModelAsync(workspace);

        viewModel.ClearApiKeyCommand.Execute(null);

        Assert.IsTrue(viewModel.IsClearKeyPending);
        Assert.IsTrue(viewModel.HasSavedApiKey);
        Assert.AreEqual(SavedModel, viewModel.SavedModel);
        Assert.IsFalse(viewModel.CanGetModels);
        Assert.IsFalse(viewModel.CanEditApiKey);
        Assert.IsFalse(viewModel.CanClearApiKey);
        Assert.IsTrue(viewModel.CanSave);

        await viewModel.GetModelsCommand.ExecuteAsync(null);

        Assert.AreEqual(0, workspace.CatalogHandler.SendCount);
        Assert.IsTrue(viewModel.IsClearKeyPending);

        await viewModel.SaveCommand.ExecuteAsync(null);

        Assert.IsFalse(viewModel.IsStatusError);
        Assert.IsFalse(viewModel.IsClearKeyPending);
        Assert.IsFalse(viewModel.HasSavedApiKey);
        Assert.AreEqual(SavedModel, viewModel.SavedModel);
        Assert.AreEqual(string.Empty, viewModel.SelectedModel);
        Assert.IsFalse(viewModel.IsDirty);
        Assert.AreEqual(
            Strings.Get("SettingsAiKeyNotSaved"),
            viewModel.ApiKeyStatus);
        Assert.AreEqual(0, workspace.CatalogHandler.SendCount);

        var saved = await workspace.Service.LoadAsync();
        Assert.IsFalse(saved.HasApiKey);
        Assert.AreEqual(SavedModel, saved.Model);
        Assert.AreEqual(BaseAddress, saved.BaseAddress);
    }

    [TestMethod]
    public async Task SettingsSavedAndSaveSucceeded_FireOnceAfterCommittedClear()
    {
        var workspace = CreateWorkspace();
        using var viewModel = await CreateLoadedViewModelAsync(workspace);
        var savedEvents = 0;
        var succeededEvents = 0;
        viewModel.SettingsSaved += (_, _) => savedEvents++;
        viewModel.SaveSucceeded += (_, _) => succeededEvents++;

        viewModel.ClearApiKeyCommand.Execute(null);
        await viewModel.SaveCommand.ExecuteAsync(null);

        Assert.AreEqual(1, savedEvents);
        Assert.AreEqual(1, succeededEvents);
        Assert.IsFalse(viewModel.HasSavedApiKey);
        Assert.IsFalse(viewModel.IsStatusError);

        await viewModel.CancelCommand.ExecuteAsync(null);

        Assert.AreEqual(1, savedEvents);
        Assert.AreEqual(1, succeededEvents);
    }

    [TestMethod]
    public async Task SettingsSaved_DoesNotFireWhenStorageRejectsSave()
    {
        var workspace = CreateWorkspace();
        using var key = SecretMaterial.FromString(SyntheticKey);
        await workspace.Service.SaveAsync(
            BaseAddress,
            SavedModel,
            AiProtocol.OpenAiChatCompletions,
            AiKeyChange.Replace,
            key);
        var failingService = new AiSettingsService(
            Path.Combine(_testDirectory, "remote.db"),
            workspace.Secrets,
            workspace.ModelCatalog,
            new SensitiveTextRedactor(),
            (_, _, _) => throw new IOException("test write failure"));
        using var viewModel = new AiSettingsViewModel(failingService);
        viewModel.BeginSettings();
        await viewModel.ActivateAsync();
        var savedEvents = 0;
        var succeededEvents = 0;
        viewModel.SettingsSaved += (_, _) => savedEvents++;
        viewModel.SaveSucceeded += (_, _) => succeededEvents++;

        viewModel.ClearApiKeyCommand.Execute(null);
        await viewModel.SaveCommand.ExecuteAsync(null);

        Assert.AreEqual(0, savedEvents);
        Assert.AreEqual(0, succeededEvents);
        Assert.IsTrue(viewModel.IsStatusError);
        Assert.IsTrue((await failingService.LoadAsync()).HasApiKey);
    }

    [TestMethod]
    public async Task SaveSucceeded_DoesNotFireWhenKeyCleanupFails()
    {
        var workspace = CreateWorkspace();
        using var viewModel = await CreateLoadedViewModelAsync(workspace);
        var savedEvents = 0;
        var succeededEvents = 0;
        viewModel.SettingsSaved += (_, _) => savedEvents++;
        viewModel.SaveSucceeded += (_, _) => succeededEvents++;
        workspace.Secrets.DeleteFailure = new SecretStoreException(
            SecretStoreError.Delete,
            "synthetic cleanup failure");

        viewModel.ClearApiKeyCommand.Execute(null);
        await viewModel.SaveCommand.ExecuteAsync(null);

        Assert.AreEqual(1, savedEvents);
        Assert.AreEqual(0, succeededEvents);
        Assert.IsTrue(viewModel.IsStatusError);
        Assert.IsFalse(viewModel.HasSavedApiKey);
    }

    [TestMethod]
    public async Task SettingsSaved_FiresAndReloadsWhenDialogClosesAfterCommit()
    {
        var workspace = CreateWorkspace();
        await workspace.Service.SaveAsync(
            BaseAddress,
            SavedModel,
            AiProtocol.OpenAiChatCompletions,
            AiKeyChange.Keep,
            replacementKey: null);
        var metadataWritten = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseWriter = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new AiSettingsService(
            Path.Combine(_testDirectory, "remote.db"),
            workspace.Secrets,
            workspace.ModelCatalog,
            new SensitiveTextRedactor(),
            async (path, contents, _) =>
            {
                await File.WriteAllTextAsync(
                    path,
                    contents,
                    CancellationToken.None);
                metadataWritten.TrySetResult();
                await releaseWriter.Task;
            });
        using var viewModel = new AiSettingsViewModel(service);
        viewModel.BeginSettings();
        await viewModel.ActivateAsync();
        viewModel.AvailableModels = ["committed-model"];
        viewModel.SelectedModel = "committed-model";
        Assert.IsTrue(viewModel.CanSave);
        var savedEvents = 0;
        viewModel.SettingsSaved += (_, _) => savedEvents++;

        var save = viewModel.SaveCommand.ExecuteAsync(null);
        await metadataWritten.Task.WaitAsync(TimeSpan.FromSeconds(5));
        viewModel.EndSettings();
        releaseWriter.TrySetResult();
        await save.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.AreEqual(1, savedEvents);
        Assert.IsFalse(viewModel.IsLoaded);
        Assert.IsFalse(viewModel.HasStatus);
        Assert.AreEqual(string.Empty, viewModel.BaseAddress);
        var reloaded = await workspace.Service.LoadAsync();
        Assert.AreEqual(BaseAddress, reloaded.BaseAddress);
        Assert.AreEqual("committed-model", reloaded.Model);
    }

    [TestMethod]
    public async Task KeylessSavedConfiguration_RemainsSaveableAndDiscoversModelsUnauthenticated()
    {
        var workspace = CreateWorkspace();
        await workspace.Service.SaveAsync(
            BaseAddress,
            SavedModel,
            AiProtocol.OpenAiChatCompletions,
            AiKeyChange.Keep,
            replacementKey: null);
        using var viewModel = workspace.CreateViewModel();
        viewModel.BeginSettings();
        await viewModel.ActivateAsync();

        Assert.IsFalse(viewModel.HasSavedApiKey);
        Assert.AreEqual(SavedModel, viewModel.SavedModel);
        Assert.IsTrue(viewModel.CanSave);

        await viewModel.GetModelsCommand.ExecuteAsync(null);

        Assert.AreEqual(1, workspace.CatalogHandler.SendCount);
        Assert.IsNull(workspace.CatalogHandler.Requests[0].AuthorizationParameter);
        CollectionAssert.AreEqual(
            new[] { "model-one" },
            viewModel.AvailableModels.ToArray());
        Assert.AreEqual(
            Strings.Format("SettingsAiModelsFetched", 1),
            viewModel.ModelListStatus);
        Assert.IsFalse(viewModel.IsModelListError);
        Assert.AreEqual(SavedModel, viewModel.SavedModel);
        Assert.IsTrue(viewModel.CanSave);
    }

    [TestMethod]
    public async Task SavedConfigurationRevision_IsIgnoredAsCancelledDiscovery()
    {
        var workspace = CreateWorkspace();
        using var viewModel = await CreateLoadedViewModelAsync(workspace);
        workspace.CatalogHandler.Responder = static async (_, _, cancellationToken) =>
        {
            await Task.Delay(
                Timeout.InfiniteTimeSpan,
                cancellationToken);
            return JsonResponse("""{"data":[{"id":"late-model"}]}""");
        };
        workspace.CatalogHandler.ResetStarted();

        var discovery = viewModel.GetModelsCommand.ExecuteAsync(null);
        await workspace.CatalogHandler.Started.WaitAsync(TimeSpan.FromSeconds(5));
        await workspace.Service.SaveAsync(
            BaseAddress,
            "external-model",
            AiProtocol.OpenAiChatCompletions,
            AiKeyChange.Keep,
            replacementKey: null);

        await discovery.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.AreEqual(0, viewModel.AvailableModels.Count);
        Assert.IsFalse(viewModel.IsGettingModels);
        Assert.IsFalse(viewModel.HasModelListStatus);
        Assert.IsFalse(viewModel.HasStatus);
    }

    [TestMethod]
    public async Task ChangingProtocol_InvalidatesFetchedCandidates()
    {
        var workspace = CreateWorkspace();
        using var viewModel = await CreateLoadedViewModelAsync(workspace);
        workspace.CatalogHandler.Responder =
            static (_, _, _) => Task.FromResult(
                JsonResponse("""{"data":[{"id":"model-one"}]}"""));
        await viewModel.GetModelsCommand.ExecuteAsync(null);
        viewModel.SelectedModel = "model-one";

        viewModel.SelectedProtocol = viewModel.ProtocolOptions.Single(
            static option =>
                option.Value == AiProtocol.OpenAiResponses);

        Assert.AreEqual(0, viewModel.AvailableModels.Count);
        Assert.AreEqual(string.Empty, viewModel.SelectedModel);
        Assert.AreEqual(SavedModel, viewModel.SavedModel);
        Assert.IsTrue(viewModel.ShowSavedModel);
        Assert.IsTrue(viewModel.IsDirty);
        Assert.IsFalse(viewModel.CanSave);
        Assert.IsTrue(viewModel.CanGetModels);
    }

    [TestMethod]
    public Task AppearanceLifecycle_EndsAiEditingAndForgetsLoadedPage()
    {
        return UiTestRunner.RunAsync(async () =>
        {
            Palette.Apply(dark: false);
            var workspace = CreateWorkspace();
            using var viewModel = workspace.CreateViewModel();
            var appearance = new AppearanceSettingsViewModel(
                new NestDeck.Platform.AppearanceSettingsStore(
                    Path.Combine(_testDirectory, "appearance.json")),
                viewModel);

            appearance.BeginEdit();
            Assert.IsTrue(viewModel.IsSettingsActive);
            await viewModel.ActivateAsync();
            viewModel.NewApiKey = "synthetic-draft-key";

            appearance.LeavePreview();

            Assert.IsFalse(viewModel.IsSettingsActive);
            Assert.IsFalse(viewModel.IsLoaded);
            Assert.AreEqual(string.Empty, viewModel.NewApiKey);
        });
    }

    private TestWorkspace CreateWorkspace()
    {
        _workspace = new TestWorkspace(_testDirectory);
        return _workspace;
    }

    private static async Task<AiSettingsViewModel> CreateLoadedViewModelAsync(
        TestWorkspace workspace)
    {
        using var key = SecretMaterial.FromString(SyntheticKey);
        await workspace.Service.SaveAsync(
            BaseAddress,
            SavedModel,
            AiProtocol.OpenAiChatCompletions,
            AiKeyChange.Replace,
            key);
        var viewModel = workspace.CreateViewModel();
        viewModel.BeginSettings();
        await viewModel.ActivateAsync();
        return viewModel;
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

    private sealed class TestWorkspace : IDisposable
    {
        public TestWorkspace(string directory)
        {
            Directory.CreateDirectory(directory);
            ModelCatalog = new AiModelCatalogClient(CatalogHandler);
            Service = new AiSettingsService(
                Path.Combine(directory, "remote.db"),
                Secrets,
                ModelCatalog,
                new SensitiveTextRedactor());
        }

        public UiMemorySecretStore Secrets { get; } = new();

        public RecordingCatalogHandler CatalogHandler { get; } = new();

        public AiModelCatalogClient ModelCatalog { get; }

        public AiSettingsService Service { get; }

        public AiSettingsViewModel CreateViewModel()
        {
            return new AiSettingsViewModel(Service);
        }

        public void Dispose()
        {
            ModelCatalog.Dispose();
            Secrets.Dispose();
        }
    }

    private sealed class RecordingCatalogHandler : HttpMessageHandler
    {
        private readonly object _gate = new();
        private readonly List<CapturedRequest> _requests = [];
        private TaskCompletionSource _started = CreateSignal();

        public Func<
            HttpRequestMessage,
            int,
            CancellationToken,
            Task<HttpResponseMessage>>? Responder { get; set; }

        public Task Started
        {
            get
            {
                lock (_gate)
                {
                    return _started.Task;
                }
            }
        }

        public int SendCount
        {
            get
            {
                lock (_gate)
                {
                    return _requests.Count;
                }
            }
        }

        public IReadOnlyList<CapturedRequest> Requests
        {
            get
            {
                lock (_gate)
                {
                    return _requests.ToArray();
                }
            }
        }

        public void ResetStarted()
        {
            lock (_gate)
            {
                _started = CreateSignal();
            }
        }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            int requestNumber;
            TaskCompletionSource started;
            lock (_gate)
            {
                requestNumber = _requests.Count + 1;
                _requests.Add(
                    new CapturedRequest(
                        request.RequestUri?.AbsoluteUri ?? string.Empty,
                        request.Headers.Authorization?.Parameter));
                started = _started;
            }

            started.TrySetResult();
            return Responder is null
                ? JsonResponse("""{"data":[{"id":"model-one"}]}""")
                : await Responder(
                        request,
                        requestNumber,
                        cancellationToken)
                    .ConfigureAwait(false);
        }

        private static TaskCompletionSource CreateSignal()
        {
            return new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    private sealed record CapturedRequest(
        string RequestUri,
        string? AuthorizationParameter);
}
