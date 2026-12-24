using System.Text;
using NestDeck.Core.Hosts;
using NestDeck.Core.Importing;

namespace NestDeck.Importers;

internal static class CsvHostImporter
{
    private const string NetcattyKeyPathMarker = "__netcatty_csv_keypath_v1__:";

    public static IReadOnlyList<ImportCandidate> Parse(string text, string sourceName)
    {
        return Parse(text, sourceName, netcatty: false);
    }

    public static IReadOnlyList<ImportCandidate> ParseNetcatty(string text, string sourceName)
    {
        return Parse(text, sourceName, netcatty: true);
    }

    private static IReadOnlyList<ImportCandidate> Parse(
        string text,
        string sourceName,
        bool netcatty)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new ImportFormatException("csv-empty", "CSV 文件为空", new ImportSourceLocation(sourceName));
        }

        var content = text[0] == '\uFEFF' ? text[1..] : text;
        var records = CsvTextReader.Read(content, sourceName);
        if (records.Count == 0)
        {
            throw new ImportFormatException("csv-empty", "CSV 文件没有表头", new ImportSourceLocation(sourceName));
        }

        var columns = CsvColumns.FromHeader(records[0].Fields);
        if (columns.Address is null)
        {
            throw new ImportFormatException(
                "csv-address-header-missing",
                "CSV 缺少可识别的地址列",
                new ImportSourceLocation(sourceName, records[0].Line));
        }

        var candidates = new List<ImportCandidate>();
        foreach (var record in records.Skip(1))
        {
            if (record.Fields.All(string.IsNullOrWhiteSpace))
            {
                continue;
            }

            candidates.Add(ParseRow(record, columns, sourceName, netcatty));
        }

        return candidates;
    }

    private static ImportCandidate ParseRow(
        CsvRecord record,
        CsvColumns columns,
        string sourceName,
        bool netcatty)
    {
        var location = new ImportSourceLocation(sourceName, record.Line);
        var diagnostics = new List<ImportDiagnostic>();
        var pending = new List<string>();
        var ignored = new List<string>();
        var blocked = false;

        var rawAddress = ReadText(columns.Get(record.Fields, columns.Address), netcatty);
        var rawUser = ReadText(columns.Get(record.Fields, columns.User), netcatty);
        SplitAddress(rawAddress, ref rawUser, out var address, out var embeddedPort);
        var name = ReadText(columns.Get(record.Fields, columns.Name), netcatty);
        if (name.Length == 0)
        {
            name = address;
        }

        var protocolText = ReadText(columns.Get(record.Fields, columns.Protocol), netcatty);
        var protocol = ConnectionProtocol.Ssh;
        var defaultEntry = SshDefaultEntry.Terminal;
        if (protocolText.Length == 0)
        {
            if (columns.Protocol is not null)
            {
                diagnostics.Add(ImportCandidateFactory.Warning(
                    "protocol-empty-default-ssh",
                    "协议为空，按 SSH 导入",
                    location));
            }
            else
            {
                diagnostics.Add(ImportCandidateFactory.Warning(
                    "protocol-default-ssh",
                    "没有协议列，按 SSH 导入",
                    location));
            }
        }
        else if (protocolText.Equals("ssh", StringComparison.OrdinalIgnoreCase) ||
                 protocolText.Equals("ssh2", StringComparison.OrdinalIgnoreCase) ||
                 protocolText.Equals("ssh-2", StringComparison.OrdinalIgnoreCase))
        {
            protocol = ConnectionProtocol.Ssh;
        }
        else if (protocolText.Equals("rdp", StringComparison.OrdinalIgnoreCase))
        {
            protocol = ConnectionProtocol.Rdp;
        }
        else if (protocolText.Equals("sftp", StringComparison.OrdinalIgnoreCase))
        {
            protocol = ConnectionProtocol.Ssh;
            defaultEntry = SshDefaultEntry.Sftp;
        }
        else
        {
            blocked = true;
            diagnostics.Add(ImportCandidateFactory.Error(
                "protocol-unsupported",
                "不支持的协议",
                location));
        }

        var domain = string.Empty;
        if (protocol == ConnectionProtocol.Rdp)
        {
            var separator = rawUser.IndexOf('\\');
            if (separator > 0 && separator < rawUser.Length - 1)
            {
                domain = rawUser[..separator].Trim();
                rawUser = rawUser[(separator + 1)..].Trim();
            }
        }

        var port = HostProfileRules.GetDefaultPort(protocol);
        var portsValid = true;
        var explicitPortText = ReadText(columns.Get(record.Fields, columns.Port), netcatty);
        if (explicitPortText.Length > 0)
        {
            portsValid = TryParsePort(explicitPortText, out var explicitPort);
            if (portsValid)
            {
                port = explicitPort;
            }
        }

        if (embeddedPort is not null)
        {
            portsValid &= TryParsePort(embeddedPort.Trim(), out var addressPort);
            if (portsValid)
            {
                port = addressPort;
            }
        }

        if (!portsValid)
        {
            blocked = true;
            port = 0;
            diagnostics.Add(ImportCandidateFactory.Error(
                "port-invalid",
                "端口值无效",
                location));
        }

        var keyValues = columns.Key
            .Where(index => index < record.Fields.Count)
            .Select(index => ReadText(record.Fields[index], netcatty))
            .Where(value => value.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var privateKeyMode = keyValues.Length > 0;
        var keys = new HashSet<string>(OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal);
        var unresolvedKey = false;
        foreach (var keyValue in keyValues)
        {
            var key = keyValue;
            string? normalizedKey = null;
            if (key.StartsWith(NetcattyKeyPathMarker, StringComparison.Ordinal) &&
                (!netcatty || !TryDecodeNetcattyValue(key, "keypath", out key)))
            {
                blocked = true;
                unresolvedKey = true;
                diagnostics.Add(ImportCandidateFactory.Error(
                    "private-key-required",
                    "密钥路径标记无法安全读取，需要重新选择密钥",
                    location));
            }
            else if (key.Any(char.IsControl) ||
                     key.Contains("PRIVATE KEY-----", StringComparison.OrdinalIgnoreCase))
            {
                blocked = true;
                unresolvedKey = true;
                diagnostics.Add(ImportCandidateFactory.Error(
                    "private-key-required",
                    "密钥字段无法安全迁移，需要重新选择密钥",
                    location));
            }
            else if (!netcatty && key.EndsWith(".ppk", StringComparison.OrdinalIgnoreCase))
            {
                unresolvedKey = true;
                pending.Add("privateKey");
                diagnostics.Add(ImportCandidateFactory.Warning(
                    "ppk-needs-conversion",
                    "PPK 密钥需要重新选择受支持的密钥",
                    location));
            }
            else if (protocol != ConnectionProtocol.Ssh)
            {
                blocked = true;
                unresolvedKey = true;
                diagnostics.Add(ImportCandidateFactory.Error(
                    "auth-marker-unsupported",
                    "当前协议的密钥标记无法等价迁移",
                    location));
            }
            else if (netcatty && !ImportKeyPath.TryNormalize(key, relativeToHome: false, out normalizedKey))
            {
                unresolvedKey = true;
                pending.Add("privateKey");
                diagnostics.Add(ImportCandidateFactory.Warning(
                    "private-key-required", "密钥路径无法静态解析，需要重新选择密钥", location));
            }
            else
            {
                keys.Add(netcatty ? normalizedKey! : key);
            }
        }

        if (keys.Count > 1)
        {
            blocked = true;
            pending.Add("privateKey");
            diagnostics.Add(ImportCandidateFactory.Error(
                "private-key-required", "配置包含多个私钥，需要选择唯一密钥", location));
        }

        var keyPath = !unresolvedKey && keys.Count == 1 ? keys.Single() : string.Empty;

        if (HasAnyText(record.Fields, columns.Passphrase))
        {
            blocked = true;
            diagnostics.Add(ImportCandidateFactory.Error(
                "credential-migration-disabled",
                "Passphrase 认证标记无法等价迁移",
                location));
        }

        if (HasUnsupportedRoute(record.Fields, columns.Proxy, netcatty, "proxy"))
        {
            blocked = true;
            diagnostics.Add(ImportCandidateFactory.Error(
                "proxy-blocked",
                "Proxy 路由尚未支持",
                location));
        }

        if (HasUnsupportedRoute(record.Fields, columns.ProxyJump, netcatty, "proxyjump"))
        {
            blocked = true;
            diagnostics.Add(ImportCandidateFactory.Error(
                "proxy-jump-blocked",
                "ProxyJump 路由尚未支持",
                location));
        }

        if (HasAnyText(record.Fields, columns.LocalShell))
        {
            blocked = true;
            diagnostics.Add(ImportCandidateFactory.Error(
                "command-not-executed",
                "本地 Shell 配置无法等价迁移",
                location));
        }

        if (columns.Password is not null)
        {
            ignored.Add("password");
            if (columns.Get(record.Fields, columns.Password).Length > 0)
            {
                diagnostics.Add(ImportCandidateFactory.Warning(
                    "password-column-ignored",
                    "密码列不会导入",
                    location));
            }
        }

        if (columns.Protocol is null)
        {
            ignored.Add("protocol");
        }

        var tags = ReadText(columns.Get(record.Fields, columns.Tags), netcatty)
            .Split([',', ';', '|'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var group = ReadText(
                columns.Get(record.Fields, columns.Group),
                netcatty)
            .Replace('\\', '/');

        var host = new HostProfile
        {
            Name = name,
            Address = address,
            Port = port,
            Username = rawUser,
            Protocol = protocol,
            GroupPath = group,
            Tags = tags,
            PrivateKeyReference = string.IsNullOrWhiteSpace(keyPath) ? null : keyPath,
            CredentialStrategy = CredentialStrategy.AskEveryTime,
            SshOptions = new SshOptions
            {
                AuthenticationMethod = privateKeyMode
                    ? SshAuthenticationMethod.PrivateKey
                    : SshAuthenticationMethod.Password,
                DefaultEntry = defaultEntry,
                OpenSftpOnConnected = defaultEntry == SshDefaultEntry.Sftp
            },
            RdpOptions = new RdpOptions
            {
                Domain = domain
            }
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

    private static bool TryParsePort(string value, out int port)
    {
        return int.TryParse(value, out port) && port is >= 1 and <= 65535;
    }

    private static bool HasAnyText(IReadOnlyList<string> fields, IReadOnlyList<int> indexes)
    {
        return indexes.Any(index =>
            index < fields.Count &&
            !string.IsNullOrWhiteSpace(fields[index]));
    }

    private static bool HasUnsupportedRoute(
        IReadOnlyList<string> fields,
        IReadOnlyList<int> indexes,
        bool netcatty,
        string field)
    {
        foreach (var index in indexes)
        {
            if (index >= fields.Count)
            {
                continue;
            }

            var value = ReadText(fields[index], netcatty);
            if (netcatty && !TryDecodeNetcattyValue(value, field, out value))
            {
                return true;
            }

            if (value.Trim().Length > 0 &&
                !(netcatty && field == "proxy" && value.Trim().Equals("direct", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryDecodeNetcattyValue(string value, string field, out string decoded)
    {
        decoded = value;
        var marker = $"__netcatty_csv_{field}_v1__:";
        if (!value.StartsWith(marker, StringComparison.Ordinal))
        {
            return true;
        }

        var encoded = value[marker.Length..];
        var result = new StringBuilder();
        var encoding = new UTF8Encoding(false, true);
        for (var index = 0; index < encoded.Length; index++)
        {
            if (encoded[index] != '%')
            {
                result.Append(encoded[index]);
                continue;
            }

            var bytes = new List<byte>();
            while (index < encoded.Length && encoded[index] == '%')
            {
                if (index + 2 >= encoded.Length ||
                    !byte.TryParse(encoded.AsSpan(index + 1, 2),
                        System.Globalization.NumberStyles.AllowHexSpecifier,
                        System.Globalization.CultureInfo.InvariantCulture, out var valueByte))
                {
                    return false;
                }

                bytes.Add(valueByte);
                index += 3;
            }

            index--;
            try
            {
                result.Append(encoding.GetString(bytes.ToArray()));
            }
            catch (DecoderFallbackException)
            {
                return false;
            }
        }

        decoded = result.ToString();
        return true;
    }

    private static void SplitAddress(
        string rawAddress,
        ref string username,
        out string address,
        out string? embeddedPort)
    {
        address = rawAddress.Trim();
        embeddedPort = null;

        var at = address.LastIndexOf('@');
        if (at > 0)
        {
            if (username.Length == 0)
            {
                username = address[..at];
            }

            address = address[(at + 1)..];
        }

        if (address.StartsWith('['))
        {
            var closing = address.IndexOf(']');
            if (closing > 0)
            {
                if (closing + 2 < address.Length && address[closing + 1] == ':')
                {
                    embeddedPort = address[(closing + 2)..];
                }

                address = address[1..closing];
            }

            return;
        }

        var colon = address.LastIndexOf(':');
        if (colon > 0 && address.IndexOf(':') == colon)
        {
            embeddedPort = address[(colon + 1)..];
            address = address[..colon];
        }
    }

    private static string ReadText(string value, bool netcatty)
    {
        var trimmed = value.Trim();
        return netcatty &&
               trimmed.Length > 1 &&
               trimmed[0] == '\'' &&
               trimmed[1] is '=' or '+' or '-' or '@' or '\t' or '\r'
            ? trimmed[1..]
            : trimmed;
    }

    private sealed record CsvRecord(int Line, IReadOnlyList<string> Fields);

    private sealed record CsvColumns(
        int? Name,
        int? Address,
        int? Protocol,
        int? Port,
        int? User,
        int? Group,
        int? Tags,
        IReadOnlyList<int> Key,
        int? Password,
        IReadOnlyList<int> Passphrase,
        IReadOnlyList<int> Proxy,
        IReadOnlyList<int> ProxyJump,
        IReadOnlyList<int> LocalShell)
    {
        private static readonly HashSet<string> NameHeaders =
            ["name", "label", "alias", "title", "displayname", "connectionname", "sessionname", "名称", "名字", "标签名称", "会话名称"];

        private static readonly HashSet<string> AddressHeaders =
            ["host", "hostname", "address", "ip", "server", "hostname/ip", "hostnameip", "主机", "地址", "主机地址", "ip地址", "服务器", "主机名", "连接地址"];

        private static readonly HashSet<string> ProtocolHeaders =
            ["protocol", "type", "connectiontype", "协议", "类型", "连接类型"];

        private static readonly HashSet<string> PortHeaders =
            ["port", "端口"];

        private static readonly HashSet<string> UserHeaders =
            ["user", "username", "login", "username", "用户", "用户名", "登录名"];

        private static readonly HashSet<string> GroupHeaders =
            ["group", "groups", "folder", "path", "category", "分组", "文件夹", "组", "目录", "分组路径"];

        private static readonly HashSet<string> TagsHeaders =
            ["tags", "tag", "labels", "标签", "标记"];

        private static readonly HashSet<string> KeyHeaders =
            ["key", "keyfile", "keypath", "identityfile", "identity file", "privatekey", "private key", "密钥", "私钥", "密钥路径"];

        private static readonly HashSet<string> PasswordHeaders =
            ["password", "passwd", "pwd", "pass", "密码", "口令"];

        private static readonly HashSet<string> PassphraseHeaders =
            ["passphrase", "keypassphrase", "key passphrase", "私钥口令", "密钥口令"];

        private static readonly HashSet<string> ProxyHeaders =
            ["proxy", "proxyserver", "proxy server", "代理"];

        private static readonly HashSet<string> ProxyJumpHeaders =
            ["proxyjump", "proxy jump", "跳板"];

        private static readonly HashSet<string> LocalShellHeaders =
            ["localshell", "local shell", "本地shell", "本地终端"];

        public static CsvColumns FromHeader(IReadOnlyList<string> header)
        {
            var indexes = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (var index = 0; index < header.Count; index++)
            {
                var key = Normalize(header[index]);
                if (key.Length > 0)
                {
                    indexes.TryAdd(key, index);
                }
            }

            return new CsvColumns(
                Find(indexes, NameHeaders),
                Find(indexes, AddressHeaders),
                Find(indexes, ProtocolHeaders),
                Find(indexes, PortHeaders),
                Find(indexes, UserHeaders),
                Find(indexes, GroupHeaders),
                Find(indexes, TagsHeaders),
                FindAll(header, KeyHeaders),
                Find(indexes, PasswordHeaders),
                FindAll(header, PassphraseHeaders),
                FindAll(header, ProxyHeaders),
                FindAll(header, ProxyJumpHeaders),
                FindAll(header, LocalShellHeaders));
        }

        public string Get(IReadOnlyList<string> fields, int? index)
        {
            return index is not null && index.Value < fields.Count ? fields[index.Value] : string.Empty;
        }

        private static int? Find(Dictionary<string, int> indexes, HashSet<string> aliases)
        {
            foreach (var alias in aliases)
            {
                if (indexes.TryGetValue(Normalize(alias), out var index))
                {
                    return index;
                }
            }

            return null;
        }

        private static IReadOnlyList<int> FindAll(
            IReadOnlyList<string> header,
            HashSet<string> aliases)
        {
            var normalizedAliases = aliases
                .Select(Normalize)
                .ToHashSet(StringComparer.Ordinal);
            var indexes = new List<int>();
            for (var index = 0; index < header.Count; index++)
            {
                if (normalizedAliases.Contains(Normalize(header[index])))
                {
                    indexes.Add(index);
                }
            }

            return indexes;
        }

        private static string Normalize(string value)
        {
            return value
                .Trim()
                .TrimStart('\uFEFF')
                .Replace(" ", string.Empty, StringComparison.Ordinal)
                .Replace("_", string.Empty, StringComparison.Ordinal)
                .Replace("-", string.Empty, StringComparison.Ordinal)
                .ToLowerInvariant();
        }
    }

    private static class CsvTextReader
    {
        public static IReadOnlyList<CsvRecord> Read(string text, string sourceName)
        {
            var records = new List<CsvRecord>();
            var fields = new List<string>();
            var field = new StringBuilder();
            var line = 1;
            var recordLine = 1;
            var inQuotes = false;
            var afterQuote = false;
            var hasContent = false;

            for (var index = 0; index < text.Length; index++)
            {
                var character = text[index];
                if (inQuotes)
                {
                    if (character == '"')
                    {
                        if (index + 1 < text.Length && text[index + 1] == '"')
                        {
                            field.Append('"');
                            index++;
                        }
                        else
                        {
                            inQuotes = false;
                            afterQuote = true;
                        }
                    }
                    else if (character is '\r' or '\n')
                    {
                        if (character == '\r' && index + 1 < text.Length && text[index + 1] == '\n')
                        {
                            index++;
                        }

                        field.Append('\n');
                        line++;
                    }
                    else
                    {
                        field.Append(character);
                    }

                    hasContent = true;
                    continue;
                }

                if (afterQuote)
                {
                    if (character is ' ' or '\t')
                    {
                        continue;
                    }

                    if (character == ',')
                    {
                        fields.Add(field.ToString());
                        field.Clear();
                        afterQuote = false;
                        hasContent = true;
                        continue;
                    }

                    if (character is '\r' or '\n')
                    {
                        if (character == '\r' && index + 1 < text.Length && text[index + 1] == '\n')
                        {
                            index++;
                        }

                        fields.Add(field.ToString());
                        records.Add(new CsvRecord(recordLine, fields.ToArray()));
                        fields.Clear();
                        field.Clear();
                        afterQuote = false;
                        hasContent = false;
                        line++;
                        recordLine = line;
                        continue;
                    }

                    throw new ImportFormatException(
                        "csv-quote-invalid",
                        "CSV 引号字段后存在无效字符",
                        new ImportSourceLocation(sourceName, line));
                }

                if (character == '"')
                {
                    if (field.Length != 0)
                    {
                        throw new ImportFormatException(
                            "csv-quote-invalid",
                            "CSV 字段中间出现了引号",
                            new ImportSourceLocation(sourceName, line));
                    }

                    inQuotes = true;
                    hasContent = true;
                }
                else if (character == ',')
                {
                    fields.Add(field.ToString());
                    field.Clear();
                    hasContent = true;
                }
                else if (character is '\r' or '\n')
                {
                    if (character == '\r' && index + 1 < text.Length && text[index + 1] == '\n')
                    {
                        index++;
                    }

                    fields.Add(field.ToString());
                    if (hasContent || fields.Count > 1 || fields[0].Length > 0)
                    {
                        records.Add(new CsvRecord(recordLine, fields.ToArray()));
                    }

                    fields.Clear();
                    field.Clear();
                    hasContent = false;
                    line++;
                    recordLine = line;
                }
                else
                {
                    field.Append(character);
                    hasContent = true;
                }
            }

            if (inQuotes)
            {
                throw new ImportFormatException(
                    "csv-quote-unterminated",
                    "CSV 引号字段没有结束",
                    new ImportSourceLocation(sourceName, recordLine));
            }

            if (afterQuote || hasContent || field.Length > 0 || fields.Count > 0)
            {
                fields.Add(field.ToString());
                records.Add(new CsvRecord(recordLine, fields.ToArray()));
            }

            return records;
        }
    }
}
