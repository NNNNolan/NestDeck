using NestDeck.Core.Connections;
using NestDeck.Core.Files;
using NestDeck.Resources;

namespace NestDeck.Models.Sftp;

public sealed record SftpErrorInfo(
    string TitleKey,
    string MessageKey,
    string? Detail = null)
{
    public string Title => Strings.Get(TitleKey);

    public string Message => Strings.Get(MessageKey);
}

public static class SftpErrorPresenter
{
    public static SftpErrorInfo ForDirectory(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return exception switch
        {
            RemoteFileException { Error: RemoteFileError.NotFound } =>
                new("SftpDirectoryNotFound", "SftpDirectoryMissingMessage"),
            RemoteFileException { Error: RemoteFileError.PermissionDenied } =>
                new("SftpPermissionDenied", "SftpPermissionDeniedMessage"),
            RemoteFileException { Error: RemoteFileError.Disconnected } =>
                new("SftpDisconnected", "SftpDisconnectedMessage"),
            RemoteFileException { Error: RemoteFileError.Unsupported } =>
                new("SftpUnsupportedLocation", "SftpUnsupportedLocationMessage"),
            RemoteFileException { Error: RemoteFileError.Conflict } =>
                new("SftpDirectoryConflict", "SftpDirectoryConflictMessage"),
            RemoteFileException { Error: RemoteFileError.Io } =>
                new("SftpReadDirectoryFailed", "SftpReadFailedMessage"),
            ArgumentException =>
                new("SftpInvalidPath", "SftpInvalidPathMessage"),
            ObjectDisposedException =>
                new("SftpDisconnected", "SftpSessionClosedMessage"),
            _ => new("SftpReadDirectoryFailed", "SftpReadFailedMessage"),
        };
    }

    public static SftpErrorInfo ForConnection(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return exception switch
        {
            HostKeyRejectedException rejected =>
                new(
                    "SftpHostKeyRejected",
                    "SftpHostKeyRejectedMessage",
                    $"{rejected.Challenge.Endpoint.Authority}\n{rejected.Challenge.Sha256Fingerprint}"),
            HostConnectionException { Error: HostConnectionError.Network } =>
                new("SftpNetworkFailed", "SftpNetworkFailedMessage"),
            HostConnectionException { Error: HostConnectionError.Timeout } =>
                new("SftpConnectionTimedOut", "SftpConnectionTimedOutMessage"),
            HostConnectionException { Error: HostConnectionError.Authentication } =>
                new("SftpAuthenticationFailed", "SftpAuthenticationFailedMessage"),
            HostConnectionException { Error: HostConnectionError.ProxyCredentials } =>
                new("SftpAuthenticationFailed", "SshProxyCredentialUnavailable"),
            HostConnectionException { Error: HostConnectionError.HostKeyRejected } =>
                new("SftpHostKeyRejected", "SftpHostKeyRejectedMessage"),
            HostConnectionException { Error: HostConnectionError.HostKeyVerificationUnavailable } =>
                new("SftpHostKeyUnavailable", "SftpHostKeyUnavailableMessage"),
            HostConnectionException { Error: HostConnectionError.PrivateKey } =>
                new("SftpPrivateKeyFailed", "SftpPrivateKeyFailedMessage"),
            HostConnectionException { Error: HostConnectionError.Protocol } =>
                new("SftpProtocolFailed", "SftpProtocolFailedMessage"),
            HostConnectionException { Error: HostConnectionError.Configuration } =>
                new("SftpConfigurationFailed", "SftpConfigurationFailedMessage"),
            HostConnectionException { Error: HostConnectionError.Disconnected } =>
                new("SftpDisconnected", "SftpDisconnectedMessage"),
            OperationCanceledException =>
                new("SftpConnectionFailed", "SftpConnectionCanceledMessage"),
            ArgumentException =>
                new("SftpConfigurationFailed", "SftpInvalidConfigurationMessage"),
            _ => new("SftpConnectionFailed", "SftpConnectionGenericMessage"),
        };
    }
}
