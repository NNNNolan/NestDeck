using System.Globalization;
using Remote.Transfers;
using Remote.UI.Resources;

namespace Remote.UI.Models.Transfers;

public static class TransferText
{
    private static readonly string[] SizeUnits = ["B", "KB", "MB", "GB", "TB", "PB"];

    public static string List => Get("TransferList");
    public static string Empty => Get("TransferEmpty");
    public static string ClearFinished => Get("TransferClearFinished");
    public static string PauseUnavailable => Get("TransferPauseUnavailable");
    public static string ConflictSkip => Get("TransferConflictSkip");
    public static string ConflictRename => Get("TransferConflictRename");
    public static string Download => Get("TransferDownload");
    public static string DownloadFolderTitle => Get("TransferDownloadFolderTitle");
    public static string DownloadFailed => Get("TransferDownloadFailed");
    public static string NoLocalPane => Get("SftpNoLocalPane");
    public static string NoTargetPane => Get("TransferNoTargetPane");
    public static string EnqueueFailed => Get("TransferEnqueueFailed");
    public static string Completed => Get("TransferSucceeded");

    public static string RouteDownload(string hostName) =>
        Strings.Format("TransferRouteDownload", hostName);

    public static string RouteUpload(string hostName) =>
        Strings.Format("TransferRouteUpload", hostName);

    public static string RouteRemoteCopy(
        string sourceHostName,
        string destinationHostName) =>
        Strings.Format(
            "TransferRouteRemoteCopy",
            sourceHostName,
            destinationHostName);

    public static string ProgressAccessible(string fileName) =>
        Strings.Format("TransferProgressAccessible", fileName);

    public static string CancelFile(string fileName) =>
        Strings.Format("TransferCancelFile", fileName);

    public static string RemoveFile(string fileName) =>
        Strings.Format("TransferRemoveFile", fileName);

    public static string PauseFile(string fileName) =>
        Strings.Format("TransferPauseFile", fileName);

    public static string Bytes(long transferred, long total) =>
        Strings.Format(
            "TransferBytes",
            FormatBytes(transferred),
            FormatBytes(total));

    public static string Progress(
        long transferred,
        long total,
        double bytesPerSecond) =>
        Strings.Format(
            "TransferProgressRate",
            FormatBytes(transferred),
            FormatBytes(total),
            Rate(bytesPerSecond));

    public static string Rate(double bytesPerSecond) =>
        $"{FormatBytes((long)Math.Max(0, bytesPerSecond))}/s";

    public static string State(TransferState state) =>
        Get(state switch
        {
            TransferState.Queued => "TransferQueued",
            TransferState.Connecting => "TransferConnecting",
            TransferState.Transferring => "TransferTransferring",
            TransferState.Succeeded => "TransferSucceeded",
            TransferState.Skipped => "TransferSkipped",
            TransferState.Canceled => "TransferCanceled",
            TransferState.Failed => "TransferFailed",
            TransferState.NeedsReview => "TransferNeedsReview",
            TransferState.Paused => "TransferPaused",
            _ => "TransferFailed",
        });

    public static string Failure(TransferFailureReason reason) =>
        Get(reason switch
        {
            TransferFailureReason.SourceMissing => "TransferFailureSourceMissing",
            TransferFailureReason.SourceNotFile => "TransferFailureSourceNotFile",
            TransferFailureReason.SourceMetadataUnavailable =>
                "TransferFailureSourceMetadataUnavailable",
            TransferFailureReason.SourceChanged => "TransferFailureSourceChanged",
            TransferFailureReason.DestinationMissing =>
                "TransferFailureDestinationMissing",
            TransferFailureReason.DestinationNotDirectory =>
                "TransferFailureDestinationNotDirectory",
            TransferFailureReason.ParentDirectoryUnavailable =>
                "TransferFailureParentDirectoryUnavailable",
            TransferFailureReason.Conflict => "TransferFailureConflict",
            TransferFailureReason.StagingVerificationFailed =>
                "TransferFailureStagingVerification",
            TransferFailureReason.PublishUnconfirmed =>
                "TransferFailurePublishUnconfirmed",
            TransferFailureReason.PublishVerificationFailed =>
                "TransferFailurePublishVerification",
            TransferFailureReason.CleanupFailed => "TransferFailureCleanup",
            TransferFailureReason.ConnectionFailed =>
                "TransferFailureConnection",
            TransferFailureReason.PermissionDenied =>
                "TransferFailurePermissionDenied",
            TransferFailureReason.Disconnected => "TransferFailureDisconnected",
            TransferFailureReason.Unsupported => "TransferFailureUnsupported",
            TransferFailureReason.Io => "TransferFailureIo",
            TransferFailureReason.CheckpointMismatch => "TransferFailureCheckpointMismatch",
            TransferFailureReason.CheckpointStoreFailed => "TransferFailureCheckpointStore",
            TransferFailureReason.StorageReleaseFailed =>
                "TransferFailureStorageRelease",
            _ => "TransferFailureUnknown",
        });

    public static string FormatBytes(long bytes)
    {
        if (bytes <= 0)
        {
            return $"0 {SizeUnits[0]}";
        }

        var value = (double)bytes;
        var unit = 0;
        while (value >= 1024 && unit < SizeUnits.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return unit == 0
            ? $"{bytes.ToString(CultureInfo.CurrentCulture)} {SizeUnits[unit]}"
            : $"{value.ToString("0.#", CultureInfo.CurrentCulture)} {SizeUnits[unit]}";
    }

    private static string Get(string key) => Strings.Get(key);
}
