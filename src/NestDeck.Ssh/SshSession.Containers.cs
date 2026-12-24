using System.Runtime.ExceptionServices;
using NestDeck.Core.Connections;

namespace NestDeck.Ssh;

public sealed partial class SshSession
{
    private readonly SemaphoreSlim _containerProbe = new(1, 1);
    private SshCommandResult? _detectedEngine;

    private async ValueTask<SshCommandResult> DetectContainerEngineAsync(CancellationToken cancellationToken)
    {
        await _containerProbe.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureConnected();
            // Pin the engine for this connection so an action always targets the engine that listed the ID.
            if (_detectedEngine is not null)
            {
                return _detectedEngine;
            }

            SshCommandResult? docker = null;
            HostConnectionException? dockerTimeout = null;
            try
            {
                docker = await ProbeContainerEngineAsync(SshContainerEngine.Docker, cancellationToken).ConfigureAwait(false);
                if (docker.ContainerEngine is not null)
                {
                    return _detectedEngine = docker;
                }
            }
            catch (HostConnectionException exception) when (exception.Error == HostConnectionError.Timeout)
            {
                dockerTimeout = exception;
            }

            var podman = await ProbeContainerEngineAsync(SshContainerEngine.Podman, cancellationToken).ConfigureAwait(false);
            if (podman.ContainerEngine is not null)
            {
                return _detectedEngine = podman;
            }

            if (podman.ExitStatus == 127 && dockerTimeout is not null)
            {
                ExceptionDispatchInfo.Throw(dockerTimeout);
            }

            return podman.ExitStatus == 127 && docker is not null ? docker : podman;
        }
        finally
        {
            _containerProbe.Release();
        }
    }

    private async ValueTask<SshCommandResult> ProbeContainerEngineAsync(
        SshContainerEngine engine,
        CancellationToken cancellationToken)
    {
        var result = await RunCommandAsync(
            SshFixedCommands.GetText(SshFixedAction.DetectContainerEngine, engine),
            TimeSpan.FromSeconds(3),
            cancellationToken).ConfigureAwait(false);
        if (result.ExitStatus != 0 || result.ExitSignal is not null)
        {
            return result;
        }

        if (result.Truncated)
        {
            throw new HostConnectionException(HostConnectionError.Protocol, "Container engine detection output was truncated.");
        }

        // The podman-docker package also installs a CLI named docker. Skip any login banner.
        var version = result.StandardOutput.AsSpan().TrimEnd();
        if (version[(version.LastIndexOf('\n') + 1)..].StartsWith("podman ", StringComparison.OrdinalIgnoreCase))
        {
            engine = SshContainerEngine.Podman;
        }

        return result with { ContainerEngine = engine, StandardOutput = string.Empty, StandardError = string.Empty };
    }

    private async ValueTask<SshCommandResult> RunContainerCommandAsync(
        Func<SshContainerEngine, string> command,
        CancellationToken cancellationToken)
    {
        var probe = await DetectContainerEngineAsync(cancellationToken).ConfigureAwait(false);
        if (probe.ContainerEngine is not { } engine)
        {
            return probe;
        }

        var result = await RunCommandAsync(command(engine), TimeSpan.FromSeconds(30), cancellationToken)
            .ConfigureAwait(false);
        return result with { ContainerEngine = engine };
    }

    ValueTask<SshCommandResult> ISshDockerCommandSession.RunDockerAsync(
        SshDockerCommand command,
        string containerId,
        CancellationToken cancellationToken)
    {
        SshDockerContainerId.Validate(containerId);
        return RunContainerCommandAsync(
            engine => SshFixedCommands.GetDockerText(command, containerId, engine), cancellationToken);
    }

    async ValueTask<ISshTerminalChannel> ISshDockerTerminalSession.OpenDockerTerminalAsync(
        string containerId,
        PtySize size,
        CancellationToken cancellationToken)
    {
        SshDockerContainerId.Validate(containerId);
        var probe = await DetectContainerEngineAsync(cancellationToken).ConfigureAwait(false);
        if (probe.ContainerEngine is not { } engine)
        {
            throw new InvalidOperationException("No container engine is available on the SSH connection.");
        }

        return await OpenTerminalAsync(size, SshFixedCommands.GetContainerShell(containerId, engine), cancellationToken)
            .ConfigureAwait(false);
    }
}
