using System.Text;

namespace NestDeck.Services.Sessions;

internal static class SshDockerLogSanitizer
{
    private const int MaximumBytes = 64 * 1024;

    internal static string Sanitize(
        string standardOutput,
        string standardError,
        out bool truncated)
    {
        var result = new StringBuilder(
            Math.Min(
                standardOutput.Length + standardError.Length,
                MaximumBytes));
        var byteCount = 0;
        var limitReached = false;

        AppendText(standardOutput);
        if (!limitReached && result.Length > 0 &&
            result[^1] != '\n' && standardError.Length > 0)
        {
            AppendCharacter('\n', size: 1);
        }

        if (!limitReached)
        {
            AppendText(standardError);
        }

        truncated = limitReached;
        return result.ToString();

        void AppendText(string text)
        {
            for (var index = 0; index < text.Length && !limitReached; index++)
            {
                var character = text[index];
                switch (character)
                {
                    case '\u001b':
                        index = SkipEscape(text, index + 1);
                        break;
                    case '\u009b':
                        index = SkipCsi(text, index + 1);
                        break;
                    case '\u009d':
                        index = SkipOsc(text, index + 1);
                        break;
                    case '\r':
                        if (index + 1 < text.Length &&
                            text[index + 1] == '\n')
                        {
                            index++;
                        }

                        AppendCharacter('\n', size: 1);
                        break;
                    case '\n':
                    case '\t':
                        AppendCharacter(character, size: 1);
                        break;
                    default:
                        if (char.IsHighSurrogate(character) &&
                            index + 1 < text.Length &&
                            char.IsLowSurrogate(text[index + 1]))
                        {
                            AppendCharacter(character, size: 4);
                            if (!limitReached)
                            {
                                AppendBuiltCharacter(text[++index]);
                            }

                            break;
                        }

                        if (!char.IsControl(character) &&
                            !char.IsSurrogate(character) &&
                            character is not (>= '\u0080' and <= '\u009f'))
                        {
                            AppendCharacter(
                                character,
                                size: character switch
                                {
                                    <= '\u007f' => 1,
                                    <= '\u07ff' => 2,
                                    _ => 3,
                                });
                        }

                        break;
                }
            }
        }

        void AppendCharacter(char character, int size)
        {
            if (byteCount + size > MaximumBytes)
            {
                limitReached = true;
                return;
            }

            result.Append(character);
            byteCount += size;
        }

        void AppendBuiltCharacter(char character)
        {
            result.Append(character);
        }
    }

    private static int SkipEscape(string text, int index)
    {
        if (index >= text.Length)
        {
            return text.Length - 1;
        }

        return text[index] switch
        {
            '[' => SkipCsi(text, index + 1),
            ']' => SkipOsc(text, index + 1),
            'P' or 'X' or '^' or '_' =>
                SkipStringTerminated(text, index + 1),
            _ => index,
        };
    }

    private static int SkipCsi(string text, int index)
    {
        for (var cursor = index; cursor < text.Length; cursor++)
        {
            if (text[cursor] is >= '\u0040' and <= '\u007e')
            {
                return cursor;
            }
        }

        return text.Length - 1;
    }

    private static int SkipOsc(string text, int index)
    {
        for (var cursor = index; cursor < text.Length; cursor++)
        {
            if (text[cursor] == '\a')
            {
                return cursor;
            }

            if (text[cursor] == '\u001b' &&
                cursor + 1 < text.Length &&
                text[cursor + 1] == '\\')
            {
                return cursor + 1;
            }
        }

        return text.Length - 1;
    }

    private static int SkipStringTerminated(string text, int index)
    {
        for (var cursor = index; cursor < text.Length; cursor++)
        {
            if (text[cursor] == '\u001b' &&
                cursor + 1 < text.Length &&
                text[cursor + 1] == '\\')
            {
                return cursor + 1;
            }
        }

        return text.Length - 1;
    }
}
