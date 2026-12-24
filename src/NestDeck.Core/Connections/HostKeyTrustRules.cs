namespace NestDeck.Core.Connections;

public static class HostKeyTrustRules
{
    public const string Sha256Prefix = "SHA256:";
    public const int Sha256DigestLength = 32;

    private const int EncodedDigestLength = 43;

    public static string NormalizeFingerprint(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        var fingerprint = value.Trim();
        var encoded = fingerprint.StartsWith(Sha256Prefix, StringComparison.OrdinalIgnoreCase)
            ? fingerprint[Sha256Prefix.Length..].Trim()
            : fingerprint;
        if (encoded.EndsWith("==", StringComparison.Ordinal) ||
            encoded.Any(static character => char.IsWhiteSpace(character) || char.IsControl(character)))
        {
            throw new FormatException("Invalid SHA-256 host key fingerprint.");
        }

        if (encoded.EndsWith('='))
        {
            encoded = encoded[..^1];
        }

        if (encoded.Length != EncodedDigestLength)
        {
            throw new FormatException("Invalid SHA-256 host key fingerprint.");
        }

        Span<byte> digest = stackalloc byte[Sha256DigestLength];
        if (!Convert.TryFromBase64String(encoded + "=", digest, out var written) ||
            written != Sha256DigestLength)
        {
            throw new FormatException("Invalid SHA-256 host key fingerprint.");
        }

        var canonical = Convert.ToBase64String(digest).TrimEnd('=');
        if (!string.Equals(encoded, canonical, StringComparison.Ordinal))
        {
            throw new FormatException("Invalid SHA-256 host key fingerprint.");
        }

        return Sha256Prefix + canonical;
    }

    public static string NormalizeAlgorithm(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        var algorithm = value.Trim().ToLowerInvariant();
        if (algorithm.Length > 128 ||
            algorithm.Any(static character => char.IsControl(character) || char.IsWhiteSpace(character)))
        {
            throw new FormatException("Invalid host key algorithm.");
        }

        return algorithm;
    }

    public static HostKeyRecord NormalizeRecord(HostKeyRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        var algorithm = NormalizeAlgorithm(record.Algorithm);
        var fingerprint = NormalizeFingerprint(record.Sha256Fingerprint);
        return new HostKeyRecord(algorithm, fingerprint);
    }
}
