namespace NestDeck.Core.Security;

public enum SecretStoreError
{
    Unavailable,
    Locked,
    AccessDenied,
    Read,
    Write,
    Delete,
}

public sealed class SecretStoreException : Exception
{
    public SecretStoreException(SecretStoreError error, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Error = error;
    }

    public SecretStoreError Error { get; }
}

public interface ISecretStore : ISecretProvider
{
    ValueTask<bool> ExistsAsync(SecretReference reference, CancellationToken cancellationToken);

    ValueTask SaveAsync(
        SecretReference reference,
        SecretMaterial value,
        CancellationToken cancellationToken);

    ValueTask DeleteAsync(SecretReference reference, CancellationToken cancellationToken);
}
