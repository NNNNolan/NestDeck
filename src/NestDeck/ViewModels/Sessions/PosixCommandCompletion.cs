using System.Text;
using NestDeck.Ssh.Completion;

namespace NestDeck.ViewModels.Sessions;

internal static class PosixCommandCompletion
{
    internal static IReadOnlyList<PosixCompletionCandidate> GetCandidates(
        string draft,
        IReadOnlyList<string> history,
        bool excludePathArguments = true)
    {
        ArgumentNullException.ThrowIfNull(draft);
        ArgumentNullException.ThrowIfNull(history);
        if (!draft.All(IsSimpleInputCharacter) ||
            (excludePathArguments && TryGetPathArgument(draft, out _, out _)))
        {
            return [];
        }

        var candidates = new List<PosixCompletionCandidate>();
        foreach (var entry in history)
        {
            if (entry.Length > draft.Length && entry.StartsWith(draft, StringComparison.Ordinal))
            {
                candidates.Add(new(entry[draft.Length..], entry, string.Empty,
                    PosixCompletionKind.Command, string.Empty));
            }
        }

        var boundary = draft.LastIndexOf(' ') + 1;
        var prefix = draft[boundary..];
        foreach (var candidate in GetCatalogCandidates(draft[..boundary], prefix))
        {
            if (candidate.InsertText.Length > prefix.Length)
            {
                candidates.Add(candidate with { InsertText = candidate.InsertText[prefix.Length..] });
            }
        }

        return candidates.DistinctBy(candidate => candidate.InsertText).Take(8).ToArray();
    }

    internal static IReadOnlyList<PosixCompletionCandidate> GetChildren(
        string draft,
        PosixCompletionCandidate parent)
    {
        ArgumentNullException.ThrowIfNull(draft);
        ArgumentNullException.ThrowIfNull(parent);
        var completedText = draft + parent.InsertText;
        if (parent.Kind is PosixCompletionKind.Path or PosixCompletionKind.OptionValue)
        {
            return [];
        }

        var words = completedText.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0 || (parent.Kind == PosixCompletionKind.Command && words.Length != 1))
        {
            return [];
        }

        var (command, subcommand) = GetCatalogContext(words);
        IEnumerable<PosixCompletionCandidate> children;
        var separator = " ";
        if (parent.Kind == PosixCompletionKind.Option)
        {
            var option = words[^1];
            children = PosixCompletionCatalog.GetOptionValues(command, option, "", subcommand);
            if (option.StartsWith("--", StringComparison.Ordinal))
            {
                separator = "=";
            }
        }
        else
        {
            children = PosixCompletionCatalog.GetOptions(command, "", subcommand);
            if (subcommand is null)
            {
                children = PosixCompletionCatalog.GetSubcommands(command, "").Concat(children);
            }
        }

        // Even on a nested page Tab appends to the real prompt, which still contains the original draft.
        var suffix = parent.InsertText + separator;
        return children.Select(child => child with { InsertText = suffix + child.InsertText }).ToArray();
    }

    internal static bool IsHistoryDraft(string draft)
    {
        ArgumentNullException.ThrowIfNull(draft);
        if (!draft.All(IsSimpleInputCharacter))
        {
            return false;
        }

        var words = draft.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var preceding = string.Empty;
        foreach (var word in words)
        {
            if (!GetCatalogCandidates(preceding, word).Any(candidate => candidate.InsertText == word))
            {
                return false;
            }

            preceding += word + " ";
        }

        return words.Length != 0;
    }

    internal static bool TryGetPathArgument(string draft, out string prefix, out bool directoriesOnly)
    {
        ArgumentNullException.ThrowIfNull(draft);
        prefix = string.Empty;
        directoriesOnly = false;
        if (!draft.Contains(' '))
        {
            return false;
        }

        var words = ReadPathArguments(draft, out prefix);
        var index = words is ["sudo", ..] ? 1 : 0;
        if (index >= words.Count || (prefix.StartsWith('-') && !words.Contains("--")))
        {
            return false;
        }

        var command = words[index];
        if (command is "cd" or "pushd" or "mkdir" or "rmdir")
        {
            directoriesOnly = true;
            return command is "mkdir" or "rmdir" || words.Skip(index + 1).All(word => word.StartsWith('-'));
        }

        return command switch
        {
            "chmod" or "chown" or "chgrp" or "grep" or "rg" =>
                words.Skip(index + 1).Any(word => !word.StartsWith('-')),
            "ls" or "tree" or "du" or "find" or
            "cp" or "mv" or "rm" or "ln" or "touch" or "file" or "stat" or "diff" or "realpath" or "readlink" or
            "cat" or "less" or "more" or "head" or "tail" or "wc" or "sort" or "uniq" or "tee" or
            "vi" or "vim" or "nvim" or "nano" or "view" or "emacs" or "source" or "." => true,
            _ => false,
        };
    }

    internal static string EscapePathSuffix(string suffix) =>
        suffix.All(character => IsSimpleInputCharacter(character) && character is not (' ' or '~'))
            ? suffix
            : "'" + suffix.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    internal static bool IsSimpleInputCharacter(char character) =>
        char.IsAsciiLetterOrDigit(character) || character is ' ' or '-' or '_' or '=' or '.' or '/' or '~';

    private static IReadOnlyList<PosixCompletionCandidate> GetCatalogCandidates(string preceding, string prefix)
    {
        var words = preceding.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0)
        {
            return PosixCompletionCatalog.GetCommands(prefix);
        }

        var (command, subcommand) = GetCatalogContext(words);
        var equals = prefix.IndexOf('=');
        if (equals >= 0 && prefix.StartsWith('-'))
        {
            var name = prefix[..equals];
            return PosixCompletionCatalog.GetOptionValues(command, name, prefix[(equals + 1)..], subcommand)
                .Select(candidate => candidate with { InsertText = name + "=" + candidate.InsertText })
                .ToArray();
        }

        if (prefix.StartsWith('-'))
        {
            return PosixCompletionCatalog.GetOptions(command, prefix, subcommand);
        }

        return subcommand is null ? PosixCompletionCatalog.GetSubcommands(command, prefix) : [];
    }

    private static (string Command, string? Subcommand) GetCatalogContext(string[] words)
    {
        var isCompose = words is ["docker", "compose", ..];
        var command = isCompose ? "docker-compose" : words[0];
        var index = isCompose ? 2 : 1;
        var token = words.Length > index ? words[index] : null;
        var subcommand = token is not null && !token.StartsWith('-') &&
            PosixCompletionCatalog.GetSubcommands(command, token).Any(candidate => candidate.InsertText == token)
                ? token
                : null;
        return (command, subcommand);
    }

    // Decode only the single-quoted suffixes emitted by EscapePathSuffix, including embedded apostrophes.
    private static List<string> ReadPathArguments(string draft, out string prefix)
    {
        var words = new List<string>();
        var word = new StringBuilder();
        for (var i = 0; i < draft.Length; i++)
        {
            if (draft[i] == '\'')
            {
                var end = draft.IndexOf('\'', i + 1);
                if (end < 0)
                {
                    prefix = string.Empty;
                    return [];
                }

                word.Append(draft, i + 1, end - i - 1);
                i = end;
            }
            else if (draft[i] == '\\' && i + 1 < draft.Length && draft[i + 1] == '\'')
            {
                word.Append(draft[++i]);
            }
            else if (draft[i] == ' ')
            {
                if (word.Length > 0)
                {
                    words.Add(word.ToString());
                    word.Clear();
                }
            }
            else
            {
                word.Append(draft[i]);
            }
        }

        prefix = word.ToString();
        return words;
    }
}
