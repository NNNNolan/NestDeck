using Remote.Core.Connections;
using Remote.Core.Files;
using Remote.Core.Hosts;
using Remote.Transfers;

namespace Remote.Services.Transfers;

public sealed class SftpTransferStorageFactory
{
    private readonly ISftpConnectionFactory _connections;

    public SftpTransferStorageFactory(ISftpConnectionFactory connections)
    {
        _connections = connections ?? throw new ArgumentNullException(nameof(connections));
    }

    public async ValueTask<TransferStorageLease> OpenSourceAsync(
        HostProfile host,
        ISshConnectionInteraction interaction,
        CancellationToken cancellationToken)
    {
        var session = await _connections
            .ConnectSftpAsync(host, interaction, cancellationToken)
            .ConfigureAwait(false);
        if (session is IFileStorage storage)
        {
            return new TransferStorageLease(storage, session);
        }

        try
        {
            await session.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception cleanupException)
        {
            throw new RemoteFileException(
                RemoteFileError.Unsupported,
                "The SFTP connection does not expose file transfer operations.",
                cleanupException);
        }

        throw new RemoteFileException(
            RemoteFileError.Unsupported,
            "The SFTP connection does not expose file transfer operations.");
    }
}
