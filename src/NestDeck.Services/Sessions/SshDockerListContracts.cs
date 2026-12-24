using NestDeck.Ssh;

namespace NestDeck.Services.Sessions;

public sealed class SshDockerContainerNotRunningException()
    : InvalidOperationException("The Docker container is no longer running.")
{
}

/// <summary>
/// Describes the terminal outcome of one read-only Docker container-list request.
/// </summary>
public enum SshDockerListStatus
{
    /// <summary>The command completed and returned a complete container list.</summary>
    Available,

    /// <summary>The session is not connected, has closed, or the requested generation is stale.</summary>
    SessionUnavailable,

    /// <summary>The active connection has no fixed-command capability.</summary>
    Unsupported,

    /// <summary>The Docker CLI or Docker daemon is unavailable to the SSH account.</summary>
    DockerUnavailable,

    /// <summary>The SSH account cannot access Docker.</summary>
    PermissionDenied,

    /// <summary>The fixed command exceeded its time limit.</summary>
    TimedOut,

    /// <summary>The command output was truncated or did not satisfy the projected format.</summary>
    MalformedOutput,

    /// <summary>The command failed for another reason.</summary>
    Failed,
}

/// <summary>
/// Projects only the Docker container fields displayed by the container list.
/// </summary>
/// <param name="Id">The full container identifier.</param>
/// <param name="Name">The container name reported by Docker.</param>
/// <param name="State">Docker machine state, such as <c>running</c> or <c>exited</c>.</param>
/// <param name="Image">The container image reference.</param>
/// <param name="Ports">Docker's exposed-port projection, or an empty string when none are published.</param>
/// <param name="IsRunning">Whether <paramref name="State"/> is <c>running</c>.</param>
public sealed record SshDockerContainer(
    string Id,
    string Name,
    string State,
    string Image,
    string Ports,
    bool IsRunning);

/// <summary>
/// One Docker container-list result bound to an SSH runtime session and generation.
/// </summary>
/// <param name="SessionId">The runtime session that handled the request.</param>
/// <param name="Generation">The generation supplied by the caller.</param>
/// <param name="Status">The terminal availability or failure category.</param>
/// <param name="Containers">
/// Parsed containers for <see cref="SshDockerListStatus.Available"/>, otherwise an empty list.
/// This property is never <see langword="null"/>.
/// </param>
public sealed record SshDockerListResult(
    Guid SessionId,
    long Generation,
    SshDockerListStatus Status,
    IReadOnlyList<SshDockerContainer> Containers)
{
    public SshContainerEngine? ContainerEngine { get; init; }
}
