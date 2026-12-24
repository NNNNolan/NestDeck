namespace NestDeck.Ssh;

/// <summary>
/// Owns the container ID format accepted by fixed Docker and Podman commands.
/// </summary>
public static class SshDockerContainerId
{
    public static bool IsFullContainerId(string? containerId) =>
        containerId is { Length: 64 } &&
        containerId.All(static character =>
            character is >= '0' and <= '9' or >= 'a' and <= 'f');

    public static void Validate(string? containerId)
    {
        if (!IsFullContainerId(containerId))
        {
            throw new ArgumentException(
                "A full lowercase 64-character container ID is required.",
                nameof(containerId));
        }
    }
}
