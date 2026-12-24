using NestDeck.Core.Hosts;
using NestDeck.Core.Security;

namespace NestDeck.Core.Connections;

public enum SshCredentialKind
{
    Password,
    PrivateKeyPassphrase,
}

public sealed record SshCredentialRequest(
    HostProfile Host,
    SshCredentialKind Kind,
    SecretStoreError? StoreError = null,
    bool ReferenceMissing = false);

public interface ISshConnectionInteraction : IHostKeyApprover
{
    ValueTask<SecretMaterial?> RequestCredentialAsync(
        SshCredentialRequest request,
        CancellationToken token);
}
