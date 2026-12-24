using NestDeck.Core.Connections;

namespace NestDeck.Core.Hosts;

public static class HostIdentityComparer
{
    public static StringComparer SerialPortComparer { get; } = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    public static bool AreSameEndpoint(HostProfile left, HostProfile right)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);

        return AreSameTarget(left, right) &&
               AreSameRoute(left, right) &&
               AreSameDefaultEntry(left, right);
    }

    internal static bool AreSameTarget(HostProfile left, HostProfile right)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);

        if (left.Protocol != right.Protocol)
        {
            return false;
        }

        if (!HostProfileRules.UsesNetworkEndpoint(left.Protocol))
        {
            return SerialPortComparer.Equals(left.Address.Trim(), right.Address.Trim()) &&
                   left.Port == right.Port;
        }

        var leftEndpoint = NetworkEndpoint.Create(left.Address, left.Port);
        var rightEndpoint = NetworkEndpoint.Create(right.Address, right.Port);
        if (leftEndpoint.Host != rightEndpoint.Host || leftEndpoint.Port != rightEndpoint.Port)
        {
            return false;
        }

        if (left.Protocol != ConnectionProtocol.Telnet &&
            !string.Equals(left.Username.Trim(), right.Username.Trim(), StringComparison.Ordinal))
        {
            return false;
        }

        return left.Protocol != ConnectionProtocol.Rdp ||
               string.Equals(
                   NormalizeOptionalValue(left.RdpOptions?.Domain),
                   NormalizeOptionalValue(right.RdpOptions?.Domain),
                   StringComparison.OrdinalIgnoreCase);
    }

    internal static bool AreSameRoute(HostProfile left, HostProfile right)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);

        if (left.Protocol != right.Protocol)
        {
            return false;
        }

        return left.Protocol switch
        {
            ConnectionProtocol.Ssh => left.SshOptions?.JumpHostId == right.SshOptions?.JumpHostId &&
                                      left.SshOptions?.Proxy == right.SshOptions?.Proxy,
            ConnectionProtocol.Telnet => true,
            ConnectionProtocol.Serial or ConnectionProtocol.Local => true,
            ConnectionProtocol.Vnc => true,
            ConnectionProtocol.Rdp => AreSameRdpRoute(
                left.RdpOptions ?? new RdpOptions(),
                right.RdpOptions ?? new RdpOptions()),
            _ => throw new ArgumentOutOfRangeException(nameof(left), left.Protocol, "Unsupported connection protocol.")
        };
    }

    private static bool AreSameDefaultEntry(HostProfile left, HostProfile right)
    {
        return left.Protocol != ConnectionProtocol.Ssh ||
               (left.SshOptions ?? new SshOptions()).DefaultEntry ==
               (right.SshOptions ?? new SshOptions()).DefaultEntry;
    }

    private static bool AreSameRdpRoute(RdpOptions left, RdpOptions right)
    {
        if (left.GatewayMode != right.GatewayMode)
        {
            return false;
        }

        if (left.GatewayMode == RdpGatewayMode.Direct)
        {
            return true;
        }

        var leftGateway = NetworkEndpoint.Create(left.GatewayHost, left.GatewayPort ?? 443);
        var rightGateway = NetworkEndpoint.Create(right.GatewayHost, right.GatewayPort ?? 443);
        return leftGateway.Host == rightGateway.Host &&
               leftGateway.Port == rightGateway.Port &&
               string.Equals(
                   left.GatewayUsername.Trim(),
                   right.GatewayUsername.Trim(),
                   StringComparison.Ordinal);
    }

    private static string NormalizeOptionalValue(string? value)
    {
        return value?.Trim() ?? string.Empty;
    }
}
