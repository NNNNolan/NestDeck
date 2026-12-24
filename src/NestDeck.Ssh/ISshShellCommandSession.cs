using NestDeck.Core.Connections;

namespace NestDeck.Ssh;

/// <summary>
/// Optional SSH capability for one approved, non-interactive Shell command.
/// </summary>
public interface ISshShellCommandSession : ISshSessionConnection
{
    bool CanRunShellCommands { get; }

    ValueTask<SshCommandResult> RunShellCommandAsync(
        string command,
        string workingDirectory,
        TimeSpan timeout,
        CancellationToken cancellationToken);
}
