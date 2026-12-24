using System.Globalization;
using NestDeck.Core.Hosts;
using NestDeck.Core.Importing;

namespace NestDeck.Importers;

internal static class SecureCrtImporter
{
    private const int DefaultSshPort = 22;
    private const string FolderDataFile = "__FolderData__.ini";
    private const string DefaultSessionFile = "Default.ini";

    public static IReadOnlyList<ImportCandidate> Parse(
        string text,
        string sourceName,
        string? rootDirectoryName)
    {
        ArgumentNullException.ThrowIfNull(text);

        if (IsIgnoredFile(sourceName))
        {
            return Array.Empty<ImportCandidate>();
        }

        var session = ReadSession(text);
        if (session.Protocol.Length == 0 && session.Hostname.Length == 0)
        {
            return Array.Empty<ImportCandidate>();
        }

        var protocol = session.Protocol.Trim().ToUpperInvariant();
        var group = ReadGroup(sourceName, rootDirectoryName);
        var name = session.SessionName.Length > 0
            ? session.SessionName
            : Path.GetFileNameWithoutExtension(sourceName);
        if (name.Length == 0)
        {
            name = session.Hostname;
        }

        var location = new ImportSourceLocation(
            sourceName,
            RecordId: SafeRecordId(name));
        if (!IsSshProtocol(protocol))
        {
            return
            [
                BlockedProtocol(location, name, group, session.Hostname, session.Username)
            ];
        }

        var diagnostics = new List<ImportDiagnostic>();
        var pending = new List<string>();
        var ignored = new List<string>();
        var blocked = false;

        if (HasUnsupportedRoute(session.FirewallName))
        {
            blocked = true;
            ignored.Add("route");
            diagnostics.Add(ImportCandidateFactory.Error(
                "proxy-blocked",
                "SecureCRT 防火墙或代理路由无法等价迁移",
                location));
        }

        if (session.HasSavedCredential)
        {
            ignored.Add("credentialStore");
            diagnostics.Add(ImportCandidateFactory.Warning(
                "credential-migration-disabled",
                "SecureCRT 保存的凭据不会读取，请在连接时重新输入",
                location));
        }

        if (session.HasCommand)
        {
            ignored.Add("startupCommand");
            diagnostics.Add(ImportCandidateFactory.Warning(
                "command-not-executed", "SecureCRT 来源命令或脚本已忽略", location));
        }

        var privateKeyAuthentication = HasSourceValue(session.IdentityFilename);
        string? privateKey = null;
        if (privateKeyAuthentication &&
            !ImportKeyPath.TryNormalize(session.IdentityFilename, relativeToHome: false, out privateKey))
        {
            pending.Add("privateKeyReference");
            diagnostics.Add(ImportCandidateFactory.Warning(
                "private-key-reference-unsupported", "需要重新选择 SecureCRT 私钥文件", location));
        }
        var (portValid, port) = ReadPort(session, protocol);
        if (!portValid)
        {
            port = 0;
        }

        var host = new HostProfile
        {
            Name = name,
            Address = session.Hostname,
            Port = port,
            Username = session.Username,
            Protocol = ConnectionProtocol.Ssh,
            GroupPath = group,
            PrivateKeyReference = privateKey,
            SshOptions = new SshOptions
            {
                AuthenticationMethod = privateKeyAuthentication
                    ? SshAuthenticationMethod.PrivateKey
                    : SshAuthenticationMethod.Password,
                DefaultEntry = SshDefaultEntry.Terminal
            },
            RdpOptions = new RdpOptions()
        };

        return
        [
            ImportCandidateFactory.Create(
                location,
                host,
                diagnostics,
                pending,
                ignored,
                session.HasSavedCredential
                    ? ImportCredentialPresence.Password | ImportCredentialPresence.Encrypted
                    : ImportCredentialPresence.None,
                blocked) with
            {
                StableSourceKey = ImportSourceKey.TryCreate(
                    ImportFormat.SecureCrt,
                    StableRecordId(group, name))
            }
        ];
    }

    private static SecureCrtSession ReadSession(string text)
    {
        var protocol = string.Empty;
        var hostname = string.Empty;
        var username = string.Empty;
        var sessionName = string.Empty;
        var firewallName = string.Empty;
        var identityFilenameV2 = string.Empty;
        var identityFilename = string.Empty;
        var ports = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var hasSavedCredential = false;
        var hasCommand = false;

        foreach (var rawLine in text.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r').Trim();
            if (!TryReadKey(line, out var key, out var valueStart))
            {
                continue;
            }

            switch (key)
            {
                case "protocol name":
                    protocol = ReadValue(line, valueStart);
                    break;
                case "hostname":
                    hostname = ReadValue(line, valueStart);
                    break;
                case "username":
                    username = ReadValue(line, valueStart);
                    break;
                case "session name":
                    sessionName = ReadValue(line, valueStart);
                    break;
                case "firewall name":
                    firewallName = ReadValue(line, valueStart);
                    break;
                case "identity filename v2":
                    identityFilenameV2 = ReadValue(line, valueStart);
                    break;
                case "identity filename":
                    identityFilename = ReadValue(line, valueStart);
                    break;
                case "port":
                case "[ssh1] port":
                case "[ssh2] port":
                    ports[key] = ReadValue(line, valueStart);
                    break;
                case "session password saved":
                    hasSavedCredential |= ReadEnabledFlag(line, valueStart);
                    break;
                case "password":
                case "password v2":
                    hasSavedCredential = true;
                    break;
                case "initial command":
                case "remote command":
                case "login script":
                case "logon script":
                case "script filename":
                    hasCommand |= HasSourceValue(ReadValue(line, valueStart));
                    break;
            }
        }

        return new SecureCrtSession(
            protocol,
            hostname,
            username,
            sessionName,
            firewallName,
            identityFilenameV2.Length > 0
                ? identityFilenameV2
                : identityFilename,
            ports,
            hasSavedCredential,
            hasCommand);
    }

    private static bool TryReadKey(string line, out string key, out int valueStart)
    {
        key = string.Empty;
        valueStart = 0;
        if (line.Length < 6 ||
            line[0] is not ('S' or 'D' or 'B') ||
            line[1] != ':' ||
            line[2] != '"')
        {
            return false;
        }

        var quote = line.IndexOf('"', 3);
        if (quote <= 3 || quote + 1 >= line.Length || line[quote + 1] != '=')
        {
            return false;
        }

        key = line[3..quote].Trim().ToLowerInvariant();
        valueStart = quote + 2;
        return key.Length > 0;
    }

    private static string ReadValue(string line, int valueStart)
    {
        var value = line[valueStart..].Trim();
        if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
        {
            value = value[1..^1]
                .Replace("\\\"", "\"", StringComparison.Ordinal)
                .Replace("\\\\", "\\", StringComparison.Ordinal);
        }

        return value;
    }

    private static bool ReadEnabledFlag(string line, int valueStart)
    {
        var value = ReadValue(line, valueStart);
        if (value.Length == 8 &&
            uint.TryParse(
                value,
                NumberStyles.AllowHexSpecifier,
                CultureInfo.InvariantCulture,
                out var hexadecimal))
        {
            return hexadecimal != 0;
        }

        return int.TryParse(
                   value,
                   NumberStyles.None,
                   CultureInfo.InvariantCulture,
                   out var number) &&
               number != 0;
    }

    private static (bool Valid, int Port) ReadPort(
        SecureCrtSession session,
        string protocol)
    {
        var keys = protocol == "SSH1"
            ? new[] { "[ssh1] port", "[ssh2] port", "port" }
            : new[] { "[ssh2] port", "[ssh1] port", "port" };
        var sawPort = false;
        foreach (var key in keys)
        {
            if (!session.Ports.TryGetValue(key, out var value))
            {
                continue;
            }

            sawPort = true;
            if (TryParsePort(value, out var port))
            {
                return (true, port);
            }
        }

        return sawPort
            ? (false, 0)
            : (true, DefaultSshPort);
    }

    private static bool TryParsePort(string value, out int port)
    {
        value = value.Trim();
        if (value.Length == 8 &&
            uint.TryParse(
                value,
                NumberStyles.AllowHexSpecifier,
                CultureInfo.InvariantCulture,
                out var hexadecimal))
        {
            if (hexadecimal is >= 1 and <= 65535)
            {
                port = (int)hexadecimal;
                return true;
            }

            port = 0;
            return false;
        }

        if (int.TryParse(
                value,
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out port) &&
            port is >= 1 and <= 65535)
        {
            return true;
        }

        port = 0;
        return false;
    }

    private static bool IsSshProtocol(string protocol)
    {
        return protocol is
            "" or
            "SSH2" or
            "SSH-2";
    }

    private static bool HasUnsupportedRoute(string firewallName)
    {
        return firewallName.Length > 0 &&
               !string.Equals(firewallName, "None", StringComparison.OrdinalIgnoreCase) &&
               !string.Equals(firewallName, "<None>", StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasSourceValue(string value)
    {
        return value.Length > 0 &&
               !string.Equals(value, "None", StringComparison.OrdinalIgnoreCase) &&
               !string.Equals(value, "<None>", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsIgnoredFile(string sourceName)
    {
        var fileName = Path.GetFileName(sourceName);
        return string.Equals(fileName, FolderDataFile, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(fileName, DefaultSessionFile, StringComparison.OrdinalIgnoreCase);
    }

    private static string ReadGroup(string sourceName, string? rootDirectoryName)
    {
        var normalized = sourceName.Replace('\\', '/');
        var slash = normalized.LastIndexOf('/');
        if (slash <= 0)
        {
            return string.Empty;
        }

        var folders = normalized[..slash].Split(
            '/',
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (!string.Equals(
                rootDirectoryName,
                "Sessions",
                StringComparison.OrdinalIgnoreCase))
        {
            var sessions = Array.FindIndex(
                folders,
                folder => string.Equals(
                    folder,
                    "Sessions",
                    StringComparison.OrdinalIgnoreCase));
            if (sessions >= 0)
            {
                folders = folders[(sessions + 1)..];
            }
        }

        return string.Join('/', folders);
    }

    private static ImportCandidate BlockedProtocol(
        ImportSourceLocation location,
        string name,
        string group,
        string address,
        string username)
    {
        return ImportCandidateFactory.Create(
            location,
            new HostProfile
            {
                Name = name,
                Address = address,
                Port = DefaultSshPort,
                Username = username,
                Protocol = ConnectionProtocol.Ssh,
                GroupPath = group,
                SshOptions = new SshOptions(),
                RdpOptions = new RdpOptions()
            },
            [ImportCandidateFactory.Error(
                "protocol-unsupported",
                "SecureCRT 会话协议尚未支持",
                location)],
            Array.Empty<string>(),
            Array.Empty<string>(),
            ImportCredentialPresence.None,
            blocked: true) with
        {
            StableSourceKey = ImportSourceKey.TryCreate(
                ImportFormat.SecureCrt,
                StableRecordId(group, name))
        };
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

    private static string StableRecordId(string group, string name)
    {
        var normalizedGroup = string.Join(
            '/',
            group
                .Replace('\\', '/')
                .Split(
                    '/',
                    StringSplitOptions.RemoveEmptyEntries |
                    StringSplitOptions.TrimEntries));
        return string.Concat(
            normalizedGroup.Length.ToString(CultureInfo.InvariantCulture),
            ":",
            normalizedGroup,
            "/",
            name.Trim());
    }

    private sealed record SecureCrtSession(
        string Protocol,
        string Hostname,
        string Username,
        string SessionName,
        string FirewallName,
        string IdentityFilename,
        IReadOnlyDictionary<string, string> Ports,
        bool HasSavedCredential,
        bool HasCommand);
}
