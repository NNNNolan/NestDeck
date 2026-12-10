using Remote.Core.Files;
using Renci.SshNet.Sftp;

namespace Remote.Sftp;

internal static class SftpEntryMapper
{
    public static FileEntry ToEntry(string path, string name, SftpFileAttributes attributes)
    {
        var kind = GetKind(attributes);
        var unixMode = GetUnixMode(attributes);
        return new(
            path,
            name,
            kind,
            attributes.IsDirectory ? 0 : attributes.Size,
            AsUtc(attributes.LastWriteTimeUtc),
            unixMode is { } mode ? FormatPermissions(kind, mode) : null,
            attributes.UserId >= 0 ? attributes.UserId : null,
            attributes.GroupId >= 0 ? attributes.GroupId : null,
            unixMode);
    }

    public static FileEntryKind GetKind(SftpFileAttributes attributes)
    {
        if (attributes.IsSymbolicLink)
        {
            return FileEntryKind.SymbolicLink;
        }

        if (attributes.IsDirectory)
        {
            return FileEntryKind.Directory;
        }

        return attributes.IsRegularFile ? FileEntryKind.File : FileEntryKind.Other;
    }

    public static DateTimeOffset AsUtc(DateTime value) =>
        new(DateTime.SpecifyKind(value, DateTimeKind.Utc));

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

    private static UnixFileMode? GetUnixMode(SftpFileAttributes attributes)
    {
        if (!HasUnixFileType(attributes))
        {
            return null;
        }

        var mode = 0;
        mode |= attributes.IsUIDBitSet ? (int)UnixFileMode.SetUser : 0;
        mode |= attributes.IsGroupIDBitSet ? (int)UnixFileMode.SetGroup : 0;
        mode |= attributes.IsStickyBitSet ? (int)UnixFileMode.StickyBit : 0;
        mode |= attributes.OwnerCanRead ? (int)UnixFileMode.UserRead : 0;
        mode |= attributes.OwnerCanWrite ? (int)UnixFileMode.UserWrite : 0;
        mode |= attributes.OwnerCanExecute ? (int)UnixFileMode.UserExecute : 0;
        mode |= attributes.GroupCanRead ? (int)UnixFileMode.GroupRead : 0;
        mode |= attributes.GroupCanWrite ? (int)UnixFileMode.GroupWrite : 0;
        mode |= attributes.GroupCanExecute ? (int)UnixFileMode.GroupExecute : 0;
        mode |= attributes.OthersCanRead ? (int)UnixFileMode.OtherRead : 0;
        mode |= attributes.OthersCanWrite ? (int)UnixFileMode.OtherWrite : 0;
        mode |= attributes.OthersCanExecute ? (int)UnixFileMode.OtherExecute : 0;
        return (UnixFileMode)mode;
    }

    private static bool HasUnixFileType(SftpFileAttributes attributes) =>
        attributes.IsSymbolicLink ||
        attributes.IsDirectory ||
        attributes.IsRegularFile ||
        attributes.IsBlockDevice ||
        attributes.IsCharacterDevice ||
        attributes.IsNamedPipe ||
        attributes.IsSocket;
}
