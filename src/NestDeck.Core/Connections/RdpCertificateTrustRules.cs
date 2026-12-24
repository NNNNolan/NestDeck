namespace NestDeck.Core.Connections;

public static class RdpCertificateTrustRules
{
    public static string NormalizeFingerprint(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        var fingerprint = value.Trim();
        string hex;
        if (fingerprint.Length == 64 && fingerprint.All(char.IsAsciiHexDigit))
        {
            hex = fingerprint;
        }
        else
        {
            var bytes = fingerprint.Split(':');
            if (bytes.Length != 32 || bytes.Any(part => part.Length != 2 || !part.All(char.IsAsciiHexDigit)))
            {
                throw new FormatException("Invalid SHA-256 RDP certificate fingerprint.");
            }

            hex = string.Concat(bytes);
        }

        var canonical = hex.ToUpperInvariant();
        return string.Join(':', Enumerable.Range(0, 32).Select(index => canonical.Substring(index * 2, 2)));
    }

    public static void ValidateTarget(RdpCertificateTarget target)
    {
        if (target is not (RdpCertificateTarget.Desktop or RdpCertificateTarget.Gateway))
        {
            throw new ArgumentOutOfRangeException(nameof(target), target, "Unsupported RDP certificate target.");
        }
    }
}
