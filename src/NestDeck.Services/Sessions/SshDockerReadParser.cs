using System.Text.Json;
using NestDeck.Ssh;

namespace NestDeck.Services.Sessions;

internal static class SshDockerReadParser
{
    private static readonly HashSet<string> DetailFields = new(StringComparer.Ordinal)
    {
        "Id",
        "User",
        "RestartCount",
        "WorkingDirectory",
        "Mounts",
    };

    private static readonly HashSet<string> MountFields = new(StringComparer.Ordinal)
    {
        "Name",
        "Destination",
    };

    internal static SshDockerReadStatus ParseDetails(
        SshCommandResult result,
        string expectedContainerId,
        out SshDockerContainerDetails? details)
    {
        details = null;
        if (result.Truncated)
        {
            return SshDockerReadStatus.MalformedOutput;
        }

        var failure = SshDockerErrorClassifier.Classify(result);
        if (failure != SshDockerFailureKind.None)
        {
            return ToReadStatus(failure);
        }

        try
        {
            using var document = JsonDocument.Parse(result.StandardOutput);
            var root = document.RootElement;
            if (!TryReadFields(root, DetailFields, out var fields) ||
                !TryReadString(fields, "Id", out var id) ||
                !string.Equals(
                    id,
                    expectedContainerId,
                    StringComparison.Ordinal) ||
                !TryReadOptionalString(fields, "User", out var user) ||
                !TryReadRestartCount(fields, out var restartCount) ||
                !TryReadOptionalString(
                    fields,
                    "WorkingDirectory",
                    out var workingDirectory) ||
                !TryReadMounts(fields, out var mounts))
            {
                return SshDockerReadStatus.MalformedOutput;
            }

            details = new SshDockerContainerDetails(
                user,
                restartCount,
                workingDirectory,
                mounts);
            return SshDockerReadStatus.Available;
        }
        catch (JsonException)
        {
            return SshDockerReadStatus.MalformedOutput;
        }
    }

    internal static SshDockerReadStatus ParseLogs(
        SshCommandResult result,
        out string content,
        out bool truncated)
    {
        content = string.Empty;
        truncated = false;
        var failure = SshDockerErrorClassifier.Classify(result);
        if (failure != SshDockerFailureKind.None)
        {
            return ToReadStatus(failure);
        }

        content = SshDockerLogSanitizer.Sanitize(
            result.StandardOutput,
            result.StandardError,
            out var truncatedByLimit);
        truncated = result.Truncated || truncatedByLimit;
        return SshDockerReadStatus.Available;
    }

    private static SshDockerReadStatus ToReadStatus(
        SshDockerFailureKind failure) =>
        failure switch
        {
            SshDockerFailureKind.PermissionDenied =>
                SshDockerReadStatus.PermissionDenied,
            SshDockerFailureKind.DockerUnavailable =>
                SshDockerReadStatus.DockerUnavailable,
            SshDockerFailureKind.ContainerMissing =>
                SshDockerReadStatus.ContainerMissing,
            _ => SshDockerReadStatus.Failed,
        };

    private static bool TryReadFields(
        JsonElement element,
        HashSet<string> expected,
        out Dictionary<string, JsonElement> fields)
    {
        fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (element.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        foreach (var property in element.EnumerateObject())
        {
            if (!expected.Contains(property.Name) ||
                !fields.TryAdd(property.Name, property.Value))
            {
                return false;
            }
        }

        return fields.Count == expected.Count;
    }

    private static bool TryReadString(
        IReadOnlyDictionary<string, JsonElement> fields,
        string propertyName,
        out string value)
    {
        value = string.Empty;
        if (!fields.TryGetValue(propertyName, out var element) ||
            element.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        try
        {
            value = element.GetString() ?? string.Empty;
            return true;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private static bool TryReadDisplayString(
        IReadOnlyDictionary<string, JsonElement> fields,
        string propertyName,
        out string value) =>
        TryReadString(fields, propertyName, out value) &&
        IsValidText(value, allowEmpty: false);

    private static bool TryReadOptionalString(
        IReadOnlyDictionary<string, JsonElement> fields,
        string propertyName,
        out string value) =>
        TryReadString(fields, propertyName, out value) &&
        IsValidText(value, allowEmpty: true);

    private static bool TryReadRestartCount(
        IReadOnlyDictionary<string, JsonElement> fields,
        out int restartCount)
    {
        restartCount = 0;
        return fields.TryGetValue("RestartCount", out var element) &&
            element.ValueKind == JsonValueKind.Number &&
            element.TryGetInt32(out restartCount) &&
            restartCount >= 0;
    }

    private static bool TryReadMounts(
        IReadOnlyDictionary<string, JsonElement> fields,
        out IReadOnlyList<string> mounts)
    {
        mounts = Array.Empty<string>();
        if (!fields.TryGetValue("Mounts", out var element) ||
            element.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        var parsed = new List<string>();
        foreach (var mount in element.EnumerateArray())
        {
            if (!TryReadFields(mount, MountFields, out var mountFields) ||
                !TryReadOptionalString(mountFields, "Name", out var name) ||
                !TryReadDisplayString(
                    mountFields,
                    "Destination",
                    out var destination))
            {
                return false;
            }

            parsed.Add(name.Length > 0
                ? $"{name} → {destination}"
                : destination);
        }

        mounts = parsed.ToArray();
        return true;
    }

    private static bool IsValidText(string text, bool allowEmpty)
    {
        if (text.Length == 0)
        {
            return allowEmpty;
        }

        return !string.IsNullOrWhiteSpace(text) &&
            !text.Any(char.IsControl);
    }
}
