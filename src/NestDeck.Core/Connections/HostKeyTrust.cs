namespace NestDeck.Core.Connections;

public enum HostKeyTrustState
{
    Unknown,
    Trusted,
    Changed,
}

public sealed record HostKeyRecord(string Algorithm, string Sha256Fingerprint);

public sealed record HostKeyChallenge(
    NetworkEndpoint Endpoint,
    string Algorithm,
    string Sha256Fingerprint,
    string? PreviousSha256Fingerprint,
    HostKeyTrustState State);

public enum HostKeyDecision
{
    Reject,
    TrustOnce,
    Trust,
    Replace,
}

public interface IHostKeyApprover
{
    ValueTask<HostKeyDecision> ApproveAsync(HostKeyChallenge challenge, CancellationToken cancellationToken);
}

public interface IHostKeyTrustRepository
{
    ValueTask<IReadOnlyList<KeyValuePair<string, HostKeyRecord>>> ListAsync(
        NetworkEndpoint endpoint,
        CancellationToken cancellationToken);

    ValueTask SaveAsync(
        NetworkEndpoint endpoint,
        HostKeyRecord record,
        CancellationToken cancellationToken);

    ValueTask RemoveAsync(
        NetworkEndpoint endpoint,
        string algorithm,
        CancellationToken cancellationToken);
}
