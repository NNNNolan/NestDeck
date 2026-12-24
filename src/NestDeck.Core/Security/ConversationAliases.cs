namespace NestDeck.Core.Security;

public enum ProtectedEntityKind
{
    Host,
    IpAddress,
    Domain,
    User,
    Email,
    Path,
    BusinessId,
}

public sealed record ProtectedEntity
{
    public const int MaximumValueLength = 4096;

    public ProtectedEntity(ProtectedEntityKind kind, string value)
    {
        if (!Enum.IsDefined(kind))
        {
            throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unsupported protected entity kind.");
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        if (value.Length > MaximumValueLength || value.Any(char.IsControl))
        {
            throw new ArgumentException("Protected entity value is invalid.", nameof(value));
        }

        Kind = kind;
        Value = value;
    }

    public ProtectedEntityKind Kind { get; }

    public string Value { get; }
}

public sealed record AliasAssignment(ProtectedEntity Entity, string Alias);

public interface IConversationAliasRegistry
{
    string GetOrCreateAlias(string conversationId, ProtectedEntity entity);

    string ApplyAliases(string conversationId, string text);

    IReadOnlyList<AliasAssignment> GetAssignments(string conversationId);

    bool RemoveConversation(string conversationId);
}
