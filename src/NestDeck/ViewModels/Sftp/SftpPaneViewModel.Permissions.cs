using NestDeck.Core.Files;
using NestDeck.Models.Sftp;

namespace NestDeck.ViewModels.Sftp;

public sealed partial class SftpPaneViewModel
{
    internal bool CanEditPermissions(
        FileOperationContext context,
        FileEntry entry)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(entry);
        return IsFileOperationContextCurrent(context) &&
            context.HasSingleItem &&
            string.Equals(
                context.Items[0].Path,
                entry.Path,
                StringComparison.Ordinal) &&
            context.Items[0].Kind == entry.Kind &&
            (entry.Kind is
                FileEntryKind.File or
                FileEntryKind.Directory) &&
            entry.UnixMode is not null &&
            _fileOperations is { } operations &&
            _remoteSession is ISftpDirectorySession
            {
                IsConnected: true,
            } session &&
            session is IPosixPermissionStorage permissionStorage &&
            permissionStorage.PathStyle == FilePathStyle.Posix &&
            operations.Supports(session);
    }

    internal async Task<SftpPermissionSaveResult?> SetPermissionsAsync(
        FileOperationContext context,
        FileEntry entry,
        UnixFileMode mode,
        CancellationToken cancellationToken = default,
        Func<bool>? isViewCurrent = null)
    {
        EnsureUiThread();
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(entry);
        PosixPermissionRules.Validate(mode);
        if (!CanEditPermissions(context, entry) ||
            !IsViewCurrent(isViewCurrent))
        {
            return null;
        }

        FileEntry? changed = null;
        var operationContext = context with { Items = [entry] };
        var result = await ExecuteFileOperationAsync(
                operationContext,
                async (operations, session, file, token) =>
                {
                    changed = await operations
                        .SetPermissionsAsync(
                            session,
                            operationContext.SourceDirectory,
                            file,
                            mode,
                            token)
                        .ConfigureAwait(false);
                    return new SftpOperationItemResult(
                        file.Name,
                        changed.Name,
                        SftpOperationItemState.Succeeded,
                        null);
                },
                cancellationToken,
                isViewCurrent)
            .ConfigureAwait(true);

        return result is null
            ? null
            : new SftpPermissionSaveResult(result, changed);
    }
}

internal sealed record SftpPermissionSaveResult(
    SftpOperationResult Operation,
    FileEntry? Entry);
