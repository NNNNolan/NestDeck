using NestDeck.Core.Importing;

namespace NestDeck.Services.Importing;

public enum ImportPlanState
{
    New,
    Existing,
    Conflict,
    Blocked
}

[Flags]
public enum ImportUpdateFields
{
    None = 0,
    Name = 1,
    Group = 2,
    Tags = 4
}

public sealed record ImportPlanRow(
    int Index,
    ImportCandidate Candidate,
    ImportPlanState State,
    ImportUpdateFields AvailableUpdates,
    string? ReasonCode)
{
    public Guid? ExistingHostId { get; init; }

    public string? ExistingName { get; init; }

    public string? ExistingGroupPath { get; init; }

    public IReadOnlyList<string> ExistingTags { get; init; } = Array.Empty<string>();

    public bool IsSelectable => State is ImportPlanState.New or ImportPlanState.Existing;

    public bool CanMigrateCredentials => State == ImportPlanState.New && Candidate.CredentialSource is not null;
}

public sealed class HostImportPlan
{
    internal HostImportPlan(
        IReadOnlyList<ImportPlanRow> rows,
        IReadOnlyList<ImportDiagnostic> diagnostics,
        bool isComplete,
        HostImportCatalog catalog,
        IReadOnlyList<ImportDiagnostic> sourceDiagnostics,
        bool sourceIsComplete)
    {
        Rows = rows;
        Diagnostics = diagnostics;
        IsComplete = isComplete;
        Catalog = catalog;
        SourceDiagnostics = sourceDiagnostics;
        SourceIsComplete = sourceIsComplete;
    }

    public IReadOnlyList<ImportPlanRow> Rows { get; }

    public IReadOnlyList<ImportDiagnostic> Diagnostics { get; }

    public bool IsComplete { get; }

    public bool CanMigrateCredentials => Rows.Any(row => row.CanMigrateCredentials);

    internal ImportLimits CredentialLimits { get; set; } = ImportLimits.Default;

    internal HostImportCatalog Catalog { get; }

    internal IReadOnlyList<ImportDiagnostic> SourceDiagnostics { get; }

    internal bool SourceIsComplete { get; }

    internal HostImportPlan WithDiagnostics(IReadOnlyList<ImportDiagnostic> diagnostics)
    {
        return new HostImportPlan(
            Rows,
            diagnostics,
            IsComplete,
            Catalog,
            SourceDiagnostics,
            SourceIsComplete) { CredentialLimits = CredentialLimits };
    }
}

public sealed record ImportSelection(
    int Index,
    ImportUpdateFields Fields = ImportUpdateFields.None);

public sealed record HostImportCommitResult(
    int Added,
    int Updated,
    int Skipped,
    int Failed,
    HostImportPlan? RefreshedPlan = null)
{
    public int Unselected { get; init; }

    public int Blocked { get; init; }

    public IReadOnlyList<ImportDiagnostic> Diagnostics { get; init; } =
        Array.Empty<ImportDiagnostic>();
}
