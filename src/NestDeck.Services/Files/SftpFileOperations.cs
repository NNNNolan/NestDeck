using NestDeck.Core.Connections;
using NestDeck.Core.Files;
using NestDeck.Transfers;

namespace NestDeck.Services.Files;

/// <summary>
/// Performs guarded file and directory operations on an authenticated SFTP session.
/// </summary>
/// <remarks>
/// The service validates the selected snapshot and every known POSIX ancestor before mutation.
/// It cannot bind the checks to the eventual open/rename/delete server operation, so a server-side
/// replacement between validation and mutation remains a TOCTOU risk.
/// </remarks>
public sealed class SftpFileOperations
{
    private const int MaximumDeleteDepth = 64;
    private const int MaximumDeleteEntries = 20_000;
    private static readonly TimeSpan VerificationTimeout = TimeSpan.FromSeconds(5);
    private readonly FileCopier _copier;

    public SftpFileOperations(FileCopier copier)
    {
        _copier = copier ?? throw new ArgumentNullException(nameof(copier));
    }

    public bool Supports(ISftpDirectorySession? session)
    {
        return session is IFileStorage { PathStyle: FilePathStyle.Posix };
    }

    public async ValueTask DeleteFileAsync(
        ISftpDirectorySession session,
        string directoryPath,
        FileEntry selectedFile,
        CancellationToken cancellationToken,
        Action<string>? onDeleted = null,
        Action<string>? onDeleting = null)
    {
        var storage = GetStorage(session);
        var sourcePath = ValidateSelection(directoryPath, selectedFile);
        EnsureConnected(session);
        await EnsureKnownDirectoryChainAsync(
                storage,
                FilePathRules.GetDirectoryName(sourcePath, FilePathStyle.Posix),
                cancellationToken)
            .ConfigureAwait(false);
        if (selectedFile.Kind == FileEntryKind.Directory)
        {
            await ReadSelectedAsync(
                    storage,
                    selectedFile,
                    FileEntryKind.Directory,
                    cancellationToken)
                .ConfigureAwait(false);
            EnsureConnected(session);
            cancellationToken.ThrowIfCancellationRequested();
            var directoryStorage = GetDirectoryStorage(session);
            await DeleteDirectoryTreeAsync(
                    directoryStorage,
                    sourcePath,
                    onDeleted,
                    onDeleting,
                    cancellationToken)
                .ConfigureAwait(false);
            await VerifyDeletedAsync(
                    storage,
                    sourcePath,
                    cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        await ReadSelectedAsync(
                storage,
                selectedFile,
                FileEntryKind.File,
                cancellationToken)
            .ConfigureAwait(false);
        EnsureConnected(session);
        cancellationToken.ThrowIfCancellationRequested();

        onDeleting?.Invoke(sourcePath);
        await DeleteFileEntryAsync(storage, sourcePath, cancellationToken)
            .ConfigureAwait(false);
        onDeleted?.Invoke(sourcePath);
        await VerifyDeletedAsync(
                storage,
                sourcePath,
                cancellationToken)
            .ConfigureAwait(false);
    }

    public async ValueTask<FileEntry> RenameFileAsync(
        ISftpDirectorySession session,
        string directoryPath,
        FileEntry selectedFile,
        string newName,
        CancellationToken cancellationToken)
    {
        var storage = GetStorage(session);
        var validatedDirectory = ValidateDirectoryPath(directoryPath);
        var sourcePath = ValidateSelection(validatedDirectory, selectedFile);
        FilePathRules.ValidateLeafName(newName);
        var destinationPath = FilePathRules.Combine(
            validatedDirectory,
            newName,
            FilePathStyle.Posix);
        if (string.Equals(sourcePath, destinationPath, StringComparison.Ordinal))
        {
            throw new ArgumentException(
                "The new name must differ from the current file name.",
                nameof(newName));
        }

        EnsureConnected(session);
        await EnsureKnownDirectoryChainAsync(
                storage,
                validatedDirectory,
                cancellationToken)
            .ConfigureAwait(false);
        var actual = await ReadSelectedAsync(
                storage,
                selectedFile,
                selectedFile.Kind,
                cancellationToken)
            .ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var existingDestination = await storage
            .GetEntryAsync(destinationPath, cancellationToken)
            .ConfigureAwait(false);
        if (existingDestination is not null)
        {
            throw new RemoteFileException(
                RemoteFileError.Conflict,
                $"The destination '{destinationPath}' already exists.");
        }

        EnsureConnected(session);
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            if (selectedFile.Kind == FileEntryKind.Directory)
            {
                var directoryStorage = GetDirectoryStorage(session);
                await directoryStorage
                    .RenameDirectoryAsync(
                        sourcePath,
                        destinationPath,
                        FilePublishMode.FailIfExists,
                        cancellationToken)
                    .ConfigureAwait(false);
            }
            else
            {
                await storage
                    .RenameAsync(
                        sourcePath,
                        destinationPath,
                        FilePublishMode.FailIfExists,
                        cancellationToken)
                    .ConfigureAwait(false);
            }
        }
        catch (ArgumentException)
        {
            throw;
        }
        catch (OperationCanceledException exception)
        {
            throw CommitUnconfirmed("rename", destinationPath, exception);
        }
        catch (RemoteFileException exception) when (IsDefinitiveFailure(exception.Error))
        {
            throw;
        }
        catch (Exception exception)
        {
            throw CommitUnconfirmed("rename", destinationPath, exception);
        }

        var (renamed, original) = await ReadRenameStateAsync(
                storage,
                destinationPath,
                sourcePath,
                cancellationToken)
            .ConfigureAwait(false);
        if (renamed is null ||
            original is not null ||
            !string.Equals(renamed.Path, destinationPath, StringComparison.Ordinal) ||
            renamed.Kind != selectedFile.Kind ||
            selectedFile.Kind == FileEntryKind.File &&
            (renamed.Size != actual.Size ||
             renamed.LastWriteTimeUtc != actual.LastWriteTimeUtc))
        {
            throw CommitUnconfirmed(
                "rename verification",
                destinationPath,
                innerException: null);
        }

        return renamed;
    }

    public async ValueTask<FileEntry> CreateDirectoryAsync(
        ISftpDirectorySession session,
        string sourceDirectory,
        string leafName,
        CancellationToken cancellationToken)
    {
        var storage = GetStorage(session);
        var validatedDirectory = ValidateDirectoryPath(sourceDirectory);
        FilePathRules.ValidateLeafName(leafName);
        var destinationPath = FilePathRules.Combine(
            validatedDirectory,
            leafName,
            FilePathStyle.Posix);
        EnsureConnected(session);
        await EnsureKnownDirectoryChainAsync(
                storage,
                validatedDirectory,
                cancellationToken)
            .ConfigureAwait(false);
        var existing = await storage
            .GetEntryAsync(destinationPath, cancellationToken)
            .ConfigureAwait(false);
        if (existing is not null)
        {
            throw new RemoteFileException(
                RemoteFileError.Conflict,
                $"The directory '{destinationPath}' already exists.");
        }

        EnsureConnected(session);
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            await storage
                .EnsureDirectoryAsync(destinationPath, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (ArgumentException)
        {
            throw;
        }
        catch (OperationCanceledException exception)
        {
            throw CommitUnconfirmed("create directory", destinationPath, exception);
        }
        catch (RemoteFileException exception) when (IsDefinitiveFailure(exception.Error))
        {
            throw;
        }
        catch (Exception exception)
        {
            throw CommitUnconfirmed("create directory", destinationPath, exception);
        }

        return await VerifyDirectoryCreatedAsync(
                storage,
                destinationPath,
                cancellationToken)
            .ConfigureAwait(false);
    }

    public async ValueTask<FileEntry> SetPermissionsAsync(
        ISftpDirectorySession session,
        string directoryPath,
        FileEntry selected,
        UnixFileMode requestedMode,
        CancellationToken cancellationToken)
    {
        var storage = GetStorage(session);
        var permissionStorage = GetPermissionStorage(session);
        var sourcePath = ValidateSelection(directoryPath, selected);
        PosixPermissionRules.Validate(requestedMode);
        if (selected.UnixMode is null)
        {
            throw new RemoteFileException(
                RemoteFileError.Unsupported,
                "The selected entry has no POSIX permissions.");
        }

        EnsureConnected(session);
        await EnsureKnownDirectoryChainAsync(
                storage,
                FilePathRules.GetDirectoryName(sourcePath, FilePathStyle.Posix),
                cancellationToken)
            .ConfigureAwait(false);
        var actual = await ReadSelectedAsync(
                storage,
                selected,
                selected.Kind,
                cancellationToken)
            .ConfigureAwait(false);
        if (actual.UnixMode is null)
        {
            throw new RemoteFileException(
                RemoteFileError.Unsupported,
                "The selected entry has no POSIX permissions.");
        }

        if (actual.UnixMode != selected.UnixMode ||
            actual.UserId != selected.UserId ||
            actual.GroupId != selected.GroupId)
        {
            throw new RemoteFileException(
                RemoteFileError.Conflict,
                $"The selected entry '{sourcePath}' metadata changed.");
        }

        EnsureConnected(session);
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            await permissionStorage
                .SetPermissionsAsync(
                    sourcePath,
                    requestedMode,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (ArgumentException)
        {
            throw;
        }
        catch (OperationCanceledException exception)
        {
            throw CommitUnconfirmed("permissions", sourcePath, exception);
        }
        catch (RemoteFileException exception) when (IsDefinitiveFailure(exception.Error))
        {
            throw;
        }
        catch (Exception exception)
        {
            throw CommitUnconfirmed("permissions", sourcePath, exception);
        }

        return await VerifyPermissionsAsync(
                storage,
                actual,
                requestedMode,
                cancellationToken)
            .ConfigureAwait(false);
    }

    public async ValueTask<FileCopyResult> CopyFileAsync(
        ISftpDirectorySession session,
        string sourceDirectoryPath,
        FileEntry selectedFile,
        string destinationDirectoryPath,
        IProgress<long>? progress,
        CancellationToken cancellationToken)
    {
        var storage = GetStorage(session);
        var sourcePath = ValidateSelection(sourceDirectoryPath, selectedFile);
        if (selectedFile.Kind != FileEntryKind.File)
        {
            throw new RemoteFileException(
                RemoteFileError.Unsupported,
                "Only regular files can be copied.");
        }

        var validatedDestinationDirectory =
            ValidateDirectoryPath(destinationDirectoryPath);
        EnsureConnected(session);
        await EnsureKnownDirectoryChainAsync(
                storage,
                FilePathRules.GetDirectoryName(sourcePath, FilePathStyle.Posix),
                cancellationToken)
            .ConfigureAwait(false);
        await EnsureKnownDirectoryChainAsync(
                storage,
                validatedDestinationDirectory,
                cancellationToken)
            .ConfigureAwait(false);
        var actual = await ReadSelectedAsync(
                storage,
                selectedFile,
                FileEntryKind.File,
                cancellationToken)
            .ConfigureAwait(false);
        var destinationPath = FilePathRules.Combine(
            validatedDestinationDirectory,
            actual.Name,
            FilePathStyle.Posix);
        var existingTarget = await storage
            .GetEntryAsync(destinationPath, cancellationToken)
            .ConfigureAwait(false);
        if (existingTarget is not null)
        {
            throw new FileCopyException(
                FileCopyFailure.Conflict,
                $"The destination '{destinationPath}' already exists.",
                destinationPath);
        }

        EnsureConnected(session);
        cancellationToken.ThrowIfCancellationRequested();

        return await _copier
            .CopyAsync(
                new FileCopyRequest(
                    storage,
                    sourcePath,
                    storage,
                    validatedDestinationDirectory,
                    actual.Name,
                    actual.LastWriteTimeUtc,
                    actual.Size),
                progress,
                cancellationToken)
            .ConfigureAwait(false);
    }

    private static IFileStorage GetStorage(ISftpDirectorySession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (session is not IFileStorage storage ||
            storage.PathStyle != FilePathStyle.Posix)
        {
            throw new RemoteFileException(
                RemoteFileError.Unsupported,
                "The SFTP session does not expose POSIX file operations.");
        }

        return storage;
    }

    private static IFileDirectoryStorage GetDirectoryStorage(
        ISftpDirectorySession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (session is not IFileDirectoryStorage
            {
                PathStyle: FilePathStyle.Posix,
            } storage)
        {
            throw new RemoteFileException(
                RemoteFileError.Unsupported,
                "The SFTP session does not expose directory mutations.");
        }

        return storage;
    }

    private static IPosixPermissionStorage GetPermissionStorage(
        ISftpDirectorySession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (session is not IPosixPermissionStorage
            {
                PathStyle: FilePathStyle.Posix,
            } storage)
        {
            throw new RemoteFileException(
                RemoteFileError.Unsupported,
                "The SFTP session does not expose POSIX permission changes.");
        }

        return storage;
    }

    private static void EnsureConnected(ISftpDirectorySession session)
    {
        if (!session.IsConnected)
        {
            throw new RemoteFileException(
                RemoteFileError.Disconnected,
                "The SFTP session is not connected.");
        }
    }

    private static string ValidateSelection(
        string directoryPath,
        FileEntry selectedFile)
    {
        ArgumentNullException.ThrowIfNull(selectedFile);
        var validatedDirectory = ValidateDirectoryPath(directoryPath);
        FilePathRules.ValidateLeafName(selectedFile.Name);
        if (selectedFile.Kind is not (FileEntryKind.File or FileEntryKind.Directory))
        {
            throw new RemoteFileException(
                RemoteFileError.Unsupported,
                "Only regular files and directories are supported.");
        }

        if (selectedFile.Kind == FileEntryKind.File && selectedFile.Size < 0)
        {
            throw new ArgumentException(
                "The selected file size is invalid.",
                nameof(selectedFile));
        }

        var expectedPath = FilePathRules.Combine(
            validatedDirectory,
            selectedFile.Name,
            FilePathStyle.Posix);
        ValidateAbsolutePosixPath(selectedFile.Path, nameof(selectedFile));
        if (!string.Equals(selectedFile.Path, expectedPath, StringComparison.Ordinal))
        {
            throw new ArgumentException(
                "The selected file must be a direct child of the source directory.",
                nameof(selectedFile));
        }

        return selectedFile.Path;
    }

    private static string ValidateDirectoryPath(string directoryPath)
    {
        ValidateAbsolutePosixPath(directoryPath, nameof(directoryPath));
        if (directoryPath.Length > 1 && directoryPath.EndsWith('/'))
        {
            throw new ArgumentException(
                "The directory path must not end with a separator.",
                nameof(directoryPath));
        }

        return directoryPath;
    }

    private static void ValidateAbsolutePosixPath(string path, string parameterName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path, parameterName);
        if (path[0] != '/' ||
            path.IndexOf('\0') >= 0 ||
            path.Any(char.IsControl) ||
            path.Contains("//", StringComparison.Ordinal))
        {
            throw new ArgumentException(
                "The path must be an absolute POSIX path.",
                parameterName);
        }

        if (path == "/")
        {
            return;
        }

        if (path.EndsWith('/') ||
            path[1..].Split('/').Any(segment => segment is "." or ".."))
        {
            throw new ArgumentException(
                "The path must not contain relative segments.",
                parameterName);
        }
    }

    private static async ValueTask EnsureKnownDirectoryChainAsync(
        IFileStorage storage,
        string directoryPath,
        CancellationToken cancellationToken)
    {
        var current = "/";
        await EnsureDirectoryAsync(storage, current, cancellationToken)
            .ConfigureAwait(false);
        if (directoryPath == "/")
        {
            return;
        }

        foreach (var segment in directoryPath[1..].Split('/'))
        {
            current = current == "/" ? "/" + segment : current + "/" + segment;
            await EnsureDirectoryAsync(storage, current, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private static async ValueTask EnsureDirectoryAsync(
        IFileStorage storage,
        string path,
        CancellationToken cancellationToken)
    {
        var entry = await storage.GetEntryAsync(path, cancellationToken)
            .ConfigureAwait(false);
        if (entry is null)
        {
            throw new RemoteFileException(
                RemoteFileError.NotFound,
                $"The directory '{path}' does not exist.");
        }

        if (!string.Equals(entry.Path, path, StringComparison.Ordinal) ||
            entry.Kind != FileEntryKind.Directory)
        {
            throw new RemoteFileException(
                RemoteFileError.Unsupported,
                $"The path '{path}' is not a known regular directory.");
        }
    }

    private static async ValueTask<FileEntry> ReadSelectedAsync(
        IFileStorage storage,
        FileEntry selectedFile,
        FileEntryKind expectedKind,
        CancellationToken cancellationToken)
    {
        var actual = await storage.GetEntryAsync(
                selectedFile.Path,
                cancellationToken)
            .ConfigureAwait(false);
        if (actual is null)
        {
            throw new RemoteFileException(
                RemoteFileError.NotFound,
                $"The selected file '{selectedFile.Path}' does not exist.");
        }

        if (!string.Equals(actual.Path, selectedFile.Path, StringComparison.Ordinal) ||
            actual.Kind != expectedKind)
        {
            throw new RemoteFileException(
                RemoteFileError.Unsupported,
                $"The path '{selectedFile.Path}' no longer has the selected kind.");
        }

        if (expectedKind == FileEntryKind.File &&
            (actual.Size != selectedFile.Size ||
             actual.LastWriteTimeUtc != selectedFile.LastWriteTimeUtc))
        {
            throw new RemoteFileException(
                RemoteFileError.Conflict,
                $"The selected file '{selectedFile.Path}' changed.");
        }

        return actual;
    }

    private static async ValueTask DeleteDirectoryTreeAsync(
        IFileDirectoryStorage storage,
        string directoryPath,
        Action<string>? onDeleted,
        Action<string>? onDeleting,
        CancellationToken cancellationToken)
    {
        var budget = new DeleteBudget(MaximumDeleteEntries, onDeleted, onDeleting);
        try
        {
            await DeleteDirectoryContentsAsync(
                    storage,
                    directoryPath,
                    depth: 0,
                    budget,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            if ((!budget.MutationStarted &&
                 !(exception is AggregateException aggregate && aggregate.Flatten().InnerExceptions.Any(
                     failure => failure is RemoteFileException { Error: RemoteFileError.Unconfirmed }))) ||
                exception is RemoteFileException
                {
                    Error: RemoteFileError.Unconfirmed,
                })
            {
                throw;
            }

            throw CommitUnconfirmed(
                "delete directory tree",
                directoryPath,
                exception);
        }
    }

    private static async ValueTask DeleteDirectoryContentsAsync(
        IFileDirectoryStorage storage,
        string directoryPath,
        int depth,
        DeleteBudget budget,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        IReadOnlyList<FileEntry> children;
        try
        {
            children = await storage.ListAsync(directoryPath, cancellationToken)
                .ConfigureAwait(false);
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
            throw new RemoteFileException(
                RemoteFileError.Io,
                $"The SFTP directory '{directoryPath}' could not be listed.",
                exception);
        }

        if (children is null)
        {
            throw new RemoteFileException(
                RemoteFileError.Unsupported,
                $"The SFTP directory '{directoryPath}' returned an invalid listing.");
        }

        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var listed in children)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ValidateListedChild(listed, directoryPath);
            if (!names.Add(listed.Name))
            {
                throw new RemoteFileException(
                    RemoteFileError.Unsupported,
                    $"The SFTP directory '{directoryPath}' returned duplicate names.");
            }

            if (--budget.Remaining < 0)
            {
                throw new RemoteFileException(
                    RemoteFileError.Unsupported,
                    "The SFTP directory tree contains too many entries.");
            }
        }

        var pending = new List<Task>(4);
        Exception? failure = null;
        try
        {
            foreach (var listed in children)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (pending.FirstOrDefault(task => task.IsCompleted && !task.IsCompletedSuccessfully) is { } completed)
                {
                    pending.Remove(completed);
                    await completed.ConfigureAwait(false);
                }
                switch (listed.Kind)
                {
                    case FileEntryKind.Directory:
                        await WaitPendingAsync().ConfigureAwait(false);
                        await ReadCurrentChildAsync(listed).ConfigureAwait(false);
                        if (depth >= MaximumDeleteDepth)
                        {
                            throw new RemoteFileException(
                                RemoteFileError.Unsupported,
                                "The SFTP directory tree is too deep.");
                        }

                        await DeleteDirectoryContentsAsync(
                                storage,
                                listed.Path,
                                depth + 1,
                                budget,
                                cancellationToken)
                            .ConfigureAwait(false);
                        break;
                    case FileEntryKind.File:
                    case FileEntryKind.SymbolicLink:
                        var deletion = DeleteChildAsync(listed);
                        if (deletion.IsCompleted)
                        {
                            await deletion.ConfigureAwait(false);
                        }
                        else
                        {
                            pending.Add(deletion);
                            if (pending.Count == 4)
                            {
                                await WaitPendingAsync().ConfigureAwait(false);
                            }
                        }
                        break;
                    default:
                        throw new RemoteFileException(
                            RemoteFileError.Unsupported,
                            $"The SFTP entry '{listed.Path}' has an unsupported type.");
                }
            }
        }
        catch (Exception exception)
        {
            failure = exception;
        }

        try
        {
            await WaitPendingAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            failure = failure is null ? exception : new AggregateException(failure, exception);
        }
        if (failure is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        }

        cancellationToken.ThrowIfCancellationRequested();
        budget.StartDeletion(directoryPath);
        await DeleteDirectoryEntryAsync(
                storage,
                directoryPath,
                cancellationToken)
            .ConfigureAwait(false);
        budget.RecordDeletion(directoryPath);

        async Task WaitPendingAsync()
        {
            var completion = Task.WhenAll(pending);
            pending.Clear();
            try
            {
                await completion.ConfigureAwait(false);
            }
            catch when (completion.Exception is { InnerExceptions.Count: > 1 })
            {
                throw completion.Exception;
            }
        }

        async Task DeleteChildAsync(FileEntry listed)
        {
            cancellationToken.ThrowIfCancellationRequested();
            budget.StartDeletion(listed.Path);
            await ReadCurrentChildAsync(listed).ConfigureAwait(false);
            var path = listed.Path;
            await DeleteFileEntryAsync(storage, path, cancellationToken).ConfigureAwait(false);
            budget.RecordDeletion(path);
        }

        async Task ReadCurrentChildAsync(FileEntry listed)
        {
            FileEntry? actual;
            try
            {
                actual = await storage.GetEntryAsync(listed.Path, cancellationToken).ConfigureAwait(false);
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
                throw new RemoteFileException(RemoteFileError.Io,
                    $"The SFTP entry '{listed.Path}' could not be re-read.", exception);
            }

            if (actual is null || !string.Equals(actual.Path, listed.Path, StringComparison.Ordinal) ||
                actual.Kind != listed.Kind)
            {
                throw new RemoteFileException(RemoteFileError.Conflict,
                    $"The SFTP entry '{listed.Path}' changed during deletion.");
            }
        }
    }

    private static void ValidateListedChild(
        FileEntry? child,
        string directoryPath)
    {
        if (child is null)
        {
            throw new RemoteFileException(
                RemoteFileError.Unsupported,
                $"The SFTP directory '{directoryPath}' returned an empty entry.");
        }

        string expectedPath;
        try
        {
            expectedPath = FilePathRules.Combine(
                directoryPath,
                child.Name,
                FilePathStyle.Posix);
        }
        catch (ArgumentException exception)
        {
            throw new RemoteFileException(
                RemoteFileError.Unsupported,
                $"The SFTP directory '{directoryPath}' returned an invalid name.",
                exception);
        }

        if (!string.Equals(child.Path, expectedPath, StringComparison.Ordinal) ||
            child.Kind is not (
                FileEntryKind.File or
                FileEntryKind.Directory or
                FileEntryKind.SymbolicLink))
        {
            throw new RemoteFileException(
                RemoteFileError.Unsupported,
                $"The SFTP directory '{directoryPath}' returned an invalid child.");
        }
    }

    private static async ValueTask DeleteFileEntryAsync(
        IFileStorage storage,
        string path,
        CancellationToken cancellationToken)
    {
        try
        {
            await storage.DeleteFileAsync(path, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (ArgumentException)
        {
            throw;
        }
        catch (OperationCanceledException exception)
        {
            throw CommitUnconfirmed("delete", path, exception);
        }
        catch (RemoteFileException exception) when (IsDefinitiveFailure(exception.Error))
        {
            throw;
        }
        catch (Exception exception)
        {
            throw CommitUnconfirmed("delete", path, exception);
        }
    }

    private static async ValueTask DeleteDirectoryEntryAsync(
        IFileDirectoryStorage storage,
        string path,
        CancellationToken cancellationToken)
    {
        try
        {
            await storage.DeleteDirectoryAsync(path, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (ArgumentException)
        {
            throw;
        }
        catch (OperationCanceledException exception)
        {
            throw CommitUnconfirmed("delete directory", path, exception);
        }
        catch (RemoteFileException exception) when (IsDefinitiveFailure(exception.Error))
        {
            throw;
        }
        catch (Exception exception)
        {
            throw CommitUnconfirmed("delete directory", path, exception);
        }
    }

    private static async ValueTask VerifyDeletedAsync(
        IFileStorage storage,
        string path,
        CancellationToken cancellationToken)
    {
        FileEntry? entry;
        try
        {
            using var timeout = CreateVerificationCancellation(cancellationToken);
            entry = await storage.GetEntryAsync(path, timeout.Token)
                .ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            throw CommitUnconfirmed("delete verification", path, exception);
        }

        if (entry is not null)
        {
            throw CommitUnconfirmed("delete verification", path, innerException: null);
        }
    }

    private static async ValueTask<FileEntry> VerifyDirectoryCreatedAsync(
        IFileStorage storage,
        string path,
        CancellationToken cancellationToken)
    {
        FileEntry? created;
        try
        {
            using var timeout = CreateVerificationCancellation(cancellationToken);
            created = await storage.GetEntryAsync(path, timeout.Token)
                .ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            throw CommitUnconfirmed("create directory verification", path, exception);
        }

        if (created is null ||
            !string.Equals(created.Path, path, StringComparison.Ordinal) ||
            created.Kind != FileEntryKind.Directory)
        {
            throw CommitUnconfirmed(
                "create directory verification",
                path,
                innerException: null);
        }

        return created;
    }

    private static async ValueTask<FileEntry> VerifyPermissionsAsync(
        IFileStorage storage,
        FileEntry original,
        UnixFileMode requestedMode,
        CancellationToken cancellationToken)
    {
        FileEntry? changed;
        try
        {
            using var timeout = CreateVerificationCancellation(cancellationToken);
            changed = await storage.GetEntryAsync(original.Path, timeout.Token)
                .ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            throw CommitUnconfirmed("permissions verification", original.Path, exception);
        }

        var requestedBits = (int)requestedMode & PosixPermissionRules.ValidMask;
        var changedBits = changed?.UnixMode is { } mode
            ? (int)mode & PosixPermissionRules.ValidMask
            : -1;
        if (changed is null ||
            !string.Equals(changed.Path, original.Path, StringComparison.Ordinal) ||
            changed.Kind != original.Kind ||
            changedBits != requestedBits ||
            changed.UserId != original.UserId ||
            changed.GroupId != original.GroupId)
        {
            throw CommitUnconfirmed(
                "permissions verification",
                original.Path,
                innerException: null);
        }

        return changed;
    }

    private static async ValueTask<(FileEntry? Renamed, FileEntry? Original)>
        ReadRenameStateAsync(
        IFileStorage storage,
        string destinationPath,
        string sourcePath,
        CancellationToken cancellationToken)
    {
        try
        {
            using var timeout = CreateVerificationCancellation(cancellationToken);
            var renamed = await storage.GetEntryAsync(destinationPath, timeout.Token)
                .ConfigureAwait(false);
            var original = await storage.GetEntryAsync(sourcePath, timeout.Token)
                .ConfigureAwait(false);
            return (renamed, original);
        }
        catch (Exception exception)
        {
            throw CommitUnconfirmed("rename verification", destinationPath, exception);
        }
    }

    private static CancellationTokenSource CreateVerificationCancellation(
        CancellationToken cancellationToken)
    {
        var timeout = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken);
        timeout.CancelAfter(VerificationTimeout);
        return timeout;
    }

    private static bool IsDefinitiveFailure(RemoteFileError error)
    {
        return error is
            RemoteFileError.NotFound or
            RemoteFileError.PermissionDenied or
            RemoteFileError.Conflict or
            RemoteFileError.Unsupported;
    }

    private static RemoteFileException CommitUnconfirmed(
        string operation,
        string path,
        Exception? innerException)
    {
        return new RemoteFileException(
            RemoteFileError.Unconfirmed,
            $"The SFTP {operation} result for '{path}' could not be confirmed.",
            innerException);
    }

    private sealed class DeleteBudget(int remaining, Action<string>? onDeleted, Action<string>? onDeleting)
    {
        public int Remaining { get; set; } = remaining;

        public bool MutationStarted { get; private set; }

        public void StartDeletion(string path) => onDeleting?.Invoke(path);

        public void RecordDeletion(string path)
        {
            MutationStarted = true;
            onDeleted?.Invoke(path);
        }
    }
}
