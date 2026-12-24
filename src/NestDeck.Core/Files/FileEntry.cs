namespace NestDeck.Core.Files;

public enum FileEntryKind
{
    File,
    Directory,
    SymbolicLink,
    Other,
}

public sealed record FileEntry(
    string Path,
    string Name,
    FileEntryKind Kind,
    long Size,
    DateTimeOffset? LastWriteTimeUtc,
    string? Permissions = null,
    int? UserId = null,
    int? GroupId = null,
    UnixFileMode? UnixMode = null);

public enum FilePathStyle
{
    Windows,
    Posix,
}

public enum FilePublishMode
{
    FailIfExists,
    Replace,
}
