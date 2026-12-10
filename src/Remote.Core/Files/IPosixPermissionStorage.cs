namespace Remote.Core.Files;

public interface IPosixPermissionStorage : IFileStorage
{
    ValueTask SetPermissionsAsync(
        string path,
        UnixFileMode mode,
        CancellationToken cancellationToken);
}
