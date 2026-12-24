using System.Runtime.CompilerServices;
using NestDeck.Protocols.Ssh.Sftp;

namespace NestDeck.Sftp.Tests;

internal sealed class FakeSftpBackend : ISftpFileSystemBackend
{
    public bool IsConnected { get; set; } = true;

    public bool SupportsAtomicRename { get; set; }

    public string WorkingDirectory { get; set; } = "/home/test";

    public Dictionary<string, SftpDirectoryEntry> Entries { get; } =
        new(StringComparer.Ordinal);

    public List<(string Source, string Destination, bool Overwrite)> Renames { get; } = [];

    public List<(string Path, uint Permissions)> PermissionChanges { get; } = [];

    public List<string> CreatedDirectories { get; } = [];

    public (SftpOpenModes Modes, SftpFileAttributes Attributes, SftpWriteMode WriteMode)?
        LastOpen
    { get; private set; }

    public bool Disposed { get; private set; }

    public bool ThrowOnDispose { get; set; }

    public int OpenReadCount { get; private set; }

    public void AddDirectory(string path, uint permissions = 0x1ED) =>
        Entries[path] = CreateEntry(path, permissions, directory: true);

    public void AddFile(string path, long size = 0, uint permissions = 0x1A4) =>
        Entries[path] = CreateEntry(path, permissions, size: size);

    public void AddSymbolicLink(string path) =>
        Entries[path] = CreateEntry(path, 0x1ED, symbolicLink: true);

    public async IAsyncEnumerable<SftpDirectoryEntry> EnumerateDirectoryAsync(
        string path,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await Task.CompletedTask.ConfigureAwait(false);
        var prefix = path == "/" ? "/" : path + "/";
        foreach (var entry in Entries.Values)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (entry.FullPath.StartsWith(prefix, StringComparison.Ordinal) &&
                entry.FullPath.IndexOf('/', prefix.Length) < 0)
            {
                yield return entry;
            }
        }
    }

    public ValueTask<SftpDirectoryEntry?> GetEntryAsync(
        string path,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(
            Entries.TryGetValue(path, out var entry)
                ? (SftpDirectoryEntry?)entry
                : null);
    }

    public ValueTask<Stream> OpenReadAsync(
        string path,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        OpenReadCount++;
        return ValueTask.FromResult<Stream>(new MemoryStream());
    }

    public ValueTask<Stream> OpenAsync(
        string path,
        SftpOpenModes modes,
        SftpFileAttributes attributes,
        SftpWriteMode writeMode,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        LastOpen = (modes, attributes, writeMode);
        return ValueTask.FromResult<Stream>(new MemoryStream());
    }

    public ValueTask CreateDirectoryAsync(
        string path,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        CreatedDirectories.Add(path);
        AddDirectory(path);
        return ValueTask.CompletedTask;
    }

    public ValueTask RenameAsync(
        string sourcePath,
        string destinationPath,
        bool overwrite,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Renames.Add((sourcePath, destinationPath, overwrite));
        if (Entries.Remove(sourcePath, out var entry))
        {
            Entries[destinationPath] = entry with
            {
                Name = GetName(destinationPath),
                FullPath = destinationPath,
            };
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask DeleteFileAsync(
        string path,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Entries.Remove(path);
        return ValueTask.CompletedTask;
    }

    public ValueTask DeleteDirectoryAsync(
        string path,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Entries.Remove(path);
        return ValueTask.CompletedTask;
    }

    public ValueTask SetPermissionsAsync(
        string path,
        uint permissions,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        PermissionChanges.Add((path, permissions));
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        Disposed = true;
        return ThrowOnDispose
            ? ValueTask.FromException(new InvalidOperationException("Backend dispose failed."))
            : ValueTask.CompletedTask;
    }

    public static SftpDirectoryEntry CreateEntry(
        string path,
        uint permissions = 0x1A4,
        long size = 0,
        bool directory = false,
        bool symbolicLink = false,
        bool hasTimes = true,
        uint userId = 1000,
        uint groupId = 1000)
    {
        var flags = SftpAttributeFields.Size |
            SftpAttributeFields.UidGid |
            SftpAttributeFields.Permissions;
        if (hasTimes)
        {
            flags |= SftpAttributeFields.Times;
        }

        var fileType = symbolicLink
            ? 0xA000u
            : directory
                ? 0x4000u
                : 0x8000u;
        var attributes = new SftpFileAttributes
        {
            Flags = flags,
            Size = checked((ulong)size),
            UserId = userId,
            GroupId = groupId,
            Permissions = fileType | permissions,
            AccessTime = hasTimes ? 1_800_000_000u : 0,
            ModifyTime = hasTimes ? 1_800_000_000u : 0,
        };
        return new SftpDirectoryEntry(
            GetName(path),
            path,
            attributes,
            symbolicLink,
            symbolicLink ? "/target" : null,
            IsBrokenLink: false,
            LongName: "");
    }

    private static string GetName(string path)
    {
        var trimmed = path.Length > 1 ? path.TrimEnd('/') : path;
        var separator = trimmed.LastIndexOf('/');
        return separator < 0 ? trimmed : trimmed[(separator + 1)..];
    }
}

internal sealed class FakeConnectionLease : IAsyncDisposable
{
    public bool Disposed { get; private set; }

    public bool ThrowOnDispose { get; set; }

    public ValueTask DisposeAsync()
    {
        Disposed = true;
        return ThrowOnDispose
            ? ValueTask.FromException(new InvalidOperationException("Lease dispose failed."))
            : ValueTask.CompletedTask;
    }
}
