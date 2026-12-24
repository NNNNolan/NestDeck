namespace NestDeck.Core.Files;

public interface IResumableFileStorage : IFileStorage
{
    string? TransferIdentity { get; }

    ValueTask<Stream> OpenCheckpointAsync(string path, CancellationToken cancellationToken);
}
