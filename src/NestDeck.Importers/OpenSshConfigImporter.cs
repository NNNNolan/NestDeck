using System.Text;
using NestDeck.Core.Hosts;
using NestDeck.Core.Importing;

namespace NestDeck.Importers;

internal static class OpenSshConfigImporter
{
    public static IReadOnlyList<ImportCandidate> Parse(
        ImportWorkspace workspace,
        string configPath,
        ICollection<ImportDiagnostic> fileDiagnostics,
        CancellationToken cancellationToken)
    {
        var loader = new Loader(workspace, fileDiagnostics, cancellationToken);
        var sections = loader.Load(configPath);
        return BuildCandidates(workspace, sections, fileDiagnostics, loader.IsComplete);
    }

    private static IReadOnlyList<ImportCandidate> BuildCandidates(
        ImportWorkspace workspace,
        IReadOnlyList<Section> sections,
        ICollection<ImportDiagnostic> fileDiagnostics,
        bool includeComplete)
    {
        var aliases = new List<string>();
        var seenAliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var aliasLocations = new Dictionary<string, ImportSourceLocation>(StringComparer.OrdinalIgnoreCase);
        var hasMatch = false;

        foreach (var section in sections)
        {
            hasMatch |= section.IsMatch;
            if (section.IsMatch)
            {
                continue;
            }

            foreach (var pattern in section.Patterns)
            {
                if (pattern.StartsWith('!') || IsWildcard(pattern) || pattern.Length == 0)
                {
                    continue;
                }

                if (seenAliases.Add(pattern))
                {
                    aliases.Add(pattern);
                    aliasLocations[pattern] = section.Location;
                }
            }
        }

        if (hasMatch)
        {
            fileDiagnostics.Add(ImportCandidateFactory.Warning(
                "match-unsupported",
                "配置文件含条件 Match，相关主机需要人工确认",
                new ImportSourceLocation(DisplayName(workspace, workspace.Files.FirstOrDefault() ?? workspace.RootDirectory))));
        }

        var candidates = new List<ImportCandidate>();
        foreach (var alias in aliases)
        {
            var location = aliasLocations[alias];
            var values = FirstValues(sections, alias);
            var diagnostics = new List<ImportDiagnostic>();
            var pending = new List<string>();
            var ignored = new List<string>();
            var addressHostname = Get(values, "hostname");
            if (addressHostname.Length == 0)
            {
                addressHostname = alias;
            }

            var matchBlocked = false;
            for (var index = 0; index < sections.Count && !matchBlocked; index++)
            {
                var section = sections[index];
                if (!section.IsMatch)
                {
                    continue;
                }

                var matchHostname = HostnameBefore(sections, index, alias);
                if (matchHostname.Length == 0)
                {
                    matchHostname = alias;
                }

                matchBlocked = !TryExpandTokens(matchHostname, alias, alias, string.Empty, identity: false, out matchHostname) ||
                               MatchMayApply(section.MatchCriteria, alias, matchHostname);
            }

            var blocked = matchBlocked || !includeComplete;

            if (matchBlocked)
            {
                diagnostics.Add(ImportCandidateFactory.Error(
                    "match-blocked",
                    "条件 Match 无法在不执行命令的情况下等价判断",
                    location));
            }

            if (!includeComplete)
            {
                diagnostics.Add(ImportCandidateFactory.Error(
                    "include-incomplete",
                    "OpenSSH Include 未能完整展开，候选主机不能提交",
                    location));
            }

            if (values.ContainsKey("proxyjump") && !IsNoneValue(values["proxyjump"]))
            {
                blocked = true;
                diagnostics.Add(ImportCandidateFactory.Error(
                    "proxy-jump-blocked",
                    "ProxyJump 路由尚未支持",
                    location));
            }

            if (values.ContainsKey("proxycommand") && !IsNoneValue(values["proxycommand"]))
            {
                blocked = true;
                diagnostics.Add(ImportCandidateFactory.Error(
                    "proxy-command-blocked",
                    "ProxyCommand 不执行且无法等价迁移",
                    location));
            }

            AddIgnoredCommand(values, "localcommand", ignored, diagnostics, location);
            AddIgnoredCommand(values, "remotecommand", ignored, diagnostics, location);

            var address = addressHostname;
            if (!TryExpandTokens(addressHostname, alias, alias, string.Empty, identity: false, out address))
            {
                blocked = true;
                diagnostics.Add(ImportCandidateFactory.Error(
                    "address-token-unsupported",
                    "地址含无法静态展开的 OpenSSH 令牌",
                    location));
            }

            var portText = Get(values, "port");
            var port = 22;
            if (values.TryGetValue("port", out var portArguments) &&
                (portArguments.Count != 1 || !int.TryParse(portText, out port) || port is < 1 or > 65535))
            {
                blocked = true;
                port = 0;
                diagnostics.Add(ImportCandidateFactory.Error(
                    "port-invalid",
                    "端口值无效",
                    location));
            }

            var username = Get(values, "user");
            if (username.Length == 0)
            {
                pending.Add("username");
            }

            var identities = sections.Where(section => section.AppliesTo(alias))
                .SelectMany(section => section.Directives)
                .Where(directive => directive.Keyword == "identityfile")
                .Select(directive => directive.Arguments)
                .ToArray();
            var privateKeyMode = identities.Any(arguments => !IsNoneValue(arguments));
            var keyPath = string.Empty;
            if (privateKeyMode)
            {
                var keys = new HashSet<string>(OperatingSystem.IsWindows()
                    ? StringComparer.OrdinalIgnoreCase
                    : StringComparer.Ordinal);
                var unresolvedKey = false;
                foreach (var arguments in identities)
                {
                    if (IsNoneValue(arguments))
                    {
                        continue;
                    }

                    if (arguments.Count != 1 ||
                        !TryExpandTokens(arguments[0], alias, address, username, identity: true, out var expandedKey) ||
                        !ImportKeyPath.TryNormalize(expandedKey, relativeToHome: true, out var normalizedKey))
                    {
                        unresolvedKey = true;
                        continue;
                    }

                    keys.Add(normalizedKey!);
                }

                if (unresolvedKey || keys.Count != 1)
                {
                    blocked |= keys.Count > 1;
                    pending.Add("privateKey");
                    diagnostics.Add(new ImportDiagnostic(
                        keys.Count > 1 ? ImportDiagnosticSeverity.Error : ImportDiagnosticSeverity.Warning,
                        "private-key-required",
                        keys.Count > 1
                            ? "配置包含多个私钥，需要选择唯一密钥"
                            : "密钥路径无法静态解析，需要重新选择密钥",
                        location));
                }
                else
                {
                    keyPath = keys.Single();
                }
            }

            var host = new HostProfile
            {
                Name = alias,
                Address = address,
                Port = port,
                Username = username,
                Protocol = ConnectionProtocol.Ssh,
                PrivateKeyReference = string.IsNullOrWhiteSpace(keyPath) ? null : keyPath,
                CredentialStrategy = CredentialStrategy.AskEveryTime,
                SshOptions = new SshOptions
                {
                    AuthenticationMethod = privateKeyMode
                        ? SshAuthenticationMethod.PrivateKey
                        : SshAuthenticationMethod.Password,
                    DefaultEntry = SshDefaultEntry.Terminal
                },
                RdpOptions = new RdpOptions()
            };

            candidates.Add(ImportCandidateFactory.Create(
                location,
                host,
                diagnostics,
                pending,
                ignored,
                ImportCredentialPresence.None,
                blocked));
        }

        return candidates;
    }

    private static bool TryExpandTokens(
        string value,
        string alias,
        string address,
        string username,
        bool identity,
        out string expanded)
    {
        expanded = value;
        if (value.Contains("${", StringComparison.Ordinal))
        {
            return false;
        }

        var result = new StringBuilder();
        for (var index = 0; index < value.Length; index++)
        {
            if (value[index] != '%')
            {
                result.Append(value[index]);
                continue;
            }

            if (++index >= value.Length)
            {
                return false;
            }

            var replacement = value[index] switch
            {
                '%' => "%",
                'h' => address,
                'n' => alias,
                'r' when identity => username,
                'd' when identity => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                _ => null
            };
            if (string.IsNullOrEmpty(replacement))
            {
                return false;
            }

            result.Append(replacement);
        }

        expanded = result.ToString();
        return true;
    }

    private static Dictionary<string, IReadOnlyList<string>> FirstValues(
        IReadOnlyList<Section> sections,
        string alias)
    {
        var values = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var section in sections)
        {
            if (!section.AppliesTo(alias))
            {
                continue;
            }

            foreach (var directive in section.Directives)
            {
                if (directive.Keyword != "identityfile" && !values.ContainsKey(directive.Keyword))
                {
                    values[directive.Keyword] = directive.Arguments;
                }
            }
        }

        return values;
    }

    private static string HostnameBefore(
        IReadOnlyList<Section> sections,
        int endIndex,
        string alias)
    {
        for (var index = 0; index < endIndex; index++)
        {
            var section = sections[index];
            if (!section.AppliesTo(alias))
            {
                continue;
            }

            foreach (var directive in section.Directives)
            {
                if (directive.Keyword == "hostname")
                {
                    return directive.Arguments.Count > 0
                        ? directive.Arguments[0].Trim()
                        : string.Empty;
                }
            }
        }

        return string.Empty;
    }

    private static string Get(IReadOnlyDictionary<string, IReadOnlyList<string>> values, string key)
    {
        return values.TryGetValue(key, out var arguments) && arguments.Count > 0
            ? arguments[0].Trim()
            : string.Empty;
    }

    private static bool IsNoneValue(IReadOnlyList<string> arguments)
    {
        return arguments.Count == 1 &&
               arguments[0].Equals("none", StringComparison.OrdinalIgnoreCase);
    }

    private static void AddIgnoredCommand(
        IReadOnlyDictionary<string, IReadOnlyList<string>> values,
        string key,
        ICollection<string> ignored,
        ICollection<ImportDiagnostic> diagnostics,
        ImportSourceLocation location)
    {
        if (Get(values, key).Length == 0)
        {
            return;
        }

        ignored.Add(key);
        diagnostics.Add(ImportCandidateFactory.Warning(
            "command-not-executed",
            $"源配置 {key} 命令不会执行",
            location));
    }

    private static bool IsWildcard(string value)
    {
        return value.Contains('*') || value.Contains('?');
    }

    private static bool MatchMayApply(
        IReadOnlyList<string> criteria,
        string alias,
        string targetHostname)
    {
        var targetHostMayChange = false;
        var targetHostDidNotMatch = false;

        for (var index = 0; index < criteria.Count; index++)
        {
            switch (criteria[index].ToLowerInvariant())
            {
                case "all":
                    break;
                case "host":
                    if (++index >= criteria.Count)
                    {
                        return true;
                    }

                    if (!MatchesPatternList(criteria[index], targetHostname))
                    {
                        targetHostDidNotMatch = true;
                    }

                    break;
                case "originalhost":
                    if (++index >= criteria.Count)
                    {
                        return true;
                    }

                    if (!MatchesPatternList(criteria[index], alias))
                    {
                        return false;
                    }

                    break;
                case "exec":
                case "user":
                case "localuser":
                case "localnetwork":
                case "tagged":
                    if (++index >= criteria.Count)
                    {
                        return true;
                    }

                    break;
                case "final":
                case "canonical":
                    targetHostMayChange = true;
                    break;
                default:
                    return true;
            }
        }

        return targetHostMayChange || !targetHostDidNotMatch;
    }

    private static bool MatchesPatternList(string patterns, string value)
    {
        var positive = false;
        foreach (var pattern in patterns.Split(','))
        {
            if (pattern.StartsWith('!'))
            {
                if (MatchesPattern(pattern[1..], value))
                {
                    return false;
                }
            }
            else if (MatchesPattern(pattern, value))
            {
                positive = true;
            }
        }

        return positive;
    }

    public static bool MatchesPattern(string pattern, string value)
    {
        var patternIndex = 0;
        var valueIndex = 0;
        var starIndex = -1;
        var starValueIndex = -1;

        while (valueIndex < value.Length)
        {
            if (patternIndex < pattern.Length &&
                (pattern[patternIndex] == '?' ||
                 char.ToUpperInvariant(pattern[patternIndex]) == char.ToUpperInvariant(value[valueIndex])))
            {
                patternIndex++;
                valueIndex++;
            }
            else if (patternIndex < pattern.Length && pattern[patternIndex] == '*')
            {
                starIndex = patternIndex++;
                starValueIndex = valueIndex;
            }
            else if (starIndex >= 0)
            {
                patternIndex = starIndex + 1;
                valueIndex = ++starValueIndex;
            }
            else
            {
                return false;
            }
        }

        while (patternIndex < pattern.Length && pattern[patternIndex] == '*')
        {
            patternIndex++;
        }

        return patternIndex == pattern.Length;
    }

    private static string DisplayName(ImportWorkspace workspace, string path)
    {
        return Path.GetRelativePath(workspace.RootDirectory, path).Replace('\\', '/');
    }

    private sealed record Directive(
        string Keyword,
        IReadOnlyList<string> Arguments);

    private sealed class Section(
        IReadOnlyList<string>? patterns,
        IReadOnlyList<string>? matchCriteria,
        bool isMatch,
        ImportSourceLocation location)
    {
        public IReadOnlyList<string> Patterns { get; } = patterns ?? [];

        public IReadOnlyList<string> MatchCriteria { get; } = matchCriteria ?? [];

        public bool IsMatch { get; } = isMatch;

        public bool IsGlobal => patterns is null;

        public ImportSourceLocation Location { get; } = location;

        public List<Directive> Directives { get; } = [];

        public bool AppliesTo(string alias)
        {
            if (IsMatch || IsGlobal)
            {
                return !IsMatch;
            }

            var positive = false;
            foreach (var pattern in Patterns)
            {
                if (pattern.StartsWith('!'))
                {
                    if (MatchesPattern(pattern[1..], alias))
                    {
                        return false;
                    }
                }
                else if (MatchesPattern(pattern, alias))
                {
                    positive = true;
                }
            }

            return positive;
        }
    }

    private sealed class Loader(
        ImportWorkspace workspace,
        ICollection<ImportDiagnostic> fileDiagnostics,
        CancellationToken cancellationToken)
    {
        private readonly HashSet<string> activeFiles = new(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        private readonly List<Section> sections = [];
        private bool incompleteMarked;

        public bool IsComplete { get; private set; } = true;

        public IReadOnlyList<Section> Load(string configPath)
        {
            var fullPath = Path.GetFullPath(configPath);
            var initial = new Section(null, null, false, new ImportSourceLocation(DisplayName(fullPath)));
            sections.Add(initial);
            LoadFile(fullPath, initial, 0);
            return sections;
        }

        private Section LoadFile(string path, Section current, int depth)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var fullPath = Path.GetFullPath(path);
            if (depth > workspace.Budget.Limits.MaxDepth)
            {
                MarkIncomplete("include-depth-limit", "Include 深度超过导入限制", fullPath);
                return current;
            }

            if (!workspace.IsWithinRoot(fullPath))
            {
                MarkIncomplete("include-outside-root", "Include 超出所选目录", fullPath);
                return current;
            }

            if (!activeFiles.Add(fullPath))
            {
                MarkIncomplete("include-cycle", "Include 形成循环引用", fullPath);
                return current;
            }

            try
            {
                try
                {
                    workspace.RejectReparse(fullPath);
                }
                catch (ImportFormatException exception)
                {
                    if (exception.Code == "reparse-point")
                    {
                        MarkIncomplete("include-reparse-point", "Include 指向重解析点", fullPath);
                        return current;
                    }

                    throw;
                }

                string text;
                try
                {
                    text = workspace.ReadText(fullPath);
                }
                catch (ImportFormatException exception) when (depth > 0)
                {
                    MarkIncomplete(
                        exception.Code,
                        exception.Message,
                        fullPath,
                        exception.Location?.Line);
                    return current;
                }
                catch (IOException) when (depth > 0)
                {
                    MarkIncomplete("include-read-failed", "Include 文件读取失败", fullPath);
                    return current;
                }
                catch (UnauthorizedAccessException) when (depth > 0)
                {
                    MarkIncomplete("include-read-failed", "Include 文件读取失败", fullPath);
                    return current;
                }

                if (text.Length > 0 && text[0] == '\uFEFF')
                {
                    text = text[1..];
                }

                var lines = text.Split('\n');
                for (var lineIndex = 0; lineIndex < lines.Length; lineIndex++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var tokens = Tokenize(lines[lineIndex]);
                    if (tokens.Count == 0)
                    {
                        continue;
                    }

                    var keyword = tokens[0];
                    var arguments = tokens.Skip(1).ToList();
                    var equals = keyword.IndexOf('=');
                    if (equals > 0)
                    {
                        var inline = keyword[(equals + 1)..];
                        keyword = keyword[..equals];
                        if (inline.Length > 0)
                        {
                            arguments.Insert(0, inline);
                        }
                    }

                    keyword = keyword.ToLowerInvariant();
                    if (keyword == "host")
                    {
                        current = new Section(
                            arguments.ToArray(),
                            null,
                            false,
                            new ImportSourceLocation(DisplayName(fullPath), lineIndex + 1));
                        sections.Add(current);
                        continue;
                    }

                    if (keyword == "match")
                    {
                        current = new Section(
                            [],
                            arguments.ToArray(),
                            true,
                            new ImportSourceLocation(DisplayName(fullPath), lineIndex + 1));
                        sections.Add(current);
                        continue;
                    }

                    if (keyword == "include")
                    {
                        if (arguments.Count == 0)
                        {
                            MarkIncomplete(
                                "include-empty",
                                "Include 没有路径",
                                fullPath,
                                lineIndex + 1);
                        }

                        foreach (var argument in arguments)
                        {
                            foreach (var include in ExpandInclude(argument, fullPath, lineIndex + 1))
                            {
                                current = LoadFile(include, current, depth + 1);
                            }
                        }

                        continue;
                    }

                    if (!current.IsMatch)
                    {
                        current.Directives.Add(new Directive(
                            keyword,
                            arguments.ToArray()));
                    }
                }
            }
            finally
            {
                activeFiles.Remove(fullPath);
            }

            return current;
        }

        private IEnumerable<string> ExpandInclude(string value, string includingFile, int line)
        {
            if (string.IsNullOrWhiteSpace(value) ||
                value.StartsWith('~') ||
                Path.IsPathRooted(value))
            {
                MarkIncomplete(
                    "include-not-relative",
                    "Include 只支持所选目录内的相对路径",
                    includingFile,
                    line);
                yield break;
            }

            var normalized = value.Replace('\\', '/');
            if (normalized.Contains(':') ||
                normalized.Split('/').Any(segment => segment == ".."))
            {
                MarkIncomplete("include-outside-root", "Include 超出所选目录", includingFile, line);
                yield break;
            }

            var hasWildcard = normalized.Contains('*') || normalized.Contains('?');
            if (!hasWildcard)
            {
                string candidate;
                try
                {
                    candidate = Path.GetFullPath(Path.Combine(workspace.RootDirectory, normalized));
                }
                catch (Exception exception) when (
                    exception is ArgumentException or NotSupportedException or PathTooLongException)
                {
                    MarkIncomplete("include-path-invalid", "Include 路径无效", includingFile, line);
                    yield break;
                }

                if (!workspace.IsWithinRoot(candidate))
                {
                    MarkIncomplete("include-outside-root", "Include 超出所选目录", includingFile, line);
                    yield break;
                }

                if (File.Exists(candidate))
                {
                    yield return candidate;
                }
                else
                {
                    MarkIncomplete(
                        "include-missing",
                        $"Include 文件不存在 {normalized}",
                        includingFile,
                        line);
                }

                yield break;
            }

            var matched = false;
            foreach (var file in workspace.Files)
            {
                var relative = Path.GetRelativePath(workspace.RootDirectory, file).Replace('\\', '/');
                if (MatchesPattern(normalized, relative))
                {
                    matched = true;
                    yield return file;
                }
            }

            if (!matched)
            {
                MarkIncomplete(
                    "include-missing",
                    $"Include 没有匹配到文件 {normalized}",
                    includingFile,
                    line);
            }
        }

        private void MarkIncomplete(string code, string message, string path, int? line = null)
        {
            IsComplete = false;
            if (!incompleteMarked)
            {
                workspace.Budget.MarkIncomplete(
                    "openssh-include-incomplete",
                    "OpenSSH Include 未能完整读取");
                incompleteMarked = true;
            }

            if (fileDiagnostics.Count >= 64)
            {
                return;
            }

            fileDiagnostics.Add(new ImportDiagnostic(
                ImportDiagnosticSeverity.Error,
                code,
                message,
                new ImportSourceLocation(DisplayName(path), line)));
        }

        private static string DisplayName(string path)
        {
            return Path.GetFileName(path);
        }

        private static IReadOnlyList<string> Tokenize(string line)
        {
            var tokens = new List<string>();
            var value = new StringBuilder();
            var quoted = false;

            for (var index = 0; index < line.Length; index++)
            {
                var character = line[index];

                if (character == '\\' &&
                    index + 1 < line.Length &&
                    (line[index + 1] is '"' or '\\' or '#' || char.IsWhiteSpace(line[index + 1])))
                {
                    value.Append(line[++index]);
                    continue;
                }

                if (character == '"')
                {
                    quoted = !quoted;
                    continue;
                }

                if (character == '#' && !quoted)
                {
                    break;
                }

                if (char.IsWhiteSpace(character) && !quoted)
                {
                    if (value.Length > 0)
                    {
                        tokens.Add(value.ToString());
                        value.Clear();
                    }

                    continue;
                }

                value.Append(character);
            }

            if (value.Length > 0)
            {
                tokens.Add(value.ToString());
            }

            return tokens;
        }
    }
}
