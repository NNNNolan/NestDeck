using Remote.Core.Hosts;
using Remote.Core.Importing;
using Remote.Core.Security;

namespace Remote.Services.Tests.Fakes;

internal sealed class FakeHostStore : IHostStore
{
    private readonly Dictionary<Guid, HostProfile> _hosts = [];
    private readonly HashSet<string> _groups = new(StringComparer.OrdinalIgnoreCase);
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
            EnsureGroup(host.GroupPath);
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

    private readonly Dictionary<string, int> _order = new(StringComparer.OrdinalIgnoreCase);

    public Task SetGroupOrderAsync(IReadOnlyList<string> paths, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        for (var index = 0; index < paths.Count; index++)
        {
            _order[paths[index]] = index;
        }

        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<string>> ListGroupsAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<IReadOnlyList<string>>(
            _groups.OrderBy(path => _order.GetValueOrDefault(path, int.MaxValue)).ThenBy(path => path, StringComparer.OrdinalIgnoreCase).ToArray());
    }

    public Task CreateGroupAsync(
        string groupPath,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnsureGroup(RequireGroupPath(groupPath));
        return Task.CompletedTask;
    }

    public Task RenameGroupAsync(
        string groupPath,
        string newGroupName,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var normalized = RequireGroupPath(groupPath);
        var name = HostProfileRules.NormalizeGroupName(newGroupName);
        var source = _groups.FirstOrDefault(path =>
            path.Equals(normalized, StringComparison.OrdinalIgnoreCase));
        if (source is null)
        {
            throw new HostValidationException(
                [new HostValidationError("groupPath", "not-found")]);
        }

        var parent = HostProfileRules.ParentGroup(source);
        var target = parent.Length == 0 ? name : $"{parent}/{name}";
        if (string.Equals(source, target, StringComparison.Ordinal))
        {
            return Task.CompletedTask;
        }

        if (_groups.Contains(target) &&
            !string.Equals(source, target, StringComparison.OrdinalIgnoreCase))
        {
            throw new HostValidationException(
                [new HostValidationError("groupPath", "already-exists")]);
        }

        var prefix = source + "/";
        var nextGroups = new List<(string Path, int Order)>();
        foreach (var path in _groups)
        {
            var renamed = IsInGroupTree(path, source, prefix)
                ? target + path[source.Length..]
                : path;
            nextGroups.Add((renamed, _order.GetValueOrDefault(path, int.MaxValue)));
        }

        _groups.Clear();
        _order.Clear();
        foreach (var (path, order) in nextGroups)
        {
            _groups.Add(path);
            if (order != int.MaxValue)
            {
                _order[path] = order;
            }
        }

        foreach (var pair in _hosts
                     .Where(pair => IsInGroupTree(pair.Value.GroupPath, source, prefix))
                     .ToArray())
        {
            _hosts[pair.Key] = pair.Value with
            {
                GroupPath = target + pair.Value.GroupPath[source.Length..],
                Revision = pair.Value.Revision + 1
            };
        }

        return Task.CompletedTask;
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
            EnsureGroup(created.GroupPath);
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
        EnsureGroup(updated.GroupPath);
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

    public Task DeleteGroupAsync(
        string groupPath,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var normalized = RequireGroupPath(groupPath);
        var prefix = normalized + "/";
        foreach (var pair in _hosts
                     .Where(pair => IsInGroupTree(pair.Value.GroupPath, normalized, prefix))
                     .ToArray())
        {
            _hosts[pair.Key] = pair.Value with
            {
                GroupPath = string.Empty,
                Revision = pair.Value.Revision + 1
            };
        }

        _groups.RemoveWhere(path => IsInGroupTree(path, normalized, prefix));
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<HostProfile>> MoveHostsToGroupAsync(
        IReadOnlyList<HostRevision> hosts,
        string? groupPath,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(hosts);
        cancellationToken.ThrowIfCancellationRequested();
        var normalized = HostProfileRules.NormalizeGroupPath(groupPath);
        if (hosts.Count == 0)
        {
            return Task.FromResult<IReadOnlyList<HostProfile>>([]);
        }

        if (normalized.Length > 0 && !_groups.Contains(normalized))
        {
            throw new HostValidationException(
                [new HostValidationError("groupPath", "not-found")]);
        }

        var next = new Dictionary<Guid, HostProfile>(_hosts);
        var seen = new HashSet<Guid>();
        foreach (var selection in hosts)
        {
            if (selection.Id == Guid.Empty || selection.Revision <= 0 || !seen.Add(selection.Id))
            {
                throw new ArgumentException(
                    "Every selected host requires a unique id and a positive revision.",
                    nameof(hosts));
            }

            if (!next.TryGetValue(selection.Id, out var current))
            {
                throw new HostNotFoundException(selection.Id);
            }

            if (current.Revision != selection.Revision)
            {
                throw new HostRevisionConflictException(
                    selection.Id,
                    selection.Revision,
                    current.Revision);
            }

            next[selection.Id] = current with
            {
                GroupPath = normalized,
                Revision = current.Revision + 1
            };
        }

        _hosts.Clear();
        foreach (var pair in next)
        {
            _hosts[pair.Key] = pair.Value;
        }

        return Task.FromResult<IReadOnlyList<HostProfile>>(
            hosts.Select(selection => _hosts[selection.Id]).ToArray());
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
        var nextGroups = new HashSet<string>(_groups, StringComparer.OrdinalIgnoreCase);
        foreach (var host in hosts.Select(HostProfileRules.NormalizeOrThrow))
        {
            if (host.Revision == 0)
            {
                if (nextHosts.ContainsKey(host.Id))
                {
                    throw new InvalidOperationException($"Host {host.Id} already exists.");
                }

                nextHosts.Add(host.Id, host with { Revision = 1 });
                AddGroupPath(nextGroups, host.GroupPath);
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
            AddGroupPath(nextGroups, host.GroupPath);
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

        _groups.Clear();
        _groups.UnionWith(nextGroups);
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

    private static string RequireGroupPath(string groupPath)
    {
        var normalized = HostProfileRules.NormalizeGroupPath(groupPath);
        if (normalized.Length == 0)
        {
            throw new HostValidationException(
                [new HostValidationError("groupPath", "required")]);
        }

        return normalized;
    }

    private void EnsureGroup(string groupPath) => AddGroupPath(_groups, groupPath);

    private static void AddGroupPath(HashSet<string> groups, string groupPath)
    {
        if (groupPath.Length == 0)
        {
            return;
        }

        var segments = groupPath.Split('/');
        for (var index = 1; index <= segments.Length; index++)
        {
            groups.Add(string.Join('/', segments.Take(index)));
        }
    }

    private static bool IsInGroupTree(string path, string groupPath, string prefix) =>
        string.Equals(path, groupPath, StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
}
