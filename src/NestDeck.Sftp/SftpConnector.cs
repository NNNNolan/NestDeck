using System.Net.Sockets;
using NestDeck.Core.Connections;
using NestDeck.Core.Files;
using NestDeck.Core.Security;
using NestDeck.Security;
using NestDeck.Ssh;
using NestDeck.Protocols.Ssh.Channels;
using NestDeck.Protocols.Ssh.Diagnostics;
using NestDeck.Protocols.Ssh.Session;
using NestDeck.Protocols.Ssh.Sftp;

namespace NestDeck.Sftp;

public sealed class SftpConnector
{
    private readonly SshConnector _sshConnector;

    public SftpConnector(
        ISecretProvider secretProvider,
        HostKeyTrustService trust,
        IHostKeyApprover? hostKeyApprover = null,
        SensitiveTextRedactor? redactor = null)
    {
        ArgumentNullException.ThrowIfNull(secretProvider);
        ArgumentNullException.ThrowIfNull(trust);
        _sshConnector = new SshConnector(secretProvider, trust, hostKeyApprover, redactor);
    }

    public async ValueTask<SftpSession> ConnectAsync(
        SshConnectionSpec spec,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(spec);
        cancellationToken.ThrowIfCancellationRequested();

        var lease = await _sshConnector
            .ConnectTransportAsync(spec, progress: null, cancellationToken)
            .ConfigureAwait(false);
        SftpFileSystem? fileSystem = null;
        try
        {
            fileSystem = await SftpFileSystem
                .ConnectAsync(lease.Connection, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(lease.Fingerprint))
            {
                throw new HostConnectionException(
                    HostConnectionError.HostKeyVerificationUnavailable,
                    "The server host key fingerprint is unavailable.");
            }

            return new SftpSession(
                new SftpFileSystemBackend(fileSystem),
                lease,
                spec.Endpoint,
                lease.Fingerprint);
        }
        catch (OperationCanceledException exception)
        {
            var cleanupFailure = await DisposeFailedAttemptAsync(fileSystem, lease).ConfigureAwait(false);
            if (cleanupFailure is not null)
            {
                throw new AggregateException(exception, cleanupFailure);
            }

            throw;
        }
        catch (Exception exception)
        {
            var cleanupFailure = await DisposeFailedAttemptAsync(fileSystem, lease).ConfigureAwait(false);
            var failure = MapException(exception);
            if (cleanupFailure is not null)
            {
                throw new AggregateException(failure, cleanupFailure);
            }

            throw failure;
        }
    }

    /// <summary>
    /// Opens the SFTP subsystem on an already authenticated transport.
    /// The returned session owns only its subsystem channel, never the shared SSH connection.
    /// </summary>
    public static async ValueTask<ISftpDirectorySession> ConnectSharedAsync(
        SshConnection connection,
        string hostFingerprint,
        NetworkEndpoint endpoint,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentException.ThrowIfNullOrWhiteSpace(hostFingerprint);
        cancellationToken.ThrowIfCancellationRequested();

        SftpFileSystem? fileSystem = null;
        try
        {
            fileSystem = await SftpFileSystem
                .ConnectAsync(connection, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            return new SftpSession(
                new SftpFileSystemBackend(fileSystem),
                NonOwningAsyncDisposable.Instance,
                endpoint,
                hostFingerprint);
        }
        catch (OperationCanceledException)
        {
            if (fileSystem is not null)
            {
                await fileSystem.DisposeAsync().ConfigureAwait(false);
            }

            throw;
        }
        catch (Exception exception)
        {
            if (fileSystem is not null)
            {
                await fileSystem.DisposeAsync().ConfigureAwait(false);
            }

            throw MapException(exception);
        }
    }

    internal static HostConnectionException MapException(Exception exception)
    {
        if (exception is HostConnectionException hostConnectionException)
        {
            return hostConnectionException;
        }

        return exception switch
        {
            SftpUnavailableException unavailable
                when unavailable.FailureKind == SftpUnavailableKind.HandshakeTimeout ||
                     unavailable.Reason == SshFailureReason.Timeout =>
                new HostConnectionException(
                    HostConnectionError.Timeout,
                    "SFTP handshake timed out.",
                    exception),
            SftpUnavailableException => new HostConnectionException(
                HostConnectionError.Protocol,
                "The SFTP subsystem is unavailable.",
                exception),
            SshConnectionClosedException => new HostConnectionException(
                HostConnectionError.Network,
                "The SSH connection closed while opening SFTP.",
                exception),
            SshChannelException => new HostConnectionException(
                HostConnectionError.Protocol,
                "The SFTP channel could not be opened.",
                exception),
            SshException { Reason: SshFailureReason.Timeout } => new HostConnectionException(
                HostConnectionError.Timeout,
                "SFTP connection timed out.",
                exception),
            SshException
            {
                Reason: SshFailureReason.ClosedByPeer or
                    SshFailureReason.Disconnected or
                    SshFailureReason.KeepAliveTimeout
            } => new HostConnectionException(
                HostConnectionError.Network,
                "The SSH connection closed while opening SFTP.",
                exception),
            SshException => new HostConnectionException(
                HostConnectionError.Protocol,
                "SFTP negotiation failed.",
                exception),
            SocketException => new HostConnectionException(
                HostConnectionError.Network,
                "The SFTP endpoint could not be reached.",
                exception),
            TimeoutException => new HostConnectionException(
                HostConnectionError.Timeout,
                "SFTP connection timed out.",
                exception),
            IOException => new HostConnectionException(
                HostConnectionError.Network,
                "The SFTP connection failed.",
                exception),
            _ => new HostConnectionException(
                HostConnectionError.Network,
                "SFTP connection failed.",
                exception),
        };
    }

    private static async ValueTask<Exception?> DisposeFailedAttemptAsync(
        SftpFileSystem? fileSystem,
        SshConnectionLease lease)
    {
        var errors = new List<Exception>();
        if (fileSystem is not null)
        {
            try
            {
                await fileSystem.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                errors.Add(exception);
            }
        }

        try
        {
            await lease.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            errors.Add(exception);
        }

        return errors.Count switch
        {
            0 => null,
            1 => errors[0],
            _ => new AggregateException("SFTP connection cleanup failed.", errors),
        };
    }

    private sealed class NonOwningAsyncDisposable : IAsyncDisposable
    {
        public static NonOwningAsyncDisposable Instance { get; } = new();

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
