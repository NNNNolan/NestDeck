using NestDeck.Ssh;

namespace NestDeck.Services.Sessions;

internal static class SshDockerActionParser
{
    internal static SshDockerActionStatus Parse(
        SshCommandResult result,
        SshDockerContainerAction action)
    {
        var failure = SshDockerErrorClassifier.Classify(result);
        if (failure == SshDockerFailureKind.None)
        {
            return SshDockerActionStatus.Succeeded;
        }

        if (failure == SshDockerFailureKind.Failed &&
            action == SshDockerContainerAction.Delete &&
            IsRunningDeleteRejection(result))
        {
            return SshDockerActionStatus.ContainerRunning;
        }

        return failure switch
        {
            SshDockerFailureKind.PermissionDenied =>
                SshDockerActionStatus.PermissionDenied,
            SshDockerFailureKind.DockerUnavailable =>
                SshDockerActionStatus.DockerUnavailable,
            SshDockerFailureKind.ContainerMissing =>
                SshDockerActionStatus.ContainerMissing,
            _ => SshDockerActionStatus.Failed,
        };
    }

    private static bool IsRunningDeleteRejection(SshCommandResult result)
    {
        var error = result.StandardError + "\n" + result.StandardOutput;
        return ContainsAny(
            error,
            "cannot remove a running container",
            "running or paused containers cannot be removed without force",
            "container is running",
            "stop the container before attempting removal");
    }

    private static bool ContainsAny(string text, params string[] values)
    {
        foreach (var value in values)
        {
            if (text.Contains(value, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
