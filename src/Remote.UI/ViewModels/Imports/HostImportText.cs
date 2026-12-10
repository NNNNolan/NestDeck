using Remote.Core.Hosts;
using Remote.Core.Importing;
using Remote.Services.Importing;
using Remote.UI.Resources;

namespace Remote.UI.ViewModels.Imports;

internal static class HostImportText
{
              internal const string MottyRouteUnverifiedCode = "motty-route-unverified";

    public static string Clean(string? value, int maxLength = 120)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var filtered = new string(value
            .Where(character => !char.IsControl(character))
            .Take(maxLength)
            .ToArray())
            .Trim();
        return value.Length > maxLength ? $"{filtered}..." : filtered;
    }

    public static string FileName(string? value)
    {
        var normalized = (value ?? string.Empty).Replace('\\', '/');
        var name = Path.GetFileName(normalized);
        return Clean(string.IsNullOrWhiteSpace(name) ? normalized : name, 80);
    }

    public static string Origin(ImportSourceLocation location)
    {
        var name = FileName(location.SourceName);
        if (name.Length == 0)
        {
            name = Strings.Get("ImportUnspecified");
        }

        var record = Clean(location.RecordId, 60);
        return (Record: record, location.Line) switch
        {
            (Record: { Length: > 0 }, int line) => Strings.Format(
                "ImportOriginRecordAndLine",
                name,
                record,
                line),
            (Record: { Length: > 0 }, null) => Strings.Format(
                "ImportOriginRecord",
                name,
                record),
            (_, int line) => Strings.Format("ImportOriginLine", name, line),
            _ => Strings.Format("ImportOriginFile", name)
        };
    }

    public static string OriginLabel(ImportSourceLocation location)
    {
        return Strings.Format("ImportOriginLabel", Origin(location));
    }

    public static string State(ImportPlanState state)
    {
        return Strings.Get(state switch
        {
            ImportPlanState.New => "ImportStateNew",
            ImportPlanState.Existing => "ImportStateExisting",
            ImportPlanState.Conflict => "ImportStateConflict",
            ImportPlanState.Blocked => "ImportStateBlocked",
            _ => "ImportReasonNeedsReview"
        });
    }

    public static string Reason(ImportPlanState state, string? reasonCode)
    {
        return Strings.Get(reasonCode switch
        {
            "new" => "ImportReasonNew",
            "existing" => "ImportReasonExistingUnchanged",
            "existing-diff" => "ImportReasonExistingDiff",
            "candidate-blocked" => "ImportReasonBlocked",
            "candidate-incomplete" => "ImportReasonIncomplete",
            "source-binding-endpoint-conflict" or
                "source-binding-target-missing" => "ImportReasonSourceBinding",
            "duplicate-source-record" => "ImportReasonDuplicateSource",
            "multiple-existing-matches" => "ImportReasonMultipleMatches",
            "batch-endpoint-conflict" => "ImportReasonBatchConflict",
            _ => state switch
            {
                ImportPlanState.New => "ImportReasonNew",
                ImportPlanState.Existing => "ImportReasonExistingUnchanged",
                ImportPlanState.Conflict => "ImportReasonConflict",
                ImportPlanState.Blocked => "ImportReasonBlocked",
                _ => "ImportReasonNeedsReview"
            }
        });
    }

    public static string Diagnostic(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return Strings.Get("ImportReasonNeedsReview");
        }

        if (code.Contains("column-ignored", StringComparison.OrdinalIgnoreCase))
        {
            return Strings.Get("ImportReasonSecretNotMigrated");
        }

        return Strings.Get(code switch
        {
            "port-invalid" or
                "motty-port-invalid" or
                "gateway-port-invalid" => "ImportReasonInvalidPort",
            "address-invalid" or
                "address-token-unsupported" or
                "tabby-host-invalid" => "ImportReasonInvalidAddress",
            "username-required" => "ImportReasonMissingUsername",
            "tabby-user-invalid" => "ImportReasonMissingUsername",
            "groupPath-too-long" or
                "groupPath-invalid-character" => "GroupPathInvalid",
            "session-group-invalid" or
                "session-group-unresolved" or
                "session-group-ambiguous" or
                "session-group-cycle" or
                "session-folder-invalid" or
                "tabby-group-unresolved" or
                "tabby-group-ambiguous" or
                "tabby-group-cycle" or
                "tabby-group-invalid" => "ImportReasonSourceGroup",
            "tabby-defaults-unsupported" => "ImportReasonInvalidDefaults",
            "unsupported-type" or
                "protocol-unsupported" or
                "motty-protocol-unsupported" or
                "putty-protocol-missing" or
                "putty-protocol-unsupported" => "ImportReasonUnsupportedProtocol",
            "proxy-blocked" or
                "proxy-jump-blocked" or
                "proxy-command-blocked" or
                "moba-route-unsupported" or
                "putty-proxy-unsupported" or
                "motty-route-unsupported" or
                "tabby-route-invalid" or
                "match-blocked" => "ImportReasonUnsupportedRoute",
            MottyRouteUnverifiedCode => "ImportReasonMottyRouteUnverified",
            "match-unsupported" or
                "gateway-auto-unsupported" or
                "gateway-mode-unsupported" or
                "gateway-smartcard-unsupported" or
                "gateway-logon-unsupported" => "ImportReasonGatewayUnsupported",
            "tabby-config-encrypted" => "ImportReasonNeedsReview",
            "include-incomplete" => "ImportReasonIncludeIncomplete",
            "private-key-required" or
                "private-key-reference-unsupported" or
                "ppk-needs-conversion" or
                "moba-key-path-unresolved" or
                "motty-key-identity-unresolved" or
                "tabby-key-invalid" or
                "tabby-key-multiple" or
                "tabby-key-unsupported" => "ImportReasonNeedsKey",
            "inherited-credential-unresolved" or
                "alternate-credentials-unresolved" or
                "credential-required" or
                "gateway-host-missing" or
                "gateway-user-missing" or
                "gateway-credential-needs-binding" or
                "motty-credential-needs-binding" or
                "tabby-authentication-invalid" or
                "tabby-authentication-conflict" => "ImportReasonNeedsCredential",
            "session-authentication-unsupported" or
                "tabby-authentication-auto-unsupported" or
                "tabby-authentication-unsupported" => "ImportReasonUnsupportedAuthentication",
            "command-not-executed" or
                "putty-command-ignored" => "ImportReasonCommandIgnored",
            "motty-secrets-ignored" or
                "credential-migration-disabled" => "ImportReasonSecretNotMigrated",
            "credential-source-changed" => "ImportReasonCredentialSourceChanged",
            "credential-source-present" => "ImportReasonCredentialSourcePresent",
            "gateway-credential-source-present" => "ImportReasonGatewayCredentialSourcePresent",
            "credential-migration-failed" => "ImportReasonCredentialMigrationFailed",
            "credential-migration-cleanup-pending" => "ImportReasonCredentialCleanupPending",
            "one-remote-database-locked" => "ImportReasonDatabaseLocked",
            "one-remote-database-sidecar" => "ImportReasonDatabaseSidecar",
            "one-remote-database-not-plain" or
                "one-remote-database-corrupt" or
                "one-remote-database-read-failed" => "ImportReasonDatabaseNotPlain",
            "one-remote-database-schema" or
                "one-remote-metadata-conflict" => "ImportReasonDatabaseSchema",
            "one-remote-database-legacy-schema" => "ImportReasonDatabaseLegacySchema",
            "one-remote-database-changed" => "ImportReasonDatabaseChanged",
            "one-remote-database-secret-encrypted" => "ImportReasonDatabaseSecret",
            "text-encoding-system" => "ImportReasonSystemEncoding",
            "text-encoding-unsupported" => "ImportReasonUnsupportedEncoding",
            "duplicate-source-record" => "ImportReasonDuplicateSource",
            "source-binding-endpoint-conflict" or
                "source-binding-target-missing" => "ImportReasonSourceBinding",
            "multiple-existing-matches" => "ImportReasonMultipleMatches",
            "batch-endpoint-conflict" => "ImportReasonBatchConflict",
            "format-unknown" or
                "tabby-config-empty" or
                "tabby-config-invalid" or
                "tabby-profiles-missing" or
                "mobaxterm-bookmarks-missing" or
                "no-importable-record" => "ImportReasonFormatUnknown",
            "mobaxterm-record-invalid" or
                "tabby-profile-id-invalid" or
                "session-record-invalid" => "ImportReasonInvalidRecord",
            "import-plan-stale" => "ImportPreviewExpired",
            _ when code.StartsWith("include-", StringComparison.OrdinalIgnoreCase) =>
                "ImportReasonIncludeIncomplete",
            _ when code.StartsWith("tabby-yaml-", StringComparison.OrdinalIgnoreCase) =>
                "ImportReasonFormatUnknown",
            _ => "ImportReasonNeedsReview"
        });
    }

    public static string Protocol(ConnectionProtocol protocol)
    {
        return protocol switch
        {
            ConnectionProtocol.Ssh => "SSH",
            ConnectionProtocol.Rdp => "RDP",
            _ => Strings.Get("ImportUnspecified")
        };
    }

    public static string Port(int port)
    {
        return port is >= 1 and <= 65535
            ? port.ToString(System.Globalization.CultureInfo.InvariantCulture)
            : Strings.Get("ImportInvalidPortValue");
    }

    public static string Username(string? username)
    {
        var value = Clean(username, 80);
        return value.Length == 0 ? Strings.Get("ImportUnspecified") : value;
    }

    public static string Group(string? groupPath)
    {
        var value = Clean(groupPath, 120);
        return value.Length == 0 ? Strings.Get("ImportUngrouped") : value;
    }

    public static string Tags(IReadOnlyList<string>? tags)
    {
        var values = (tags ?? Array.Empty<string>())
            .Select(tag => Clean(tag, 40))
            .Where(tag => tag.Length > 0)
            .ToArray();
        return values.Length == 0
            ? Strings.Get("ImportNoTags")
            : string.Join(", ", values);
    }
}
