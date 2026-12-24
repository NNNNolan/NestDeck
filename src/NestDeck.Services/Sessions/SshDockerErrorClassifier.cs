using NestDeck.Ssh;

namespace NestDeck.Services.Sessions;

internal enum SshDockerFailureKind
{
    None,
    PermissionDenied,
    DockerUnavailable,
    ContainerMissing,
    Failed,
}

internal static class SshDockerErrorClassifier
{
    internal static SshDockerFailureKind Classify(SshCommandResult result)
    {
        if (result.ExitStatus == 0 && result.ExitSignal is null)
        {
            return SshDockerFailureKind.None;
        }

        var error = result.StandardError + "\n" + result.StandardOutput;
        if (ContainsAny(
                error,
                "no such object",
                "no such container",
                "container not found"))
        {
            return SshDockerFailureKind.ContainerMissing;
        }

        if (ContainsAny(
                error,
                "permission denied",
                "operation not permitted",
                "access denied"))
        {
            return SshDockerFailureKind.PermissionDenied;
        }

        if (result.ExitStatus == 127 ||
            ContainsAny(
                error,
                "docker: command not found",
                "docker: not found",
                "cannot connect to the docker daemon",
                "is the docker daemon running",
                "error during connect"))
        {
            return SshDockerFailureKind.DockerUnavailable;
        }

        return SshDockerFailureKind.Failed;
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
