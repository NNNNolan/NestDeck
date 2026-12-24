using System.Net;
using System.Text;
using NestDeck.Core.Connections;

namespace NestDeck.Core.Hosts;

public enum SshProxyKind
{
    None,
    Socks5,
    HttpConnect
}

public sealed record SshProxyOptions(SshProxyKind Kind, string Host, int Port, string Username = "")
{
    public SshProxyOptions Normalize()
    {
        var username = Username?.Trim() ?? string.Empty;
        if (Kind is not (SshProxyKind.Socks5 or SshProxyKind.HttpConnect) ||
            username.Any(char.IsControl) || Encoding.UTF8.GetByteCount(username) > 255 ||
            (Kind == SshProxyKind.HttpConnect && username.Contains(':')))
        {
            throw new ArgumentException("Invalid SSH proxy type or username.");
        }

        return this with { Host = NetworkEndpoint.Create(Host, Port).Host, Username = username };
    }
}

public enum SshTunnelKind
{
    Local = 1,
    Remote,
    Dynamic
}

public sealed record SshTunnel(
    SshTunnelKind Kind,
    string BindAddress,
    int BindPort,
    string TargetHost = "",
    int TargetPort = 0,
    bool AutoStart = false,
    string Name = "")
{
    public const int MaxNameLength = 200;

    public SshTunnel Normalize()
    {
        var name = Name?.Trim() ?? string.Empty;
        if (name.Length > MaxNameLength || name.Any(char.IsControl))
        {
            throw new ArgumentException("Invalid SSH tunnel name.", nameof(Name));
        }

        var bind = NetworkEndpoint.Create(BindAddress, BindPort);
        if (!Enum.IsDefined(Kind) || !IPAddress.TryParse(bind.Host, out var address))
        {
            throw new ArgumentException("The listener requires an IP address and a valid tunnel type.");
        }

        var target = Kind == SshTunnelKind.Dynamic ? null : NetworkEndpoint.Create(TargetHost, TargetPort);
        return this with
        {
            Name = name,
            BindAddress = address.ToString(),
            TargetHost = target?.Host ?? string.Empty,
            TargetPort = target?.Port ?? 0
        };
    }

    public bool UsesSameListener(SshTunnel other) =>
        (Kind == SshTunnelKind.Remote) == (other.Kind == SshTunnelKind.Remote) &&
        BindAddress == other.BindAddress && BindPort == other.BindPort;
}
