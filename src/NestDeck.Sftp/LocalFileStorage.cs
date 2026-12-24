using NestDeck.Core.Files;

namespace NestDeck.Sftp;

/// <summary>
/// Read and write access to files and directories on this computer.
/// </summary>
public sealed class LocalFileStorage : IFileDirectoryStorage, IResumableFileStorage
{
    private const int CopyBufferSize = 81920;
    private const int ErrorFileExists = 80;
    private const int ErrorAlreadyExists = 183;
    private readonly LocalFileSystem _metadata = new();

    public string DisplayName => Environment.MachineName;

    public FilePathStyle PathStyle => _metadata.PathStyle;

    public bool SupportsSafePublish => OperatingSystem.IsWindows();

    public bool SupportsSafeSourceReads => OperatingSystem.IsWindows();

    public ValueTask<IReadOnlyList<FileEntry>> ListAsync(
        string path,
        CancellationToken cancellationToken) =>
        _metadata.ListAsync(path, cancellationToken);

    public ValueTask<FileEntry?> GetEntryAsync(
        string path,
        CancellationToken cancellationToken) =>
        _metadata.GetEntryAsync(path, cancellationToken);

    public async ValueTask<Stream> OpenReadAsync(
        string path,
        CancellationToken cancellationToken)
    {
        EnsureSafeSourceReadPlatform();
        cancellationToken.ThrowIfCancellationRequested();
        var absolutePath = LocalFileSystem.NormalizePath(path);
        var entry = await _metadata.GetEntryAsync(absolutePath, cancellationToken)
            .ConfigureAwait(false);
        if (entry is null)
        {
            throw new RemoteFileException(
                RemoteFileError.NotFound,
                $"The local file '{absolutePath}' does not exist.");
        }

        if (entry.Kind != FileEntryKind.File)
        {
            throw new RemoteFileException(
                RemoteFileError.Unsupported,
                $"The local path '{absolutePath}' is not a regular file.");
        }

        try
        {
            return new FileStream(
                absolutePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                CopyBufferSize,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            throw LocalFileSystem.MapException("open for reading", absolutePath, exception);
        }
    }

    public async ValueTask EnsureDirectoryAsync(
        string path,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var absolutePath = LocalFileSystem.NormalizePath(path);
        var existing = await _metadata.GetEntryAsync(absolutePath, cancellationToken)
            .ConfigureAwait(false);
        if (existing is not null)
        {
            if (existing.Kind == FileEntryKind.Directory)
            {
                return;
            }

            throw new RemoteFileException(
                RemoteFileError.Conflict,
                $"The local path '{absolutePath}' exists and is not a plain directory.");
        }

        try
        {
            Directory.CreateDirectory(absolutePath);
            var created = await _metadata.GetEntryAsync(absolutePath, cancellationToken)
                .ConfigureAwait(false);
            if (created?.Kind != FileEntryKind.Directory)
            {
                throw new RemoteFileException(
                    RemoteFileError.Io,
                    $"The local directory '{absolutePath}' could not be verified.");
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (RemoteFileException)
        {
            throw;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            throw LocalFileSystem.MapException("create directory", absolutePath, exception);
        }
    }

    public ValueTask<Stream> CreateNewAsync(
        string path,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var absolutePath = LocalFileSystem.NormalizePath(path);
        try
        {
            Stream stream = new FileStream(
                absolutePath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                CopyBufferSize,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            return ValueTask.FromResult(stream);
        }
        catch (IOException exception) when (IsFileExistsError(exception))
        {
            throw new RemoteFileException(
                RemoteFileError.Conflict,
                $"Local create '{absolutePath}' found an existing path.",
                exception);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            throw LocalFileSystem.MapException("create", absolutePath, exception);
        }
    }

    public string TransferIdentity => "local";

    public ValueTask<Stream> OpenCheckpointAsync(string path, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var absolutePath = LocalFileSystem.NormalizePath(path);
        try
        {
            if ((File.GetAttributes(absolutePath) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            {
                throw new RemoteFileException(RemoteFileError.Unsupported, "The local checkpoint is not a regular file.");
            }

            Stream stream = new FileStream(absolutePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None,
                CopyBufferSize, FileOptions.Asynchronous);
            return ValueTask.FromResult(stream);
        }
        catch (Exception exception) when (exception is not RemoteFileException &&
            exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            throw LocalFileSystem.MapException("open transfer checkpoint", absolutePath, exception);
        }
    }

    public ValueTask RenameAsync(
        string sourcePath,
        string destinationPath,
        FilePublishMode mode,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnsureSafePublishPlatform();
        var absoluteSource = LocalFileSystem.NormalizePath(sourcePath);
        var absoluteDestination = LocalFileSystem.NormalizePath(destinationPath);

        if (mode == FilePublishMode.Replace)
        {
            throw new RemoteFileException(
                RemoteFileError.Unsupported,
                "Replacing an existing local file is not enabled for transfers.");
        }

        if (mode != FilePublishMode.FailIfExists)
        {
            throw new ArgumentOutOfRangeException(nameof(mode));
        }

        if (!AreInSameDirectory(absoluteSource, absoluteDestination))
        {
            throw new RemoteFileException(
                RemoteFileError.Unsupported,
                "Local file publishing requires the staging and destination files to share a directory.");
        }

        try
        {
            File.Move(absoluteSource, absoluteDestination, overwrite: false);
            return ValueTask.CompletedTask;
        }
        catch (IOException exception) when (IsFileExistsError(exception))
        {
            throw new RemoteFileException(
                RemoteFileError.Conflict,
                $"Local publish '{absoluteDestination}' found an existing path.",
                exception);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            throw LocalFileSystem.MapException("publish", absoluteDestination, exception);
        }
    }

    public ValueTask DeleteFileAsync(
        string path,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var absolutePath = LocalFileSystem.NormalizePath(path);
        try
        {
            var attributes = File.GetAttributes(absolutePath);
            if ((attributes & FileAttributes.Directory) != 0)
            {
                throw new RemoteFileException(
                    RemoteFileError.Unsupported,
                    $"The local path '{absolutePath}' is not a file.");
            }

            File.Delete(absolutePath);
            return ValueTask.CompletedTask;
        }
        catch (FileNotFoundException exception)
        {
            throw new RemoteFileException(
                RemoteFileError.NotFound,
                $"The local file '{absolutePath}' does not exist.",
                exception);
        }
        catch (DirectoryNotFoundException exception)
        {
            throw new RemoteFileException(
                RemoteFileError.NotFound,
                $"The local file '{absolutePath}' does not exist.",
                exception);
        }
        catch (RemoteFileException)
        {
            throw;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            throw LocalFileSystem.MapException("delete", absolutePath, exception);
        }
    }

    public ValueTask RenameDirectoryAsync(
        string sourcePath,
        string destinationPath,
        FilePublishMode mode,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var absoluteSource = LocalFileSystem.NormalizePath(sourcePath);
        var absoluteDestination = LocalFileSystem.NormalizePath(destinationPath);

        if (mode == FilePublishMode.Replace)
        {
            throw new RemoteFileException(
                RemoteFileError.Unsupported,
                "Replacing an existing local directory is not supported.");
        }

        if (mode != FilePublishMode.FailIfExists)
        {
            throw new ArgumentOutOfRangeException(nameof(mode));
        }

        if (!AreInSameDirectory(absoluteSource, absoluteDestination))
        {
            throw new RemoteFileException(
                RemoteFileError.Unsupported,
                "Local directory renames must stay in the same directory.");
        }

        try
        {
            var attributes = File.GetAttributes(absoluteSource);
            if ((attributes & FileAttributes.ReparsePoint) != 0 ||
                (attributes & FileAttributes.Directory) == 0)
            {
                throw new RemoteFileException(
                    RemoteFileError.Unsupported,
                    $"The local path '{absoluteSource}' is not a plain directory.");
            }

            if (File.Exists(absoluteDestination) ||
                Directory.Exists(absoluteDestination))
            {
                throw new RemoteFileException(
                    RemoteFileError.Conflict,
                    $"The local directory target '{absoluteDestination}' already exists.");
            }

            Directory.Move(absoluteSource, absoluteDestination);
            return ValueTask.CompletedTask;
        }
        catch (RemoteFileException)
        {
            throw;
        }
        catch (IOException exception) when (IsFileExistsError(exception))
        {
            throw new RemoteFileException(
                RemoteFileError.Conflict,
                $"The local directory target '{absoluteDestination}' already exists.",
                exception);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            throw LocalFileSystem.MapException(
                "rename directory",
                absoluteDestination,
                exception);
        }
    }

    public ValueTask DeleteDirectoryAsync(
        string path,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var absolutePath = LocalFileSystem.NormalizePath(path);
        try
        {
            var attributes = File.GetAttributes(absolutePath);
            if ((attributes & FileAttributes.ReparsePoint) != 0 ||
                (attributes & FileAttributes.Directory) == 0)
            {
                throw new RemoteFileException(
                    RemoteFileError.Unsupported,
                    $"The local path '{absolutePath}' is not a plain directory.");
            }

            Directory.Delete(absolutePath, recursive: false);
            return ValueTask.CompletedTask;
        }
        catch (RemoteFileException)
        {
            throw;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            throw LocalFileSystem.MapException(
                "delete directory",
                absolutePath,
                exception);
        }
    }

    private static void EnsureSafePublishPlatform()
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new RemoteFileException(
                RemoteFileError.Unsupported,
                "Local transfer publishing is supported only on Windows in this build.");
        }
    }

    private static void EnsureSafeSourceReadPlatform()
    {
        if (!OperatingSystem.IsWindows())
        {
            // The portable metadata view cannot distinguish FIFOs, sockets and devices
            // from regular files, so opening local upload sources requires a native check.
            throw new RemoteFileException(
                RemoteFileError.Unsupported,
                "Local upload sources are supported only on Windows in this build.");
        }
    }

    private static bool AreInSameDirectory(string sourcePath, string destinationPath)
    {
        var sourceDirectory = Path.GetDirectoryName(sourcePath);
        var destinationDirectory = Path.GetDirectoryName(destinationPath);
        return sourceDirectory is not null &&
            destinationDirectory is not null &&
            string.Equals(
                sourceDirectory,
                destinationDirectory,
                OperatingSystem.IsWindows()
                    ? StringComparison.OrdinalIgnoreCase
                    : StringComparison.Ordinal);
    }

    private static bool IsFileExistsError(IOException exception) =>
        (exception.HResult & 0xFFFF) is ErrorFileExists or ErrorAlreadyExists;
}
