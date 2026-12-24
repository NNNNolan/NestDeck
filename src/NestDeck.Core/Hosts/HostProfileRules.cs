using NestDeck.Core.Connections;
using NestDeck.Core.Security;

namespace NestDeck.Core.Hosts;

public static class HostProfileRules
{
    public const int MaxTelnetTerminalTypeLength = 40;

    private const int MaxPrivateKeyPassphraseReferenceLength = 4096;
    private const int MaxSerialBaudRate = 4_000_000;

    public static int GetDefaultPort(ConnectionProtocol protocol)
    {
        return protocol switch
        {
            ConnectionProtocol.Ssh => 22,
            ConnectionProtocol.Rdp => 3389,
            ConnectionProtocol.Telnet => 23,
            ConnectionProtocol.Serial or ConnectionProtocol.Local => 1,
            ConnectionProtocol.Vnc => 5900,
            _ => throw new ArgumentOutOfRangeException(nameof(protocol), protocol, "Unsupported connection protocol.")
        };
    }

    public static bool UsesNetworkEndpoint(ConnectionProtocol protocol) =>
        protocol is not (ConnectionProtocol.Serial or ConnectionProtocol.Local);

    public static string FormatEndpoint(HostProfile host)
    {
        ArgumentNullException.ThrowIfNull(host);
        if (!UsesNetworkEndpoint(host.Protocol))
        {
            return host.Address;
        }

        var address = host.Address.Contains(':') && !host.Address.StartsWith('[')
            ? $"[{host.Address}]"
            : host.Address;
        var endpoint = host.Protocol == ConnectionProtocol.Telnet || string.IsNullOrWhiteSpace(host.Username)
            ? address
            : $"{host.Username}@{address}";
        return host.Port == 0 || host.Port == GetDefaultPort(host.Protocol)
            ? endpoint
            : $"{endpoint}:{host.Port}";
    }

    public static HostProfile NormalizeOrThrow(HostProfile host)
    {
        ArgumentNullException.ThrowIfNull(host);

        var errors = new List<HostValidationError>();
        var name = NormalizeRequiredText(host.Name, 200, "name", errors);
        var address = NormalizeRequiredText(host.Address, 255, "address", errors);
        var protocolDefined = Enum.IsDefined(host.Protocol);
        if (!protocolDefined)
        {
            errors.Add(new HostValidationError("protocol", "unsupported"));
        }

        var username = host.Protocol switch
        {
            ConnectionProtocol.Ssh or ConnectionProtocol.Rdp =>
                NormalizeRequiredText(host.Username, 256, "username", errors),
            ConnectionProtocol.Vnc when host.VncOptions?.Security != VncSecurityMode.None =>
                NormalizeOptionalText(host.Username, 256, "username", errors),
            _ => string.Empty
        };
        var groupPath = NormalizeGroupPath(host.GroupPath, errors);
        var tags = NormalizeTags(host.Tags, errors);
        var notes = host.Notes ?? string.Empty;
        var credentialReference = NormalizeOptionalReference(host.CredentialReference);
        var privateKeyReference = NormalizeOptionalReference(host.PrivateKeyReference);
        var sshOptions = NormalizeSshOptions(host, errors);
        var rdpOptions = NormalizeRdpOptions(host.RdpOptions, errors);
        var telnetOptions = NormalizeTelnetOptions(host, errors);
        var serialOptions = NormalizeSerialOptions(host.SerialOptions, errors);
        var vncOptions = NormalizeVncOptions(host.VncOptions, errors);

        if (host.Id == Guid.Empty)
        {
            errors.Add(new HostValidationError("id", "required"));
        }

        if (!Enum.IsDefined(host.CredentialStrategy))
        {
            errors.Add(new HostValidationError("credentialStrategy", "unsupported"));
        }

        var networkEndpoint = UsesNetworkEndpoint(host.Protocol);
        var portValid = networkEndpoint
            ? host.Port is >= 1 and <= 65535
            : host.Port == GetDefaultPort(host.Protocol);
        if (!portValid)
        {
            errors.Add(new HostValidationError("port", "out-of-range"));
        }

        if (host.Revision < 0)
        {
            errors.Add(new HostValidationError("revision", "negative"));
        }

        var addressInvalid = address.Length > 0 &&
            (!networkEndpoint
                ? address.Any(char.IsControl) ||
                  address.Contains("://", StringComparison.Ordinal)
                : address.Any(char.IsWhiteSpace) ||
                  address.Any(char.IsControl) ||
                  address.Contains('/') ||
                  address.Contains('\\') ||
                  address.Contains("://", StringComparison.Ordinal));
        if (addressInvalid)
        {
            errors.Add(new HostValidationError("address", "invalid"));
        }

        if (!addressInvalid &&
            address.Length > 0 &&
            portValid &&
            protocolDefined &&
            networkEndpoint)
        {
            try
            {
                address = NetworkEndpoint.Create(address, host.Port).Host;
            }
            catch (ArgumentException)
            {
                errors.Add(new HostValidationError("address", "invalid"));
            }
        }

        var credentialStrategy = host.CredentialStrategy;
        if (protocolDefined)
        {
            if (host.Protocol == ConnectionProtocol.Ssh)
            {
                rdpOptions = rdpOptions with { GatewayCredentialReference = null };
                if (sshOptions.AuthenticationMethod == SshAuthenticationMethod.Password)
                {
                    sshOptions = sshOptions with { PrivateKeyPassphraseReference = null };
                    privateKeyReference = null;
                }
                else if (sshOptions.AuthenticationMethod == SshAuthenticationMethod.PrivateKey)
                {
                    credentialReference = null;
                }

                if (host.CredentialStrategy == CredentialStrategy.StoredReference &&
                    sshOptions.AuthenticationMethod == SshAuthenticationMethod.Password &&
                    credentialReference is null)
                {
                    errors.Add(new HostValidationError("credentialReference", "required-for-stored-strategy"));
                }
                else if (host.CredentialStrategy == CredentialStrategy.StoredReference &&
                         sshOptions.AuthenticationMethod == SshAuthenticationMethod.PrivateKey &&
                         privateKeyReference is null)
                {
                    errors.Add(new HostValidationError("privateKeyReference", "required-for-stored-strategy"));
                }
            }
            else if (host.Protocol == ConnectionProtocol.Rdp)
            {
                privateKeyReference = null;
                sshOptions = sshOptions with { PrivateKeyPassphraseReference = null };
                if (rdpOptions.GatewayMode == RdpGatewayMode.Direct)
                {
                    rdpOptions = rdpOptions with { GatewayCredentialReference = null };
                }

                if (host.CredentialStrategy == CredentialStrategy.StoredReference &&
                    credentialReference is null)
                {
                    errors.Add(new HostValidationError("credentialReference", "required-for-stored-strategy"));
                }
            }
            else if (host.Protocol == ConnectionProtocol.Vnc && vncOptions.Security != VncSecurityMode.None)
            {
                privateKeyReference = null;
                sshOptions = sshOptions with { PrivateKeyPassphraseReference = null };
                rdpOptions = rdpOptions with { GatewayCredentialReference = null };
                if (host.CredentialStrategy == CredentialStrategy.StoredReference &&
                    credentialReference is null)
                {
                    errors.Add(new HostValidationError("credentialReference", "required-for-stored-strategy"));
                }
            }
            else
            {
                credentialStrategy = CredentialStrategy.AskEveryTime;
                credentialReference = null;
                privateKeyReference = null;
                sshOptions = sshOptions with { PrivateKeyPassphraseReference = null };
                rdpOptions = rdpOptions with { GatewayCredentialReference = null };
            }
        }

        if (errors.Count > 0)
        {
            throw new HostValidationException(errors);
        }

        return host with
        {
            Name = name,
            Address = address,
            Username = username,
            GroupPath = groupPath,
            Tags = tags,
            Notes = notes,
            LastConnectedUtc = host.LastConnectedUtc?.ToUniversalTime(),
            CredentialStrategy = credentialStrategy,
            CredentialReference = credentialReference,
            PrivateKeyReference = privateKeyReference,
            SshOptions = sshOptions,
            RdpOptions = rdpOptions,
            TelnetOptions = telnetOptions,
            SerialOptions = serialOptions,
            VncOptions = vncOptions
        };
    }

    public static HostProfile ReconcileCredentialReferences(HostProfile existing, HostProfile proposed)
    {
        ArgumentNullException.ThrowIfNull(existing);
        ArgumentNullException.ThrowIfNull(proposed);

        if (existing.Protocol != proposed.Protocol)
        {
            return proposed with
            {
                CredentialReference = KeepNewReference(
                    existing.CredentialReference,
                    proposed.CredentialReference),
                PrivateKeyReference = KeepNewReference(
                    existing.PrivateKeyReference,
                    proposed.PrivateKeyReference),
                SshOptions = (proposed.SshOptions ?? new SshOptions()) with
                {
                    PrivateKeyPassphraseReference = KeepNewReference(
                        existing.SshOptions?.PrivateKeyPassphraseReference,
                        proposed.SshOptions?.PrivateKeyPassphraseReference)
                },
                RdpOptions = (proposed.RdpOptions ?? new RdpOptions()) with
                {
                    GatewayCredentialReference = KeepNewReference(
                        existing.RdpOptions?.GatewayCredentialReference,
                        proposed.RdpOptions?.GatewayCredentialReference)
                },
                VncOptions = (proposed.VncOptions ?? new VncOptions()) with
                {
                    CertificateSha256 = null
                }
            };
        }

        if (existing.Protocol == ConnectionProtocol.Ssh)
        {
            if (proposed.SshOptions?.Proxy is not null && existing.SshOptions?.Proxy != proposed.SshOptions.Proxy)
            {
                proposed = proposed with
                {
                    SshOptions = proposed.SshOptions with
                    {
                        ProxyCredentialReference = KeepNewReference(
                            existing.SshOptions?.ProxyCredentialReference,
                            proposed.SshOptions.ProxyCredentialReference)
                    }
                };
            }

            return HostIdentityComparer.AreSameTarget(existing, proposed)
                ? proposed
                : proposed with
                {
                    CredentialReference = KeepNewReference(
                        existing.CredentialReference,
                        proposed.CredentialReference),
                    PrivateKeyReference = KeepNewReference(
                        existing.PrivateKeyReference,
                        proposed.PrivateKeyReference),
                    SshOptions = (proposed.SshOptions ?? new SshOptions()) with
                    {
                        PrivateKeyPassphraseReference = KeepNewReference(
                            existing.SshOptions?.PrivateKeyPassphraseReference,
                            proposed.SshOptions?.PrivateKeyPassphraseReference)
                    }
                };
        }

        if (existing.Protocol is ConnectionProtocol.Telnet or ConnectionProtocol.Serial or ConnectionProtocol.Local)
        {
            return proposed with
            {
                CredentialStrategy = CredentialStrategy.AskEveryTime,
                CredentialReference = null,
                PrivateKeyReference = null
            };
        }

        var result = HostIdentityComparer.AreSameTarget(existing, proposed)
            ? proposed
            : proposed with
            {
                CredentialReference = KeepNewReference(
                    existing.CredentialReference,
                    proposed.CredentialReference)
            };
        if (existing.Protocol == ConnectionProtocol.Vnc &&
            !HostIdentityComparer.AreSameTarget(existing, proposed))
        {
            result = result with
            {
                VncOptions = (result.VncOptions ?? new VncOptions()) with
                {
                    CertificateSha256 = null
                }
            };
        }
        if (existing.Protocol == ConnectionProtocol.Rdp &&
            !HostIdentityComparer.AreSameRoute(existing, proposed))
        {
            result = result with
            {
                RdpOptions = (result.RdpOptions ?? new RdpOptions()) with
                {
                    GatewayCredentialReference = KeepNewReference(
                        existing.RdpOptions?.GatewayCredentialReference,
                        proposed.RdpOptions?.GatewayCredentialReference)
                }
            };
        }

        return result;
    }

    public static string ParentGroup(string path)
    {
        var separator = path.LastIndexOf('/');
        return separator < 0 ? string.Empty : path[..separator];
    }

    public static string NormalizeGroupPath(string? groupPath)
    {
        var errors = new List<HostValidationError>();
        var normalized = NormalizeGroupPath(groupPath, errors);
        if (errors.Count > 0)
        {
            throw new HostValidationException(errors);
        }

        return normalized;
    }

    public static string NormalizeGroupName(string? groupName)
    {
        var normalized = groupName?.Trim() ?? string.Empty;
        if (normalized.Length == 0)
        {
            throw new HostValidationException(
                [new HostValidationError("groupPath", "required")]);
        }

        if (normalized.Length > 512)
        {
            throw new HostValidationException(
                [new HostValidationError("groupPath", "too-long")]);
        }

        if (normalized.Contains('/') || normalized.Any(char.IsControl))
        {
            throw new HostValidationException(
                [new HostValidationError("groupPath", "invalid-character")]);
        }

        return normalized;
    }

    private static string NormalizeRequiredText(
        string? value,
        int maxLength,
        string field,
        List<HostValidationError> errors)
    {
        var normalized = value?.Trim() ?? string.Empty;
        if (normalized.Length == 0)
        {
            errors.Add(new HostValidationError(field, "required"));
        }
        else if (normalized.Length > maxLength)
        {
            errors.Add(new HostValidationError(field, "too-long"));
        }
        else if (normalized.Any(char.IsControl))
        {
            errors.Add(new HostValidationError(field, "invalid-character"));
        }

        return normalized;
    }

    private static string NormalizeGroupPath(string? value, List<HostValidationError> errors)
    {
        var normalized = value?.Trim() ?? string.Empty;
        if (normalized.Length == 0)
        {
            return string.Empty;
        }

        if (normalized.Any(char.IsControl) || normalized.Length > 512)
        {
            errors.Add(new HostValidationError("groupPath", normalized.Length > 512 ? "too-long" : "invalid-character"));
            return normalized;
        }

        var segments = normalized
            .Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return string.Join('/', segments);
    }

    private static IReadOnlyList<string> NormalizeTags(
        IReadOnlyList<string>? tags,
        List<HostValidationError> errors)
    {
        var normalized = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var tag in tags ?? Array.Empty<string>())
        {
            var value = tag?.Trim() ?? string.Empty;
            if (value.Length == 0)
            {
                continue;
            }

            if (value.Any(char.IsControl))
            {
                errors.Add(new HostValidationError("tags", "invalid-character"));
                continue;
            }

            if (seen.Add(value))
            {
                normalized.Add(value);
            }
        }

        return Array.AsReadOnly(normalized.ToArray());
    }

    private static SshOptions NormalizeSshOptions(
        HostProfile host,
        List<HostValidationError> errors)
    {
        var value = host.SshOptions ?? new SshOptions();
        if (!Enum.IsDefined(value.AuthenticationMethod))
        {
            errors.Add(new HostValidationError("sshAuthenticationMethod", "unsupported"));
        }

        if (!Enum.IsDefined(value.DefaultEntry))
        {
            errors.Add(new HostValidationError("sshDefaultEntry", "unsupported"));
        }

        var startupPath = value.SftpStartupPath ?? string.Empty;
        if (startupPath.Length > 4096)
        {
            errors.Add(new HostValidationError("sftpStartupPath", "too-long"));
        }
        else if (startupPath.Any(char.IsControl))
        {
            errors.Add(new HostValidationError("sftpStartupPath", "invalid-character"));
        }

        var passphraseReference = value.AuthenticationMethod == SshAuthenticationMethod.PrivateKey
            ? NormalizeOptionalReference(value.PrivateKeyPassphraseReference)
            : null;
        if (passphraseReference is { Length: > MaxPrivateKeyPassphraseReferenceLength })
        {
            errors.Add(new HostValidationError(
                "sshPrivateKeyPassphraseReference",
                "too-long"));
        }
        else if (passphraseReference?.Any(char.IsControl) == true)
        {
            errors.Add(new HostValidationError(
                "sshPrivateKeyPassphraseReference",
                "invalid-character"));
        }

        value = value with
        {
            PrivateKeyPassphraseReference = passphraseReference,
            SftpStartupPath = startupPath
        };
        if (host.Protocol != ConnectionProtocol.Ssh)
        {
            return value with { JumpHostId = null, Proxy = null, ProxyCredentialReference = null, Tunnels = [] };
        }

        if (value.JumpHostId is { } id && (id == Guid.Empty || id == host.Id))
        {
            errors.Add(new HostValidationError("sshJumpHost", "invalid"));
        }

        try
        {
            value = value with { Proxy = value.Proxy?.Normalize() };
            if (value.Proxy is not { Username.Length: > 0 })
            {
                value = value with { ProxyCredentialReference = null };
            }
            else if (value.ProxyCredentialReference is not null &&
                     !HostSecretReferences.TryGetSshProxy(host.Id, value.ProxyCredentialReference, out _))
            {
                errors.Add(new HostValidationError("sshProxyPassword", "invalid"));
            }
        }
        catch (ArgumentException)
        {
            errors.Add(new HostValidationError("sshProxy", "invalid"));
        }

        var tunnels = new List<SshTunnel>(value.Tunnels.Count);
        foreach (var tunnel in value.Tunnels)
        {
            try
            {
                ArgumentNullException.ThrowIfNull(tunnel);
                var normalized = tunnel.Normalize();
                if (tunnels.Any(normalized.UsesSameListener))
                {
                    errors.Add(new HostValidationError("sshTunnel", "duplicate"));
                }

                tunnels.Add(normalized);
            }
            catch (ArgumentException)
            {
                errors.Add(new HostValidationError("sshTunnel", "invalid"));
            }
        }

        return value with { Tunnels = tunnels.AsReadOnly() };
    }

    private static RdpOptions NormalizeRdpOptions(
        RdpOptions? options,
        List<HostValidationError> errors)
    {
        var value = options ?? new RdpOptions();
        var domain = NormalizeOptionalText(value.Domain, 255, "rdpDomain", errors);
        var gatewayHost = NormalizeOptionalText(value.GatewayHost, 255, "rdpGatewayHost", errors);
        var gatewayUsername = NormalizeOptionalText(value.GatewayUsername, 256, "rdpGatewayUsername", errors);
        var gatewayCredentialReference = NormalizeOptionalReference(value.GatewayCredentialReference);

        if (!Enum.IsDefined(value.GatewayMode))
        {
            errors.Add(new HostValidationError("rdpGatewayMode", "unsupported"));
        }

        var gatewayPortValid = !value.GatewayPort.HasValue ||
                               value.GatewayPort.Value is >= 1 and <= 65535;
        if (!gatewayPortValid)
        {
            errors.Add(new HostValidationError("rdpGatewayPort", "out-of-range"));
        }

        if (value.GatewayMode == RdpGatewayMode.Required)
        {
            if (gatewayHost.Length == 0)
            {
                errors.Add(new HostValidationError("rdpGatewayHost", "required"));
            }

            if (gatewayUsername.Length == 0)
            {
                errors.Add(new HostValidationError("rdpGatewayUsername", "required"));
            }
        }

        if (gatewayHost.Length > 0)
        {
            try
            {
                gatewayHost = NetworkEndpoint.Create(
                    gatewayHost,
                    gatewayPortValid && value.GatewayPort.HasValue ? value.GatewayPort.Value : 443).Host;
            }
            catch (ArgumentException)
            {
                errors.Add(new HostValidationError("rdpGatewayHost", "invalid"));
            }
        }

        var hasWidth = value.DesktopWidth.HasValue;
        var hasHeight = value.DesktopHeight.HasValue;
        if (hasWidth != hasHeight)
        {
            errors.Add(new HostValidationError("rdpDesktopSize", "incomplete"));
        }
        else if (hasWidth &&
                 (value.DesktopWidth is < 1 or > 16384 ||
                  value.DesktopHeight is < 1 or > 16384))
        {
            errors.Add(new HostValidationError("rdpDesktopSize", "out-of-range"));
        }

        return value with
        {
            Domain = domain,
            GatewayHost = gatewayHost,
            GatewayUsername = gatewayUsername,
            GatewayCredentialReference = gatewayCredentialReference
        };
    }

    private static TelnetOptions NormalizeTelnetOptions(
        HostProfile host,
        List<HostValidationError> errors)
    {
        var value = host.TelnetOptions ?? new TelnetOptions();
        var terminalType = value.TerminalType?.Trim() ?? string.Empty;
        if (terminalType.Length == 0)
        {
            terminalType = new TelnetOptions().TerminalType;
        }
        else if (host.Protocol == ConnectionProtocol.Telnet)
        {
            if (terminalType.Length > MaxTelnetTerminalTypeLength)
            {
                errors.Add(new HostValidationError("telnetTerminalType", "too-long"));
            }
            else if (terminalType.Any(static ch => ch is < ' ' or > '~'))
            {
                errors.Add(new HostValidationError("telnetTerminalType", "invalid-character"));
            }
        }

        if (!Enum.IsDefined(value.EnterMode))
        {
            errors.Add(new HostValidationError("telnetEnterMode", "unsupported"));
        }

        if (!Enum.IsDefined(value.LocalEcho))
        {
            errors.Add(new HostValidationError("telnetLocalEcho", "unsupported"));
        }

        return value with { TerminalType = terminalType };
    }

    private static SerialOptions NormalizeSerialOptions(
        SerialOptions? options,
        List<HostValidationError> errors)
    {
        var value = options ?? new SerialOptions();
        if (value.BaudRate is < 1 or > MaxSerialBaudRate)
        {
            errors.Add(new HostValidationError("serialBaudRate", "out-of-range"));
        }

        if (value.DataBits is < 5 or > 8)
        {
            errors.Add(new HostValidationError("serialDataBits", "out-of-range"));
        }

        if (!Enum.IsDefined(value.StopBits))
        {
            errors.Add(new HostValidationError("serialStopBits", "unsupported"));
        }

        if (!Enum.IsDefined(value.Parity))
        {
            errors.Add(new HostValidationError("serialParity", "unsupported"));
        }

        if (!Enum.IsDefined(value.FlowControl))
        {
            errors.Add(new HostValidationError("serialFlowControl", "unsupported"));
        }

        if (!Enum.IsDefined(value.EnterMode))
        {
            errors.Add(new HostValidationError("serialEnterMode", "unsupported"));
        }

        if (value.TxDelayPerByteMs is < 0 or > 1000)
        {
            errors.Add(new HostValidationError("serialTxDelayPerByte", "out-of-range"));
        }

        if (value.TxDelayPerLineMs is < 0 or > 1000)
        {
            errors.Add(new HostValidationError("serialTxDelayPerLine", "out-of-range"));
        }

        return value;
    }

    private static VncOptions NormalizeVncOptions(
        VncOptions? options,
        List<HostValidationError> errors)
    {
        var value = options ?? new VncOptions();
        if (!Enum.IsDefined(value.Security))
        {
            errors.Add(new HostValidationError("vncSecurity", "unsupported"));
        }

        if (!Enum.IsDefined(value.Encoding))
        {
            errors.Add(new HostValidationError("vncEncoding", "unsupported"));
        }

        if (value.CompressionLevel is < 0 or > 9)
        {
            errors.Add(new HostValidationError("vncCompressionLevel", "out-of-range"));
        }

        var pin = value.CertificateSha256?
            .Replace(":", string.Empty, StringComparison.Ordinal)
            .Trim()
            .ToUpperInvariant();
        if (string.IsNullOrEmpty(pin))
        {
            pin = null;
        }
        else if (pin.Length != 64 || !pin.All(char.IsAsciiHexDigit))
        {
            errors.Add(new HostValidationError("vncCertificatePin", "invalid"));
        }

        return value with { CertificateSha256 = pin };
    }

    private static string NormalizeOptionalText(
        string? value,
        int maxLength,
        string field,
        List<HostValidationError> errors)
    {
        var normalized = value?.Trim() ?? string.Empty;
        if (normalized.Length > maxLength)
        {
            errors.Add(new HostValidationError(field, "too-long"));
        }
        else if (normalized.Any(char.IsControl))
        {
            errors.Add(new HostValidationError(field, "invalid-character"));
        }

        return normalized;
    }

    private static string? NormalizeOptionalReference(string? value)
    {
        var normalized = value?.Trim();
        return string.IsNullOrEmpty(normalized) ? null : normalized;
    }

    private static string? KeepNewReference(string? existing, string? proposed)
    {
        return string.Equals(existing, proposed, StringComparison.Ordinal)
            ? null
            : proposed;
    }
}
