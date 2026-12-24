namespace NestDeck.Services.Sessions;

/// <summary>
/// Identifies one Docker container lifecycle action.
/// </summary>
public enum SshDockerContainerAction
{
    /// <summary>Starts a stopped container.</summary>
    Start,

    /// <summary>Stops a running container.</summary>
    Stop,

    /// <summary>Restarts a container.</summary>
    Restart,

    /// <summary>Deletes a stopped container.</summary>
    Delete,
}

/// <summary>
/// Describes the terminal outcome of one Docker container lifecycle command.
/// </summary>
public enum SshDockerActionStatus
{
    /// <summary>The fixed command exited successfully. The final state requires a new list query.</summary>
    Succeeded,

    /// <summary>The session is not connected, has closed, or the requested generation is stale.</summary>
    SessionUnavailable,

    /// <summary>The active connection has no Docker fixed-command capability.</summary>
    Unsupported,

    /// <summary>The Docker CLI or Docker daemon is unavailable to the SSH account.</summary>
    DockerUnavailable,

    /// <summary>The SSH account cannot access Docker.</summary>
    PermissionDenied,

    /// <summary>The container no longer exists.</summary>
    ContainerMissing,

    /// <summary>The container is running and a non-forced delete was rejected.</summary>
    ContainerRunning,

    /// <summary>The fixed command exceeded its time limit.</summary>
    TimedOut,

    /// <summary>The command failed for another reason.</summary>
    Failed,
}

/// <summary>
/// One Docker lifecycle result bound to an SSH runtime session and generation.
/// </summary>
/// <param name="SessionId">The runtime session that handled the request.</param>
/// <param name="Generation">The generation supplied by the caller.</param>
/// <param name="ContainerId">The validated full container identifier.</param>
/// <param name="Action">The requested lifecycle action.</param>
/// <param name="Status">The terminal command outcome.</param>
public sealed record SshDockerActionResult(
    Guid SessionId,
    long Generation,
    string ContainerId,
    SshDockerContainerAction Action,
    SshDockerActionStatus Status);
