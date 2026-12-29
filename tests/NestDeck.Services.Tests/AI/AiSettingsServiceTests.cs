using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.AI;
using NestDeck.Core.AI;
using NestDeck.Core.Security;
using NestDeck.Security;
using NestDeck.Services.Ai;

namespace NestDeck.Services.Tests.AI;

[TestClass]
public sealed class AiSettingsServiceTests
{
    private const string BaseAddress = "https://ai.example.test/custom/v1";
    private const string FullEndpoint = "https://ai.example.test/custom/v1/chat/completions";
    private const string Model = "model-one";
    private static readonly string SyntheticKey =
        string.Concat("test", "-only-", "catalog-", "key-123");
    private static readonly string SyntheticDraftKey =
        string.Concat("test", "-only-", "draft-", "key-456");

    [TestMethod]
    public async Task LoadAsync_MissingMetadata_ReturnsEmptyDefaultsWithoutNetwork()
    {
        using var workspace = new TestWorkspace();
        var service = workspace.CreateService();

        var snapshot = await service.LoadAsync();

        Assert.AreEqual(AiSettingsSnapshot.Empty, snapshot);
        Assert.IsFalse(snapshot.HasApiKey);
        Assert.IsFalse(File.Exists(workspace.MetadataPath));
        Assert.AreEqual(0, workspace.CatalogHandler.SendCount);
    }

    [TestMethod]
    [DataRow(AiProtocol.OpenAiChatCompletions)]
    [DataRow(AiProtocol.OpenAiResponses)]
    [DataRow(AiProtocol.AnthropicMessages)]
    public async Task LoopbackWithoutKey_BindsEveryProtocolAndDiscoversModelsUnauthenticated(
        AiProtocol protocol)
    {
        const string loopbackAddress = "http://127.0.0.1:11434/v1";
        using var workspace = new TestWorkspace();
        var service = workspace.CreateService();

        await service.SaveAsync(
            loopbackAddress,
            Model,
            protocol,
            AiKeyChange.Clear,
            null);

        var binding = await service.GetChatSettingsAsync(
            AiRequestPurpose.Chat,
            hostId: null);
        var models = await service.GetModelsAsync(
            loopbackAddress,
            protocol);

        Assert.IsNull(binding.ApiKey);
        Assert.AreEqual(protocol, binding.Snapshot.Protocol);
        Assert.AreEqual(
            loopbackAddress + (protocol switch
            {
                AiProtocol.OpenAiChatCompletions => "/chat/completions",
                AiProtocol.OpenAiResponses => "/responses",
                AiProtocol.AnthropicMessages => "/messages",
                _ => throw new InvalidOperationException(),
            }),
            binding.Endpoint.AbsoluteUri);
        CollectionAssert.AreEqual(new[] { Model }, models.ToArray());
        Assert.AreEqual(1, workspace.CatalogHandler.SendCount);
        var request = workspace.CatalogHandler.Requests.Single();
        Assert.IsNull(request.AuthorizationScheme);
        Assert.IsNull(request.AuthorizationParameter);
        Assert.IsFalse(
            request.Headers.Keys.Any(
                static key => string.Equals(
                    key,
                    "x-api-key",
                    StringComparison.OrdinalIgnoreCase)));
    }

    [TestMethod]
    [DataRow(AiProtocol.OpenAiChatCompletions)]
    [DataRow(AiProtocol.OpenAiResponses)]
    [DataRow(AiProtocol.AnthropicMessages)]
    public async Task RemoteWithoutKey_BindsEveryProtocolAndDiscoversModelsUnauthenticated(
        AiProtocol protocol)
    {
        using var workspace = new TestWorkspace();
        var service = workspace.CreateService();
        await service.SaveAsync(
            BaseAddress,
            Model,
            protocol,
            AiKeyChange.Clear,
            null);

        var binding = await service.GetChatSettingsAsync(
            AiRequestPurpose.Chat,
            hostId: null);
        var models = await service.GetModelsAsync(
            BaseAddress,
            protocol);

        Assert.IsNull(binding.ApiKey);
        CollectionAssert.AreEqual(new[] { Model }, models.ToArray());
        Assert.AreEqual(1, workspace.CatalogHandler.SendCount);
        Assert.IsNull(workspace.CatalogHandler.Requests[0].AuthorizationParameter);
        Assert.IsFalse(
            workspace.CatalogHandler.Requests[0].Headers.Keys.Any(
                static key => string.Equals(
                    key,
                    "x-api-key",
                    StringComparison.OrdinalIgnoreCase)));
    }

    [TestMethod]
    [DataRow("http://localhost:3425", "", false)]
    [DataRow("http://127.0.0.1:3425", "", false)]
    [DataRow("http://[::1]:3425", "", false)]
    [DataRow("https://gateway.test", "", false)]
    [DataRow("http://gateway.test/", "http://gateway.test/v1", false)]
    [DataRow("http://gateway.test/v1/", "http://gateway.test/v1", false)]
    [DataRow("http://gateway.test/v2", "http://gateway.test/v1", true)]
    [DataRow("http://192.168.80.132:3425/v1", "", true)]
    public void HttpConfirmation_DependsOnChangedAddress(string address, string saved, bool expected)
    {
        Assert.AreEqual(expected, AiSettingsService.RequiresHttpConfirmation(address, saved));
    }

    [TestMethod]
    [DataRow("https://ai.example.test/custom", "https://ai.example.test/custom/v1")]
    [DataRow("http://ai.example.test:3425", "http://ai.example.test:3425/v1")]
    [DataRow("http://192.168.80.132:3425/v1", "http://192.168.80.132:3425/v1")]
    [DataRow("http://203.0.113.10:3425", "http://203.0.113.10:3425/v1")]
    public async Task BaseAddress_NormalizesVersionForChatAndModels(string typedBaseAddress, string normalizedBaseAddress)
    {
        using var workspace = new TestWorkspace();
        var service = workspace.CreateService();

        var saved = await SaveWithKeyAsync(
            service,
            typedBaseAddress,
            Model,
            SyntheticKey);

        Assert.AreEqual(normalizedBaseAddress, saved.Settings.BaseAddress);
        var binding = await service.GetChatSettingsAsync(
            AiRequestPurpose.Chat,
            hostId: null);
        Assert.AreEqual(
            normalizedBaseAddress + "/chat/completions",
            binding.Endpoint.AbsoluteUri);

        _ = await service.GetModelsAsync(
            typedBaseAddress,
            AiProtocol.OpenAiChatCompletions);

        var request = workspace.CatalogHandler.Requests.Single();
        Assert.AreEqual(
            normalizedBaseAddress + "/models",
            request.RequestUri);
        Assert.AreEqual(SyntheticKey, request.AuthorizationParameter);
    }

    [TestMethod]
    [DataRow(
        AiProtocol.OpenAiChatCompletions,
        "https://ai.example.test/custom/chat/completions")]
    [DataRow(
        AiProtocol.OpenAiResponses,
        "https://ai.example.test/custom/responses")]
    [DataRow(
        AiProtocol.AnthropicMessages,
        "https://ai.example.test/custom/messages")]
    public async Task NewCompleteProtocolEndpoint_IsPreservedForChatAndModels(
        AiProtocol protocol,
        string fullEndpoint)
    {
        using var workspace = new TestWorkspace();
        var service = workspace.CreateService();
        await service.SaveAsync(
            fullEndpoint,
            Model,
            protocol,
            AiKeyChange.Clear,
            replacementKey: null);

        var binding = await service.GetChatSettingsAsync(
            AiRequestPurpose.Chat,
            hostId: null);
        Assert.AreEqual(fullEndpoint, binding.Endpoint.AbsoluteUri);

        _ = await service.GetModelsAsync(fullEndpoint, protocol);

        Assert.AreEqual(
            protocol == AiProtocol.AnthropicMessages
                ? "https://ai.example.test/custom/models?limit=100"
                : "https://ai.example.test/custom/models",
            workspace.CatalogHandler.Requests.Single().RequestUri);
    }

    [TestMethod]
    public async Task LegacyMetadataWithoutVersion_PreservesDestinationAndKey()
    {
        const string savedFullEndpoint =
            "https://ai.example.test/custom/chat/completions";
        const string legacyBaseAddress =
            "https://ai.example.test/custom";
        using var workspace = new TestWorkspace();
        var service = workspace.CreateService();
        await SaveWithKeyAsync(
            service,
            savedFullEndpoint,
            Model,
            SyntheticKey);

        var metadata = await File.ReadAllTextAsync(workspace.MetadataPath);
        var legacyMetadata = metadata.Replace(
            $"\"baseAddress\": \"{savedFullEndpoint}\"",
            $"\"baseAddress\": \"{legacyBaseAddress}\"",
            StringComparison.Ordinal);
        Assert.AreNotEqual(metadata, legacyMetadata);
        await File.WriteAllTextAsync(
            workspace.MetadataPath,
            legacyMetadata);

        var restarted = workspace.CreateService();
        var loaded = await restarted.LoadAsync();
        Assert.AreEqual(legacyBaseAddress, loaded.BaseAddress);
        Assert.IsTrue(loaded.HasApiKey);

        var binding = await restarted.GetChatSettingsAsync(
            AiRequestPurpose.Chat,
            hostId: null);
        Assert.AreEqual(savedFullEndpoint, binding.Endpoint.AbsoluteUri);
        Assert.IsNotNull(binding.ApiKey);

        _ = await restarted.GetModelsAsync(
            legacyBaseAddress,
            AiProtocol.OpenAiChatCompletions);

        var request = workspace.CatalogHandler.Requests.Single();
        Assert.AreEqual(
            "https://ai.example.test/custom/models",
            request.RequestUri);
        Assert.AreEqual(SyntheticKey, request.AuthorizationParameter);
    }

    [TestMethod]
    public async Task ChangedVersionlessDestination_DoesNotReuseSavedKey()
    {
        const string savedBaseAddress =
            "https://old.example.test/v1";
        const string changedBaseAddress =
            "https://new.example.test";
        using var workspace = new TestWorkspace();
        var service = workspace.CreateService();
        await SaveWithKeyAsync(
            service,
            savedBaseAddress,
            Model,
            SyntheticKey);

        _ = await service.GetModelsAsync(
            changedBaseAddress,
            AiProtocol.OpenAiChatCompletions);

        var discovery = workspace.CatalogHandler.Requests.Single();
        Assert.AreEqual(
            changedBaseAddress + "/v1/models",
            discovery.RequestUri);
        Assert.IsNull(discovery.AuthorizationParameter);

        var changed = await service.SaveAsync(
            changedBaseAddress,
            Model,
            AiProtocol.OpenAiChatCompletions,
            AiKeyChange.Keep,
            replacementKey: null);
        Assert.IsFalse(changed.Settings.HasApiKey);

        var binding = await service.GetChatSettingsAsync(
            AiRequestPurpose.Chat,
            hostId: null);
        Assert.AreEqual(
            changedBaseAddress + "/v1/chat/completions",
            binding.Endpoint.AbsoluteUri);
        Assert.IsNull(binding.ApiKey);
    }

    [TestMethod]
    [DataRow(AiProtocol.OpenAiChatCompletions, false)]
    [DataRow(AiProtocol.OpenAiResponses, false)]
    [DataRow(AiProtocol.AnthropicMessages, false)]
    [DataRow(AiProtocol.OpenAiChatCompletions, true)]
    [DataRow(AiProtocol.OpenAiResponses, true)]
    [DataRow(AiProtocol.AnthropicMessages, true)]
    public async Task SavedKeyUnavailable_RejectsEveryEndpointAndProtocolBeforeNetwork(
        AiProtocol protocol,
        bool loopback)
    {
        var address = loopback
            ? "http://127.0.0.1:11434/v1"
            : BaseAddress;
        using var workspace = new TestWorkspace();
        var service = workspace.CreateService();
        await SaveWithKeyAsync(
            service,
            address,
            Model,
            SyntheticKey,
            protocol);
        workspace.Secrets.MakeUnreadable(
            workspace.Secrets.SavedReferences.Single());

        var chatFailure = await Assert.ThrowsExactlyAsync<AiServiceException>(
            () => service.GetChatSettingsAsync(
                AiRequestPurpose.Chat,
                hostId: null));
        var modelsFailure = await Assert.ThrowsExactlyAsync<AiServiceException>(
            () => service.GetModelsAsync(
                address,
                protocol));

        Assert.AreEqual(AiErrorCategory.Authentication, chatFailure.Category);
        Assert.AreEqual(AiErrorCategory.Authentication, modelsFailure.Category);
        Assert.AreEqual(0, workspace.CatalogHandler.SendCount);
    }

    [TestMethod]
    public async Task SavedKeyUnavailable_RejectsModelDiscoveryForAnotherBindingBeforeNetwork()
    {
        const string otherAddress = "https://other.example.test/v1";
        using var workspace = new TestWorkspace();
        var service = workspace.CreateService();
        await SaveWithKeyAsync(
            service,
            BaseAddress,
            Model,
            SyntheticKey);
        workspace.Secrets.MakeUnreadable(
            workspace.Secrets.SavedReferences.Single());

        var otherAddressFailure = await Assert.ThrowsExactlyAsync<AiServiceException>(
            () => service.GetModelsAsync(
                otherAddress,
                AiProtocol.OpenAiChatCompletions));
        var otherProtocolFailure = await Assert.ThrowsExactlyAsync<AiServiceException>(
            () => service.GetModelsAsync(
                BaseAddress,
                AiProtocol.OpenAiResponses));

        Assert.AreEqual(AiErrorCategory.Authentication, otherAddressFailure.Category);
        Assert.AreEqual(AiErrorCategory.Authentication, otherProtocolFailure.Category);
        Assert.AreEqual(0, workspace.CatalogHandler.SendCount);

        await service.SaveAsync(
            BaseAddress,
            Model,
            AiProtocol.OpenAiChatCompletions,
            AiKeyChange.Clear,
            null);
        _ = await service.GetModelsAsync(
            otherAddress,
            AiProtocol.OpenAiResponses);

        Assert.AreEqual(1, workspace.CatalogHandler.SendCount);
        Assert.IsNull(workspace.CatalogHandler.Requests[0].AuthorizationParameter);
        Assert.IsFalse(
            workspace.CatalogHandler.Requests[0].Headers.Keys.Any(
                static key => string.Equals(
                    key,
                    "x-api-key",
                    StringComparison.OrdinalIgnoreCase)));
    }

    [TestMethod]
    public async Task ClearingAnUnavailableSavedKeyRestoresAnonymousAccess()
    {
        using var workspace = new TestWorkspace();
        var service = workspace.CreateService();
        await SaveWithKeyAsync(
            service,
            BaseAddress,
            Model,
            SyntheticKey);
        workspace.Secrets.Remove(workspace.Secrets.SavedReferences.Single());

        await service.SaveAsync(
            BaseAddress,
            Model,
            AiProtocol.OpenAiChatCompletions,
            AiKeyChange.Clear,
            null);

        var binding = await service.GetChatSettingsAsync(
            AiRequestPurpose.Chat,
            hostId: null);
        var models = await service.GetModelsAsync(
            BaseAddress,
            AiProtocol.OpenAiChatCompletions);

        Assert.IsNull(binding.ApiKey);
        CollectionAssert.AreEqual(new[] { Model }, models.ToArray());
        Assert.AreEqual(1, workspace.CatalogHandler.SendCount);
        Assert.IsNull(workspace.CatalogHandler.Requests[0].AuthorizationParameter);
    }

    [TestMethod]
    public async Task LoadAsync_VersionOneUsesSafeDefaultsAndVersionTwoWritesEveryField()
    {
        using var workspace = new TestWorkspace();
        Directory.CreateDirectory(workspace.DirectoryPath);
        await File.WriteAllTextAsync(
            workspace.MetadataPath,
            $$"""
              {
                "version": 1,
                "baseAddress": "{{BaseAddress}}",
                "model": "{{Model}}",
                "protocol": "openAiChatCompletions",
                "enableSshInlineCompletion": true
              }
              """);
        var service = workspace.CreateService();

        var migrated = await service.LoadAsync();

        Assert.IsFalse(migrated.Enabled);
        Assert.IsTrue(migrated.EnableSshInlineCompletion);
        Assert.IsTrue(migrated.EnableInlineTask);
        Assert.IsFalse(migrated.EnablePredictNext);
        Assert.AreEqual(AiReasoningEffort.ModelDefault, migrated.ReasoningEffort);
        Assert.AreEqual(1_000_000, migrated.ContextWindow);
        Assert.AreEqual(4096, migrated.MaxOutputTokens);
        Assert.AreEqual(0, migrated.PauseEverySteps);
        Assert.AreEqual(25, migrated.MaxToolsPerReply);
        Assert.AreEqual(0, migrated.InlineExcludedHosts.Count);
        Assert.AreEqual(0, migrated.CompletionExcludedHosts.Count);

        var inlineHost = Guid.NewGuid();
        var completionHost = Guid.NewGuid();
        var edit = new AiSettingsEdit(
            BaseAddress,
            Model,
            AiProtocol.OpenAiChatCompletions,
            enabled: true,
            reviewModel: "review-model",
            inlineTaskModel: "inline-model",
            completionModel: "completion-model",
            reasoningEffort: AiReasoningEffort.High,
            contextWindow: 64_000,
            maxOutputTokens: 8192,
            enableInlineTask: true,
            enableSshInlineCompletion: true,
            enablePredictNext: true,
            rules: "Use podman instead of docker\nKeep answers brief",
            pauseEverySteps: 100,
            maxToolsPerReply: 50,
            inlineExcludedHostIds: [inlineHost],
            completionExcludedHostIds: [completionHost]);

        await service.SaveAsync(
            edit,
            AiKeyChange.Keep,
            replacementKey: null);

        var saved = await service.LoadAsync();
        Assert.IsTrue(saved.Enabled);
        Assert.AreEqual("review-model", saved.ReviewModel);
        Assert.AreEqual("inline-model", saved.InlineTaskModel);
        Assert.AreEqual("completion-model", saved.CompletionModel);
        Assert.AreEqual(AiReasoningEffort.High, saved.ReasoningEffort);
        Assert.AreEqual(64_000, saved.ContextWindow);
        Assert.AreEqual(8192, saved.MaxOutputTokens);
        Assert.IsTrue(saved.EnableInlineTask);
        Assert.IsTrue(saved.EnableSshInlineCompletion);
        Assert.IsTrue(saved.EnablePredictNext);
        Assert.AreEqual(
            "Use podman instead of docker\nKeep answers brief",
            saved.Rules);
        Assert.AreEqual(100, saved.PauseEverySteps);
        Assert.AreEqual(50, saved.MaxToolsPerReply);
        CollectionAssert.AreEqual(
            new[] { inlineHost },
            saved.InlineExcludedHosts.ToArray());
        CollectionAssert.AreEqual(
            new[] { completionHost },
            saved.CompletionExcludedHosts.ToArray());
        using var json = JsonDocument.Parse(
            await File.ReadAllTextAsync(workspace.MetadataPath));
        Assert.AreEqual(
            2,
            json.RootElement.GetProperty("version").GetInt32());
        Assert.AreEqual(
            "review-model",
            json.RootElement.GetProperty("reviewModel").GetString());
        Assert.AreEqual(
            "inline-model",
            json.RootElement.GetProperty("inlineTaskModel").GetString());
        Assert.AreEqual(
            "completion-model",
            json.RootElement.GetProperty("completionModel").GetString());
    }

    [TestMethod]
    public async Task PurposeSwitchesAreIndependentAndExcludedHostsBlockOnlyTheirFeatures()
    {
        using var workspace = new TestWorkspace();
        var service = workspace.CreateService();
        var excludedHost = Guid.NewGuid();
        var includedHost = Guid.NewGuid();
        var edit = new AiSettingsEdit(
            BaseAddress,
            Model,
            AiProtocol.OpenAiChatCompletions,
            enabled: true,
            enableInlineTask: false,
            enableSshInlineCompletion: false,
            enablePredictNext: true,
            completionExcludedHostIds: [excludedHost]);
        await service.SaveAsync(edit, AiKeyChange.Keep, replacementKey: null);

        var prediction = await service.GetChatSettingsAsync(
            AiRequestPurpose.Prediction,
            includedHost);

        Assert.AreEqual(AiRequestPurpose.Prediction, prediction.Purpose);
        Assert.AreEqual(Model, prediction.Model);
        await Assert.ThrowsExactlyAsync<AiServiceException>(
            () => service.GetChatSettingsAsync(
                AiRequestPurpose.Completion,
                includedHost));
        await Assert.ThrowsExactlyAsync<AiServiceException>(
            () => service.GetChatSettingsAsync(
                AiRequestPurpose.InlineTask,
                includedHost));
        await Assert.ThrowsExactlyAsync<AiServiceException>(
            () => service.GetChatSettingsAsync(
                AiRequestPurpose.Prediction,
                excludedHost));
        await service.GetChatSettingsAsync(
            AiRequestPurpose.Chat,
            includedHost);
    }

    [TestMethod]
    public async Task SaveAsync_WritesOnlyNonSecretProfileAndGuidBinding()
    {
        using var workspace = new TestWorkspace();
        var service = workspace.CreateService();

        var result = await SaveWithKeyAsync(
            service,
            BaseAddress + "/",
            Model,
            SyntheticKey);

        Assert.AreEqual(BaseAddress, result.Settings.BaseAddress);
        Assert.AreEqual(Model, result.Settings.Model);
        Assert.AreEqual(AiProtocol.OpenAiChatCompletions, result.Settings.Protocol);
        Assert.IsTrue(result.Settings.HasApiKey);
        Assert.AreEqual(1, workspace.Secrets.SavedReferences.Count);

        var savedReference = workspace.Secrets.SavedReferences.Single();
        Assert.IsTrue(savedReference.StartsWith("ai/settings/", StringComparison.Ordinal));
        Assert.IsFalse(savedReference.Contains("ai.example.test", StringComparison.Ordinal));
        Assert.IsFalse(savedReference.Contains(SyntheticKey, StringComparison.Ordinal));

        var json = await File.ReadAllTextAsync(workspace.MetadataPath);
        Assert.IsFalse(json.Contains(SyntheticKey, StringComparison.Ordinal));
        Assert.IsFalse(json.Contains("ai/settings/", StringComparison.Ordinal));
        Assert.IsFalse(json.Contains("hasApiKey", StringComparison.OrdinalIgnoreCase));
        var keyId = ReadKeyId(json);
        Assert.IsNotNull(keyId);
        Assert.IsTrue(savedReference.EndsWith(keyId.Value.ToString("N"), StringComparison.Ordinal));
        Assert.AreEqual(result.Settings, await service.LoadAsync());
    }

    [TestMethod]
    public async Task SaveAsync_AllProtocolsPersistAndBindingFollowsRealEndpoint()
    {
        using var workspace = new TestWorkspace();
        var service = workspace.CreateService();
        var chat = await SaveWithKeyAsync(
            service,
            BaseAddress,
            Model,
            SyntheticKey);
        var chatReference = workspace.Secrets.SavedReferences.Single();

        var full = await service.SaveAsync(
            FullEndpoint,
            "model-two",
            AiProtocol.OpenAiChatCompletions,
            AiKeyChange.Keep,
            null);

        Assert.IsTrue(full.Settings.HasApiKey);
        Assert.AreEqual(1, workspace.Secrets.SavedReferences.Count);
        Assert.AreEqual(0, workspace.Secrets.DeletedReferences.Count);

        var responses = await service.SaveAsync(
            BaseAddress,
            "model-three",
            AiProtocol.OpenAiResponses,
            AiKeyChange.Keep,
            null);

        Assert.IsFalse(responses.Settings.HasApiKey);
        Assert.AreEqual(AiProtocol.OpenAiResponses, responses.Settings.Protocol);
        Assert.IsTrue(workspace.Secrets.DeletedReferences.Contains(chatReference));
        StringAssert.Contains(
            await File.ReadAllTextAsync(workspace.MetadataPath),
            "\"openAiResponses\"");

        var anthropic = await SaveWithKeyAsync(
            service,
            BaseAddress,
            "model-four",
            SyntheticDraftKey,
            AiProtocol.AnthropicMessages);
        var anthropicReference = workspace.Secrets.SavedReferences.Last();

        var anthropicKeep = await service.SaveAsync(
            BaseAddress,
            "model-five",
            AiProtocol.AnthropicMessages,
            AiKeyChange.Keep,
            null);

        Assert.IsTrue(anthropicKeep.Settings.HasApiKey);
        Assert.AreEqual(2, workspace.Secrets.SavedReferences.Count);
        Assert.IsTrue(workspace.Secrets.Contains(anthropicReference));
        Assert.IsTrue(chat.Settings.HasApiKey);
        Assert.IsTrue(anthropic.Settings.HasApiKey);
    }

    [TestMethod]
    public async Task SaveAsync_InvalidInputsDoNotMutateMetadataOrSecrets()
    {
        using var workspace = new TestWorkspace();
        var service = workspace.CreateService();
        var baseline = await SaveWithKeyAsync(service, BaseAddress, Model, SyntheticKey);
        var metadataBefore = await File.ReadAllBytesAsync(workspace.MetadataPath);
        var savedBefore = workspace.Secrets.SavedReferences.Count;

        await ExpectArgumentExceptionAsync(
            () => service.SaveAsync(
                "ftp://ai.example.test/v1",
                Model,
                AiProtocol.OpenAiChatCompletions,
                AiKeyChange.Keep,
                null));
        await ExpectArgumentExceptionAsync(
            () => service.SaveAsync(
                BaseAddress + "?api-version=1",
                Model,
                AiProtocol.OpenAiChatCompletions,
                AiKeyChange.Keep,
                null));
        await ExpectArgumentExceptionAsync(
            () => service.SaveAsync(
                BaseAddress + "#fragment",
                Model,
                AiProtocol.OpenAiChatCompletions,
                AiKeyChange.Keep,
                null));
        await ExpectArgumentExceptionAsync(
            () => service.SaveAsync(
                "https://@ai.example.test/v1",
                Model,
                AiProtocol.OpenAiChatCompletions,
                AiKeyChange.Keep,
                null));
        await ExpectArgumentExceptionAsync(
            () => service.SaveAsync(
                BaseAddress,
                " ",
                AiProtocol.OpenAiChatCompletions,
                AiKeyChange.Keep,
                null));
        await ExpectArgumentExceptionAsync(
            () => service.SaveAsync(
                BaseAddress,
                Model,
                AiProtocol.OpenAiChatCompletions,
                AiKeyChange.Replace,
                null));
        await ExpectArgumentExceptionAsync(
            () => service.SaveAsync(
                BaseAddress,
                Model,
                (AiProtocol)999,
                AiKeyChange.Keep,
                null));

        using (var emptyKey = SecretMaterial.FromString(string.Empty))
        {
            await ExpectArgumentExceptionAsync(
                () => service.SaveAsync(
                    BaseAddress,
                    Model,
                    AiProtocol.OpenAiChatCompletions,
                    AiKeyChange.Replace,
                    emptyKey));
        }

        using (var invalidKey = SecretMaterial.FromString("synthetic key"))
        {
            await ExpectArgumentExceptionAsync(
                () => service.SaveAsync(
                    BaseAddress,
                    Model,
                    AiProtocol.OpenAiChatCompletions,
                    AiKeyChange.Replace,
                    invalidKey));
        }

        using (var keepKey = SecretMaterial.FromString(SyntheticKey))
        {
            await ExpectArgumentExceptionAsync(
                () => service.SaveAsync(
                    BaseAddress,
                    Model,
                    AiProtocol.OpenAiChatCompletions,
                    AiKeyChange.Keep,
                    keepKey));
        }

        CollectionAssert.AreEqual(
            metadataBefore,
            await File.ReadAllBytesAsync(workspace.MetadataPath));
        Assert.AreEqual(savedBefore, workspace.Secrets.SavedReferences.Count);
        Assert.AreEqual(baseline.Settings, await service.LoadAsync());
    }

    [TestMethod]
    public async Task SaveAsync_RejectsNewOrSavedKeyInBaseAddressOrModel()
    {
        const string legacyKey = "opaque-legacy-key_42=";
        using var workspace = new TestWorkspace();
        var service = workspace.CreateService();
        await SaveWithKeyAsync(service, BaseAddress, Model, legacyKey);
        var metadataBefore = await File.ReadAllBytesAsync(workspace.MetadataPath);

        await ExpectArgumentExceptionAsync(
            () => service.SaveAsync(
                "https://ai.example.test/opaque-legacy-key_42%3D/v1",
                "model-two",
                AiProtocol.OpenAiChatCompletions,
                AiKeyChange.Keep,
                null));

        foreach (var address in new[]
                 {
                     "https://ai.example.test/test-only-catalog-key-123/v1",
                     "https://ai.example.test/test%2Donly%2Dcatalog%2Dkey%2D123/v1",
                 })
        {
            using var replacement = SecretMaterial.FromString(SyntheticKey);
            await ExpectArgumentExceptionAsync(
                () => service.SaveAsync(
                    address,
                    "model-two",
                    AiProtocol.OpenAiChatCompletions,
                    AiKeyChange.Replace,
                    replacement));
        }

        using (var replacement = SecretMaterial.FromString(SyntheticKey))
        {
            await ExpectArgumentExceptionAsync(
                () => service.SaveAsync(
                    BaseAddress,
                    SyntheticKey,
                    AiProtocol.OpenAiChatCompletions,
                    AiKeyChange.Replace,
                    replacement));
        }

        CollectionAssert.AreEqual(
            metadataBefore,
            await File.ReadAllBytesAsync(workspace.MetadataPath));
        Assert.AreEqual(1, workspace.Secrets.SavedReferences.Count);
        Assert.IsTrue((await service.LoadAsync()).HasApiKey);
    }

    [TestMethod]
    public async Task SaveAsync_MetadataFailureCleansOnlyStagedKeyAndPreservesOldConfig()
    {
        using var workspace = new TestWorkspace();
        var service = workspace.CreateService();
        await SaveWithKeyAsync(service, BaseAddress, Model, SyntheticKey);
        var oldReference = workspace.Secrets.SavedReferences.Single();
        var metadataBefore = await File.ReadAllBytesAsync(workspace.MetadataPath);
        var failing = workspace.CreateService(
            writer: static (_, _, _) =>
                Task.FromException(new IOException("synthetic metadata failure")));

        var failure = await Assert.ThrowsExactlyAsync<AiServiceException>(
            () => SaveWithKeyAsync(
                failing,
                "https://ai.example.test/next/v1",
                "model-two",
                SyntheticDraftKey));

        Assert.AreEqual(AiErrorCategory.BlockedByLocalPolicy, failure.Category);
        CollectionAssert.AreEqual(
            metadataBefore,
            await File.ReadAllBytesAsync(workspace.MetadataPath));
        Assert.AreEqual(2, workspace.Secrets.SavedReferences.Count);
        var stagedReference = workspace.Secrets.SavedReferences.ElementAt(1);
        Assert.IsTrue(workspace.Secrets.Contains(oldReference));
        Assert.IsFalse(workspace.Secrets.Contains(stagedReference));
        Assert.IsTrue(workspace.Secrets.DeletedReferences.Contains(stagedReference));
        Assert.IsFalse(workspace.Secrets.DeletedReferences.Contains(oldReference));
    }

    [TestMethod]
    public async Task SaveAsync_CleanupFailureReportsCommittedKeylessProfile()
    {
        using var workspace = new TestWorkspace();
        var service = workspace.CreateService();
        await SaveWithKeyAsync(service, BaseAddress, Model, SyntheticKey);
        var oldReference = workspace.Secrets.SavedReferences.Single();
        workspace.Secrets.DeleteFailure = new SecretStoreException(
            SecretStoreError.Delete,
            "synthetic backend marker");

        var result = await service.SaveAsync(
            BaseAddress,
            "model-two",
            AiProtocol.OpenAiChatCompletions,
            AiKeyChange.Clear,
            null);

        Assert.IsTrue(result.KeyCleanupFailed);
        Assert.IsFalse(result.Settings.HasApiKey);
        Assert.IsNull(ReadKeyId(await File.ReadAllTextAsync(workspace.MetadataPath)));
        Assert.IsFalse((await service.LoadAsync()).HasApiKey);
        Assert.IsTrue(workspace.Secrets.Contains(oldReference));
    }

    [TestMethod]
    public async Task SaveAsync_SecretStoreFailureIsSanitizedAndPreservesOldKey()
    {
        using var workspace = new TestWorkspace();
        var service = workspace.CreateService();
        await SaveWithKeyAsync(service, BaseAddress, Model, SyntheticKey);
        var oldReference = workspace.Secrets.SavedReferences.Single();
        var metadataBefore = await File.ReadAllBytesAsync(workspace.MetadataPath);
        workspace.Secrets.SaveFailure = new SecretStoreException(
            SecretStoreError.Locked,
            "synthetic backend marker");

        var failure = await Assert.ThrowsExactlyAsync<SecretStoreException>(
            () => SaveWithKeyAsync(
                service,
                BaseAddress,
                "model-two",
                SyntheticDraftKey));

        Assert.AreEqual(SecretStoreError.Locked, failure.Error);
        Assert.IsNull(failure.InnerException);
        Assert.IsFalse(failure.Message.Contains("synthetic backend marker", StringComparison.Ordinal));
        Assert.IsFalse(failure.Message.Contains("ai/settings/", StringComparison.Ordinal));
        CollectionAssert.AreEqual(
            metadataBefore,
            await File.ReadAllBytesAsync(workspace.MetadataPath));
        Assert.IsTrue(workspace.Secrets.Contains(oldReference));
        Assert.AreEqual(1, workspace.Secrets.SavedReferences.Count);
    }

    [TestMethod]
    public async Task GetModelsAsync_DraftKeyUsesModelsRouteForBothOpenAiProtocols()
    {
        using var workspace = new TestWorkspace();
        var service = workspace.CreateService();
        workspace.CatalogHandler.Responder = static (_, _, _) =>
            Task.FromResult(JsonResponse(
                """{"data":[{"id":"model-b"},{"id":"model-a"},{"id":"model-b"}]}"""));
        using var draft = SecretMaterial.FromString(SyntheticDraftKey);

        foreach (var protocol in new[]
                 {
                     AiProtocol.OpenAiChatCompletions,
                     AiProtocol.OpenAiResponses,
                 })
        {
            var models = await service.GetModelsAsync(
                FullEndpoint,
                protocol,
                draft);

            CollectionAssert.AreEqual(new[] { "model-b", "model-a" }, models.ToArray());
        }

        Assert.AreEqual(2, workspace.CatalogHandler.Requests.Count);
        foreach (var request in workspace.CatalogHandler.Requests)
        {
            Assert.AreEqual("GET", request.Method);
            Assert.AreEqual(BaseAddress + "/models", request.RequestUri);
            Assert.AreEqual("Bearer", request.AuthorizationScheme);
            Assert.AreEqual(SyntheticDraftKey, request.AuthorizationParameter);
            Assert.IsFalse(request.HasContent);
            Assert.IsFalse(request.RequestUri.Contains(SyntheticDraftKey, StringComparison.Ordinal));
        }

        Assert.AreEqual(0, workspace.Secrets.SavedReferences.Count);
        Assert.IsFalse(File.Exists(workspace.MetadataPath));
    }

    [TestMethod]
    public async Task GetModelsAsync_AcceptsAny2xxAndValidatesTheBody()
    {
        using var workspace = new TestWorkspace();
        var service = workspace.CreateService();
        using var draft = SecretMaterial.FromString(SyntheticDraftKey);
        workspace.CatalogHandler.Responder = static (_, _, _) =>
            Task.FromResult(
                new HttpResponseMessage(HttpStatusCode.Created)
                {
                    Content = new StringContent(
                        """{"data":[{"id":"model-created"}]}""",
                        Encoding.UTF8,
                        "application/json"),
                });

        var models = await service.GetModelsAsync(
            BaseAddress,
            AiProtocol.OpenAiResponses,
            draft);

        CollectionAssert.AreEqual(new[] { "model-created" }, models.ToArray());

        workspace.CatalogHandler.Responder = static (_, _, _) =>
            Task.FromResult(
                new HttpResponseMessage(HttpStatusCode.Accepted)
                {
                    Content = new StringContent(
                        "{}",
                        Encoding.UTF8,
                        "application/json"),
                });
        var error = await Assert.ThrowsExactlyAsync<AiServiceException>(
            () => service.GetModelsAsync(
                BaseAddress,
                AiProtocol.OpenAiResponses,
                draft));

        Assert.AreEqual(AiErrorCategory.InvalidResponse, error.Category);
        Assert.AreEqual(2, workspace.CatalogHandler.SendCount);
    }

    [TestMethod]
    public async Task GetModelsAsync_AnthropicUsesHeadersAndFollowsBoundedPagination()
    {
        using var workspace = new TestWorkspace();
        var service = workspace.CreateService();
        workspace.CatalogHandler.Responder = static (request, _, _) =>
        {
            var body = request.RequestUri!.Query.Contains("after_id=", StringComparison.Ordinal)
                ? """
                  {"data":[{"id":"model-a"},{"id":"model-b"}],"has_more":false,"last_id":"model-b"}
                  """
                : """
                  {"data":[{"id":"model-b"}],"has_more":true,"last_id":"model-b"}
                  """;
            return Task.FromResult(JsonResponse(body));
        };
        using var draft = SecretMaterial.FromString(SyntheticDraftKey);

        var models = await service.GetModelsAsync(
            BaseAddress,
            AiProtocol.AnthropicMessages,
            draft);

        CollectionAssert.AreEqual(new[] { "model-b", "model-a" }, models.ToArray());
        Assert.AreEqual(2, workspace.CatalogHandler.Requests.Count);
        var first = workspace.CatalogHandler.Requests[0];
        var second = workspace.CatalogHandler.Requests[1];
        Assert.AreEqual(BaseAddress + "/models?limit=100", first.RequestUri);
        Assert.IsNull(first.AuthorizationParameter);
        Assert.AreEqual(SyntheticDraftKey, first.Headers["x-api-key"]);
        Assert.AreEqual(
            AiModelCatalogClient.AnthropicVersion,
            first.Headers["anthropic-version"]);
        StringAssert.Contains(second.RequestUri, "after_id=model-b");
        Assert.AreEqual(2, second.RequestsInTest);
    }

    [TestMethod]
    public async Task GetModelsAsync_SavedKeyOnlyAppliesToMatchingDestinationAndProtocol()
    {
        using var workspace = new TestWorkspace();
        var service = workspace.CreateService();
        await SaveWithKeyAsync(service, BaseAddress, Model, SyntheticKey);

        var models = await service.GetModelsAsync(
            BaseAddress,
            AiProtocol.OpenAiChatCompletions);

        CollectionAssert.AreEqual(new[] { "model-one" }, models.ToArray());
        Assert.AreEqual(1, workspace.CatalogHandler.SendCount);
        Assert.AreEqual(
            SyntheticKey,
            workspace.CatalogHandler.Requests[0].AuthorizationParameter);

        _ = await service.GetModelsAsync(
            "https://other.example.test/v1",
            AiProtocol.OpenAiChatCompletions);
        _ = await service.GetModelsAsync(
            BaseAddress,
            AiProtocol.OpenAiResponses);

        Assert.AreEqual(3, workspace.CatalogHandler.SendCount);
        Assert.IsNull(workspace.CatalogHandler.Requests[1].AuthorizationParameter);
        Assert.IsNull(workspace.CatalogHandler.Requests[2].AuthorizationParameter);

        using var draft = SecretMaterial.FromString(SyntheticDraftKey);
        _ = await service.GetModelsAsync(
            "https://other.example.test/v1",
            AiProtocol.OpenAiChatCompletions,
            draft);

        Assert.AreEqual(4, workspace.CatalogHandler.SendCount);
        Assert.AreEqual(
            SyntheticDraftKey,
            workspace.CatalogHandler.Requests[3].AuthorizationParameter);
        Assert.AreEqual(1, workspace.Secrets.SavedReferences.Count);
    }

    [TestMethod]
    public async Task GetModelsAsync_InvalidCatalogIdDoesNotEchoKeyOrBody()
    {
        using var workspace = new TestWorkspace();
        var service = workspace.CreateService();
        workspace.CatalogHandler.Responder = static (_, _, _) =>
            Task.FromResult(JsonResponse(
                """{"data":[{"id":"bad model"}],"marker":"synthetic-body-marker"}"""));
        using var draft = SecretMaterial.FromString(SyntheticDraftKey);

        var failure = await Assert.ThrowsExactlyAsync<AiServiceException>(
            () => service.GetModelsAsync(
                BaseAddress,
                AiProtocol.OpenAiChatCompletions,
                draft));

        Assert.AreEqual(AiErrorCategory.InvalidResponse, failure.Category);
        Assert.IsFalse(failure.Message.Contains(SyntheticDraftKey, StringComparison.Ordinal));
        Assert.IsFalse(failure.Message.Contains("synthetic-body-marker", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task GetModelsAsync_OversizedStreamedBodyIsRejected()
    {
        using var workspace = new TestWorkspace();
        var service = workspace.CreateService();
        workspace.CatalogHandler.Responder = static (_, _, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new OversizedJsonContent(
                    AiModelCatalogClient.MaximumPageBytes + 1),
            });
        using var draft = SecretMaterial.FromString(SyntheticDraftKey);

        var failure = await Assert.ThrowsExactlyAsync<AiServiceException>(
            () => service.GetModelsAsync(
                BaseAddress,
                AiProtocol.OpenAiChatCompletions,
                draft));

        Assert.AreEqual(AiErrorCategory.InvalidResponse, failure.Category);
        Assert.IsFalse(failure.Message.Contains(SyntheticDraftKey, StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task GetModelsAsync_CallerCancellationDoesNotChangeSavedConfig()
    {
        using var workspace = new TestWorkspace();
        var service = workspace.CreateService();
        var saved = await SaveWithKeyAsync(service, BaseAddress, Model, SyntheticKey);
        workspace.CatalogHandler.Responder = static async (_, _, cancellationToken) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException();
        };
        using var cancellation = new CancellationTokenSource();

        var discovery = service.GetModelsAsync(
            BaseAddress,
            AiProtocol.OpenAiChatCompletions,
            cancellationToken: cancellation.Token);
        await workspace.CatalogHandler.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();

        try
        {
            await discovery;
            Assert.Fail("Model discovery should have been cancelled.");
        }
        catch (OperationCanceledException)
        {
        }

        Assert.AreEqual(saved.Settings, await service.LoadAsync());
    }

    [TestMethod]
    public async Task GetModelsAsync_SavedConfigRevisionDiscardsStaleResult()
    {
        using var workspace = new TestWorkspace();
        var service = workspace.CreateService();
        await SaveWithKeyAsync(service, BaseAddress, Model, SyntheticKey);
        workspace.CatalogHandler.Responder = static async (_, _, cancellationToken) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException();
        };

        var discovery = service.GetModelsAsync(
            BaseAddress,
            AiProtocol.OpenAiChatCompletions);
        await workspace.CatalogHandler.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await service.SaveAsync(
            BaseAddress,
            "model-two",
            AiProtocol.OpenAiChatCompletions,
            AiKeyChange.Keep,
            null);

        var failure = await Assert.ThrowsExactlyAsync<AiServiceException>(
            () => discovery);
        Assert.AreEqual(AiErrorCategory.Cancelled, failure.Category);
    }

    private static async Task<AiSettingsSaveResult> SaveWithKeyAsync(
        AiSettingsService service,
        string baseAddress,
        string model,
        string key,
        AiProtocol protocol = AiProtocol.OpenAiChatCompletions)
    {
        using var material = SecretMaterial.FromString(key);
        return await service.SaveAsync(
            baseAddress,
            model,
            protocol,
            AiKeyChange.Replace,
            material);
    }

    private static async Task ExpectArgumentExceptionAsync(Func<Task> action)
    {
        await Assert.ThrowsAsync<ArgumentException>(action);
    }

    private static Guid? ReadKeyId(string json)
    {
        using var document = JsonDocument.Parse(json);
        if (!document.RootElement.TryGetProperty("keyId", out var property) ||
            property.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        return property.GetGuid();
    }

    private static HttpResponseMessage JsonResponse(string json) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };

    private sealed class TestWorkspace : IDisposable
    {
        public TestWorkspace()
        {
            DirectoryPath = Path.Combine(
                Path.GetTempPath(),
                "NestDeck.Services.Tests",
                "AiSettings",
                Guid.NewGuid().ToString("N"));
            DatabasePath = Path.Combine(DirectoryPath, "remote.db");
            MetadataPath = Path.Combine(DirectoryPath, "ai-settings.json");
            ModelCatalog = new AiModelCatalogClient(CatalogHandler);
        }

        public string DirectoryPath { get; }

        public string DatabasePath { get; }

        public string MetadataPath { get; }

        public RecordingSecretStore Secrets { get; } = new();

        public RecordingCatalogHandler CatalogHandler { get; } = new();

        public AiModelCatalogClient ModelCatalog { get; }

        public SensitiveTextRedactor Redactor { get; } = new();

        public AiSettingsService CreateService(
            Func<string, string, CancellationToken, Task>? writer = null)
        {
            return writer is null
                ? new AiSettingsService(
                    DatabasePath,
                    Secrets,
                    ModelCatalog,
                    Redactor)
                : new AiSettingsService(
                    DatabasePath,
                    Secrets,
                    ModelCatalog,
                    Redactor,
                    writer);
        }

        public void Dispose()
        {
            ModelCatalog.Dispose();
            if (Directory.Exists(DirectoryPath))
            {
                Directory.Delete(DirectoryPath, recursive: true);
            }
        }
    }

    private sealed class RecordingSecretStore : ISecretStore
    {
        private readonly ConcurrentDictionary<string, byte[]> _values =
            new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, byte> _unreadableReferences =
            new(StringComparer.Ordinal);

        public ConcurrentQueue<string> SavedReferences { get; } = new();

        public ConcurrentQueue<string> DeletedReferences { get; } = new();

        public SecretStoreException? SaveFailure { get; set; }

        public SecretStoreException? DeleteFailure { get; set; }

        public bool Contains(string reference) =>
            _values.ContainsKey(reference);

        public void Remove(string reference) =>
            _values.TryRemove(reference, out _);

        public void MakeUnreadable(string reference) =>
            _unreadableReferences[reference] = 0;

        public ValueTask<SecretMaterial?> ResolveAsync(
            SecretReference reference,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(
                !_unreadableReferences.ContainsKey(reference.Value) &&
                _values.TryGetValue(reference.Value, out var value)
                    ? SecretMaterial.FromUtf8Bytes(value)
                    : null);
        }

        public ValueTask<bool> ExistsAsync(
            SecretReference reference,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(_values.ContainsKey(reference.Value));
        }

        public ValueTask SaveAsync(
            SecretReference reference,
            SecretMaterial value,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (SaveFailure is not null)
            {
                throw new SecretStoreException(
                    SaveFailure.Error,
                    SaveFailure.Message);
            }

            _values[reference.Value] = value.CopyBytes();
            _unreadableReferences.TryRemove(reference.Value, out _);
            SavedReferences.Enqueue(reference.Value);
            return ValueTask.CompletedTask;
        }

        public ValueTask DeleteAsync(
            SecretReference reference,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            DeletedReferences.Enqueue(reference.Value);
            if (DeleteFailure is not null)
            {
                throw new SecretStoreException(
                    DeleteFailure.Error,
                    DeleteFailure.Message);
            }

            _values.TryRemove(reference.Value, out _);
            _unreadableReferences.TryRemove(reference.Value, out _);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class RecordingCatalogHandler : HttpMessageHandler
    {
        private readonly Lock _gate = new();
        private readonly List<CapturedModelRequest> _requests = [];
        public TaskCompletionSource Started { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Func<HttpRequestMessage, int, CancellationToken, Task<HttpResponseMessage>>?
            Responder { get; set; }

        public int SendCount => Requests.Count;

        public IReadOnlyList<CapturedModelRequest> Requests
        {
            get
            {
                lock (_gate)
                {
                    return _requests.ToArray();
                }
            }
        }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var headers = request.Headers.ToDictionary(
                static header => header.Key,
                static header => string.Join(",", header.Value),
                StringComparer.OrdinalIgnoreCase);
            CapturedModelRequest captured;
            lock (_gate)
            {
                captured = new CapturedModelRequest(
                    request.Method.Method,
                    request.RequestUri?.AbsoluteUri ?? string.Empty,
                    request.Headers.Authorization?.Scheme,
                    request.Headers.Authorization?.Parameter,
                    headers,
                    request.Content is not null,
                    _requests.Count + 1);
                _requests.Add(captured);
            }

            Started.TrySetResult();
            return Responder is null
                ? JsonResponse("""{"data":[{"id":"model-one"}]}""")
                : await Responder(request, captured.RequestsInTest, cancellationToken)
                    .ConfigureAwait(false);
        }
    }

    private sealed record CapturedModelRequest(
        string Method,
        string RequestUri,
        string? AuthorizationScheme,
        string? AuthorizationParameter,
        IReadOnlyDictionary<string, string> Headers,
        bool HasContent,
        int RequestsInTest);

    private sealed class OversizedJsonContent : HttpContent
    {
        private readonly int _length;

        public OversizedJsonContent(int length)
        {
            _length = length;
            Headers.ContentType = new("application/json");
        }

        protected override Task SerializeToStreamAsync(
            Stream stream,
            TransportContext? context) =>
            WriteAsync(stream, CancellationToken.None);

        protected override Task SerializeToStreamAsync(
            Stream stream,
            TransportContext? context,
            CancellationToken cancellationToken) =>
            WriteAsync(stream, cancellationToken);

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }

        private async Task WriteAsync(
            Stream stream,
            CancellationToken cancellationToken)
        {
            var buffer = new byte[16 * 1024];
            var remaining = _length;
            while (remaining > 0)
            {
                var count = Math.Min(buffer.Length, remaining);
                await stream
                    .WriteAsync(buffer.AsMemory(0, count), cancellationToken)
                    .ConfigureAwait(false);
                remaining -= count;
            }
        }
    }
}
