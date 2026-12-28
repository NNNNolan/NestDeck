using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Layout;
using NestDeck.Platform;
using NestDeck.Core.Files;
using NestDeck.Models.Sftp;
using NestDeck.Resources;
using NestDeck.ViewModels.Sftp;
using Arc = TKCode.Arc;

namespace NestDeck.Views.Sftp;

internal static class FileOperationActions
{
    internal static async Task EditAsync(Visual owner, SftpPaneViewModel pane, FileOperationContext context,
        FileOperationCommand command, Func<bool> isViewCurrent, Action<string, string?>? reportNotice = null)
    {
        if (!isViewCurrent())
        {
            return;
        }
        string? application = null;
        if (command == FileOperationCommand.ChooseEditor)
        {
            try
            {
                application = await PickEditorAsync(owner);
            }
            catch (Exception error) when (reportNotice is not null)
            {
                reportNotice(SftpText.ChooseEditor, error.Message);
                return;
            }
            if (application is null || !isViewCurrent())
            {
                return;
            }
        }
        await pane.EditRemoteFileAsync(context, async (path, finish) =>
        {
            if (command == FileOperationCommand.Edit)
            {
                var editor = new SftpCodeEditorWindow(path, context.Items[0].Name, pane.RemoteSessionToken);
                try
                {
                    await editor.LoadAsync();
                    editor.Closed += (_, _) => finish();
                    if (TopLevel.GetTopLevel(owner) is Window window)
                    {
                        editor.Show(window);
                    }
                    else
                    {
                        editor.Show();
                    }
                }
                catch
                {
                    editor.Close();
                    throw;
                }
            }
            else if (command == FileOperationCommand.EditSystem)
            {
                SftpEditor.Default.OpenSystem(path);
            }
            else if (command is FileOperationCommand.EditExternal or FileOperationCommand.ChooseEditor)
            {
                SftpEditor.Default.Open(path, application);
            }
            else
            {
                throw new ArgumentOutOfRangeException(nameof(command));
            }
        }, external: command != FileOperationCommand.Edit);
    }

    internal static async Task ConfigureEditorAsync(Visual owner, Action<string, string?> reportNotice)
    {
        var input = new Arc.Input
        {
            Label = SftpText.ChooseEditor,
            Text = SftpEditor.Default.EditorPath ?? string.Empty,
            IsReadOnly = true,
        };
        var choose = new Arc.Button { Content = SftpText.ChooseEditor, Variant = Arc.ButtonVariant.Secondary };
        choose.Click += async (_, _) =>
        {
            try
            {
                if (await PickEditorAsync(owner) is { } path)
                {
                    SftpEditor.Default.SetPath(path);
                    input.Text = path;
                    reportNotice(SftpText.ConfigureEditor, path);
                }
            }
            catch (Exception error)
            {
                reportNotice(SftpText.ConfigureEditor, error.Message);
            }
        };
        var content = new StackPanel { Spacing = 12, Children = { input, choose } };
        await Arc.Dialog.ShowAsync(owner, SftpText.ConfigureEditor, content, null,
            new Arc.DialogAction(Strings.Get("Close"), true, Arc.ButtonVariant.Secondary));
    }

    private static async Task<string?> PickEditorAsync(Visual owner)
    {
        var provider = TopLevel.GetTopLevel(owner)?.StorageProvider
            ?? throw new InvalidOperationException(SftpText.ChooseEditor);
        var files = await provider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = SftpText.ChooseEditor,
            FileTypeFilter = OperatingSystem.IsWindows()
                ? [new FilePickerFileType(SftpText.ChooseEditor) { Patterns = ["*.exe"] }]
                : OperatingSystem.IsMacOS()
                    ? [new FilePickerFileType(SftpText.ChooseEditor)
                    {
                        AppleUniformTypeIdentifiers = ["com.apple.application-bundle", "public.executable"]
                    }]
                    : [FilePickerFileTypes.All]
        });
        return files.Count == 0 ? null : files[0].TryGetLocalPath() ?? throw new IOException(SftpText.ChooseEditor);
    }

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
