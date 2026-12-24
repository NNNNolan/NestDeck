namespace NestDeck.Core.Files;

/// <summary>
/// Represents an owned SFTP session with read-only directory browsing access.
/// </summary>
public interface ISftpDirectorySession : IAsyncDisposable
{
    /// <summary>
    /// Gets whether the SFTP subsystem is currently connected.
    /// </summary>
    bool IsConnected { get; }

    /// <summary>
    /// Gets the remote working directory captured when the session connected.
    /// </summary>
    /// <remarks>The value is an absolute POSIX path.</remarks>
    string WorkingDirectory { get; }

    /// <summary>
    /// Lists the direct children of an absolute remote POSIX directory.
    /// </summary>
    /// <param name="path">An absolute remote POSIX directory path.</param>
    /// <param name="cancellationToken">Cancels the directory listing.</param>
    /// <returns>The directory entries, excluding <c>.</c> and <c>..</c>.</returns>
    /// <exception cref="ArgumentException">The path is not an absolute POSIX path.</exception>
    /// <exception cref="RemoteFileException">The directory cannot be listed.</exception>
    /// <exception cref="OperationCanceledException">The operation was canceled.</exception>
    /// <exception cref="ObjectDisposedException">The session has been disposed.</exception>
    ValueTask<IReadOnlyList<FileEntry>> ListAsync(
        string path,
        CancellationToken cancellationToken);
}
