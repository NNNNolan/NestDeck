using Remote.Core.Hosts;
using Remote.Core.Security;
using Remote.Data.Hosts;
using Remote.Security;

namespace Remote.Services.Hosts;

public sealed class HostLibraryService : IDisposable
{
    private const int MaxSecretReservationAttempts = 3;
    private const string SafeSecretWriteMessage =
        "The login secret could not be saved to the system credential store.";

    private readonly IHostStore _store;
    private readonly ISecretStore _secretStore;
    private readonly bool _ownsStore;
    private readonly bool _ownsSecretStore;
    private int _disposed;

    public HostLibraryService(IHostStore store)
        : this(store, SystemSecretStore.CreateDefault(), ownsStore: false, ownsSecretStore: true)
    {
    }

    public HostLibraryService(IHostStore store, ISecretStore secretStore)
        : this(store, secretStore, ownsStore: false, ownsSecretStore: false)
    {
    }

    private HostLibraryService(
        IHostStore store,
        ISecretStore secretStore,
        bool ownsStore,
        bool ownsSecretStore)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _secretStore = secretStore ?? throw new ArgumentNullException(nameof(secretStore));
        _ownsStore = ownsStore;
        _ownsSecretStore = ownsSecretStore;
    }

    public static HostLibraryService CreateDefault(string? databasePath = null)
    {
        return new HostLibraryService(
            new SqliteHostStore(databasePath ?? SqliteHostStore.GetDefaultDatabasePath()),
            SystemSecretStore.CreateDefault(),
            ownsStore: true,
            ownsSecretStore: true);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (_ownsSecretStore && _secretStore is IDisposable secretStore)
        {
            secretStore.Dispose();
        }

        if (_ownsStore && _store is IDisposable store)
        {
            store.Dispose();
        }
    }

    public async Task<IReadOnlyList<HostProfile>> ListAsync(
        HostLibraryQuery? query = null,
        CancellationToken cancellationToken = default)
    {
        var hosts = await _store.ListAsync(cancellationToken).ConfigureAwait(false);
        return Filter(hosts, query ?? new HostLibraryQuery());
    }

    public static IReadOnlyList<HostProfile> Filter(IReadOnlyList<HostProfile> hosts, HostLibraryQuery query)
    {
        return FilterInSourceOrder(hosts, query, host => HostLibraryQuery.SearchFields(host, HostProfileRules.FormatEndpoint(host)))
            .OrderBy(host => host.IsPinned ? 0 : 1)
            .ThenBy(host => host, Comparer<HostProfile>.Create((left, right) => CompareHosts(left, right, query)))
            .ToArray();
    }

    public static IEnumerable<HostProfile> FilterInSourceOrder(IReadOnlyList<HostProfile> hosts, HostLibraryQuery query,
        Func<HostProfile, string> searchFields)
    {
        IEnumerable<HostProfile> filtered = hosts;

        var groupPath = string.IsNullOrWhiteSpace(query.GroupPath)
            ? string.Empty
            : HostProfileRules.NormalizeGroupPath(query.GroupPath);
        if (groupPath.Length > 0)
        {
            filtered = filtered.Where(host => HostLibraryQuery.IsInGroup(host, groupPath));
        }

        if (query.Protocol is { } protocol)
        {
            filtered = filtered.Where(host => host.Protocol == protocol);
        }

        if (query.PinnedOnly)
        {
            filtered = filtered.Where(host => host.IsPinned);
        }

        if (query.RecentlyConnectedOnly)
        {
            filtered = filtered.Where(host => host.LastConnectedUtc.HasValue);
        }

        if (!string.IsNullOrWhiteSpace(query.Tag))
        {
            filtered = filtered.Where(host => host.Tags.Contains(query.Tag.Trim(), StringComparer.OrdinalIgnoreCase));
        }

        var searchTerms = HostLibraryQuery.Terms(query.SearchText);
        if (searchTerms.Length > 0)
        {
            filtered = filtered.Where(host => HostLibraryQuery.Matches(searchFields(host), searchTerms));
        }

        return filtered;
    }

    public Task<HostProfile?> GetAsync(Guid id, CancellationToken cancellationToken = default)
    {
        if (id == Guid.Empty)
        {
            throw new ArgumentException("Host id is required.", nameof(id));
        }

        return _store.GetAsync(id, cancellationToken);
    }

    public ValueTask<SecretMaterial?> ResolveStoredLoginPasswordAsync(
        HostProfile host,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(host);
        if (host.CredentialStrategy != CredentialStrategy.StoredReference)
        {
            return ValueTask.FromResult<SecretMaterial?>(null);
        }

        SecretReference reference;
        if (host.Protocol == ConnectionProtocol.Ssh &&
            (host.SshOptions ?? new SshOptions()).AuthenticationMethod ==
            SshAuthenticationMethod.Password)
        {
            if (!HostSecretReferences.TryGetSshLogin(
                    host.Id,
                    host.CredentialReference,
                    out reference))
            {
                return ValueTask.FromResult<SecretMaterial?>(null);
            }
        }
        else if (host.Protocol == ConnectionProtocol.Rdp)
        {
            if (!HostSecretReferences.TryGetRdpLogin(
                    host.Id,
                    host.CredentialReference,
                    out reference))
            {
                return ValueTask.FromResult<SecretMaterial?>(null);
            }
        }
        else if (host.Protocol == ConnectionProtocol.Vnc)
        {
            if (!HostSecretReferences.TryGetVncLogin(
                    host.Id,
                    host.CredentialReference,
                    out reference))
            {
                return ValueTask.FromResult<SecretMaterial?>(null);
            }
        }
        else
        {
            return ValueTask.FromResult<SecretMaterial?>(null);
        }

        return _secretStore.ResolveAsync(reference, cancellationToken);
    }

    public Task<HostProfile> CreateAsync(HostProfile draft, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(draft);

        var port = draft.Port == 0 && Enum.IsDefined(draft.Protocol)
            ? HostProfileRules.GetDefaultPort(draft.Protocol)
            : draft.Port;
        var host = HostProfileRules.NormalizeOrThrow(draft with
        {
            Id = Guid.NewGuid(),
            Port = port,
            Revision = 0,
            LastConnectedUtc = null
        });

        return _store.SaveAsync(host, cancellationToken);
    }

    public Task<HostProfile> CreateAsync(
        HostProfile draft,
        SecretMaterial loginPassword,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(draft);
        ValidateLoginPassword(loginPassword);
        ValidateNewLoginSecretSelection(draft);

        var port = draft.Port == 0
            ? HostProfileRules.GetDefaultPort(draft.Protocol)
            : draft.Port;
        var host = draft with
        {
            Id = Guid.NewGuid(),
            Port = port,
            Revision = 0,
            LastConnectedUtc = null
        };

        return SaveNewLoginSecretAsync(host, existing: null, loginPassword, cancellationToken);
    }

    public async Task<HostProfile> UpdateAsync(HostProfile host, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(host);
        if (host.Revision <= 0)
        {
            throw new ArgumentException("An existing host must include a positive revision.", nameof(host));
        }

        var existing = await _store.GetAsync(host.Id, cancellationToken).ConfigureAwait(false)
            ?? throw new HostNotFoundException(host.Id);
        var validatedProposal = HostProfileRules.NormalizeOrThrow(host with
        {
            LastConnectedUtc = existing.LastConnectedUtc
        });
        if (existing.CredentialStrategy == CredentialStrategy.StoredReference &&
            validatedProposal.CredentialStrategy == CredentialStrategy.AskEveryTime)
        {
            validatedProposal = validatedProposal with { CredentialReference = null };
        }

        var reconciled = HostProfileRules.ReconcileCredentialReferences(existing, validatedProposal);
        var normalized = HostProfileRules.NormalizeOrThrow(reconciled);

        var saved = await _store.SaveAsync(normalized, cancellationToken).ConfigureAwait(false);
        var cleanup = await CleanupAfterCommitAsync().ConfigureAwait(false);
        if (cleanup.HasFailures)
        {
            throw new HostSecretCleanupPendingException(saved, saved.Id, cleanup);
        }

        return saved;
    }

    public async Task<HostProfile> UpdateAsync(
        HostProfile host,
        SecretMaterial loginPassword,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(host);
        ValidateLoginPassword(loginPassword);
        ValidateNewLoginSecretSelection(host);
        if (host.Revision <= 0)
        {
            throw new ArgumentException("An existing host must include a positive revision.", nameof(host));
        }

        var existing = await _store.GetAsync(host.Id, cancellationToken).ConfigureAwait(false)
            ?? throw new HostNotFoundException(host.Id);
        var proposal = host with { LastConnectedUtc = existing.LastConnectedUtc };
        var saved = await SaveNewLoginSecretAsync(
            proposal,
            existing,
            loginPassword,
            cancellationToken).ConfigureAwait(false);
        var cleanup = await CleanupAfterCommitAsync().ConfigureAwait(false);
        if (cleanup.HasFailures)
        {
            throw new HostSecretCleanupPendingException(saved, saved.Id, cleanup);
        }

        return saved;
    }

    public async Task DeleteAsync(Guid id, long revision, CancellationToken cancellationToken = default)
    {
        if (id == Guid.Empty)
        {
            throw new ArgumentException("Host id is required.", nameof(id));
        }

        if (revision <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(revision), "A positive revision is required.");
        }

        await _store.DeleteAsync(id, revision, cancellationToken).ConfigureAwait(false);
        var cleanup = await CleanupAfterCommitAsync().ConfigureAwait(false);
        if (cleanup.HasFailures)
        {
            throw new HostSecretCleanupPendingException(null, id, cleanup);
        }
    }

    public Task CreateGroupAsync(
        string groupPath,
        CancellationToken cancellationToken = default)
    {
        var normalized = RequireGroupPath(groupPath);
        return _store.CreateGroupAsync(normalized, cancellationToken);
    }

    public Task RenameGroupAsync(
        string groupPath,
        string newGroupName,
        CancellationToken cancellationToken = default)
    {
        var normalized = RequireGroupPath(groupPath);
        var name = HostProfileRules.NormalizeGroupName(newGroupName);
        return _store.RenameGroupAsync(normalized, name, cancellationToken);
    }

    public Task SetGroupOrderAsync(IReadOnlyList<string> paths, CancellationToken cancellationToken = default) =>
        _store.SetGroupOrderAsync(paths, cancellationToken);

    public Task DeleteGroupAsync(
        string groupPath,
        CancellationToken cancellationToken = default)
    {
        var normalized = RequireGroupPath(groupPath);
        return _store.DeleteGroupAsync(normalized, cancellationToken);
    }

    public Task<SecretCleanupResult> RecoverSecretCleanupsAsync(
        CancellationToken cancellationToken = default)
    {
        return CleanupAsync(cancellationToken);
    }

    public async Task<HostProfile?> RecordSuccessfulConnectionAsync(
        HostProfile connectedSnapshot,
        DateTimeOffset connectedUtc,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connectedSnapshot);
        if (connectedSnapshot.Id == Guid.Empty)
        {
            throw new ArgumentException("Host id is required.", nameof(connectedSnapshot));
        }

        var current = await _store.GetAsync(connectedSnapshot.Id, cancellationToken).ConfigureAwait(false);
        if (current is null ||
            !HostIdentityComparer.AreSameEndpoint(current, connectedSnapshot))
        {
            return null;
        }

        return await _store.SaveAsync(
            current with { LastConnectedUtc = connectedUtc.ToUniversalTime() },
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<HostProfile> DuplicateAsync(
        Guid sourceId,
        string newName,
        CancellationToken cancellationToken = default)
    {
        var source = await _store.GetAsync(sourceId, cancellationToken).ConfigureAwait(false)
            ?? throw new HostNotFoundException(sourceId);
        var duplicate = HostProfileRules.NormalizeOrThrow(source with
        {
            Id = Guid.NewGuid(),
            Name = newName,
            Revision = 0,
            IsPinned = false,
            LastConnectedUtc = null,
            CredentialStrategy = CredentialStrategy.AskEveryTime,
            CredentialReference = null,
            PrivateKeyReference = null,
            SshOptions = (source.SshOptions ?? new SshOptions()) with
            {
                PrivateKeyPassphraseReference = null
            },
            RdpOptions = (source.RdpOptions ?? new RdpOptions()) with
            {
                GatewayCredentialReference = null
            },
            VncOptions = (source.VncOptions ?? new VncOptions()) with
            {
                CertificateSha256 = null
            }
        });

        return await _store.SaveAsync(duplicate, cancellationToken).ConfigureAwait(false);
    }

    public async Task<HostProfile> SetPinnedAsync(
        Guid id,
        long revision,
        bool isPinned,
        CancellationToken cancellationToken = default)
    {
        var host = await GetRequiredAsync(id, cancellationToken).ConfigureAwait(false);
        if (host.Revision != revision)
        {
            throw new HostRevisionConflictException(id, revision, host.Revision);
        }

        return await _store.SaveAsync(host with { IsPinned = isPinned }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<HostProfile> MoveToGroupAsync(
        Guid id,
        long revision,
        string groupPath,
        CancellationToken cancellationToken = default)
    {
        var host = await GetRequiredAsync(id, cancellationToken).ConfigureAwait(false);
        if (host.Revision != revision)
        {
            throw new HostRevisionConflictException(id, revision, host.Revision);
        }

        var normalized = HostProfileRules.NormalizeOrThrow(host with
        {
            GroupPath = HostProfileRules.NormalizeGroupPath(groupPath)
        });
        return await _store.SaveAsync(normalized, cancellationToken).ConfigureAwait(false);
    }

    public Task<IReadOnlyList<HostProfile>> MoveHostsToGroupAsync(
        IReadOnlyList<HostRevision> hosts,
        string? groupPath,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(hosts);
        var normalized = HostProfileRules.NormalizeGroupPath(groupPath);
        return _store.MoveHostsToGroupAsync(hosts, normalized, cancellationToken);
    }

    public Task<IReadOnlyList<string>> ListGroupsAsync(CancellationToken cancellationToken = default) =>
        _store.ListGroupsAsync(cancellationToken);

    public async Task<IReadOnlyList<HostProfile>> FindEquivalentAsync(
        HostProfile candidate,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        var hosts = await _store.ListAsync(cancellationToken).ConfigureAwait(false);
        return hosts
            .Where(host => HostIdentityComparer.AreSameEndpoint(host, candidate))
            .OrderBy(host => host.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(host => host.Id)
            .ToArray();
    }

    private async Task<HostProfile> SaveNewLoginSecretAsync(
        HostProfile host,
        HostProfile? existing,
        SecretMaterial loginPassword,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < MaxSecretReservationAttempts; attempt++)
        {
            var loginReference = CreateLoginReference(host.Id, host.Protocol);
            var proposal = host with { CredentialReference = loginReference.Value };
            if (existing is not null)
            {
                proposal = HostProfileRules.ReconcileCredentialReferences(existing, proposal) with
                {
                    CredentialReference = loginReference.Value
                };
            }

            var candidate = HostProfileRules.NormalizeOrThrow(proposal);
            try
            {
                return await _store.SaveWithLoginSecretAsync(
                        candidate,
                        (reference, token) =>
                            WriteLoginSecretSafelyAsync(reference, loginPassword, token),
                        cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (HostSecretReservationLostException) when (attempt + 1 < MaxSecretReservationAttempts)
            {
            }
            catch (HostSecretReservationLostException)
            {
                throw;
            }
            catch
            {
                _ = await CleanupAfterCommitAsync().ConfigureAwait(false);
                throw;
            }
        }

        throw new InvalidOperationException("The login secret reservation retry limit was exhausted.");
    }

    private async ValueTask WriteLoginSecretSafelyAsync(
        SecretReference reference,
        SecretMaterial loginPassword,
        CancellationToken cancellationToken)
    {
        try
        {
            await _secretStore
                .SaveAsync(reference, loginPassword, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }
        catch (SecretStoreException exception)
        {
            throw new SecretStoreException(exception.Error, SafeSecretWriteMessage);
        }
        catch (Exception)
        {
            throw new SecretStoreException(SecretStoreError.Write, SafeSecretWriteMessage);
        }
    }

    private static void ValidateLoginPassword(SecretMaterial loginPassword)
    {
        ArgumentNullException.ThrowIfNull(loginPassword);
        if (loginPassword.IsEmpty)
        {
            throw new HostValidationException(
                [new HostValidationError("loginPassword", "empty")]);
        }
    }

    private static void ValidateNewLoginSecretSelection(HostProfile host)
    {
        if (!Enum.IsDefined(host.Protocol))
        {
            throw new HostValidationException(
                [new HostValidationError("protocol", "unsupported")]);
        }

        if (host.CredentialStrategy != CredentialStrategy.StoredReference)
        {
            throw new HostValidationException(
                [new HostValidationError("credentialStrategy", "stored-reference-required")]);
        }

        if (host.Protocol is ConnectionProtocol.Telnet or ConnectionProtocol.Serial ||
            host.Protocol == ConnectionProtocol.Vnc && host.VncOptions?.Security == VncSecurityMode.None)
        {
            throw new HostValidationException(
                [new HostValidationError("protocol", "credential-unsupported")]);
        }

        if (host.Protocol == ConnectionProtocol.Ssh &&
            (host.SshOptions ?? new SshOptions()).AuthenticationMethod != SshAuthenticationMethod.Password)
        {
            throw new HostValidationException(
                [new HostValidationError("sshAuthenticationMethod", "password-required")]);
        }
    }

    private static SecretReference CreateLoginReference(Guid hostId, ConnectionProtocol protocol)
    {
        return protocol switch
        {
            ConnectionProtocol.Ssh => HostSecretReferences.CreateSshLogin(hostId, Guid.NewGuid()),
            ConnectionProtocol.Rdp => HostSecretReferences.CreateRdpLogin(hostId, Guid.NewGuid()),
            ConnectionProtocol.Vnc => HostSecretReferences.CreateVncLogin(hostId, Guid.NewGuid()),
            _ => throw new ArgumentOutOfRangeException(nameof(protocol), protocol, "Unsupported connection protocol.")
        };
    }

    private async Task<HostProfile> GetRequiredAsync(Guid id, CancellationToken cancellationToken)
    {
        if (id == Guid.Empty)
        {
            throw new ArgumentException("Host id is required.", nameof(id));
        }

        return await _store.GetAsync(id, cancellationToken).ConfigureAwait(false)
            ?? throw new HostNotFoundException(id);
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

    private static int CompareHosts(HostProfile left, HostProfile right, HostLibraryQuery query)
    {
        var comparison = query.SortBy switch
        {
            HostSortField.Name => string.Compare(left.Name, right.Name, StringComparison.OrdinalIgnoreCase),
            HostSortField.LastConnected => CompareLastConnected(left.LastConnectedUtc, right.LastConnectedUtc, query.Descending),
            _ => throw new ArgumentOutOfRangeException(nameof(query), query.SortBy, "Unsupported host sort field.")
        };

        if (query.SortBy == HostSortField.Name && query.Descending)
        {
            comparison = -comparison;
        }

        if (comparison != 0)
        {
            return comparison;
        }

        comparison = string.Compare(left.Name, right.Name, StringComparison.OrdinalIgnoreCase);
        if (comparison != 0)
        {
            return comparison;
        }

        return left.Id.CompareTo(right.Id);
    }

    private static int CompareLastConnected(DateTimeOffset? left, DateTimeOffset? right, bool descending)
    {
        if (!left.HasValue && !right.HasValue)
        {
            return 0;
        }

        if (!left.HasValue)
        {
            return 1;
        }

        if (!right.HasValue)
        {
            return -1;
        }

        var comparison = left.Value.CompareTo(right.Value);
        return descending ? -comparison : comparison;
    }

    private Task<SecretCleanupResult> CleanupAfterCommitAsync()
    {
        return CleanupAsync(CancellationToken.None);
    }

    private async Task<SecretCleanupResult> CleanupAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await _store
                .CleanupPendingSecretsAsync(_secretStore, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            return SecretCleanupResult.InspectionFailed(exception);
        }
    }
}
