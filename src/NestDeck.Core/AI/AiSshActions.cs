using System.Text;

namespace NestDeck.Core.AI;

public enum AiSshActionKind
{
    ServerStatus,
    ListDirectory,
    CreateDirectory,
    RestartContainer,
    RunShellCommand,
}

public sealed record AiSshActionTool(
    AiSshActionKind Kind,
    string Target,
    bool RequiresWorkingDirectory = false)
{
    public bool AcceptsWorkingDirectory(string? directory) => RequiresWorkingDirectory
        ? Kind == AiSshActionKind.RunShellCommand && ShellCommandPolicy.IsSafeWorkingDirectory(directory)
        : directory is null;
}

public sealed record AiSshActionCall(
    AiSshActionKind Kind,
    string Target,
    string? Name = null,
    string? Command = null,
    int? TimeoutSeconds = null,
    string? Purpose = null,
    string? WorkingDirectory = null);

public sealed record AiSshChatTurn(
    string Text,
    IReadOnlyList<AiSshActionCall> Calls,
    bool ToolsUnsupported = false);

public interface IAiSshActionChatClient
{
    Task<AiSshChatTurn> CompleteSshTurnAsync(
        AiRequest request,
        IReadOnlyList<AiSshActionTool> tools,
        CancellationToken cancellationToken);
}

public static class ShellCommandPolicy
{
    public const int MaximumCommandCharacters = 4096;
    public const int MaximumPurposeCharacters = 200;
    public const int MinimumTimeoutSeconds = 1;
    public const int MaximumTimeoutSeconds = 300;
    public const int DefaultTimeoutSeconds = 30;

    public static bool TryValidateCommand(string? command, out string? error)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            error = "The command is empty.";
            return false;
        }

        if (command.Length > MaximumCommandCharacters)
        {
            error = "The command is too long.";
            return false;
        }

        if (command.Any(static character =>
                character is '\r' or '\n' ||
                char.IsControl(character) ||
                char.GetUnicodeCategory(character) ==
                    System.Globalization.UnicodeCategory.Format))
        {
            error = "The command contains a line break or control character.";
            return false;
        }

        error = null;
        return true;
    }

    public static bool TryValidatePurpose(string? purpose, out string? error)
    {
        if (string.IsNullOrWhiteSpace(purpose) ||
            purpose.Length > MaximumPurposeCharacters ||
            purpose.Any(static character =>
                char.IsControl(character) ||
                char.GetUnicodeCategory(character) ==
                    System.Globalization.UnicodeCategory.Format))
        {
            error = "The command purpose is invalid.";
            return false;
        }

        error = null;
        return true;
    }

    public static bool TryValidateTimeout(int? seconds, out string? error)
    {
        if (seconds is not { } value ||
            value is < MinimumTimeoutSeconds or > MaximumTimeoutSeconds)
        {
            error = "The command timeout is outside the supported range.";
            return false;
        }

        error = null;
        return true;
    }

    public static bool IsSafeWorkingDirectory(string? directory) =>
        directory is { Length: > 0 and <= 4096 } &&
        directory[0] == '/' &&
        !directory.Any(static character =>
            char.IsControl(character) ||
            char.GetUnicodeCategory(character) ==
                System.Globalization.UnicodeCategory.Format) &&
        !directory.Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Contains("..", StringComparer.Ordinal);

    public static string NormalizeForFingerprint(string value) =>
        value.Trim().ReplaceLineEndings("\n");

    public static string CleanOutput(string? value, int maximumCharacters)
    {
        if (string.IsNullOrEmpty(value) || maximumCharacters <= 0)
        {
            return string.Empty;
        }

        var output = new StringBuilder(Math.Min(value.Length, maximumCharacters));
        for (var index = 0; index < value.Length && output.Length < maximumCharacters; index++)
        {
            var character = value[index];
            if (character == '\u001b')
            {
                index = SkipEscape(value, index + 1);
                continue;
            }

            if (character is '\r')
            {
                if (index + 1 < value.Length && value[index + 1] == '\n')
                {
                    continue;
                }

                output.Append('\n');
                continue;
            }

            if (character == '\t')
            {
                output.Append("    ");
                continue;
            }

            if (character == '\n' ||
                !char.IsControl(character) &&
                char.GetUnicodeCategory(character) !=
                    System.Globalization.UnicodeCategory.Format)
            {
                output.Append(character);
            }
        }

        return output.ToString().Trim();
    }

    private static int SkipEscape(string value, int index)
    {
        if (index >= value.Length)
        {
            return value.Length;
        }

        return value[index] switch
        {
            '[' => SkipControlSequence(value, index + 1),
            ']' => SkipOperatingSystemCommand(value, index + 1),
            _ => index,
        };
    }

    private static int SkipControlSequence(string value, int index)
    {
        while (index < value.Length)
        {
            var character = value[index];
            if (character is >= '\u0040' and <= '\u007e')
            {
                return index;
            }

            index++;
        }

        return value.Length - 1;
    }

    private static int SkipOperatingSystemCommand(string value, int index)
    {
        while (index < value.Length)
        {
            if (value[index] == '\a')
            {
                return index;
            }

            if (value[index] == '\u001b' &&
                index + 1 < value.Length &&
                value[index + 1] == '\\')
            {
                return index + 1;
            }

            index++;
        }

        return value.Length - 1;
    }
}
