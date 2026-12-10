using Remote.Core.Security;
using Remote.Security;

namespace Remote.Security.Tests;

[TestClass]
public sealed class ConversationAliasRegistryTests
{
    [TestMethod]
    public void Aliases_AreStableWithinConversationAndIsolatedAcrossConversations()
    {
        var registry = new ConversationAliasRegistry();
        var host = new ProtectedEntity(ProtectedEntityKind.Host, "server.internal");

        Assert.AreEqual("[主机1]", registry.GetOrCreateAlias("conversation-a", host));
        Assert.AreEqual(
            "[主机1]",
            registry.GetOrCreateAlias(
                "conversation-a",
                new ProtectedEntity(ProtectedEntityKind.Host, "SERVER.INTERNAL")));
        Assert.AreEqual(
            "[主机2]",
            registry.GetOrCreateAlias(
                "conversation-a",
                new ProtectedEntity(ProtectedEntityKind.Host, "database.internal")));
        Assert.AreEqual("[主机1]", registry.GetOrCreateAlias("conversation-b", host));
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

        Assert.AreEqual("[用户1]", lower);
        Assert.AreEqual("[用户2]", upper);
    }

    [TestMethod]
    public void ApplyAliases_ReplacesKnownEntitiesWithoutMatchingLargerTokens()
    {
        var registry = new ConversationAliasRegistry();
        registry.GetOrCreateAlias(
            "conversation",
            new ProtectedEntity(ProtectedEntityKind.Host, "server.internal"));
        registry.GetOrCreateAlias(
            "conversation",
            new ProtectedEntity(ProtectedEntityKind.User, "alice"));
        registry.GetOrCreateAlias(
            "conversation",
            new ProtectedEntity(ProtectedEntityKind.Path, "/home/alice"));

        var result = registry.ApplyAliases(
            "conversation",
            "ssh alice at server.internal, path /home/alice/notes; alice2 stays");

        Assert.AreEqual(
            "ssh [用户1] at [主机1], path [路径1]/notes; alice2 stays",
            result);
    }

    [TestMethod]
    public void ApplyAliases_CapturesFormattedNetworkIdentifiers()
    {
        var registry = new ConversationAliasRegistry();

        var result = registry.ApplyAliases(
            "conversation",
            "connect 10.2.3.4 through https://edge.example.com/status");

        Assert.AreEqual(
            "connect [IP1] through https://[域名1]/status",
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
        registry.GetOrCreateAlias("conversation-a", host);
        registry.GetOrCreateAlias("conversation-b", host);

        Assert.IsTrue(registry.RemoveConversation("conversation-a"));
        Assert.IsFalse(registry.RemoveConversation("conversation-a"));

        Assert.AreEqual("[主机1]", registry.GetOrCreateAlias("conversation-a", host));
        Assert.AreEqual("[主机1]", registry.GetOrCreateAlias("conversation-b", host));
    }
}
