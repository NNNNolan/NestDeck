using NestDeck.Core.Hosts;

namespace NestDeck.Core.Security;

public static class HostSecretReferences
{
    private const string SshPrefix = "ssh";
    private const string RdpPrefix = "rdp";
    private const string VncPrefix = "vnc";
    private const string LoginPurpose = "login";
    private const string KeyPassphrasePurpose = "key-passphrase";
    private const string GatewayPurpose = "gateway";
    private const string ProxyPurpose = "proxy";

    public static SecretReference CreateSshLogin(Guid hostId, Guid secretId) =>
        Create(SshPrefix, hostId, LoginPurpose, secretId);

    public static SecretReference CreateRdpLogin(Guid hostId, Guid secretId) =>
        Create(RdpPrefix, hostId, LoginPurpose, secretId);

    public static SecretReference CreateVncLogin(Guid hostId, Guid secretId) =>
        Create(VncPrefix, hostId, LoginPurpose, secretId);

    public static SecretReference CreateRdpGateway(Guid hostId, Guid secretId) =>
        Create(RdpPrefix, hostId, GatewayPurpose, secretId);

    public static SecretReference CreateSshPrivateKeyPassphrase(Guid hostId, Guid secretId) =>
        Create(SshPrefix, hostId, KeyPassphrasePurpose, secretId);

    public static SecretReference CreateSshProxy(Guid hostId, Guid secretId) =>
        Create(SshPrefix, hostId, ProxyPurpose, secretId);

    public static bool TryGetSshProxy(Guid hostId, string? value, out SecretReference reference) =>
        TryGet(hostId, SshPrefix, ProxyPurpose, value, out reference);

    public static bool TryGetLogin(HostProfile host, out SecretReference reference)
    {
        reference = default;
        return host.Protocol switch
        {
            ConnectionProtocol.Ssh when host.SshOptions?.AuthenticationMethod == SshAuthenticationMethod.PrivateKey =>
                TryGetSshPrivateKeyPassphrase(host.Id, host.SshOptions.PrivateKeyPassphraseReference, out reference),
            ConnectionProtocol.Ssh when host.SshOptions?.AuthenticationMethod is null or SshAuthenticationMethod.Password =>
                TryGetSshLogin(host.Id, host.CredentialReference, out reference),
            ConnectionProtocol.Rdp => TryGetRdpLogin(host.Id, host.CredentialReference, out reference),
            ConnectionProtocol.Vnc => TryGetVncLogin(host.Id, host.CredentialReference, out reference),
            _ => false
        };
    }

    public static bool TryGetSshLogin(
        Guid hostId,
        string? value,
        out SecretReference reference) =>
        TryGet(hostId, SshPrefix, LoginPurpose, value, out reference);

    public static bool TryGetRdpLogin(
        Guid hostId,
        string? value,
        out SecretReference reference) =>
        TryGet(hostId, RdpPrefix, LoginPurpose, value, out reference);

    public static bool TryGetVncLogin(
        Guid hostId,
        string? value,
        out SecretReference reference) =>
        TryGet(hostId, VncPrefix, LoginPurpose, value, out reference);

    public static bool TryGetRdpGateway(
        Guid hostId,
        string? value,
        out SecretReference reference) =>
        TryGet(hostId, RdpPrefix, GatewayPurpose, value, out reference);

    public static bool TryGetSshPrivateKeyPassphrase(
        Guid hostId,
        string? value,
        out SecretReference reference) =>
        TryGet(hostId, SshPrefix, KeyPassphrasePurpose, value, out reference);

    public static bool IsSshSecretReference(string? value) =>
        TryParse(value, out var prefix, out _, out _) &&
        string.Equals(prefix, SshPrefix, StringComparison.Ordinal);

    public static bool IsHostSecretReference(string? value) =>
        TryParse(value, out _, out _, out _);

    private static SecretReference Create(
        string prefix,
        Guid hostId,
        string purpose,
        Guid secretId)
    {
        if (hostId == Guid.Empty)
        {
            throw new ArgumentException("Host id is required.", nameof(hostId));
        }

        if (secretId == Guid.Empty)
        {
            throw new ArgumentException("Secret id is required.", nameof(secretId));
        }

        return new SecretReference($"{prefix}/{hostId:N}/{purpose}/{secretId:N}");
    }

    private static bool TryGet(
        Guid hostId,
        string prefix,
        string purpose,
        string? value,
        out SecretReference reference)
    {
        reference = default;
        if (hostId == Guid.Empty ||
            !TryParse(value, out var parsedPrefix, out var parsedHostId, out var parsedPurpose) ||
            !string.Equals(parsedPrefix, prefix, StringComparison.Ordinal) ||
            parsedHostId != hostId ||
            !string.Equals(parsedPurpose, purpose, StringComparison.Ordinal))
        {
            return false;
        }

        reference = new SecretReference(value!);
        return true;
    }

    private static bool TryParse(
        string? value,
        out string prefix,
        out Guid hostId,
        out string purpose)
    {
        prefix = string.Empty;
        hostId = Guid.Empty;
        purpose = string.Empty;
        if (string.IsNullOrWhiteSpace(value) || value.Any(char.IsControl))
        {
            return false;
        }

        var parts = value.Split('/');
        if (parts.Length != 4 ||
            (!string.Equals(parts[0], SshPrefix, StringComparison.Ordinal) &&
             !string.Equals(parts[0], RdpPrefix, StringComparison.Ordinal) &&
             !string.Equals(parts[0], VncPrefix, StringComparison.Ordinal)) ||
            !Guid.TryParseExact(parts[1], "N", out hostId) ||
            hostId == Guid.Empty ||
            !string.Equals(parts[1], hostId.ToString("N"), StringComparison.Ordinal) ||
            !Guid.TryParseExact(parts[3], "N", out var secretId) ||
            secretId == Guid.Empty ||
            !string.Equals(parts[3], secretId.ToString("N"), StringComparison.Ordinal))
        {
            return false;
        }

        if (string.Equals(parts[0], RdpPrefix, StringComparison.Ordinal) &&
            !string.Equals(parts[2], LoginPurpose, StringComparison.Ordinal) &&
            !string.Equals(parts[2], GatewayPurpose, StringComparison.Ordinal))
        {
            return false;
        }

        if (string.Equals(parts[0], VncPrefix, StringComparison.Ordinal) &&
            !string.Equals(parts[2], LoginPurpose, StringComparison.Ordinal))
        {
            return false;
        }

        if (string.Equals(parts[0], SshPrefix, StringComparison.Ordinal) &&
            !string.Equals(parts[2], LoginPurpose, StringComparison.Ordinal) &&
            !string.Equals(parts[2], ProxyPurpose, StringComparison.Ordinal) &&
            !string.Equals(parts[2], KeyPassphrasePurpose, StringComparison.Ordinal))
        {
            return false;
        }

        prefix = parts[0];
        purpose = parts[2];
        return true;
    }
}
