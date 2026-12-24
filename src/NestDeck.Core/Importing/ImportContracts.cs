using NestDeck.Core.Hosts;

namespace NestDeck.Core.Importing;

public enum ImportFormat
{
    Auto,
    Csv,
    OpenSsh,
    Motty,
    OneRemoteJson,
    PuTTY,
    MobaXterm,
    SecureCrt,
    Xshell,
    FinalShell,
    Tabby,
    Netcatty,
    // Existing databases may still contain source bindings with this value.
    // Keep its numeric value so those hosts can be loaded and deleted normally.
    OneRemoteSqlite = 12
}

public enum ImportCandidateState
{
    Ready,
    NeedsConfiguration,
    Blocked
}

public enum ImportDiagnosticSeverity
{
    Warning,
    Error
}

[Flags]
public enum ImportCredentialPresence
{
    None = 0,
    Password = 1,
    GatewayPassword = 2,
    Encrypted = 4
}

public sealed record ImportSourceLocation(
    string SourceName,
    int? Line = null,
    string? RecordId = null)
{
    public override string ToString()
    {
        var record = string.IsNullOrWhiteSpace(RecordId) ? SourceName : $"{SourceName} [{RecordId}]";
        return Line is null ? record : $"{record}:{Line}";
    }
}

public sealed record ImportDiagnostic(
    ImportDiagnosticSeverity Severity,
    string Code,
    string Message,
    ImportSourceLocation Location);

public sealed record ImportCandidate(
    HostProfile Host,
    ImportSourceLocation Location,
    ImportCandidateState State,
    IReadOnlyList<ImportDiagnostic> Diagnostics,
    IReadOnlyList<string> PendingFields,
    IReadOnlyList<string> IgnoredFields,
    ImportCredentialPresence Credentials)
{
    public ImportFormat SourceFormat { get; init; } = ImportFormat.Auto;

    internal OneRemoteCredentialSource? CredentialSource { get; init; }

    public ImportSourceKey? StableSourceKey { get; init; }

    public bool CanSubmit =>
        State != ImportCandidateState.Blocked &&
        !PendingFields.Any(BlocksSubmission);

    private bool BlocksSubmission(string field)
    {
        return Host.CredentialStrategy != CredentialStrategy.AskEveryTime ||
               (!string.Equals(field, "credential", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(field, "gatewayCredential", StringComparison.OrdinalIgnoreCase));
    }
}

internal sealed record OneRemoteCredentialSource(string Path, string Digest, int Index, ImportCredentialPresence Fields);

public sealed record ImportResult(
    ImportFormat Format,
    IReadOnlyList<ImportCandidate> Candidates,
    IReadOnlyList<ImportDiagnostic> Diagnostics,
    bool IsComplete);

public sealed record ImportLimits(
    int MaxFileBytes = 2 * 1024 * 1024,
    int MaxTotalBytes = 16 * 1024 * 1024,
    int MaxFiles = 4096,
    int MaxDepth = 8,
    int MaxEntries = 5000)
{
    public static ImportLimits Default { get; } = new();
}

public sealed record ImportRequest(
    IReadOnlyList<string> Paths,
    ImportFormat Format = ImportFormat.Auto,
    ImportLimits? Limits = null)
{
    public ImportLimits EffectiveLimits => Limits ?? ImportLimits.Default;
}

public sealed class ImportFormatException : Exception
{
    public ImportFormatException(string code, string message, ImportSourceLocation? location = null)
        : base(message)
    {
        Code = code;
        Location = location;
    }

    public string Code { get; }

    public ImportSourceLocation? Location { get; }
}
