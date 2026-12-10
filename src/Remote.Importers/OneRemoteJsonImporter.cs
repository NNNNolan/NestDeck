using System.Text.Json;
using Remote.Core.Hosts;
using Remote.Core.Importing;
using Remote.Core.Security;

namespace Remote.Importers;

internal static class OneRemoteJsonImporter
{
    public static IReadOnlyList<ImportCandidate> Parse(string text, string sourceName, string path, string digest)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(text, new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = 64
            });
        }
        catch (JsonException exception)
        {
            throw new ImportFormatException(
                "one-remote-json-invalid",
                "1Remote 导出不是有效 JSON",
                new ImportSourceLocation(sourceName, exception.LineNumber is null ? null : (int)exception.LineNumber + 1));
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                throw new ImportFormatException(
                    "one-remote-array-required",
                    "1Remote 导出必须是 JSON 数组",
                    new ImportSourceLocation(sourceName, 1));
            }

            var candidates = new List<ImportCandidate>();
            var index = 0;
            foreach (var item in document.RootElement.EnumerateArray())
            {
                var candidate = ParseRecord(item, index, sourceName);
                var fields = GetMigratableFields(item, candidate);
                candidates.Add(candidate with
                {
                    CredentialSource = fields == ImportCredentialPresence.None ? null :
                        new OneRemoteCredentialSource(path, digest, index, fields)
                });
                index++;
            }

            return candidates;
        }
    }

    private static ImportCredentialPresence GetMigratableFields(JsonElement item, ImportCandidate candidate)
    {
        if (!candidate.CanSubmit)
        {
            return ImportCredentialPresence.None;
        }

        var fields = candidate.Credentials & ImportCredentialPresence.GatewayPassword;
        var promptOnConnect = TryGet(item, "AskPasswordWhenConnect", out var ask) &&
            ask.ValueKind == JsonValueKind.True;
        if (!promptOnConnect && (candidate.Host.Protocol == ConnectionProtocol.Rdp ||
            candidate.Host.SshOptions?.AuthenticationMethod == SshAuthenticationMethod.Password))
        {
            fields |= candidate.Credentials & ImportCredentialPresence.Password;
        }

        return fields;
    }

    internal static void ReadCredentials(
        JsonElement row, ImportCredentialPresence fields, Action<ImportCredentialPresence, SecretMaterial> accept)
    {
        if (fields.HasFlag(ImportCredentialPresence.Password))
        {
            using var secret = SecretMaterial.FromString(GetString(row, "Password"));
            accept(ImportCredentialPresence.Password, secret);
        }

        if (fields.HasFlag(ImportCredentialPresence.GatewayPassword))
        {
            using var secret = SecretMaterial.FromString(GetString(row, "GatewayPassword"));
            accept(ImportCredentialPresence.GatewayPassword, secret);
        }
    }

    private static ImportCandidate ParseRecord(JsonElement element, int index, string sourceName)
    {
        var sourceId = GetString(element, "Id");
        var location = new ImportSourceLocation(
            sourceName,
            null,
            string.IsNullOrWhiteSpace(sourceId) ? $"[{index}]" : sourceId);
        return ParseRecord(element, location);
    }

    internal static ImportCandidate ParseRecord(
        JsonElement element,
        ImportSourceLocation location,
        string? protocolOverride = null,
        string? classVersionOverride = null,
        bool encryptedSecrets = false)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return Blocked(location, "unsupported-record", "1Remote 记录不是对象");
        }

        var protocolName = protocolOverride ?? GetString(element, "Protocol");
        var classVersion = classVersionOverride ?? GetString(element, "ClassVersion");
        var supported = GetImportKind(protocolName, classVersion);

        if (supported == ImportKind.Unsupported)
        {
            var message = encryptedSecrets
                ? "不支持的 1Remote 类型或版本"
                : $"不支持的 1Remote 类型 {ProtocolForReport(protocolName)} {ProtocolForReport(classVersion)}";
            return Blocked(
                location,
                "unsupported-type",
                message);
        }

        var diagnostics = new List<ImportDiagnostic>();
        var pending = new List<string>();
        var ignored = new List<string>();
        var blocked = false;
        var credentials = ImportCredentialPresence.None;
        var protocol = supported == ImportKind.Rdp ? ConnectionProtocol.Rdp : ConnectionProtocol.Ssh;
        var port = HostProfileRules.GetDefaultPort(protocol);
        var portText = GetString(element, "Port");
        if (portText.Length > 0 &&
            (!int.TryParse(portText, out port) || port is < 1 or > 65535))
        {
            blocked = true;
            port = 0;
            diagnostics.Add(ImportCandidateFactory.Error(
                "port-invalid",
                "1Remote 端口值无效",
                location));
        }

        var address = GetString(element, "Address").Trim();
        var username = GetString(element, "UserName").Trim();
        var displayName = GetString(element, "DisplayName").Trim();
        var group = string.Join(
            "/",
            GetStringArray(element, "TreeNodes").Where(node => !string.IsNullOrWhiteSpace(node)));
        var tags = GetStringArray(element, "Tags");
        var notes = GetString(element, "Note");

        var privateKey = encryptedSecrets
            ? string.Empty
            : GetString(element, "PrivateKey").Trim();
        var privateKeyMarker =
            encryptedSecrets && GetString(element, "PrivateKeyPresent").Length > 0;
        var usePrivateKey = ReadOptionalBoolean(
            element,
            "UsePrivateKeyForConnect",
            diagnostics,
            location,
            "use-private-key-invalid",
            ref blocked);
        var askPassword = ReadBoolean(
            element,
            "AskPasswordWhenConnect",
            false,
            diagnostics,
            location,
            "ask-password-invalid",
            ref blocked);
        var openSftpRequested = ReadBoolean(
            element,
            "OpenSftpOnConnected",
            false,
            diagnostics,
            location,
            "open-sftp-invalid",
            ref blocked);

        var useKeyPath = supported switch
        {
            ImportKind.Sftp => privateKey.Length > 0 ||
                               privateKeyMarker ||
                               (encryptedSecrets && usePrivateKey == true),
            ImportKind.Ssh => usePrivateKey == true,
            _ => false
        };
        if (useKeyPath && privateKey.Length == 0)
        {
            pending.Add("privateKey");
            diagnostics.Add(ImportCandidateFactory.Warning(
                "private-key-required",
                "1Remote 记录要求密钥认证，但未提供密钥路径",
                location));
        }

        if (useKeyPath && privateKey.EndsWith(".ppk", StringComparison.OrdinalIgnoreCase))
        {
            privateKey = string.Empty;
            pending.Add("privateKey");
            diagnostics.Add(ImportCandidateFactory.Warning(
                "ppk-needs-conversion",
                "PPK 密钥需要重新选择受支持的密钥",
                location));
        }
        else if (!useKeyPath && privateKey.Length > 0)
        {
            privateKey = string.Empty;
            ignored.Add("PrivateKey");
            diagnostics.Add(ImportCandidateFactory.Warning(
                "private-key-unused",
                "1Remote 记录未启用密钥认证，残留密钥路径不会迁移",
                location));
        }

        var authenticationMethod = useKeyPath
            ? SshAuthenticationMethod.PrivateKey
            : SshAuthenticationMethod.Password;

        var passwordExists = HasText(element, "Password");
        if (passwordExists)
        {
            credentials |= ImportCredentialPresence.Password;
            if (authenticationMethod == SshAuthenticationMethod.Password)
            {
                pending.Add("credential");
                diagnostics.Add(ImportCandidateFactory.Warning(
                    "credential-migration-disabled",
                    "预览只标记凭据存在，默认不迁移密码",
                    location));
            }
            else
            {
                ignored.Add("Password");
                diagnostics.Add(ImportCandidateFactory.Warning(
                    "password-not-used",
                    "1Remote 记录使用密钥认证，残留密码不会迁移",
                    location));
            }
        }
        else if (authenticationMethod == SshAuthenticationMethod.Password && askPassword)
        {
            pending.Add("credential");
            diagnostics.Add(ImportCandidateFactory.Warning(
                "credential-required",
                "连接时需要输入密码",
                location));
        }

        var inheritedCredential = GetString(element, "InheritedCredentialName").Trim();
        if (inheritedCredential.Length > 0)
        {
            pending.Add("inheritedCredential");
            diagnostics.Add(ImportCandidateFactory.Error(
                "inherited-credential-unresolved",
                "继承的凭据名称需要在目标重新选择",
                location));
        }

        if (TryGet(element, "AlternateCredentials", out var alternateCredentials) &&
            alternateCredentials.ValueKind == JsonValueKind.Array &&
            alternateCredentials.GetArrayLength() > 0)
        {
            pending.Add("alternateCredentials");
            diagnostics.Add(ImportCandidateFactory.Error(
                "alternate-credentials-unresolved",
                "备用凭据需要在目标重新选择",
                location));
        }

        AddIgnoredCommand(element, "CommandBeforeConnected", ignored, diagnostics, location);
        AddIgnoredCommand(element, "CommandAfterDisconnected", ignored, diagnostics, location);

        var defaultEntry = supported == ImportKind.Sftp ? SshDefaultEntry.Sftp : SshDefaultEntry.Terminal;
        var openSftp = defaultEntry == SshDefaultEntry.Sftp ||
                       openSftpRequested;
        var startupPath = supported == ImportKind.Sftp ? GetString(element, "StartupPath") : string.Empty;
        var rdpOptions = new RdpOptions();
        if (supported == ImportKind.Rdp)
        {
            MapRdpOptions(
                element,
                ref rdpOptions,
                diagnostics,
                location,
                pending,
                ref credentials,
                ref blocked);
        }

        var host = new HostProfile
        {
            Name = displayName.Length > 0 ? displayName : address,
            Address = address,
            Port = port,
            Username = username,
            Protocol = protocol,
            GroupPath = NormalizeGroup(group),
            Tags = tags,
            Notes = notes,
            PrivateKeyReference = privateKey.Length > 0 ? privateKey : null,
            CredentialStrategy = CredentialStrategy.AskEveryTime,
            SshOptions = new SshOptions
            {
                AuthenticationMethod = authenticationMethod,
                OpenSftpOnConnected = openSftp,
                SftpStartupPath = startupPath,
                DefaultEntry = defaultEntry
            },
            RdpOptions = rdpOptions
        };

        return ImportCandidateFactory.Create(
            location,
            host,
            diagnostics,
            pending,
            ignored,
            credentials,
            blocked);
    }

    private static void MapRdpOptions(
        JsonElement element,
        ref RdpOptions options,
        ICollection<ImportDiagnostic> diagnostics,
        ImportSourceLocation location,
        ICollection<string> pending,
        ref ImportCredentialPresence credentials,
        ref bool blocked)
    {
        var gateway = ReadGatewayMode(element);
        if (gateway == RdpGatewayMapping.Auto)
        {
            blocked = true;
            diagnostics.Add(ImportCandidateFactory.Error(
                "gateway-auto-unsupported",
                "1Remote 自动检测网关策略无法等价迁移",
                location));
        }
        else if (gateway == RdpGatewayMapping.Unknown)
        {
            blocked = true;
            diagnostics.Add(ImportCandidateFactory.Error(
                "gateway-mode-unsupported",
                "1Remote 网关模式不受支持",
                location));
        }
        else if (gateway == RdpGatewayMapping.Required)
        {
            var gatewayHost = GetString(element, "GatewayHostName").Trim();
            var gatewayUsername = GetString(element, "GatewayUserName").Trim();
            var gatewayPort = ReadOptionalPort(
                element,
                "GatewayPort",
                diagnostics,
                location,
                ref blocked);
            options = options with
            {
                GatewayMode = RdpGatewayMode.Required,
                GatewayHost = gatewayHost,
                GatewayUsername = gatewayUsername,
                GatewayPort = gatewayPort
            };
            if (gatewayHost.Length == 0)
            {
                blocked = true;
                diagnostics.Add(ImportCandidateFactory.Error(
                    "gateway-host-missing",
                    "1Remote 网关模式要求网关地址",
                    location));
            }

            if (gatewayUsername.Length == 0)
            {
                blocked = true;
                diagnostics.Add(ImportCandidateFactory.Error(
                    "gateway-user-missing",
                    "1Remote 网关模式要求网关用户名",
                    location));
            }

            if (HasText(element, "GatewayPassword"))
            {
                credentials |= ImportCredentialPresence.GatewayPassword;
                pending.Add("gatewayCredential");
                diagnostics.Add(ImportCandidateFactory.Warning(
                    "gateway-credential-needs-binding",
                    "网关口令不会迁移，需要在目标重新绑定",
                    location));
            }
        }
        else if (gateway == RdpGatewayMapping.Direct)
        {
            var gatewayPort = ReadOptionalPort(
                element,
                "GatewayPort",
                diagnostics,
                location,
                ref blocked);
            options = options with
            {
                GatewayMode = RdpGatewayMode.Direct,
                GatewayPort = gatewayPort
            };
        }

        var logonMethod = ReadGatewayLogonMethod(element);
        if (logonMethod == RdpGatewayLogonMapping.SmartCard)
        {
            blocked = true;
            diagnostics.Add(ImportCandidateFactory.Error(
                "gateway-smartcard-unsupported",
                "RDP 网关智能卡认证尚未支持",
                location));
        }
        else if (logonMethod == RdpGatewayLogonMapping.Unknown)
        {
            blocked = true;
            diagnostics.Add(ImportCandidateFactory.Error(
                "gateway-logon-unsupported",
                "1Remote 网关登录方式不受支持",
                location));
        }

        var hasWidth = HasNonNullValue(element, "RdpWidth");
        var hasHeight = HasNonNullValue(element, "RdpHeight");
        var width = hasWidth
            ? ReadDimension(element, "RdpWidth", "rdp-width-invalid", diagnostics, location, ref blocked)
            : null;
        var height = hasHeight
            ? ReadDimension(element, "RdpHeight", "rdp-height-invalid", diagnostics, location, ref blocked)
            : null;
        if (hasWidth != hasHeight)
        {
            blocked = true;
            diagnostics.Add(ImportCandidateFactory.Error(
                "rdp-size-incomplete",
                "1Remote 桌面尺寸必须同时提供宽和高",
                location));
        }

        var clipboard = ReadBoolean(
            element,
            "EnableClipboard",
            true,
            diagnostics,
            location,
            "clipboard-invalid",
            ref blocked);
        options = options with
        {
            Domain = GetString(element, "Domain").Trim(),
            DesktopWidth = width,
            DesktopHeight = height,
            TextClipboardEnabled = clipboard
        };
    }

    private static RdpGatewayMapping ReadGatewayMode(JsonElement element)
    {
        if (!TryGet(element, "GatewayMode", out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return HasGatewayDependency(element)
                ? RdpGatewayMapping.Unknown
                : RdpGatewayMapping.Direct;
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number))
        {
            return number switch
            {
                0 => RdpGatewayMapping.Auto,
                1 => RdpGatewayMapping.Required,
                2 => RdpGatewayMapping.Direct,
                _ => RdpGatewayMapping.Unknown
            };
        }

        if (value.ValueKind == JsonValueKind.String)
        {
            var name = value.GetString();
            if (string.Equals(name, "AutomaticallyDetectGatewayServerSettings", StringComparison.OrdinalIgnoreCase))
            {
                return RdpGatewayMapping.Auto;
            }

            if (string.Equals(name, "UseTheseGatewayServerSettings", StringComparison.OrdinalIgnoreCase))
            {
                return RdpGatewayMapping.Required;
            }

            if (string.Equals(name, "DoNotUseGateway", StringComparison.OrdinalIgnoreCase))
            {
                return RdpGatewayMapping.Direct;
            }
        }

        return RdpGatewayMapping.Unknown;
    }

    private static RdpGatewayLogonMapping ReadGatewayLogonMethod(JsonElement element)
    {
        if (!TryGet(element, "GatewayLogonMethod", out var value) ||
            value.ValueKind == JsonValueKind.Null)
        {
            return RdpGatewayLogonMapping.Password;
        }

        if (value.ValueKind == JsonValueKind.Number &&
            value.TryGetInt32(out var number))
        {
            return number switch
            {
                0 => RdpGatewayLogonMapping.Password,
                1 => RdpGatewayLogonMapping.SmartCard,
                _ => RdpGatewayLogonMapping.Unknown
            };
        }

        if (value.ValueKind == JsonValueKind.String)
        {
            var name = value.GetString();
            if (string.Equals(name, "Password", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(name, "0", StringComparison.Ordinal))
            {
                return RdpGatewayLogonMapping.Password;
            }

            if (string.Equals(name, "SmartCard", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(name, "1", StringComparison.Ordinal))
            {
                return RdpGatewayLogonMapping.SmartCard;
            }
        }

        return RdpGatewayLogonMapping.Unknown;
    }

    private static bool HasGatewayDependency(JsonElement element)
    {
        return GetString(element, "GatewayHostName").Length > 0 ||
               GetString(element, "GatewayUserName").Length > 0 ||
               GetString(element, "GatewayPassword").Length > 0 ||
               HasNonNullValue(element, "GatewayPort") ||
               HasNonNullValue(element, "GatewayLogonMethod");
    }

    private static bool AddIgnoredCommand(
        JsonElement element,
        string name,
        ICollection<string> ignored,
        ICollection<ImportDiagnostic> diagnostics,
        ImportSourceLocation location)
    {
        if (GetString(element, name).Length == 0)
        {
            return false;
        }

        ignored.Add(name);
        diagnostics.Add(ImportCandidateFactory.Warning(
            "command-not-executed",
            $"源记录 {name} 命令不会执行",
            location));
        return true;
    }

    private static int? ReadDimension(
        JsonElement element,
        string name,
        string code,
        ICollection<ImportDiagnostic> diagnostics,
        ImportSourceLocation location,
        ref bool blocked)
    {
        if (!TryGet(element, name, out var value) ||
            value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.Number &&
            value.TryGetInt32(out var number) &&
            number is >= 1 and <= 16384)
        {
            return number;
        }

        blocked = true;
        diagnostics.Add(ImportCandidateFactory.Error(
            code,
            $"1Remote 字段 {name} 必须是 1 到 16384 之间的整数",
            location));
        return null;
    }

    private static int? ReadOptionalPort(
        JsonElement element,
        string name,
        ICollection<ImportDiagnostic> diagnostics,
        ImportSourceLocation location,
        ref bool blocked)
    {
        if (!TryGet(element, name, out var value) ||
            value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.Number &&
            value.TryGetInt32(out var port) &&
            port is >= 1 and <= 65535)
        {
            return port;
        }

        blocked = true;
        diagnostics.Add(ImportCandidateFactory.Error(
            "gateway-port-invalid",
            $"1Remote 字段 {name} 不是有效端口",
            location));
        return null;
    }

    private static bool ReadBoolean(
        JsonElement element,
        string name,
        bool fallback,
        ICollection<ImportDiagnostic> diagnostics,
        ImportSourceLocation location,
        string code,
        ref bool blocked)
    {
        return ReadOptionalBoolean(element, name, diagnostics, location, code, ref blocked)
            ?? fallback;
    }

    private static bool? ReadOptionalBoolean(
        JsonElement element,
        string name,
        ICollection<ImportDiagnostic> diagnostics,
        ImportSourceLocation location,
        string code,
        ref bool blocked)
    {
        if (!TryGet(element, name, out var value) ||
            value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.True)
        {
            return true;
        }

        if (value.ValueKind == JsonValueKind.False)
        {
            return false;
        }

        blocked = true;
        diagnostics.Add(ImportCandidateFactory.Error(
            code,
            $"1Remote 字段 {name} 不是布尔值",
            location));
        return null;
    }

    private static bool HasNonNullValue(JsonElement element, string name)
    {
        return TryGet(element, name, out var value) &&
               value.ValueKind != JsonValueKind.Null;
    }

    private static IReadOnlyList<string> GetStringArray(JsonElement element, string name)
    {
        if (!TryGet(element, name, out var value) || value.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<string>();
        }

        return value
            .EnumerateArray()
            .Where(item => item.ValueKind == JsonValueKind.String)
            .Select(item => item.GetString() ?? string.Empty)
            .Where(item => item.Length > 0)
            .ToArray();
    }

    private static string GetString(JsonElement element, string name)
    {
        return TryGet(element, name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;
    }

    private static bool HasText(JsonElement element, string name) =>
        TryGet(element, name, out var value) && value.ValueKind == JsonValueKind.String &&
        !value.ValueEquals(ReadOnlySpan<byte>.Empty);

    private static bool TryGet(JsonElement element, string name, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                if (property.NameEquals(name) ||
                    string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = property.Value;
                    return true;
                }
            }
        }

        value = default;
        return false;
    }

    private static string NormalizeGroup(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        try
        {
            return HostProfileRules.NormalizeGroupPath(value.Replace('\\', '/'));
        }
        catch (HostValidationException)
        {
            return string.Empty;
        }
    }

    private static string ProtocolForReport(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "(空)";
        }

        return new string(value.Where(character => !char.IsControl(character)).Take(48).ToArray());
    }

    internal static bool IsSupported(string? protocol, string? classVersion)
    {
        return GetImportKind(protocol, classVersion) != ImportKind.Unsupported;
    }

    internal static bool HasDatabaseSecretMarker(JsonElement element)
    {
        var usePrivateKey =
            TryGet(element, "UsePrivateKeyForConnect", out var usePrivateKeyValue) &&
            usePrivateKeyValue.ValueKind == JsonValueKind.True;
        return GetString(element, "Password").Length > 0 ||
               GetString(element, "GatewayPassword").Length > 0 ||
               GetString(element, "InheritedCredentialName").Length > 0 ||
               GetString(element, "PrivateKeyPresent").Length > 0 ||
               usePrivateKey ||
               (TryGet(element, "AlternateCredentials", out var alternatives) &&
                alternatives.ValueKind == JsonValueKind.Array &&
                alternatives.GetArrayLength() > 0);
    }

    private static ImportKind GetImportKind(string? protocol, string? classVersion)
    {
        return (protocol, classVersion) switch
        {
            ("SSH", "Putty.SSH.V1") => ImportKind.Ssh,
            ("RDP", "RDP.V1") => ImportKind.Rdp,
            ("SFTP", "SFTP.V1") => ImportKind.Sftp,
            _ => ImportKind.Unsupported
        };
    }

    internal static ImportCandidate Blocked(
        ImportSourceLocation location,
        string code,
        string message)
    {
        return new ImportCandidate(
            new HostProfile
            {
                Protocol = ConnectionProtocol.Ssh,
                Port = 22,
                SshOptions = new SshOptions(),
                RdpOptions = new RdpOptions()
            },
            location,
            ImportCandidateState.Blocked,
            [ImportCandidateFactory.Error(code, message, location)],
            Array.Empty<string>(),
            Array.Empty<string>(),
            ImportCredentialPresence.None);
    }

    private enum ImportKind
    {
        Unsupported,
        Ssh,
        Rdp,
        Sftp
    }

    private enum RdpGatewayMapping
    {
        Unknown,
        Auto,
        Direct,
        Required
    }

    private enum RdpGatewayLogonMapping
    {
        Password,
        SmartCard,
        Unknown
    }
}
