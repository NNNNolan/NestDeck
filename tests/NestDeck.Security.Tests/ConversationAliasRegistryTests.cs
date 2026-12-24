using NestDeck.Core.Security;
using NestDeck.Security;

namespace NestDeck.Security.Tests;

[TestClass]
public sealed class ConversationAliasRegistryTests
{
    [TestMethod]
    public void Aliases_AreStableWithinConversationAndIsolatedAcrossConversations()
    {
        var registry = new ConversationAliasRegistry();
        var host = new ProtectedEntity(ProtectedEntityKind.Host, "server.internal");

        var alias = registry.GetOrCreateAlias("conversation-a", host);
        StringAssert.StartsWith(alias, "REMOTE_");
        Assert.AreEqual(
            alias,
            registry.GetOrCreateAlias(
                "conversation-a",
                new ProtectedEntity(ProtectedEntityKind.Host, "SERVER.INTERNAL")));
        Assert.AreNotEqual(
            alias,
            registry.GetOrCreateAlias(
                "conversation-a",
                new ProtectedEntity(ProtectedEntityKind.Host, "database.internal")));
        Assert.AreNotEqual(alias, registry.GetOrCreateAlias("conversation-b", host));
    }

    [TestMethod]
    public void UserAliases_KeepCaseSensitiveAccountIdentity()
    {
        var registry = new ConversationAliasRegistry();

        var lower = registry.GetOrCreateAlias(
            "conversation",
            new ProtectedEntity(ProtectedEntityKind.User, "alice"));
        var upper = registry.GetOrCreateAlias(
            "conversation",
            new ProtectedEntity(ProtectedEntityKind.User, "Alice"));

        Assert.AreNotEqual(lower, upper);
    }

    [TestMethod]
    public void ApplyAliases_ReplacesKnownEntitiesWithoutMatchingLargerTokens()
    {
        var registry = new ConversationAliasRegistry();
        var host = registry.GetOrCreateAlias(
            "conversation",
            new ProtectedEntity(ProtectedEntityKind.Host, "server.internal"));
        var user = registry.GetOrCreateAlias(
            "conversation",
            new ProtectedEntity(ProtectedEntityKind.User, "alice"));
        var path = registry.GetOrCreateAlias(
            "conversation",
            new ProtectedEntity(ProtectedEntityKind.Path, "/home/alice"));

        var result = registry.ApplyAliases(
            "conversation",
            "ssh alice at server.internal, path /home/alice/notes; alice2 stays");

        Assert.AreEqual(
            $"ssh {user} at {host}, path {path}/notes; alice2 stays",
            result);
    }

    [TestMethod]
    public void ApplyAliases_CapturesFormattedNetworkIdentifiers()
    {
        var registry = new ConversationAliasRegistry();

        var result = registry.ApplyAliases(
            "conversation",
            "connect 10.2.3.4:22 through https://edge.example.com/status");

        var aliases = registry.GetAssignments("conversation").ToDictionary(item => item.Entity.Value, item => item.Alias);
        Assert.AreEqual(
            $"connect {aliases["10.2.3.4"]}:22 through https://{aliases["edge.example.com"]}/status",
            result);
    }

    [TestMethod]
    public void ModelAliases_AreNotResolvedBackToKnownValues()
    {
        var registry = new ConversationAliasRegistry();
        registry.GetOrCreateAlias(
            "conversation",
            new ProtectedEntity(ProtectedEntityKind.Host, "server.internal"));

        Assert.AreEqual(
            "target [主机1]",
            registry.ApplyAliases("conversation", "target [主机1]"));
    }

    [TestMethod]
    public void RemoveConversation_DropsOnlyThatConversationsMapping()
    {
        var registry = new ConversationAliasRegistry();
        var host = new ProtectedEntity(ProtectedEntityKind.Host, "server.internal");
        var first = registry.GetOrCreateAlias("conversation-a", host);
        var second = registry.GetOrCreateAlias("conversation-b", host);

        Assert.IsTrue(registry.RemoveConversation("conversation-a"));
        Assert.IsFalse(registry.RemoveConversation("conversation-a"));

        Assert.AreNotEqual(first, registry.GetOrCreateAlias("conversation-a", host));
        Assert.AreEqual(second, registry.GetOrCreateAlias("conversation-b", host));
    }
}
