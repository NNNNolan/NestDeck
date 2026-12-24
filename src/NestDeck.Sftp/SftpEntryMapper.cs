using NestDeck.Core.Files;
using NestDeck.Protocols.Ssh.Sftp;

namespace NestDeck.Sftp;

internal static class SftpEntryMapper
{
    public static FileEntry ToEntry(SftpDirectoryEntry entry)
    {
        var attributes = entry.Attributes;
        var kind = GetKind(entry);
        var unixMode = attributes.HasPermissions && HasUnixFileType(attributes.Permissions)
            ? (UnixFileMode)attributes.PermissionBits
            : (UnixFileMode?)null;
        var size = kind == FileEntryKind.Directory
            ? 0
            : attributes.HasSize && attributes.Size <= long.MaxValue
                ? (long)attributes.Size
                : 0;

        return new FileEntry(
            entry.FullPath,
            entry.Name,
            kind,
            size,
            attributes.HasTimes ? attributes.LastWriteTime : null,
            unixMode is { } mode ? FormatPermissions(kind, mode) : null,
            ToIdentity(attributes.HasUidGid ? attributes.UserId : null),
            ToIdentity(attributes.HasUidGid ? attributes.GroupId : null),
            unixMode);
    }

    public static FileEntryKind GetKind(SftpDirectoryEntry entry)
    {
        if (entry.IsSymbolicLink)
        {
            return FileEntryKind.SymbolicLink;
        }

        var attributes = entry.Attributes;
        if (attributes.IsDirectory)
        {
            return FileEntryKind.Directory;
        }

        return attributes.IsRegularFile ? FileEntryKind.File : FileEntryKind.Other;
    }

    public static string FormatPermissions(
        FileEntryKind kind,
        UnixFileMode mode)
    {
        Span<char> permissions = stackalloc char[10];
        permissions[0] = kind switch
        {
            FileEntryKind.SymbolicLink => 'l',
            FileEntryKind.Directory => 'd',
            FileEntryKind.File => '-',
            _ => '?',
        };
        permissions[1] = mode.HasFlag(UnixFileMode.UserRead) ? 'r' : '-';
        permissions[2] = mode.HasFlag(UnixFileMode.UserWrite) ? 'w' : '-';
        permissions[3] = mode.HasFlag(UnixFileMode.UserExecute)
            ? mode.HasFlag(UnixFileMode.SetUser)
                ? 's'
                : 'x'
            : mode.HasFlag(UnixFileMode.SetUser)
                ? 'S'
                : '-';
        permissions[4] = mode.HasFlag(UnixFileMode.GroupRead) ? 'r' : '-';
        permissions[5] = mode.HasFlag(UnixFileMode.GroupWrite) ? 'w' : '-';
        permissions[6] = mode.HasFlag(UnixFileMode.GroupExecute)
            ? mode.HasFlag(UnixFileMode.SetGroup)
                ? 's'
                : 'x'
            : mode.HasFlag(UnixFileMode.SetGroup)
                ? 'S'
                : '-';
        permissions[7] = mode.HasFlag(UnixFileMode.OtherRead) ? 'r' : '-';
        permissions[8] = mode.HasFlag(UnixFileMode.OtherWrite) ? 'w' : '-';
        permissions[9] = mode.HasFlag(UnixFileMode.OtherExecute)
            ? mode.HasFlag(UnixFileMode.StickyBit)
                ? 't'
                : 'x'
            : mode.HasFlag(UnixFileMode.StickyBit)
                ? 'T'
                : '-';
        return new string(permissions);
    }

    private static int? ToIdentity(uint? value) =>
        value is { } id && id <= int.MaxValue ? (int)id : null;

    private static bool HasUnixFileType(uint permissions) =>
        (permissions & 0xF000) is
            0x1000 or
            0x2000 or
            0x4000 or
            0x6000 or
            0x8000 or
            0xA000 or
            0xC000;
}
