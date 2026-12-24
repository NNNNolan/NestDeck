using System.Text.RegularExpressions;
using NestDeck.Core.AI;

namespace NestDeck.Services.Ai;

public sealed partial class AiChatService
{
    [GeneratedRegex(@"REMOTE_[0-9a-f]{32}", RegexOptions.CultureInvariant)]
    private static partial Regex AliasPattern();

    [GeneratedRegex(@"\\?\[(?:用户|主机|域名|路径|邮箱|标识|IP)\d+\\?\]|REMOTE_[0-9a-fA-F]{8,}", RegexOptions.CultureInvariant)]
    private static partial Regex UnresolvedAliasPattern();

    private Dictionary<string, string> RequestReplacements(AiRequest request)
    {
        var sent = request.Messages.SelectMany(message => AliasPattern().Matches(message.Content))
            .Select(match => match.Value).ToHashSet(StringComparer.Ordinal);
        return _aliases.GetAssignments(request.ConversationId)
            .Where(entry => sent.Contains(entry.Alias))
            .ToDictionary(entry => entry.Alias, entry => entry.Entity.Value, StringComparer.Ordinal);
    }

    private static string RestoreText(
        string text,
        Dictionary<string, string> replacements,
        bool shell = false,
        bool partial = false)
    {
        if (partial && replacements.Count > 0)
        {
            var start = Math.Max(0, text.Length - replacements.Keys.First().Length + 1);
            for (var index = start; index < text.Length; index++)
            {
                if (text[index] != 'R')
                {
                    continue;
                }

                var tail = text[index..];
                if (replacements.Keys.Any(alias => alias.StartsWith(tail, StringComparison.Ordinal)))
                {
                    text = text[..index];
                    break;
                }
            }
        }

        var length = text.Length;
        var restored = AliasPattern().Replace(text, match =>
        {
            if (!replacements.TryGetValue(match.Value, out var value))
            {
                return match.Value;
            }

            if (shell && value.Any(character => !char.IsLetterOrDigit(character) &&
                character is not ('_' or '-' or '.' or '/' or ':' or '@' or '+')))
            {
                throw Blocked();
            }

            length += value.Length - match.Length;
            if (length > MaximumResponseCharacters)
            {
                throw InvalidResponse();
            }

            return value;
        });
        if (shell && UnresolvedAliasPattern().IsMatch(restored))
        {
            throw InvalidResponse();
        }

        return restored;
    }

    private AiSshChatTurn RestoreTurn(AiRequest request, AiSshChatTurn turn)
    {
        var replacements = RequestReplacements(request);
        string? Restore(string? value, bool shell = false) =>
            value is null ? null : RestoreText(value, replacements, shell);

        var calls = turn.Calls.Select(call => call with
        {
            Name = Restore(call.Name, shell: true),
            Command = Restore(call.Command, shell: true),
            WorkingDirectory = Restore(call.WorkingDirectory, shell: true),
            Purpose = Restore(call.Purpose),
        }).ToArray();
        foreach (var call in calls)
        {
            if (call.Name is { } name && (name.Length > 255 || name is "." or ".." || name.Contains('/')) ||
                call.Kind == AiSshActionKind.RunShellCommand &&
                (!ShellCommandPolicy.TryValidateCommand(call.Command, out _) ||
                 !ShellCommandPolicy.TryValidatePurpose(call.Purpose, out _) ||
                 !ShellCommandPolicy.TryValidateTimeout(call.TimeoutSeconds, out _)))
            {
                throw InvalidResponse();
            }
        }

        return turn with { Text = RestoreText(turn.Text, replacements), Calls = calls };
    }
}
