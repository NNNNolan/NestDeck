namespace NestDeck.Core.Files;

public interface IFileDirectoryStorage : IFileStorage
{
    ValueTask RenameDirectoryAsync(
        string sourcePath,
        string destinationPath,
        FilePublishMode mode,
        CancellationToken cancellationToken);

    ValueTask DeleteDirectoryAsync(
        string path,
        CancellationToken cancellationToken);
}
