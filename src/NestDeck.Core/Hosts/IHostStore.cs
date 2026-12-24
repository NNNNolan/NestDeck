using NestDeck.Core.Importing;
using NestDeck.Core.Security;

namespace NestDeck.Core.Hosts;

public interface IHostStore
{
    Task<IReadOnlyList<HostProfile>> ListAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyList<string>> ListGroupsAsync(CancellationToken cancellationToken = default);

    Task CreateGroupAsync(string groupPath, CancellationToken cancellationToken = default);

    Task RenameGroupAsync(
        string groupPath,
        string newGroupName,
        CancellationToken cancellationToken = default);

    Task SetGroupOrderAsync(IReadOnlyList<string> paths, CancellationToken cancellationToken = default);

    Task<HostProfile?> GetAsync(Guid id, CancellationToken cancellationToken = default);

    Task<HostProfile> SaveAsync(HostProfile host, CancellationToken cancellationToken = default);

    Task<HostProfile> SaveWithLoginSecretAsync(
        HostProfile host,
        Func<SecretReference, CancellationToken, ValueTask> writeLoginSecret,
        CancellationToken cancellationToken = default);

    Task<HostProfile> SaveWithSecretsAsync(
        HostProfile host,
        Func<SecretReference, CancellationToken, ValueTask>? writeLoginSecret,
        Func<SecretReference, CancellationToken, ValueTask>? writeProxySecret,
        CancellationToken cancellationToken = default) =>
        writeLoginSecret is not null && writeProxySecret is null
            ? SaveWithLoginSecretAsync(host, writeLoginSecret, cancellationToken)
            : throw new NotSupportedException("The host store does not support a separate proxy credential.");

    Task DeleteAsync(Guid id, long expectedRevision, CancellationToken cancellationToken = default);

    Task DeleteGroupAsync(string groupPath, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<HostProfile>> MoveHostsToGroupAsync(
        IReadOnlyList<HostRevision> hosts,
        string? groupPath,
        CancellationToken cancellationToken = default);

    Task<SecretCleanupResult> CleanupPendingSecretsAsync(
        ISecretStore secretStore,
        CancellationToken cancellationToken = default);

    Task<SecretCleanupResult> CleanupPendingSecretsAsync(
        ISecretStore secretStore,
        IReadOnlySet<SecretReference> references,
        CancellationToken cancellationToken = default) =>
        CleanupPendingSecretsAsync(secretStore, cancellationToken);

    Task<HostImportCatalog> GetImportCatalogAsync(
        CancellationToken cancellationToken = default);

    Task<bool> TryCommitImportAsync(
        HostImportCatalog expected,
        IReadOnlyList<HostProfile> hosts,
        IReadOnlyList<ImportSourceBinding> sourceBindings,
        CancellationToken cancellationToken = default);

    Task<bool> TryCommitCredentialImportAsync(
        HostImportCatalog expected,
        IReadOnlyList<HostProfile> hosts,
        IReadOnlyList<ImportSourceBinding> sourceBindings,
        IReadOnlyDictionary<SecretReference, SecretMaterial> credentials,
        ISecretStore secretStore,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("The host store does not support credential migration.");
}
