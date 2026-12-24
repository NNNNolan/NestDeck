using NestDeck.Core.Hosts;
using NestDeck.Core.Security;

namespace NestDeck.Services.Sessions;

public enum VncCertificateDecision
{
    Reject,
    AcceptOnce,
    AcceptAndRemember,
}

public sealed record VncCredentialRequest(
    HostProfile Host,
    SecretStoreError? StoreError = null,
    bool ReferenceMissing = false,
    bool UsernameRequired = false,
    bool PasswordRequired = true);

public sealed class VncCredentials(string? username, SecretMaterial? password) : IDisposable
{
    public string? Username { get; } = username;

    public SecretMaterial? Password { get; } = password;

    public void Dispose() => Password?.Dispose();
}

public sealed record VncCertificateEvidence(
    string Host,
    int Port,
    string Subject,
    string Issuer,
    string Sha256,
    DateTimeOffset ValidFromUtc,
    DateTimeOffset ValidUntilUtc);

public sealed record VncCertificateRequest(
    HostProfile Host,
    VncCertificateEvidence Certificate,
    bool PinMismatch);

public interface IVncConnectionInteraction
{
    ValueTask<VncCredentials?> RequestCredentialAsync(
        VncCredentialRequest request,
        CancellationToken cancellationToken);

    ValueTask<VncCertificateDecision> VerifyCertificateAsync(
        VncCertificateRequest request,
        CancellationToken cancellationToken);
}

public interface IVncSessionFactory
{
    ValueTask<NestDeck.Protocols.Vnc.IVncSession> ConnectAsync(
        HostProfile host,
        IVncConnectionInteraction interaction,
        CancellationToken cancellationToken);
}
