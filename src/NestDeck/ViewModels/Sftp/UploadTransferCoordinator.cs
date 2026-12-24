using NestDeck.Core.Connections;
using NestDeck.Services.Transfers;
using NestDeck.Transfers;
using NestDeck.Models.Sftp;

namespace NestDeck.ViewModels.Sftp;

internal sealed record UploadEnqueueResult(
    IReadOnlyList<TransferTaskSnapshot> Tasks,
    IReadOnlyList<LocalUploadSkippedEntry> Skipped)
{
    public bool Enqueued => Tasks.Count > 0;
}

internal sealed class UploadTransferCoordinator
{
    private readonly ITransferQueue _queue;
    private readonly ISshConnectionInteraction _interaction;
    private readonly LocalUploadBatchPlanner? _planner;

    public UploadTransferCoordinator(
        ITransferQueue queue,
        ISshConnectionInteraction interaction,
        LocalUploadBatchPlanner? planner)
    {
        _queue = queue ?? throw new ArgumentNullException(nameof(queue));
        _interaction = interaction ??
            throw new ArgumentNullException(nameof(interaction));
        _planner = planner;
    }

    public bool CanUpload => _planner is not null && _queue.CanUpload;

    public async Task<UploadEnqueueResult?> EnqueueAsync(
        FileOperationContext context,
        IReadOnlyList<string> sourcePaths,
        Func<bool> contextCurrent,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(sourcePaths);
        ArgumentNullException.ThrowIfNull(contextCurrent);
        if (context.Host is null || !contextCurrent())
        {
            return null;
        }

        if (_planner is not { } planner || !CanUpload)
        {
            throw new InvalidOperationException(
                "Uploads are not available.");
        }

        var plan = await planner
            .PlanAsync(sourcePaths.ToArray(), cancellationToken)
            .ConfigureAwait(true);
        cancellationToken.ThrowIfCancellationRequested();
        if (!contextCurrent())
        {
            return null;
        }

        if (plan.Entries.Count == 0)
        {
            return new UploadEnqueueResult([], plan.Skipped);
        }

        var tasks = _queue.EnqueueUploadBatch(
            new TransferUploadBatchRequest(
                context.Host,
                context.SourceDirectory,
                plan.Entries,
                TransferConflictPolicy.Fail,
                _interaction));
        return new UploadEnqueueResult(tasks, plan.Skipped);
    }
}
