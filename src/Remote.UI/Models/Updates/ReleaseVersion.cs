using System.Globalization;

namespace Remote.UI.Models.Updates;

internal readonly struct ReleaseVersion : IComparable<ReleaseVersion>, IEquatable<ReleaseVersion>
{
    public ReleaseVersion(int major, int minor, int patch, string? prerelease = null)
    {
        Major = major;
        Minor = minor;
        Patch = patch;
        Prerelease = string.IsNullOrEmpty(prerelease) ? null : prerelease;
    }

    public int Major { get; }

    public int Minor { get; }

    public int Patch { get; }

    public string? Prerelease { get; }

    public static ReleaseVersion Parse(string value)
    {
        if (!TryParse(value, out var version))
        {
            throw new FormatException($"Invalid release version '{value}'.");
        }

        return version;
    }

    public static bool TryParse(string? value, out ReleaseVersion version)
    {
        version = default;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var text = value.Trim();
        if (text[0] is 'v' or 'V')
        {
            if (text.Length == 1)
            {
                return false;
            }

            text = text[1..];
        }

        var buildIndex = text.IndexOf('+');
        if (buildIndex >= 0)
        {
            if (!IsValidIdentifiers(text[(buildIndex + 1)..], allowNumericLeadingZero: true))
            {
                return false;
            }

            text = text[..buildIndex];
        }

        string? prerelease = null;
        var prereleaseIndex = text.IndexOf('-');
        if (prereleaseIndex >= 0)
        {
            prerelease = text[(prereleaseIndex + 1)..];
            if (!IsValidIdentifiers(prerelease, allowNumericLeadingZero: false))
            {
                return false;
            }

            text = text[..prereleaseIndex];
        }

        var parts = text.Split('.');
        if (parts.Length != 3 ||
            !TryParseCore(parts[0], out var major) ||
            !TryParseCore(parts[1], out var minor) ||
            !TryParseCore(parts[2], out var patch))
        {
            return false;
        }

        version = new ReleaseVersion(major, minor, patch, prerelease);
        return true;
    }

    public int CompareTo(ReleaseVersion other)
    {
        var comparison = Major.CompareTo(other.Major);
        if (comparison != 0)
        {
            return comparison;
        }

        comparison = Minor.CompareTo(other.Minor);
        if (comparison != 0)
        {
            return comparison;
        }

        comparison = Patch.CompareTo(other.Patch);
        return comparison != 0 ? comparison : ComparePrerelease(Prerelease, other.Prerelease);
    }

    public bool Equals(ReleaseVersion other)
    {
        return Major == other.Major &&
               Minor == other.Minor &&
               Patch == other.Patch &&
               string.Equals(Prerelease, other.Prerelease, StringComparison.Ordinal);
    }

    public override bool Equals(object? obj) => obj is ReleaseVersion other && Equals(other);

    public override int GetHashCode() => HashCode.Combine(Major, Minor, Patch, Prerelease);

    public override string ToString()
    {
        return Prerelease is null
            ? $"{Major}.{Minor}.{Patch}"
            : $"{Major}.{Minor}.{Patch}-{Prerelease}";
    }

    private static bool TryParseCore(string text, out int value)
    {
        value = 0;
        if (text.Length == 0 || (text.Length > 1 && text[0] == '0'))
        {
            return false;
        }

        foreach (var character in text)
        {
            if (character is < '0' or > '9')
            {
                return false;
            }
        }

        return int.TryParse(
            text,
            NumberStyles.None,
            CultureInfo.InvariantCulture,
            out value);
    }

    private static bool IsValidIdentifiers(string value, bool allowNumericLeadingZero)
    {
        if (value.Length == 0)
        {
            return false;
        }

        foreach (var identifier in value.Split('.'))
        {
            if (identifier.Length == 0)
            {
                return false;
            }

            var numeric = true;
            foreach (var character in identifier)
            {
                if (character is >= '0' and <= '9')
                {
                    continue;
                }

                numeric = false;
                if (character is not ((>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or '-'))
                {
                    return false;
                }
            }

            if (numeric && !allowNumericLeadingZero && identifier.Length > 1 && identifier[0] == '0')
            {
                return false;
            }
        }

        return true;
    }

    private static int ComparePrerelease(string? left, string? right)
    {
        if (left is null)
        {
            return right is null ? 0 : 1;
        }

        if (right is null)
        {
            return -1;
        }

        var leftIdentifiers = left.Split('.');
        var rightIdentifiers = right.Split('.');
        var sharedLength = Math.Min(leftIdentifiers.Length, rightIdentifiers.Length);
        for (var index = 0; index < sharedLength; index++)
        {
            var leftIdentifier = leftIdentifiers[index];
            var rightIdentifier = rightIdentifiers[index];
            var leftNumeric = IsNumeric(leftIdentifier);
            var rightNumeric = IsNumeric(rightIdentifier);
            int comparison;
            if (leftNumeric && rightNumeric)
            {
                comparison = leftIdentifier.Length != rightIdentifier.Length
                    ? leftIdentifier.Length.CompareTo(rightIdentifier.Length)
                    : string.CompareOrdinal(leftIdentifier, rightIdentifier);
            }
            else if (leftNumeric)
            {
                comparison = -1;
            }
            else if (rightNumeric)
            {
                comparison = 1;
            }
            else
            {
                comparison = string.CompareOrdinal(leftIdentifier, rightIdentifier);
            }

            if (comparison != 0)
            {
                return Math.Sign(comparison);
            }
        }

        return leftIdentifiers.Length.CompareTo(rightIdentifiers.Length);
    }

    private static bool IsNumeric(string value)
    {
        foreach (var character in value)
        {
            if (character is < '0' or > '9')
            {
                return false;
            }
        }

        return true;
    }
}
