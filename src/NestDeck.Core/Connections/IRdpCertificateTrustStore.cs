namespace NestDeck.Core.Connections;

public enum RdpCertificateTarget
{
    Desktop = 1,
    Gateway = 2,
}

public interface IRdpCertificateTrustStore
{
    ValueTask<string?> FindFingerprintAsync(
        NetworkEndpoint endpoint, RdpCertificateTarget target, CancellationToken cancellationToken);

    ValueTask<bool> TryRememberAsync(
        NetworkEndpoint endpoint, RdpCertificateTarget target, string? expectedFingerprint,
        string fingerprint, CancellationToken cancellationToken);
}
