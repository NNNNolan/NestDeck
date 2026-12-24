using System.Text.Json;
using NestDeck.Ssh;

namespace NestDeck.Services.Sessions;

internal static class SshDockerListParser
{
    private static readonly HashSet<string> ContainerFields = new(StringComparer.Ordinal)
    {
        "Id",
        "Name",
        "State",
        "Image",
        "Ports",
    };

    internal static SshDockerListStatus Parse(
        SshCommandResult result,
        out IReadOnlyList<SshDockerContainer> containers)
    {
        containers = Array.Empty<SshDockerContainer>();
        if (result.Truncated)
        {
            return SshDockerListStatus.MalformedOutput;
        }

        if (result.ExitStatus is not 0 || result.ExitSignal is not null)
        {
            return ClassifyFailure(result);
        }

        if (result.StandardOutput.Length == 0)
        {
            return SshDockerListStatus.Available;
        }

        var parsed = new List<SshDockerContainer>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        using var reader = new StringReader(result.StandardOutput);
        while (reader.ReadLine() is { } line)
        {
            if (line.Length == 0)
            {
                return SshDockerListStatus.MalformedOutput;
            }

            try
            {
                using var document = JsonDocument.Parse(line);
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    return SshDockerListStatus.MalformedOutput;
                }

                var fields = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var property in root.EnumerateObject())
                {
                    if (!ContainerFields.Contains(property.Name) ||
                        property.Value.ValueKind != JsonValueKind.String ||
                        property.Value.GetString() is not { } value ||
                        !fields.TryAdd(property.Name, value))
                    {
                        return SshDockerListStatus.MalformedOutput;
                    }
                }

                if (fields.Count != ContainerFields.Count ||
                    !fields.TryGetValue("Id", out var id) ||
                    !fields.TryGetValue("Name", out var name) ||
                    !fields.TryGetValue("State", out var state) ||
                    !fields.TryGetValue("Image", out var image) ||
                    !fields.TryGetValue("Ports", out var ports) ||
                    !IsValidValue(id, allowEmpty: false) ||
                    !IsFullContainerId(id) ||
                    !IsValidValue(name, allowEmpty: false) ||
                    !IsValidValue(state, allowEmpty: false) ||
                    !IsValidValue(image, allowEmpty: false) ||
                    !IsValidValue(ports, allowEmpty: true) ||
                    !ids.Add(id))
                {
                    return SshDockerListStatus.MalformedOutput;
                }

                parsed.Add(new SshDockerContainer(
                    id,
                    name,
                    state,
                    image,
                    ports,
                    state.Equals("running", StringComparison.OrdinalIgnoreCase)));
            }
            catch (JsonException)
            {
                return SshDockerListStatus.MalformedOutput;
            }
        }

        if (parsed.Count == 0)
        {
            return SshDockerListStatus.MalformedOutput;
        }

        containers = parsed.ToArray();
        return SshDockerListStatus.Available;
    }

    private static SshDockerListStatus ClassifyFailure(SshCommandResult result)
    {
        return SshDockerErrorClassifier.Classify(result) switch
        {
            SshDockerFailureKind.PermissionDenied =>
                SshDockerListStatus.PermissionDenied,
            SshDockerFailureKind.DockerUnavailable =>
                SshDockerListStatus.DockerUnavailable,
            _ => SshDockerListStatus.Failed,
        };
    }

    private static bool IsValidValue(
        string text,
        bool allowEmpty)
    {
        if (text.Length == 0)
        {
            return allowEmpty;
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        return !text.Any(char.IsControl);
    }

    private static bool IsFullContainerId(string id) =>
        id.Length == 64 &&
        id.All(static character =>
            char.IsAsciiDigit(character) ||
            character is >= 'a' and <= 'f');

}
