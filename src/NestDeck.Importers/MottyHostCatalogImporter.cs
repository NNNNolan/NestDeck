using System.Text.Json;
using NestDeck.Core.Hosts;
using NestDeck.Core.Importing;

namespace NestDeck.Importers;

internal static class MottyHostCatalogImporter
{
    public static IReadOnlyList<ImportCandidate> Parse(string text, string sourceName)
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
                "motty-json-invalid",
                "MoTTY 主机目录不是有效 JSON",
                new ImportSourceLocation(sourceName, exception.LineNumber is null ? null : (int)exception.LineNumber + 1));
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !TryGet(root, "format", out var format) ||
                format.ValueKind != JsonValueKind.String ||
                !string.Equals(format.GetString(), "motty-host-catalog", StringComparison.Ordinal))
            {
                throw new ImportFormatException(
                    "motty-format-unsupported",
                    "不是 MoTTY 明文主机目录",
                    new ImportSourceLocation(sourceName, 1));
            }

            if (!TryGet(root, "version", out var versionElement) ||
                versionElement.ValueKind != JsonValueKind.Number ||
                !versionElement.TryGetInt32(out var version) ||
                version is < 1 or > 4)
            {
                throw new ImportFormatException(
                    "motty-version-unsupported",
                    "MoTTY 主机目录版本不受支持",
                    new ImportSourceLocation(sourceName, 1));
            }

            if (!TryGet(root, "hosts", out var hosts) || hosts.ValueKind != JsonValueKind.Array)
            {
                throw new ImportFormatException(
                    "motty-hosts-missing",
                    "MoTTY 主机目录缺少 hosts 数组",
                    new ImportSourceLocation(sourceName, 1));
            }

            var candidates = new List<ImportCandidate>();
            var index = 0;
            foreach (var host in hosts.EnumerateArray())
            {
                candidates.Add(ParseHost(host, index, sourceName));
                index++;
            }

            return candidates;
        }
    }

    private static ImportCandidate ParseHost(JsonElement element, int index, string sourceName)
    {
        var hasId = TryGet(element, "id", out var idElement);
        var id = hasId && idElement.ValueKind == JsonValueKind.String
            ? idElement.GetString()
            : null;
        var stableSourceKey = ImportSourceKey.TryCreate(ImportFormat.Motty, id);
        var location = new ImportSourceLocation(
            sourceName,
            null,
            stableSourceKey?.RecordId ?? $"hosts[{index}]");
        if (element.ValueKind != JsonValueKind.Object)
        {
            return Blocked(location, $"MoTTY 第 {index + 1} 条主机记录不是对象");
        }

        var diagnostics = new List<ImportDiagnostic>();
        var pending = new List<string>();
        var ignored = new List<string>();
        var blocked = false;
        if (!hasId)
        {
            diagnostics.Add(ImportCandidateFactory.Warning(
                "motty-stable-id-missing",
                "MoTTY 记录缺少稳定 id，重复导入将按连接端点核对",
                location));
        }
        else if (!ImportSourceKey.IsValidRecordId(id))
        {
            blocked = true;
            diagnostics.Add(ImportCandidateFactory.Error(
                "motty-stable-id-invalid",
                "MoTTY 稳定 id 必须为 1 到 256 个非空白字符且不能包含控制字符",
                location));
        }

        var protocolText = GetString(element, "protocol").Trim();
        var protocol = ConnectionProtocol.Ssh;
        if (protocolText.Length == 0 ||
            protocolText.Equals("ssh", StringComparison.OrdinalIgnoreCase))
        {
            protocol = ConnectionProtocol.Ssh;
        }
        else if (protocolText.Equals("rdp", StringComparison.OrdinalIgnoreCase))
        {
            protocol = ConnectionProtocol.Rdp;
        }
        else
        {
            blocked = true;
            diagnostics.Add(ImportCandidateFactory.Error(
                "motty-protocol-unsupported",
                "MoTTY 协议尚未支持",
                location));
        }

        var address = GetString(element, "address").Trim();
        var username = GetString(element, "user").Trim();
        var domain = string.Empty;
        if (protocol == ConnectionProtocol.Rdp)
        {
            SplitRdpAccount(ref username, ref domain);
        }

        var port = HostProfileRules.GetDefaultPort(protocol);
        if (TryGet(element, "port", out var portElement) &&
            portElement.ValueKind != JsonValueKind.Null)
        {
            if (portElement.ValueKind == JsonValueKind.Number &&
                portElement.TryGetInt32(out var parsedPort) &&
                parsedPort is >= 1 and <= 65535)
            {
                port = parsedPort;
            }
            else if (portElement.ValueKind != JsonValueKind.Number ||
                     !portElement.TryGetInt32(out parsedPort) ||
                     parsedPort != 0)
            {
                blocked = true;
                port = 0;
                diagnostics.Add(ImportCandidateFactory.Error(
                    "motty-port-invalid",
                    "MoTTY 端口值无效",
                    location));
            }
        }

        var routeBlocked = AddUnsupportedRoute(element, diagnostics, location, ref blocked);
        if (!routeBlocked)
        {
            diagnostics.Add(ImportCandidateFactory.Warning(
                "motty-route-unverified",
                "MoTTY 导出未携带可核验的全局代理或跳板设置，请核对实际连接路径",
                location));
        }

        AddCredentialState(element, pending, ignored, diagnostics, location);

        if (GetString(element, "terminal").Length > 0)
        {
            blocked = true;
            diagnostics.Add(ImportCandidateFactory.Error(
                "motty-terminal-unsupported",
                "MoTTY 替代终端方式尚未支持",
                location));
        }

        var authentication = GetString(element, "authentication");
        var authenticationMethod = SshAuthenticationMethod.Password;
        if (authentication.Equals("key", StringComparison.OrdinalIgnoreCase))
        {
            authenticationMethod = SshAuthenticationMethod.PrivateKey;
            pending.Add("privateKey");
            diagnostics.Add(ImportCandidateFactory.Warning(
                "motty-key-identity-unresolved",
                "MoTTY 密钥身份需要重新绑定",
                location));
        }
        else if (authentication.Length > 0 &&
                 !authentication.Equals("password", StringComparison.OrdinalIgnoreCase) &&
                 !authentication.Equals("automatic", StringComparison.OrdinalIgnoreCase))
        {
            blocked = true;
            diagnostics.Add(ImportCandidateFactory.Error(
                "motty-authentication-unsupported",
                "MoTTY 认证方式尚未支持",
                location));
        }

        var tags = GetStringArray(element, "tags");
        var notes = GetString(element, "notes");
        var clipboard = GetBoolean(element, "clipboard", false);
        var width = GetPositiveInt(element, "desktop_width");
        var height = GetPositiveInt(element, "desktop_height");
        var host = new HostProfile
        {
            Name = GetString(element, "label").Trim(),
            Address = address,
            Port = port,
            Username = username,
            Protocol = protocol,
            GroupPath = NormalizeGroup(GetString(element, "group")),
            Tags = tags,
            Notes = notes,
            CredentialStrategy = CredentialStrategy.AskEveryTime,
            SshOptions = new SshOptions
            {
                AuthenticationMethod = authenticationMethod,
                DefaultEntry = SshDefaultEntry.Terminal
            },
            RdpOptions = new RdpOptions
            {
                Domain = domain,
                GatewayMode = RdpGatewayMode.Direct,
                DesktopWidth = width,
                DesktopHeight = height,
                TextClipboardEnabled = clipboard
            }
        };

        return ImportCandidateFactory.Create(
            location,
            host,
            diagnostics,
            pending,
            ignored,
            ImportCredentialPresence.None,
            blocked) with
        {
            StableSourceKey = stableSourceKey
        };
    }

    private static bool AddUnsupportedRoute(
        JsonElement element,
        ICollection<ImportDiagnostic> diagnostics,
        ImportSourceLocation location,
        ref bool blocked)
    {
        if ((TryGet(element, "proxy", out var proxy) && proxy.ValueKind != JsonValueKind.Null) ||
            (TryGet(element, "proxy_profile", out var profile) &&
             profile.ValueKind == JsonValueKind.String &&
             !string.IsNullOrWhiteSpace(profile.GetString())) ||
            GetBoolean(element, "via_ssh", false))
        {
            blocked = true;
            diagnostics.Add(ImportCandidateFactory.Error(
                "motty-route-unsupported",
                "MoTTY 导出中的代理或 SSH 路由无法等价迁移",
                location));
            return true;
        }

        return false;
    }

    private static void AddCredentialState(
        JsonElement element,
        ICollection<string> pending,
        ICollection<string> ignored,
        ICollection<ImportDiagnostic> diagnostics,
        ImportSourceLocation location)
    {
        if (TryGet(element, "credential", out var credential) &&
            credential.ValueKind == JsonValueKind.String &&
            !string.IsNullOrWhiteSpace(credential.GetString()))
        {
            pending.Add("credential");
            diagnostics.Add(ImportCandidateFactory.Warning(
                "motty-credential-needs-binding",
                "MoTTY 凭据引用需要在目标重新绑定",
                location));
        }

        if (TryGet(element, "secrets", out var secrets) && secrets.ValueKind == JsonValueKind.Array &&
            secrets.GetArrayLength() > 0)
        {
            ignored.Add("secrets");
            diagnostics.Add(ImportCandidateFactory.Warning(
                "motty-secrets-ignored",
                "MoTTY 明文目录中的秘密字段不会导入",
                location));
        }
    }

    private static void SplitRdpAccount(ref string username, ref string domain)
    {
        var separator = username.IndexOf('\\');
        if (separator <= 0 || separator == username.Length - 1)
        {
            return;
        }

        domain = username[..separator];
        username = username[(separator + 1)..];
    }

    private static int? GetPositiveInt(JsonElement element, string name)
    {
        if (!TryGet(element, name, out var value) ||
            value.ValueKind != JsonValueKind.Number ||
            !value.TryGetInt32(out var number) ||
            number is < 1 or > 16384)
        {
            return null;
        }

        return number;
    }

    private static bool GetBoolean(JsonElement element, string name, bool fallback)
    {
        if (!TryGet(element, name, out var value))
        {
            return fallback;
        }

        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => fallback
        };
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

    private static ImportCandidate Blocked(ImportSourceLocation location, string message)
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
            [ImportCandidateFactory.Error("motty-record-invalid", message, location)],
            Array.Empty<string>(),
            Array.Empty<string>(),
            ImportCredentialPresence.None);
    }
}
