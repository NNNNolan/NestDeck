using NestDeck.Core.Connections;
using NestDeck.Core.Hosts;
using NestDeck.Services.Transfers;
using NestDeck.Models.Sftp;
using NestDeck.Transfers;

namespace NestDeck.ViewModels.Sftp;

internal static class RemoteBatchTransferCoordinator
{
    public static async Task<RemoteBatchEnqueueResult?> EnqueueAsync(
        RemoteFileBatchPlanner planner,
        IRemoteBatchTransferQueue queue,
        SftpPaneViewModel source,
        FileOperationContext sourceContext,
        SftpPaneViewModel? destination,
        FileOperationContext? destinationContext,
        string destinationDirectory,
        ISshConnectionInteraction sourceInteraction,
        ISshConnectionInteraction? destinationInteraction,
        Func<bool> stillCurrent,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(planner);
        ArgumentNullException.ThrowIfNull(queue);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(sourceContext);
        ArgumentNullException.ThrowIfNull(sourceInteraction);
        ArgumentNullException.ThrowIfNull(stillCurrent);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationDirectory);
        if (!IsCurrent(
                source,
                sourceContext,
                destination,
                destinationContext,
                destinationDirectory,
                stillCurrent))
        {
            return null;
        }

        var sourceHost = sourceContext.Host;
        if (sourceHost is null)
        {
            return null;
        }

        var destinationHost = destinationContext?.Host;
        if (destinationHost is not null &&
            (destination is null || destinationInteraction is null))
        {
            return null;
        }

        var plan = await source
            .PlanRemoteBatchAsync(planner, sourceContext, cancellationToken)
            .ConfigureAwait(true);
        if (plan is null ||
            !IsCurrent(
                source,
                sourceContext,
                destination,
                destinationContext,
                destinationDirectory,
                stillCurrent))
        {
            return null;
        }

        if (plan.Entries.Count == 0)
        {
            return new RemoteBatchEnqueueResult([], plan.Skipped);
        }

        IReadOnlyList<TransferTaskSnapshot> tasks;
        if (destinationHost is null)
        {
            tasks = queue.EnqueueRemoteDownloadBatch(
                new TransferRemoteDownloadBatchRequest(
                    sourceHost,
                    sourceContext.SourceDirectory,
                    destinationDirectory,
                    plan.Entries,
                    TransferConflictPolicy.Fail,
                    sourceInteraction));
        }
        else
        {
            tasks = queue.EnqueueRemoteCopyBatch(
                new TransferRemoteCopyBatchRequest(
                    sourceHost,
                    destinationHost,
                    sourceContext.SourceDirectory,
                    destinationDirectory,
                    plan.Entries,
                    TransferConflictPolicy.Fail,
                    sourceInteraction,
                    destinationInteraction!));
        }

        return new RemoteBatchEnqueueResult(tasks, plan.Skipped);
    }

    private static bool IsCurrent(
        SftpPaneViewModel source,
        FileOperationContext sourceContext,
        SftpPaneViewModel? destination,
        FileOperationContext? destinationContext,
        string destinationDirectory,
        Func<bool> stillCurrent)
    {
        if (!stillCurrent() ||
            !source.IsFileOperationContextCurrent(sourceContext))
        {
            return false;
        }

        if (destination is null || destinationContext is null)
        {
            return destination is null && destinationContext is null;
        }

        return string.Equals(
                   destinationDirectory,
                   destinationContext.SourceDirectory,
                   StringComparison.Ordinal) &&
               destination.IsFileOperationContextCurrent(destinationContext) &&
               (destinationContext.Host is not null) == destination.IsRemote;
    }
}
