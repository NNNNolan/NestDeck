using NestDeck.Data.Hosts;

namespace NestDeck.Platform;

public sealed record ApplicationDataPaths(
    string DataDirectory,
    string DatabasePath,
    string AppearancePath)
{
    public static ApplicationDataPaths Resolve(string? databasePath = null)
    {
        var resolvedDatabasePath = Path.GetFullPath(
            databasePath ?? SqliteHostStore.GetDefaultDatabasePath());
        var dataDirectory = Path.GetDirectoryName(resolvedDatabasePath)
            ?? throw new InvalidOperationException(
                "The application data directory is unavailable.");
        return new ApplicationDataPaths(
            dataDirectory,
            resolvedDatabasePath,
            Path.Combine(dataDirectory, "appearance.json"));
    }
}
