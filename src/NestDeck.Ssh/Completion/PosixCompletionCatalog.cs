using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using NestDeck.Core.AI;

namespace NestDeck.Ssh.Completion;

/// <summary>Identifies the kind of token inserted by a completion candidate.</summary>
public enum PosixCompletionKind
{
    /// <summary>A command name.</summary>
    Command,

    /// <summary>A subcommand scoped to a command.</summary>
    Subcommand,

    /// <summary>An option scoped to a command or subcommand.</summary>
    Option,

    /// <summary>An enumerated option value.</summary>
    OptionValue,

    /// <summary>A file or directory from the active SSH connection.</summary>
    Path,
}

/// <summary>Describes a public manual page referenced by candidates.</summary>
public sealed record PosixCompletionSource(string Id, string Title, Uri Url);

/// <summary>
/// A single offline candidate. <c>SourceId</c> identifies a manual in
/// <see cref="PosixCompletionCatalog.Sources"/>.
/// </summary>
public sealed record PosixCompletionCandidate(
    string InsertText,
    string DisplayText,
    string Description,
    PosixCompletionKind Kind,
    string SourceId)
{
    public PublicDescriptionSourceId? DescriptionSource { get; init; }

    public string? BuiltInChineseDescription { get; init; }
}

/// <summary>
/// Immutable offline vocabulary for simple command tokens in a POSIX-style shell.
/// POSIX here describes the token context, not a claim that every command is a POSIX standard utility.
/// </summary>
/// <remarks>
/// Entries include POSIX utilities and common GNU, Linux, systemd, and man-db tools. Each source identifier
/// names the actual manual. All token parameters reject control, whitespace, and Unicode format characters.
/// The catalog does not parse drafts or prompts, execute commands, or send data. Option value candidates such
/// as those for <c>--color</c> are separate tokens; their presence does not mean the option accepts a
/// space-separated value. Callers handle any required <c>=</c> form.
/// </remarks>
public static class PosixCompletionCatalog
{
    private const string PosixCdSource = "posix:cd.1p";
    private const string PosixPwdSource = "posix:pwd.1p";
    private const string GnuCatSource = "gnu:cat.1";
    private const string GnuGrepSource = "gnu:grep.1";
    private const string GnuLsSource = "gnu:ls.1";
    private const string Iproute2IpSource = "iproute2:ip.8";
    private const string ManDbManSource = "man-db:man.1";
    private const string SystemdJournalctlSource = "systemd:journalctl.1";
    private const string SystemdSystemctlSource = "systemd:systemctl.1";
    private const string GitSource = "git:git.1";
    private const string DockerSource = "docker:docker.1";
    private const string DockerComposeSource = "docker:docker-compose.1";
    private const string PodmanSource = "podman:podman.1";
    private const string DopplerSource = "doppler:doppler.1";
    private const string DigitalOceanSource = "digitalocean:doctl.1";
    private const string DogSource = "ogham:dog.1";
    private const string DoggoSource = "doggo:doggo.1";
    private const string Dos2UnixSource = "dos2unix:dos2unix.1";
    private const string UbuntuReleaseUpgradeSource = "ubuntu:do-release-upgrade.8";
    private const string ProcpsPsSource = "procps:ps.1";
    private const string GnuDfSource = "gnu:df.1";
    private const string GnuDuSource = "gnu:du.1";
    private const string GnuFindSource = "gnu:find.1";
    private const string GnuTarSource = "gnu:tar.1";
    private const string CurlSource = "curl:curl.1";
    private const string OpenSshClientSource = "openssh:ssh.1";
    private const string OpenSshScpSource = "openssh:scp.1";
    private const string AptSource = "apt:apt.8";
    private const string DnfSource = "dnf:dnf.8";

    private static readonly (string Name, string Description)[] ColorValues =
    [
        ("always", "Always use color."),
        ("auto", "Use color only for a terminal."),
        ("never", "Never use color."),
    ];

    private static readonly (string Name, string Description)[] SystemdUnitTypeValues =
    [
        ("mount", "Mount units."),
        ("service", "Service units."),
        ("socket", "Socket units."),
        ("target", "Target units."),
        ("timer", "Timer units."),
    ];

    private static readonly (string Name, string Description)[] JournalPriorityValues =
    [
        ("alert", "Alert priority."),
        ("crit", "Critical priority."),
        ("debug", "Debug priority."),
        ("emerg", "Emergency priority."),
        ("err", "Error priority."),
        ("info", "Informational priority."),
        ("notice", "Notice priority."),
        ("warning", "Warning priority."),
    ];

    private static readonly (string Name, string Description)[] JournalOutputValues =
    [
        ("cat", "Print only the message field."),
        ("json", "Print one JSON object per entry."),
        ("json-pretty", "Print indented JSON objects."),
        ("short", "Use the default short output format."),
        ("short-iso", "Use short output with ISO 8601 timestamps."),
        ("short-precise", "Use short output with microsecond timestamps."),
        ("verbose", "Print all available entry fields."),
    ];

    private static readonly Command[] Commands = CreateCommands();
    private static readonly Entry[] Entries = EnumerateEntries().ToArray();
    private static readonly HashSet<string> PublicInlineCommands = new(
        Commands
            .Select(static command => command.Name)
            .Concat(
            new[]
            {
                "git", "docker", "kubectl", "npm", "pnpm", "yarn", "cargo", "dotnet", "go",
                "pip", "pip3", "python", "python3", "make", "podman", "terraform", "helm",
                "aws", "gcloud", "az", "apt", "apt-get", "dnf", "yum", "pacman", "brew",
                "touch", "mkdir", "rm", "cp", "mv", "tail", "head", "less", "more", "wc",
                "sort", "uniq", "cut", "tr", "xargs", "tee", "ps", "top", "htop", "df", "du",
                "free", "uname", "whoami", "id", "echo", "printf", "find", "chmod", "chown",
                "ln", "ping", "curl", "wget", "tar", "zip", "unzip", "docker-compose", "doctl",
                "dog", "doggo", "doppler", "dos2unix", "do-release-upgrade",
            }),
        StringComparer.Ordinal);
    private static readonly Dictionary<string, string[]> PublicInlineSubcommands =
        new(StringComparer.Ordinal)
        {
            ["git"] =
            [
                "add", "branch", "checkout", "commit", "diff", "fetch", "log", "merge",
                "pull", "push", "rebase", "reset", "restore", "show", "stash", "status",
                "switch", "tag",
            ],
            ["docker"] =
            [
                "build", "images", "inspect", "logs", "ps", "pull", "push", "restart", "rm",
                "run", "start", "stats", "stop",
            ],
            ["docker-compose"] =
            [
                "build", "config", "down", "logs", "ps", "restart", "up",
            ],
            ["kubectl"] = ["apply", "describe", "get", "logs", "version"],
            ["npm"] = ["install", "list", "ls", "run", "start", "test"],
            ["pnpm"] = ["add", "install", "list", "ls", "remove", "run", "start", "test"],
            ["yarn"] = ["add", "install", "list", "run", "start", "test"],
            ["cargo"] =
            [
                "build", "check", "clippy", "doc", "fmt", "new", "run", "test", "update",
            ],
            ["dotnet"] = ["build", "list", "new", "publish", "restore", "run", "test"],
            ["go"] = ["build", "fmt", "get", "list", "mod", "run", "test", "vet"],
            ["pip"] = ["install", "list", "show", "uninstall"],
            ["pip3"] = ["install", "list", "show", "uninstall"],
        };
    private static readonly HashSet<string> PublicInlineOptionNames = new(
        new[]
        {
            "-h", "--help", "-v", "--version", "--verbose", "-q", "--quiet", "--silent",
            "--all", "-a", "--force", "-f", "--dry-run", "--no-pager", "--json", "--pretty",
            "--color", "--no-color", "--output", "-o", "--format", "--filter", "--short",
            "--long", "--oneline", "--graph", "--stat", "--name-only", "--follow", "--tail",
            "-n", "--lines", "--since", "--until", "--recursive", "-r", "--ignore-case", "-i",
            "--count", "-c", "--no-legend", "--utc", "-b", "-k", "-p", "-u", "--no-headers",
            "--headers", "--wide", "-w", "--show-all", "--no-trunc", "--latest", "-l",
            "--name", "-name", "--type", "-type", "--maxdepth", "-maxdepth", "--exclude",
        },
        StringComparer.Ordinal);
    private static readonly string[] SensitiveInlineTokens =
    [
        "password", "passwd", "passphrase", "secret", "token", "credential", "apikey",
        "api-key", "api_key", "private", "id_rsa", string.Concat("id_", "ed25519"), ".ssh", "shadow", "cookie",
        "session", "authorization", "bearer", "pwd", "key",
    ];
    private static readonly Dictionary<PublicDescriptionSourceId, PublicDescription> Descriptions =
        Entries.Select(entry => new PublicDescription(DescriptionId(entry), entry.Description))
            .DistinctBy(description => description.SourceId)
            .ToDictionary(description => description.SourceId);
    private static readonly Dictionary<string, string> BuiltInChineseDescriptions =
        new(StringComparer.Ordinal)
        {
            [$"{UbuntuReleaseUpgradeSource}\0do-release-upgrade"] = "将 Ubuntu 升级到最新版本",
            [$"{DockerSource}\0docker"] = "适用于容器的自给式运行时",
            [$"{DockerSource}\0attach"] = "连接到运行中容器的标准输入、输出和错误流",
            [$"{DockerSource}\0build"] = "使用 Dockerfile 构建镜像",
            [$"{DockerSource}\0commit"] = "根据容器的更改创建镜像",
            [$"{DockerSource}\0compose"] = "管理多容器应用",
            [$"{DockerSource}\0cp"] = "在容器和本机之间复制文件或目录",
            [$"{DockerSource}\0create"] = "创建容器",
            [$"{DockerSource}\0diff"] = "检查容器文件系统中的更改",
            [$"{DockerSource}\0events"] = "查看 Docker 实时事件",
            [$"{DockerSource}\0ps"] = "列出容器",
            [$"{DockerSource}\0stats"] = "显示容器实时资源占用",
            [$"{DockerSource}\0logs"] = "查看容器日志",
            [$"{DockerSource}\0inspect"] = "查看容器详情",
            [$"{DockerSource}\0restart"] = "重启容器",
            [$"{DockerSource}\0run"] = "创建并运行容器",
            [$"{DockerSource}\0stop"] = "停止容器",
            [$"{DockerSource}\0start"] = "启动容器",
            [$"{DockerComposeSource}\0docker-compose"] = "使用 Docker 定义和运行多容器应用程序",
            [$"{DockerComposeSource}\0up"] = "创建并启动服务",
            [$"{DockerComposeSource}\0down"] = "停止并移除服务",
            [$"{DockerComposeSource}\0ps"] = "列出项目容器",
            [$"{DockerComposeSource}\0logs"] = "查看服务日志",
            [$"{DigitalOceanSource}\0doctl"] = "官方 DigitalOcean 命令行界面 (CLI)",
            [$"{DogSource}\0dog"] = "命令行 DNS 客户端",
            [$"{DoggoSource}\0doggo"] = "面向人类的 DNS 客户端",
            [$"{DopplerSource}\0doppler"] = "官方 Doppler CLI",
            [$"{Dos2UnixSource}\0dos2unix"] = "DOS 到 Unix 文件格式转换器",
            [$"{GitSource}\0git"] = "分布式版本控制系统",
            [$"{GitSource}\0status"] = "显示工作区状态",
            [$"{GitSource}\0add"] = "将文件变更加入暂存区",
            [$"{GitSource}\0commit"] = "记录暂存区变更",
            [$"{GitSource}\0diff"] = "显示文件或提交差异",
            [$"{GitSource}\0log"] = "显示提交历史",
            [$"{GitSource}\0pull"] = "拉取并合并远端变更",
            [$"{GitSource}\0push"] = "推送本地变更到远端",
            [$"{GitSource}\0fetch"] = "下载远端对象和引用",
            [$"{GitSource}\0switch"] = "切换分支",
            [$"{GitSource}\0checkout"] = "切换分支或恢复文件",
            [$"{GitSource}\0branch"] = "列出或管理分支",
            [$"{GitSource}\0merge"] = "合并分支",
            [$"{GitSource}\0rebase"] = "重放提交到新基线",
            [$"{GitSource}\0stash"] = "暂存工作区变更",
            [$"{GitSource}\0restore"] = "恢复工作区文件",
            [$"{GitSource}\0reset"] = "重置当前分支或索引",
            [$"{GitSource}\0show"] = "显示对象内容",
            [$"{GitSource}\0tag"] = "列出或管理标签",
            [$"{PodmanSource}\0podman"] = "无守护进程的容器引擎",
            [$"{PodmanSource}\0ps"] = "列出容器",
            [$"{PodmanSource}\0run"] = "创建并运行容器",
            [$"{PodmanSource}\0logs"] = "查看容器日志",
            [$"{PodmanSource}\0inspect"] = "查看容器详情",
            [$"{PodmanSource}\0rm"] = "移除容器",
            [$"{ProcpsPsSource}\0ps"] = "报告当前进程状态",
            [$"{GnuDfSource}\0df"] = "报告文件系统空间用量",
            [$"{GnuDuSource}\0du"] = "估算文件和目录空间用量",
            [$"{GnuFindSource}\0find"] = "在目录树中查找文件",
            [$"{GnuTarSource}\0tar"] = "创建或展开归档文件",
            [$"{CurlSource}\0curl"] = "通过 URL 传输数据",
            [$"{OpenSshClientSource}\0ssh"] = "安全登录远程主机",
            [$"{OpenSshScpSource}\0scp"] = "通过 SSH 复制文件",
            [$"{AptSource}\0apt"] = "Debian 软件包管理器",
            [$"{AptSource}\0update"] = "刷新可用软件包索引",
            [$"{AptSource}\0upgrade"] = "升级已安装软件包",
            [$"{AptSource}\0install"] = "安装软件包",
            [$"{AptSource}\0remove"] = "移除软件包",
            [$"{AptSource}\0search"] = "搜索软件包",
            [$"{DnfSource}\0dnf"] = "Fedora 软件包管理器",
            [$"{DnfSource}\0install"] = "安装软件包",
            [$"{DnfSource}\0remove"] = "移除软件包",
            [$"{DnfSource}\0update"] = "更新软件包",
            [$"{DnfSource}\0search"] = "搜索软件包",
            [$"{DnfSource}\0info"] = "显示软件包信息",
            [$"{GnuLsSource}\0ls"] = "列出目录内容和文件详情",
            [$"{PosixCdSource}\0cd"] = "切换当前 Shell 目录",
            [$"{PosixPwdSource}\0pwd"] = "打印当前工作目录",
            [$"{GnuCatSource}\0cat"] = "将文件内容写入标准输出",
            [$"{GnuGrepSource}\0grep"] = "在输入中搜索匹配行",
            [$"{SystemdSystemctlSource}\0systemctl"] = "查询 systemd 单元和服务状态",
            [$"{SystemdJournalctlSource}\0journalctl"] = "读取 systemd 日志条目",
            [$"{Iproute2IpSource}\0ip"] = "查看网络接口地址和路由",
            [$"{ManDbManSource}\0man"] = "阅读参考手册页",
        };

    private static PublicDescriptionSourceId DescriptionId(Entry entry) => new(
        $"posix-v1:{entry.SourceId}:{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(entry.Description)))}");

    private static string? BuiltInChineseDescription(Entry entry) =>
        BuiltInChineseDescriptions.GetValueOrDefault($"{entry.SourceId}\0{entry.Value}");

    public static PublicDescription? FindPublicDescription(PublicDescriptionSourceId sourceId) =>
        Descriptions.GetValueOrDefault(sourceId);

    public static bool IsPublicInlineCompletionDraft(string draft)
    {
        if (string.IsNullOrEmpty(draft) || draft.Length > 96 ||
            draft[^1] == ' ' || draft.Any(char.IsControl))
        {
            return false;
        }

        var words = draft.Split(' ');
        if (words.Length is 0 or > 4 ||
            words.Any(static word => word.Length is 0 or > 48) ||
            draft.Any(static character => character != ' ' && !IsInlineTokenCharacter(character)))
        {
            return false;
        }

        var commands = PublicInlineCommands
            .Where(command => command.StartsWith(words[0], StringComparison.Ordinal))
            .ToArray();
        if (commands.Length == 0)
        {
            return false;
        }

        if (words.Length == 1)
        {
            return true;
        }

        for (var index = 1; index < words.Length; index++)
        {
            var word = words[index];
            var isFinalWord = index == words.Length - 1;
            if (ContainsSensitiveInlineToken(word) ||
                word is "." or ".." ||
                word.StartsWith('.'))
            {
                return false;
            }

            if (word.StartsWith('-'))
            {
                var subcommand = ResolvePublicInlineSubcommand(commands, words[1]);
                if (!commands.Any(command =>
                        IsPublicInlineOption(command, word, subcommand, isFinalWord)))
                {
                    return false;
                }

                continue;
            }

            if (index != 1 ||
                !commands.Any(command =>
                    IsPublicInlineSubcommand(command, word, isFinalWord)))
            {
                return false;
            }
        }

        return true;
    }

    private static string? ResolvePublicInlineSubcommand(
        string[] commands,
        string word)
    {
        return !word.StartsWith('-') &&
               commands.Any(command =>
                   IsPublicInlineSubcommand(command, word, isFinalWord: false))
            ? word
            : null;
    }

    private static bool IsPublicInlineSubcommand(
        string command,
        string word,
        bool isFinalWord)
    {
        var catalogMatches = GetSubcommands(command, word);
        if (catalogMatches.Count != 0)
        {
            return isFinalWord ||
                   catalogMatches.Any(candidate =>
                       string.Equals(candidate.InsertText, word, StringComparison.Ordinal));
        }

        return PublicInlineSubcommands.TryGetValue(command, out var subcommands) &&
               (isFinalWord
                   ? subcommands.Any(subcommand =>
                       subcommand.StartsWith(word, StringComparison.Ordinal))
                   : subcommands.Contains(word, StringComparer.Ordinal));
    }

    private static bool IsPublicInlineOption(
        string command,
        string word,
        string? subcommand,
        bool isFinalWord)
    {
        var catalogMatches = GetOptions(command, word, subcommand);
        if (catalogMatches.Count != 0)
        {
            return isFinalWord ||
                   catalogMatches.Any(candidate =>
                       string.Equals(candidate.InsertText, word, StringComparison.Ordinal));
        }

        return isFinalWord
            ? PublicInlineOptionNames.Any(option =>
                option.StartsWith(word, StringComparison.Ordinal))
            : PublicInlineOptionNames.Contains(word);
    }

    public static string[] GetInlineSuffixes(string draft)
    {
        if (draft.Length is 0 or > 96 || draft.Any(character => character != ' ' &&
            character != '-' && character != '=' && !char.IsAsciiLetterOrDigit(character)))
        {
            return [];
        }

        var words = draft.Split(' ');
        var command = words[0];
        if (command.Length == 0 || words.Skip(1).SkipLast(1).Any(word => word.Length == 0))
        {
            return [];
        }

        if (words.Length == 1)
        {
            return Suffixes(GetCommands(command), command);
        }

        if (!Commands.Any(entry => entry.Name == command))
        {
            return [];
        }

        string? subcommand = null;
        for (var index = 1; index < words.Length - 1; index++)
        {
            var word = words[index];
            if (word.StartsWith('-') && GetArgumentCandidates(command, word, subcommand).Any(candidate => candidate.InsertText == word))
            {
                continue;
            }

            if (index != 1 || !GetSubcommands(command, word).Any(candidate => candidate.InsertText == word))
            {
                return [];
            }

            subcommand = word;
        }

        var prefix = words[^1];
        if (prefix.Length == 0)
        {
            return [];
        }

        var candidates = prefix.StartsWith('-') ? GetArgumentCandidates(command, prefix, subcommand) :
            words.Length == 2 ? GetSubcommands(command, prefix) : [];
        return Suffixes(candidates, prefix);
    }

    private static IReadOnlyList<PosixCompletionCandidate> GetArgumentCandidates(string command, string prefix, string? subcommand)
    {
        var boundary = prefix.IndexOf('=');
        if (boundary <= 0)
        {
            return GetOptions(command, prefix, subcommand);
        }

        var option = prefix[..boundary];
        return GetOptionValues(command, option, prefix[(boundary + 1)..], subcommand)
            .Select(candidate => candidate with { InsertText = option + "=" + candidate.InsertText }).ToArray();
    }

    private static string[] Suffixes(IReadOnlyList<PosixCompletionCandidate> candidates, string prefix) =>
        candidates.Where(candidate => candidate.InsertText.Length > prefix.Length)
            .Select(candidate => candidate.InsertText[prefix.Length..]).Distinct().Take(8).ToArray();

    private static bool ContainsSensitiveInlineToken(string token) =>
        SensitiveInlineTokens.Any(sensitive =>
            token.Contains(sensitive, StringComparison.OrdinalIgnoreCase));

    private static bool IsInlineTokenCharacter(char character) =>
        char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.';

    /// <summary>Gets the public manual pages referenced by candidates.</summary>
    public static IReadOnlyList<PosixCompletionSource> Sources { get; } = CreateSources();

    /// <summary>Returns command candidates whose token starts with the isolated prefix.</summary>
    public static IReadOnlyList<PosixCompletionCandidate> GetCommands(string prefix)
    {
        ValidateToken(prefix, nameof(prefix), allowEmpty: true);
        return Query(entry =>
            entry.Kind == PosixCompletionKind.Command &&
            entry.Value.StartsWith(prefix, StringComparison.Ordinal));
    }

    /// <summary>Returns subcommands for an isolated command token.</summary>
    public static IReadOnlyList<PosixCompletionCandidate> GetSubcommands(string command, string prefix)
    {
        ValidateToken(command, nameof(command), allowEmpty: false);
        ValidateToken(prefix, nameof(prefix), allowEmpty: true);
        return Query(entry =>
            entry.Kind == PosixCompletionKind.Subcommand &&
            string.Equals(entry.Command, command, StringComparison.Ordinal) &&
            entry.Value.StartsWith(prefix, StringComparison.Ordinal));
    }

    /// <summary>Returns options valid for the isolated command and optional subcommand context.</summary>
    public static IReadOnlyList<PosixCompletionCandidate> GetOptions(
        string command,
        string prefix,
        string? subcommand = null)
    {
        ValidateToken(command, nameof(command), allowEmpty: false);
        ValidateToken(prefix, nameof(prefix), allowEmpty: true);
        ValidateOptionalToken(subcommand, nameof(subcommand));
        if (!IsKnownContext(command, subcommand))
        {
            return Array.Empty<PosixCompletionCandidate>();
        }

        return Query(entry =>
            entry.Kind == PosixCompletionKind.Option &&
            string.Equals(entry.Command, command, StringComparison.Ordinal) &&
            IsApplicable(entry, subcommand) &&
            entry.Value.StartsWith(prefix, StringComparison.Ordinal));
    }

    /// <summary>
    /// Returns enumerated value tokens for an option in the same context. Values are separate tokens and
    /// do not assert space-separated option syntax.
    /// </summary>
    public static IReadOnlyList<PosixCompletionCandidate> GetOptionValues(
        string command,
        string option,
        string prefix,
        string? subcommand = null)
    {
        ValidateToken(command, nameof(command), allowEmpty: false);
        ValidateToken(option, nameof(option), allowEmpty: false);
        ValidateToken(prefix, nameof(prefix), allowEmpty: true);
        ValidateOptionalToken(subcommand, nameof(subcommand));
        if (!IsKnownContext(command, subcommand))
        {
            return Array.Empty<PosixCompletionCandidate>();
        }

        return Query(entry =>
            entry.Kind == PosixCompletionKind.OptionValue &&
            string.Equals(entry.Command, command, StringComparison.Ordinal) &&
            string.Equals(entry.Option, option, StringComparison.Ordinal) &&
            IsApplicable(entry, subcommand) &&
            entry.Value.StartsWith(prefix, StringComparison.Ordinal));
    }

    private static IReadOnlyList<PosixCompletionCandidate> Query(Func<Entry, bool> predicate) =>
        Array.AsReadOnly(
            Entries
                .Where(predicate)
                .OrderBy(entry => entry.Value, StringComparer.Ordinal)
                .Select(entry => new PosixCompletionCandidate(
                    entry.Value,
                    entry.Value,
                    entry.Description,
                    entry.Kind,
                    entry.SourceId)
                {
                    DescriptionSource = DescriptionId(entry),
                    BuiltInChineseDescription = BuiltInChineseDescription(entry),
                })
                .ToArray());

    private static bool IsKnownContext(string command, string? subcommand)
    {
        var definition = Commands.FirstOrDefault(candidate =>
            string.Equals(candidate.Name, command, StringComparison.Ordinal));
        return definition is not null &&
               (subcommand is null ||
                definition.Subcommands.Any(candidate =>
                    string.Equals(candidate.Name, subcommand, StringComparison.Ordinal)));
    }

    private static bool IsApplicable(Entry entry, string? subcommand)
    {
        if (subcommand is null)
        {
            return entry.Scopes is null || entry.Scopes.Length == 0;
        }

        return entry.Scopes is null || entry.Scopes.Length == 0
            ? !entry.BeforeSubcommand
            : entry.Scopes.Contains(subcommand, StringComparer.Ordinal);
    }

    private static void ValidateOptionalToken(string? token, string parameterName)
    {
        if (token is not null)
        {
            ValidateToken(token, parameterName, allowEmpty: false);
        }
    }

    private static void ValidateToken(string? token, string parameterName, bool allowEmpty)
    {
        ArgumentNullException.ThrowIfNull(token, parameterName);
        if (token.Length == 0)
        {
            if (allowEmpty)
            {
                return;
            }

            throw new ArgumentException("A completion token must not be empty.", parameterName);
        }

        foreach (var character in token)
        {
            if (char.IsControl(character) ||
                char.IsWhiteSpace(character) ||
                CharUnicodeInfo.GetUnicodeCategory(character) == UnicodeCategory.Format)
            {
                throw new ArgumentException(
                    "A completion token fragment must not contain control, whitespace, or format characters.",
                    parameterName);
            }
        }
    }

    private static Option Opt(
        string name,
        string description,
        (string Name, string Description)[]? values = null,
        string[]? scopes = null,
        bool beforeSubcommand = false) =>
        new(
            name,
            description,
            values ?? Array.Empty<(string Name, string Description)>(),
            scopes ?? Array.Empty<string>(),
            beforeSubcommand);

    private static PosixCompletionSource Source(string id, string title, string url) =>
        new(id, title, new Uri(url, UriKind.Absolute));

    private static IReadOnlyList<PosixCompletionSource> CreateSources() =>
        Array.AsReadOnly(new[]
        {
            Source(PosixCdSource, "POSIX cd utility", "https://man7.org/linux/man-pages/man1/cd.1p.html"),
            Source(PosixPwdSource, "POSIX pwd utility", "https://man7.org/linux/man-pages/man1/pwd.1p.html"),
            Source(GnuLsSource, "GNU Coreutils ls", "https://man7.org/linux/man-pages/man1/ls.1.html"),
            Source(GnuCatSource, "GNU Coreutils cat", "https://man7.org/linux/man-pages/man1/cat.1.html"),
            Source(GnuGrepSource, "GNU grep", "https://man7.org/linux/man-pages/man1/grep.1.html"),
            Source(
                SystemdSystemctlSource,
                "systemd systemctl",
                "https://man7.org/linux/man-pages/man1/systemctl.1.html"),
            Source(
                SystemdJournalctlSource,
                "systemd journalctl",
                "https://man7.org/linux/man-pages/man1/journalctl.1.html"),
            Source(Iproute2IpSource, "iproute2 ip", "https://man7.org/linux/man-pages/man8/ip.8.html"),
            Source(ManDbManSource, "man-db man", "https://man7.org/linux/man-pages/man1/man.1.html"),
            Source(GitSource, "Git", "https://git-scm.com/docs/git"),
            Source(DockerSource, "Docker CLI", "https://docs.docker.com/reference/cli/docker/"),
            Source(
                DockerComposeSource,
                "Docker Compose",
                "https://docs.docker.com/reference/cli/docker/compose/"),
            Source(PodmanSource, "Podman", "https://docs.podman.io/en/latest/"),
            Source(DopplerSource, "Doppler CLI", "https://docs.doppler.com/docs/cli"),
            Source(
                DigitalOceanSource,
                "DigitalOcean CLI",
                "https://docs.digitalocean.com/reference/doctl/"),
            Source(DogSource, "dog", "https://dns.lookup.dog/"),
            Source(DoggoSource, "doggo", "https://doggo.mrkaran.dev/docs/"),
            Source(Dos2UnixSource, "dos2unix", "https://dos2unix.sourceforge.io/"),
            Source(
                UbuntuReleaseUpgradeSource,
                "do-release-upgrade",
                "https://manpages.ubuntu.com/manpages/noble/man8/do-release-upgrade.8.html"),
            Source(ProcpsPsSource, "procps ps", "https://man7.org/linux/man-pages/man1/ps.1.html"),
            Source(GnuDfSource, "GNU Coreutils df", "https://man7.org/linux/man-pages/man1/df.1.html"),
            Source(GnuDuSource, "GNU Coreutils du", "https://man7.org/linux/man-pages/man1/du.1.html"),
            Source(GnuFindSource, "GNU find", "https://man7.org/linux/man-pages/man1/find.1.html"),
            Source(GnuTarSource, "GNU tar", "https://man7.org/linux/man-pages/man1/tar.1.html"),
            Source(CurlSource, "curl", "https://curl.se/docs/manpage.html"),
            Source(
                OpenSshClientSource,
                "OpenSSH ssh",
                "https://man.openbsd.org/ssh.1"),
            Source(
                OpenSshScpSource,
                "OpenSSH scp",
                "https://man.openbsd.org/scp.1"),
            Source(AptSource, "apt", "https://manpages.debian.org/bookworm/apt/apt.8.en.html"),
            Source(DnfSource, "dnf", "https://dnf.readthedocs.io/en/latest/command_ref.html"),
        });

    private static Command[] CreateCommands() =>
    [
        new(
            "ls",
            "List directory entries and file details.",
            GnuLsSource,
            [],
            [
                Opt("-a", "Include entries whose names begin with a dot."),
                Opt("-d", "List directories themselves, not their contents."),
                Opt("-h", "Print sizes in human-readable units."),
                Opt("-l", "Use the long listing format."),
                Opt("-r", "Reverse the current sort order."),
                Opt("-R", "List subdirectories recursively."),
                Opt("-t", "Sort by modification time, newest first."),
                Opt("--color", "Control when colorized output is used.", ColorValues),
            ]),
        new(
            "cd",
            "Change the current shell directory.",
            PosixCdSource,
            [],
            [
                Opt("-L", "Follow symbolic links while resolving the target."),
                Opt("-P", "Use the physical directory path."),
            ]),
        new(
            "pwd",
            "Print the current working directory.",
            PosixPwdSource,
            [],
            [
                Opt("-L", "Print the logical working directory."),
                Opt("-P", "Print the physical working directory."),
            ]),
        new(
            "cat",
            "Write file contents to standard output.",
            GnuCatSource,
            [],
            [
                Opt("-A", "Show line ends, tabs, and other nonprinting characters."),
                Opt("-b", "Number nonblank output lines."),
                Opt("-n", "Number every output line."),
                Opt("-s", "Collapse repeated blank lines."),
            ]),
        new(
            "grep",
            "Search input lines for matching patterns.",
            GnuGrepSource,
            [],
            [
                Opt("-c", "Print a count of matching lines per file."),
                Opt("-E", "Use extended regular expressions."),
                Opt("-F", "Treat patterns as fixed strings."),
                Opt("-i", "Ignore case in patterns and input."),
                Opt("-l", "Print only names of files with matches."),
                Opt("-n", "Prefix matching lines with line numbers."),
                Opt("-r", "Search directories recursively."),
                Opt("-v", "Select lines that do not match."),
                Opt("--color", "Control when matched text is colorized.", ColorValues),
            ]),
        new(
            "systemctl",
            "Query systemd units and service state.",
            SystemdSystemctlSource,
            [
                ("status", "Show the current state of one or more units."),
                ("show", "Show properties of one or more units."),
                ("cat", "Print unit files and drop-in fragments."),
                ("list-units", "List units currently loaded in memory."),
                ("list-unit-files", "List installed unit files."),
                ("is-active", "Report whether units are active."),
                ("is-enabled", "Report whether units are enabled."),
                ("is-failed", "Report whether units have failed."),
            ],
            [
                Opt("--no-pager", "Do not send output through a pager."),
                Opt(
                    "--no-legend",
                    "Do not print column headers or footers.",
                    scopes: ["list-units", "list-unit-files"]),
                Opt(
                    "--all",
                    "Include inactive units or all unit files.",
                    scopes: ["list-units", "list-unit-files"]),
                Opt("--failed", "Show only units that have failed.", scopes: ["list-units"]),
                Opt(
                    "--type",
                    "Limit units to the given unit type.",
                    SystemdUnitTypeValues,
                    ["list-units", "list-unit-files"]),
            ]),
        new(
            "journalctl",
            "Read entries from the systemd journal.",
            SystemdJournalctlSource,
            [],
            [
                Opt("-u", "Show entries for the given unit."),
                Opt("-n", "Show the most recent number of entries."),
                Opt("-f", "Print new entries as they arrive."),
                Opt("-b", "Show entries from a selected boot."),
                Opt("-k", "Show kernel messages."),
                Opt("-p", "Show entries at or above a priority.", JournalPriorityValues),
                Opt("-o", "Select the entry output format.", JournalOutputValues),
                Opt("--since", "Show entries at or after the given time."),
                Opt("--until", "Show entries at or before the given time."),
                Opt("--no-pager", "Do not send output through a pager."),
                Opt("--utc", "Display timestamps in UTC."),
            ]),
        new(
            "ip",
            "Inspect network interfaces, addresses, and routes.",
            Iproute2IpSource,
            [
                ("address", "Show IP addresses assigned to interfaces."),
                ("link", "Show network interfaces."),
                ("route", "Show the routing table."),
                ("neighbor", "Show the neighbor cache."),
            ],
            [
                Opt("-4", "Use IPv4.", beforeSubcommand: true),
                Opt("-6", "Use IPv6.", beforeSubcommand: true),
                Opt("-br", "Use brief output.", beforeSubcommand: true),
                Opt("-j", "Use JSON output.", beforeSubcommand: true),
                Opt("-o", "Print each record on one line.", beforeSubcommand: true),
                Opt("-s", "Show statistics.", beforeSubcommand: true),
            ]),
        new(
            "man",
            "Read reference manual pages.",
            ManDbManSource,
            [],
            [
                Opt("-a", "Show all matching manual pages."),
                Opt("-k", "Search manual page names and descriptions."),
                Opt("-L", "Use the given locale."),
                Opt("-w", "Print manual page locations instead of content."),
            ]),
        new(
            "do-release-upgrade",
            "Upgrade Ubuntu to the latest release.",
            UbuntuReleaseUpgradeSource,
            [],
            [
                Opt("-f", "Use the frontend named by the argument.", beforeSubcommand: true),
            ]),
        new(
            "docker",
            "Run and manage containers with the Docker engine.",
            DockerSource,
            [
                ("attach", "Attach local streams to a running container."),
                ("build", "Build an image from a Dockerfile."),
                ("commit", "Create an image from changes to a container."),
                ("compose", "Manage multi-container applications."),
                ("cp", "Copy files between a container and the local filesystem."),
                ("create", "Create a container."),
                ("diff", "Inspect changes to a container filesystem."),
                ("events", "Read events from the Docker daemon."),
                ("ps", "List containers."),
                ("stats", "Display container resource usage."),
                ("inspect", "Display detailed container metadata."),
                ("logs", "Read container logs."),
                ("restart", "Restart a container."),
                ("run", "Create and run a container."),
                ("stop", "Stop a running container."),
                ("start", "Start a stopped container."),
                ("images", "List images."),
                ("pull", "Download an image."),
                ("exec", "Run a command in a container."),
            ],
            [
                Opt("--all", "Show all containers.", scopes: ["ps"]),
                Opt("--format", "Format command output.", scopes: ["ps", "stats"]),
                Opt("--no-stream", "Print one resource sample.", scopes: ["stats"]),
                Opt("--no-stdin", "Do not attach standard input.", scopes: ["attach"]),
                Opt("--file", "Select the Dockerfile.", scopes: ["build"]),
                Opt("--no-cache", "Build without cached layers.", scopes: ["build"]),
                Opt("--message", "Set the commit message.", scopes: ["commit"]),
                Opt("--archive", "Preserve file ownership.", scopes: ["cp"]),
                Opt("--name", "Assign a container name.", scopes: ["create", "run"]),
                Opt("--since", "Start at the specified time.", scopes: ["events", "logs"]),
                Opt("--no-trunc", "Do not truncate output.", scopes: ["ps"]),
                Opt("--tail", "Show the most recent log lines.", scopes: ["logs"]),
                Opt("--follow", "Continue streaming output.", scopes: ["logs"]),
            ]),
        new(
            "docker-compose",
            "Define and run multi-container applications.",
            DockerComposeSource,
            [
                ("up", "Create and start services."),
                ("down", "Stop and remove services."),
                ("ps", "List project containers."),
                ("logs", "Read service logs."),
                ("restart", "Restart services."),
                ("build", "Build service images."),
                ("config", "Render the project configuration."),
            ],
            [
                Opt("-f", "Use a Compose configuration file.", beforeSubcommand: true),
                Opt("-p", "Set the project name.", beforeSubcommand: true),
                Opt("--detach", "Run services in the background.", scopes: ["up"]),
                Opt("--build", "Build images before starting.", scopes: ["up"]),
                Opt("--volumes", "Remove named volumes.", scopes: ["down"]),
                Opt("--follow", "Continue streaming logs.", scopes: ["logs"]),
            ]),
        new(
            "doctl",
            "Run the official DigitalOcean command line interface.",
            DigitalOceanSource,
            [
                ("compute", "Manage compute resources."),
                ("kubernetes", "Manage Kubernetes clusters."),
                ("databases", "Manage managed databases."),
                ("account", "Read account details."),
                ("auth", "Manage authentication."),
            ],
            [
                Opt("--access-token", "Use the supplied API token.", beforeSubcommand: true),
                Opt("--output", "Select the output format.", beforeSubcommand: true),
            ]),
        new(
            "dog",
            "Query DNS records from the command line.",
            DogSource,
            [],
            [
                Opt("--json", "Print JSON output."),
                Opt("--short", "Print only answer values."),
                Opt("--time", "Print query timing."),
                Opt("--type", "Select a DNS record type."),
            ]),
        new(
            "doggo",
            "Query DNS records with human-friendly output.",
            DoggoSource,
            [],
            [
                Opt("--json", "Print JSON output."),
                Opt("--short", "Print only answer values."),
                Opt("--all", "Query all common record types."),
                Opt("--time", "Print query timing."),
                Opt("--protocol", "Select the DNS transport."),
                Opt("--nameserver", "Use the supplied DNS server."),
            ]),
        new(
            "doppler",
            "Manage secrets with the official Doppler CLI.",
            DopplerSource,
            [
                ("configure", "Configure the CLI."),
                ("secrets", "Manage project secrets."),
                ("run", "Run a command with injected secrets."),
                ("login", "Authenticate the CLI."),
                ("setup", "Initialize a project."),
            ],
            [
                Opt("--project", "Select the project.", beforeSubcommand: true),
                Opt("--config", "Select the configuration.", beforeSubcommand: true),
                Opt("--json", "Print JSON output."),
            ]),
        new(
            "dos2unix",
            "Convert text files from DOS to Unix line endings.",
            Dos2UnixSource,
            [],
            [
                Opt("-k", "Keep the original file timestamp."),
                Opt("-n", "Write a new output file."),
                Opt("-q", "Use quiet mode."),
                Opt("--keepdate", "Keep the original file timestamp."),
                Opt("--newfile", "Write a new output file."),
            ]),
        new(
            "git",
            "Track source changes with the Git version control system.",
            GitSource,
            [
                ("status", "Show working tree status."),
                ("add", "Add file changes to the index."),
                ("commit", "Record indexed changes."),
                ("diff", "Show changes between revisions."),
                ("log", "Show commit history."),
                ("pull", "Fetch and integrate remote changes."),
                ("push", "Update remote refs."),
                ("fetch", "Download remote objects and refs."),
                ("switch", "Switch branches."),
                ("checkout", "Switch branches or restore files."),
                ("branch", "List or manage branches."),
                ("merge", "Join development histories."),
                ("rebase", "Reapply commits on another base."),
                ("stash", "Save working tree changes temporarily."),
                ("restore", "Restore working tree files."),
                ("reset", "Reset the current branch or index."),
                ("show", "Show object contents."),
                ("tag", "List or manage tags."),
            ],
            [
                Opt("--version", "Print the Git version."),
                Opt("--help", "Show command help."),
                Opt("--no-pager", "Do not pipe output through a pager.", beforeSubcommand: true),
                Opt("--oneline", "Use one line per commit.", scopes: ["log"]),
                Opt("--graph", "Draw a commit graph.", scopes: ["log"]),
                Opt("--stat", "Show a diffstat.", scopes: ["diff", "show"]),
                Opt("--cached", "Inspect the index.", scopes: ["diff"]),
                Opt("--short", "Use short status output.", scopes: ["status"]),
            ]),
        new(
            "podman",
            "Run and manage containers without a daemon.",
            PodmanSource,
            [
                ("ps", "List containers."),
                ("run", "Create and run a container."),
                ("logs", "Read container logs."),
                ("inspect", "Display container metadata."),
                ("rm", "Remove a container."),
                ("images", "List images."),
                ("pull", "Download an image."),
                ("exec", "Run a command in a container."),
            ],
            [
                Opt("--all", "Show all containers.", scopes: ["ps"]),
                Opt("--format", "Format command output.", scopes: ["ps"]),
                Opt("--follow", "Continue streaming output.", scopes: ["logs"]),
                Opt("--name", "Assign a container name.", scopes: ["run"]),
                Opt("--detach", "Run the container in the background.", scopes: ["run"]),
            ]),
        new(
            "ps",
            "Report process status.",
            ProcpsPsSource,
            [],
            [
                Opt("-e", "Show every process."),
                Opt("-f", "Use full-format output."),
                Opt("-u", "Show processes for a user."),
                Opt("-o", "Select output fields."),
                Opt("--sort", "Sort by a process field."),
                Opt("--no-headers", "Omit column headers."),
            ]),
        new(
            "df",
            "Report file system space usage.",
            GnuDfSource,
            [],
            [
                Opt("-a", "Include pseudo file systems."),
                Opt("-h", "Print human-readable sizes."),
                Opt("-i", "Show inode usage."),
                Opt("-T", "Show file system types."),
                Opt("--output", "Select output fields."),
            ]),
        new(
            "du",
            "Estimate file and directory space usage.",
            GnuDuSource,
            [],
            [
                Opt("-a", "Write counts for all files."),
                Opt("-h", "Print human-readable sizes."),
                Opt("-s", "Print only a total for each argument."),
                Opt("-d", "Limit directory recursion depth."),
                Opt("-x", "Stay on one file system."),
            ]),
        new(
            "find",
            "Search for files in a directory hierarchy.",
            GnuFindSource,
            [],
            [
                Opt("-name", "Match the file name pattern."),
                Opt("-type", "Select a file type."),
                Opt("-maxdepth", "Limit directory depth."),
                Opt("-mtime", "Select by modification time."),
                Opt("-size", "Select by file size."),
                Opt("-exec", "Run a command for each match."),
            ]),
        new(
            "tar",
            "Create or extract archive files.",
            GnuTarSource,
            [],
            [
                Opt("-c", "Create an archive."),
                Opt("-x", "Extract an archive."),
                Opt("-t", "List archive contents."),
                Opt("-f", "Use the named archive file."),
                Opt("-v", "Print processed files."),
                Opt("-z", "Use gzip compression."),
                Opt("-J", "Use xz compression."),
                Opt("--exclude", "Exclude matching files."),
                Opt("-C", "Change directory before processing."),
            ]),
        new(
            "curl",
            "Transfer data from or to a URL.",
            CurlSource,
            [],
            [
                Opt("-I", "Fetch response headers only."),
                Opt("-L", "Follow redirects."),
                Opt("-X", "Select the HTTP request method."),
                Opt("--request", "Select the HTTP request method."),
                Opt("-H", "Add a request header."),
                Opt("--header", "Add a request header."),
                Opt("-o", "Write output to a file."),
                Opt("--output", "Write output to a file."),
                Opt("-s", "Use silent mode."),
                Opt("--silent", "Use silent mode."),
                Opt("--fail", "Fail on HTTP errors."),
                Opt("--compressed", "Request compressed response data."),
            ]),
        new(
            "ssh",
            "Open a secure shell connection to a remote host.",
            OpenSshClientSource,
            [],
            [
                Opt("-p", "Select the remote port."),
                Opt("-i", "Select an identity file."),
                Opt("-J", "Connect through a jump host."),
                Opt("-L", "Forward a local port."),
                Opt("-R", "Forward a remote port."),
                Opt("-N", "Do not run a remote command."),
                Opt("-v", "Print verbose connection diagnostics."),
                Opt("-o", "Set an OpenSSH option."),
            ]),
        new(
            "scp",
            "Copy files between hosts over SSH.",
            OpenSshScpSource,
            [],
            [
                Opt("-P", "Select the remote port."),
                Opt("-r", "Copy directories recursively."),
                Opt("-p", "Preserve file timestamps and modes."),
                Opt("-i", "Select an identity file."),
                Opt("-J", "Connect through a jump host."),
            ]),
        new(
            "apt",
            "Manage Debian packages.",
            AptSource,
            [
                ("update", "Refresh package indexes."),
                ("upgrade", "Upgrade installed packages."),
                ("install", "Install packages."),
                ("remove", "Remove packages."),
                ("search", "Search package names and descriptions."),
                ("show", "Show package details."),
                ("list", "List packages."),
            ],
            [
                Opt("-y", "Assume yes for prompts."),
                Opt("--no-install-recommends", "Do not install recommended packages."),
                Opt("--only-upgrade", "Upgrade only installed packages.", scopes: ["install"]),
            ]),
        new(
            "dnf",
            "Manage Fedora packages.",
            DnfSource,
            [
                ("install", "Install packages."),
                ("remove", "Remove packages."),
                ("update", "Update installed packages."),
                ("upgrade", "Upgrade installed packages."),
                ("search", "Search package metadata."),
                ("info", "Show package details."),
                ("list", "List packages."),
                ("clean", "Clean package caches."),
            ],
            [
                Opt("-y", "Assume yes for prompts."),
                Opt("--best", "Require the best available package version."),
                Opt("--refresh", "Refresh metadata before the operation."),
            ]),
    ];

    private static IEnumerable<Entry> EnumerateEntries()
    {
        foreach (var command in Commands)
        {
            yield return new Entry(
                command.Name,
                command.Description,
                PosixCompletionKind.Command,
                command.SourceId);

            foreach (var (name, description) in command.Subcommands)
            {
                yield return new Entry(
                    name,
                    description,
                    PosixCompletionKind.Subcommand,
                    command.SourceId,
                    command.Name);
            }

            foreach (var option in command.Options)
            {
                yield return new Entry(
                    option.Name,
                    option.Description,
                    PosixCompletionKind.Option,
                    command.SourceId,
                    command.Name,
                    Scopes: option.Scopes,
                    BeforeSubcommand: option.BeforeSubcommand);

                foreach (var (name, description) in option.Values)
                {
                    yield return new Entry(
                        name,
                        description,
                        PosixCompletionKind.OptionValue,
                        command.SourceId,
                        command.Name,
                        option.Name,
                        option.Scopes,
                        option.BeforeSubcommand);
                }
            }
        }
    }

    private sealed record Command(
        string Name,
        string Description,
        string SourceId,
        (string Name, string Description)[] Subcommands,
        Option[] Options);

    private sealed record Option(
        string Name,
        string Description,
        (string Name, string Description)[] Values,
        string[] Scopes,
        bool BeforeSubcommand);

    private sealed record Entry(
        string Value,
        string Description,
        PosixCompletionKind Kind,
        string SourceId,
        string? Command = null,
        string? Option = null,
        string[]? Scopes = null,
        bool BeforeSubcommand = false);
}
