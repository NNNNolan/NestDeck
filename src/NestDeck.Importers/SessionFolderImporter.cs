using System.Globalization;
using System.Text.Json;
using NestDeck.Core.Hosts;
using NestDeck.Core.Importing;

namespace NestDeck.Importers;

internal static class SessionFolderImporter
{
    internal const string FinalShellSuffix = "_connect_config.json";

    public static IReadOnlyList<ImportCandidate> ParseXshell(string text, string sourceName)
    {
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var section = string.Empty;
        var connectionLine = 0;
        var duplicate = false;
        var lineNumber = 0;
        using var reader = new StringReader(text);
        while (reader.ReadLine() is { } rawLine)
        {
            lineNumber++;
            var line = rawLine.Trim().TrimStart('\uFEFF');
            if (line.Length == 0 || line[0] is ';' or '#')
            {
                continue;
            }

            if (line[0] == '[' && line[^1] == ']')
            {
                section = line[1..^1].Trim();
                if (section.Equals("CONNECTION", StringComparison.OrdinalIgnoreCase) && connectionLine == 0)
                {
                    connectionLine = lineNumber;
                }

                continue;
            }

            var separator = line.IndexOf('=');
            if (separator <= 0 || !section.StartsWith("CONNECTION", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var key = line[..separator].Trim();
            var value = line[(separator + 1)..].Trim();
            if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
            {
                value = value[1..^1];
            }

            if (!fields.TryAdd($"{section}/{key}", value))
            {
                duplicate = true;
            }
        }

        var location = new ImportSourceLocation(sourceName, connectionLine > 0 ? connectionLine : null);
        if (connectionLine == 0)
        {
            return [InvalidRecord(location)];
        }

        var protocol = Get("CONNECTION/Protocol");
        var port = fields.TryGetValue("CONNECTION/Port", out var portValue)
            ? ReadPort(portValue)
            : 22;
        var hasRoute = fields.Any(field =>
        {
            var parts = field.Key.Split('/', 2);
            var key = NormalizeKey(parts[1]);
            return (IsRouteKey(key) ||
                    (parts[0].Equals("CONNECTION:PROXY", StringComparison.OrdinalIgnoreCase) &&
                     key is "name" or "host" or "server" or "type" or "enabled")) &&
                   IsActive(field.Value);
        });
        var methods = new[]
        {
            Get("CONNECTION:AUTHENTICATION/Method"),
            Get("CONNECTION:AUTHENTICATION/AuthenticationMethod"),
            Get("CONNECTION:AUTHENTICATION/AuthMethod")
        }.Where(method => method.Length > 0).ToArray();
        var keys = fields.Where(field => IsPrivateKeyPathKey(NormalizeKey(field.Key.Split('/', 2)[1])) &&
                IsActive(field.Value))
            .Select(field => field.Value)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var privateKeyAuthentication = methods.Any(IsPublicKeyMethod) || keys.Length > 0 && methods.Length == 0 ||
            IsActive(Get("CONNECTION:AUTHENTICATION/UsePublicKey"));
        string? privateKey = null;
        var keyValid = keys.Length == 1 && ImportKeyPath.TryNormalize(keys[0], relativeToHome: false, out privateKey);
        var hasUnsupportedAuth =
            methods.Any(method => privateKeyAuthentication ? !IsPublicKeyMethod(method) : !IsPasswordMethod(method, "0")) ||
            keys.Length > 0 && !privateKeyAuthentication ||
            privateKeyAuthentication && !keyValid ||
            fields.Any(field =>
            {
                var key = NormalizeKey(field.Key.Split('/', 2)[1]);
                return IsAuthenticationKey(key) && IsActive(field.Value) &&
                    !(privateKeyAuthentication && keyValid && (IsPrivateKeyPathKey(key) || key == "usepublickey"));
            });
        var hasPassword = fields.Keys.Any(key =>
            IsPasswordKey(NormalizeKey(key.Split('/', 2)[1])) && IsActive(fields[key]));
        var hasCommand = fields.Any(field =>
            IsCommandKey(NormalizeKey(field.Key.Split('/', 2)[1])) && IsActive(field.Value));

        return
        [
            Create(
                location,
                Path.GetFileNameWithoutExtension(sourceName),
                Get("CONNECTION/Host"),
                port,
                Get("CONNECTION:AUTHENTICATION/UserName"),
                Group(sourceName, "Sessions"),
                duplicate,
                IsSshProtocol(protocol),
                hasRoute,
                hasUnsupportedAuth,
                hasPassword,
                hasCommand,
                privateKeyAuthentication,
                privateKey)
        ];

        string Get(string key) => fields.GetValueOrDefault(key) ?? string.Empty;
    }

    public static IReadOnlyList<ImportCandidate> ParseFinalShell(
        string text,
        string sourceName,
        FinalShellGroupCatalog? groups)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 32 });
        }
        catch (JsonException exception)
        {
            return [InvalidRecord(new ImportSourceLocation(
                sourceName,
                exception.LineNumber is long line ? (int)line + 1 : null))];
        }

        using (document)
        {
            var location = new ImportSourceLocation(sourceName, 1);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return [InvalidRecord(location)];
            }

            var fields = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
            var duplicate = false;
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (!fields.TryAdd(property.Name, property.Value))
                {
                    duplicate = true;
                }
            }

            if (!fields.ContainsKey("host") && !sourceName.EndsWith(FinalShellSuffix, StringComparison.OrdinalIgnoreCase))
            {
                return [InvalidRecord(location)];
            }

            var type = ReadScalar(fields.GetValueOrDefault("type"));
            var protocol = ReadScalar(fields.GetValueOrDefault("protocol"));
            var connectionType = ReadScalar(fields.GetValueOrDefault("conection_type"));
            var alternateConnectionType = ReadScalar(fields.GetValueOrDefault("connection_type"));
            var name = ReadString(fields.GetValueOrDefault("name"));
            var port = fields.TryGetValue("port", out var portValue)
                ? ReadPort(ReadScalar(portValue))
                : 22;
            var hasRoute = HasJsonSetting(document.RootElement, IsRouteKey);
            var hasUnsupportedAuth = fields.Any(field =>
                    NormalizeKey(field.Key) is "authtype" or "choseauthtype" or "authmethod" or "authenticationmethod" or "authenticationtype" &&
                    !IsPasswordMethod(ReadScalar(field.Value), "1")) ||
                HasJsonSetting(document.RootElement, IsAuthenticationKey);
            var privateKeyAuthentication = HasJsonSetting(document.RootElement, IsPrivateKeySetting);
            var hasParentId = fields.TryGetValue("parent_id", out var parentValue);
            var parentId = parentValue.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined
                ? string.Empty
                : parentValue.ValueKind == JsonValueKind.String ? ReadString(parentValue) : "<invalid>";
            var group = Group(sourceName, "conn");
            ImportDiagnostic? groupDiagnostic = null;
            if (hasParentId)
            {
                if (parentId == "<invalid>")
                {
                    groupDiagnostic = ImportCandidateFactory.Error(
                        "session-group-invalid", "FinalShell 分组引用无效", location);
                }
                else if (parentId is "" or "root")
                {
                    group = string.Empty;
                }
                else if (groups is not null)
                {
                    (group, groupDiagnostic) = groups.Resolve(parentId, location);
                }
                else
                {
                    groupDiagnostic = ImportCandidateFactory.Error(
                        "session-group-unresolved", "FinalShell 分组缺失，请选择完整 conn 目录", location);
                }
            }

            var candidate = Create(
                location,
                name,
                ReadString(fields.GetValueOrDefault("host")),
                port,
                ReadString(fields.GetValueOrDefault("user_name")),
                group,
                duplicate,
                (type is null or "" or "1" || IsSshProtocol(type)) && IsSshProtocol(protocol) &&
                (connectionType is null or "" or "100") &&
                (alternateConnectionType is null or "" or "100"),
                hasRoute,
                hasUnsupportedAuth,
                HasJsonSetting(document.RootElement, IsPasswordKey),
                HasJsonSetting(document.RootElement, IsCommandKey),
                privateKeyAuthentication);

            return
            [
                groupDiagnostic is null ? candidate : candidate with
                {
                    State = ImportCandidateState.Blocked,
                    Diagnostics = candidate.Diagnostics.Append(groupDiagnostic).ToArray()
                }
            ];
        }
    }

    private static ImportCandidate Create(
        ImportSourceLocation location,
        string name,
        string address,
        int port,
        string username,
        string group,
        bool invalidRecord,
        bool isSsh,
        bool hasRoute,
        bool hasUnsupportedAuth,
        bool hasPassword,
        bool hasCommand,
        bool privateKeyAuthentication = false,
        string? privateKey = null)
    {
        var diagnostics = new List<ImportDiagnostic>();
        var ignored = new List<string>();
        if (invalidRecord)
        {
            diagnostics.Add(ImportCandidateFactory.Error(
                "session-record-invalid", "会话有重复字段", location));
        }

        if (!isSsh)
        {
            diagnostics.Add(ImportCandidateFactory.Error(
                "protocol-unsupported", "会话协议尚未支持", location));
        }

        if (hasRoute)
        {
            diagnostics.Add(ImportCandidateFactory.Error(
                "proxy-blocked", "会话代理或跳板无法等价迁移", location));
            ignored.Add("route");
        }

        if (hasUnsupportedAuth)
        {
            diagnostics.Add(ImportCandidateFactory.Error(
                "session-authentication-unsupported", "会话依赖尚未支持的认证方式", location));
        }

        if (hasPassword)
        {
            diagnostics.Add(ImportCandidateFactory.Warning(
                "credential-migration-disabled", "来源凭据需要在连接时重新输入", location));
            ignored.Add("credentialStore");
        }

        if (hasCommand)
        {
            diagnostics.Add(ImportCandidateFactory.Warning(
                "command-not-executed", "来源命令或脚本已忽略", location));
            ignored.Add("startupCommand");
        }

        return ImportCandidateFactory.Create(
            location,
            new HostProfile
            {
                Protocol = ConnectionProtocol.Ssh,
                Name = name,
                Address = address,
                Port = port,
                Username = username,
                GroupPath = group,
                PrivateKeyReference = privateKey,
                SshOptions = new SshOptions
                {
                    AuthenticationMethod = privateKeyAuthentication
                        ? SshAuthenticationMethod.PrivateKey
                        : SshAuthenticationMethod.Password
                }
            },
            diagnostics,
            privateKeyAuthentication && privateKey is null ? ["privateKeyReference"] : [],
            ignored,
            hasPassword
                ? ImportCredentialPresence.Password | ImportCredentialPresence.Encrypted
                : ImportCredentialPresence.None,
            blocked: invalidRecord || !isSsh || hasRoute || hasUnsupportedAuth);
    }

    private static ImportCandidate InvalidRecord(ImportSourceLocation location) =>
        ImportCandidateFactory.Create(
            location,
            new HostProfile { Protocol = ConnectionProtocol.Ssh, Port = 22 },
            [ImportCandidateFactory.Error("session-record-invalid", "无法读取会话记录", location)],
            [],
            [],
            ImportCredentialPresence.None,
            blocked: true);

    private static string Group(string sourceName, string container)
    {
        var folder = Path.GetDirectoryName(sourceName)?.Replace('\\', '/') ?? string.Empty;
        if (folder.Equals(container, StringComparison.OrdinalIgnoreCase))
        {
            return string.Empty;
        }

        var prefix = container + "/";
        return folder.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? folder[prefix.Length..]
            : folder;
    }

    private static bool IsSshProtocol(string? protocol) =>
        protocol is null or "" ||
        protocol.Equals("ssh", StringComparison.OrdinalIgnoreCase) ||
        protocol.Equals("ssh2", StringComparison.OrdinalIgnoreCase) ||
        protocol.Equals("ssh-2", StringComparison.OrdinalIgnoreCase);

    private static bool IsPasswordMethod(string? method, string passwordNumber) =>
        method is null or "" ||
        method == passwordNumber ||
        method.Equals("password", StringComparison.OrdinalIgnoreCase);

    private static bool IsPublicKeyMethod(string method) =>
        method == "1" || method.Equals("publickey", StringComparison.OrdinalIgnoreCase);

    private static bool IsPrivateKeyPathKey(string key) => key is
        "keyfile" or "privatekeypath" or "userkey" or "identityfile" or "identityfilename";

    private static bool IsPrivateKeySetting(string key) => key is
        "keyid" or "secretkeyid" or "privatekey" or "privatekeyid" or "publickey" or "userkeyname" or "usepublickey" ||
        IsPrivateKeyPathKey(key);

    private static string NormalizeKey(string key) =>
        key.Replace("_", string.Empty, StringComparison.Ordinal)
            .Replace("-", string.Empty, StringComparison.Ordinal)
            .ToLowerInvariant();

    private static bool IsRouteKey(string key) => key is
        "proxy" or "proxyid" or "proxyname" or "proxyhost" or "proxyserver" or
        "proxycommand" or "proxytype" or "proxyenabled" or "useproxy" or "proxysession" or
        "proxyjump" or "jump" or "jumpid" or "jumphost" or "jumpserver" or "jumpsession" or
        "bastion" or "bastionhost" or "gateway" or "sshgateway" or "firewall" or "firewallname" or "tunnelid";

    private static bool IsAuthenticationKey(string key) => key is
        "keyid" or "secretkeyid" or "keyfile" or "privatekey" or "privatekeyid" or "privatekeypath" or
        "publickey" or "userkey" or "userkeyname" or "identityfile" or "identityfilename" or
        "certificate" or "useagent" or "usepublickey" or "usekeyboardinteractive" or
        "usegssapi" or "usekerberos" or "usedefaultauthentication";

    private static bool IsPasswordKey(string key) =>
        key is "password" or "encryptedpassword" or "savedpassword";

    private static bool IsCommandKey(string key) => key is
        "command" or "startupcommand" or "logincommand" or "postlogincommand" or
        "script" or "scriptname" or "scriptfile" or "loginscript" or "macro";

    private static bool HasJsonSetting(JsonElement value, Func<string, bool> matches)
    {
        if (value.ValueKind == JsonValueKind.Array)
        {
            return value.EnumerateArray().Any(item => HasJsonSetting(item, matches));
        }

        return value.ValueKind == JsonValueKind.Object && value.EnumerateObject().Any(property =>
            matches(NormalizeKey(property.Name)) && HasJsonValue(property.Value) ||
            HasJsonSetting(property.Value, matches));
    }

    private static bool HasJsonValue(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.Undefined or JsonValueKind.False => false,
        JsonValueKind.String => IsActive(value.GetString()),
        JsonValueKind.Number => !value.TryGetInt32(out var number) || number != 0,
        JsonValueKind.Array => value.GetArrayLength() > 0,
        JsonValueKind.Object => value.EnumerateObject().Any(),
        _ => true,
    };

    private static bool IsActive(string? value) =>
        value is not (null or "" or "0") &&
        !value.Equals("none", StringComparison.OrdinalIgnoreCase) &&
        !value.Equals("<none>", StringComparison.OrdinalIgnoreCase) &&
        !value.Equals("false", StringComparison.OrdinalIgnoreCase);

    private static string ReadString(JsonElement value) =>
        value.ValueKind == JsonValueKind.String ? value.GetString()?.Trim() ?? string.Empty : string.Empty;

    private static string? ReadScalar(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Undefined => null,
        JsonValueKind.String => ReadString(value),
        JsonValueKind.Number when value.TryGetInt32(out var number) => number.ToString(CultureInfo.InvariantCulture),
        _ => "<invalid>",
    };

    private static int ReadPort(string? port) =>
        int.TryParse(port, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0;
}
