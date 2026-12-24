using System.Collections.Concurrent;
using NestDeck.Core.Connections;

namespace NestDeck.Security;

public sealed record HostKeyEvaluation(
    HostKeyTrustState State,
    bool CanConnect,
    HostKeyChallenge Challenge,
    string? PreviousSha256Fingerprint);

public sealed class HostKeyTrustService
{
    private readonly IHostKeyTrustRepository? _repository;
    private readonly ConcurrentDictionary<NetworkEndpoint, SemaphoreSlim> _endpointLocks = new();
    private readonly Dictionary<NetworkEndpoint, Dictionary<string, HostKeyRecord>> _persisted = [];
    private readonly Dictionary<NetworkEndpoint, Dictionary<string, HostKeyRecord>> _sessionTrust = [];
    private readonly HashSet<NetworkEndpoint> _prepared = [];
    private readonly Lock _gate = new();

    public HostKeyTrustService(IHostKeyTrustRepository? repository = null)
    {
        _repository = repository;
    }

    public async ValueTask PrepareAsync(NetworkEndpoint endpoint, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        lock (_gate)
        {
            if (_prepared.Contains(endpoint))
            {
                return;
            }
        }

        var endpointLock = _endpointLocks.GetOrAdd(endpoint, static _ => new SemaphoreSlim(1, 1));
        await endpointLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            lock (_gate)
            {
                if (_prepared.Contains(endpoint))
                {
                    return;
                }
            }

            var loaded = _repository is null
                ? []
                : await _repository.ListAsync(endpoint, cancellationToken).ConfigureAwait(false);
            var records = new Dictionary<string, HostKeyRecord>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in loaded)
            {
                var algorithm = HostKeyTrustRules.NormalizeAlgorithm(item.Key);
                if (!string.Equals(
                        algorithm,
                        HostKeyTrustRules.NormalizeAlgorithm(item.Value.Algorithm),
                        StringComparison.Ordinal))
                {
                    throw new InvalidDataException("Host key record algorithm does not match its key.");
                }

                var fingerprint = HostKeyTrustRules.NormalizeFingerprint(item.Value.Sha256Fingerprint);
                records[algorithm] = new HostKeyRecord(algorithm, fingerprint);
            }

            lock (_gate)
            {
                _persisted[endpoint] = records;
                _prepared.Add(endpoint);
            }
        }
        finally
        {
            endpointLock.Release();
        }
    }

    public HostKeyEvaluation Evaluate(
        NetworkEndpoint endpoint,
        string algorithm,
        string sha256Fingerprint)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        algorithm = HostKeyTrustRules.NormalizeAlgorithm(algorithm);
        sha256Fingerprint = HostKeyTrustRules.NormalizeFingerprint(sha256Fingerprint);

        HostKeyRecord? persisted = null;
        HostKeyRecord? session = null;
        lock (_gate)
        {
            _persisted.TryGetValue(endpoint, out var persistedForEndpoint);
            persistedForEndpoint?.TryGetValue(algorithm, out persisted);
            _sessionTrust.TryGetValue(endpoint, out var sessionForEndpoint);
            sessionForEndpoint?.TryGetValue(algorithm, out session);
        }

        var selected = session ?? persisted;
        var state = selected switch
        {
            null => HostKeyTrustState.Unknown,
            _ when string.Equals(selected.Sha256Fingerprint, sha256Fingerprint, StringComparison.Ordinal) =>
                HostKeyTrustState.Trusted,
            _ => HostKeyTrustState.Changed,
        };
        var challenge = new HostKeyChallenge(
            endpoint,
            algorithm,
            sha256Fingerprint,
            state == HostKeyTrustState.Changed ? selected!.Sha256Fingerprint : null,
            state);
        return new HostKeyEvaluation(state, state == HostKeyTrustState.Trusted, challenge, challenge.PreviousSha256Fingerprint);
    }

    public async ValueTask ApplyDecisionAsync(
        HostKeyChallenge challenge,
        HostKeyDecision decision,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(challenge);
        if (decision == HostKeyDecision.Reject)
        {
            return;
        }

        var algorithm = HostKeyTrustRules.NormalizeAlgorithm(challenge.Algorithm);
        var fingerprint = HostKeyTrustRules.NormalizeFingerprint(challenge.Sha256Fingerprint);
        var record = new HostKeyRecord(algorithm, fingerprint);
        await PrepareAsync(challenge.Endpoint, cancellationToken).ConfigureAwait(false);

        var endpointLock = _endpointLocks.GetOrAdd(challenge.Endpoint, static _ => new SemaphoreSlim(1, 1));
        await endpointLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureDecisionIsCurrent(challenge, algorithm, fingerprint, decision);

            if (decision == HostKeyDecision.TrustOnce)
            {
                lock (_gate)
                {
                    if (!_sessionTrust.TryGetValue(challenge.Endpoint, out var records))
                    {
                        records = new Dictionary<string, HostKeyRecord>(StringComparer.OrdinalIgnoreCase);
                        _sessionTrust[challenge.Endpoint] = records;
                    }

                    records[algorithm] = record;
                }

                return;
            }

            if (_repository is null)
            {
                throw new InvalidOperationException("A trust repository is required to remember host keys.");
            }

            await _repository.SaveAsync(challenge.Endpoint, record, cancellationToken).ConfigureAwait(false);
            lock (_gate)
            {
                if (_sessionTrust.TryGetValue(challenge.Endpoint, out var sessionRecords))
                {
                    sessionRecords.Remove(algorithm);
                    if (sessionRecords.Count == 0)
                    {
                        _sessionTrust.Remove(challenge.Endpoint);
                    }
                }

                if (!_persisted.TryGetValue(challenge.Endpoint, out var records))
                {
                    records = new Dictionary<string, HostKeyRecord>(StringComparer.OrdinalIgnoreCase);
                    _persisted[challenge.Endpoint] = records;
                }

                records[algorithm] = record;
                _prepared.Add(challenge.Endpoint);
            }
        }
        finally
        {
            endpointLock.Release();
        }
    }

    public static string NormalizeFingerprint(string value) =>
        HostKeyTrustRules.NormalizeFingerprint(value);

    public static string NormalizeAlgorithm(string value) =>
        HostKeyTrustRules.NormalizeAlgorithm(value);

    private void EnsureDecisionIsCurrent(
        HostKeyChallenge challenge,
        string algorithm,
        string fingerprint,
        HostKeyDecision decision)
    {
        HostKeyRecord? selected;
        lock (_gate)
        {
            HostKeyRecord? persisted = null;
            HostKeyRecord? session = null;
            _persisted.TryGetValue(challenge.Endpoint, out var persistedForEndpoint);
            persistedForEndpoint?.TryGetValue(algorithm, out persisted);
            _sessionTrust.TryGetValue(challenge.Endpoint, out var sessionForEndpoint);
            sessionForEndpoint?.TryGetValue(algorithm, out session);
            selected = session ?? persisted;
        }

        var currentState = selected switch
        {
            null => HostKeyTrustState.Unknown,
            _ when string.Equals(selected.Sha256Fingerprint, fingerprint, StringComparison.Ordinal) =>
                HostKeyTrustState.Trusted,
            _ => HostKeyTrustState.Changed,
        };

        switch (decision)
        {
            case HostKeyDecision.TrustOnce:
                if (challenge.State != HostKeyTrustState.Unknown ||
                    currentState != HostKeyTrustState.Unknown)
                {
                    throw new InvalidOperationException(
                        "Only an unknown host key can be trusted for the current connection.");
                }

                break;
            case HostKeyDecision.Trust:
                if (challenge.State != HostKeyTrustState.Unknown ||
                    currentState != HostKeyTrustState.Unknown)
                {
                    throw new InvalidOperationException(
                        "Only an unknown host key can be remembered.");
                }

                break;
            case HostKeyDecision.Replace:
            {
                var previousFingerprint = challenge.PreviousSha256Fingerprint;
                if (challenge.State != HostKeyTrustState.Changed ||
                    currentState != HostKeyTrustState.Changed ||
                    selected is null ||
                    previousFingerprint is null)
                {
                    throw new InvalidOperationException(
                        "A changed host key requires an explicit replacement decision.");
                }

                var previous = HostKeyTrustRules.NormalizeFingerprint(previousFingerprint);
                if (!string.Equals(selected.Sha256Fingerprint, previous, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException(
                        "The host key changed after the replacement challenge was created.");
                }

                break;
            }
            default:
                throw new ArgumentOutOfRangeException(nameof(decision));
        }
    }
}
