namespace NestDeck.Core.Files;

public interface IFileStorage
{
    string DisplayName { get; }

    FilePathStyle PathStyle { get; }

    ValueTask<IReadOnlyList<FileEntry>> ListAsync(string path, CancellationToken cancellationToken);

    ValueTask<FileEntry?> GetEntryAsync(string path, CancellationToken cancellationToken);

    ValueTask<Stream> OpenReadAsync(string path, CancellationToken cancellationToken);

    ValueTask EnsureDirectoryAsync(string path, CancellationToken cancellationToken);

    ValueTask<Stream> CreateNewAsync(string path, CancellationToken cancellationToken);

    ValueTask RenameAsync(
        string sourcePath,
        string destinationPath,
        FilePublishMode mode,
        CancellationToken cancellationToken);

    ValueTask DeleteFileAsync(string path, CancellationToken cancellationToken);
}
