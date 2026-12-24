using NestDeck.Core.Files;

namespace NestDeck.Transfers;

public sealed record FileCopyRequest(
    IFileStorage SourceStorage,
    string SourcePath,
    IFileStorage DestinationStorage,
    string DestinationDirectory,
    string DestinationFileName,
    DateTimeOffset? SourceLastWriteTimeUtc = null,
    long? SourceSize = null);

public sealed record FileCopyResult(string DestinationPath, long BytesCopied);

public enum FileCopyFailure
{
    SourceMissing,
    SourceNotFile,
    SourceMetadataUnavailable,
    SourceChanged,
    DestinationMissing,
    DestinationNotDirectory,
    Conflict,
    StagingVerificationFailed,
    PublishUnconfirmed,
    PublishVerificationFailed,
    CleanupFailed,
    CheckpointMismatch,
}

internal sealed record TransferCheckpoint(
    string StagingPath,
    long Bytes,
    string Sha256,
    string SourceIdentity,
    string DestinationIdentity,
    DateTimeOffset SourceLastWriteTimeUtc,
    bool Publishing = false);

public sealed class FileCopyException : IOException
{
    public FileCopyException(
        FileCopyFailure failure,
        string message,
        string? destinationPath = null,
        string? stagingPath = null,
        Exception? innerException = null)
        : base(message, innerException)
    {
        Failure = failure;
        DestinationPath = destinationPath;
        StagingPath = stagingPath;
    }

    public FileCopyFailure Failure { get; }

    public string? DestinationPath { get; }

    public string? StagingPath { get; }
}
