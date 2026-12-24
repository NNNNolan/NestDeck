namespace NestDeck.Core.Files;

public static class FilePathRules
{
    public static string GetFileName(string path, FilePathStyle style)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var separator = style == FilePathStyle.Windows ? '\\' : '/';
        var index = path.LastIndexOf(separator);
        return index >= 0 ? path[(index + 1)..] : path;
    }

    public static string GetDirectoryName(string path, FilePathStyle style)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var separator = style == FilePathStyle.Windows ? '\\' : '/';
        var index = path.LastIndexOf(separator);
        return index switch
        {
            < 0 => string.Empty,
            0 => path[..1],
            _ => path[..index],
        };
    }

    public static string Combine(string directory, string name, FilePathStyle style)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ValidateLeafName(name);
        if (string.IsNullOrEmpty(directory))
        {
            return name;
        }

        var separator = style == FilePathStyle.Windows ? '\\' : '/';
        return directory.EndsWith(separator) ? directory + name : directory + separator + name;
    }

    public static void ValidateLeafName(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (name is "." or ".." || name.IndexOfAny(['/', '\\', '\0']) >= 0 || name.Any(char.IsControl))
        {
            throw new ArgumentException("Name must be a single path segment.", nameof(name));
        }
    }
}
