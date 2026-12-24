namespace NestDeck.Services.Sessions;

/// <summary>
/// Describes the terminal outcome of a Docker detail or log request.
/// </summary>
public enum SshDockerReadStatus
{
    /// <summary>The command completed and returned usable data.</summary>
    Available,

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

    /// <summary>The fixed command exceeded its time limit.</summary>
    TimedOut,

    /// <summary>The command output was truncated or did not satisfy the projected format.</summary>
    MalformedOutput,

    /// <summary>The command failed for another reason.</summary>
    Failed,
}

/// <summary>
/// Projects the container fields displayed by the Docker detail window.
/// </summary>
public sealed record SshDockerContainerDetails(
    string User,
    int RestartCount,
    string WorkingDirectory,
    IReadOnlyList<string> Mounts);

/// <summary>
/// One Docker container-detail result bound to an SSH runtime session and generation.
/// </summary>
public sealed record SshDockerDetailsResult(
    Guid SessionId,
    long Generation,
    string ContainerId,
    SshDockerReadStatus Status,
    SshDockerContainerDetails? Details);

/// <summary>
/// One bounded Docker container-log result bound to an SSH runtime session and generation.
/// </summary>
public sealed record SshDockerLogsResult(
    Guid SessionId,
    long Generation,
    string ContainerId,
    SshDockerReadStatus Status,
    string Content,
    bool Truncated);
