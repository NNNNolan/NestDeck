using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace NestDeck.Core.Connections;

public sealed record NetworkEndpoint
{
    private NetworkEndpoint(string host, int port)
    {
        Host = host;
        Port = port;
    }

    public string Host { get; }

    public int Port { get; }

    public string Authority => Host.Contains(':', StringComparison.Ordinal) ? $"[{Host}]:{Port}" : $"{Host}:{Port}";

    public static NetworkEndpoint Create(string host, int port)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(host);
        if (port is < 1 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(port), port, "Port must be between 1 and 65535.");
        }

        return new NetworkEndpoint(NormalizeHost(host), port);
    }

    public override string ToString() => Authority;

    private static string NormalizeHost(string value)
    {
        var host = value.Trim();
        if (host.Length >= 2 && host[0] == '[' && host[^1] == ']')
        {
            host = host[1..^1];
        }

        if (host.Length == 0)
        {
            throw new ArgumentException("Host is empty.", nameof(value));
        }

        if (host.Any(static character => char.IsControl(character) || char.IsWhiteSpace(character)))
        {
            throw new ArgumentException("Host contains whitespace or control characters.", nameof(value));
        }

        if (host.IndexOfAny(['/', '\\', '@', '?', '#']) >= 0)
        {
            throw new ArgumentException("Host must not contain a path, user information, query, or fragment.", nameof(value));
        }

        if (host.Contains(':', StringComparison.Ordinal))
        {
            if (!IPAddress.TryParse(host, out var address) || address.AddressFamily != AddressFamily.InterNetworkV6)
            {
                throw new ArgumentException("Invalid IPv6 address.", nameof(value));
            }

            return address.ToString();
        }

        if (TryParseDottedIPv4(host, out var ipv4))
        {
            return ipv4.ToString();
        }

        var normalized = host.EndsWith('.') ? host[..^1] : host;
        if (normalized.Length is 0 or > 253)
        {
            throw new ArgumentException("Invalid DNS host name length.", nameof(value));
        }

        var labels = normalized.Split('.');
        if (labels.Any(static label => label.Length is 0 or > 63))
        {
            throw new ArgumentException("Invalid DNS host name label.", nameof(value));
        }

        try
        {
            var ascii = new IdnMapping { UseStd3AsciiRules = true }.GetAscii(normalized);
            return ascii.ToLowerInvariant();
        }
        catch (ArgumentException exception)
        {
            throw new ArgumentException("Invalid DNS host name.", nameof(value), exception);
        }
    }

    private static bool TryParseDottedIPv4(string host, out IPAddress address)
    {
        address = IPAddress.None;
        var parts = host.Split('.');
        if (parts.Length != 4 || parts.Any(static part => part.Length == 0 || !part.All(char.IsAsciiDigit)))
        {
            return false;
        }

        if (!IPAddress.TryParse(host, out var parsed) || parsed is null || parsed.AddressFamily != AddressFamily.InterNetwork)
        {
            return false;
        }

        address = parsed;
        return true;
    }
}
