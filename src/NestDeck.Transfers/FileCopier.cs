using System.Buffers;
using NestDeck.Core.Files;

namespace NestDeck.Transfers;

public sealed partial class FileCopier
{
    private const int CopyBufferSize = 81920;

    /// <remarks>
    /// The destination storage must create a new, exclusively owned staging path or fail without
    /// leaving a path owned by this operation. FailIfExists publishing must never replace an existing target.
    /// This slice requires a regular source file with a modification time and does not hash source content.
    /// </remarks>
    public ValueTask<FileCopyResult> CopyAsync(
        FileCopyRequest request,
        IProgress<long>? progress = null,
        CancellationToken cancellationToken = default) =>
        CopyCoreAsync(request, progress, null, cancellationToken);

    private async ValueTask<FileCopyResult> CopyCoreAsync(
        FileCopyRequest request, IProgress<long>? progress, CheckpointOperation? operation,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.SourceStorage);
        ArgumentNullException.ThrowIfNull(request.DestinationStorage);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.SourcePath);

        TransferPathPolicy.ValidateSourcePath(
            request.SourcePath,
            request.SourceStorage.PathStyle);
        TransferPathPolicy.ValidateDestinationDirectory(
            request.DestinationDirectory,
            request.DestinationStorage.PathStyle);
        TransferPathPolicy.ValidateFileName(
            request.DestinationFileName,
            request.DestinationStorage.PathStyle);

        cancellationToken.ThrowIfCancellationRequested();

        var sourceEntry = await request.SourceStorage
            .GetEntryAsync(request.SourcePath, cancellationToken)
            .ConfigureAwait(false);
        if (operation?.Current is { } saved && (sourceEntry is null || sourceEntry.Kind != FileEntryKind.File ||
            sourceEntry.Size < 0 || sourceEntry.LastWriteTimeUtc != saved.SourceLastWriteTimeUtc))
        {
            throw CheckpointMismatch(saved.StagingPath);
        }

        if (sourceEntry is null)
        {
            throw new FileCopyException(
                FileCopyFailure.SourceMissing,
                $"The source file '{request.SourcePath}' does not exist.");
        }

        if (sourceEntry.Kind != FileEntryKind.File || sourceEntry.Size < 0)
        {
            throw new FileCopyException(
                FileCopyFailure.SourceNotFile,
                $"The source path '{request.SourcePath}' is not a readable regular file.");
        }

        if (sourceEntry.LastWriteTimeUtc is null)
        {
            throw new FileCopyException(
                FileCopyFailure.SourceMetadataUnavailable,
                $"The source file '{request.SourcePath}' has no modification time.");
        }

        if ((request.SourceSize is { } expectedSize &&
             sourceEntry.Size != expectedSize) ||
            (request.SourceLastWriteTimeUtc is { } expectedLastWriteTimeUtc &&
             sourceEntry.LastWriteTimeUtc != expectedLastWriteTimeUtc))
        {
            if (operation?.Current is { })
            {
                throw CheckpointMismatch(operation.Current.StagingPath);
            }

            throw SourceChanged(request.SourcePath);
        }

        var destinationDirectory = await request.DestinationStorage
            .GetEntryAsync(request.DestinationDirectory, cancellationToken)
            .ConfigureAwait(false);
        if (destinationDirectory is null)
        {
            throw new FileCopyException(
                FileCopyFailure.DestinationMissing,
                $"The destination directory '{request.DestinationDirectory}' does not exist.");
        }

        if (destinationDirectory.Kind != FileEntryKind.Directory)
        {
            throw new FileCopyException(
                FileCopyFailure.DestinationNotDirectory,
                $"The destination path '{request.DestinationDirectory}' is not a directory.");
        }

        var destinationPath = FilePathRules.Combine(
            request.DestinationDirectory,
            request.DestinationFileName,
            request.DestinationStorage.PathStyle);

        var stagingPath = operation?.Current?.StagingPath ?? FilePathRules.Combine(
            request.DestinationDirectory,
            $".remote-{Guid.NewGuid():N}.part",
            request.DestinationStorage.PathStyle);

        var bytesCopied = operation is null
            ? await StageAsync(request, sourceEntry, stagingPath, progress, cancellationToken).ConfigureAwait(false)
            : await StageResumableAsync(request, sourceEntry, stagingPath, progress, operation, cancellationToken)
                .ConfigureAwait(false);

        FileEntry? target;
        try
        {
            target = await request.DestinationStorage
                .GetEntryAsync(destinationPath, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            await DeleteStagingUnlessPausingAsync(request.DestinationStorage, stagingPath, exception, operation)
                .ConfigureAwait(false);
            throw;
        }

        if (target is not null)
        {
            var conflict = new FileCopyException(
                FileCopyFailure.Conflict,
                $"The destination '{destinationPath}' already exists.",
                destinationPath);
            await DeleteStagingAsync(request.DestinationStorage, stagingPath, conflict)
                .ConfigureAwait(false);
            operation?.Record(null);
            throw conflict;
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException exception)
        {
            await DeleteStagingUnlessPausingAsync(request.DestinationStorage, stagingPath, exception, operation)
                .ConfigureAwait(false);
            throw;
        }

        if (operation?.Current is { } checkpoint)
        {
            operation.Record(checkpoint with { Publishing = true });
        }

        try
        {
            await request.DestinationStorage
                .RenameAsync(
                    stagingPath,
                    destinationPath,
                    FilePublishMode.FailIfExists,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (RemoteFileException exception) when (exception.Error == RemoteFileError.Conflict)
        {
            await DeleteStagingAsync(request.DestinationStorage, stagingPath, exception)
                .ConfigureAwait(false);
            operation?.Record(null);
            throw new FileCopyException(
                FileCopyFailure.Conflict,
                $"The destination '{destinationPath}' already exists.",
                destinationPath,
                innerException: exception);
        }
        catch (RemoteFileException exception) when (exception.Error == RemoteFileError.Unsupported)
        {
            await DeleteStagingAsync(request.DestinationStorage, stagingPath, exception)
                .ConfigureAwait(false);
            operation?.Record(null);
            throw;
        }
        catch (Exception exception)
        {
            // The rename may have completed before the connection failed. Do not retry or delete.
            throw new FileCopyException(
                FileCopyFailure.PublishUnconfirmed,
                $"The publish result for '{destinationPath}' could not be confirmed.",
                destinationPath,
                stagingPath,
                exception);
        }

        await VerifyPublishedAsync(
                request.DestinationStorage,
                destinationPath,
                bytesCopied,
                cancellationToken)
            .ConfigureAwait(false);

        operation?.Record(null);
        return new FileCopyResult(destinationPath, bytesCopied);
    }

    private static async ValueTask<long> StageAsync(
        FileCopyRequest request,
        FileEntry sourceEntry,
        string stagingPath,
        IProgress<long>? progress,
        CancellationToken cancellationToken)
    {
        var stagingCreated = false;
        long bytesCopied = 0;
        try
        {
            await using (var staging = await request.DestinationStorage
                             .CreateNewAsync(stagingPath, cancellationToken)
                             .ConfigureAwait(false))
            {
                stagingCreated = true;
                await using var source = await request.SourceStorage
                    .OpenReadAsync(request.SourcePath, cancellationToken)
                    .ConfigureAwait(false);

                progress?.Report(0);
                var buffer = ArrayPool<byte>.Shared.Rent(CopyBufferSize);
                try
                {
                    while (true)
                    {
                        var read = await source
                            .ReadAsync(buffer.AsMemory(0, CopyBufferSize), cancellationToken)
                            .ConfigureAwait(false);
                        if (read == 0)
                        {
                            break;
                        }

                        if (read > sourceEntry.Size - bytesCopied)
                        {
                            throw SourceChanged(request.SourcePath);
                        }

                        await staging
                            .WriteAsync(buffer.AsMemory(0, read), cancellationToken)
                            .ConfigureAwait(false);
                        bytesCopied += read;
                        progress?.Report(bytesCopied);
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
                }

                if (bytesCopied != sourceEntry.Size)
                {
                    throw SourceChanged(request.SourcePath);
                }

                await staging.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            await VerifySourceStableAsync(request, sourceEntry, cancellationToken)
                .ConfigureAwait(false);
            await VerifyStagingAsync(
                    request.DestinationStorage,
                    stagingPath,
                    bytesCopied,
                    cancellationToken)
                .ConfigureAwait(false);
            return bytesCopied;
        }
        catch (Exception exception)
        {
            if (stagingCreated)
            {
                await DeleteStagingAsync(request.DestinationStorage, stagingPath, exception)
                    .ConfigureAwait(false);
            }

            throw;
        }
    }

    private static async ValueTask VerifySourceStableAsync(
        FileCopyRequest request,
        FileEntry original,
        CancellationToken cancellationToken)
    {
        var current = await request.SourceStorage
            .GetEntryAsync(request.SourcePath, cancellationToken)
            .ConfigureAwait(false);

        // Size and mtime only. Content hashes belong to the resumable checkpoint slice.
        if (current is null ||
            current.Kind != FileEntryKind.File ||
            current.Size != original.Size ||
            current.LastWriteTimeUtc != original.LastWriteTimeUtc)
        {
            throw SourceChanged(request.SourcePath);
        }
    }

    private static async ValueTask VerifyStagingAsync(
        IFileStorage destinationStorage,
        string stagingPath,
        long expectedSize,
        CancellationToken cancellationToken)
    {
        var staging = await destinationStorage
            .GetEntryAsync(stagingPath, cancellationToken)
            .ConfigureAwait(false);
        if (staging is null ||
            staging.Kind != FileEntryKind.File ||
            staging.Size != expectedSize)
        {
            throw new FileCopyException(
                FileCopyFailure.StagingVerificationFailed,
                "The staged file size does not match the copied byte count.",
                stagingPath: stagingPath);
        }
    }

    private static async ValueTask VerifyPublishedAsync(
        IFileStorage destinationStorage,
        string destinationPath,
        long expectedSize,
        CancellationToken cancellationToken)
    {
        FileEntry? published;
        try
        {
            published = await destinationStorage
                .GetEntryAsync(destinationPath, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            throw new FileCopyException(
                FileCopyFailure.PublishVerificationFailed,
                $"The published file '{destinationPath}' could not be verified.",
                destinationPath,
                innerException: exception);
        }

        if (published is null ||
            published.Kind != FileEntryKind.File ||
            published.Size != expectedSize)
        {
            throw new FileCopyException(
                FileCopyFailure.PublishVerificationFailed,
                $"The published file '{destinationPath}' does not match the copied byte count.",
                destinationPath);
        }
    }

    private static async ValueTask DeleteStagingAsync(
        IFileStorage destinationStorage,
        string stagingPath,
        Exception originalException)
    {
        try
        {
            await destinationStorage
                .DeleteFileAsync(stagingPath, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception cleanupException)
        {
            throw new FileCopyException(
                FileCopyFailure.CleanupFailed,
                $"The staged file '{stagingPath}' could not be removed.",
                stagingPath: stagingPath,
                innerException: new AggregateException(originalException, cleanupException));
        }
    }

    private static FileCopyException SourceChanged(string sourcePath) =>
        new(
            FileCopyFailure.SourceChanged,
            $"The source file '{sourcePath}' changed while it was being copied.");
}
