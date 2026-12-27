using NestDeck.Core.Hosts;
using NestDeck.Core.Security;
using NestDeck.Data.Hosts;
using NestDeck.Security;

namespace NestDeck.Services.Hosts;

public sealed class HostLibraryService : IDisposable
{
    private const int MaxSecretReservationAttempts = 3;
    private const string SafeSecretWriteMessage =
        "The credential could not be saved to the system credential store.";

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

        var tag = query.Tag?.Trim();
        if (!string.IsNullOrEmpty(tag))
        {
            filtered = filtered.Where(host => host.Tags.Contains(tag, StringComparer.OrdinalIgnoreCase));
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

        return HostSecretReferences.TryGetLogin(host, out var reference)
            ? _secretStore.ResolveAsync(reference, cancellationToken)
            : ValueTask.FromResult<SecretMaterial?>(null);
    }

    public Task<HostProfile> CreateAsync(HostProfile draft, CancellationToken cancellationToken = default) =>
        CreateAsync(draft, null, null, cancellationToken);

    public Task<HostProfile> CreateAsync(
        HostProfile draft,
        SecretMaterial loginPassword,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(loginPassword);
        return CreateAsync(draft, loginPassword, null, cancellationToken);
    }

    public Task<HostProfile> CreateAsync(
        HostProfile draft,
        SecretMaterial? loginPassword,
        SecretMaterial? proxyPassword,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(draft);
        var host = draft with
        {
            Id = Guid.NewGuid(),
            Port = draft.Port == 0 && Enum.IsDefined(draft.Protocol)
                ? HostProfileRules.GetDefaultPort(draft.Protocol)
                : draft.Port,
            Revision = 0,
            LastConnectedUtc = null
        };

        return SaveProfileAsync(host, loginPassword, proxyPassword, cancellationToken);
    }

    public Task<HostProfile> UpdateAsync(HostProfile host, CancellationToken cancellationToken = default) =>
        UpdateAsync(host, null, null, cancellationToken);

    public Task<HostProfile> UpdateAsync(
        HostProfile host,
        SecretMaterial loginPassword,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(loginPassword);
        return UpdateAsync(host, loginPassword, null, cancellationToken);
    }

    public async Task<HostProfile> UpdateAsync(
        HostProfile host,
        SecretMaterial? loginPassword,
        SecretMaterial? proxyPassword,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(host);
        if (host.Revision <= 0)
        {
            throw new ArgumentException("An existing host must include a positive revision.", nameof(host));
        }

        var existing = await _store.GetAsync(host.Id, cancellationToken).ConfigureAwait(false)
            ?? throw new HostNotFoundException(host.Id);
        var proposal = host with { LastConnectedUtc = existing.LastConnectedUtc };
        if (loginPassword is null)
        {
            proposal = HostProfileRules.NormalizeOrThrow(proposal);
        }

        if (existing.CredentialStrategy == CredentialStrategy.StoredReference &&
            proposal.CredentialStrategy == CredentialStrategy.AskEveryTime)
        {
            proposal = proposal with { CredentialReference = null };
        }

        var reconciled = HostProfileRules.ReconcileCredentialReferences(existing, proposal);
        var saved = await SaveProfileAsync(reconciled, loginPassword, proxyPassword, cancellationToken).ConfigureAwait(false);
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

    public async Task<HostProfile> AddSshTunnelAsync(
        HostProfile connectedHost,
        SshTunnel tunnel,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connectedHost);
        ArgumentNullException.ThrowIfNull(tunnel);

        var current = await GetRequiredAsync(connectedHost.Id, cancellationToken).ConfigureAwait(false);
        if (current.Protocol != ConnectionProtocol.Ssh || !HostIdentityComparer.AreSameEndpoint(current, connectedHost))
        {
            throw new HostValidationException([new("sshTunnel", "host-changed")]);
        }

        var options = current.SshOptions;
        var updated = current with
        {
            SshOptions = options with { Tunnels = [.. options.Tunnels, tunnel] }
        };
        return await SaveProfileAsync(updated, null, null, cancellationToken).ConfigureAwait(false);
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
                ProxyCredentialReference = null,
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

    private async Task<HostProfile> SaveProfileAsync(
        HostProfile host,
        SecretMaterial? loginPassword,
        SecretMaterial? proxyPassword,
        CancellationToken cancellationToken)
    {
        if (host.Protocol == ConnectionProtocol.Ssh && host.SshOptions?.JumpHostId is not null)
        {
            await SshRoute.ResolveAsync(host, _store, cancellationToken).ConfigureAwait(false);
        }

        if (loginPassword is not null)
        {
            ValidateLoginPassword(loginPassword);
            ValidateNewLoginSecretSelection(host);
        }

        var usesProxyLogin = host.Protocol == ConnectionProtocol.Ssh &&
            !string.IsNullOrWhiteSpace(host.SshOptions?.Proxy?.Username);
        if (proxyPassword is { IsEmpty: true } || (!usesProxyLogin && proxyPassword is not null) ||
            (usesProxyLogin && proxyPassword is null && host.SshOptions?.ProxyCredentialReference is null))
        {
            throw new HostValidationException([new("sshProxyPassword", "invalid")]);
        }

        if (host.SshOptions?.Proxy?.Kind == SshProxyKind.Socks5 && proxyPassword is { ByteLength: > byte.MaxValue })
        {
            throw new HostValidationException([new("sshProxyPassword", "too-long")]);
        }

        if (loginPassword is null && proxyPassword is null)
        {
            return await _store.SaveAsync(HostProfileRules.NormalizeOrThrow(host), cancellationToken).ConfigureAwait(false);
        }

        for (var attempt = 0; attempt < MaxSecretReservationAttempts; attempt++)
        {
            var candidate = loginPassword is null ? host : WithNewLoginReference(host);
            if (proxyPassword is not null)
            {
                var reference = HostSecretReferences.CreateSshProxy(candidate.Id, Guid.NewGuid());
                candidate = candidate with
                {
                    SshOptions = candidate.SshOptions with { ProxyCredentialReference = reference.Value }
                };
            }

            candidate = HostProfileRules.NormalizeOrThrow(candidate);
            try
            {
                return await _store.SaveWithSecretsAsync(
                    candidate,
                    loginPassword is null ? null : (reference, token) => WriteSecretSafelyAsync(reference, loginPassword, token),
                    proxyPassword is null ? null : (reference, token) => WriteSecretSafelyAsync(reference, proxyPassword, token),
                    cancellationToken).ConfigureAwait(false);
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

        throw new InvalidOperationException("The credential reservation retry limit was exhausted.");
    }

    private async ValueTask WriteSecretSafelyAsync(
        SecretReference reference,
        SecretMaterial secret,
        CancellationToken cancellationToken)
    {
        try
        {
            await _secretStore
                .SaveAsync(reference, secret, cancellationToken)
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

        if (host.Protocol is ConnectionProtocol.Telnet or ConnectionProtocol.Serial or ConnectionProtocol.Local ||
            host.Protocol == ConnectionProtocol.Vnc && host.VncOptions?.Security == VncSecurityMode.None)
        {
            throw new HostValidationException(
                [new HostValidationError("protocol", "credential-unsupported")]);
        }
    }

    private static HostProfile WithNewLoginReference(HostProfile host)
    {
        var secretId = Guid.NewGuid();
        if (host.Protocol == ConnectionProtocol.Ssh &&
            host.SshOptions?.AuthenticationMethod == SshAuthenticationMethod.PrivateKey)
        {
            var passphrase = HostSecretReferences.CreateSshPrivateKeyPassphrase(host.Id, secretId);
            return host with
            {
                SshOptions = host.SshOptions with { PrivateKeyPassphraseReference = passphrase.Value }
            };
        }

        var reference = host.Protocol switch
        {
            ConnectionProtocol.Ssh => HostSecretReferences.CreateSshLogin(host.Id, secretId),
            ConnectionProtocol.Rdp => HostSecretReferences.CreateRdpLogin(host.Id, secretId),
            ConnectionProtocol.Vnc => HostSecretReferences.CreateVncLogin(host.Id, secretId),
            _ => throw new ArgumentOutOfRangeException(nameof(host))
        };
        return host with { CredentialReference = reference.Value };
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
