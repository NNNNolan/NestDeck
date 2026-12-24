using NestDeck.Core.Files;
using NestDeck.Core.Hosts;

namespace NestDeck.Core.Connections;

/// <summary>
/// Creates SFTP-only sessions for user-selected SSH hosts.
/// </summary>
public interface ISftpConnectionFactory
{
    /// <summary>
    /// Connects to an SSH host and opens only the SFTP subsystem.
    /// </summary>
    /// <param name="host">The SSH host configuration snapshot to connect to.</param>
    /// <param name="interaction">Collects credentials and host-key decisions.</param>
    /// <param name="cancellationToken">Cancels authentication and connection setup.</param>
    /// <returns>An owned directory session that the caller must dispose.</returns>
    /// <exception cref="HostConnectionException">The connection or authentication failed.</exception>
    /// <exception cref="OperationCanceledException">The operation was canceled.</exception>
    ValueTask<ISftpDirectorySession> ConnectSftpAsync(
        HostProfile host,
        ISshConnectionInteraction interaction,
        CancellationToken cancellationToken);
}

/// <summary>
/// An authenticated SSH session that can open the SFTP subsystem on the same transport.
/// </summary>
public interface ISshFileSessionConnection
{
    ValueTask<ISftpDirectorySession> OpenSftpAsync(
        CancellationToken cancellationToken);
}
