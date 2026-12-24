using System.Globalization;
using NestDeck.Core.Hosts;
using NestDeck.Core.Importing;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using YamlDotNet.RepresentationModel;

namespace NestDeck.Importers;

internal static class TabbyConfigImporter
{
    private const int MaxYamlDepth = 64;
    private const int MaxYamlNodes = 100_000;
    private const string PasswordAuthentication = "password";
    private const string PasswordField = PasswordAuthentication;

    private static readonly string[] RouteFields =
    [
        "jumpHost",
        "proxyCommand",
        "socksProxyHost",
        "socksProxyPort",
        "httpProxyHost",
        "httpProxyPort"
    ];

    public static IReadOnlyList<ImportCandidate> Parse(
        string text,
        string sourceName)
    {
        ArgumentNullException.ThrowIfNull(text);

        var content = text.Length > 0 && text[0] == '\uFEFF' ? text[1..] : text;
        var sourceLocation = new ImportSourceLocation(sourceName);
        if (string.IsNullOrWhiteSpace(content))
        {
            throw new ImportFormatException(
                "tabby-config-empty",
                "Tabby 配置文件为空",
                sourceLocation);
        }

        if (LoadYaml(content, sourceLocation) is not YamlMappingNode root)
        {
            throw InvalidConfig(sourceLocation);
        }

        if (TryGet(root, "encrypted", out var encryptedNode) &&
            !IsNull(encryptedNode))
        {
            if (!TryBoolean(encryptedNode, out var encrypted))
            {
                throw InvalidConfig(sourceLocation);
            }

            if (encrypted)
            {
                throw new ImportFormatException(
                    "tabby-config-encrypted",
                    "Tabby 配置已加密，解锁并导出明文配置后再导入",
                    sourceLocation);
            }
        }

        if (!TryGet(root, "profiles", out var profilesNode) ||
            IsNull(profilesNode))
        {
            throw new ImportFormatException(
                "tabby-profiles-missing",
                "Tabby 配置中没有 profile",
                sourceLocation);
        }

        if (profilesNode is not YamlSequenceNode profiles)
        {
            throw InvalidConfig(sourceLocation);
        }

        TryGet(root, "profileDefaults", out var providerDefaults);
        var groups = GroupIndex.Build(root);
        var candidates = new List<ImportCandidate>();

        for (var index = 0; index < profiles.Children.Count; index++)
        {
            var profile = profiles.Children[index];
            if (profile is not YamlMappingNode profileMapping)
            {
                throw InvalidConfig(new ImportSourceLocation(
                    sourceName,
                    Line(profile)));
            }

            if (!IsSshProfile(profileMapping))
            {
                continue;
            }

            candidates.Add(ParseSshProfile(
                profileMapping,
                index,
                sourceName,
                providerDefaults,
                groups));
        }

        return candidates;
    }

    private static YamlNode LoadYaml(
        string content,
        ImportSourceLocation location)
    {
        ValidateYaml(content, location);

        try
        {
            var stream = new YamlStream();
            stream.Load(new StringReader(content));
            if (stream.Documents.Count != 1)
            {
                throw InvalidConfig(location);
            }

            return stream.Documents[0].RootNode;
        }
        catch (YamlException exception)
            when (exception.Message.Contains(
                "duplicate key",
                StringComparison.OrdinalIgnoreCase))
        {
            throw new ImportFormatException(
                "tabby-yaml-duplicate-key",
                "Tabby 配置包含重复键",
                location);
        }
        catch (YamlException)
        {
            throw InvalidConfig(location);
        }
        catch (ArgumentException)
        {
            throw InvalidConfig(location);
        }
    }

    private static void ValidateYaml(
        string content,
        ImportSourceLocation location)
    {
        try
        {
            var parser = new Parser(new StringReader(content));
            var documents = 0;
            var nodes = 0;
            var depth = 0;

            while (parser.MoveNext())
            {
                switch (parser.Current)
                {
                    case DocumentStart:
                        documents++;
                        if (documents > 1)
                        {
                            throw new ImportFormatException(
                                "tabby-yaml-document-limit",
                                "Tabby 配置只能包含一个 YAML 文档",
                                location);
                        }

                        break;

                    case Scalar { IsKey: true, Value: "<<" }:
                        throw new ImportFormatException(
                            "tabby-yaml-merge-unsupported",
                            "Tabby 配置不支持 YAML merge",
                            location);

                    case NodeEvent node when !node.Tag.IsEmpty:
                        throw new ImportFormatException(
                            "tabby-yaml-tag-unsupported",
                            "Tabby 配置包含不支持的 YAML 标签",
                            location);

                    case AnchorAlias:
                        throw new ImportFormatException(
                            "tabby-yaml-alias-unsupported",
                            "Tabby 配置不支持 YAML 别名",
                            location);

                    case Scalar:
                        nodes++;
                        break;

                    case MappingStart:
                    case SequenceStart:
                        nodes++;
                        depth++;
                        if (depth > MaxYamlDepth)
                        {
                            throw new ImportFormatException(
                                "tabby-yaml-depth-limit",
                                "Tabby 配置嵌套层级超过限制",
                                location);
                        }

                        break;

                    case MappingEnd:
                    case SequenceEnd:
                        depth = Math.Max(0, depth - 1);
                        break;
                }

                if (nodes > MaxYamlNodes)
                {
                    throw new ImportFormatException(
                        "tabby-yaml-node-limit",
                        "Tabby 配置节点数量超过限制",
                        location);
                }
            }

            if (documents != 1)
            {
                throw InvalidConfig(location);
            }
        }
        catch (YamlException)
        {
            throw InvalidConfig(location);
        }
    }

    private static ImportCandidate ParseSshProfile(
        YamlMappingNode profile,
        int index,
        string sourceName,
        YamlNode? globalDefaults,
        GroupIndex groups)
    {
        var diagnostics = new List<ImportDiagnostic>();
        var pending = new List<string>();
        var ignored = new List<string>();
        var blocked = false;
        var credentials = ImportCredentialPresence.None;
        var profileIdValid =
            TryReadOptionalString(profile, "id", out var profileId) &&
            ImportSourceKey.IsValidRecordId(profileId);
        var location = new ImportSourceLocation(
            sourceName,
            Line(profile),
            profileIdValid ? profileId : $"profile[{index + 1}]");

        void Block(string code, string message, string? field = null)
        {
            blocked = true;
            if (field is not null)
            {
                ignored.Add(field);
            }

            diagnostics.Add(ImportCandidateFactory.Error(
                code,
                message,
                location));
        }

        if (TryGet(profile, "id", out _) && !profileIdValid)
        {
            Block(
                "tabby-profile-id-invalid",
                "Tabby profile ID 缺失或无效");
        }

        var name = string.Empty;
        if (!TryReadOptionalString(profile, "name", out name))
        {
            Block("tabby-name-invalid", "Tabby profile 名称类型无效");
        }

        var groupPath = string.Empty;
        GroupDefinition? directGroup = null;
        if (TryGet(profile, "group", out var groupNode) &&
            !IsNull(groupNode))
        {
            if (!TryText(groupNode, out var groupId) ||
                string.IsNullOrWhiteSpace(groupId))
            {
                Block("tabby-group-invalid", "Tabby 主机组引用类型无效");
            }
            else
            {
                var resolution = groups.Resolve(groupId.Trim());
                if (resolution.ErrorCode is not null)
                {
                    Block(
                        resolution.ErrorCode,
                        resolution.Message ?? "Tabby 主机组无法解析",
                        "group");
                }
                else
                {
                    groupPath = resolution.Path;
                    directGroup = resolution.Group;
                }
            }
        }

        if (!TryReadSshDefaults(globalDefaults, out var globalOptions))
        {
            Block(
                "tabby-defaults-unsupported",
                "Tabby 全局 SSH 默认配置无效",
                "defaults");
        }

        if (!TryReadSshDefaults(directGroup?.Defaults, out var groupOptions))
        {
            Block(
                "tabby-defaults-unsupported",
                "Tabby 分组 SSH 默认配置无效",
                "defaults");
        }

        YamlMappingNode? profileOptions = null;
        if (TryGet(profile, "options", out var optionsNode) &&
            !IsNull(optionsNode))
        {
            if (optionsNode is YamlMappingNode optionsMapping)
            {
                profileOptions = optionsMapping;
            }
            else
            {
                Block("tabby-options-invalid", "Tabby SSH 选项类型无效");
            }
        }

        // Tabby applies global, immediate-group, then profile options; parent groups only form the path.
        // See project/motty/internal/sessionimport/tabby.go, decodeTabbyOptions.
        var options = MergeOptions(globalOptions, groupOptions, profileOptions);

        var authentication = AuthenticationKind.Auto;
        if (!TryGet(options, "auth", out var authNode) ||
            IsNull(authNode))
        {
            Block(
                "tabby-authentication-auto-unsupported",
                "Tabby 自动认证无法迁移");
        }
        else if (!TryText(authNode, out var auth) || auth.Length == 0)
        {
            Block(
                "tabby-authentication-invalid",
                "Tabby 认证字段类型无效");
        }
        else
        {
            switch (auth)
            {
                case "publicKey":
                    authentication = AuthenticationKind.PublicKey;
                    break;
                case PasswordAuthentication:
                    authentication = AuthenticationKind.Password;
                    break;
                default:
                    Block(
                        "tabby-authentication-unsupported",
                        "Tabby 认证方式尚未支持",
                        "authentication");
                    break;
            }
        }

        var privateKeys = Array.Empty<string>();
        var privateKeysValid = true;
        if (!TryReadPrivateKeys(options, out privateKeys))
        {
            privateKeysValid = false;
            Block("tabby-key-invalid", "Tabby 私钥列表类型无效");
        }

        var privateKeyReference = string.Empty;
        if (privateKeys.Length > 1)
        {
            Block(
                "tabby-key-multiple",
                "Tabby 配置包含多个私钥，无法确定唯一密钥引用",
                "privateKey");
        }
        else if (privateKeys.Length == 1)
        {
            if (authentication == AuthenticationKind.Password)
            {
                Block(
                    "tabby-authentication-conflict",
                    "Tabby 密码认证与私钥引用冲突",
                    "privateKey");
            }
            else if (!TryMapPrivateKey(privateKeys[0], out var keyPath))
            {
                Block(
                    "tabby-key-unsupported",
                    "Tabby 私钥引用格式不受支持",
                    "privateKey");
            }
            else
            {
                privateKeyReference = keyPath;
            }
        }
        else if (privateKeysValid &&
                 authentication == AuthenticationKind.PublicKey)
        {
            pending.Add("privateKey");
            diagnostics.Add(ImportCandidateFactory.Warning(
                "private-key-required",
                "需要重新选择 Tabby 私钥",
                location));
        }

        if (TryGet(options, PasswordField, out var passwordNode) &&
            !IsNull(passwordNode))
        {
            credentials |= ImportCredentialPresence.Password;
            ignored.Add("credential");
            diagnostics.Add(ImportCandidateFactory.Warning(
                "credential-migration-disabled",
                "Tabby 保存的密码不会读取，请在连接时重新输入",
                location));
        }

        ValidateRoutes(
            options,
            location,
            diagnostics,
            ignored,
            ref blocked);
        ValidateCollectionOption(
            options,
            "scripts",
            "command-not-executed",
            "Tabby 登录脚本不会执行",
            location,
            diagnostics,
            ignored,
            ref blocked);
        ValidateCollectionOption(
            options,
            "forwardedPorts",
            "tabby-forwarding-ignored",
            "Tabby 端口转发不会迁移",
            location,
            diagnostics,
            ignored,
            ref blocked);

        var address = string.Empty;
        if (!TryReadOptionalString(options, "host", out address))
        {
            Block("tabby-host-invalid", "Tabby 主机地址类型无效");
        }

        var username = string.Empty;
        if (!TryReadOptionalString(options, "user", out username))
        {
            Block("tabby-user-invalid", "Tabby 登录名类型无效");
        }

        var port = 22;
        if (!TryReadPort(options, out port))
        {
            port = 0;
        }

        var host = new HostProfile
        {
            Name = name,
            Address = address,
            Port = port,
            Username = username,
            Protocol = ConnectionProtocol.Ssh,
            GroupPath = groupPath,
            PrivateKeyReference = privateKeyReference.Length == 0
                ? null
                : privateKeyReference,
            SshOptions = new SshOptions
            {
                AuthenticationMethod = authentication == AuthenticationKind.PublicKey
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
            credentials,
            blocked) with
        {
            StableSourceKey = profileIdValid
                ? ImportSourceKey.TryCreate(ImportFormat.Tabby, profileId)
                : null
        };
    }

    private static bool IsSshProfile(YamlMappingNode profile)
    {
        return TryGet(profile, "type", out var typeNode) &&
               TryText(typeNode, out var type) &&
               string.Equals(type, "ssh", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryReadOptionalString(
        YamlMappingNode mapping,
        string key,
        out string value)
    {
        value = string.Empty;
        if (!TryGet(mapping, key, out var node) || IsNull(node))
        {
            return true;
        }

        return TryText(node, out value);
    }

    private static bool TryReadPort(
        YamlMappingNode options,
        out int port)
    {
        port = 22;
        if (!TryGet(options, "port", out var node) || IsNull(node))
        {
            return true;
        }

        if (node is YamlScalarNode scalar &&
            int.TryParse(
                scalar.Value,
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

    private static bool TryReadPrivateKeys(
        YamlMappingNode options,
        out string[] privateKeys)
    {
        privateKeys = Array.Empty<string>();
        if (!TryGet(options, "privateKeys", out var node) ||
            IsNull(node))
        {
            return true;
        }

        if (node is not YamlSequenceNode sequence)
        {
            return false;
        }

        var keys = new List<string>();
        foreach (var child in sequence.Children)
        {
            if (!TryText(child, out var key) ||
                string.IsNullOrWhiteSpace(key))
            {
                return false;
            }

            keys.Add(key.Trim());
        }

        privateKeys = keys.ToArray();
        return true;
    }

    private static bool TryMapPrivateKey(string value, out string path)
    {
        path = string.Empty;
        var trimmed = value.Trim();
        if (trimmed.Length == 0 || trimmed.Any(char.IsControl))
        {
            return false;
        }

        if (trimmed.StartsWith("file://", StringComparison.Ordinal))
        {
            // Tabby prefixes the literal native path; it is not URL-escaped.
            trimmed = trimmed[7..];
        }
        else if (trimmed.Contains("://", StringComparison.Ordinal))
        {
            return false;
        }

        if (!ImportKeyPath.TryNormalize(trimmed, relativeToHome: false, out var normalized))
        {
            return false;
        }

        path = normalized!;
        return true;
    }

    private static void ValidateRoutes(
        YamlMappingNode options,
        ImportSourceLocation location,
        ICollection<ImportDiagnostic> diagnostics,
        ICollection<string> ignored,
        ref bool blocked)
    {
        foreach (var field in RouteFields)
        {
            if (!TryGet(options, field, out var node) || IsNull(node))
            {
                continue;
            }

            var isText = TryText(node, out var value);
            if (isText && string.IsNullOrWhiteSpace(value))
            {
                continue;
            }

            blocked = true;
            ignored.Add("route");
            diagnostics.Add(ImportCandidateFactory.Error(
                isText && !string.IsNullOrWhiteSpace(value)
                    ? "proxy-blocked"
                    : "tabby-route-invalid",
                isText
                    ? "Tabby 跳板、代理或代理命令无法等价迁移"
                    : "Tabby 路由字段类型无效",
                location));
        }
    }

    private static void ValidateCollectionOption(
        YamlMappingNode options,
        string field,
        string warningCode,
        string warningMessage,
        ImportSourceLocation location,
        ICollection<ImportDiagnostic> diagnostics,
        ICollection<string> ignored,
        ref bool blocked)
    {
        if (!TryGet(options, field, out var node) || IsNull(node))
        {
            return;
        }

        if (node is not YamlSequenceNode sequence)
        {
            blocked = true;
            diagnostics.Add(ImportCandidateFactory.Error(
                "tabby-session-options-invalid",
                "Tabby 会话选项类型无效",
                location));
            return;
        }

        if (sequence.Children.Count == 0)
        {
            return;
        }

        ignored.Add(field);
        diagnostics.Add(ImportCandidateFactory.Warning(
            warningCode,
            warningMessage,
            location));
    }

    private static bool TryReadSshDefaults(YamlNode? providerDefaults, out YamlMappingNode? options)
    {
        options = null;
        if (IsNull(providerDefaults))
        {
            return true;
        }

        if (providerDefaults is not YamlMappingNode defaults)
        {
            return false;
        }

        if (!TryGet(defaults, "ssh", out var sshNode) || IsNull(sshNode))
        {
            return true;
        }

        if (sshNode is not YamlMappingNode ssh)
        {
            return false;
        }

        if (!TryGet(ssh, "options", out var optionsNode) || IsNull(optionsNode))
        {
            return true;
        }

        options = optionsNode as YamlMappingNode;
        return options is not null;
    }

    private static YamlMappingNode MergeOptions(params YamlMappingNode?[] layers)
    {
        var merged = new YamlMappingNode();
        foreach (var layer in layers)
        {
            if (layer is null)
            {
                continue;
            }

            foreach (var field in layer.Children)
            {
                merged.Children[field.Key] = field.Value;
            }
        }

        return merged;
    }

    private static bool TryGet(
        YamlMappingNode mapping,
        string key,
        out YamlNode? value)
    {
        foreach (var pair in mapping.Children)
        {
            if (pair.Key is YamlScalarNode { Value: not null } scalar &&
                string.Equals(
                    scalar.Value,
                    key,
                    StringComparison.Ordinal))
            {
                value = pair.Value;
                return true;
            }
        }

        value = null;
        return false;
    }

    private static bool TryText(YamlNode? node, out string value)
    {
        value = string.Empty;
        if (node is not YamlScalarNode scalar ||
            scalar.Value is null ||
            IsNullScalar(scalar) ||
            IsTypedPlainScalar(scalar))
        {
            return false;
        }

        value = scalar.Value.Trim();
        return true;
    }

    private static bool TryBoolean(YamlNode? node, out bool value)
    {
        value = false;
        return node is YamlScalarNode
               {
                   Style: ScalarStyle.Plain
               } scalar &&
               bool.TryParse(scalar.Value, out value);
    }

    private static bool IsNull(YamlNode? node)
    {
        return node is null ||
               node is YamlScalarNode scalar && IsNullScalar(scalar);
    }

    private static bool IsNullScalar(YamlScalarNode scalar)
    {
        return scalar.Style == ScalarStyle.Plain &&
               (string.IsNullOrWhiteSpace(scalar.Value) ||
                string.Equals(
                    scalar.Value,
                    "null",
                    StringComparison.OrdinalIgnoreCase) ||
                string.Equals(scalar.Value, "~", StringComparison.Ordinal));
    }

    private static bool IsTypedPlainScalar(YamlScalarNode scalar)
    {
        if (scalar.Style != ScalarStyle.Plain ||
            string.IsNullOrWhiteSpace(scalar.Value))
        {
            return false;
        }

        return bool.TryParse(scalar.Value, out _) ||
               long.TryParse(
                   scalar.Value,
                   NumberStyles.AllowLeadingSign,
                   CultureInfo.InvariantCulture,
                   out _) ||
               decimal.TryParse(
                   scalar.Value,
                   NumberStyles.Float,
                   CultureInfo.InvariantCulture,
                   out _);
    }

    private static int Line(YamlNode node)
    {
        return (int)Math.Max(1L, node.Start.Line);
    }

    private static ImportFormatException InvalidConfig(
        ImportSourceLocation location)
    {
        return new ImportFormatException(
            "tabby-config-invalid",
            "Tabby 配置文件无法解析",
            location);
    }

    private enum AuthenticationKind
    {
        Auto,
        Password,
        PublicKey
    }

    private sealed class GroupIndex
    {
        private readonly IReadOnlyDictionary<string, GroupDefinition[]> _byId;

        private GroupIndex(IReadOnlyList<GroupDefinition> groups)
        {
            _byId = groups
                .Where(group => group.Id.Length > 0)
                .GroupBy(group => group.Id, StringComparer.Ordinal)
                .ToDictionary(
                    group => group.Key,
                    group => group.ToArray(),
                    StringComparer.Ordinal);
        }

        public static GroupIndex Build(YamlMappingNode root)
        {
            if (!TryGet(root, "groups", out var groupsNode) ||
                IsNull(groupsNode) ||
                groupsNode is not YamlSequenceNode sequence)
            {
                return new GroupIndex(Array.Empty<GroupDefinition>());
            }

            var groups = new List<GroupDefinition>();
            for (var index = 0; index < sequence.Children.Count; index++)
            {
                if (sequence.Children[index] is not YamlMappingNode group)
                {
                    continue;
                }

                var idValid =
                    TryReadOptionalString(group, "id", out var id) &&
                    ImportSourceKey.IsValidRecordId(id);
                var nameValid = TryReadOptionalString(group, "name", out var name);
                var parentGroupId = string.Empty;
                var parentValid = true;
                if (TryGet(group, "parentGroupId", out var parentNode) &&
                    !IsNull(parentNode))
                {
                    parentValid = TryText(parentNode, out parentGroupId);
                    parentGroupId = parentGroupId.Trim();
                    parentValid &= parentGroupId.Length == 0 ||
                        ImportSourceKey.IsValidRecordId(parentGroupId);
                }

                TryGet(group, "defaults", out var defaultsNode);
                groups.Add(new GroupDefinition(
                    index,
                    id,
                    name,
                    parentGroupId,
                    defaultsNode,
                    idValid && nameValid && parentValid));
            }

            return new GroupIndex(groups);
        }

        public GroupResolution Resolve(string groupId)
        {
            if (!_byId.TryGetValue(groupId, out var groups))
            {
                return Failure(
                    "tabby-group-unresolved",
                    "Tabby 主机组 ID 不存在，无法确认旧格式组名");
            }

            return groups.Length == 1
                ? ResolvePath(groups[0])
                : Failure("tabby-group-ambiguous", "Tabby 主机组 ID 存在歧义");
        }

        private GroupResolution ResolvePath(GroupDefinition group)
        {
            var names = new List<string>();
            var visited = new HashSet<int>();
            var current = group;

            while (true)
            {
                if (!current.IsValid)
                {
                    return Failure("tabby-group-invalid", "Tabby 主机组字段无效");
                }

                if (!visited.Add(current.Index))
                {
                    return Failure("tabby-group-cycle", "Tabby 主机组存在循环引用");
                }

                names.Add(current.Name);
                if (current.ParentGroupId.Length == 0)
                {
                    break;
                }

                if (!_byId.TryGetValue(current.ParentGroupId, out var parents))
                {
                    return Failure(
                        "tabby-group-unresolved",
                        "Tabby 主机组的上级组不存在");
                }

                if (parents.Length != 1)
                {
                    return Failure(
                        "tabby-group-ambiguous",
                        "Tabby 主机组 ID 存在歧义");
                }

                current = parents[0];
            }

            names.Reverse();
            var path = string.Join(
                '/',
                names
                    .SelectMany(name => name.Split(
                        '/',
                        StringSplitOptions.RemoveEmptyEntries |
                        StringSplitOptions.TrimEntries))
                    .Where(name => name.Length > 0));
            return path.Length > 0 && path.Length <= 512
                ? new GroupResolution(
                    path,
                    group,
                    null,
                    null)
                : Failure("tabby-group-invalid", "Tabby 主机组名称无效");
        }

        private static GroupResolution Failure(string code, string message)
        {
            return new GroupResolution(string.Empty, null, code, message);
        }
    }

    private sealed record GroupDefinition(
        int Index,
        string Id,
        string Name,
        string ParentGroupId,
        YamlNode? Defaults,
        bool IsValid);

    private sealed record GroupResolution(
        string Path,
        GroupDefinition? Group,
        string? ErrorCode,
        string? Message);
}
