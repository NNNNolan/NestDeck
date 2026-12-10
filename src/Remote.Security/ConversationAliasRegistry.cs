using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Remote.Core.Security;

namespace Remote.Security;

public sealed partial class ConversationAliasRegistry : IConversationAliasRegistry
{
    public const int MaximumEntitiesPerConversation = 1024;

    private readonly ConcurrentDictionary<string, ConversationState> _conversations =
        new(StringComparer.Ordinal);

    public string GetOrCreateAlias(string conversationId, ProtectedEntity entity)
    {
        ValidateConversationId(conversationId);
        ArgumentNullException.ThrowIfNull(entity);
        return GetState(conversationId).GetOrCreateAlias(entity);
    }

    public string ApplyAliases(string conversationId, string text)
    {
        ValidateConversationId(conversationId);
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length == 0)
        {
            return text;
        }

        var state = GetState(conversationId);
        CaptureKnownEntities(state, text);
        return state.Apply(text);
    }

    public IReadOnlyList<AliasAssignment> GetAssignments(string conversationId)
    {
        ValidateConversationId(conversationId);
        return _conversations.TryGetValue(conversationId, out var state)
            ? state.Snapshot()
            : Array.Empty<AliasAssignment>();
    }

    public bool RemoveConversation(string conversationId)
    {
        ValidateConversationId(conversationId);
        return _conversations.TryRemove(conversationId, out _);
    }

    private ConversationState GetState(string conversationId) =>
        _conversations.GetOrAdd(conversationId, static _ => new ConversationState());

    private static void CaptureKnownEntities(ConversationState state, string text)
    {
        foreach (Match match in EmailPattern().Matches(text))
        {
            state.GetOrCreateAlias(new ProtectedEntity(ProtectedEntityKind.Email, match.Value));
        }

        foreach (Match match in UrlPattern().Matches(text))
        {
            var candidate = match.Value.TrimEnd('.', ',', ';', ':', '!', '?', ')', ']', '}');
            if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri) ||
                string.IsNullOrWhiteSpace(uri.DnsSafeHost))
            {
                continue;
            }

            CaptureHost(state, uri.DnsSafeHost);
        }

        foreach (Match match in Ipv4Pattern().Matches(text))
        {
            if (IPAddress.TryParse(match.Value, out var address) &&
                address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
            {
                state.GetOrCreateAlias(new ProtectedEntity(ProtectedEntityKind.IpAddress, address.ToString()));
            }
        }

        foreach (Match match in Ipv6Pattern().Matches(text))
        {
            if (IPAddress.TryParse(match.Value, out var address) &&
                address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
            {
                state.GetOrCreateAlias(new ProtectedEntity(ProtectedEntityKind.IpAddress, address.ToString()));
            }
        }
    }

    private static void CaptureHost(ConversationState state, string host)
    {
        var normalized = host.Trim().TrimEnd('.');
        if (normalized.Length == 0)
        {
            return;
        }

        if (IPAddress.TryParse(normalized, out var address))
        {
            state.GetOrCreateAlias(new ProtectedEntity(ProtectedEntityKind.IpAddress, address.ToString()));
            return;
        }

        state.GetOrCreateAlias(new ProtectedEntity(ProtectedEntityKind.Domain, normalized));
    }

    private static void ValidateConversationId(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        if (value.Length > 200 || value.Any(char.IsControl))
        {
            throw new ArgumentException("Conversation id is invalid.", nameof(value));
        }
    }

    private static string GetPrefix(ProtectedEntityKind kind) => kind switch
    {
        ProtectedEntityKind.Host => "主机",
        ProtectedEntityKind.IpAddress => "IP",
        ProtectedEntityKind.Domain => "域名",
        ProtectedEntityKind.User => "用户",
        ProtectedEntityKind.Email => "邮箱",
        ProtectedEntityKind.Path => "路径",
        ProtectedEntityKind.BusinessId => "标识",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unsupported protected entity kind."),
    };

    private static StringComparison GetComparison(ProtectedEntityKind kind) => kind switch
    {
        ProtectedEntityKind.Host or
        ProtectedEntityKind.IpAddress or
        ProtectedEntityKind.Domain or
        ProtectedEntityKind.Email => StringComparison.OrdinalIgnoreCase,
        _ => StringComparison.Ordinal,
    };

    private static bool IsTokenCharacter(ProtectedEntityKind kind, char character) => kind switch
    {
        ProtectedEntityKind.IpAddress => char.IsAsciiHexDigit(character) || character is ':' or '.',
        ProtectedEntityKind.Path => char.IsLetterOrDigit(character) || character is '.' or '_' or '-',
        ProtectedEntityKind.BusinessId => char.IsLetterOrDigit(character) || character is '_' or '-',
        _ => char.IsLetterOrDigit(character) || character is '.' or '_' or '-' or '%' or '+',
    };

    private static string ReplaceToken(
        string text,
        string value,
        string replacement,
        ProtectedEntityKind kind)
    {
        var comparison = GetComparison(kind);
        var searchStart = 0;
        StringBuilder? builder = null;
        var copiedUntil = 0;

        while (searchStart <= text.Length - value.Length)
        {
            var index = text.IndexOf(value, searchStart, comparison);
            if (index < 0)
            {
                break;
            }

            var end = index + value.Length;
            var startsAtBoundary = index == 0 || !IsTokenCharacter(kind, text[index - 1]);
            var endsAtBoundary = end == text.Length || !IsTokenCharacter(kind, text[end]);
            if (!startsAtBoundary || !endsAtBoundary)
            {
                searchStart = index + 1;
                continue;
            }

            builder ??= new StringBuilder(text.Length);
            builder.Append(text, copiedUntil, index - copiedUntil);
            builder.Append(replacement);
            copiedUntil = end;
            searchStart = end;
        }

        if (builder is null)
        {
            return text;
        }

        builder.Append(text, copiedUntil, text.Length - copiedUntil);
        return builder.ToString();
    }

    [GeneratedRegex(
        @"(?<![\p{L}\p{N}._%+-])[\p{L}\p{N}._%+-]+@[\p{L}\p{N}-]+(?:\.[\p{L}\p{N}-]+)+(?![\p{L}\p{N}._%+-])",
        RegexOptions.CultureInvariant,
        1000)]
    private static partial Regex EmailPattern();

    [GeneratedRegex(@"\bhttps?://[^\s<>""'`]+", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, 1000)]
    private static partial Regex UrlPattern();

    [GeneratedRegex(@"(?<![\d.])(?:\d{1,3}\.){3}\d{1,3}(?![\d.])", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex Ipv4Pattern();

    [GeneratedRegex(
        @"(?<![0-9A-Fa-f:.])(?:[0-9A-Fa-f]*:){2,}[0-9A-Fa-f:.]*(?![0-9A-Fa-f:.])",
        RegexOptions.CultureInvariant,
        1000)]
    private static partial Regex Ipv6Pattern();

    private sealed class ConversationState
    {
        private readonly Lock _gate = new();
        private readonly Dictionary<EntityKey, int> _numbers = new(EntityKeyComparer.Instance);
        private readonly Dictionary<ProtectedEntityKind, int> _nextNumbers = [];
        private readonly List<AliasAssignment> _assignments = [];

        public string GetOrCreateAlias(ProtectedEntity entity)
        {
            var key = new EntityKey(entity.Kind, entity.Value);
            lock (_gate)
            {
                if (_numbers.TryGetValue(key, out var existing))
                {
                    return FormatAlias(entity.Kind, existing);
                }

                if (_assignments.Count >= MaximumEntitiesPerConversation)
                {
                    throw new InvalidOperationException("The conversation has too many protected entities.");
                }

                var number = _nextNumbers.GetValueOrDefault(entity.Kind) + 1;
                _nextNumbers[entity.Kind] = number;
                _numbers[key] = number;
                var alias = FormatAlias(entity.Kind, number);
                _assignments.Add(new AliasAssignment(entity, alias));
                return alias;
            }
        }

        public string Apply(string text)
        {
            AliasAssignment[] assignments;
            lock (_gate)
            {
                assignments = _assignments.ToArray();
            }

            if (assignments.Length == 0)
            {
                return text;
            }

            Array.Sort(assignments, static (left, right) =>
            {
                var byLength = right.Entity.Value.Length.CompareTo(left.Entity.Value.Length);
                return byLength != 0
                    ? byLength
                    : left.Entity.Kind.CompareTo(right.Entity.Kind);
            });

            foreach (var assignment in assignments)
            {
                text = ReplaceToken(
                    text,
                    assignment.Entity.Value,
                    assignment.Alias,
                    assignment.Entity.Kind);
            }

            return text;
        }

        public IReadOnlyList<AliasAssignment> Snapshot()
        {
            lock (_gate)
            {
                return _assignments.ToArray();
            }
        }

        private static string FormatAlias(ProtectedEntityKind kind, int number) =>
            $"[{GetPrefix(kind)}{number}]";
    }

    private readonly record struct EntityKey(ProtectedEntityKind Kind, string Value);

    private sealed class EntityKeyComparer : IEqualityComparer<EntityKey>
    {
        public static EntityKeyComparer Instance { get; } = new();

        public bool Equals(EntityKey left, EntityKey right) =>
            left.Kind == right.Kind &&
            string.Equals(left.Value, right.Value, GetComparison(left.Kind));

        public int GetHashCode(EntityKey key)
        {
            var comparer = GetComparison(key.Kind) == StringComparison.OrdinalIgnoreCase
                ? StringComparer.OrdinalIgnoreCase
                : StringComparer.Ordinal;
            return HashCode.Combine((int)key.Kind, comparer.GetHashCode(key.Value));
        }
    }
}
