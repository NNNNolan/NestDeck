using NestDeck.Core.Connections;
using NestDeck.Core.Hosts;
using NestDeck.Core.Importing;
using NestDeck.Core.Security;
using NestDeck.Importers;

namespace NestDeck.Services.Importing;

public sealed partial class HostImportService
{
    private const ImportUpdateFields EditableFields =
        ImportUpdateFields.Name | ImportUpdateFields.Group | ImportUpdateFields.Tags;

    private readonly ImportEngine _importEngine;
    private readonly IHostStore _hostStore;
    private readonly ISecretStore? _secretStore;

    public HostImportService(ImportEngine importEngine, IHostStore hostStore, ISecretStore? secretStore = null)
    {
        ArgumentNullException.ThrowIfNull(importEngine);
        ArgumentNullException.ThrowIfNull(hostStore);

        _importEngine = importEngine;
        _hostStore = hostStore;
        _secretStore = secretStore;
    }

    public async Task<HostImportPlan> PreviewAsync(
        ImportRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var imported = await _importEngine
            .ImportAsync(request, cancellationToken)
            .ConfigureAwait(false);
        var catalog = await Task
            .Run(
                () => _hostStore.GetImportCatalogAsync(cancellationToken),
                cancellationToken)
            .ConfigureAwait(false);

        var plan = BuildPlan(
            imported.Candidates,
            imported.Diagnostics,
            imported.IsComplete,
            catalog);
        plan.CredentialLimits = request.EffectiveLimits;
        return plan;
    }

    public Task<HostImportCommitResult> CommitAsync(
        HostImportPlan plan,
        IReadOnlyList<ImportSelection> selections,
        string? targetGroup = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(selections);
        cancellationToken.ThrowIfCancellationRequested();

        return Task.Run(
            () => CommitCoreAsync(plan, selections, targetGroup, migrateCredentials: false, cancellationToken),
            cancellationToken);
    }

    private async Task<HostImportCommitResult> CommitCoreAsync(
        HostImportPlan plan,
        IReadOnlyList<ImportSelection> selections,
        string? targetGroup,
        bool migrateCredentials,
        CancellationToken cancellationToken)
    {
        var normalizedTargetGroup = targetGroup is null
            ? null
            : HostProfileRules.NormalizeGroupPath(targetGroup);
        var selected = NormalizeSelections(plan, selections);
        var commit = BuildCommit(plan, selected, normalizedTargetGroup);

        if (commit.Hosts.Count == 0)
        {
            return commit.ToResult();
        }

        var committed = migrateCredentials && commit.CredentialRows.Count > 0
            ? await CommitCredentialRowsAsync(plan, commit, cancellationToken).ConfigureAwait(false)
            : await _hostStore.TryCommitImportAsync(
                plan.Catalog,
                commit.Hosts,
                commit.SourceBindings,
                cancellationToken)
            .ConfigureAwait(false);
        if (committed)
        {
            return commit.ToResult();
        }

        var catalog = await _hostStore
            .GetImportCatalogAsync(cancellationToken)
            .ConfigureAwait(false);
        var refreshed = BuildPlan(
            plan.Rows.Select(row => row.Candidate).ToArray(),
            plan.SourceDiagnostics,
            plan.SourceIsComplete,
            catalog);
        refreshed.CredentialLimits = plan.CredentialLimits;
        refreshed = AppendStaleDiagnostic(plan, refreshed);

        return new HostImportCommitResult(
            0,
            0,
            plan.Rows.Count,
            0,
            refreshed)
        {
            Unselected = commit.Unselected,
            Blocked = commit.Blocked
        };
    }

    private static HostImportPlan BuildPlan(
        IReadOnlyList<ImportCandidate> candidates,
        IReadOnlyList<ImportDiagnostic> sourceDiagnostics,
        bool sourceIsComplete,
        HostImportCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        ArgumentNullException.ThrowIfNull(sourceDiagnostics);
        ArgumentNullException.ThrowIfNull(catalog);

        var hostsById = catalog.Hosts.ToDictionary(host => host.Id);
        var bindingsBySource = catalog.SourceBindings
            .GroupBy(binding => binding.Source)
            .ToDictionary(group => group.Key, group => group.ToArray());
        var existingByEndpoint = IndexHostsByEndpoint(catalog.Hosts);
        var decisions = candidates
            .Select((candidate, index) => CreateInitialDecision(candidate, index))
            .ToArray();

        ApplySourceKeyConflicts(decisions);

        foreach (var decision in decisions.Where(decision => decision.State == ImportPlanState.New))
        {
            if (decision.SourceKey is { } sourceKey)
            {
                ResolveStableSource(
                    decision,
                    sourceKey,
                    bindingsBySource,
                    hostsById);
            }
            else
            {
                ResolveByEndpoint(decision, existingByEndpoint);
            }
        }

        ApplyBatchEndpointConflicts(decisions);
        ApplyExistingDifferences(decisions);

        var diagnostics = new List<ImportDiagnostic>(sourceDiagnostics);
        diagnostics.AddRange(candidates.SelectMany(candidate => candidate.Diagnostics));
        diagnostics.AddRange(decisions
            .Where(decision => decision.PlanDiagnostic is not null)
            .Select(decision => decision.PlanDiagnostic!));

        var rows = decisions
            .Select(decision => decision.ToPlanRow())
            .ToArray();

        return new HostImportPlan(
            Array.AsReadOnly(rows),
            Array.AsReadOnly(diagnostics.ToArray()),
            sourceIsComplete,
            catalog,
            sourceDiagnostics,
            sourceIsComplete);
    }

    private static RowDecision CreateInitialDecision(
        ImportCandidate candidate,
        int index)
    {
        ArgumentNullException.ThrowIfNull(candidate);

        var sourceKey = TryCreateSourceKey(candidate);
        if (candidate.SourceFormat == ImportFormat.Motty &&
            sourceKey is null &&
            candidate.Diagnostics.Any(diagnostic =>
                diagnostic.Code == "motty-stable-id-invalid"))
        {
            return new RowDecision(
                index,
                candidate,
                null,
                ImportPlanState.Blocked,
                "motty-record-id-invalid",
                CreateDiagnostic(
                    ImportDiagnosticSeverity.Error,
                    "motty-record-id-invalid",
                    "MoTTY 稳定 id 必须为 1 到 256 个非空白字符且不能包含控制字符",
                    candidate.Location));
        }

        if (candidate.State == ImportCandidateState.Blocked || !candidate.CanSubmit)
        {
            return new RowDecision(
                index,
                candidate,
                null,
                ImportPlanState.Blocked,
                candidate.State == ImportCandidateState.Blocked
                    ? "candidate-blocked"
                    : "candidate-incomplete");
        }

        return new RowDecision(
            index,
            candidate,
            sourceKey,
            ImportPlanState.New,
            "new");
    }

    private static void ApplySourceKeyConflicts(IReadOnlyList<RowDecision> decisions)
    {
        foreach (var group in decisions
                     .Where(decision => decision.State is not ImportPlanState.Blocked)
                     .Where(decision => decision.SourceKey is not null)
                     .GroupBy(decision => decision.SourceKey!))
        {
            var rows = group.ToArray();
            if (rows.Length < 2)
            {
                continue;
            }

            var firstHost = rows[0].Candidate.Host;
            var sameEndpoint = rows.All(row =>
                HostIdentityComparer.AreSameEndpoint(firstHost, row.Candidate.Host));
            if (sameEndpoint)
            {
                foreach (var duplicate in rows.Skip(1))
                {
                    duplicate.SetConflict(
                        "duplicate-source-record",
                        "同一来源记录在本次导入中重复出现");
                }
            }
            else
            {
                foreach (var conflict in rows)
                {
                    conflict.SetConflict(
                        "source-binding-endpoint-conflict",
                        "同一来源记录指向了不同端点，无法确定要保留的记录");
                }
            }
        }
    }

    private static void ResolveStableSource(
        RowDecision decision,
        ImportSourceKey sourceKey,
        IReadOnlyDictionary<ImportSourceKey, ImportSourceBinding[]> bindingsBySource,
        IReadOnlyDictionary<Guid, HostProfile> hostsById)
    {
        if (!bindingsBySource.TryGetValue(sourceKey, out var bindings))
        {
            return;
        }

        if (bindings.Length != 1)
        {
            decision.SetConflict(
                "source-binding-endpoint-conflict",
                "来源记录存在多个绑定，无法确定目标主机");
            return;
        }

        if (!hostsById.TryGetValue(bindings[0].HostId, out var host))
        {
            decision.SetConflict(
                "source-binding-target-missing",
                "来源记录绑定的主机已不存在");
            return;
        }

        if (!HostIdentityComparer.AreSameEndpoint(host, decision.Candidate.Host))
        {
            decision.SetConflict(
                "source-binding-endpoint-conflict",
                "来源记录已绑定到不同端点的主机");
            return;
        }

        decision.SetExisting(host);
    }

    private static void ResolveByEndpoint(
        RowDecision decision,
        IReadOnlyDictionary<EndpointBucket, HostProfile[]> existingByEndpoint)
    {
        var matches = GetEndpointMatches(decision.Candidate.Host, existingByEndpoint);
        if (matches.Count == 0)
        {
            return;
        }

        if (matches.Count == 1)
        {
            decision.SetExisting(matches[0]);
            return;
        }

        decision.SetConflict(
            "multiple-existing-matches",
            "多个现有主机具有相同连接身份，无法自动选择");
    }

    private static void ApplyBatchEndpointConflicts(IReadOnlyList<RowDecision> decisions)
    {
        var clusters = decisions
            .Where(decision =>
                decision.State is ImportPlanState.New or ImportPlanState.Existing)
            .GroupBy(decision => GetEndpointBucket(decision.Candidate.Host))
            .SelectMany(group => ClusterByEndpoint(group.ToArray()));

        foreach (var cluster in clusters)
        {
            var stableRows = cluster
                .Where(row => row.SourceKey is not null)
                .ToArray();
            var anonymousRows = cluster
                .Where(row => row.SourceKey is null)
                .ToArray();
            if (anonymousRows.Length == 0)
            {
                continue;
            }

            var conflicts = stableRows.Length > 0
                ? anonymousRows
                : anonymousRows.Skip(1);
            foreach (var duplicate in conflicts)
            {
                duplicate.SetConflict(
                    "batch-endpoint-conflict",
                    stableRows.Length > 0
                        ? "同一端点同时存在稳定与无稳定标识的记录，无法确定匿名记录"
                        : "同一端点在同一批次出现了多条无稳定标识的记录");
            }
        }
    }

    private static IEnumerable<RowDecision[]> ClusterByEndpoint(
        IReadOnlyList<RowDecision> rows)
    {
        var remaining = rows.ToList();
        while (remaining.Count > 0)
        {
            var first = remaining[0];
            var cluster = new List<RowDecision> { first };
            remaining.RemoveAt(0);

            for (var index = remaining.Count - 1; index >= 0; index--)
            {
                if (HostIdentityComparer.AreSameEndpoint(
                        first.Candidate.Host,
                        remaining[index].Candidate.Host))
                {
                    cluster.Add(remaining[index]);
                    remaining.RemoveAt(index);
                }
            }

            if (cluster.Count > 1)
            {
                yield return cluster.ToArray();
            }
        }
    }

    private static void ApplyExistingDifferences(IReadOnlyList<RowDecision> decisions)
    {
        foreach (var decision in decisions.Where(decision => decision.ExistingHost is not null))
        {
            var candidate = decision.Candidate;
            var existing = decision.ExistingHost!;
            var updates = ImportUpdateFields.None;

            if (!string.Equals(existing.Name, candidate.Host.Name, StringComparison.Ordinal))
            {
                updates |= ImportUpdateFields.Name;
            }

            if (!string.Equals(existing.GroupPath, candidate.Host.GroupPath, StringComparison.Ordinal))
            {
                updates |= ImportUpdateFields.Group;
            }

            if (!TagsEqual(existing.Tags, candidate.Host.Tags))
            {
                updates |= ImportUpdateFields.Tags;
            }

            decision.AvailableUpdates = updates;
            decision.ReasonCode = updates == ImportUpdateFields.None
                ? "existing"
                : "existing-diff";
        }
    }

    private static IReadOnlyDictionary<EndpointBucket, HostProfile[]> IndexHostsByEndpoint(
        IReadOnlyList<HostProfile> hosts)
    {
        return hosts
            .GroupBy(GetEndpointBucket)
            .ToDictionary(group => group.Key, group => group.ToArray());
    }

    private static IReadOnlyList<HostProfile> GetEndpointMatches(
        HostProfile candidate,
        IReadOnlyDictionary<EndpointBucket, HostProfile[]> existingByEndpoint)
    {
        return existingByEndpoint.TryGetValue(GetEndpointBucket(candidate), out var candidates)
            ? candidates
                .Where(existing => HostIdentityComparer.AreSameEndpoint(existing, candidate))
                .ToArray()
            : Array.Empty<HostProfile>();
    }

    private static EndpointBucket GetEndpointBucket(HostProfile host)
    {
        var endpoint = NetworkEndpoint.Create(host.Address, host.Port);
        return new EndpointBucket(host.Protocol, endpoint.Host, endpoint.Port);
    }

    private static Dictionary<int, ImportUpdateFields> NormalizeSelections(
        HostImportPlan plan,
        IReadOnlyList<ImportSelection> selections)
    {
        var selected = new Dictionary<int, ImportUpdateFields>();
        foreach (var selection in selections)
        {
            ArgumentNullException.ThrowIfNull(selection);
            if (selection.Index < 0 || selection.Index >= plan.Rows.Count)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(selections),
                    selection.Index,
                    "Import selection index is outside the plan.");
            }

            selected.TryAdd(selection.Index, selection.Fields & EditableFields);
        }

        return selected;
    }

    private static CommitBuild BuildCommit(
        HostImportPlan plan,
        IReadOnlyDictionary<int, ImportUpdateFields> selected,
        string? targetGroup)
    {
        var hosts = new List<HostProfile>();
        var credentialRows = new Dictionary<ImportCandidate, int>(ReferenceEqualityComparer.Instance);
        var bindings = new List<ImportSourceBinding>();
        var diagnostics = new List<ImportDiagnostic>();
        var updatedHostIds = new HashSet<Guid>();
        var newSourceKeys = new HashSet<ImportSourceKey>();
        var hostsById = plan.Catalog.Hosts.ToDictionary(host => host.Id);
        var added = 0;
        var updated = 0;
        var failed = 0;
        var unselected = 0;
        var blocked = 0;

        foreach (var row in plan.Rows)
        {
            var isSelected = selected.TryGetValue(row.Index, out var fields);
            if (row.State is ImportPlanState.Conflict or ImportPlanState.Blocked)
            {
                blocked++;
                continue;
            }

            if (!isSelected)
            {
                unselected++;
                continue;
            }

            if (row.State == ImportPlanState.New)
            {
                if (TryBuildNewHost(
                        row,
                        targetGroup,
                        hosts,
                        bindings,
                        newSourceKeys,
                        diagnostics))
                {
                    if (row.CanMigrateCredentials)
                    {
                        credentialRows.Add(row.Candidate, hosts.Count - 1);
                    }

                    added++;
                }
                else
                {
                    failed++;
                }

                continue;
            }

            if (fields == ImportUpdateFields.None)
            {
                continue;
            }

            var outcome = TryBuildExistingHost(
                hostsById,
                row,
                fields,
                targetGroup,
                hosts,
                updatedHostIds,
                diagnostics);
            if (outcome == UpdateOutcome.Updated)
            {
                updated++;
            }
            else if (outcome == UpdateOutcome.Failed)
            {
                failed++;
            }
        }

        return new CommitBuild(
            hosts,
            credentialRows,
            bindings,
            diagnostics,
            added,
            updated,
            failed,
            unselected,
            blocked,
            plan.Rows.Count);
    }

    private static bool TryBuildNewHost(
        ImportPlanRow row,
        string? targetGroup,
        ICollection<HostProfile> hosts,
        ICollection<ImportSourceBinding> bindings,
        ISet<ImportSourceKey> newSourceKeys,
        ICollection<ImportDiagnostic> diagnostics)
    {
        try
        {
            var host = row.Candidate.Host with
            {
                Id = Guid.NewGuid(),
                GroupPath = targetGroup ?? row.Candidate.Host.GroupPath,
                CredentialReference = null,
                SshOptions = (row.Candidate.Host.SshOptions ?? new SshOptions()) with
                {
                    PrivateKeyPassphraseReference = null
                },
                RdpOptions = (row.Candidate.Host.RdpOptions ?? new RdpOptions()) with
                {
                    GatewayCredentialReference = null
                },
                Revision = 0
            };
            host = HostProfileRules.NormalizeOrThrow(host);

            var sourceKey = TryCreateSourceKey(row.Candidate);
            if (sourceKey is not null &&
                !newSourceKeys.Add(sourceKey))
            {
                diagnostics.Add(CreateRowDiagnostic(
                    "duplicate-source-record",
                    "同一来源记录在本次导入中重复出现",
                    row.Candidate.Location));
                return false;
            }

            hosts.Add(host);
            if (sourceKey is not null)
            {
                bindings.Add(new ImportSourceBinding(sourceKey, host.Id));
            }

            return true;
        }
        catch (HostValidationException)
        {
            diagnostics.Add(CreateRowDiagnostic(
                "import-row-invalid",
                "导入字段未通过校验",
                row.Candidate.Location));
            return false;
        }
    }

    private static UpdateOutcome TryBuildExistingHost(
        IReadOnlyDictionary<Guid, HostProfile> hostsById,
        ImportPlanRow row,
        ImportUpdateFields fields,
        string? targetGroup,
        ICollection<HostProfile> hosts,
        ISet<Guid> updatedHostIds,
        ICollection<ImportDiagnostic> diagnostics)
    {
        if (row.ExistingHostId is not { } existingHostId ||
            !hostsById.TryGetValue(existingHostId, out var existing))
        {
            diagnostics.Add(CreateRowDiagnostic(
                "source-binding-target-missing",
                "要更新的现有主机已不存在",
                row.Candidate.Location));
            return UpdateOutcome.Failed;
        }

        var name = (fields & ImportUpdateFields.Name) != 0
            ? row.Candidate.Host.Name
            : existing.Name;
        var group = (fields & ImportUpdateFields.Group) != 0
            ? targetGroup ?? row.Candidate.Host.GroupPath
            : existing.GroupPath;
        var tags = (fields & ImportUpdateFields.Tags) != 0
            ? row.Candidate.Host.Tags
            : existing.Tags;
        var hasChange =
            !string.Equals(existing.Name, name, StringComparison.Ordinal) ||
            !string.Equals(existing.GroupPath, group, StringComparison.Ordinal) ||
            !TagsEqual(existing.Tags, tags);
        if (!hasChange)
        {
            return UpdateOutcome.Skipped;
        }

        if (!updatedHostIds.Add(existing.Id))
        {
            diagnostics.Add(CreateDiagnostic(
                ImportDiagnosticSeverity.Warning,
                "duplicate-target-skipped",
                "同一现有主机在本次导入中只更新一次",
                row.Candidate.Location));
            return UpdateOutcome.Skipped;
        }

        try
        {
            var updated = HostProfileRules.NormalizeOrThrow(existing with
            {
                Name = name,
                GroupPath = group,
                Tags = tags
            });
            hosts.Add(updated);
            return UpdateOutcome.Updated;
        }
        catch (HostValidationException)
        {
            diagnostics.Add(CreateRowDiagnostic(
                "import-row-invalid",
                "导入字段未通过校验",
                row.Candidate.Location));
            return UpdateOutcome.Failed;
        }
    }

    private static ImportSourceKey? TryCreateSourceKey(
        ImportCandidate candidate)
    {
        return candidate.StableSourceKey is { } sourceKey &&
               sourceKey.Format == candidate.SourceFormat &&
               ImportSourceKey.IsValidRecordId(sourceKey.RecordId)
            ? sourceKey
            : null;
    }

    private static bool TagsEqual(
        IReadOnlyList<string>? left,
        IReadOnlyList<string>? right)
    {
        var leftTags = new HashSet<string>(
            left ?? Array.Empty<string>(),
            StringComparer.OrdinalIgnoreCase);
        var rightTags = new HashSet<string>(
            right ?? Array.Empty<string>(),
            StringComparer.OrdinalIgnoreCase);
        return leftTags.SetEquals(rightTags);
    }

    private static ImportDiagnostic CreateRowDiagnostic(
        string code,
        string message,
        ImportSourceLocation location)
    {
        return CreateDiagnostic(
            ImportDiagnosticSeverity.Error,
            code,
            message,
            location);
    }

    private static ImportDiagnostic CreateDiagnostic(
        ImportDiagnosticSeverity severity,
        string code,
        string message,
        ImportSourceLocation location)
    {
        return new ImportDiagnostic(
            severity,
            code,
            message,
            location);
    }

    private static HostImportPlan AppendStaleDiagnostic(
        HostImportPlan previous,
        HostImportPlan refreshed)
    {
        var location = previous.Rows.Count > 0
            ? previous.Rows[0].Candidate.Location
            : new ImportSourceLocation("import-plan");
        var diagnostic = new ImportDiagnostic(
            ImportDiagnosticSeverity.Warning,
            "import-plan-stale",
            "主机库在预览后已变化，请重新确认导入差异",
            location);
        return refreshed.WithDiagnostics(
            Array.AsReadOnly(refreshed.Diagnostics.Append(diagnostic).ToArray()));
    }

    private readonly record struct EndpointBucket(
        ConnectionProtocol Protocol,
        string Host,
        int Port);

    private sealed class RowDecision(
        int index,
        ImportCandidate candidate,
        ImportSourceKey? sourceKey,
        ImportPlanState state,
        string? reasonCode,
        ImportDiagnostic? planDiagnostic = null)
    {
        public int Index { get; } = index;

        public ImportCandidate Candidate { get; } = candidate;

        public ImportSourceKey? SourceKey { get; } = sourceKey;

        public ImportPlanState State { get; private set; } = state;

        public string? ReasonCode { get; set; } = reasonCode;

        public HostProfile? ExistingHost { get; private set; }

        public ImportUpdateFields AvailableUpdates { get; set; }

        public ImportDiagnostic? PlanDiagnostic { get; private set; } = planDiagnostic;

        public void SetExisting(HostProfile host)
        {
            State = ImportPlanState.Existing;
            ExistingHost = host;
        }

        public void SetConflict(
            string code,
            string message)
        {
            State = ImportPlanState.Conflict;
            ReasonCode = code;
            ExistingHost = null;
            AvailableUpdates = ImportUpdateFields.None;
            PlanDiagnostic = new ImportDiagnostic(
                ImportDiagnosticSeverity.Error,
                code,
                message,
                Candidate.Location);
        }

        public ImportPlanRow ToPlanRow()
        {
            return new ImportPlanRow(
                Index,
                Candidate,
                State,
                AvailableUpdates,
                ReasonCode)
            {
                ExistingHostId = ExistingHost?.Id,
                ExistingName = ExistingHost?.Name,
                ExistingGroupPath = ExistingHost?.GroupPath,
                ExistingTags = ExistingHost?.Tags ?? Array.Empty<string>()
            };
        }
    }

    private enum UpdateOutcome
    {
        Updated,
        Skipped,
        Failed
    }

    private sealed record CommitBuild(
        IReadOnlyList<HostProfile> Hosts,
        IReadOnlyDictionary<ImportCandidate, int> CredentialRows,
        IReadOnlyList<ImportSourceBinding> SourceBindings,
        IReadOnlyList<ImportDiagnostic> Diagnostics,
        int Added,
        int Updated,
        int Failed,
        int Unselected,
        int Blocked,
        int RowCount)
    {
        public HostImportCommitResult ToResult()
        {
            return new HostImportCommitResult(
                Added,
                Updated,
                RowCount - Added - Updated - Failed,
                Failed)
            {
                Unselected = Unselected,
                Blocked = Blocked,
                Diagnostics = Diagnostics
            };
        }
    }
}
