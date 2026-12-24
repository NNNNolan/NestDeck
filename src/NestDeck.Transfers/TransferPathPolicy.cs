using NestDeck.Core.Files;

namespace NestDeck.Transfers;

internal static class TransferPathPolicy
{
    private static readonly HashSet<string> WindowsDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON",
        "PRN",
        "AUX",
        "NUL",
        "CLOCK$",
        "CONIN$",
        "CONOUT$",
        "COM1",
        "COM2",
        "COM3",
        "COM4",
        "COM5",
        "COM6",
        "COM7",
        "COM8",
        "COM9",
        "COM¹",
        "COM²",
        "COM³",
        "LPT1",
        "LPT2",
        "LPT3",
        "LPT4",
        "LPT5",
        "LPT6",
        "LPT7",
        "LPT8",
        "LPT9",
        "LPT¹",
        "LPT²",
        "LPT³",
    };

    private static readonly char[] WindowsInvalidFileNameChars = ['<', '>', ':', '"', '|', '?', '*'];

    public static void ValidateSourcePath(string sourcePath, FilePathStyle pathStyle)
    {
        ValidatePathText(sourcePath, nameof(sourcePath));
        switch (pathStyle)
        {
            case FilePathStyle.Windows:
            {
                var normalized = NormalizeWindowsPath(sourcePath);
                ValidateAbsoluteWindowsPath(normalized, nameof(sourcePath));
                if (normalized.EndsWith('\\') || !HasWindowsFileLeaf(normalized))
                {
                    throw new ArgumentException("The source path must name a file.", nameof(sourcePath));
                }

                break;
            }
            case FilePathStyle.Posix:
                ValidateAbsolutePosixPath(sourcePath, nameof(sourcePath));
                if (sourcePath.EndsWith('/'))
                {
                    throw new ArgumentException("The source path must name a file.", nameof(sourcePath));
                }

                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(pathStyle));
        }
    }

    public static void ValidateUploadSourceRoot(string sourcePath, FilePathStyle pathStyle)
    {
        ValidatePathText(sourcePath, nameof(sourcePath));
        switch (pathStyle)
        {
            case FilePathStyle.Windows:
            {
                var normalized = NormalizeWindowsPath(sourcePath);
                if (!IsWindowsLocalDrivePath(normalized))
                {
                    throw new ArgumentException(
                        "Local upload sources must be on a local drive.",
                        nameof(sourcePath));
                }

                ValidateAbsoluteWindowsPath(normalized, nameof(sourcePath));
                if (normalized.TrimEnd('\\').Length <= 3)
                {
                    throw new ArgumentException(
                        "A local file-system root cannot be uploaded.",
                        nameof(sourcePath));
                }

                break;
            }
            case FilePathStyle.Posix:
                ValidateAbsolutePosixPath(sourcePath, nameof(sourcePath));
                if (sourcePath.TrimEnd('/').Length == 0)
                {
                    throw new ArgumentException(
                        "A local file-system root cannot be uploaded.",
                        nameof(sourcePath));
                }

                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(pathStyle));
        }
    }

    public static void ValidateDestinationDirectory(string directory, FilePathStyle pathStyle)
    {
        ValidatePathText(directory, nameof(directory));

        switch (pathStyle)
        {
            case FilePathStyle.Windows:
                ValidateAbsoluteWindowsPath(NormalizeWindowsPath(directory), nameof(directory));
                break;
            case FilePathStyle.Posix:
                ValidateAbsolutePosixPath(directory, nameof(directory));
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(pathStyle));
        }
    }

    public static void ValidateFileName(string fileName, FilePathStyle pathStyle)
    {
        FilePathRules.ValidateLeafName(fileName);
        switch (pathStyle)
        {
            case FilePathStyle.Windows:
                ValidateWindowsFileName(fileName);
                break;
            case FilePathStyle.Posix:
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(pathStyle));
        }
    }

    public static bool AreSamePath(
        string left,
        string right,
        FilePathStyle pathStyle) =>
        string.Equals(
            left,
            right,
            pathStyle == FilePathStyle.Windows
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal);

    private static void ValidatePathText(string path, string parameterName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path, parameterName);
        if (path.IndexOf('\0') >= 0 || path.Any(char.IsControl))
        {
            throw new ArgumentException("The path contains invalid characters.", parameterName);
        }
    }

    private static void ValidateAbsolutePosixPath(string path, string parameterName)
    {
        if (!path.StartsWith('/'))
        {
            throw new ArgumentException("The path must be absolute.", parameterName);
        }

        if (path.Contains("//", StringComparison.Ordinal))
        {
            throw new ArgumentException(
                "The path contains an empty segment.",
                parameterName);
        }

        if (path.Split('/').Any(segment => segment is "." or ".."))
        {
            throw new ArgumentException("The path must not contain relative segments.", parameterName);
        }
    }

    private static void ValidateAbsoluteWindowsPath(string path, string parameterName)
    {
        if (!IsWindowsFullyQualified(path))
        {
            throw new ArgumentException("The path must be absolute.", parameterName);
        }

        var segments = path.Split('\\');
        if (segments.Any(segment => segment is "." or ".."))
        {
            throw new ArgumentException("The path must not contain relative segments.", parameterName);
        }

        if (segments.Any(IsWindowsDeviceName))
        {
            throw new ArgumentException("The path contains a reserved Windows name.", parameterName);
        }

        var firstContentSegment = char.IsAsciiLetter(path[0]) ? 1 : 0;
        if (segments
            .Skip(firstContentSegment)
            .Any(segment =>
                segment.IndexOfAny(WindowsInvalidFileNameChars) >= 0 ||
                segment.EndsWith(' ') ||
                segment.EndsWith('.')))
        {
            throw new ArgumentException("The path contains an invalid Windows name.", parameterName);
        }
    }

    private static void ValidateWindowsFileName(string fileName)
    {
        if (fileName.IndexOfAny(WindowsInvalidFileNameChars) >= 0 ||
            fileName.EndsWith(' ') ||
            fileName.EndsWith('.'))
        {
            throw new ArgumentException("The destination file name is not valid on Windows.", nameof(fileName));
        }

        if (IsWindowsDeviceName(fileName))
        {
            throw new ArgumentException("The destination file name is a reserved Windows device name.", nameof(fileName));
        }
    }

    private static bool IsWindowsFullyQualified(string path)
    {
        if (path.Length >= 3 &&
            char.IsAsciiLetter(path[0]) &&
            path[1] == ':' &&
            path[2] == '\\')
        {
            return true;
        }

        if (!path.StartsWith(@"\\", StringComparison.Ordinal) ||
            path.StartsWith(@"\\?\", StringComparison.Ordinal) ||
            path.StartsWith(@"\\.\", StringComparison.Ordinal))
        {
            return false;
        }

        return path.Split('\\', StringSplitOptions.RemoveEmptyEntries).Length >= 2;
    }

    private static bool IsWindowsLocalDrivePath(string path) =>
        path.Length >= 3 &&
        char.IsAsciiLetter(path[0]) &&
        path[1] == ':' &&
        path[2] == '\\';

    private static bool HasWindowsFileLeaf(string path)
    {
        if (path.Length >= 3 &&
            char.IsAsciiLetter(path[0]) &&
            path[1] == ':' &&
            path[2] == '\\')
        {
            return path.Length > 3;
        }

        return path.Split('\\', StringSplitOptions.RemoveEmptyEntries).Length >= 3;
    }

    private static bool IsWindowsDeviceName(string segment)
    {
        var separator = segment.IndexOf('.');
        var baseName = (separator >= 0 ? segment[..separator] : segment).Trim();
        return WindowsDeviceNames.Contains(baseName);
    }

    private static string NormalizeWindowsPath(string path) => path.Replace('/', '\\');
}
