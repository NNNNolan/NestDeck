using Avalonia;
using Remote.Core.Connections;
using Remote.Core.Files;
using Remote.Core.Hosts;
using Remote.UI.Models.Sftp;
using Remote.UI.Views.Sftp;

namespace Remote.UI.Tests;

internal sealed class UiSftpConnectionFactory : ISftpConnectionFactory
{
    private readonly Queue<Step> _steps = [];
    private readonly object _gate = new();

    public int ConnectCount { get; private set; }

    public HostProfile? LastHost { get; private set; }

    public IReadOnlyList<UiSftpDirectorySession> Sessions
    {
        get
        {
            lock (_gate)
            {
                return _sessions.ToArray();
            }
        }
    }

    private readonly List<UiSftpDirectorySession> _sessions = [];

    public void EnqueueSession(UiSftpDirectorySession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        Enqueue((_, _, _) =>
            ValueTask.FromResult<ISftpDirectorySession>(session));
    }

    public void EnqueueFailure(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        Enqueue((_, _, _) =>
            ValueTask.FromException<ISftpDirectorySession>(exception));
    }

    public void Enqueue(Step step)
    {
        ArgumentNullException.ThrowIfNull(step);
        lock (_gate)
        {
            _steps.Enqueue(step);
        }
    }

    public async ValueTask<ISftpDirectorySession> ConnectSftpAsync(
        HostProfile host,
        ISshConnectionInteraction interaction,
        CancellationToken cancellationToken)
    {
        Step step;
        lock (_gate)
        {
            if (!_steps.TryDequeue(out step!))
            {
                throw new InvalidOperationException(
                    "No SFTP connection step was configured.");
            }

            ConnectCount++;
            LastHost = host;
        }

        cancellationToken.ThrowIfCancellationRequested();
        var session = await step(host, interaction, cancellationToken);
        if (session is UiSftpDirectorySession recorded)
        {
            lock (_gate)
            {
                _sessions.Add(recorded);
            }
        }

        return session;
    }
}

internal sealed class UiFileOperationPrompt : IFileOperationPrompt
{
    public bool DeleteApproved { get; set; } = true;

    public string? RenameName { get; set; }

    public string? NewFolderName { get; set; }

    public string? CopyDestination { get; set; }

    public Task<bool> ConfirmDeleteAsync(
        Visual owner,
        FileOperationContext context)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(context);
        return Task.FromResult(DeleteApproved);
    }

    public Task<string?> RequestRenameAsync(
        Visual owner,
        FileOperationContext context)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(context);
        return Task.FromResult(RenameName);
    }

    public Task<string?> RequestNewFolderAsync(
        Visual owner,
        FileOperationContext context)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(context);
        return Task.FromResult(NewFolderName);
    }

    public Task<string?> RequestCopyDestinationAsync(
        Visual owner,
        FileOperationContext context)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(context);
        return Task.FromResult(CopyDestination);
    }
}

internal delegate ValueTask<ISftpDirectorySession> Step(
    HostProfile host,
    ISshConnectionInteraction interaction,
    CancellationToken cancellationToken);

internal sealed class UiSftpDirectorySession :
    ISftpDirectorySession,
    IFileDirectoryStorage,
    IPosixPermissionStorage
{
    private readonly object _gate = new();
    private readonly Dictionary<string, IReadOnlyList<FileEntry>> _entries =
        new(StringComparer.Ordinal);
    private readonly Dictionary<string, FileEntry> _entriesByPath =
        new(StringComparer.Ordinal);
    private readonly Dictionary<string, byte[]> _fileContents =
        new(StringComparer.Ordinal);
    private readonly Dictionary<string, Exception> _failures =
        new(StringComparer.Ordinal);
    private readonly List<string> _listedPaths = [];
    private readonly List<string> _deletedPaths = [];
    private readonly List<(
        string SourcePath,
        string DestinationPath,
        FilePublishMode Mode)> _renames = [];
    private int _permissionWriteCount;
    private int _disposed;

    public string DisplayName => "test SFTP";
    public bool SupportsReplace { get; init; }

    public FilePathStyle PathStyle => FilePathStyle.Posix;

    public string WorkingDirectory { get; set; } = "/home/operator";

    public bool IsConnected => Volatile.Read(ref _disposed) == 0;

    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public TaskCompletionSource? DisposeGate { get; set; }

    public TaskCompletionSource? ListGate { get; set; }

    public string? ListGatePath { get; set; }

    public bool ListGateIgnoresCancellation { get; set; }

    public TaskCompletionSource? PermissionWriteStarted { get; set; }

    public TaskCompletionSource? PermissionWriteGate { get; set; }

    public TaskCompletionSource? PermissionCancellationRequested { get; set; }

    public TaskCompletionSource? PermissionCommitted { get; set; }

    public TaskCompletionSource? PermissionReturnGate { get; set; }

    public Exception? PermissionExceptionAfterApply { get; set; }

    public Exception? DirectoryExceptionAfterApply { get; set; }

    public int DirectoryWriteCount { get; private set; }

    public int PermissionWriteCount =>
        Volatile.Read(ref _permissionWriteCount);

    public void SetEntries(string path, params FileEntry[] entries)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(entries);
        lock (_gate)
        {
            _entries[path] = entries;
            RebuildEntryIndex();
        }
    }

    public void SetFile(
        string path,
        params byte[] contents)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(contents);
        lock (_gate)
        {
            var entry = new FileEntry(
                path,
                FilePathRules.GetFileName(path, FilePathStyle.Posix),
                FileEntryKind.File,
                contents.Length,
                DateTimeOffset.UnixEpoch,
                "-rw-r--r--",
                1000,
                1000);
            _fileContents[path] = contents.ToArray();
            PutEntryLocked(entry);
        }
    }

    public byte[]? GetFileContents(string path)
    {
        lock (_gate)
        {
            return _fileContents.TryGetValue(path, out var contents)
                ? contents.ToArray()
                : null;
        }
    }

    public IReadOnlyList<string> DeletedPaths
    {
        get
        {
            lock (_gate)
            {
                return _deletedPaths.ToArray();
            }
        }
    }

    public IReadOnlyList<(
        string SourcePath,
        string DestinationPath,
        FilePublishMode Mode)> Renames
    {
        get
        {
            lock (_gate)
            {
                return _renames.ToArray();
            }
        }
    }

    public void Fail(string path, Exception exception)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(exception);
        lock (_gate)
        {
            _failures[path] = exception;
        }
    }

    public IReadOnlyList<string> ListedPaths
    {
        get
        {
            lock (_gate)
            {
                return _listedPaths.ToArray();
            }
        }
    }

    public int ListCallCount(string path)
    {
        lock (_gate)
        {
            return _listedPaths.Count(candidate =>
                string.Equals(candidate, path, StringComparison.Ordinal));
        }
    }

    public async ValueTask<IReadOnlyList<FileEntry>> ListAsync(
        string path,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        TaskCompletionSource? gate;
        lock (_gate)
        {
            _listedPaths.Add(path);
            if (_failures.TryGetValue(path, out var failure))
            {
                throw failure;
            }

            gate = ListGatePath == path ? ListGate : null;
        }

        if (gate is not null)
        {
            if (ListGateIgnoresCancellation)
            {
                await gate.Task.ConfigureAwait(true);
            }
            else
            {
                await gate.Task.WaitAsync(cancellationToken).ConfigureAwait(true);
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            return _entries.TryGetValue(path, out var configured)
                ? configured
                : [];
        }
    }

    public ValueTask<FileEntry?> GetEntryAsync(
        string path,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (_entriesByPath.TryGetValue(path, out var entry))
            {
                return ValueTask.FromResult<FileEntry?>(entry);
            }

            return ValueTask.FromResult<FileEntry?>(
                IsDirectoryPathLocked(path)
                    ? DirectoryEntry(path)
                    : null);
        }
    }

    public ValueTask<Stream> OpenReadAsync(
        string path,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (!_entriesByPath.TryGetValue(path, out var entry) ||
                entry.Kind != FileEntryKind.File)
            {
                throw new RemoteFileException(
                    RemoteFileError.NotFound,
                    "The file does not exist.");
            }

            var contents = _fileContents.TryGetValue(path, out var stored)
                ? stored
                : new byte[checked((int)entry.Size)];
            return ValueTask.FromResult<Stream>(
                new MemoryStream(contents, writable: false));
        }
    }

    public ValueTask EnsureDirectoryAsync(
        string path,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            DirectoryWriteCount++;
            _entries.TryAdd(path, []);
            PutEntryLocked(DirectoryEntry(path));
        }

        if (DirectoryExceptionAfterApply is { } failure)
        {
            throw failure;
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask<Stream> CreateNewAsync(
        string path,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (_entriesByPath.ContainsKey(path))
            {
                throw new RemoteFileException(
                    RemoteFileError.Conflict,
                    "The path already exists.");
            }

            _fileContents[path] = [];
            PutEntryLocked(new FileEntry(
                path,
                FilePathRules.GetFileName(path, FilePathStyle.Posix),
                FileEntryKind.File,
                0,
                DateTimeOffset.UnixEpoch,
                UserId: 1000,
                GroupId: 1000));
        }

        return ValueTask.FromResult<Stream>(
            new StorageWriteStream(this, path));
    }

    public ValueTask RenameAsync(
        string sourcePath,
        string destinationPath,
        FilePublishMode mode,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            _renames.Add((sourcePath, destinationPath, mode));
            if (mode != FilePublishMode.FailIfExists && !SupportsReplace)
            {
                throw new RemoteFileException(
                    RemoteFileError.Unsupported,
                    "Only FailIfExists is supported.");
            }

            if (mode == FilePublishMode.FailIfExists && _entriesByPath.ContainsKey(destinationPath))
            {
                throw new RemoteFileException(
                    RemoteFileError.Conflict,
                    "The destination exists.");
            }

            if (!_entriesByPath.TryGetValue(sourcePath, out var source) ||
                source.Kind != FileEntryKind.File)
            {
                throw new RemoteFileException(
                    RemoteFileError.NotFound,
                    "The source file does not exist.");
            }

            RemoveEntryLocked(sourcePath);
            if (_fileContents.Remove(sourcePath, out var contents))
            {
                _fileContents[destinationPath] = contents;
            }

            PutEntryLocked(source with
            {
                Path = destinationPath,
                Name = FilePathRules.GetFileName(
                    destinationPath,
                    FilePathStyle.Posix),
            });
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask RenameDirectoryAsync(
        string sourcePath,
        string destinationPath,
        FilePublishMode mode,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            _renames.Add((sourcePath, destinationPath, mode));
            if (mode != FilePublishMode.FailIfExists)
            {
                throw new RemoteFileException(
                    RemoteFileError.Unsupported,
                    "Only FailIfExists is supported.");
            }

            if (_entriesByPath.ContainsKey(destinationPath) ||
                IsDirectoryPathLocked(destinationPath))
            {
                throw new RemoteFileException(
                    RemoteFileError.Conflict,
                    "The destination exists.");
            }

            if (!_entriesByPath.TryGetValue(sourcePath, out var source) ||
                source.Kind != FileEntryKind.Directory)
            {
                throw new RemoteFileException(
                    RemoteFileError.NotFound,
                    "The source directory does not exist.");
            }

            var prefix = sourcePath + "/";
            var entries = _entries
                .Where(pair =>
                    string.Equals(pair.Key, sourcePath, StringComparison.Ordinal) ||
                    pair.Key.StartsWith(prefix, StringComparison.Ordinal))
                .ToArray();
            var indexed = _entriesByPath
                .Where(pair =>
                    string.Equals(pair.Key, sourcePath, StringComparison.Ordinal) ||
                    pair.Key.StartsWith(prefix, StringComparison.Ordinal))
                .ToArray();
            var contents = _fileContents
                .Where(pair =>
                    pair.Key.StartsWith(prefix, StringComparison.Ordinal))
                .ToArray();

            RemoveEntryLocked(sourcePath);
            foreach (var entry in indexed)
            {
                _entriesByPath.Remove(entry.Key);
            }

            foreach (var entry in contents)
            {
                _fileContents.Remove(entry.Key);
            }

            foreach (var entry in entries)
            {
                _entries.Remove(entry.Key);
            }

            foreach (var entry in entries)
            {
                var destinationEntryPath = ReplacePrefix(
                    entry.Key,
                    sourcePath,
                    destinationPath);
                _entries[destinationEntryPath] = entry.Value
                    .Select(candidate =>
                        MoveEntry(candidate, sourcePath, destinationPath))
                    .ToArray();
            }

            foreach (var entry in contents)
            {
                _fileContents[ReplacePrefix(
                    entry.Key,
                    sourcePath,
                    destinationPath)] = entry.Value;
            }

            PutEntryLocked(source with
            {
                Path = destinationPath,
                Name = FilePathRules.GetFileName(
                    destinationPath,
                    FilePathStyle.Posix),
            });
            RebuildEntryIndex();
        }

        return ValueTask.CompletedTask;
    }

    public Func<string, Task>? BeforeFileDelete { get; init; }

    public async ValueTask DeleteFileAsync(
        string path,
        CancellationToken cancellationToken)
    {
        if (BeforeFileDelete is { } beforeDelete)
        {
            await beforeDelete(path).WaitAsync(cancellationToken);
        }
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            _deletedPaths.Add(path);
            if (!_entriesByPath.TryGetValue(path, out var entry) ||
                entry.Kind != FileEntryKind.File)
            {
                throw new RemoteFileException(
                    RemoteFileError.NotFound,
                    "The file does not exist.");
            }

            RemoveEntryLocked(path);
            _fileContents.Remove(path);
        }
    }

    public Task? DirectoryDeleteGate { get; init; }

    public async ValueTask DeleteDirectoryAsync(
        string path,
        CancellationToken cancellationToken)
    {
        if (DirectoryDeleteGate is { } gate)
        {
            await gate.WaitAsync(cancellationToken);
        }
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            _deletedPaths.Add(path);
            if (!IsDirectoryPathLocked(path))
            {
                throw new RemoteFileException(
                    RemoteFileError.NotFound,
                    "The directory does not exist.");
            }

            var prefix = path + "/";
            foreach (var entryPath in _entriesByPath.Keys
                         .Where(candidate =>
                             string.Equals(
                                 candidate,
                                 path,
                                 StringComparison.Ordinal) ||
                             candidate.StartsWith(
                                 prefix,
                                 StringComparison.Ordinal))
                         .ToArray())
            {
                _entriesByPath.Remove(entryPath);
            }

            foreach (var entryPath in _fileContents.Keys
                         .Where(candidate =>
                             candidate.StartsWith(
                                 prefix,
                                 StringComparison.Ordinal))
                         .ToArray())
            {
                _fileContents.Remove(entryPath);
            }

            foreach (var entryPath in _entries.Keys
                         .Where(candidate =>
                             string.Equals(
                                 candidate,
                                 path,
                                 StringComparison.Ordinal) ||
                             candidate.StartsWith(
                                 prefix,
                                 StringComparison.Ordinal))
                         .ToArray())
            {
                _entries.Remove(entryPath);
            }

            RemoveEntryLocked(path);
        }
    }

    public async ValueTask SetPermissionsAsync(
        string path,
        UnixFileMode mode,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Interlocked.Increment(ref _permissionWriteCount);
        using var cancellationRequested = cancellationToken.Register(
            () => PermissionCancellationRequested?.TrySetResult());
        PermissionWriteStarted?.TrySetResult();
        if (PermissionWriteGate is { } writeGate)
        {
            await writeGate.Task.ConfigureAwait(true);
        }

        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (!_entriesByPath.TryGetValue(path, out var entry))
            {
                if (!IsDirectoryPathLocked(path))
                {
                    throw new RemoteFileException(
                        RemoteFileError.NotFound,
                        "The path does not exist.");
                }

                entry = DirectoryEntry(path);
            }

            var updated = entry with { UnixMode = mode };
            _entriesByPath[path] = updated;
            var parent = FilePathRules.GetDirectoryName(
                path,
                FilePathStyle.Posix);
            if (parent is not null &&
                _entries.TryGetValue(parent, out var siblings))
            {
                _entries[parent] = siblings
                    .Select(candidate =>
                        string.Equals(
                            candidate.Path,
                            path,
                            StringComparison.Ordinal)
                            ? updated
                            : candidate)
                    .ToArray();
            }
        }

        PermissionCommitted?.TrySetResult();
        if (PermissionExceptionAfterApply is { } exception)
        {
            throw exception;
        }

        if (PermissionReturnGate is { } returnGate)
        {
            await returnGate.Task.ConfigureAwait(true);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (DisposeGate is { } gate)
        {
            await gate.Task.ConfigureAwait(false);
        }
    }

    private void RebuildEntryIndex()
    {
        _entriesByPath.Clear();
        foreach (var entries in _entries.Values)
        {
            foreach (var entry in entries)
            {
                _entriesByPath[entry.Path] = entry;
            }
        }
    }

    private static string ReplacePrefix(
        string path,
        string sourcePath,
        string destinationPath)
    {
        return string.Equals(path, sourcePath, StringComparison.Ordinal)
            ? destinationPath
            : destinationPath + path[sourcePath.Length..];
    }

    private static FileEntry MoveEntry(
        FileEntry entry,
        string sourcePath,
        string destinationPath)
    {
        var path = ReplacePrefix(
            entry.Path,
            sourcePath,
            destinationPath);
        return entry with
        {
            Path = path,
            Name = FilePathRules.GetFileName(
                path,
                FilePathStyle.Posix),
        };
    }

    private bool IsDirectoryPathLocked(string path)
    {
        if (string.Equals(path, "/", StringComparison.Ordinal) ||
            _entries.ContainsKey(path) ||
            _entriesByPath.TryGetValue(path, out var entry) &&
            entry.Kind == FileEntryKind.Directory)
        {
            return true;
        }

        var prefix = path + "/";
        return _entries.Keys.Any(candidate =>
            candidate.StartsWith(prefix, StringComparison.Ordinal));
    }

    private void RemoveEntryLocked(string path)
    {
        _entriesByPath.Remove(path);
        var parent = FilePathRules.GetDirectoryName(
            path,
            FilePathStyle.Posix);
        if (parent is null ||
            !_entries.TryGetValue(parent, out var siblings))
        {
            return;
        }

        _entries[parent] = siblings
            .Where(entry =>
                !string.Equals(entry.Path, path, StringComparison.Ordinal))
            .ToArray();
    }

    private void PutEntryLocked(FileEntry entry)
    {
        _entriesByPath[entry.Path] = entry;
        var parent = FilePathRules.GetDirectoryName(
            entry.Path,
            FilePathStyle.Posix);
        if (parent is null)
        {
            return;
        }

        var siblings = _entries.TryGetValue(parent, out var existing)
            ? existing
                .Where(candidate =>
                    !string.Equals(
                        candidate.Path,
                        entry.Path,
                        StringComparison.Ordinal))
                .ToArray()
            : [];
        _entries[parent] = [.. siblings, entry];
    }

    private void CommitFile(
        string path,
        byte[] contents)
    {
        lock (_gate)
        {
            _fileContents[path] = contents;
            _entriesByPath[path] = new FileEntry(
                path,
                FilePathRules.GetFileName(path, FilePathStyle.Posix),
                FileEntryKind.File,
                contents.Length,
                DateTimeOffset.UnixEpoch);
        }
    }

    private static FileEntry DirectoryEntry(string path)
    {
        return new FileEntry(
            path,
            path == "/"
                ? "/"
                : FilePathRules.GetFileName(path, FilePathStyle.Posix),
            FileEntryKind.Directory,
            0,
            DateTimeOffset.UnixEpoch);
    }

    private sealed class StorageWriteStream(
        UiSftpDirectorySession session,
        string path) : MemoryStream
    {
        private bool _committed;

        protected override void Dispose(bool disposing)
        {
            if (disposing && !_committed)
            {
                _committed = true;
                session.CommitFile(path, ToArray());
            }

            base.Dispose(disposing);
        }

        public override ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
