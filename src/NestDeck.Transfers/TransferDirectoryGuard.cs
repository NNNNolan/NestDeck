using NestDeck.Core.Files;

namespace NestDeck.Transfers;

internal static class TransferDirectoryGuard
{
    public static ValueTask EnsurePosixSourceDirectoryAsync(
        IFileStorage storage,
        string path,
        CancellationToken cancellationToken) =>
        EnsurePosixDirectoryAsync(
            storage,
            path,
            source: true,
            cancellationToken);

    public static ValueTask EnsurePosixSourceParentDirectoryAsync(
        IFileStorage storage,
        string path,
        CancellationToken cancellationToken) =>
        EnsurePosixParentDirectoryAsync(
            storage,
            path,
            source: true,
            cancellationToken);

    public static ValueTask EnsurePosixDestinationParentDirectoryAsync(
        IFileStorage storage,
        string path,
        CancellationToken cancellationToken) =>
        EnsurePosixParentDirectoryAsync(
            storage,
            path,
            source: false,
            cancellationToken);

    private static async ValueTask EnsurePosixDirectoryAsync(
        IFileStorage storage,
        string path,
        bool source,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(storage);
        if (storage.PathStyle != FilePathStyle.Posix)
        {
            return;
        }

        TransferPathPolicy.ValidateDestinationDirectory(path, FilePathStyle.Posix);
        var segments = path.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        var current = "/";
        await EnsureEntryAsync(current).ConfigureAwait(false);
        foreach (var segment in segments)
        {
            current = FilePathRules.Combine(current, segment, FilePathStyle.Posix);
            await EnsureEntryAsync(current).ConfigureAwait(false);
        }

        return;

        async ValueTask EnsureEntryAsync(string entryPath)
        {
            var entry = await storage.GetEntryAsync(entryPath, cancellationToken)
                .ConfigureAwait(false);
            if (entry is null)
            {
                throw source
                    ? new FileCopyException(
                        FileCopyFailure.SourceMissing,
                        $"The source directory '{entryPath}' does not exist.")
                    : new FileCopyException(
                        FileCopyFailure.DestinationMissing,
                        $"The destination directory '{entryPath}' does not exist.");
            }

            if (entry.Kind != FileEntryKind.Directory)
            {
                throw source
                    ? new FileCopyException(
                        FileCopyFailure.SourceChanged,
                        $"The source path '{entryPath}' is not a plain directory.")
                    : new FileCopyException(
                        FileCopyFailure.DestinationNotDirectory,
                        $"The destination path '{entryPath}' is not a plain directory.");
            }

            if (!TransferPathPolicy.AreSamePath(
                    entry.Path,
                    entryPath,
                    FilePathStyle.Posix))
            {
                throw source
                    ? new FileCopyException(
                        FileCopyFailure.SourceChanged,
                        $"The source metadata path '{entry.Path}' does not match '{entryPath}'.")
                    : new FileCopyException(
                        FileCopyFailure.DestinationNotDirectory,
                        $"The destination metadata path '{entry.Path}' does not match '{entryPath}'.");
            }
        }
    }

    private static ValueTask EnsurePosixParentDirectoryAsync(
        IFileStorage storage,
        string path,
        bool source,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(storage);
        if (storage.PathStyle != FilePathStyle.Posix)
        {
            return ValueTask.CompletedTask;
        }

        var parent = FilePathRules.GetDirectoryName(path, FilePathStyle.Posix);
        return EnsurePosixDirectoryAsync(
            storage,
            parent,
            source,
            cancellationToken);
    }
}
