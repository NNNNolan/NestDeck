using NestDeck.Core.Files;

namespace NestDeck.Models.Sftp;

public sealed record SftpBreadcrumb(string Label, string Path);

public static class SftpPathRules
{
    public static string ResolveTyped(
        string typedPath,
        string currentPath,
        string homePath,
        FilePathStyle style)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(typedPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(homePath);
        if (typedPath.Any(char.IsControl) ||
            homePath.Any(char.IsControl) ||
            currentPath.Any(char.IsControl))
        {
            throw new ArgumentException(
                "The path contains control characters.",
                nameof(typedPath));
        }

        var typed = typedPath.Trim();
        var home = homePath;
        if (!IsAbsolute(home, style))
        {
            throw new ArgumentException(
                "The home path must be absolute.",
                nameof(homePath));
        }

        if (style == FilePathStyle.Posix)
        {
            var basePath = IsAbsolute(typed, style) ? typed : currentPath;
            if (!IsAbsolute(basePath, style))
            {
                throw new ArgumentException(
                    "The current path must be absolute.",
                    nameof(currentPath));
            }

            var expanded = ExpandHome(typed, home, style);
            var combined = IsAbsolute(expanded, style)
                ? expanded
                : basePath + "/" + expanded;
            return NormalizePosix(combined);
        }

        if (typed.Length == 2 && char.IsAsciiLetter(typed[0]) && typed[1] == ':')
        {
            typed += @"\";
        }

        var windowsBase = IsAbsolute(typed, style) ? typed : currentPath;
        if (!IsAbsolute(windowsBase, style))
        {
            throw new ArgumentException(
                "The current path must be absolute.",
                nameof(currentPath));
        }

        var windowsExpanded = ExpandHome(typed, home, style);
        try
        {
            return Path.TrimEndingDirectorySeparator(
                Path.GetFullPath(windowsExpanded, windowsBase));
        }
        catch (Exception exception) when (
            exception is ArgumentException or NotSupportedException)
        {
            throw new ArgumentException(
                "The path is invalid.",
                nameof(typedPath),
                exception);
        }
    }

    public static string? GetParent(string path, FilePathStyle style)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (style == FilePathStyle.Windows)
        {
            var trimmed = Path.TrimEndingDirectorySeparator(path);
            var parent = Path.GetDirectoryName(trimmed);
            return string.IsNullOrEmpty(parent) ? null : parent;
        }

        var normalized = path.Length > 1 ? path.TrimEnd('/') : path;
        if (normalized == "/")
        {
            return null;
        }

        var separator = normalized.LastIndexOf('/');
        return separator switch
        {
            < 0 => null,
            0 => "/",
            _ => normalized[..separator],
        };
    }

    public static IReadOnlyList<SftpBreadcrumb> GetBreadcrumbs(
        string path,
        FilePathStyle style)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return [];
        }

        if (style == FilePathStyle.Posix)
        {
            var items = new List<SftpBreadcrumb> { new("/", "/") };
            var current = string.Empty;
            foreach (var segment in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                current += "/" + segment;
                items.Add(new SftpBreadcrumb(segment, current));
            }

            return items;
        }

        var trimmed = Path.TrimEndingDirectorySeparator(path);
        var root = Path.GetPathRoot(trimmed);
        if (string.IsNullOrEmpty(root))
        {
            return [new SftpBreadcrumb(path, path)];
        }

        var windowsItems = new List<SftpBreadcrumb> { new(DisplayRoot(root), root) };
        var windowsPath = root;
        foreach (var segment in trimmed[root.Length..]
                     .Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries))
        {
            windowsPath = Path.Combine(windowsPath, segment);
            windowsItems.Add(new SftpBreadcrumb(segment, windowsPath));
        }

        return windowsItems;
    }

    public static string Combine(string directory, string name, FilePathStyle style)
    {
        if (style == FilePathStyle.Windows)
        {
            return FilePathRules.Combine(directory, name, style);
        }

        if (string.IsNullOrEmpty(name))
        {
            throw new ArgumentException("A file name is required.", nameof(name));
        }

        if (name is "." or ".." ||
            name.IndexOf('/') >= 0 ||
            name.Any(char.IsControl))
        {
            throw new ArgumentException(
                "Name must be a single POSIX path segment.",
                nameof(name));
        }

        if (string.IsNullOrEmpty(directory))
        {
            return name;
        }

        return directory.EndsWith('/')
            ? directory + name
            : directory + '/' + name;
    }

    public static bool IsAbsolute(string path, FilePathStyle style)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        return style == FilePathStyle.Posix
            ? path[0] == '/'
            : Path.IsPathFullyQualified(path);
    }

    private static string DisplayRoot(string root)
    {
        return root.EndsWith(Path.DirectorySeparatorChar)
            ? root
            : root + Path.DirectorySeparatorChar;
    }

    private static string ExpandHome(
        string path,
        string home,
        FilePathStyle style)
    {
        if (path == "~")
        {
            return home;
        }

        if (path.StartsWith("~/", StringComparison.Ordinal) ||
            (style == FilePathStyle.Windows &&
             path.StartsWith("~\\", StringComparison.Ordinal)))
        {
            return home + path[1..];
        }

        return path;
    }

    private static string NormalizePosix(string path)
    {
        var segments = new List<string>();
        foreach (var segment in path.Split(
                     '/',
                     StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment == ".")
            {
                continue;
            }

            if (segment == "..")
            {
                if (segments.Count > 0)
                {
                    segments.RemoveAt(segments.Count - 1);
                }

                continue;
            }

            segments.Add(segment);
        }

        return "/" + string.Join('/', segments);
    }
}
