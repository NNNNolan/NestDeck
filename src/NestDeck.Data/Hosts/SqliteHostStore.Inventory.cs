using Microsoft.Data.Sqlite;
using NestDeck.Core.Hosts;

namespace NestDeck.Data.Hosts;

public readonly record struct HostInventoryEntry(
    Guid Id,
    ConnectionProtocol Protocol,
    bool IsPinned,
    bool HasConnected);

public sealed partial class SqliteHostStore
{
    // A headless client must never create or migrate the desktop database, or load login data.
    public static IReadOnlyList<HostInventoryEntry> ReadInventory(
        string databasePath,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            File.GetAttributes(databasePath);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return [];
        }

        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.GetFullPath(databasePath),
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
            DefaultTimeout = 3
        }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id, Protocol, IsPinned, LastConnectedUtc IS NOT NULL
            FROM HostProfiles
            ORDER BY Id;
            """;
        using var reader = command.ExecuteReader();
        var hosts = new List<HostInventoryEntry>();
        while (reader.Read())
        {
            cancellationToken.ThrowIfCancellationRequested();
            hosts.Add(new HostInventoryEntry(
                reader.GetGuid(0), (ConnectionProtocol)reader.GetInt32(1),
                reader.GetBoolean(2), reader.GetBoolean(3)));
        }

        return hosts;
    }
}
