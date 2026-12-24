using NestDeck.Core.Files;
using NestDeck.Transfers;

namespace NestDeck.Services.Transfers;

public enum RemoteFileBatchSkipReason
{
    SymbolicLink,
    UnsupportedType,
}

public sealed record RemoteFileBatchSkippedEntry(
    string SourcePath,
    string RelativePath,
    RemoteFileBatchSkipReason Reason);

public sealed record RemoteFileBatchPlan(
    IReadOnlyList<TransferBatchEntry> Entries,
    IReadOnlyList<RemoteFileBatchSkippedEntry> Skipped);

public sealed class RemoteFileBatchPlanner
{
    public async ValueTask<RemoteFileBatchPlan> PlanAsync(
        IFileStorage sourceStorage,
        string sourceDirectory,
        IReadOnlyList<FileEntry> selectedEntries,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sourceStorage);
        ArgumentNullException.ThrowIfNull(selectedEntries);
        if (sourceStorage.PathStyle != FilePathStyle.Posix)
        {
            throw new ArgumentException(
                "Remote file batches require POSIX source storage.",
                nameof(sourceStorage));
        }

        TransferPathPolicy.ValidateDestinationDirectory(
            sourceDirectory,
            FilePathStyle.Posix);
        if (selectedEntries.Count == 0)
        {
            throw new ArgumentException(
                "At least one remote source entry is required.",
                nameof(selectedEntries));
        }

        if (selectedEntries.Count > TransferBatchLimits.MaxEntries)
        {
            throw new TransferBatchLimitException(
                TransferBatchLimit.Entries,
                TransferBatchLimits.MaxEntries);
        }

        var selectedByName = new Dictionary<string, FileEntry>(StringComparer.Ordinal);
        foreach (var selected in selectedEntries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ArgumentNullException.ThrowIfNull(selected);
            FilePathRules.ValidateLeafName(selected.Name);
            TransferPathPolicy.ValidateSourcePath(
                selected.Path,
                FilePathStyle.Posix);
            var expectedPath = FilePathRules.Combine(
                sourceDirectory,
                selected.Name,
                FilePathStyle.Posix);
            if (!string.Equals(selected.Path, expectedPath, StringComparison.Ordinal) ||
                !string.Equals(
                    FilePathRules.GetDirectoryName(selected.Path, FilePathStyle.Posix),
                    sourceDirectory,
                    StringComparison.Ordinal))
            {
                throw new ArgumentException(
                    "Every selected entry must be a direct child of the captured source directory.",
                    nameof(selectedEntries));
            }

            if (!selectedByName.TryAdd(selected.Name, selected))
            {
                throw new ArgumentException(
                    $"Multiple remote selections use the name '{selected.Name}'.",
                    nameof(selectedEntries));
            }
        }

        await TransferDirectoryGuard
            .EnsurePosixSourceDirectoryAsync(
                sourceStorage,
                sourceDirectory,
                cancellationToken)
            .ConfigureAwait(false);
        var listing = await sourceStorage
            .ListAsync(sourceDirectory, cancellationToken)
            .ConfigureAwait(false);
        var currentByName = new Dictionary<string, FileEntry>(StringComparer.Ordinal);
        foreach (var current in listing)
        {
            ArgumentNullException.ThrowIfNull(current);
            FilePathRules.ValidateLeafName(current.Name);
            var expectedPath = FilePathRules.Combine(
                sourceDirectory,
                current.Name,
                FilePathStyle.Posix);
            if (!string.Equals(current.Path, expectedPath, StringComparison.Ordinal))
            {
                throw new RemoteFileException(
                    RemoteFileError.Conflict,
                    $"The source listing returned a path outside '{sourceDirectory}'.");
            }

            if (!currentByName.TryAdd(current.Name, current))
            {
                throw new RemoteFileException(
                    RemoteFileError.Conflict,
                    $"The source listing contains duplicate name '{current.Name}'.");
            }
        }

        var roots = new List<FileBatchRoot>(selectedEntries.Count);
        foreach (var selected in selectedEntries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!currentByName.TryGetValue(selected.Name, out var current))
            {
                throw new FileCopyException(
                    FileCopyFailure.SourceMissing,
                    $"The selected source '{selected.Path}' no longer exists.");
            }

            if (current.Kind != selected.Kind ||
                (selected.Kind == FileEntryKind.File &&
                 (current.Size != selected.Size ||
                  current.LastWriteTimeUtc != selected.LastWriteTimeUtc)))
            {
                throw new FileCopyException(
                    FileCopyFailure.SourceChanged,
                    $"The selected source '{selected.Path}' changed before it was planned.");
            }

            roots.Add(new FileBatchRoot(current.Path, current, selected.Name));
        }

        var walked = await FileBatchTreeWalker
            .WalkAsync(
                roots,
                sourceStorage.PathStyle,
                sourceStorage.GetEntryAsync,
                sourceStorage.ListAsync,
                cancellationToken)
            .ConfigureAwait(false);
        return new RemoteFileBatchPlan(
            walked.Entries,
            walked.Skipped
                .Select(static entry => new RemoteFileBatchSkippedEntry(
                    entry.SourcePath,
                    entry.RelativePath,
                    entry.Reason == FileBatchSkipReason.SymbolicLink
                        ? RemoteFileBatchSkipReason.SymbolicLink
                        : RemoteFileBatchSkipReason.UnsupportedType))
                .ToArray());
    }
}

internal enum FileBatchSkipReason
{
    SymbolicLink,
    UnsupportedType,
}

internal sealed record FileBatchRoot(
    string SourcePath,
    FileEntry Entry,
    string RelativePath);

internal sealed record FileBatchSkipped(
    string SourcePath,
    string RelativePath,
    FileBatchSkipReason Reason);

internal sealed record FileBatchWalkResult(
    IReadOnlyList<TransferBatchEntry> Entries,
    IReadOnlyList<FileBatchSkipped> Skipped);

internal static class FileBatchTreeWalker
{
    public static async ValueTask<FileBatchWalkResult> WalkAsync(
        IReadOnlyList<FileBatchRoot> roots,
        FilePathStyle sourcePathStyle,
        Func<string, CancellationToken, ValueTask<FileEntry?>> getEntryAsync,
        Func<string, CancellationToken, ValueTask<IReadOnlyList<FileEntry>>> listAsync,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(roots);
        ArgumentNullException.ThrowIfNull(getEntryAsync);
        ArgumentNullException.ThrowIfNull(listAsync);
        var state = new WalkState(
            sourcePathStyle,
            getEntryAsync,
            listAsync,
            cancellationToken);
        foreach (var root in roots)
        {
            await state.AddAsync(
                    root.SourcePath,
                    root.Entry,
                    root.RelativePath,
                    depth: 0)
                .ConfigureAwait(false);
        }

        return new FileBatchWalkResult(state.Entries, state.Skipped);
    }

    private sealed class WalkState(
        FilePathStyle pathStyle,
        Func<string, CancellationToken, ValueTask<FileEntry?>> getEntryAsync,
        Func<string, CancellationToken, ValueTask<IReadOnlyList<FileEntry>>> listAsync,
        CancellationToken cancellationToken)
    {
        private readonly HashSet<string> _relativePaths = new(StringComparer.Ordinal);
        private int _count;

        public List<TransferBatchEntry> Entries { get; } = [];

        public List<FileBatchSkipped> Skipped { get; } = [];

        public async ValueTask AddAsync(
            string expectedPath,
            FileEntry entry,
            string relativePath,
            int depth)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (depth > TransferBatchLimits.MaxDepth)
            {
                throw new TransferBatchLimitException(
                    TransferBatchLimit.Depth,
                    TransferBatchLimits.MaxDepth);
            }

            _count++;
            if (_count > TransferBatchLimits.MaxEntries)
            {
                throw new TransferBatchLimitException(
                    TransferBatchLimit.Entries,
                    TransferBatchLimits.MaxEntries);
            }

            FilePathRules.ValidateLeafName(entry.Name);
            if (!TransferPathPolicy.AreSamePath(entry.Path, expectedPath, pathStyle))
            {
                throw new RemoteFileException(
                    RemoteFileError.Conflict,
                    $"The source listing path '{entry.Path}' does not match '{expectedPath}'.");
            }

            if (!_relativePaths.Add(relativePath))
            {
                throw new ArgumentException(
                    $"The source tree contains duplicate path '{relativePath}'.");
            }

            switch (entry.Kind)
            {
                case FileEntryKind.File:
                    if (entry.Size < 0 || entry.LastWriteTimeUtc is null)
                    {
                        throw new RemoteFileException(
                            RemoteFileError.Io,
                            $"The source file '{entry.Path}' has no stable metadata.");
                    }

                    Entries.Add(new TransferBatchEntry(
                        entry.Path,
                        relativePath,
                        TransferEntryKind.File,
                        entry.Size,
                        entry.LastWriteTimeUtc));
                    return;
                case FileEntryKind.Directory:
                    var current = await getEntryAsync(entry.Path, cancellationToken)
                        .ConfigureAwait(false);
                    if (current is null ||
                        current.Kind != FileEntryKind.Directory ||
                        !TransferPathPolicy.AreSamePath(
                            current.Path,
                            entry.Path,
                            pathStyle))
                    {
                        throw new FileCopyException(
                            FileCopyFailure.SourceChanged,
                            $"The source directory '{entry.Path}' is no longer a plain directory.");
                    }

                    FilePathRules.ValidateLeafName(current.Name);
                    Entries.Add(new TransferBatchEntry(
                        entry.Path,
                        relativePath,
                        TransferEntryKind.Directory,
                        0,
                        null));
                    var children = await listAsync(entry.Path, cancellationToken)
                        .ConfigureAwait(false);
                    foreach (var child in children.OrderBy(
                                 static item => item.Name,
                                 StringComparer.Ordinal))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        ArgumentNullException.ThrowIfNull(child);
                        FilePathRules.ValidateLeafName(child.Name);
                        var childPath = FilePathRules.Combine(
                            entry.Path,
                            child.Name,
                            pathStyle);
                        if (!TransferPathPolicy.AreSamePath(
                                child.Path,
                                childPath,
                                pathStyle))
                        {
                            throw new RemoteFileException(
                                RemoteFileError.Conflict,
                                $"The source listing path '{child.Path}' does not match '{childPath}'.");
                        }

                        await AddAsync(
                                childPath,
                                child,
                                relativePath + "/" + child.Name,
                                depth + 1)
                            .ConfigureAwait(false);
                    }

                    return;
                case FileEntryKind.SymbolicLink:
                    Skipped.Add(new FileBatchSkipped(
                        entry.Path,
                        relativePath,
                        FileBatchSkipReason.SymbolicLink));
                    return;
                case FileEntryKind.Other:
                    Skipped.Add(new FileBatchSkipped(
                        entry.Path,
                        relativePath,
                        FileBatchSkipReason.UnsupportedType));
                    return;
                default:
                    throw new ArgumentOutOfRangeException(
                        nameof(entry),
                        entry.Kind,
                        "Unsupported source entry kind.");
            }
        }
    }
}
