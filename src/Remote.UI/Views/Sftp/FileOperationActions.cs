using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Remote.Core.Files;
using Remote.UI.Models.Sftp;
using Remote.UI.Resources;
using Remote.UI.ViewModels.Sftp;

namespace Remote.UI.Views.Sftp;

internal static class FileOperationActions
{
    public static Task DeleteAsync(
        Visual owner,
        SftpPaneViewModel pane,
        FileOperationContext context,
        Func<bool> isViewCurrent,
        Func<bool> contextCurrent,
        Func<bool> resultCurrent,
        IFileOperationPrompt prompt,
        Action<string, string?> reportNotice,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pane);
        ArgumentNullException.ThrowIfNull(isViewCurrent);
        ArgumentNullException.ThrowIfNull(contextCurrent);
        ValidateAction(
            owner,
            context,
            resultCurrent,
            prompt,
            reportNotice);
        return DeleteCoreAsync(
            owner,
            context,
            () =>
                isViewCurrent() &&
                contextCurrent(),
            resultCurrent,
            prompt,
            reportNotice,
            operationCancellationToken =>
                pane.DeleteFileOperationAsync(
                    context,
                    operationCancellationToken,
                    isViewCurrent),
            cancellationToken);
    }

    private static async Task DeleteCoreAsync(
        Visual owner,
        FileOperationContext context,
        Func<bool> stillValid,
        Func<bool> resultCurrent,
        IFileOperationPrompt prompt,
        Action<string, string?> reportNotice,
        Func<CancellationToken, Task<SftpOperationResult?>> delete,
        CancellationToken cancellationToken = default)
    {
        if (!context.HasFileOrDirectoryItems)
        {
            ReportUnsupported(reportNotice);
            return;
        }

        if (!CheckCurrent(stillValid, reportNotice))
        {
            return;
        }

        bool approved;
        try
        {
            approved = await prompt.ConfirmDeleteAsync(owner, context);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception)
        {
            ReportUnknown(
                FileOperationCommand.Delete,
                reportNotice);
            return;
        }

        if (!approved)
        {
            return;
        }

        if (!CheckCurrent(stillValid, reportNotice))
        {
            return;
        }

        await CompleteAsync(
            FileOperationCommand.Delete,
            stillValid,
            resultCurrent,
            reportNotice,
            delete,
            cancellationToken);
    }

    public static Task RenameAsync(
        Visual owner,
        SftpPaneViewModel pane,
        FileOperationContext context,
        Func<bool> isViewCurrent,
        Func<bool> contextCurrent,
        Func<bool> resultCurrent,
        IFileOperationPrompt prompt,
        Action<string, string?> reportNotice,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pane);
        ArgumentNullException.ThrowIfNull(isViewCurrent);
        ArgumentNullException.ThrowIfNull(contextCurrent);
        ValidateAction(
            owner,
            context,
            resultCurrent,
            prompt,
            reportNotice);
        return RenameCoreAsync(
            owner,
            context,
            () =>
                isViewCurrent() &&
                contextCurrent(),
            resultCurrent,
            prompt,
            reportNotice,
            (newName, operationCancellationToken) =>
                pane.RenameFileOperationAsync(
                    context,
                    newName,
                    operationCancellationToken,
                    isViewCurrent),
            cancellationToken);
    }

    private static async Task RenameCoreAsync(
        Visual owner,
        FileOperationContext context,
        Func<bool> stillValid,
        Func<bool> resultCurrent,
        IFileOperationPrompt prompt,
        Action<string, string?> reportNotice,
        Func<string, CancellationToken, Task<SftpOperationResult?>> rename,
        CancellationToken cancellationToken = default)
    {
        if (!context.HasRenamableItem)
        {
            ReportUnsupported(reportNotice);
            return;
        }

        if (!CheckCurrent(stillValid, reportNotice))
        {
            return;
        }

        string? newName;
        try
        {
            newName = await prompt.RequestRenameAsync(owner, context);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception)
        {
            ReportUnknown(
                FileOperationCommand.Rename,
                reportNotice);
            return;
        }

        if (newName is null)
        {
            return;
        }

        if (!ValidateName(context.Items[0].Name, newName, out var error))
        {
            reportNotice(SftpText.Rename, Strings.Get(error));
            return;
        }

        if (!CheckCurrent(stillValid, reportNotice))
        {
            return;
        }

        await CompleteAsync(
            FileOperationCommand.Rename,
            stillValid,
            resultCurrent,
            reportNotice,
            operationCancellationToken =>
                rename(newName, operationCancellationToken),
            cancellationToken);
    }

    public static Task CopyAsync(
        Visual owner,
        SftpPaneViewModel pane,
        FileOperationContext context,
        Func<bool> isViewCurrent,
        Func<bool> contextCurrent,
        Func<bool> resultCurrent,
        IFileOperationPrompt prompt,
        Action<string, string?> reportNotice,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pane);
        ArgumentNullException.ThrowIfNull(isViewCurrent);
        ArgumentNullException.ThrowIfNull(contextCurrent);
        ValidateAction(
            owner,
            context,
            resultCurrent,
            prompt,
            reportNotice);
        return CopyCoreAsync(
            owner,
            context,
            () =>
                isViewCurrent() &&
                contextCurrent(),
            resultCurrent,
            prompt,
            reportNotice,
            (destinationDirectory, operationCancellationToken) =>
                pane.CopyFileOperationAsync(
                    context,
                    destinationDirectory,
                    cancellationToken: operationCancellationToken,
                    isViewCurrent),
            cancellationToken);
    }

    public static Task NewFolderAsync(
        Visual owner,
        SftpPaneViewModel pane,
        FileOperationContext context,
        Func<bool> isViewCurrent,
        Func<bool> contextCurrent,
        Func<bool> resultCurrent,
        IFileOperationPrompt prompt,
        Action<string, string?> reportNotice,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pane);
        ArgumentNullException.ThrowIfNull(isViewCurrent);
        ArgumentNullException.ThrowIfNull(contextCurrent);
        ValidateAction(
            owner,
            context,
            resultCurrent,
            prompt,
            reportNotice);
        return NewFolderCoreAsync(
            owner,
            context,
            () =>
                isViewCurrent() &&
                contextCurrent(),
            resultCurrent,
            prompt,
            reportNotice,
            (newName, operationCancellationToken) =>
                pane.CreateFolderAsync(
                    context,
                    newName,
                    operationCancellationToken,
                    isViewCurrent),
            cancellationToken);
    }

    public static async Task CopyPathAsync(
        Visual owner,
        FileOperationContext context,
        Func<bool> stillValid,
        Action<string, string?> reportNotice,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(stillValid);
        ArgumentNullException.ThrowIfNull(reportNotice);
        if (!context.HasItems)
        {
            return;
        }

        if (!CheckCurrent(stillValid, reportNotice))
        {
            return;
        }

        var text = string.Join(
            Environment.NewLine,
            context.Items.Select(static item => item.Path));
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var clipboard = TopLevel.GetTopLevel(owner)?.Clipboard;
            if (clipboard is null)
            {
                reportNotice(
                    SftpText.CopyPath,
                    SftpText.ClipboardFailed);
                return;
            }

            await clipboard.SetTextAsync(text);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception)
        {
            reportNotice(
                SftpText.CopyPath,
                SftpText.ClipboardFailed);
        }
    }

    private static async Task NewFolderCoreAsync(
        Visual owner,
        FileOperationContext context,
        Func<bool> stillValid,
        Func<bool> resultCurrent,
        IFileOperationPrompt prompt,
        Action<string, string?> reportNotice,
        Func<string, CancellationToken, Task<SftpOperationResult?>> create,
        CancellationToken cancellationToken = default)
    {
        if (!CheckCurrent(stillValid, reportNotice))
        {
            return;
        }

        string? newName;
        try
        {
            newName = await prompt.RequestNewFolderAsync(owner, context);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception)
        {
            ReportUnknown(
                FileOperationCommand.NewFolder,
                reportNotice);
            return;
        }

        if (newName is null)
        {
            return;
        }

        if (!ValidateNewFolderName(newName))
        {
            reportNotice(
                SftpText.NewFolder,
                Strings.Get("SftpFileInvalidName"));
            return;
        }

        if (!CheckCurrent(stillValid, reportNotice))
        {
            return;
        }

        await CompleteAsync(
            FileOperationCommand.NewFolder,
            stillValid,
            resultCurrent,
            reportNotice,
            operationCancellationToken =>
                create(newName, operationCancellationToken),
            cancellationToken);
    }

    private static async Task CopyCoreAsync(
        Visual owner,
        FileOperationContext context,
        Func<bool> stillValid,
        Func<bool> resultCurrent,
        IFileOperationPrompt prompt,
        Action<string, string?> reportNotice,
        Func<string, CancellationToken, Task<SftpOperationResult?>> copy,
        CancellationToken cancellationToken = default)
    {
        if (!context.HasOnlyFiles)
        {
            ReportUnsupported(reportNotice);
            return;
        }

        if (!CheckCurrent(stillValid, reportNotice))
        {
            return;
        }

        string? destinationDirectory;
        try
        {
            destinationDirectory =
                await prompt.RequestCopyDestinationAsync(owner, context);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception)
        {
            ReportUnknown(
                FileOperationCommand.Copy,
                reportNotice);
            return;
        }

        if (destinationDirectory is null)
        {
            return;
        }

        if (!TryNormalizeRemoteDirectory(
                destinationDirectory,
                out var normalizedDestination))
        {
            reportNotice(
                SftpText.Copy,
                Strings.Get("SftpFileInvalidDestination"));
            return;
        }

        if (!CheckCurrent(stillValid, reportNotice))
        {
            return;
        }

        await CompleteAsync(
            FileOperationCommand.Copy,
            stillValid,
            resultCurrent,
            reportNotice,
            operationCancellationToken =>
                copy(
                    normalizedDestination,
                    operationCancellationToken),
            cancellationToken);
    }

    private static async Task CompleteAsync(
        FileOperationCommand command,
        Func<bool> stillValid,
        Func<bool> resultCurrent,
        Action<string, string?> reportNotice,
        Func<CancellationToken, Task<SftpOperationResult?>> operation,
        CancellationToken cancellationToken)
    {
        try
        {
            var result = await operation(cancellationToken);
            if (!resultCurrent())
            {
                return;
            }

            if (result is null)
            {
                ReportExpired(reportNotice);
                return;
            }

            var notice = SftpFileOperationText.Describe(
                command,
                result);
            reportNotice(notice.Title, notice.Detail);
        }
        catch (OperationCanceledException)
        {
            if (stillValid() && resultCurrent())
            {
                reportNotice(
                    Strings.Get("TransferCanceled"),
                    null);
            }
        }
        catch (ObjectDisposedException)
        {
            if (resultCurrent())
            {
                ReportExpired(reportNotice);
            }
        }
        catch (ArgumentException)
        {
            if (resultCurrent())
            {
                reportNotice(
                    SftpFileOperationText.ActionTitle(command),
                    Strings.Get(
                        command == FileOperationCommand.Copy
                            ? "SftpFileInvalidDestination"
                            : "SftpFileInvalidName"));
            }
        }
        catch (Exception)
        {
            if (resultCurrent())
            {
                ReportUnknown(command, reportNotice);
            }
        }
    }

    private static void ValidateAction(
        Visual owner,
        FileOperationContext context,
        Func<bool> resultCurrent,
        IFileOperationPrompt prompt,
        Action<string, string?> reportNotice)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(resultCurrent);
        ArgumentNullException.ThrowIfNull(prompt);
        ArgumentNullException.ThrowIfNull(reportNotice);
    }

    private static bool CheckCurrent(
        Func<bool> stillValid,
        Action<string, string?> reportNotice)
    {
        if (stillValid())
        {
            return true;
        }

        ReportExpired(reportNotice);
        return false;
    }

    private static void ReportExpired(
        Action<string, string?> reportNotice)
    {
        reportNotice(
            SftpText.OperationExpired,
            SftpText.OperationReselect);
    }

    private static void ReportUnknown(
        FileOperationCommand command,
        Action<string, string?> reportNotice)
    {
        reportNotice(
            SftpFileOperationText.ActionTitle(command),
            Strings.Get("TransferFailureUnknown"));
    }

    private static void ReportUnsupported(
        Action<string, string?> reportNotice)
    {
        reportNotice(
            Strings.Get("TransferFailed"),
            Strings.Get("TransferFailureUnsupported"));
    }

    private static bool ValidateName(
        string currentName,
        string newName,
        out string errorKey)
    {
        errorKey = "SftpFileInvalidName";
        try
        {
            FilePathRules.ValidateLeafName(newName);
        }
        catch (ArgumentException)
        {
            return false;
        }

        if (string.Equals(
                currentName,
                newName,
                StringComparison.Ordinal))
        {
            errorKey = "SftpFileRenameSameName";
            return false;
        }

        return true;
    }

    private static bool ValidateNewFolderName(string name)
    {
        try
        {
            FilePathRules.ValidateLeafName(name);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static bool TryNormalizeRemoteDirectory(
        string path,
        out string normalized)
    {
        normalized = path;
        if (string.IsNullOrWhiteSpace(path) ||
            !SftpPathRules.IsAbsolute(path, FilePathStyle.Posix) ||
            path.IndexOf('\0') >= 0 ||
            path.Any(char.IsControl) ||
            path.Contains("//", StringComparison.Ordinal))
        {
            return false;
        }

        if (path
            .Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Any(static segment => segment is "." or ".."))
        {
            return false;
        }

        normalized = path.Length > 1
            ? path.TrimEnd('/')
            : path;
        return normalized.Length > 0;
    }
}
