using System.Globalization;
using NestDeck.Core.AI;
using NestDeck.Core.Events;
using NestDeck.Core.Files;
using NestDeck.Services.Sessions;
using NestDeck.Models.Sftp;
using NestDeck.Resources;

namespace NestDeck.ViewModels.Sessions;

public sealed partial class SshSessionTabViewModel
{
    internal IReadOnlyList<SshAiActionTarget> CaptureAiActionTargets(
        bool requireSelected = true)
    {
        if (requireSelected && !IsSelected || !IsConnected ||
            ActivePane is not { IsConnected: true, RuntimePaneId: { } paneId } pane)
        {
            return [];
        }

        var generation = Generation;
        bool SessionCurrent() =>
            IsConnected &&
            Generation == generation &&
            ReferenceEquals(ActivePane, pane) &&
            Panes.Contains(pane) &&
            pane.IsConnected &&
            pane.RuntimePaneId == paneId;

        var targets = new List<SshAiActionTarget>();
        if (_runtime.CanSampleMonitor)
        {
            targets.Add(Target(
                AiSshActionKind.ServerStatus,
                $"host:{Host.Id:N}",
                Host.Name,
                generation,
                paneId,
                SessionCurrent,
                (_, _, token) => ReadAiServerStatusAsync(generation, token)));
        }

        if (IsFileDockVisible && Files is { } dock)
        {
            var context = dock.CaptureFileOperationContext();
            if (context.Items is [{ Kind: FileEntryKind.Directory } directory] &&
                dock.IsFileOperationContextCurrent(context))
            {
                bool DirectoryCurrent() =>
                    SessionCurrent() &&
                    IsFileDockVisible &&
                    dock.IsFileOperationContextCurrent(context) &&
                    dock.CaptureFileOperationContext().Items is [var current] &&
                    current == directory;
                targets.Add(Target(
                    AiSshActionKind.ListDirectory,
                    $"directory:{directory.Path}",
                    directory.Path,
                    generation,
                    paneId,
                    DirectoryCurrent,
                    (_, current, token) => ReadAiDirectoryAsync(
                        dock, context, directory, current, token)));
                if (dock.Pane.CanCreateFolder(context))
                {
                    targets.Add(Target(
                        AiSshActionKind.CreateDirectory,
                        $"directory:{directory.Path}",
                        directory.Path,
                        generation,
                        paneId,
                        DirectoryCurrent,
                        (call, current, token) => CreateAiDirectoryAsync(
                            dock, context, directory, call.Name!, current, token)));
                }
            }
        }

        if (Docker.CanRestart && Docker.AiSelectedContainer is { } container)
        {
            bool ContainerCurrent() =>
                SessionCurrent() &&
                Docker.CanRestart &&
                ReferenceEquals(Docker.AiSelectedContainer, container);
            targets.Add(Target(
                AiSshActionKind.RestartContainer,
                $"container:{container.Id}",
                container.Name,
                generation,
                paneId,
                ContainerCurrent,
                (_, current, token) => RestartAiContainerAsync(
                    generation, container.Id, current, token)));
        }

        if (_runtime.CanRunShellCommands)
        {
            var reportedDirectory = pane.GetShellWorkingDirectory();
            var directory = ShellCommandPolicy.IsSafeWorkingDirectory(reportedDirectory)
                ? reportedDirectory : null;
            bool ShellCurrent() =>
                SessionCurrent() &&
                pane.GetShellWorkingDirectory() == reportedDirectory;
            targets.Add(Target(
                AiSshActionKind.RunShellCommand,
                $"shell:{directory}",
                directory ?? string.Empty,
                generation,
                paneId,
                ShellCurrent,
                (call, current, token) => ExecuteAiShellCommandAsync(
                    generation,
                    paneId,
                    directory ?? call.WorkingDirectory!,
                    call.Command!,
                    call.TimeoutSeconds ?? ShellCommandPolicy.DefaultTimeoutSeconds,
                    current,
                    token),
                requiresWorkingDirectory: directory is null));
        }

        return targets;
    }

    private static SshAiActionTarget Target(
        AiSshActionKind kind,
        string identity,
        string label,
        long generation,
        Guid paneId,
        Func<bool> isCurrent,
        Func<AiSshActionCall, Func<bool>, CancellationToken, Task<SshAiActionOutcome>> execute,
        bool requiresWorkingDirectory = false) =>
        new(new AiSshActionTool(kind, Guid.NewGuid().ToString("N"), requiresWorkingDirectory),
            identity, label, generation, paneId, isCurrent, execute);

    private async Task<SshAiActionOutcome> ReadAiServerStatusAsync(
        long generation, CancellationToken token)
    {
        var sample = await _runtime.SampleMonitorAsync(generation, token).ConfigureAwait(true);
        var values = new List<string>();
        if (sample.Uptime.Value is { } uptime)
        {
            values.Add(Strings.Format("AssistantSshResultUptime", uptime.Duration.TotalSeconds));
        }

        if (sample.Load.Value is { } load)
        {
            values.Add(Strings.Format("AssistantSshResultLoad", load.OneMinute));
        }

        if (sample.Cpu.Value is { } cpu)
        {
            values.Add(Strings.Format("AssistantSshResultCpu", cpu.LogicalProcessorCount));
        }

        if (sample.Memory.Value is { } memory)
        {
            values.Add(Strings.Format("AssistantSshResultMemory", memory.UsedBytes, memory.TotalBytes));
        }

        if (sample.Disks.Value is { } disks)
        {
            values.AddRange(disks.Take(5).Select(disk =>
                Strings.Format("AssistantSshResultDisk", disk.UsedBytes, disk.TotalBytes)));
        }

        if (values.Count == 0)
        {
            return new(EventStage.Failed);
        }

        values.Insert(0, sample.SampledAt.ToString("O", CultureInfo.InvariantCulture));
        return new(EventStage.Succeeded, string.Join('\n', values),
            Metrics: new AiServerMetrics(
                sample.Load.Value?.OneMinute,
                sample.Cpu.Value?.LogicalProcessorCount,
                sample.Memory.Value is { TotalBytes: > 0 } usage
                    ? usage.UsedBytes * 100d / usage.TotalBytes
                    : null));
    }

    private static async Task<SshAiActionOutcome> ReadAiDirectoryAsync(
        SshFileDockViewModel dock,
        FileOperationContext context,
        FileEntry directory,
        Func<bool> isCurrent,
        CancellationToken token)
    {
        if (!isCurrent())
        {
            return new(EventStage.Cancelled);
        }

        var validated = await dock.ReloadFileOperationEntryAsync(context, directory, token)
            .ConfigureAwait(true);
        if (!isCurrent())
        {
            return new(EventStage.Cancelled);
        }

        if (validated is null)
        {
            return new(EventStage.Failed);
        }

        var entries = await dock.Pane.ListDirectoryAsync(validated.Path, token).ConfigureAwait(true);
        var names = entries.Take(30).Select(static entry => SafeEntryLabel(entry.Name)).ToArray();
        return new(EventStage.Succeeded, EntryNames: names, EntriesTruncated: entries.Count > names.Length);
    }

    private static async Task<SshAiActionOutcome> CreateAiDirectoryAsync(
        SshFileDockViewModel dock,
        FileOperationContext context,
        FileEntry directory,
        string name,
        Func<bool> isCurrent,
        CancellationToken token)
    {
        var result = await dock.Pane.CreateAiFolderAsync(context, directory, name, isCurrent, token)
            .ConfigureAwait(true);
        var item = result?.Items.SingleOrDefault();
        return item switch
        {
            null => new(EventStage.Cancelled),
            { State: SftpOperationItemState.Succeeded } => new(EventStage.Succeeded),
            { Failure: SftpFileOperationFailure.Conflict or SftpFileOperationFailure.DestinationConflict }
                => new(EventStage.Failed, Strings.Get("AssistantSshResultConflict")),
            { Failure: SftpFileOperationFailure.PublishUnconfirmed or
                SftpFileOperationFailure.PublishVerificationFailed or
                SftpFileOperationFailure.Canceled or SftpFileOperationFailure.Disconnected }
                => new(EventStage.Unknown),
            _ => new(EventStage.Failed),
        };
    }

    private async Task<SshAiActionOutcome> RestartAiContainerAsync(
        long generation,
        string containerId,
        Func<bool> isCurrent,
        CancellationToken token)
    {
        var before = await _runtime.ListDockerContainersAsync(generation, token)
            .ConfigureAwait(true);
        if (!isCurrent())
        {
            return new(EventStage.Cancelled);
        }

        if (before.Status != SshDockerListStatus.Available ||
            !before.Containers.Any(container => container.Id == containerId && container.IsRunning))
        {
            return new(EventStage.Failed);
        }

        var action = await _runtime.ExecuteDockerContainerActionAsync(
                generation, containerId, SshDockerContainerAction.Restart, token)
            .ConfigureAwait(true);
        if (action.Status is SshDockerActionStatus.TimedOut or SshDockerActionStatus.SessionUnavailable)
        {
            return new(EventStage.Unknown);
        }

        if (action.Status != SshDockerActionStatus.Succeeded)
        {
            return new(EventStage.Failed);
        }

        var after = await _runtime.ListDockerContainersAsync(generation, token).ConfigureAwait(true);
        return after.Status == SshDockerListStatus.Available
            ? new(after.Containers.Any(container => container.Id == containerId && container.IsRunning)
                ? EventStage.Succeeded : EventStage.Failed)
            : new(EventStage.Unknown);
    }

    private async Task<SshAiActionOutcome> ExecuteAiShellCommandAsync(
        long generation,
        Guid paneId,
        string workingDirectory,
        string command,
        int timeoutSeconds,
        Func<bool> isCurrent,
        CancellationToken token)
    {
        if (!isCurrent())
        {
            return new(EventStage.Cancelled);
        }

        var execution = await _runtime.ExecuteShellCommandAsync(
                generation,
                paneId,
                command,
                workingDirectory,
                timeoutSeconds,
                token)
            .ConfigureAwait(true);
        if (execution.Status == SshShellCommandStatus.TimedOut)
        {
            return new(EventStage.Unknown, TimedOut: true);
        }

        if (execution.Status == SshShellCommandStatus.SessionUnavailable)
        {
            return new(EventStage.Unknown);
        }

        if (execution.Status != SshShellCommandStatus.Completed ||
            execution.Result is not { } result)
        {
            return new(EventStage.Failed);
        }

        const int maximumOutputCharacters = 12_000;
        const int maximumErrorCharacters = 4_000;
        var output = ShellCommandPolicy.CleanOutput(
            result.StandardOutput, maximumOutputCharacters);
        var error = ShellCommandPolicy.CleanOutput(
            result.StandardError, maximumErrorCharacters);
        var summary = new List<string>
        {
            Strings.Format(
                "AssistantSshResultExitCode",
                result.ExitStatus?.ToString(CultureInfo.InvariantCulture) ?? "-"),
            Strings.Format(
                "AssistantSshResultDuration",
                execution.Duration.TotalSeconds),
        };
        if (output.Length != 0)
        {
            summary.Add(Strings.Get("AssistantSshResultStdout"));
            summary.Add(output);
        }

        if (error.Length != 0)
        {
            summary.Add(Strings.Get("AssistantSshResultStderr"));
            summary.Add(error);
        }

        if (result.Truncated ||
            result.StandardOutput.Length > maximumOutputCharacters ||
            result.StandardError.Length > maximumErrorCharacters)
        {
            summary.Add(Strings.Get("AssistantSshResultOutputTruncated"));
        }

        return new(
            result.ExitStatus == 0 ? EventStage.Succeeded : EventStage.Failed,
            string.Join('\n', summary));
    }

    internal static string SafeEntryLabel(string value) => new(value.Take(256).Select(
        static character => char.IsControl(character) ||
            char.GetUnicodeCategory(character) == UnicodeCategory.Format
            ? ' ' : character).ToArray());
}

internal sealed record SshAiActionTarget(
    AiSshActionTool Tool,
    string Identity,
    string Label,
    long Generation,
    Guid PaneId,
    Func<bool> IsCurrent,
    Func<AiSshActionCall, Func<bool>, CancellationToken, Task<SshAiActionOutcome>> Execute);

internal sealed record SshAiActionOutcome(
    EventStage Stage,
    string? Summary = null,
    IReadOnlyList<string>? EntryNames = null,
    bool EntriesTruncated = false,
    bool TimedOut = false,
    AiServerMetrics? Metrics = null);

public sealed record AiServerMetrics(double? Load, int? LogicalProcessors, double? MemoryPercent);
