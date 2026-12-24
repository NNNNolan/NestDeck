using NestDeck.Core.Hosts;
using NestDeck.Core.Security;

namespace NestDeck.Services.Sessions;

public enum RdpCredentialKind
{
    Desktop,
    Gateway,
}

public sealed record RdpCredentialRequest(
    HostProfile Host,
    RdpCredentialKind Kind,
    SecretStoreError? StoreError = null,
    bool ReferenceMissing = false);

public interface IRdpConnectionInteraction
{
    ValueTask<SecretMaterial?> RequestCredentialAsync(
        RdpCredentialRequest request,
        CancellationToken token);
}
