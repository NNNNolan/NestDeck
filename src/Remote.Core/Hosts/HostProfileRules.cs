using Remote.Core.Connections;

namespace Remote.Core.Hosts;

public static class HostProfileRules
{
    private const int MaxPrivateKeyPassphraseReferenceLength = 4096;

    public static int GetDefaultPort(ConnectionProtocol protocol)
    {
        return protocol switch
        {
            ConnectionProtocol.Ssh => 22,
            ConnectionProtocol.Rdp => 3389,
            _ => throw new ArgumentOutOfRangeException(nameof(protocol), protocol, "Unsupported connection protocol.")
        };
    }

    public static string FormatEndpoint(HostProfile host)
    {
        ArgumentNullException.ThrowIfNull(host);
        var address = host.Address.Contains(':') && !host.Address.StartsWith('[')
            ? $"[{host.Address}]"
            : host.Address;
        var endpoint = string.IsNullOrWhiteSpace(host.Username) ? address : $"{host.Username}@{address}";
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
        var username = NormalizeRequiredText(host.Username, 256, "username", errors);
        var groupPath = NormalizeGroupPath(host.GroupPath, errors);
        var tags = NormalizeTags(host.Tags, errors);
        var notes = host.Notes ?? string.Empty;
        var credentialReference = NormalizeOptionalReference(host.CredentialReference);
        var privateKeyReference = NormalizeOptionalReference(host.PrivateKeyReference);
        var sshOptions = NormalizeSshOptions(host.SshOptions, errors);
        var rdpOptions = NormalizeRdpOptions(host.RdpOptions, errors);

        if (host.Id == Guid.Empty)
        {
            errors.Add(new HostValidationError("id", "required"));
        }

        var protocolDefined = Enum.IsDefined(host.Protocol);
        if (!protocolDefined)
        {
            errors.Add(new HostValidationError("protocol", "unsupported"));
        }

        if (!Enum.IsDefined(host.CredentialStrategy))
        {
            errors.Add(new HostValidationError("credentialStrategy", "unsupported"));
        }

        var portValid = host.Port is >= 1 and <= 65535;
        if (!portValid)
        {
            errors.Add(new HostValidationError("port", "out-of-range"));
        }

        if (host.Revision < 0)
        {
            errors.Add(new HostValidationError("revision", "negative"));
        }

        var addressInvalid = address.Length > 0 &&
            (address.Any(char.IsWhiteSpace) ||
             address.Any(char.IsControl) ||
             address.Contains('/') ||
             address.Contains('\\') ||
             address.Contains("://", StringComparison.Ordinal));
        if (addressInvalid)
        {
            errors.Add(new HostValidationError("address", "invalid"));
        }

        if (!addressInvalid && address.Length > 0 && portValid && protocolDefined)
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
            else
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
            CredentialStrategy = host.CredentialStrategy,
            CredentialReference = credentialReference,
            PrivateKeyReference = privateKeyReference,
            SshOptions = sshOptions,
            RdpOptions = rdpOptions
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
                }
            };
        }

        if (existing.Protocol == ConnectionProtocol.Ssh)
        {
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

        var result = HostIdentityComparer.AreSameTarget(existing, proposed)
            ? proposed
            : proposed with
            {
                CredentialReference = KeepNewReference(
                    existing.CredentialReference,
                    proposed.CredentialReference)
            };
        if (!HostIdentityComparer.AreSameRoute(existing, proposed))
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
        SshOptions? options,
        List<HostValidationError> errors)
    {
        var value = options ?? new SshOptions();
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

        return value with
        {
            PrivateKeyPassphraseReference = passphraseReference,
            SftpStartupPath = startupPath
        };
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
