namespace NestDeck.Importers;

internal static class ImportKeyPath
{
    // Relative OpenSSH identities use the user's home; other formats need a known absolute path.
    public static bool TryNormalize(string value, bool relativeToHome, out string? path)
    {
        path = null;
        var candidate = value.Trim();
        if (candidate.Length == 0 ||
            candidate.Any(char.IsControl) ||
            candidate.Contains("PRIVATE KEY-----", StringComparison.OrdinalIgnoreCase) ||
            candidate.Contains("${", StringComparison.Ordinal) ||
            candidate.StartsWith("\\\\", StringComparison.Ordinal) ||
            candidate.StartsWith("//", StringComparison.Ordinal))
        {
            return false;
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (candidate == "~" || candidate.StartsWith("~/", StringComparison.Ordinal) ||
            candidate.StartsWith("~\\", StringComparison.Ordinal))
        {
            if (home.Length == 0)
            {
                return false;
            }

            candidate = home + candidate[1..];
        }
        else if (candidate.StartsWith('~'))
        {
            return false;
        }

        if (OperatingSystem.IsWindows())
        {
            if (candidate.StartsWith('/') || candidate.StartsWith('\\') ||
                candidate.IndexOfAny(['*', '?', '"', '<', '>', '|']) >= 0 ||
                candidate.Length > 2 && candidate.IndexOf(':', 2) >= 0)
            {
                return false;
            }

            if (candidate.Length >= 2 && candidate[1] == ':' && !Path.IsPathFullyQualified(candidate))
            {
                return false;
            }
        }
        else if (candidate.Contains('\\') ||
                 candidate.Length >= 2 && candidate[1] == ':' ||
                 candidate.Length >= 4 && candidate[0] == '/' && char.IsAsciiLetter(candidate[1]) &&
                 candidate[2] == ':' && candidate[3] == '/')
        {
            return false;
        }

        if (!Path.IsPathFullyQualified(candidate))
        {
            if (!relativeToHome || home.Length == 0)
            {
                return false;
            }

            candidate = Path.Combine(home, candidate);
        }

        try
        {
            path = Path.GetFullPath(candidate);
            return true;
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }
}
