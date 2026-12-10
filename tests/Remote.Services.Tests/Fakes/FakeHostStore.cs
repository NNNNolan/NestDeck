using Remote.Core.Hosts;
using Remote.Core.Importing;
using Remote.Core.Security;

namespace Remote.Services.Tests.Fakes;

internal sealed class FakeHostStore : IHostStore
{
    private readonly Dictionary<Guid, HostProfile> _hosts = [];
    private readonly Dictionary<ImportSourceKey, Guid> _sourceBindings = [];

    public SecretCleanupResult CleanupResult { get; set; } = SecretCleanupResult.Complete;

    public int CleanupCalls { get; private set; }

    public CancellationToken LastCleanupCancellationToken { get; private set; }

    public int LoginSecretReservationLosses { get; set; }

    public List<SecretReference> LoginSecretAttempts { get; } = [];

    public int LoginSecretWriteCalls { get; private set; }

    public void Seed(params HostProfile[] hosts)
    {
        foreach (var host in hosts)
        {
            _hosts[host.Id] = host;
        }
    }

    public Task<IReadOnlyList<HostProfile>> ListAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<IReadOnlyList<HostProfile>>(
            _hosts.Values.OrderBy(host => host.Id).ToArray());
    }

    public Task<HostProfile?> GetAsync(Guid id, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(_hosts.GetValueOrDefault(id));
    }

    public Task<HostProfile> SaveAsync(HostProfile host, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (host.Revision == 0)
        {
            if (_hosts.ContainsKey(host.Id))
            {
                throw new InvalidOperationException($"Host {host.Id} already exists.");
            }

            var created = host with { Revision = 1 };
            _hosts[created.Id] = created;
            return Task.FromResult(created);
        }

        if (!_hosts.TryGetValue(host.Id, out var current))
        {
            throw new HostNotFoundException(host.Id);
        }

        if (current.Revision != host.Revision)
        {
            throw new HostRevisionConflictException(host.Id, host.Revision, current.Revision);
        }

        var updated = host with { Revision = host.Revision + 1 };
        _hosts[updated.Id] = updated;
        return Task.FromResult(updated);
    }

    public async Task<HostProfile> SaveWithLoginSecretAsync(
        HostProfile host,
        Func<SecretReference, CancellationToken, ValueTask> writeLoginSecret,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(writeLoginSecret);
        cancellationToken.ThrowIfCancellationRequested();
        if (!TryGetLoginReference(host, out var reference))
        {
            throw new HostValidationException(
                [new HostValidationError("credentialReference", "invalid-login-reference")]);
        }

        LoginSecretAttempts.Add(reference);
        if (LoginSecretReservationLosses > 0)
        {
            LoginSecretReservationLosses--;
            throw new HostSecretReservationLostException(host.Id);
        }

        await writeLoginSecret(reference, cancellationToken);
        LoginSecretWriteCalls++;
        return await SaveAsync(host, cancellationToken);
    }

    public Task DeleteAsync(Guid id, long expectedRevision, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!_hosts.TryGetValue(id, out var current))
        {
            throw new HostNotFoundException(id);
        }

        if (current.Revision != expectedRevision)
        {
            throw new HostRevisionConflictException(id, expectedRevision, current.Revision);
        }

        _hosts.Remove(id);
        foreach (var source in _sourceBindings
                     .Where(pair => pair.Value == id)
                     .Select(pair => pair.Key)
                     .ToArray())
        {
            _sourceBindings.Remove(source);
        }

        return Task.CompletedTask;
    }

    public Task<SecretCleanupResult> CleanupPendingSecretsAsync(
        ISecretStore secretStore,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(secretStore);
        cancellationToken.ThrowIfCancellationRequested();
        CleanupCalls++;
        LastCleanupCancellationToken = cancellationToken;
        return Task.FromResult(CleanupResult);
    }

    public Task<HostImportCatalog> GetImportCatalogAsync(
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(CreateCatalog());
    }

    public Task<bool> TryCommitImportAsync(
        HostImportCatalog expected,
        IReadOnlyList<HostProfile> hosts,
        IReadOnlyList<ImportSourceBinding> sourceBindings,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(expected.Hosts);
        ArgumentNullException.ThrowIfNull(expected.SourceBindings);
        ArgumentNullException.ThrowIfNull(hosts);
        ArgumentNullException.ThrowIfNull(sourceBindings);
        cancellationToken.ThrowIfCancellationRequested();

        var current = CreateCatalog();
        if (!CatalogMatches(expected, current))
        {
            return Task.FromResult(false);
        }

        var nextHosts = new Dictionary<Guid, HostProfile>(_hosts);
        foreach (var host in hosts.Select(HostProfileRules.NormalizeOrThrow))
        {
            if (host.Revision == 0)
            {
                if (nextHosts.ContainsKey(host.Id))
                {
                    throw new InvalidOperationException($"Host {host.Id} already exists.");
                }

                nextHosts.Add(host.Id, host with { Revision = 1 });
                continue;
            }

            if (!nextHosts.TryGetValue(host.Id, out var existing))
            {
                throw new HostNotFoundException(host.Id);
            }

            if (existing.Revision != host.Revision)
            {
                throw new HostRevisionConflictException(host.Id, host.Revision, existing.Revision);
            }

            nextHosts[host.Id] = host with { Revision = host.Revision + 1 };
        }

        var nextBindings = new Dictionary<ImportSourceKey, Guid>(_sourceBindings);
        foreach (var binding in sourceBindings)
        {
            if (nextBindings.TryGetValue(binding.Source, out var existingHostId))
            {
                if (existingHostId != binding.HostId)
                {
                    throw new InvalidOperationException(
                        "An import source record cannot be rebound to a different host.");
                }

                continue;
            }

            if (!nextHosts.ContainsKey(binding.HostId))
            {
                throw new InvalidOperationException($"Host {binding.HostId} does not exist.");
            }

            nextBindings.Add(binding.Source, binding.HostId);
        }

        cancellationToken.ThrowIfCancellationRequested();
        _hosts.Clear();
        foreach (var pair in nextHosts)
        {
            _hosts[pair.Key] = pair.Value;
        }

        _sourceBindings.Clear();
        foreach (var pair in nextBindings)
        {
            _sourceBindings[pair.Key] = pair.Value;
        }

        return Task.FromResult(true);
    }

    private HostImportCatalog CreateCatalog()
    {
        return new HostImportCatalog(
            _hosts.Values.OrderBy(host => host.Id).ToArray(),
            _sourceBindings
                .Select(pair => new ImportSourceBinding(pair.Key, pair.Value))
                .OrderBy(binding => binding.Source.Format)
                .ThenBy(binding => binding.Source.RecordId, StringComparer.Ordinal)
                .ToArray());
    }

    private static bool CatalogMatches(HostImportCatalog expected, HostImportCatalog current)
    {
        return expected.Hosts
                .Select(host => (host.Id, host.Revision))
                .ToHashSet()
                .SetEquals(current.Hosts.Select(host => (host.Id, host.Revision))) &&
            expected.SourceBindings
                .ToHashSet()
                .SetEquals(current.SourceBindings);
    }

    private static bool TryGetLoginReference(
        HostProfile host,
        out SecretReference reference)
    {
        reference = default;
        return host.Protocol switch
        {
            ConnectionProtocol.Ssh =>
                HostSecretReferences.TryGetSshLogin(host.Id, host.CredentialReference, out reference),
            ConnectionProtocol.Rdp =>
                HostSecretReferences.TryGetRdpLogin(host.Id, host.CredentialReference, out reference),
            _ => false
        };
    }
}
