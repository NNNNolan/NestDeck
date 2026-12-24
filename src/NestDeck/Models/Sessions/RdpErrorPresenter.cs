using NestDeck.Core.Connections;
using NestDeck.Rdp;
using NestDeck.Resources;

namespace NestDeck.Models.Sessions;

public sealed record RdpErrorInfo(string TitleKey, string MessageKey)
{
    public string Title => Strings.Get(TitleKey);

    public string Message => Strings.Get(MessageKey);
}

public static class RdpErrorPresenter
{
    public static RdpErrorInfo ForException(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return exception switch
        {
            HostConnectionException { Error: HostConnectionError.HostKeyVerificationUnavailable } =>
                new("RdpCertificateTrustFailed", "RdpCertificateTrustFailedDescription"),
            RdpBridgeException { InnerException: HostConnectionException { Error: HostConnectionError.HostKeyVerificationUnavailable } } =>
                new("RdpCertificateTrustFailed", "RdpCertificateTrustFailedDescription"),
            RdpBridgeException =>
                new("RdpBackendUnavailable", "RdpBackendUnavailableDescription"),
            HostConnectionException { Error: HostConnectionError.Authentication } =>
                new("RdpAuthenticationFailed", "RdpAuthenticationFailedDescription"),
            HostConnectionException { Error: HostConnectionError.Configuration } =>
                new("RdpConfigurationFailed", "RdpConfigurationFailedDescription"),
            HostConnectionException { Error: HostConnectionError.Timeout } =>
                new("RdpTimedOut", "RdpTimedOutDescription"),
            OperationCanceledException =>
                new("RdpCancelled", "RdpCancelledDescription"),
            _ => new("RdpSessionFailed", "RdpSessionFailedDescription"),
        };
    }

    public static RdpErrorInfo ForStatus(
        RdpSessionStatus status,
        bool certificateRejected)
    {
        ArgumentNullException.ThrowIfNull(status);
        if (certificateRejected)
        {
            return new(
                "RdpCertificateRejected",
                "RdpCertificateRejectedDescription");
        }

        if (status.CancelReason == RdpCancelReason.Timeout ||
            Contains(status.ErrorName, "TIMEOUT"))
        {
            return new("RdpTimedOut", "RdpTimedOutDescription");
        }

        if (status.State == RdpSessionState.Cancelled)
        {
            return new("RdpCancelled", "RdpCancelledDescription");
        }

        if (status.State == RdpSessionState.Disconnected)
        {
            return new("RdpDisconnected", "RdpDisconnectedDescription");
        }

        if (status.LogonErrorType != 0 ||
            status.LogonErrorInfo != 0 ||
            Contains(status.ErrorName, "LOGON") ||
            Contains(status.ErrorName, "AUTH") ||
            Contains(status.ErrorName, "CREDENTIAL"))
        {
            return new(
                "RdpAuthenticationFailed",
                "RdpAuthenticationFailedDescription");
        }

        return status.Failure is { } failure
            ? ForException(failure)
            : new("RdpSessionFailed", "RdpSessionFailedDescription");
    }

    private static bool Contains(string? value, string term)
    {
        return value?.Contains(term, StringComparison.OrdinalIgnoreCase) == true;
    }
}
