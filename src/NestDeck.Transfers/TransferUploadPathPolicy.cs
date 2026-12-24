using NestDeck.Core.Files;

namespace NestDeck.Transfers;

internal static class TransferUploadPathPolicy
{
    public static string[] ParseRelativePath(string relativePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);
        if (relativePath.StartsWith('/') ||
            relativePath.IndexOf('\\') >= 0 ||
            relativePath.Any(char.IsControl))
        {
            throw new ArgumentException(
                "An upload path must be relative POSIX without backslashes.",
                nameof(relativePath));
        }

        var segments = relativePath.Split('/');
        foreach (var segment in segments)
        {
            if (segment is "." or "..")
            {
                throw new ArgumentException(
                    "An upload path cannot contain traversal segments.",
                    nameof(relativePath));
            }

            FilePathRules.ValidateLeafName(segment);
        }

        return segments;
    }

    public static string ResolveDestinationPath(
        string destinationDirectory,
        IReadOnlyList<string> segments)
    {
        var path = destinationDirectory;
        foreach (var segment in segments)
        {
            path = FilePathRules.Combine(path, segment, FilePathStyle.Posix);
        }

        return path;
    }

    public static string GetParentPath(IReadOnlyList<string> segments) =>
        string.Join('/', segments.Take(segments.Count - 1));
}
