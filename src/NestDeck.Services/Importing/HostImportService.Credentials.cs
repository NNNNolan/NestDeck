using NestDeck.Core.Hosts;
using NestDeck.Core.Importing;
using NestDeck.Core.Security;
using NestDeck.Importers;

namespace NestDeck.Services.Importing;

public sealed partial class HostImportService
{
    public Task<HostImportCommitResult> CommitWithCredentialsAsync(
        HostImportPlan plan,
        IReadOnlyList<ImportSelection> selections,
        string? targetGroup = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(selections);
        return Task.Run(
            () => CommitCoreAsync(plan, selections, targetGroup, migrateCredentials: true, cancellationToken),
            cancellationToken);
    }

    private async Task<bool> CommitCredentialRowsAsync(
        HostImportPlan plan, CommitBuild commit, CancellationToken cancellationToken)
    {
        var store = _secretStore ?? throw CredentialMigrationFailed();
        var hosts = commit.Hosts.ToArray();
        var credentials = new Dictionary<SecretReference, SecretMaterial>();
        try
        {
            try
            {
                ImportEngine.ReadOneRemoteCredentials(commit.CredentialRows.Keys.ToArray(), plan.CredentialLimits,
                    Capture, cancellationToken);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException ||
                exception is ImportFormatException { Code: not "credential-migration-failed" })
            {
                throw new ImportFormatException("credential-source-changed", "1Remote 导出文件已变更或无法读取，请重新预览");
            }

            bool committed;
            try
            {
                committed = await _hostStore.TryCommitCredentialImportAsync(plan.Catalog, hosts,
                    commit.SourceBindings, credentials, store, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception)
            {
                await EnsureCleanupAsync(store, credentials.Keys.ToHashSet()).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                throw CredentialMigrationFailed();
            }

            if (!committed)
            {
                await EnsureCleanupAsync(store, credentials.Keys.ToHashSet()).ConfigureAwait(false);
            }

            return committed;
        }
        finally
        {
            foreach (var secret in credentials.Values)
            {
                secret.Dispose();
            }
        }

        void Capture(ImportCandidate candidate, ImportCredentialPresence field, SecretMaterial secret)
        {
            if (secret.IsEmpty)
            {
                throw CredentialMigrationFailed();
            }

            var index = commit.CredentialRows[candidate];
            var host = hosts[index];
            SecretReference reference;
            if (field == ImportCredentialPresence.GatewayPassword)
            {
                reference = HostSecretReferences.CreateRdpGateway(host.Id, Guid.NewGuid());
                hosts[index] = host with { RdpOptions = host.RdpOptions! with { GatewayCredentialReference = reference.Value } };
            }
            else
            {
                reference = host.Protocol == ConnectionProtocol.Ssh
                    ? HostSecretReferences.CreateSshLogin(host.Id, Guid.NewGuid())
                    : HostSecretReferences.CreateRdpLogin(host.Id, Guid.NewGuid());
                hosts[index] = host with
                {
                    CredentialStrategy = CredentialStrategy.StoredReference,
                    CredentialReference = reference.Value,
                };
            }

            credentials.Add(reference, secret.Copy());
        }
    }

    private async Task EnsureCleanupAsync(ISecretStore store, IReadOnlySet<SecretReference> references)
    {
        try
        {
            var cleanup = await _hostStore.CleanupPendingSecretsAsync(store, references, CancellationToken.None).ConfigureAwait(false);
            if (!cleanup.HasFailures)
            {
                return;
            }
        }
        catch (Exception)
        {
            // The cleanup journal remains available for the next cleanup attempt.
        }

        throw new ImportFormatException("credential-migration-cleanup-pending", "凭据迁移未提交，系统凭据清理待重试");
    }

    private static ImportFormatException CredentialMigrationFailed() =>
        new("credential-migration-failed", "无法保存迁移的凭据，主机导入未提交");
}
