using NestDeck.Core.Connections;

namespace NestDeck.Ssh;

/// <summary>
/// Optional SSH connection capability for fixed Docker commands that accept a validated container ID.
/// </summary>
public interface ISshDockerCommandSession : ISshFixedCommandSession
{
    ValueTask<SshCommandResult> RunDockerAsync(
        SshDockerCommand command,
        string containerId,
        CancellationToken cancellationToken);
}

public interface ISshDockerTerminalSession
{
    bool CanOpenDockerTerminal { get; }

    ValueTask<ISshTerminalChannel> OpenDockerTerminalAsync(
        string containerId,
        PtySize size,
        CancellationToken cancellationToken);
}

/// <summary>
/// Fixed Docker command variants. Container IDs are validated before they are appended.
/// </summary>
public enum SshDockerCommand
{
    Inspect,
    Logs,
    Start,
    Stop,
    Restart,
    Remove,
}
