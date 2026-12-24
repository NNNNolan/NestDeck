using NestDeck.Core.Connections;
using NestDeck.Core.Files;
using NestDeck.Protocols.Ssh.Diagnostics;
using NestDeck.Protocols.Ssh.Sftp;

namespace NestDeck.Sftp;

public sealed class SftpSession :
    IResumableFileStorage,
    IFileDirectoryStorage,
    IPosixPermissionStorage,
    ISftpDirectorySession
{
    private readonly ISftpFileSystemBackend _fileSystem;
    private readonly IAsyncDisposable _connectionLease;
    private int _disposed;

    internal SftpSession(
        ISftpFileSystemBackend fileSystem,
        IAsyncDisposable connectionLease,
        NetworkEndpoint endpoint,
        string? hostFingerprint = null)
    {
        _fileSystem = fileSystem ?? throw new ArgumentNullException(nameof(fileSystem));
        _connectionLease = connectionLease ?? throw new ArgumentNullException(nameof(connectionLease));
        DisplayName = endpoint.Authority;
        TransferIdentity = hostFingerprint;
    }

    public string DisplayName { get; }

    public string? TransferIdentity { get; }

    public FilePathStyle PathStyle => FilePathStyle.Posix;

    public bool IsConnected => Volatile.Read(ref _disposed) == 0 && _fileSystem.IsConnected;

    public string WorkingDirectory
    {
        get
        {
            EnsureConnected();
            try
            {
                var directory = _fileSystem.WorkingDirectory;
                if (string.IsNullOrWhiteSpace(directory) ||
                    !directory.StartsWith('/') ||
                    directory.Any(char.IsControl))
                {
                    throw new HostConnectionException(
                        HostConnectionError.Protocol,
                        "The SFTP working directory is not an absolute POSIX path.");
                }

                return directory;
            }
            catch (HostConnectionException)
            {
                throw;
            }
            catch (Exception exception)
            {
                throw MapFileException("read working directory", "/", exception);
            }
        }
    }

    public async ValueTask<IReadOnlyList<FileEntry>> ListAsync(
        string path,
        CancellationToken cancellationToken)
    {
        var normalizedPath = ValidateDirectoryPath(path);
        EnsureConnected();
        await EnsureListDirectoryAsync(normalizedPath, cancellationToken)
            .ConfigureAwait(false);
        try
        {
            var entries = new List<FileEntry>();
            await foreach (var file in _fileSystem
                               .EnumerateDirectoryAsync(normalizedPath, cancellationToken)
                               .ConfigureAwait(false))
            {
                entries.Add(SftpEntryMapper.ToEntry(file));
            }

            return entries;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            throw MapFileException("list directory", normalizedPath, exception);
        }
    }

    public async ValueTask<FileEntry?> GetEntryAsync(
        string path,
        CancellationToken cancellationToken)
    {
        var normalizedPath = ValidateAbsolutePosixPath(path, nameof(path), allowRoot: true);
        EnsureConnected();
        try
        {
            var entry = await _fileSystem
                .GetEntryAsync(normalizedPath, cancellationToken)
                .ConfigureAwait(false);
            return entry is { } value ? SftpEntryMapper.ToEntry(value) : null;
        }
        catch (SftpException exception) when (exception.IsNotFound)
        {
            return null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            throw MapFileException("read metadata", normalizedPath, exception);
        }
    }

    public async ValueTask<Stream> OpenReadAsync(string path, CancellationToken cancellationToken)
    {
        var normalizedPath = ValidateFilePath(path);
        EnsureConnected();
        // SFTP resolves ancestors before OPEN; reject known links instead of following them.
        await EnsureParentDirectoriesAsync(normalizedPath, cancellationToken)
            .ConfigureAwait(false);
        var entry = await GetEntryAsync(normalizedPath, cancellationToken).ConfigureAwait(false);
        if (entry is null)
        {
            throw new RemoteFileException(
                RemoteFileError.NotFound,
                $"The SFTP source '{normalizedPath}' does not exist.");
        }

        if (entry.Kind != FileEntryKind.File)
        {
            throw new RemoteFileException(
                RemoteFileError.Unsupported,
                $"The SFTP source '{normalizedPath}' is not a regular file.");
        }

        EnsureConnected();
        try
        {
            return await _fileSystem
                .OpenReadAsync(normalizedPath, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            throw MapFileException("open for reading", normalizedPath, exception);
        }
    }

    public async ValueTask<Stream> CreateNewAsync(
        string path,
        CancellationToken cancellationToken)
    {
        var normalizedPath = ValidateFilePath(path);
        cancellationToken.ThrowIfCancellationRequested();
        EnsureConnected();
        await EnsureParentDirectoriesAsync(normalizedPath, cancellationToken)
            .ConfigureAwait(false);
        var existing = await GetEntryAsync(normalizedPath, cancellationToken)
            .ConfigureAwait(false);
        if (existing is not null)
        {
            throw new RemoteFileException(
                RemoteFileError.Conflict,
                $"The SFTP path '{normalizedPath}' already exists.");
        }

        try
        {
            return await _fileSystem
                .OpenAsync(
                    normalizedPath,
                    SftpOpenModes.Write | SftpOpenModes.Create | SftpOpenModes.Exclusive,
                    SftpFileAttributes.Empty,
                    SftpWriteMode.Pipelined,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            throw MapFileException("create exclusively", normalizedPath, exception);
        }
    }

    public async ValueTask<Stream> OpenCheckpointAsync(
        string path,
        CancellationToken cancellationToken)
    {
        var normalizedPath = ValidateFilePath(path);
        EnsureConnected();
        await EnsureParentDirectoriesAsync(normalizedPath, cancellationToken).ConfigureAwait(false);
        if (await GetEntryAsync(normalizedPath, cancellationToken).ConfigureAwait(false) is not
            { Kind: FileEntryKind.File })
        {
            throw new RemoteFileException(
                RemoteFileError.NotFound,
                "The SFTP transfer checkpoint is unavailable.");
        }

        try
        {
            return await _fileSystem
                .OpenAsync(
                    normalizedPath,
                    SftpOpenModes.Read | SftpOpenModes.Write,
                    SftpFileAttributes.Empty,
                    SftpWriteMode.Pipelined,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            throw MapFileException("open transfer checkpoint", normalizedPath, exception);
        }
    }

    public async ValueTask EnsureDirectoryAsync(
        string path,
        CancellationToken cancellationToken)
    {
        var normalizedPath = ValidateDirectoryPath(path);
        cancellationToken.ThrowIfCancellationRequested();
        EnsureConnected();
        if (normalizedPath == "/")
        {
            return;
        }

        await EnsureParentDirectoriesAsync(normalizedPath, cancellationToken)
            .ConfigureAwait(false);
        var existing = await GetEntryAsync(normalizedPath, cancellationToken)
            .ConfigureAwait(false);
        if (existing is not null)
        {
            if (existing.Kind == FileEntryKind.Directory)
            {
                return;
            }

            throw new RemoteFileException(
                RemoteFileError.Conflict,
                $"The SFTP path '{normalizedPath}' exists and is not a plain directory.");
        }

        try
        {
            await _fileSystem
                .CreateDirectoryAsync(normalizedPath, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException exception)
        {
            throw Unconfirmed("create directory", normalizedPath, exception);
        }
        catch (SftpException exception) when (
            exception.StatusCode is SftpStatusCode.NoConnection or SftpStatusCode.ConnectionLost)
        {
            throw Unconfirmed("create directory", normalizedPath, exception);
        }
        catch (SshException exception) when (IsDisconnected(exception))
        {
            throw Unconfirmed("create directory", normalizedPath, exception);
        }
        catch (IOException exception)
        {
            throw Unconfirmed("create directory", normalizedPath, exception);
        }
        catch (Exception exception)
        {
            throw MapFileException("create directory", normalizedPath, exception);
        }

        FileEntry? created;
        try
        {
            created = await GetEntryAsync(normalizedPath, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            throw Unconfirmed("verify directory", normalizedPath, exception);
        }

        if (created?.Kind != FileEntryKind.Directory)
        {
            throw Unconfirmed("verify directory", normalizedPath, innerException: null);
        }
    }

    public async ValueTask RenameAsync(
        string sourcePath,
        string destinationPath,
        FilePublishMode mode,
        CancellationToken cancellationToken)
    {
        var normalizedSource = ValidateFilePath(sourcePath);
        var normalizedDestination = ValidateFilePath(destinationPath);
        cancellationToken.ThrowIfCancellationRequested();
        var overwrite = ValidatePublishMode(mode, allowReplace: _fileSystem.SupportsAtomicRename);

        var sourceDirectory = FilePathRules.GetDirectoryName(
            normalizedSource,
            FilePathStyle.Posix);
        var destinationDirectory = FilePathRules.GetDirectoryName(
            normalizedDestination,
            FilePathStyle.Posix);
        if (!string.Equals(sourceDirectory, destinationDirectory, StringComparison.Ordinal))
        {
            throw new RemoteFileException(
                RemoteFileError.Unsupported,
                "SFTP publishing requires the staging and destination files to share a directory.");
        }

        EnsureConnected();
        await EnsureParentDirectoriesAsync(normalizedSource, cancellationToken)
            .ConfigureAwait(false);
        if (!overwrite)
        {
            var existingDestination = await GetEntryAsync(
                    normalizedDestination,
                    cancellationToken)
                .ConfigureAwait(false);
            if (existingDestination is not null)
            {
                throw new RemoteFileException(
                    RemoteFileError.Conflict,
                    $"The SFTP publish target '{normalizedDestination}' already exists.");
            }
        }

        try
        {
            await _fileSystem
                .RenameAsync(
                    normalizedSource,
                    normalizedDestination,
                    overwrite,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            throw MapFileException("publish", normalizedDestination, exception);
        }
    }

    public async ValueTask DeleteFileAsync(
        string path,
        CancellationToken cancellationToken)
    {
        var normalizedPath = ValidateFilePath(path);
        cancellationToken.ThrowIfCancellationRequested();
        EnsureConnected();
        await EnsureParentDirectoriesAsync(normalizedPath, cancellationToken)
            .ConfigureAwait(false);
        try
        {
            await _fileSystem
                .DeleteFileAsync(normalizedPath, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            throw MapFileException("delete", normalizedPath, exception);
        }
    }

    public async ValueTask RenameDirectoryAsync(
        string sourcePath,
        string destinationPath,
        FilePublishMode mode,
        CancellationToken cancellationToken)
    {
        var normalizedSource = ValidateFilePath(sourcePath);
        var normalizedDestination = ValidateFilePath(destinationPath);
        cancellationToken.ThrowIfCancellationRequested();
        _ = ValidatePublishMode(mode, allowReplace: false);

        var sourceDirectory = FilePathRules.GetDirectoryName(
            normalizedSource,
            FilePathStyle.Posix);
        var destinationDirectory = FilePathRules.GetDirectoryName(
            normalizedDestination,
            FilePathStyle.Posix);
        if (!string.Equals(
                sourceDirectory,
                destinationDirectory,
                StringComparison.Ordinal))
        {
            throw new RemoteFileException(
                RemoteFileError.Unsupported,
                "SFTP directory renames must stay in the same directory.");
        }

        EnsureConnected();
        await EnsureParentDirectoriesAsync(normalizedSource, cancellationToken)
            .ConfigureAwait(false);
        var source = await GetEntryAsync(normalizedSource, cancellationToken)
            .ConfigureAwait(false);
        if (source is null)
        {
            throw new RemoteFileException(
                RemoteFileError.NotFound,
                $"The SFTP directory '{normalizedSource}' does not exist.");
        }

        if (!string.Equals(
                source.Path,
                normalizedSource,
                StringComparison.Ordinal) ||
            source.Kind != FileEntryKind.Directory)
        {
            throw new RemoteFileException(
                RemoteFileError.Unsupported,
                $"The SFTP path '{normalizedSource}' is not a plain directory.");
        }

        var existingDestination = await GetEntryAsync(
                normalizedDestination,
                cancellationToken)
            .ConfigureAwait(false);
        if (existingDestination is not null)
        {
            throw new RemoteFileException(
                RemoteFileError.Conflict,
                $"The SFTP directory target '{normalizedDestination}' already exists.");
        }

        try
        {
            await _fileSystem
                .RenameAsync(
                    normalizedSource,
                    normalizedDestination,
                    overwrite: false,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            throw MapFileException(
                "rename directory",
                normalizedDestination,
                exception);
        }
    }

    public async ValueTask DeleteDirectoryAsync(
        string path,
        CancellationToken cancellationToken)
    {
        var normalizedPath = ValidateFilePath(path);
        cancellationToken.ThrowIfCancellationRequested();
        EnsureConnected();
        await EnsureParentDirectoriesAsync(normalizedPath, cancellationToken)
            .ConfigureAwait(false);
        var entry = await GetEntryAsync(normalizedPath, cancellationToken)
            .ConfigureAwait(false);
        if (entry is null)
        {
            throw new RemoteFileException(
                RemoteFileError.NotFound,
                $"The SFTP directory '{normalizedPath}' does not exist.");
        }

        if (!string.Equals(entry.Path, normalizedPath, StringComparison.Ordinal) ||
            entry.Kind != FileEntryKind.Directory)
        {
            throw new RemoteFileException(
                RemoteFileError.Unsupported,
                $"The SFTP path '{normalizedPath}' is not a plain directory.");
        }

        try
        {
            await _fileSystem
                .DeleteDirectoryAsync(normalizedPath, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            throw MapFileException(
                "delete directory",
                normalizedPath,
                exception);
        }
    }

    public async ValueTask SetPermissionsAsync(
        string path,
        UnixFileMode mode,
        CancellationToken cancellationToken)
    {
        var normalizedPath = ValidateFilePath(path);
        PosixPermissionRules.Validate(mode);
        cancellationToken.ThrowIfCancellationRequested();
        EnsureConnected();
        await EnsureParentDirectoriesAsync(normalizedPath, cancellationToken)
            .ConfigureAwait(false);
        var entry = await GetEntryAsync(normalizedPath, cancellationToken)
            .ConfigureAwait(false);
        if (entry is null)
        {
            throw new RemoteFileException(
                RemoteFileError.NotFound,
                $"The SFTP path '{normalizedPath}' does not exist.");
        }

        if (!string.Equals(entry.Path, normalizedPath, StringComparison.Ordinal) ||
            entry.Kind is not (FileEntryKind.File or FileEntryKind.Directory) ||
            entry.UnixMode is null)
        {
            throw new RemoteFileException(
                RemoteFileError.Unsupported,
                $"The SFTP path '{normalizedPath}' has no editable POSIX mode.");
        }

        var permissionBits = (uint)mode;
        try
        {
            await _fileSystem
                .SetPermissionsAsync(
                    normalizedPath,
                    permissionBits,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            throw MapFileException(
                "change permissions",
                normalizedPath,
                exception);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        var errors = new List<Exception>();
        try
        {
            await _fileSystem.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            errors.Add(exception);
        }

        try
        {
            await _connectionLease.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            errors.Add(exception);
        }

        if (errors.Count > 0)
        {
            throw new AggregateException("SFTP session cleanup failed.", errors);
        }
    }

    private void EnsureConnected()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (!_fileSystem.IsConnected)
        {
            throw new HostConnectionException(
                HostConnectionError.Disconnected,
                "The SFTP session is disconnected.");
        }
    }

    private async ValueTask EnsureListDirectoryAsync(
        string normalizedPath,
        CancellationToken cancellationToken)
    {
        // POSIX root cannot be a link, and some servers omit a stat entry for it.
        if (normalizedPath == "/")
        {
            return;
        }

        await EnsureParentDirectoriesAsync(normalizedPath, cancellationToken)
            .ConfigureAwait(false);
        var entry = await GetEntryAsync(normalizedPath, cancellationToken)
            .ConfigureAwait(false);
        if (entry is null)
        {
            throw new RemoteFileException(
                RemoteFileError.NotFound,
                $"The SFTP directory '{normalizedPath}' does not exist.");
        }

        if (!string.Equals(entry.Path, normalizedPath, StringComparison.Ordinal) ||
            entry.Kind != FileEntryKind.Directory)
        {
            throw new RemoteFileException(
                RemoteFileError.Unsupported,
                $"The SFTP path '{normalizedPath}' is not a plain directory.");
        }
    }

    private async ValueTask EnsureParentDirectoriesAsync(
        string normalizedPath,
        CancellationToken cancellationToken)
    {
        // SFTP has no openat equivalent. Listing each observed ancestor rejects known links,
        // but a concurrent ancestor replacement after these checks remains outside this boundary.
        var parentPath = FilePathRules.GetDirectoryName(
            normalizedPath,
            FilePathStyle.Posix);
        if (parentPath == "/")
        {
            return;
        }

        var currentPath = "/";
        foreach (var segment in parentPath[1..].Split('/'))
        {
            currentPath = FilePathRules.Combine(
                currentPath,
                segment,
                FilePathStyle.Posix);
            var entry = await GetEntryAsync(currentPath, cancellationToken)
                .ConfigureAwait(false);
            if (entry is null)
            {
                throw new RemoteFileException(
                    RemoteFileError.NotFound,
                    $"The SFTP parent directory '{currentPath}' does not exist.");
            }

            if (entry.Kind != FileEntryKind.Directory)
            {
                throw new RemoteFileException(
                    RemoteFileError.Conflict,
                    $"The SFTP parent path '{currentPath}' is not a plain directory.");
            }
        }
    }

    internal static string ValidateDirectoryPath(string path)
    {
        return ValidateAbsolutePosixPath(path, nameof(path), allowRoot: true);
    }

    private static string ValidateFilePath(string path)
    {
        return ValidateAbsolutePosixPath(path, nameof(path), allowRoot: false);
    }

    private static string ValidateAbsolutePosixPath(
        string path,
        string paramName,
        bool allowRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path, paramName);
        if (!path.StartsWith('/') || path.Any(char.IsControl))
        {
            throw new ArgumentException(
                "An SFTP path must be absolute POSIX.",
                paramName);
        }

        if (path.Length > 1 && path.TrimEnd('/').Length == 0)
        {
            throw new ArgumentException("The SFTP path is invalid.", paramName);
        }

        var normalized = path.Length > 1 ? path.TrimEnd('/') : path;
        if (normalized.Contains("//", StringComparison.Ordinal))
        {
            throw new ArgumentException("The SFTP path contains an empty segment.", paramName);
        }

        if (normalized == "/")
        {
            if (!allowRoot)
            {
                throw new ArgumentException("An SFTP file path cannot be the root.", paramName);
            }

            return normalized;
        }

        var segments = normalized[1..].Split('/');
        foreach (var segment in segments)
        {
            if (segment is "." or "..")
            {
                throw new ArgumentException("The SFTP path cannot contain traversal segments.", paramName);
            }
        }

        FilePathRules.ValidateLeafName(segments[^1]);
        return normalized;
    }

    private static bool ValidatePublishMode(FilePublishMode mode, bool allowReplace)
    {
        if (mode == FilePublishMode.Replace)
        {
            if (!allowReplace)
            {
                throw new RemoteFileException(
                    RemoteFileError.Unsupported,
                    "The SFTP server does not support atomic replacement.");
            }

            return true;
        }

        if (mode != FilePublishMode.FailIfExists)
        {
            throw new ArgumentOutOfRangeException(nameof(mode));
        }

        return false;
    }

    private static RemoteFileException Unconfirmed(
        string operation,
        string path,
        Exception? innerException)
    {
        return new RemoteFileException(
            RemoteFileError.Unconfirmed,
            $"The SFTP {operation} result for '{path}' could not be confirmed.",
            innerException);
    }

    internal static RemoteFileException MapFileException(
        string operation,
        string path,
        Exception exception)
    {
        var error = exception switch
        {
            SftpException sftp => MapSftpStatus(sftp),
            SftpTransferInterruptedException interrupted when
                interrupted.InnerException is SftpException sftp => MapSftpStatus(sftp),
            SftpTransferInterruptedException interrupted => interrupted.Reason switch
            {
                SshFailureReason.ClosedByPeer or
                    SshFailureReason.Disconnected or
                    SshFailureReason.KeepAliveTimeout => RemoteFileError.Disconnected,
                SshFailureReason.Aborted => RemoteFileError.Cancelled,
                _ => RemoteFileError.Io,
            },
            SshConnectionClosedException => RemoteFileError.Disconnected,
            SshException ssh when IsDisconnected(ssh) => RemoteFileError.Disconnected,
            SshException => RemoteFileError.Io,
            IOException => RemoteFileError.Io,
            _ => RemoteFileError.Io,
        };
        return new RemoteFileException(
            error,
            $"SFTP {operation} failed for '{path}'.",
            exception);
    }

    private static RemoteFileError MapSftpStatus(SftpException exception) =>
        exception.StatusCode switch
        {
            SftpStatusCode.NoSuchFile or SftpStatusCode.NoSuchPath => RemoteFileError.NotFound,
            SftpStatusCode.PermissionDenied => RemoteFileError.PermissionDenied,
            SftpStatusCode.OperationUnsupported => RemoteFileError.Unsupported,
            SftpStatusCode.NoConnection or SftpStatusCode.ConnectionLost => RemoteFileError.Disconnected,
            _ => RemoteFileError.Io,
        };

    private static bool IsDisconnected(SshException exception) =>
        exception.Reason is
            SshFailureReason.ClosedByPeer or
            SshFailureReason.Disconnected or
            SshFailureReason.KeepAliveTimeout;
}
