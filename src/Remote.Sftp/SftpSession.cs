using Remote.Core.Connections;
using Remote.Core.Files;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;

namespace Remote.Sftp;

public sealed class SftpSession :
    IResumableFileStorage,
    IFileDirectoryStorage,
    IPosixPermissionStorage,
    ISftpDirectorySession
{
    private const int MaximumMetadataLookupEntries = 100_000;

    private readonly SftpClient _client;
    private readonly IReadOnlyList<IDisposable> _ownedResources;
    private int _disposed;

    internal SftpSession(SftpClient client, NetworkEndpoint endpoint, IReadOnlyList<IDisposable> ownedResources,
        string? hostFingerprint = null)
    {
        _client = client;
        _ownedResources = ownedResources;
        DisplayName = endpoint.Authority;
        TransferIdentity = hostFingerprint;
    }

    public string DisplayName { get; }

    public string? TransferIdentity { get; }

    public FilePathStyle PathStyle => FilePathStyle.Posix;

    public bool IsConnected => Volatile.Read(ref _disposed) == 0 && _client.IsConnected;

    public string WorkingDirectory
    {
        get
        {
            EnsureConnected();
            try
            {
                var directory = _client.WorkingDirectory;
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
        try
        {
            var entries = new List<FileEntry>();
            await foreach (var file in _client.ListDirectoryAsync(normalizedPath, cancellationToken))
            {
                if (file.Name is "." or "..")
                {
                    continue;
                }

                entries.Add(SftpEntryMapper.ToEntry(file.FullName, file.Name, file.Attributes));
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
        if (normalizedPath == "/")
        {
            try
            {
                var attributes = await _client
                    .GetAttributesAsync(normalizedPath, cancellationToken)
                    .ConfigureAwait(false);
                return SftpEntryMapper.ToEntry(normalizedPath, normalizedPath, attributes);
            }
            catch (SftpPathNotFoundException)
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

        var parentPath = FilePathRules.GetDirectoryName(normalizedPath, FilePathStyle.Posix);
        var name = FilePathRules.GetFileName(normalizedPath, FilePathStyle.Posix);
        try
        {
            var inspected = 0;
            await foreach (var file in _client.ListDirectoryAsync(parentPath, cancellationToken))
            {
                if (file.Name is "." or "..")
                {
                    continue;
                }

                inspected += 1;
                if (inspected > MaximumMetadataLookupEntries)
                {
                    throw new RemoteFileException(
                        RemoteFileError.Io,
                        $"The parent of '{normalizedPath}' contains too many entries.");
                }

                if (string.Equals(file.Name, name, StringComparison.Ordinal))
                {
                    return SftpEntryMapper.ToEntry(file.FullName, file.Name, file.Attributes);
                }
            }

            return null;
        }
        catch (SftpPathNotFoundException)
        {
            return null;
        }
        catch (SftpException exception) when (exception.StatusCode == StatusCode.NoSuchFile)
        {
            return null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (RemoteFileException)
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
            return await _client
                .OpenAsync(normalizedPath, FileMode.Open, FileAccess.Read, cancellationToken)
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
            return await _client
                .OpenAsync(
                    normalizedPath,
                    FileMode.CreateNew,
                    FileAccess.Write,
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

    public async ValueTask<Stream> OpenCheckpointAsync(string path, CancellationToken cancellationToken)
    {
        var normalizedPath = ValidateFilePath(path);
        EnsureConnected();
        await EnsureParentDirectoriesAsync(normalizedPath, cancellationToken).ConfigureAwait(false);
        if (await GetEntryAsync(normalizedPath, cancellationToken).ConfigureAwait(false) is not { Kind: FileEntryKind.File })
        {
            throw new RemoteFileException(RemoteFileError.NotFound, "The SFTP transfer checkpoint is unavailable.");
        }

        try
        {
            return await _client.OpenAsync(normalizedPath, FileMode.Open, FileAccess.ReadWrite, cancellationToken)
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
            await _client.CreateDirectoryAsync(normalizedPath, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException exception)
        {
            throw Unconfirmed("create directory", normalizedPath, exception);
        }
        catch (SftpPermissionDeniedException exception)
        {
            throw MapFileException("create directory", normalizedPath, exception);
        }
        catch (SftpPathNotFoundException exception)
        {
            throw MapFileException("create directory", normalizedPath, exception);
        }
        catch (SftpException exception) when (
            exception.StatusCode == StatusCode.OperationUnsupported)
        {
            throw MapFileException("create directory", normalizedPath, exception);
        }
        catch (SftpException exception) when (
            exception.StatusCode is StatusCode.NoConnection or StatusCode.ConnectionLost)
        {
            throw Unconfirmed("create directory", normalizedPath, exception);
        }
        catch (SshConnectionException exception)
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
        if (mode == FilePublishMode.Replace)
        {
            throw WriteUnsupported();
        }

        if (mode != FilePublishMode.FailIfExists)
        {
            throw new ArgumentOutOfRangeException(nameof(mode));
        }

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

        try
        {
            await _client
                .RenameFileAsync(normalizedSource, normalizedDestination, cancellationToken)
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
            await _client.DeleteFileAsync(normalizedPath, cancellationToken)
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
        if (mode == FilePublishMode.Replace)
        {
            throw WriteUnsupported();
        }

        if (mode != FilePublishMode.FailIfExists)
        {
            throw new ArgumentOutOfRangeException(nameof(mode));
        }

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
            await _client
                .RenameFileAsync(
                    normalizedSource,
                    normalizedDestination,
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
            await _client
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

        var permissionDigits = checked(
            (short)PosixPermissionRules.ToOctalDigits(mode));
        try
        {
            await Task.Run(
                    () => _client.ChangePermissions(
                        normalizedPath,
                        permissionDigits),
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
            await Task.Run(_client.Dispose).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            errors.Add(exception);
        }

        foreach (var resource in _ownedResources)
        {
            try
            {
                resource.Dispose();
            }
            catch (Exception exception)
            {
                errors.Add(exception);
            }
        }

        if (errors.Count > 0)
        {
            throw new AggregateException("SFTP session cleanup failed.", errors);
        }
    }

    private void EnsureConnected()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (!_client.IsConnected)
        {
            throw new HostConnectionException(HostConnectionError.Disconnected, "The SFTP session is disconnected.");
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

    private static RemoteFileException WriteUnsupported()
    {
        return new RemoteFileException(
            RemoteFileError.Unsupported,
            "Remote SFTP replacement writes are unavailable.");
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

    private static RemoteFileException MapFileException(string operation, string path, Exception exception)
    {
        var error = exception switch
        {
            SftpPathNotFoundException => RemoteFileError.NotFound,
            SftpPermissionDeniedException => RemoteFileError.PermissionDenied,
            SftpException { StatusCode: StatusCode.NoSuchFile } => RemoteFileError.NotFound,
            SftpException { StatusCode: StatusCode.PermissionDenied } => RemoteFileError.PermissionDenied,
            SftpException { StatusCode: StatusCode.OperationUnsupported } => RemoteFileError.Unsupported,
            SftpException { StatusCode: StatusCode.NoConnection or StatusCode.ConnectionLost } =>
                RemoteFileError.Disconnected,
            SshConnectionException => RemoteFileError.Disconnected,
            SftpException => RemoteFileError.Io,
            IOException => RemoteFileError.Io,
            _ => RemoteFileError.Io,
        };
        return new RemoteFileException(error, $"SFTP {operation} failed for '{path}'.", exception);
    }

}
