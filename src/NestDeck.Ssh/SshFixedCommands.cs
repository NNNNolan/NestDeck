namespace NestDeck.Ssh;

internal static class SshFixedCommands
{
    internal static readonly string InspectFormat = BuildInspectFormat(".Id", "index $mount \"Name\"");
    // Podman uses a typed Go struct for mounts, while Docker exposes maps with optional keys.
    private static readonly string PodmanInspectFormat = BuildInspectFormat(".ID", "$mount.Name");

    private static string BuildInspectFormat(string id, string mountName) =>
        "{\"Id\":{{json " + id + "}},\"User\":{{json .Config.User}}," +
        "\"RestartCount\":{{json .RestartCount}}," +
        "\"WorkingDirectory\":{{json .Config.WorkingDir}}," +
        "\"Mounts\":[{{range $index, $mount := .Mounts}}{{if $index}},{{end}}" +
        "{\"Name\":{{with " + mountName + "}}{{json .}}" +
        "{{else}}{{json \"\"}}{{end}}," +
        "\"Destination\":{{json $mount.Destination}}}{{end}}]}";

    private static string Cli(SshContainerEngine engine) => engine switch
    {
        SshContainerEngine.Docker => "docker",
        SshContainerEngine.Podman => "podman",
        _ => throw new ArgumentOutOfRangeException(nameof(engine)),
    };

    public static string GetText(
        SshFixedAction action,
        SshContainerEngine engine = SshContainerEngine.Docker) => action switch
    {
        SshFixedAction.SystemIdentity => "uname -srm",
        SshFixedAction.ProcSnapshot =>
            "cat /proc/uptime && printf '\\036' && cat /proc/loadavg && printf '\\036' && " +
            "cat /proc/stat && printf '\\036' && cat /proc/meminfo && printf '\\036' && cat /proc/net/dev",
        SshFixedAction.Uptime => "cat /proc/uptime",
        SshFixedAction.LoadAverage => "cat /proc/loadavg",
        SshFixedAction.CpuStatistics => "cat /proc/stat",
        SshFixedAction.MemoryInfo => "cat /proc/meminfo",
        SshFixedAction.ProcessList => "LC_ALL=C ps -eo pid=,comm=,%cpu=,rss=",
        SshFixedAction.NetworkCounters => "cat /proc/net/dev",
        SshFixedAction.DiskUsage => "LC_ALL=C df -Pk",
        SshFixedAction.DetectContainerEngine =>
            $"LC_ALL=C {Cli(engine)} ps --quiet > /dev/null && LC_ALL=C {Cli(engine)} --version",
        SshFixedAction.ListContainers =>
            $"LC_ALL=C {Cli(engine)} ps --all --no-trunc --format " +
            "'{\"Id\":{{json .ID}},\"Name\":{{json .Names}},\"State\":{{json .State}}," +
            "\"Image\":{{json .Image}},\"Ports\":{{json .Ports}}}'",
        SshFixedAction.ContainerUsage =>
            $"LC_ALL=C {Cli(engine)} stats --no-stream --no-trunc --format " +
            (engine == SshContainerEngine.Podman
                ? "'{{.ID}}|{{.CPUPerc}}|{{.MemUsageBytes}}'"
                : "'{{.ID}}|{{.CPUPerc}}|{{.MemUsage}}'"),
        SshFixedAction.ListDockerImages =>
            $"LC_ALL=C {Cli(engine)} image ls --format " + "'{{.Repository}}:{{.Tag}}|{{.ID}}|{{.Size}}'",
        SshFixedAction.ListDockerVolumes =>
            $"LC_ALL=C {Cli(engine)} volume ls --format " + "'{{.Name}}|{{.Driver}}|{{.Scope}}'",
        SshFixedAction.ListDockerNetworks =>
            $"LC_ALL=C {Cli(engine)} network ls --format " +
            (engine == SshContainerEngine.Podman
                ? "'{{.Name}}|{{.Driver}}|{{.ID}}'"
                : "'{{.Name}}|{{.Driver}}|{{.Scope}}'"),
        _ => throw new ArgumentOutOfRangeException(nameof(action)),
    };

    public static string GetDockerText(
        SshDockerCommand command,
        string containerId,
        SshContainerEngine engine = SshContainerEngine.Docker)
    {
        SshDockerContainerId.Validate(containerId);
        var cli = Cli(engine);
        var format = engine == SshContainerEngine.Podman ? PodmanInspectFormat : InspectFormat;
        return command switch
        {
            SshDockerCommand.Inspect =>
                $"LC_ALL=C {cli} inspect --type container --format '{format}' {containerId}",
            SshDockerCommand.Logs =>
                $"LC_ALL=C {cli} logs --timestamps --tail 200 {containerId}",
            SshDockerCommand.Start =>
                $"LC_ALL=C {cli} start {containerId}",
            SshDockerCommand.Stop =>
                $"LC_ALL=C {cli} stop {containerId}",
            SshDockerCommand.Restart =>
                $"LC_ALL=C {cli} restart {containerId}",
            SshDockerCommand.Remove =>
                $"LC_ALL=C {cli} rm {containerId}",
            _ => throw new ArgumentOutOfRangeException(nameof(command)),
        };
    }

    internal static string GetContainerShell(string containerId, SshContainerEngine engine)
    {
        SshDockerContainerId.Validate(containerId);
        var script =
            "if [ -d /dev/fd ] && [ -x /bin/bash ] && " +
            "/bin/bash -c '(( BASH_VERSINFO[0] > 4 || (BASH_VERSINFO[0] == 4 && BASH_VERSINFO[1] >= 4) ))' " +
            ">/dev/null 2>&1; then\n" +
            "exec /bin/bash --noprofile --rcfile /dev/fd/3 -i " +
            "3<<'__NESTDECK_COMPLETION_RC__'\n" +
            SshSession.CompletionStartup.ReplaceLineEndings("\n") + "\n" +
            "__NESTDECK_COMPLETION_RC__\n" +
            "else\n" +
            "exec /bin/sh\n" +
            "fi";
        return $"LC_ALL=C {Cli(engine)} exec -i -t {containerId} /bin/sh -c " +
            $"'{script.Replace("'", "'\\''", StringComparison.Ordinal)}'";
    }
}
