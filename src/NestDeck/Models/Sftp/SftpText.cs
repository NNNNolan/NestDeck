using NestDeck.Core.Files;
using NestDeck.Resources;

namespace NestDeck.Models.Sftp;

public static class SftpText
{
    public static string FileBrowser => Get("SftpFileBrowser");
    public static string Edit => Get("Edit");
    public static string ChooseEditor => Get("SftpChooseEditor");
    public static string ProgramEditor => Get("SftpProgramEditor");
    public static string SystemEditor => Get("SftpSystemEditor");
    public static string ConfigureEditor => Get("SftpConfigureEditor");
    public static string FinishExternalEdit => Get("SftpFinishExternalEdit");
    public static string Local => Get("SftpLocal");
    public static string ChooseEndpoint => Get("SftpChooseEndpoint");
    public static string SwitchEndpoint => Get("SftpSwitchEndpoint");
    public static string AvailableEndpoints => Get("SftpAvailableEndpoints");
    public static string NoSshHosts => Get("SftpNoSshHosts");
    public static string EndpointLoadFailed => Get("SftpEndpointLoadFailed");
    public static string Filter => Get("SftpFilter");
    public static string FilterFiles => Get("SftpFilterFiles");
    public static string ClearFilter => Get("SftpClearFilter");
    public static string Back => Get("SftpBack");
    public static string Forward => Get("SftpForward");
    public static string Up => Get("SftpUp");
    public static string Drives => Get("SftpDrives");
    public static string AddPane => Get("SftpAddPane");
    public static string ClosePane => Get("SftpClosePane");
    public static string PaneLimit => Get("SftpPaneLimit");
    public static string Transfer => Get("SftpTransfer");
    public static string TransferUnavailable => Get("SftpTransferUnavailable");
    public static string Name => Get("SftpName");
    public static string Modified => Get("SftpModified");
    public static string Size => Get("SftpSize");
    public static string Permissions => Get("SftpPermissions");
    public static string Owner => Get("SftpOwner");
    public static string FileList => Get("SftpFileList");
    public static string ItemOne => Get("SftpItemOne");
    public static string ItemOther => Get("SftpItemOther");
    public static string Selected => Get("SftpSelected");
    public static string ClearSelection => Get("SftpClearSelection");
    public static string SelectAll => Get("SftpSelectAll");
    public static string DirectoryEmpty => Get("SftpDirectoryEmpty");
    public static string NoMatches => Get("SftpNoMatches");
    public static string ReadingDirectory => Get("SftpReadingDirectory");
    public static string ConnectingSftp => Get("SftpConnecting");
    public static string Retry => Get("SftpRetry");
    public static string Dismiss => Get("SftpDismiss");
    public static string ReadDirectoryFailed => Get("SftpReadDirectoryFailed");
    public static string InvalidPath => Get("SftpInvalidPath");
    public static string ConnectionFailed => Get("SftpConnectionFailed");
    public static string ConnectionTimedOut => Get("SftpConnectionTimedOut");
    public static string AuthenticationFailed => Get("SftpAuthenticationFailed");
    public static string HostKeyRejected => Get("SftpHostKeyRejected");
    public static string HostKeyUnavailable => Get("SftpHostKeyUnavailable");
    public static string PrivateKeyFailed => Get("SftpPrivateKeyFailed");
    public static string ProtocolFailed => Get("SftpProtocolFailed");
    public static string ConfigurationFailed => Get("SftpConfigurationFailed");
    public static string NetworkFailed => Get("SftpNetworkFailed");
    public static string SftpDisconnected => Get("SftpDisconnected");
    public static string DirectoryNotFound => Get("SftpDirectoryNotFound");
    public static string PermissionDenied => Get("SftpPermissionDenied");
    public static string UnsupportedLocation => Get("SftpUnsupportedLocation");
    public static string DirectoryConflict => Get("SftpDirectoryConflict");
    public static string CloseSessionFailed => Get("SftpCloseSessionFailed");
    public static string DirectoryMissingMessage => Get("SftpDirectoryMissingMessage");
    public static string PermissionDeniedMessage => Get("SftpPermissionDeniedMessage");
    public static string DisconnectedMessage => Get("SftpDisconnectedMessage");
    public static string UnsupportedLocationMessage => Get("SftpUnsupportedLocationMessage");
    public static string DirectoryConflictMessage => Get("SftpDirectoryConflictMessage");
    public static string ReadFailedMessage => Get("SftpReadFailedMessage");
    public static string InvalidPathMessage => Get("SftpInvalidPathMessage");
    public static string SessionClosedMessage => Get("SftpSessionClosedMessage");
    public static string HostKeyRejectedMessage => Get("SftpHostKeyRejectedMessage");
    public static string NetworkFailedMessage => Get("SftpNetworkFailedMessage");
    public static string ConnectionTimedOutMessage => Get("SftpConnectionTimedOutMessage");
    public static string AuthenticationFailedMessage => Get("SftpAuthenticationFailedMessage");
    public static string HostKeyUnavailableMessage => Get("SftpHostKeyUnavailableMessage");
    public static string PrivateKeyFailedMessage => Get("SftpPrivateKeyFailedMessage");
    public static string ProtocolFailedMessage => Get("SftpProtocolFailedMessage");
    public static string ConfigurationFailedMessage => Get("SftpConfigurationFailedMessage");
    public static string ConnectionCanceledMessage => Get("SftpConnectionCanceledMessage");
    public static string InvalidConfigurationMessage => Get("SftpInvalidConfigurationMessage");
    public static string ConnectionGenericMessage => Get("SftpConnectionGenericMessage");
    public static string HostUnavailableMessage => Get("SftpHostUnavailableMessage");
    public static string CurrentDirectory => Get("SftpCurrentDirectory");
    public static string MoreParents => Get("SftpMoreParents");
    public static string Upload => Get("SftpFileUpload");
    public static string UploadMenu => Get("SftpFileUploadMenu");
    public static string Open => Get("SftpFileOpen");
    public static string DownloadTo => Get("SftpFileDownloadTo");
    public static string SendToOther => Get("SftpFileSendToOther");
    public static string CopyPath => Get("SftpFileCopyPath");
    public static string NewFolder => Get("SftpFileNewFolder");
    public static string FolderName => Get("SftpFileFolderName");
    public static string Create => Get("SftpFileCreate");
    public static string Refresh => Get("SftpFileRefresh");
    public static string CopyToFolder => Get("SftpFileCopyToFolder");
    public static string ClipboardFailed => Get("SftpFileClipboardFailed");
    public static string Delete => Get("Delete");
    public static string Rename => Get("SftpFileRename");
    public static string Copy => Get("SftpFileCopy");
    public static string Properties => Get("SftpFileProperties");
    public static string OperationExpired => Get("SftpFileOperationExpired");
    public static string OperationReselect => Get("SftpFileOperationReselect");
    public static string OperationItemMissing => Get("SftpFileOperationItemMissing");
    public static string Endpoint => Get("SftpFileEndpoint");
    public static string NewName => Get("SftpFileNewName");
    public static string DestinationFolder => Get("SftpFileDestinationFolder");
    public static string DestinationPlaceholder =>
        Get("SftpFileDestinationPlaceholder");
    public static string Location => Get("SftpFileLocation");
    public static string OwnerUid => Get("SftpFileOwnerUid");
    public static string GroupGid => Get("SftpFileGroupGid");

    public static string Pane(int index) => Strings.Format("SftpPaneLabel", index);

    public static string SelectEndpoint(string name) =>
        Strings.Format("SftpSelectEndpoint", name);

    public static string OpenFolder(string name) =>
        Strings.Format("SftpOpenFolder", name);

    public static string ItemAccessible(string name, string kind) =>
        Strings.Format("SftpItemAccessible", name, kind);

    public static string Kind(FileEntryKind kind) => Get(kind switch
    {
        FileEntryKind.Directory => "SftpKindDirectory",
        FileEntryKind.SymbolicLink => "SftpKindLink",
        FileEntryKind.File => "SftpKindFile",
        _ => "SftpKindOther",
    });

    private static string Get(string key) => Strings.Get(key);
}
