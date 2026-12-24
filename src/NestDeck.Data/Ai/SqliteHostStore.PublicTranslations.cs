namespace NestDeck.Data.Hosts;

public sealed partial class SqliteHostStore
{
    public async Task<string?> GetPublicTranslationAsync(string key, CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT Translation FROM PublicDescriptionTranslations WHERE CacheKey = $key;";
        command.Parameters.AddWithValue("$key", key);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
    }

    public async Task SavePublicTranslationAsync(string key, string translation, CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO PublicDescriptionTranslations (CacheKey, Translation) VALUES ($key, $translation)
            ON CONFLICT(CacheKey) DO UPDATE SET Translation = excluded.Translation;
            """;
        command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$translation", translation);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}
