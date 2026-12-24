namespace NestDeck.Core.Files;

public static class PosixPermissionRules
{
    public const int ValidMask = 0x0FFF;

    public static void Validate(UnixFileMode mode)
    {
        if (((int)mode & ~ValidMask) != 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(mode),
                "POSIX permissions must fit in twelve bits.");
        }
    }

    public static int ToOctalDigits(UnixFileMode mode)
    {
        Validate(mode);
        var bits = (int)mode & ValidMask;
        return ((bits >> 9) & 7) * 1000 +
            ((bits >> 6) & 7) * 100 +
            ((bits >> 3) & 7) * 10 +
            (bits & 7);
    }
}
