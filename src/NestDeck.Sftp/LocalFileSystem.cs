using NestDeck.Core.Files;

namespace NestDeck.Sftp;

/// <summary>
/// Read-only metadata access to this computer's file system for file browsing.
/// </summary>
public sealed class LocalFileSystem
{
    /// <summary>
    /// The path syntax used by this computer.
    /// </summary>
    public FilePathStyle PathStyle =>
        Path.DirectorySeparatorChar == '\\' ? FilePathStyle.Windows : FilePathStyle.Posix;

    /// <summary>
    /// Lists the direct children of a local directory without following links.
    /// </summary>
    /// <param name="path">An absolute directory path in the host platform's syntax.</param>
    /// <param name="cancellationToken">Cancels enumeration before it completes.</param>
    /// <returns>The directory's direct children.</returns>
    /// <exception cref="ArgumentException">The path is not an absolute local path.</exception>
    /// <exception cref="RemoteFileException">The directory is missing, inaccessible, unsupported, or unreadable.</exception>
    /// <exception cref="OperationCanceledException">The operation was canceled.</exception>
    public ValueTask<IReadOnlyList<FileEntry>> ListAsync(
        string path,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var directoryPath = NormalizePath(path);
        return new ValueTask<IReadOnlyList<FileEntry>>(
            Task.Run(
                () => ListCore(directoryPath, cancellationToken),
                cancellationToken));
    }

    /// <summary>
    /// Returns metadata for a local path, or <see langword="null"/> when nothing exists there.
    /// </summary>
    /// <remarks>Links are classified from metadata and are never resolved.</remarks>
    /// <param name="path">An absolute path in the host platform's syntax.</param>
    /// <param name="cancellationToken">Cancels the metadata read.</param>
    /// <returns>The entry, or <see langword="null"/> when nothing exists at the path.</returns>
    /// <exception cref="ArgumentException">The path is not an absolute local path.</exception>
    /// <exception cref="RemoteFileException">The path is inaccessible or its metadata cannot be read.</exception>
    /// <exception cref="OperationCanceledException">The operation was canceled.</exception>
    public ValueTask<FileEntry?> GetEntryAsync(
        string path,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var absolutePath = NormalizePath(path);
        return new ValueTask<FileEntry?>(
            Task.Run(
                () => GetEntryCore(absolutePath, cancellationToken),
                cancellationToken));
    }

    /// <summary>
    /// Returns metadata for the parent directory, or <see langword="null"/> at a file-system root.
    /// </summary>
    /// <param name="path">An absolute path in the host platform's syntax.</param>
    /// <param name="cancellationToken">Cancels the metadata read.</param>
    /// <returns>The parent directory's entry, or <see langword="null"/> at a root.</returns>
    /// <exception cref="ArgumentException">The path is not an absolute local path.</exception>
    /// <exception cref="RemoteFileException">The parent is inaccessible or its metadata cannot be read.</exception>
    /// <exception cref="OperationCanceledException">The operation was canceled.</exception>
    public ValueTask<FileEntry?> GetParentAsync(
        string path,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var absolutePath = NormalizePath(path);
        var parentPath = Path.GetDirectoryName(absolutePath);
        return parentPath is null
            ? ValueTask.FromResult<FileEntry?>(null)
            : GetEntryAsync(parentPath, cancellationToken);
    }

    private static IReadOnlyList<FileEntry> ListCore(
        string path,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                throw new RemoteFileException(
                    RemoteFileError.Unsupported,
                    $"The local path '{path}' is a link and will not be followed.");
            }

            if ((attributes & FileAttributes.Directory) == 0)
            {
                throw new RemoteFileException(
                    RemoteFileError.Unsupported,
                    $"The local path '{path}' is not a directory.");
            }

            var entries = new List<FileEntry>();
            foreach (var child in new DirectoryInfo(path).EnumerateFileSystemInfos())
            {
                cancellationToken.ThrowIfCancellationRequested();
                entries.Add(ToEntry(child));
            }

            return entries;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (RemoteFileException)
        {
            throw;
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException)
        {
            throw new ArgumentException("The local path is invalid.", nameof(path), exception);
        }
        catch (Exception exception) when (IsFileSystemException(exception))
        {
            throw MapException("list", path, exception);
        }
    }

    private static FileEntry? GetEntryCore(
        string path,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var attributes = File.GetAttributes(path);
            FileSystemInfo info = (attributes & FileAttributes.Directory) != 0
                ? new DirectoryInfo(path)
                : new FileInfo(path);
            return ToEntry(info, attributes);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException)
        {
            throw new ArgumentException("The local path is invalid.", nameof(path), exception);
        }
        catch (Exception exception) when (IsFileSystemException(exception))
        {
            throw MapException("read metadata for", path, exception);
        }
    }

    internal static RemoteFileException MapException(string operation, string path, Exception exception)
    {
        var error = exception switch
        {
            FileNotFoundException or DirectoryNotFoundException => RemoteFileError.NotFound,
            UnauthorizedAccessException or System.Security.SecurityException => RemoteFileError.PermissionDenied,
            _ => RemoteFileError.Io,
        };
        return new RemoteFileException(error, $"Local {operation} '{path}' failed.", exception);
    }

    private static FileEntry ToEntry(FileSystemInfo info) =>
        ToEntry(info, info.Attributes);

    private static FileEntry ToEntry(FileSystemInfo info, FileAttributes attributes)
    {
        var kind = GetKind(attributes);
        var path = info.FullName;
        var name = GetName(path);

        if (kind == FileEntryKind.SymbolicLink)
        {
            // Some file APIs resolve link targets when reading size or time, so leave those fields unknown.
            return new FileEntry(path, name, kind, 0, null);
        }

        var modified = new DateTimeOffset(
            DateTime.SpecifyKind(info.LastWriteTimeUtc, DateTimeKind.Utc));
        var size = kind == FileEntryKind.File && info is FileInfo file ? file.Length : 0;
        return new FileEntry(path, name, kind, size, modified);
    }

    private static FileEntryKind GetKind(FileAttributes attributes)
    {
        if ((attributes & FileAttributes.ReparsePoint) != 0)
        {
            return FileEntryKind.SymbolicLink;
        }

        return (attributes & FileAttributes.Directory) != 0
            ? FileEntryKind.Directory
            : FileEntryKind.File;
    }

    internal static string NormalizePath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!Path.IsPathFullyQualified(path))
        {
            throw new ArgumentException("A local path must be absolute.", nameof(path));
        }

        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException)
        {
            throw new ArgumentException("The local path is invalid.", nameof(path), exception);
        }
    }

    private static string GetName(string fullPath)
    {
        var trimmed = Path.TrimEndingDirectorySeparator(fullPath);
        var root = Path.GetPathRoot(trimmed);
        var comparison = Path.DirectorySeparatorChar == '\\'
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        if (string.Equals(trimmed, root, comparison))
        {
            return trimmed;
        }

        var name = Path.GetFileName(trimmed);
        return string.IsNullOrEmpty(name) ? trimmed : name;
    }

    private static bool IsFileSystemException(Exception exception) =>
        exception is IOException or UnauthorizedAccessException or System.Security.SecurityException;
}
