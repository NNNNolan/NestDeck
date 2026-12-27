using System.Buffers;
using System.Diagnostics;
using System.Security.Cryptography;
using NestDeck.Core.Connections;
using NestDeck.Core.Files;

namespace NestDeck.Transfers;

public sealed partial class FileCopier
{
    private const int MinimumCheckpointBytes = 1024 * 1024;
    private const int MaximumCheckpointBytes = 8 * MinimumCheckpointBytes;

    internal sealed class CheckpointOperation(
        TransferCheckpoint? current,
        Action<TransferCheckpoint?> save,
        Func<bool> pauseRequested,
        Func<bool> disconnected)
    {
        public TransferCheckpoint? Current { get; private set; } = current;

        public void Record(TransferCheckpoint? checkpoint)
        {
            save(checkpoint);
            Current = checkpoint;
        }

        public bool ShouldPause(Exception exception) =>
            exception is not FileCopyException && (pauseRequested() || disconnected() ||
                exception is RemoteFileException { Error: RemoteFileError.Disconnected } or
                    HostConnectionException { Error: HostConnectionError.Disconnected });
    }

    internal ValueTask<FileCopyResult> CopyResumableAsync(
        FileCopyRequest request, IProgress<long> progress, CheckpointOperation operation,
        CancellationToken cancellationToken) =>
        CopyCoreAsync(request, progress, operation, cancellationToken);

    private static async ValueTask<long> StageResumableAsync(
        FileCopyRequest request, FileEntry sourceEntry, string stagingPath, IProgress<long>? progress,
        CheckpointOperation operation, CancellationToken cancellationToken)
    {
        var sourceIdentity = (request.SourceStorage as IResumableFileStorage)?.TransferIdentity;
        var destination = request.DestinationStorage as IResumableFileStorage;
        var destinationIdentity = destination?.TransferIdentity;
        var checkpoint = operation.Current;
        if (sourceIdentity is null || destination is null || destinationIdentity is null)
        {
            return checkpoint is null
                ? await StageAsync(request, sourceEntry, stagingPath, progress, cancellationToken).ConfigureAwait(false)
                : throw CheckpointMismatch(stagingPath);
        }

        var bytes = checkpoint?.Bytes ?? 0;
        if (checkpoint is { Publishing: true } || bytes < 0 || bytes > sourceEntry.Size ||
            (checkpoint is not null &&
             (checkpoint.SourceIdentity != sourceIdentity || checkpoint.DestinationIdentity != destinationIdentity ||
              checkpoint.SourceLastWriteTimeUtc != sourceEntry.LastWriteTimeUtc)))
        {
            throw CheckpointMismatch(stagingPath);
        }

        var owned = checkpoint is not null;
        var buffer = ArrayPool<byte>.Shared.Rent(CopyBufferSize);
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        try
        {
            await using var source = await request.SourceStorage.OpenReadAsync(request.SourcePath, cancellationToken)
                .ConfigureAwait(false);
            await using (var staging = checkpoint is null
                             ? await destination.CreateNewAsync(stagingPath, cancellationToken).ConfigureAwait(false)
                             : await OpenVerifiedCheckpointAsync(destination, checkpoint, buffer, cancellationToken).ConfigureAwait(false))
            {
                owned = true;
                if (checkpoint is not null)
                {
                    if (await HashPrefixAsync(source, digest, bytes, buffer, cancellationToken).ConfigureAwait(false) != checkpoint.Sha256)
                    {
                        throw CheckpointMismatch(stagingPath);
                    }
                }

                void RecordCheckpoint() => operation.Record(new TransferCheckpoint(
                    stagingPath, bytes, CurrentHash(digest), sourceIdentity,
                    destinationIdentity, sourceEntry.LastWriteTimeUtc!.Value));

                if (checkpoint is null)
                {
                    RecordCheckpoint();
                }

                progress?.Report(bytes);
                var lastCheckpoint = Stopwatch.GetTimestamp();
                try
                {
                    while (true)
                    {
                        var remaining = MaximumCheckpointBytes - (int)(bytes - operation.Current!.Bytes);
                        var read = await source.ReadAsync(buffer.AsMemory(0, Math.Min(CopyBufferSize, remaining)),
                            cancellationToken).ConfigureAwait(false);
                        if (read == 0)
                        {
                            break;
                        }

                        if (read > sourceEntry.Size - bytes)
                        {
                            throw SourceChanged(request.SourcePath);
                        }

                        await staging.WriteAsync(buffer.AsMemory(0, read), CancellationToken.None).ConfigureAwait(false);
                        digest.AppendData(buffer, 0, read);
                        bytes += read;
                        var pending = bytes - operation.Current!.Bytes;
                        if (pending >= MaximumCheckpointBytes ||
                            (pending >= MinimumCheckpointBytes && Stopwatch.GetElapsedTime(lastCheckpoint) >= TimeSpan.FromSeconds(1)))
                        {
                            await FlushCheckpointAsync(staging).ConfigureAwait(false);
                            RecordCheckpoint();
                            lastCheckpoint = Stopwatch.GetTimestamp();
                        }

                        progress?.Report(bytes);
                    }
                }
                catch (OperationCanceledException exception) when (operation.ShouldPause(exception))
                {
                    if (bytes != operation.Current!.Bytes)
                    {
                        await FlushCheckpointAsync(staging).ConfigureAwait(false);
                        RecordCheckpoint();
                    }
                    throw;
                }

                if (bytes != sourceEntry.Size)
                {
                    throw SourceChanged(request.SourcePath);
                }

                if (bytes != operation.Current!.Bytes || bytes == 0)
                {
                    await FlushCheckpointAsync(staging).ConfigureAwait(false);
                }
                if (bytes != operation.Current.Bytes)
                {
                    RecordCheckpoint();
                }
            }

            await VerifySourceStableAsync(request, sourceEntry, cancellationToken).ConfigureAwait(false);
            await using var verification = await OpenVerifiedCheckpointAsync(destination, operation.Current!, buffer,
                cancellationToken, writable: false).ConfigureAwait(false);
            return bytes;
        }
        catch (Exception exception) when (exception is not FileCopyException { Failure: FileCopyFailure.CheckpointMismatch })
        {
            if (owned)
            {
                await DeleteStagingUnlessPausingAsync(destination, stagingPath, exception, operation).ConfigureAwait(false);
            }

            throw;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    internal static async ValueTask DeleteCheckpointAsync(IFileStorage storage, TransferCheckpoint checkpoint,
        CancellationToken cancellationToken)
    {
        if (storage is not IResumableFileStorage destination || destination.TransferIdentity != checkpoint.DestinationIdentity ||
            checkpoint.Publishing)
        {
            throw CheckpointMismatch(checkpoint.StagingPath);
        }

        var buffer = ArrayPool<byte>.Shared.Rent(CopyBufferSize);
        try
        {
            await using (await OpenVerifiedCheckpointAsync(destination, checkpoint, buffer, cancellationToken, writable: false)
                .ConfigureAwait(false))
            {
            }

            await storage.DeleteFileAsync(checkpoint.StagingPath, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    internal static async ValueTask<bool> CheckPublishedAsync(IFileStorage storage, string path,
        TransferCheckpoint checkpoint, CancellationToken cancellationToken)
    {
        if (storage is not IResumableFileStorage destination || destination.TransferIdentity != checkpoint.DestinationIdentity ||
            await storage.GetEntryAsync(checkpoint.StagingPath, cancellationToken).ConfigureAwait(false) is not null ||
            await storage.GetEntryAsync(path, cancellationToken).ConfigureAwait(false) is not { Kind: FileEntryKind.File } entry ||
            entry.Size != checkpoint.Bytes)
        {
            return false;
        }

        var buffer = ArrayPool<byte>.Shared.Rent(CopyBufferSize);
        try
        {
            await using var source = await storage.OpenReadAsync(path, cancellationToken).ConfigureAwait(false);
            using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            return await HashPrefixAsync(source, digest, checkpoint.Bytes, buffer, cancellationToken).ConfigureAwait(false) == checkpoint.Sha256 &&
                   await source.ReadAsync(buffer.AsMemory(0, 1), cancellationToken).ConfigureAwait(false) == 0;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    private static async ValueTask<Stream> OpenVerifiedCheckpointAsync(
        IResumableFileStorage destination, TransferCheckpoint checkpoint, byte[] buffer, CancellationToken cancellationToken,
        bool writable = true)
    {
        if (await destination.GetEntryAsync(checkpoint.StagingPath, cancellationToken).ConfigureAwait(false) is not
            { Kind: FileEntryKind.File } entry || entry.Size != checkpoint.Bytes)
        {
            throw CheckpointMismatch(checkpoint.StagingPath);
        }

        var stream = writable
            ? await destination.OpenCheckpointAsync(checkpoint.StagingPath, cancellationToken).ConfigureAwait(false)
            : await destination.OpenReadAsync(checkpoint.StagingPath, cancellationToken).ConfigureAwait(false);
        try
        {
            using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            if (await HashPrefixAsync(stream, digest, checkpoint.Bytes, buffer, cancellationToken).ConfigureAwait(false) != checkpoint.Sha256 ||
                await stream.ReadAsync(buffer.AsMemory(0, 1), cancellationToken).ConfigureAwait(false) != 0)
            {
                throw CheckpointMismatch(checkpoint.StagingPath);
            }

            if (writable)
            {
                stream.Position = checkpoint.Bytes;
            }
            return stream;
        }
        catch
        {
            await stream.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static async ValueTask<string?> HashPrefixAsync(
        Stream stream, IncrementalHash digest, long bytes, byte[] buffer, CancellationToken cancellationToken)
    {
        while (bytes > 0)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(CopyBufferSize, bytes)), cancellationToken)
                .ConfigureAwait(false);
            if (read == 0)
            {
                return null;
            }

            digest.AppendData(buffer, 0, read);
            bytes -= read;
        }

        return CurrentHash(digest);
    }

    private static string CurrentHash(IncrementalHash digest)
    {
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        digest.GetCurrentHash(hash);
        return Convert.ToHexString(hash);
    }

    private static async ValueTask FlushCheckpointAsync(Stream stream)
    {
        if (stream is FileStream file)
        {
            file.Flush(flushToDisk: true);
        }
        else
        {
            await stream.FlushAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }

    private static async ValueTask DeleteStagingUnlessPausingAsync(
        IFileStorage storage, string stagingPath, Exception exception, CheckpointOperation? operation)
    {
        if (operation?.Current is not null && operation.ShouldPause(exception))
        {
            return;
        }

        await DeleteStagingAsync(storage, stagingPath, exception).ConfigureAwait(false);
        operation?.Record(null);
    }

    private static FileCopyException CheckpointMismatch(string stagingPath) => new(
        FileCopyFailure.CheckpointMismatch, "The transfer checkpoint no longer matches the source or staging file.",
        stagingPath: stagingPath);
}
