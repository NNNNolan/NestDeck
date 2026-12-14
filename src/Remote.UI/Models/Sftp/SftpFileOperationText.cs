using Remote.UI.Resources;

namespace Remote.UI.Models.Sftp;

internal sealed record SftpFileOperationNotice(
    string Title,
    string? Detail);

internal static class SftpFileOperationText
{
    public static SftpFileOperationNotice Describe(
        FileOperationCommand command,
        SftpOperationResult result)
    {
        ArgumentNullException.ThrowIfNull(result);

        var failed = result.Items
            .Where(static item =>
                item.State == SftpOperationItemState.Failed)
            .ToArray();
        var needsReview = failed
            .Where(static item =>
                item.Failure == SftpFileOperationFailure.PublishUnconfirmed)
            .ToArray();
        var definitiveFailures = failed
            .Except(needsReview)
            .ToArray();

        if (result.ConfirmedCount == result.RequestedCount &&
            result.SkippedCount == 0 &&
            !result.RefreshFailed)
        {
            return new(
                Strings.Get("TransferSucceeded"),
                null);
        }

        if (result.ConfirmedCount == 0 &&
            result.FailedCount == 0 &&
            result.NotExecutedCount == 0)
        {
            return new(
                Strings.Get("TransferSkipped"),
                null);
        }

        var details = new List<string>();
        if (result.ConfirmedCount > 0)
        {
            details.Add(Strings.Format(
                "SftpFileOperationCompletedCount",
                result.ConfirmedCount,
                result.RequestedCount));
        }

        if (definitiveFailures.Length > 0)
        {
            details.Add(Strings.Format(
                "SftpFileOperationFailedCount",
                definitiveFailures.Length));
        }

        if (needsReview.Length > 0)
        {
            details.Add(Strings.Format(
                "SftpFileOperationNeedsReviewCount",
                needsReview.Length));
        }

        if (result.SkippedCount > 0)
        {
            details.Add(Strings.Format(
                "SftpFileOperationSkippedCount",
                result.SkippedCount));
        }

        if (result.NotExecutedCount > 0)
        {
            details.Add(Strings.Format(
                "SftpFileOperationNotExecutedCount",
                result.NotExecutedCount));
        }

        details.AddRange(definitiveFailures
            .Select(item => Failure(command, item.Failure))
            .Distinct(StringComparer.Ordinal));

        if (needsReview.Length > 0)
        {
            details.Add(Strings.Get("TransferNeedsReview"));
        }

        if (result.RefreshFailed)
        {
            details.Add(Strings.Get(
                "SftpFileOperationRefreshFailed"));
        }

        if (details.Count == 0)
        {
            return new(
                ActionTitle(command),
                Strings.Get("TransferFailureUnknown"));
        }

        return new(
            result.WasCanceled ? Strings.Get("TransferCanceled") : ActionTitle(command),
            string.Join('\n', details));
    }

    public static string ActionTitle(FileOperationCommand command)
    {
        return command switch
        {
            FileOperationCommand.Delete => SftpText.Delete,
            FileOperationCommand.Rename => SftpText.Rename,
            FileOperationCommand.Copy => SftpText.Copy,
            FileOperationCommand.NewFolder => SftpText.NewFolder,
            FileOperationCommand.Permissions => SftpText.Permissions,
            _ => Strings.Get("TransferFailed"),
        };
    }

    public static string Failure(
        FileOperationCommand command,
        SftpFileOperationFailure? failure)
    {
        return failure switch
        {
            SftpFileOperationFailure.ContextExpired =>
                Strings.Get("SftpFileOperationExpired"),
            SftpFileOperationFailure.NotSupported =>
                Strings.Get("TransferFailureUnsupported"),
            SftpFileOperationFailure.SourceMissing =>
                Strings.Get("TransferFailureSourceMissing"),
            SftpFileOperationFailure.SourceNotFile =>
                Strings.Get("TransferFailureSourceNotFile"),
            SftpFileOperationFailure.SourceChanged =>
                Strings.Get("TransferFailureSourceChanged"),
            SftpFileOperationFailure.PathMissing =>
                Strings.Get("SftpFileOperationPathMissing"),
            SftpFileOperationFailure.DestinationMissing =>
                Strings.Get("TransferFailureDestinationMissing"),
            SftpFileOperationFailure.DestinationNotDirectory =>
                Strings.Get("TransferFailureDestinationNotDirectory"),
            SftpFileOperationFailure.Conflict =>
                Strings.Get("SftpFileOperationConflict"),
            SftpFileOperationFailure.DestinationConflict =>
                Strings.Get("SftpFileOperationCopyConflict"),
            SftpFileOperationFailure.PermissionDenied =>
                Strings.Get("TransferFailurePermissionDenied"),
            SftpFileOperationFailure.Disconnected =>
                Strings.Get("TransferFailureDisconnected"),
            SftpFileOperationFailure.ConnectionFailed =>
                Strings.Get("TransferFailureConnection"),
            SftpFileOperationFailure.Canceled =>
                Strings.Get("TransferCanceled"),
            SftpFileOperationFailure.PublishUnconfirmed =>
                Strings.Get("TransferNeedsReview"),
            SftpFileOperationFailure.PublishVerificationFailed =>
                Strings.Get("TransferFailurePublishVerification"),
            SftpFileOperationFailure.CleanupFailed =>
                Strings.Get("TransferFailureCleanup"),
            SftpFileOperationFailure.Io =>
                Strings.Get("TransferFailureIo"),
            _ => Strings.Get("TransferFailureUnknown"),
        };
    }
}
