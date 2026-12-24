namespace NestDeck.Core.Connections;

public enum HostConnectionError
{
    Network,
    Timeout,
    Authentication,
    HostKeyRejected,
    HostKeyVerificationUnavailable,
    PrivateKey,
    Protocol,
    Configuration,
    Disconnected,
    ProxyCredentials,
}

public class HostConnectionException : Exception
{
    public HostConnectionException(HostConnectionError error, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Error = error;
    }

    public HostConnectionError Error { get; }
}

public sealed class HostKeyRejectedException : HostConnectionException
{
    public HostKeyRejectedException(HostKeyChallenge challenge, string message)
        : base(HostConnectionError.HostKeyRejected, message)
    {
        Challenge = challenge;
    }

    public HostKeyChallenge Challenge { get; }
}
