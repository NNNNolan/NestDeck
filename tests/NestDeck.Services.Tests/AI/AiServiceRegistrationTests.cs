using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.AI;
using NestDeck.Core.AI;
using NestDeck.Core.Security;
using NestDeck.Data.Hosts;
using NestDeck.Security;
using NestDeck.Services;
using NestDeck.Services.Ai;

namespace NestDeck.Services.Tests.AI;

[TestClass]
public sealed class AiServiceRegistrationTests
{
    [TestMethod]
    public void ServiceRegistration_ResolvesOneSingletonSet()
    {
        var services = new ServiceCollection();
        services.AddNestDeckServices(
            Path.Combine(Path.GetTempPath(), $"remote-ai-{Guid.NewGuid():N}.db"));
        services.AddSingleton<ISecretStore>(new StubSecretStore());

        Assert.AreEqual(1, services.Count(
            static descriptor => descriptor.ServiceType == typeof(IAiChatStreamer)));
        Assert.AreEqual(1, services.Count(
            static descriptor => descriptor.ServiceType == typeof(SensitiveTextRedactor)));
        Assert.AreEqual(1, services.Count(
            static descriptor => descriptor.ServiceType == typeof(ConversationAliasRegistry)));
        Assert.AreEqual(1, services.Count(
            static descriptor => descriptor.ServiceType == typeof(IConversationAliasRegistry)));
        Assert.AreEqual(1, services.Count(
            static descriptor => descriptor.ServiceType == typeof(AiSettingsService)));
        Assert.AreEqual(1, services.Count(
            static descriptor => descriptor.ServiceType == typeof(AiChatService)));
        Assert.AreEqual(1, services.Count(
            static descriptor => descriptor.ServiceType == typeof(IAiChatService)));
        Assert.AreEqual(1, services.Count(
            static descriptor => descriptor.ServiceType == typeof(IAiHistoryStore)));
        Assert.AreEqual(1, services.Count(
            static descriptor =>
                descriptor.ServiceType == typeof(IAiConversationHistoryService)));

        using var provider = services.BuildServiceProvider();
        using var firstScope = provider.CreateScope();
        using var secondScope = provider.CreateScope();

        var firstChat = firstScope.ServiceProvider.GetRequiredService<IAiChatStreamer>();
        var secondChat = secondScope.ServiceProvider.GetRequiredService<IAiChatStreamer>();
        var firstRedactor = firstScope.ServiceProvider.GetRequiredService<SensitiveTextRedactor>();
        var secondRedactor = secondScope.ServiceProvider.GetRequiredService<SensitiveTextRedactor>();
        var firstAliases = firstScope.ServiceProvider.GetRequiredService<ConversationAliasRegistry>();
        var secondAliases = secondScope.ServiceProvider.GetRequiredService<ConversationAliasRegistry>();
        var firstSettings = firstScope.ServiceProvider.GetRequiredService<AiSettingsService>();
        var secondSettings = secondScope.ServiceProvider.GetRequiredService<AiSettingsService>();
        var firstChatService = firstScope.ServiceProvider.GetRequiredService<AiChatService>();
        var secondChatService = secondScope.ServiceProvider.GetRequiredService<AiChatService>();
        var chatInterface = firstScope.ServiceProvider.GetRequiredService<IAiChatService>();
        var firstHistoryStore = firstScope.ServiceProvider.GetRequiredService<IAiHistoryStore>();
        var secondHistoryStore = secondScope.ServiceProvider.GetRequiredService<IAiHistoryStore>();
        var firstHistoryService =
            firstScope.ServiceProvider.GetRequiredService<IAiConversationHistoryService>();
        var secondHistoryService =
            secondScope.ServiceProvider.GetRequiredService<IAiConversationHistoryService>();

        Assert.IsInstanceOfType<OpenAiChatCompletionsClient>(firstChat);
        Assert.AreSame(firstChat, secondChat);
        Assert.AreSame(firstRedactor, secondRedactor);
        Assert.AreSame(firstAliases, secondAliases);
        Assert.AreSame(firstSettings, secondSettings);
        Assert.AreSame(firstChatService, secondChatService);
        Assert.AreSame(firstChatService, chatInterface);
        Assert.AreSame(firstHistoryStore, secondHistoryStore);
        Assert.AreSame(
            firstScope.ServiceProvider.GetRequiredService<SqliteHostStore>(),
            firstHistoryStore);
        Assert.AreSame(firstHistoryService, secondHistoryService);
        Assert.IsInstanceOfType<AiConversationHistoryService>(firstHistoryService);
        Assert.AreSame(
            firstAliases,
            firstScope.ServiceProvider.GetRequiredService<IConversationAliasRegistry>());
    }

    private sealed class StubSecretStore : ISecretStore
    {
        public ValueTask<bool> ExistsAsync(
            SecretReference reference,
            CancellationToken cancellationToken) =>
            ValueTask.FromResult(false);

        public ValueTask SaveAsync(
            SecretReference reference,
            SecretMaterial value,
            CancellationToken cancellationToken) =>
            ValueTask.CompletedTask;

        public ValueTask DeleteAsync(
            SecretReference reference,
            CancellationToken cancellationToken) =>
            ValueTask.CompletedTask;

        public ValueTask<SecretMaterial?> ResolveAsync(
            SecretReference reference,
            CancellationToken cancellationToken) =>
            ValueTask.FromResult<SecretMaterial?>(null);
    }
}
