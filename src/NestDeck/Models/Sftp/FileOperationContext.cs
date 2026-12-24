using NestDeck.Core.Files;
using NestDeck.Core.Hosts;

namespace NestDeck.Models.Sftp;

internal enum FileOperationCommand
{
    Open,
    Edit,
    EditSystem,
    EditExternal,
    ChooseEditor,
    ConfigureEditor,
    Download,
    Rename,
    Permissions,
    CopyPath,
    Delete,
    NewFolder,
    Upload,
    Refresh,
    Copy,
}

internal sealed record FileOperationContext(
    Guid PaneId,
    HostProfile? Host,
    int RemoteGeneration,
    int NavigationRevision,
    string SourceDirectory,
    IReadOnlyList<FileEntry> Items)
{
    public bool HasItems => Items.Count > 0;

    public bool HasSingleItem => Items.Count == 1;

    public bool HasOnlyFiles =>
        HasItems &&
        Items.All(static item => item.Kind == FileEntryKind.File);

    public bool HasFileOrDirectoryItems =>
        HasItems &&
        Items.All(static item =>
            item.Kind is FileEntryKind.File or FileEntryKind.Directory);

    public bool HasRenamableItem =>
        HasSingleItem &&
        Items[0].Kind is FileEntryKind.File or FileEntryKind.Directory;
}

internal sealed record FileOperationCapabilities(
    bool CanOpen,
    bool CanEdit,
    bool CanTransfer,
    bool CanRename,
    bool CanDelete,
    bool CanCopy,
    bool CanShowPermissions,
    bool CanCopyPath,
    bool CanUpload,
    bool CanCreateFolder,
    bool CanRefresh);

internal static class FileOperationPolicy
{
    public static FileOperationCapabilities GetCapabilities(
        FileOperationContext context,
        bool transfersAvailable,
        bool contextCurrent,
        bool uploadAvailable = false,
        bool fileOperationsAvailable = false,
        bool createFolderAvailable = false,
        bool refreshAvailable = false)
    {
        ArgumentNullException.ThrowIfNull(context);

        return new FileOperationCapabilities(
            CanOpen:
                contextCurrent &&
                context.HasSingleItem &&
                context.Items[0].Kind == FileEntryKind.Directory,
            CanEdit: contextCurrent && fileOperationsAvailable && context.Host is not null &&
                     context.HasSingleItem && context.HasOnlyFiles,
            CanTransfer:
                contextCurrent &&
                transfersAvailable &&
                context.HasFileOrDirectoryItems,
            CanRename:
                contextCurrent &&
                fileOperationsAvailable &&
                context.HasRenamableItem,
            CanDelete:
                contextCurrent &&
                fileOperationsAvailable &&
                context.HasFileOrDirectoryItems,
            CanCopy:
                contextCurrent &&
                fileOperationsAvailable &&
                context.HasOnlyFiles,
            CanShowPermissions:
                contextCurrent &&
                context.HasSingleItem &&
                context.Host is not null &&
                context.Items[0].UnixMode is not null,
            CanCopyPath:
                contextCurrent &&
                context.HasItems,
            CanUpload:
                contextCurrent &&
                uploadAvailable &&
                context.Host is not null,
            CanCreateFolder:
                contextCurrent &&
                createFolderAvailable,
            CanRefresh:
                contextCurrent &&
                refreshAvailable);
    }
}
