namespace NestDeck.Security;

public static class SshKeyExchangePolicy
{
    internal const string PreferredAlgorithm = "ecdh-sha2-nistp256";

    public static void Apply<TValue>(
        IDictionary<string, TValue> algorithms,
        bool? windows = null)
    {
        ArgumentNullException.ThrowIfNull(algorithms);
        if (!(windows ?? OperatingSystem.IsWindows()))
        {
            return;
        }

        if (!algorithms.TryGetValue(PreferredAlgorithm, out var preferredValue))
        {
            throw new InvalidOperationException(
                $"SSH key exchange algorithm '{PreferredAlgorithm}' is unavailable.");
        }

        var entries = algorithms.ToArray();
        algorithms.Clear();
        algorithms.Add(PreferredAlgorithm, preferredValue);
        foreach (var entry in entries)
        {
            if (!string.Equals(entry.Key, PreferredAlgorithm, StringComparison.Ordinal))
            {
                algorithms.Add(entry.Key, entry.Value);
            }
        }
    }
}
