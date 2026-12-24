using NestDeck.Core.Hosts;
using NestDeck.Core.Importing;

namespace NestDeck.Importers;

internal static class ImportCandidateFactory
{
    public static ImportCandidate Create(
        ImportSourceLocation location,
        HostProfile host,
        IEnumerable<ImportDiagnostic> diagnostics,
        IEnumerable<string> pendingFields,
        IEnumerable<string> ignoredFields,
        ImportCredentialPresence credentials,
        bool blocked = false)
    {
        ArgumentNullException.ThrowIfNull(host);

        var allDiagnostics = diagnostics.ToList();
        var pending = new List<string>(Distinct(pendingFields));
        var ignored = Distinct(ignoredFields);
        var normalizedHost = host with
        {
            Name = string.IsNullOrWhiteSpace(host.Name) ? host.Address.Trim() : host.Name,
            Id = Guid.NewGuid()
        };

        try
        {
            normalizedHost = HostProfileRules.NormalizeOrThrow(normalizedHost);
        }
        catch (HostValidationException exception)
        {
            foreach (var error in exception.Errors)
            {
                switch (error.Field)
                {
                    case "id":
                        break;
                    case "username" when error.Code == "required":
                        AddPending(pending, "username");
                        allDiagnostics.Add(new ImportDiagnostic(
                            ImportDiagnosticSeverity.Warning,
                            "username-required",
                            "登录名需要补充",
                            location));
                        break;
                    case "address":
                        blocked = true;
                        allDiagnostics.Add(new ImportDiagnostic(
                            ImportDiagnosticSeverity.Error,
                            "address-invalid",
                            "地址缺失或格式无效",
                            location));
                        break;
                    case "port":
                        blocked = true;
                        allDiagnostics.Add(new ImportDiagnostic(
                            ImportDiagnosticSeverity.Error,
                            "port-invalid",
                            "端口必须在 1 到 65535 之间",
                            location));
                        break;
                    default:
                        blocked = true;
                        allDiagnostics.Add(new ImportDiagnostic(
                            ImportDiagnosticSeverity.Error,
                            $"{error.Field}-{error.Code}",
                            $"字段 {error.Field} 无效",
                            location));
                        break;
                }
            }
        }

        normalizedHost = normalizedHost with { Id = Guid.Empty };
        var state = blocked
            ? ImportCandidateState.Blocked
            : pending.Count > 0
                ? ImportCandidateState.NeedsConfiguration
                : ImportCandidateState.Ready;

        return new ImportCandidate(
            normalizedHost,
            location,
            state,
            allDiagnostics,
            pending,
            ignored,
            credentials);
    }

    public static ImportDiagnostic Warning(string code, string message, ImportSourceLocation location)
    {
        return new ImportDiagnostic(ImportDiagnosticSeverity.Warning, code, message, location);
    }

    public static ImportDiagnostic Error(string code, string message, ImportSourceLocation location)
    {
        return new ImportDiagnostic(ImportDiagnosticSeverity.Error, code, message, location);
    }

    public static IReadOnlyList<string> Distinct(IEnumerable<string> values)
    {
        return values
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static void AddPending(List<string> values, string value)
    {
        if (!values.Contains(value, StringComparer.OrdinalIgnoreCase))
        {
            values.Add(value);
        }
    }

}
