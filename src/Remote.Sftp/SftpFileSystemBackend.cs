using VelaShell.Ssh.Sftp;
using VelaSftpFileSystem = VelaShell.Ssh.Sftp.SftpFileSystem;

namespace Remote.Sftp;

internal interface ISftpFileSystemBackend : IAsyncDisposable
{
    bool IsConnected { get; }

    bool SupportsAtomicRename { get; }

    string WorkingDirectory { get; }

    IAsyncEnumerable<SftpDirectoryEntry> EnumerateDirectoryAsync(
        string path,
        CancellationToken cancellationToken);

    ValueTask<SftpDirectoryEntry?> GetEntryAsync(
        string path,
        CancellationToken cancellationToken);

    ValueTask<Stream> OpenReadAsync(
        string path,
        CancellationToken cancellationToken);

    ValueTask<Stream> OpenAsync(
        string path,
        SftpOpenModes modes,
        SftpFileAttributes attributes,
        SftpWriteMode writeMode,
        CancellationToken cancellationToken);

    ValueTask CreateDirectoryAsync(
        string path,
        CancellationToken cancellationToken);

    ValueTask RenameAsync(
        string sourcePath,
        string destinationPath,
        bool overwrite,
        CancellationToken cancellationToken);

    ValueTask DeleteFileAsync(
        string path,
        CancellationToken cancellationToken);

    ValueTask DeleteDirectoryAsync(
        string path,
        CancellationToken cancellationToken);

    ValueTask SetPermissionsAsync(
        string path,
        uint permissions,
        CancellationToken cancellationToken);
}

internal sealed class VelaSftpFileSystemBackend(
    VelaSftpFileSystem fileSystem) : ISftpFileSystemBackend
{
    private readonly VelaSftpFileSystem _fileSystem =
        fileSystem ?? throw new ArgumentNullException(nameof(fileSystem));

    public bool IsConnected => _fileSystem.IsConnected;

    public bool SupportsAtomicRename => _fileSystem.Capabilities.HasPosixRename;

    public string WorkingDirectory => _fileSystem.WorkingDirectory;

    public IAsyncEnumerable<SftpDirectoryEntry> EnumerateDirectoryAsync(
        string path,
        CancellationToken cancellationToken) =>
        _fileSystem.EnumerateDirectoryAsync(path, cancellationToken);

    public ValueTask<SftpDirectoryEntry?> GetEntryAsync(
        string path,
        CancellationToken cancellationToken) =>
        _fileSystem.GetEntryAsync(path, cancellationToken);

    public async ValueTask<Stream> OpenReadAsync(
        string path,
        CancellationToken cancellationToken) =>
        await _fileSystem.OpenReadAsync(path, cancellationToken).ConfigureAwait(false);

    public async ValueTask<Stream> OpenAsync(
        string path,
        SftpOpenModes modes,
        SftpFileAttributes attributes,
        SftpWriteMode writeMode,
        CancellationToken cancellationToken) =>
        await _fileSystem
            .OpenAsync(path, modes, attributes, writeMode, cancellationToken)
            .ConfigureAwait(false);

    public ValueTask CreateDirectoryAsync(
        string path,
        CancellationToken cancellationToken) =>
        _fileSystem.CreateDirectoryAsync(path, cancellationToken: cancellationToken);

    public ValueTask RenameAsync(
        string sourcePath,
        string destinationPath,
        bool overwrite,
        CancellationToken cancellationToken) =>
        _fileSystem.RenameAsync(
            sourcePath,
            destinationPath,
            overwrite,
            cancellationToken);

    public ValueTask DeleteFileAsync(
        string path,
        CancellationToken cancellationToken) =>
        _fileSystem.DeleteFileAsync(path, cancellationToken);

    public ValueTask DeleteDirectoryAsync(
        string path,
        CancellationToken cancellationToken) =>
        _fileSystem.DeleteDirectoryAsync(path, cancellationToken);

    public ValueTask SetPermissionsAsync(
        string path,
        uint permissions,
        CancellationToken cancellationToken) =>
        _fileSystem.SetPermissionsAsync(path, permissions, cancellationToken);

    public ValueTask DisposeAsync() => _fileSystem.DisposeAsync();
}
