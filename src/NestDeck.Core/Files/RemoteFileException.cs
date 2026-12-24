namespace NestDeck.Core.Files;

public enum RemoteFileError
{
    NotFound,
    PermissionDenied,
    Conflict,
    Disconnected,
    Unsupported,
    Unconfirmed,
    Io,
    Cancelled,
}

public class RemoteFileException : IOException
{
    public RemoteFileException(RemoteFileError error, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Error = error;
    }

    public RemoteFileError Error { get; }
}
