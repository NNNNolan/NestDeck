using System.Globalization;
using NestDeck.Core.Hosts;
using NestDeck.Core.Importing;

namespace NestDeck.Importers;

internal static class MobaXtermImporter
{
    private const string SshSessionType = "0";
    private const int StartupCommandIndex = 7;
    private const int GatewayHostIndex = 8;
    private const int GatewayUserIndex = 10;
    private const int PrivateKeyIndex = 14;
    private const int GatewayKeyIndex = 15;
    private const int ProxyTypeIndex = 19;
    private const int ProxyCommandIndex = 26;

    public static IReadOnlyList<ImportCandidate> Parse(string text, string sourceName)
    {
        ArgumentNullException.ThrowIfNull(text);

        if (string.IsNullOrWhiteSpace(text))
        {
            throw new ImportFormatException(
                "mobaxterm-export-empty",
                "MobaXterm 书签导出为空",
                new ImportSourceLocation(sourceName));
        }

        var content = text[0] == '\uFEFF' ? text[1..] : text;
        var candidates = new List<ImportCandidate>();
        BookmarkSection? section = null;
        var sawBookmarks = false;
        var lineNumber = 0;

        foreach (var rawLine in content.Split('\n'))
        {
            lineNumber++;
            var line = rawLine.TrimEnd('\r').Trim();
            if (line.Length == 0)
            {
                continue;
            }

            if (line[0] == '[')
            {
                AddSectionCandidates(section, candidates, sourceName);
                section = IsBookmarksSection(line)
                    ? new BookmarkSection()
                    : null;
                sawBookmarks |= section is not null;
                continue;
            }

            if (section is null || line[0] is ';' or '#')
            {
                continue;
            }

            var separator = line.IndexOf('=');
            if (separator < 0)
            {
                section.Records.Add(new BookmarkRecord(
                    $"第 {lineNumber} 行",
                    null,
                    lineNumber));
                continue;
            }

            var name = line[..separator].Trim();
            var value = line[(separator + 1)..].Trim();
            if (name.Equals("SubRep", StringComparison.OrdinalIgnoreCase))
            {
                section.Group = value;
                continue;
            }

            if (name.Equals("ImgNum", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            section.Records.Add(new BookmarkRecord(name, value, lineNumber));
        }

        AddSectionCandidates(section, candidates, sourceName);

        if (!sawBookmarks)
        {
            throw new ImportFormatException(
                "mobaxterm-bookmarks-missing",
                "文件中没有 MobaXterm 书签节",
                new ImportSourceLocation(sourceName));
        }

        return candidates;
    }

    internal static bool IsBookmarksSection(string line)
    {
        if (line.Length < 3 || line[0] != '[' || line[^1] != ']')
        {
            return false;
        }

        var name = line.AsSpan(1, line.Length - 2);
        if (name.Equals("Bookmarks", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        const string prefix = "Bookmarks_";
        if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var suffix = name[prefix.Length..];
        if (suffix.Length == 0)
        {
            return false;
        }

        foreach (var character in suffix)
        {
            if (character is < '0' or > '9')
            {
                return false;
            }
        }

        return true;
    }

    private static void AddSectionCandidates(
        BookmarkSection? section,
        List<ImportCandidate> candidates,
        string sourceName)
    {
        if (section is null)
        {
            return;
        }

        foreach (var record in section.Records)
        {
            var location = new ImportSourceLocation(
                sourceName,
                record.LineNumber,
                SafeRecordId(record.Name));
            if (record.Value is null ||
                !TryGetSessionFields(record.Value, out var fields))
            {
                candidates.Add(BlockedRecord(location));
                continue;
            }

            candidates.Add(ParseSession(
                record.Name,
                section.Group,
                fields,
                location));
        }
    }

    private static ImportCandidate ParseSession(
        string name,
        string group,
        string[] fields,
        ImportSourceLocation location)
    {
        var diagnostics = new List<ImportDiagnostic>();
        var pending = new List<string>();
        var ignored = new List<string>();
        var blocked = false;

        var type = Field(fields, 0);
        if (!string.Equals(type, SshSessionType, StringComparison.Ordinal))
        {
            blocked = true;
            diagnostics.Add(ImportCandidateFactory.Error(
                "unsupported-type",
                "MobaXterm 会话类型尚未支持",
                location));
        }

        var address = Field(fields, 1);
        var port = 22;
        if (!int.TryParse(
                Field(fields, 2),
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out port) ||
            port is < 1 or > 65535)
        {
            port = 0;
        }

        if (HasUnsupportedRoute(fields))
        {
            blocked = true;
            ignored.Add("route");
            diagnostics.Add(ImportCandidateFactory.Error(
                "moba-route-unsupported",
                "MobaXterm 代理、SSH 网关或代理命令无法等价迁移",
                location));
        }

        var (username, usedSavedCredential) = MobaUsername(Field(fields, 3));
        if (usedSavedCredential)
        {
            ignored.Add("credentialStore");
            diagnostics.Add(ImportCandidateFactory.Warning(
                "credential-migration-disabled",
                "MobaXterm 保存的凭据不会读取，请在连接时重新输入",
                location));
        }

        if (HasStartupCommand(fields))
        {
            ignored.Add("command");
            diagnostics.Add(ImportCandidateFactory.Warning(
                "command-not-executed",
                "MobaXterm 登录命令不会执行",
                location));
        }

        var authenticationMethod = SshAuthenticationMethod.Password;
        string? privateKeyReference = null;
        var privateKey = Field(fields, PrivateKeyIndex);
        if (privateKey.Length > 0)
        {
            authenticationMethod = SshAuthenticationMethod.PrivateKey;
            if (ContainsMobaPathPlaceholder(privateKey) ||
                !ImportKeyPath.TryNormalize(privateKey, relativeToHome: false, out privateKeyReference))
            {
                pending.Add("privateKey");
                diagnostics.Add(ImportCandidateFactory.Warning(
                    "moba-key-path-unresolved",
                    "MobaXterm 私钥路径含来源占位符，需要重新选择",
                    location));
            }
        }

        var host = new HostProfile
        {
            Name = name,
            Address = address,
            Port = port,
            Username = username,
            Protocol = ConnectionProtocol.Ssh,
            GroupPath = group.Replace('\\', '/'),
            SshOptions = new SshOptions
            {
                AuthenticationMethod = authenticationMethod,
                DefaultEntry = SshDefaultEntry.Terminal
            },
            RdpOptions = new RdpOptions(),
            PrivateKeyReference = privateKeyReference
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
            StableSourceKey = ImportSourceKey.TryCreate(
                ImportFormat.MobaXterm,
                StableRecordId(group, name))
        };
    }

    internal static bool TryGetSessionFields(string value, out string[] fields)
    {
        if (value.Length == 0 || value[0] != '#')
        {
            fields = Array.Empty<string>();
            return false;
        }

        var secondHash = value.IndexOf('#', 1);
        if (secondHash < 0)
        {
            fields = Array.Empty<string>();
            return false;
        }

        var payloadStart = secondHash + 1;
        var payloadEnd = value.IndexOf('#', payloadStart);
        var connectionGroup = payloadEnd < 0
            ? value[payloadStart..]
            : value[payloadStart..payloadEnd];
        fields = connectionGroup.Split('%');
        return true;
    }

    private static ImportCandidate BlockedRecord(ImportSourceLocation location)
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
            [ImportCandidateFactory.Error(
                "mobaxterm-record-invalid",
                "MobaXterm 书签记录格式无效",
                location)],
            Array.Empty<string>(),
            Array.Empty<string>(),
            ImportCredentialPresence.None);
    }

    private static bool HasStartupCommand(string[] fields)
    {
        return Field(fields, StartupCommandIndex).Length > 0;
    }

    private static bool HasUnsupportedRoute(string[] fields)
    {
        if (Field(fields, GatewayHostIndex).Length > 0 ||
            Field(fields, GatewayUserIndex).Length > 0 ||
            Field(fields, GatewayKeyIndex).Length > 0 ||
            Field(fields, ProxyCommandIndex).Length > 0)
        {
            return true;
        }

        var proxyType = Field(fields, ProxyTypeIndex);
        if (proxyType.Length == 0)
        {
            return false;
        }

        return !int.TryParse(
                   proxyType,
                   NumberStyles.None,
                   CultureInfo.InvariantCulture,
                   out var type) ||
               type != 0;
    }

    private static (string Username, bool UsedSavedCredential) MobaUsername(string value)
    {
        if (string.Equals(value, "<default>", StringComparison.OrdinalIgnoreCase))
        {
            return (string.Empty, false);
        }

        if (value.Length >= 2 && value[0] == '[' && value[^1] == ']')
        {
            return (value[1..^1], true);
        }

        return (value, false);
    }

    private static bool ContainsMobaPathPlaceholder(string value)
    {
        return value.Contains("_CurrentDrive_", StringComparison.OrdinalIgnoreCase) ||
               value.Contains("_ProfileDir_", StringComparison.OrdinalIgnoreCase) ||
               value.Contains("_MyDocuments_", StringComparison.OrdinalIgnoreCase);
    }

    private static string Field(string[] fields, int index)
    {
        return index < fields.Length ? fields[index].Trim() : string.Empty;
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

    private sealed class BookmarkSection
    {
        public string Group { get; set; } = string.Empty;

        public List<BookmarkRecord> Records { get; } = [];
    }

    private sealed record BookmarkRecord(
        string Name,
        string? Value,
        int LineNumber);
}
