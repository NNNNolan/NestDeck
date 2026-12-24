using System.Globalization;
using NestDeck.Core.Hosts;
using NestDeck.Core.Importing;

namespace NestDeck.Importers;

internal static class PuttySessionImporter
{
    private const string SessionRoot =
        @"HKEY_CURRENT_USER\Software\SimonTatham\PuTTY\Sessions\";
    private const string SessionsKey =
        @"HKEY_CURRENT_USER\Software\SimonTatham\PuTTY\Sessions";
    private static readonly HashSet<string> ConsumedValueNames =
        new(StringComparer.OrdinalIgnoreCase)
        {
            "HostName",
            "Protocol",
            "PortNumber",
            "UserName",
            "PublicKeyFile",
            "RemoteCommand",
            "ProxyMethod",
            "ProxyType",
            "ProxyCommand",
            "ProxyLocalCommand",
            "UserNameFromEnvironment"
        };

    public static IReadOnlyList<ImportCandidate> Parse(string text, string sourceName)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new ImportFormatException(
                "putty-export-empty",
                "PuTTY 注册表导出为空",
                new ImportSourceLocation(sourceName));
        }

        var content = text[0] == '\uFEFF' ? text[1..] : text;
        var sessions = new List<Session>();
        Session? current = null;
        var sawSessionsKey = false;
        var lineNumber = 0;

        foreach (var rawLine in content.Split('\n'))
        {
            lineNumber++;
            var line = rawLine.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            if (line[0] == '[' && line[^1] == ']')
            {
                if (current is not null)
                {
                    sessions.Add(current);
                    current = null;
                }

                var key = line[1..^1];
                if (TryGetSessionName(key, out var sessionName))
                {
                    sawSessionsKey = true;
                    current = new Session(sessionName, lineNumber);
                }
                else if (IsSessionsKey(key))
                {
                    sawSessionsKey = true;
                }

                continue;
            }

            if (current is null ||
                !TryParseValue(line, out var name, out var value))
            {
                continue;
            }

            current.Values[name] = value;
        }

        if (current is not null)
        {
            sessions.Add(current);
        }

        if (!sawSessionsKey)
        {
            throw new ImportFormatException(
                "putty-session-root-missing",
                "注册表导出中没有 PuTTY 当前用户会话节点",
                new ImportSourceLocation(sourceName));
        }

        var candidates = new List<ImportCandidate>();
        foreach (var session in sessions)
        {
            var candidate = ParseSession(session, sourceName);
            if (candidate is not null)
            {
                candidates.Add(candidate);
            }
        }

        return candidates;
    }

    private static ImportCandidate? ParseSession(Session session, string sourceName)
    {
        var address = GetText(session, "HostName").Trim();
        if (address.Length == 0 &&
            session.Name.Equals("Default Settings", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var location = new ImportSourceLocation(
            sourceName,
            session.Line,
            SafeRecordId(session.Name));
        var diagnostics = new List<ImportDiagnostic>();
        var pending = new List<string>();
        var ignored = new List<string>();
        var blocked = false;

        var protocol = GetText(session, "Protocol").Trim();
        if (protocol.Length == 0)
        {
            blocked = true;
            diagnostics.Add(ImportCandidateFactory.Error(
                "putty-protocol-missing",
                "PuTTY 会话没有明确可用的 SSH 协议",
                location));
        }
        else if (!protocol.Equals("ssh", StringComparison.OrdinalIgnoreCase))
        {
            blocked = true;
            diagnostics.Add(ImportCandidateFactory.Error(
                "putty-protocol-unsupported",
                "PuTTY 会话协议不是受支持的 SSH",
                location));
        }

        var username = GetText(session, "UserName").Trim();
        if (username.Length == 0)
        {
            var at = address.LastIndexOf('@');
            if (at > 0 && at < address.Length - 1)
            {
                username = address[..at];
                address = address[(at + 1)..];
            }
        }

        if (username.Length == 0)
        {
            pending.Add("username");
        }

        var port = 22;
        if (session.Values.TryGetValue("PortNumber", out var portValue))
        {
            if (!TryReadPort(portValue, out port) || port is < 1 or > 65535)
            {
                blocked = true;
                port = 0;
                diagnostics.Add(ImportCandidateFactory.Error(
                    "port-invalid",
                    "PuTTY 端口值无效",
                    location));
            }
        }

        AddUnsupportedFeatures(session, diagnostics, location, ref blocked);

        var keyPath = GetText(session, "PublicKeyFile").Trim();
        var privateKeyMode = keyPath.Length > 0;
        if (privateKeyMode)
        {
            if (!ImportKeyPath.TryNormalize(keyPath, relativeToHome: false, out var normalizedKey))
            {
                keyPath = string.Empty;
                pending.Add("privateKey");
                diagnostics.Add(ImportCandidateFactory.Warning(
                    "private-key-required",
                    "密钥路径无法静态解析，需要重新选择密钥",
                    location));
            }
            else
            {
                keyPath = normalizedKey!;
            }
        }

        if (GetText(session, "RemoteCommand").Length > 0)
        {
            ignored.Add("remoteCommand");
            diagnostics.Add(ImportCandidateFactory.Warning(
                "putty-command-ignored",
                "PuTTY 会话启动命令不会执行",
                location));
        }

        var host = new HostProfile
        {
            Name = session.Name,
            Address = address,
            Port = port,
            Username = username,
            Protocol = ConnectionProtocol.Ssh,
            CredentialStrategy = CredentialStrategy.AskEveryTime,
            PrivateKeyReference = string.IsNullOrWhiteSpace(keyPath) ? null : keyPath,
            SshOptions = new SshOptions
            {
                AuthenticationMethod = privateKeyMode
                    ? SshAuthenticationMethod.PrivateKey
                    : SshAuthenticationMethod.Password,
                DefaultEntry = SshDefaultEntry.Terminal
            },
            RdpOptions = new RdpOptions()
        };

        return ImportCandidateFactory.Create(
            location,
            host,
            diagnostics,
            pending,
            ignored,
            ImportCredentialPresence.None,
            blocked);
    }

    private static void AddUnsupportedFeatures(
        Session session,
        ICollection<ImportDiagnostic> diagnostics,
        ImportSourceLocation location,
        ref bool blocked)
    {
        var hasProxy =
            HasEnabledDword(session, "ProxyMethod") ||
            HasEnabledDword(session, "ProxyType") ||
            GetText(session, "ProxyCommand").Length > 0 ||
            GetText(session, "ProxyLocalCommand").Length > 0;
        if (hasProxy)
        {
            blocked = true;
            diagnostics.Add(ImportCandidateFactory.Error(
                "putty-proxy-unsupported",
                "PuTTY 代理或跳板设置无法等价迁移",
                location));
        }

        if (HasEnabledDword(session, "UserNameFromEnvironment"))
        {
            blocked = true;
            diagnostics.Add(ImportCandidateFactory.Error(
                "putty-auth-unsupported",
                "PuTTY 从环境变量推导用户名，目标无法等价迁移",
                location));
        }
    }

    private static bool HasEnabledDword(Session session, string name)
    {
        if (!session.Values.ContainsKey(name))
        {
            return false;
        }

        return !TryGetDword(session, name, out var value) || value != 0;
    }

    private static bool TryReadPort(RegistryValue value, out int port)
    {
        if (value.Dword is uint dword && dword <= int.MaxValue)
        {
            port = (int)dword;
            return true;
        }

        if (value.Text is not null &&
            int.TryParse(
                value.Text,
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out port))
        {
            return true;
        }

        port = 0;
        return false;
    }

    private static bool TryGetDword(Session session, string name, out uint value)
    {
        if (session.Values.TryGetValue(name, out var registryValue))
        {
            if (registryValue.Dword is uint dword)
            {
                value = dword;
                return true;
            }

            if (registryValue.Text is not null)
            {
                return uint.TryParse(
                    registryValue.Text,
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out value);
            }
        }

        value = 0;
        return false;
    }

    private static string GetText(Session session, string name)
    {
        return session.Values.TryGetValue(name, out var value)
            ? value.Text ?? string.Empty
            : string.Empty;
    }

    private static bool TryGetSessionName(string key, out string name)
    {
        name = string.Empty;
        if (!key.StartsWith(SessionRoot, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var encoded = key[SessionRoot.Length..];
        if (encoded.Length == 0 || encoded.Contains('\\'))
        {
            return false;
        }

        try
        {
            name = Uri.UnescapeDataString(encoded);
        }
        catch (UriFormatException)
        {
            name = encoded;
        }

        return name.Length > 0;
    }

    private static bool IsSessionsKey(string key)
    {
        return key.Equals(SessionsKey, StringComparison.OrdinalIgnoreCase) ||
               key.StartsWith(SessionRoot, StringComparison.OrdinalIgnoreCase);
    }

    private static string? SafeRecordId(string name)
    {
        var safe = new string(
            name
                .Where(character => !char.IsControl(character))
                .Take(200)
                .ToArray());
        return string.IsNullOrWhiteSpace(safe) ? null : safe;
    }

    private static bool TryParseValue(
        string line,
        out string name,
        out RegistryValue value)
    {
        name = string.Empty;
        value = default;
        if (line.Length < 3 ||
            line[0] != '"' ||
            !TryReadQuoted(line, 0, out name, out var position))
        {
            return false;
        }

        while (position < line.Length && char.IsWhiteSpace(line[position]))
        {
            position++;
        }

        if (position >= line.Length || line[position] != '=')
        {
            return false;
        }

        if (!ConsumedValueNames.Contains(name))
        {
            return false;
        }

        var rawValue = line[(position + 1)..].Trim();
        if (rawValue.StartsWith("dword:", StringComparison.OrdinalIgnoreCase))
        {
            if (!uint.TryParse(
                    rawValue["dword:".Length..],
                    NumberStyles.AllowHexSpecifier,
                    CultureInfo.InvariantCulture,
                    out var dword))
            {
                value = new RegistryValue(null, null);
                return true;
            }

            value = new RegistryValue(null, dword);
            return true;
        }

        if (rawValue.Length >= 2 &&
            rawValue[0] == '"' &&
            TryReadQuoted(rawValue, 0, out var text, out var end) &&
            string.IsNullOrWhiteSpace(rawValue[end..]))
        {
            value = new RegistryValue(text, null);
            return true;
        }

        value = new RegistryValue(null, null);
        return true;
    }

    private static bool TryReadQuoted(
        string value,
        int start,
        out string text,
        out int end)
    {
        text = string.Empty;
        end = start;
        if (start >= value.Length || value[start] != '"')
        {
            return false;
        }

        var result = new System.Text.StringBuilder();
        for (var index = start + 1; index < value.Length; index++)
        {
            var character = value[index];
            if (character == '"')
            {
                text = result.ToString();
                end = index + 1;
                return true;
            }

            if (character == '\\' &&
                index + 1 < value.Length &&
                value[index + 1] is '\\' or '"')
            {
                result.Append(value[++index]);
            }
            else
            {
                result.Append(character);
            }
        }

        return false;
    }

    private sealed class Session(string name, int line)
    {
        public string Name { get; } = name;

        public int Line { get; } = line;

        public Dictionary<string, RegistryValue> Values { get; } =
            new(StringComparer.OrdinalIgnoreCase);
    }

    private readonly record struct RegistryValue(string? Text, uint? Dword);
}
