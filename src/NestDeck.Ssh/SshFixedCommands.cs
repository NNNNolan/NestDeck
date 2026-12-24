namespace NestDeck.Ssh;

internal static class SshFixedCommands
{
    internal static readonly string InspectFormat =
        "{\"Id\":{{json .Id}},\"User\":{{json .Config.User}}," +
        "\"RestartCount\":{{json .RestartCount}}," +
        "\"WorkingDirectory\":{{json .Config.WorkingDir}}," +
        "\"Mounts\":[{{range $index, $mount := .Mounts}}{{if $index}},{{end}}" +
        "{\"Name\":{{with index $mount \"Name\"}}{{json .}}" +
        "{{else}}{{json \"\"}}{{end}}," +
        "\"Destination\":{{json $mount.Destination}}}{{end}}]}";

    public static string GetText(SshFixedAction action) => action switch
    {
        SshFixedAction.SystemIdentity => "uname -srm",
        SshFixedAction.Uptime => "cat /proc/uptime",
        SshFixedAction.LoadAverage => "cat /proc/loadavg",
        SshFixedAction.CpuStatistics => "cat /proc/stat",
        SshFixedAction.MemoryInfo => "cat /proc/meminfo",
        SshFixedAction.ProcessList => "LC_ALL=C ps -eo pid=,comm=,%cpu=,rss=",
        SshFixedAction.NetworkCounters => "cat /proc/net/dev",
        SshFixedAction.DiskUsage => "LC_ALL=C df -Pk",
        SshFixedAction.ListContainers =>
            "LC_ALL=C docker ps --all --no-trunc --format " +
            "'{\"Id\":{{json .ID}},\"Name\":{{json .Names}},\"State\":{{json .State}}," +
            "\"Image\":{{json .Image}},\"Ports\":{{json .Ports}}}'",
        SshFixedAction.ContainerUsage =>
            "LC_ALL=C docker stats --no-stream --no-trunc --format '{{.ID}}|{{.CPUPerc}}|{{.MemUsage}}'",
        SshFixedAction.ListDockerImages =>
            "LC_ALL=C docker image ls --format '{{.Repository}}:{{.Tag}}|{{.ID}}|{{.Size}}'",
        SshFixedAction.ListDockerVolumes =>
            "LC_ALL=C docker volume ls --format '{{.Name}}|{{.Driver}}|{{.Scope}}'",
        SshFixedAction.ListDockerNetworks =>
            "LC_ALL=C docker network ls --format '{{.Name}}|{{.Driver}}|{{.Scope}}'",
        _ => throw new ArgumentOutOfRangeException(nameof(action)),
    };

    public static string GetDockerText(
        SshDockerCommand command,
        string containerId)
    {
        SshDockerContainerId.Validate(containerId);
        return command switch
        {
            SshDockerCommand.Inspect =>
                $"LC_ALL=C docker inspect --type container --format '{InspectFormat}' {containerId}",
            SshDockerCommand.Logs =>
                $"LC_ALL=C docker logs --timestamps --tail 200 {containerId}",
            SshDockerCommand.Start =>
                $"LC_ALL=C docker start {containerId}",
            SshDockerCommand.Stop =>
                $"LC_ALL=C docker stop {containerId}",
            SshDockerCommand.Restart =>
                $"LC_ALL=C docker restart {containerId}",
            SshDockerCommand.Remove =>
                $"LC_ALL=C docker rm {containerId}",
            _ => throw new ArgumentOutOfRangeException(nameof(command)),
        };
    }
}
