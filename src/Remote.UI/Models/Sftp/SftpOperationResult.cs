namespace Remote.UI.Models.Sftp;

internal enum SftpOperationItemState
{
    Succeeded,
    Skipped,
    Failed,
    NotExecuted,
}

internal enum SftpFileOperationFailure
{
    ContextExpired,
    NotSupported,
    SourceMissing,
    SourceNotFile,
    SourceChanged,
    PathMissing,
    DestinationMissing,
    DestinationNotDirectory,
    Conflict,
    DestinationConflict,
    PermissionDenied,
    Disconnected,
    ConnectionFailed,
    Canceled,
    PublishUnconfirmed,
    PublishVerificationFailed,
    CleanupFailed,
    Io,
    Unknown,
}

internal sealed record SftpOperationItemResult(
    string Name,
    string? DestinationName,
    SftpOperationItemState State,
    SftpFileOperationFailure? Failure);

internal sealed record SftpOperationResult(
    IReadOnlyList<SftpOperationItemResult> Items)
{
    public int RequestedCount => Items.Count;

    public int ConfirmedCount =>
        Items.Count(static item => item.State == SftpOperationItemState.Succeeded);

    public int SkippedCount =>
        Items.Count(static item => item.State == SftpOperationItemState.Skipped);

    public int FailedCount =>
        Items.Count(static item => item.State == SftpOperationItemState.Failed);

    public int UnconfirmedCount =>
        Items.Count(static item =>
            item.Failure == SftpFileOperationFailure.PublishUnconfirmed);

    public int NotExecutedCount =>
        Items.Count(static item => item.State == SftpOperationItemState.NotExecuted);

    public bool HasFailures => FailedCount > 0;

    public bool RefreshFailed { get; init; }

    public bool WasCanceled { get; init; }
}
