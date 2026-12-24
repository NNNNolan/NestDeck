using NestDeck.Core.Files;
using NestDeck.Sftp;
using NestDeck.Transfers;

namespace NestDeck.Services.Transfers;

public enum LocalUploadSkipReason
{
    SymbolicLink,
    UnsupportedType,
}

public sealed record LocalUploadSkippedEntry(
    string SourcePath,
    string RelativePath,
    LocalUploadSkipReason Reason);

public sealed record LocalUploadPlan(
    IReadOnlyList<TransferUploadEntry> Entries,
    IReadOnlyList<LocalUploadSkippedEntry> Skipped);

public sealed class LocalUploadBatchPlanner
{
    private readonly LocalFileSystem _files;

    public LocalUploadBatchPlanner(LocalFileSystem files)
    {
        _files = files ?? throw new ArgumentNullException(nameof(files));
    }

    public async ValueTask<LocalUploadPlan> PlanAsync(
        IReadOnlyList<string> sourcePaths,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sourcePaths);
        if (sourcePaths.Count == 0)
        {
            throw new ArgumentException(
                "At least one local upload source is required.",
                nameof(sourcePaths));
        }

        foreach (var sourcePath in sourcePaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            TransferPathPolicy.ValidateUploadSourceRoot(sourcePath, _files.PathStyle);
        }

        var roots = new List<FileBatchRoot>(sourcePaths.Count);
        foreach (var sourcePath in sourcePaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var rootEntry = await _files.GetEntryAsync(sourcePath, cancellationToken)
                .ConfigureAwait(false);
            if (rootEntry is null)
            {
                throw new RemoteFileException(
                    RemoteFileError.NotFound,
                    $"The local upload source '{sourcePath}' does not exist.");
            }

            var normalizedPath = Path.TrimEndingDirectorySeparator(rootEntry.Path);
            if (Path.GetDirectoryName(normalizedPath) is null)
            {
                throw new ArgumentException(
                    "A local file-system root cannot be uploaded.",
                    nameof(sourcePaths));
            }

            var name = Path.GetFileName(normalizedPath);
            FilePathRules.ValidateLeafName(name);
            roots.Add(new FileBatchRoot(
                normalizedPath,
                rootEntry with { Path = normalizedPath },
                name));
        }

        var walked = await FileBatchTreeWalker
            .WalkAsync(
                roots,
                _files.PathStyle,
                _files.GetEntryAsync,
                _files.ListAsync,
                cancellationToken)
            .ConfigureAwait(false);
        return new LocalUploadPlan(
            walked.Entries
                .Select(static entry => new TransferUploadEntry(
                    entry.SourcePath,
                    entry.RelativePath,
                    entry.Kind,
                    entry.Size,
                    entry.LastWriteTimeUtc))
                .ToArray(),
            walked.Skipped
                .Select(static entry => new LocalUploadSkippedEntry(
                    entry.SourcePath,
                    entry.RelativePath,
                    entry.Reason == FileBatchSkipReason.SymbolicLink
                        ? LocalUploadSkipReason.SymbolicLink
                        : LocalUploadSkipReason.UnsupportedType))
                .ToArray());
    }
}
