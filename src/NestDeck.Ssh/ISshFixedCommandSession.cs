using NestDeck.Core.Connections;

namespace NestDeck.Ssh;

/// <summary>
/// Optional SSH connection capability for fixed, read-only exec commands.
/// </summary>
public interface ISshFixedCommandSession : ISshSessionConnection
{
    /// <summary>
    /// Gets whether this connection can execute the fixed command map.
    /// </summary>
    bool CanRunFixedCommands { get; }

    bool CanReadProcSnapshot => false;

    /// <summary>
    /// Executes one command from the fixed action map without opening a terminal.
    /// </summary>
    /// <param name="action">The fixed action to execute.</param>
    /// <param name="cancellationToken">Cancels the command and its output reads.</param>
    /// <returns>The bounded command result.</returns>
    ValueTask<SshCommandResult> RunFixedAsync(
        SshFixedAction action,
        CancellationToken cancellationToken);
}
