using NestDeck.Core.Connections;
using NestDeck.Rdp;

namespace NestDeck.Services.Sessions;

public sealed class RdpCertificateTrustService(IRdpCertificateTrustStore store)
{
    private readonly IRdpCertificateTrustStore _store = store ?? throw new ArgumentNullException(nameof(store));

    public RdpCertificateVerifier CreateVerifier(RdpCertificateVerifier verify, CancellationToken connectionToken)
    {
        ArgumentNullException.ThrowIfNull(verify);
        return async (request, token) =>
        {
            using var verification = CancellationTokenSource.CreateLinkedTokenSource(token, connectionToken);
            return await VerifyAsync(request, verify, verification.Token).ConfigureAwait(false);
        };
    }

    public async Task<RdpCertificateDecision> VerifyAsync(
        RdpCertificateRequest request,
        RdpCertificateVerifier verify,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(verify);
        cancellationToken.ThrowIfCancellationRequested();

        var endpoint = NetworkEndpoint.Create(request.Host, request.Port);
        var target = request.Purpose switch
        {
            RdpCertificatePurpose.Desktop => RdpCertificateTarget.Desktop,
            RdpCertificatePurpose.Gateway => RdpCertificateTarget.Gateway,
            _ => throw new ArgumentOutOfRangeException(nameof(request)),
        };
        var fingerprint = RdpCertificateTrustRules.NormalizeFingerprint(request.Evidence.Fingerprint);
        string? remembered;
        try
        {
            remembered = await _store.FindFingerprintAsync(endpoint, target, cancellationToken).ConfigureAwait(false);
            if (remembered is not null)
            {
                remembered = RdpCertificateTrustRules.NormalizeFingerprint(remembered);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            throw TrustFailure(exception);
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (remembered == fingerprint)
        {
            return RdpCertificateDecision.AcceptOnce;
        }

        var challenge = remembered is null ? request : new RdpCertificateRequest(
            RdpCertificateKind.Changed,
            request.Flags | RdpCertificateFlags.Changed,
            request.Purpose,
            request.Host,
            request.Port,
            request.Evidence,
            remembered);
        var decision = await verify(challenge, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (decision is RdpCertificateDecision.Reject or RdpCertificateDecision.AcceptOnce)
        {
            return decision;
        }

        if (decision != RdpCertificateDecision.AcceptAndRemember)
        {
            throw new InvalidOperationException("The RDP certificate decision is not supported.");
        }

        try
        {
            if (!await _store.TryRememberAsync(endpoint, target, remembered, fingerprint, cancellationToken).ConfigureAwait(false))
            {
                throw new InvalidOperationException("The RDP certificate trust record changed during approval.");
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            throw TrustFailure(exception);
        }

        cancellationToken.ThrowIfCancellationRequested();
        // The application owns persistence; FreeRDP only receives a decision for this connection.
        return RdpCertificateDecision.AcceptOnce;
    }

    private static HostConnectionException TrustFailure(Exception exception) => new(
        HostConnectionError.HostKeyVerificationUnavailable,
        "The RDP certificate trust record could not be read or saved.",
        exception);
}
