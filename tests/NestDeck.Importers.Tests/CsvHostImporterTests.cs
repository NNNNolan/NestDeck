using NestDeck.Core.Hosts;
using NestDeck.Core.Importing;

namespace NestDeck.Importers.Tests;

[TestClass]
public sealed class CsvHostImporterTests
{
    [TestMethod]
    public async Task ReadsBomQuotedCommaQuotedNewlineAndRecordLines()
    {
        using var workspace = new TestWorkspace();
        var path = workspace.Write(
            "hosts.csv",
            "\uFEFF名称,地址,端口,用户名,协议,分组,标签,密钥路径\r\n" +
            "\"Web, \"\"edge\"\"\",\"web.example.com\",2222,alice,ssh,Prod/Web,prod;a,~/.ssh/id_ed25519\r\n" +
            "\"Line\nbreak\",db.example.com,3389,bob,rdp,Prod/DB,db\r\n");

        var result = await TestWorkspace.ImportAsync(path, ImportFormat.Csv);

        Assert.AreEqual(ImportFormat.Csv, result.Format);
        Assert.IsTrue(result.IsComplete);
        Assert.AreEqual(2, result.Candidates.Count);

        var web = result.Candidates[0];
        Assert.AreEqual("Web, \"edge\"", web.Host.Name);
        Assert.AreEqual("web.example.com", web.Host.Address);
        Assert.AreEqual(2222, web.Host.Port);
        Assert.AreEqual("alice", web.Host.Username);
        Assert.AreEqual("Prod/Web", web.Host.GroupPath);
        CollectionAssert.AreEqual(new[] { "prod", "a" }, web.Host.Tags.ToArray());
        Assert.AreEqual("~/.ssh/id_ed25519", web.Host.PrivateKeyReference);
        Assert.AreEqual(2, web.Location.Line);

        var database = result.Candidates[1];
        Assert.AreEqual("Line\nbreak", database.Host.Name);
        Assert.AreEqual(ConnectionProtocol.Rdp, database.Host.Protocol);
        Assert.AreEqual(3389, database.Host.Port);
        Assert.AreEqual(3, database.Location.Line);
    }

    [TestMethod]
    public async Task ReportsUnknownProtocolInvalidPortAndNeverImportsPassword()
    {
        using var workspace = new TestWorkspace();
        var ignoredPassword = $"password-{Guid.NewGuid():N}";
        var path = workspace.Write(
            "hosts.csv",
            "Name,Address,Port,Protocol,User,Password\r\n" +
            $"bad-port,one.example.com,70000,ssh,alice,{ignoredPassword}\r\n" +
            "bad-protocol,two.example.com,22,telnet,bob,plain\r\n" +
            "valid,three.example.com,22,rdp,carol,secret\r\n");

        var result = await TestWorkspace.ImportAsync(path, ImportFormat.Csv);

        Assert.AreEqual(3, result.Candidates.Count);
        Assert.AreEqual(ImportCandidateState.Blocked, result.Candidates[0].State);
        Assert.IsTrue(result.Candidates[0].Diagnostics.Any(item => item.Code == "port-invalid"));
        Assert.AreEqual(ImportCandidateState.Blocked, result.Candidates[1].State);
        Assert.IsTrue(result.Candidates[1].Diagnostics.Any(item => item.Code == "protocol-unsupported"));
        Assert.AreEqual(ImportCandidateState.Ready, result.Candidates[2].State);
        Assert.AreEqual(ConnectionProtocol.Rdp, result.Candidates[2].Host.Protocol);
        Assert.AreEqual(ImportCredentialPresence.None, result.Candidates[2].Credentials);
        CollectionAssert.Contains(result.Candidates[2].IgnoredFields.ToArray(), "password");
        Assert.IsFalse(string.Join("\n", result.Candidates).Contains(ignoredPassword, StringComparison.Ordinal));
        Assert.IsFalse(result.Candidates[2].ToString().Contains("secret", StringComparison.Ordinal));
        Assert.IsTrue(File.ReadAllText(path).Contains(ignoredPassword, StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task MissingProtocolColumnDefaultsToSshAndMissingAddressIsBlocked()
    {
        using var workspace = new TestWorkspace();
        var path = workspace.Write(
            "hosts.csv",
            "名称,主机地址,用户名\r\n" +
            "web,web.example.com,alice\r\n" +
            "empty,,bob\r\n");

        var result = await TestWorkspace.ImportAsync(path, ImportFormat.Csv);

        Assert.AreEqual(2, result.Candidates.Count);
        Assert.AreEqual(ConnectionProtocol.Ssh, result.Candidates[0].Host.Protocol);
        Assert.AreEqual(22, result.Candidates[0].Host.Port);
        Assert.IsTrue(result.Candidates[0].Diagnostics.Any(item => item.Code == "protocol-default-ssh"));
        Assert.AreEqual(ImportCandidateState.Blocked, result.Candidates[1].State);
        Assert.IsTrue(result.Candidates[1].Diagnostics.Any(item => item.Code == "address-invalid"));
    }

    [TestMethod]
    public async Task MalformedQuotedFieldFailsWithSourceLine()
    {
        using var workspace = new TestWorkspace();
        var path = workspace.Write(
            "hosts.csv",
            "Name,Address\r\n" +
            "\"unterminated,host.example.com\r\n");

        var exception = await Assert.ThrowsAsync<ImportFormatException>(
            () => TestWorkspace.ImportAsync(path, ImportFormat.Csv));

        Assert.AreEqual("csv-quote-unterminated", exception.Code);
        Assert.AreEqual(2, exception.Location?.Line);
    }

    [TestMethod]
    public async Task ReadsNetcattySshRdpAndSftpRows()
    {
        using var workspace = new TestWorkspace();
        var path = workspace.Write(
            "hosts.csv",
            "Groups,Label,Tags,Notes,Hostname/IP,Protocol,Port,Username,Password,KeyPath,Passphrase,Proxy,ProxyJump,LocalShell,SshInputCompatibility\r\n" +
            "Lab/Unix,'=Deploy box,\"ops,prod\",,deploy.example.test,ssh,2222,deploy,,~/.ssh/synthetic_ed25519\r\n" +
            "Lab/Windows,RDP desk,,,desk.example.test,rdp,3389,CORP\\operator\r\n" +
            "Lab/Files,SFTP files,,,files.example.test,sftp,22,files\r\n");

        var result = await TestWorkspace.ImportAsync(path, ImportFormat.Auto);

        Assert.AreEqual(ImportFormat.Netcatty, result.Format);
        Assert.AreEqual(3, result.Candidates.Count);

        var ssh = result.Candidates[0];
        Assert.AreEqual(ImportCandidateState.Ready, ssh.State);
        Assert.AreEqual(ImportFormat.Netcatty, ssh.SourceFormat);
        Assert.AreEqual("=Deploy box", ssh.Host.Name);
        Assert.AreEqual("deploy.example.test", ssh.Host.Address);
        Assert.AreEqual(2222, ssh.Host.Port);
        Assert.AreEqual("deploy", ssh.Host.Username);
        Assert.AreEqual("Lab/Unix", ssh.Host.GroupPath);
        CollectionAssert.AreEqual(new[] { "ops", "prod" }, ssh.Host.Tags.ToArray());
        Assert.AreEqual(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh", "synthetic_ed25519"),
            ssh.Host.PrivateKeyReference);
        Assert.AreEqual(SshAuthenticationMethod.PrivateKey, ssh.Host.SshOptions.AuthenticationMethod);
        Assert.AreEqual(SshDefaultEntry.Terminal, ssh.Host.SshOptions.DefaultEntry);

        var rdp = result.Candidates[1];
        Assert.AreEqual(ImportCandidateState.Ready, rdp.State);
        Assert.AreEqual(ConnectionProtocol.Rdp, rdp.Host.Protocol);
        Assert.AreEqual(3389, rdp.Host.Port);
        Assert.AreEqual("operator", rdp.Host.Username);
        Assert.AreEqual("CORP", rdp.Host.RdpOptions.Domain);

        var sftp = result.Candidates[2];
        Assert.AreEqual(ImportCandidateState.Ready, sftp.State);
        Assert.AreEqual(ConnectionProtocol.Ssh, sftp.Host.Protocol);
        Assert.AreEqual(SshDefaultEntry.Sftp, sftp.Host.SshOptions.DefaultEntry);
        Assert.IsTrue(sftp.Host.SshOptions.OpenSftpOnConnected);
    }

    [TestMethod]
    public async Task NetcattyBlocksUnsupportedProtocolInvalidPortAndRoutesPerRow()
    {
        using var workspace = new TestWorkspace();
        var path = workspace.Write(
            "hosts.csv",
            "Hostname/IP,Protocol,Port,Username,Proxy,ProxyJump\r\n" +
            "vnc.example.test,vnc,5900,guest,,\r\n" +
            "port.example.test,ssh,70000,guest,,\r\n" +
            "proxy.example.test,ssh,22,guest,socks5://synthetic-proxy.example.test:1080,\r\n" +
            "direct-proxy.example.test,ssh,22,guest,direct,\r\n" +
            "jump.example.test,ssh,22,guest,,synthetic-jump.example.test\r\n" +
            "direct.example.test,ssh,22,guest,,\r\n");

        var result = await TestWorkspace.ImportAsync(path, ImportFormat.Netcatty);

        Assert.AreEqual(6, result.Candidates.Count);
        Assert.IsTrue(result.Candidates.Take(3).All(item => item.State == ImportCandidateState.Blocked));
        Assert.IsTrue(result.Candidates[0].Diagnostics.Any(item => item.Code == "protocol-unsupported"));
        Assert.IsTrue(result.Candidates[1].Diagnostics.Any(item => item.Code == "port-invalid"));
        Assert.IsTrue(result.Candidates[2].Diagnostics.Any(item => item.Code == "proxy-blocked"));
        Assert.AreEqual(ImportCandidateState.Ready, result.Candidates[3].State);
        Assert.IsTrue(result.Candidates[4].Diagnostics.Any(item => item.Code == "proxy-jump-blocked"));
        Assert.AreEqual(ImportCandidateState.Ready, result.Candidates[5].State);

        var messages = string.Join(
            "\n",
            result.Candidates.SelectMany(item => item.Diagnostics).Select(item => item.Message));
        Assert.IsFalse(messages.Contains("synthetic-proxy.example.test", StringComparison.Ordinal));
        Assert.IsFalse(messages.Contains("synthetic-jump.example.test", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task DuplicateAndAliasSafetyColumnsCannotHideUnsupportedValues()
    {
        using var workspace = new TestWorkspace();
        var cases = new[]
        {
            (
                Content: "Hostname/IP,Username,Proxy,Proxy\r\n" +
                         "proxy.example.test,guest,,socks5://synthetic-proxy.example.test:1080",
                Code: "proxy-blocked"
            ),
            (
                Content: "Hostname/IP,Username,Proxy,Proxy Server\r\n" +
                         "proxy-alias.example.test,guest,,socks5://synthetic-proxy.example.test:1080",
                Code: "proxy-blocked"
            ),
            (
                Content: "Hostname/IP,Username,ProxyJump,ProxyJump\r\n" +
                         "jump.example.test,guest,,synthetic-jump.example.test",
                Code: "proxy-jump-blocked"
            ),
            (
                Content: "Hostname/IP,Username,ProxyJump,跳板\r\n" +
                         "jump-alias.example.test,guest,,synthetic-jump.example.test",
                Code: "proxy-jump-blocked"
            ),
            (
                Content: "Hostname/IP,Username,Passphrase,Passphrase\r\n" +
                         "passphrase.example.test,guest,,synthetic-passphrase-value",
                Code: "credential-migration-disabled"
            ),
            (
                Content: "Hostname/IP,Username,LocalShell,Local Shell\r\n" +
                         "local-shell.example.test,guest,,synthetic-macro",
                Code: "command-not-executed"
            )
        };

        for (var index = 0; index < cases.Length; index++)
        {
            var path = workspace.Write($"case-{index}.csv", cases[index].Content);
            var result = await TestWorkspace.ImportAsync(path, ImportFormat.Csv);

            Assert.AreEqual(1, result.Candidates.Count);
            Assert.AreEqual(ImportCandidateState.Blocked, result.Candidates[0].State);
            Assert.IsTrue(
                result.Candidates[0].Diagnostics.Any(item => item.Code == cases[index].Code),
                cases[index].Code);
        }
    }

    [TestMethod]
    public async Task EmbeddedPortDoesNotHideInvalidExplicitPort()
    {
        using var workspace = new TestWorkspace();
        var path = workspace.Write(
            "hosts.csv",
            "Hostname/IP,Port,Protocol,Username\r\n" +
            "embedded-invalid.example.test:2222,70000,ssh,guest\r\n" +
            "both-valid.example.test:2222,2200,ssh,guest\r\n" +
            "address-only.example.test:2222,,ssh,guest\r\n");

        var result = await TestWorkspace.ImportAsync(path, ImportFormat.Csv);

        Assert.AreEqual(3, result.Candidates.Count);
        Assert.AreEqual(ImportCandidateState.Blocked, result.Candidates[0].State);
        Assert.IsTrue(result.Candidates[0].Diagnostics.Any(item => item.Code == "port-invalid"));
        Assert.AreEqual(ImportCandidateState.Ready, result.Candidates[1].State);
        Assert.AreEqual(2222, result.Candidates[1].Host.Port);
        Assert.AreEqual(ImportCandidateState.Ready, result.Candidates[2].State);
        Assert.AreEqual(2222, result.Candidates[2].Host.Port);
    }

    [TestMethod]
    public async Task ExplicitCsvEntryBlocksNetcattyRouteAndMarkerFields()
    {
        using var workspace = new TestWorkspace();
        var path = workspace.Write(
            "hosts.csv",
            "Hostname/IP,Username,Password,KeyPath,Passphrase,Proxy,ProxyJump,LocalShell\r\n" +
            "proxy.example.test,guest,,,,socks5://synthetic-proxy.example.test:1080,,\r\n" +
            "jump.example.test,guest,,,,,synthetic-jump.example.test,\r\n" +
            "key-marker.example.test,guest,,__netcatty_csv_keypath_v1__:synthetic-encoded-path,,,,\r\n" +
            "passphrase.example.test,guest,,~/.ssh/synthetic_key,synthetic-passphrase-value,,,\r\n" +
            "local-shell.example.test,guest,,,,,,__netcatty_csv_localshell_v1__:synthetic\r\n" +
            "valid.example.test,guest,,~/.ssh/synthetic_key,,,,\r\n");

        var result = await TestWorkspace.ImportAsync(path, ImportFormat.Csv);

        Assert.AreEqual(ImportFormat.Csv, result.Format);
        Assert.AreEqual(6, result.Candidates.Count);
        Assert.IsTrue(result.Candidates.Take(5).All(item => item.State == ImportCandidateState.Blocked));
        Assert.IsTrue(result.Candidates[0].Diagnostics.Any(item => item.Code == "proxy-blocked"));
        Assert.IsTrue(result.Candidates[1].Diagnostics.Any(item => item.Code == "proxy-jump-blocked"));
        Assert.IsTrue(result.Candidates[2].Diagnostics.Any(item => item.Code == "private-key-required"));
        Assert.IsTrue(result.Candidates[3].Diagnostics.Any(item => item.Code == "credential-migration-disabled"));
        Assert.IsTrue(result.Candidates[4].Diagnostics.Any(item => item.Code == "command-not-executed"));
        Assert.IsNull(result.Candidates[2].Host.PrivateKeyReference);
        Assert.AreEqual(ImportCandidateState.Ready, result.Candidates[5].State);

        var text = string.Join("\n", result.Candidates.Select(item => item.ToString()));
        Assert.IsFalse(text.Contains("__netcatty_csv_", StringComparison.Ordinal));
        Assert.IsFalse(text.Contains("synthetic-proxy.example.test", StringComparison.Ordinal));
        Assert.IsFalse(text.Contains("synthetic-jump.example.test", StringComparison.Ordinal));
        Assert.IsFalse(text.Contains("synthetic-encoded-path", StringComparison.Ordinal));
        Assert.IsFalse(text.Contains("synthetic-passphrase-value", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task CsvDiagnosticsDoNotEchoProtocolPortOrPasswordCells()
    {
        using var workspace = new TestWorkspace();
        var protocolCell = $"synthetic-protocol-{Guid.NewGuid():N}";
        var portCell = $"synthetic-port-{Guid.NewGuid():N}";
        var passwordCell = $"synthetic-credential-{Guid.NewGuid():N}";
        var path = workspace.Write(
            "hosts.csv",
            "Hostname/IP,Protocol,Port,Username,Password\r\n" +
            $"protocol.example.test,{protocolCell},22,guest,\r\n" +
            $"port.example.test,ssh,{portCell},guest,\r\n" +
            $"secure.example.test,ssh,22,guest,{passwordCell}\r\n");

        var result = await TestWorkspace.ImportAsync(path, ImportFormat.Csv);

        Assert.AreEqual(3, result.Candidates.Count);
        Assert.IsTrue(result.Candidates[0].Diagnostics.Any(item => item.Code == "protocol-unsupported"));
        Assert.IsTrue(result.Candidates[1].Diagnostics.Any(item => item.Code == "port-invalid"));
        Assert.AreEqual(ImportCandidateState.Ready, result.Candidates[2].State);

        var text = string.Join(
            "\n",
            result.Candidates.SelectMany(item => item.Diagnostics).Select(item => item.Message)
                .Concat(result.Candidates.Select(item => item.ToString())));
        Assert.IsFalse(text.Contains(protocolCell, StringComparison.Ordinal));
        Assert.IsFalse(text.Contains(portCell, StringComparison.Ordinal));
        Assert.IsFalse(text.Contains(passwordCell, StringComparison.Ordinal));
        Assert.IsTrue(File.ReadAllText(path).Contains(passwordCell, StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task NetcattyDecodesKeyReferencesAndDirectProxyWithoutReadingCredentials()
    {
        using var workspace = new TestWorkspace();
        var keyPath = Path.Combine(workspace.DirectoryPath, "keys", "部署+prod.ppk");
        var encodedKey = Uri.EscapeDataString(keyPath);
        var content = "Hostname/IP,Protocol,Username,Label,KeyPath,Proxy,ProxyJump,Password\n" +
                      $"key.example.test,ssh,alice,'=Key,__netcatty_csv_keypath_v1__:{encodedKey},__netcatty_csv_proxy_v1__:DiReCt,,synthetic-password\n";
        var path = workspace.Write("hosts.csv", content);

        var result = await TestWorkspace.ImportAsync(path, ImportFormat.Netcatty);

        var candidate = result.Candidates.Single();
        Assert.AreEqual(ImportCandidateState.Ready, candidate.State);
        Assert.AreEqual("=Key", candidate.Host.Name);
        Assert.AreEqual(keyPath, candidate.Host.PrivateKeyReference);
        Assert.AreEqual(SshAuthenticationMethod.PrivateKey, candidate.Host.SshOptions.AuthenticationMethod);
        Assert.AreEqual(ImportCredentialPresence.None, candidate.Credentials);
        Assert.IsFalse(candidate.ToString().Contains("synthetic-password", StringComparison.Ordinal));
        Assert.AreEqual(content, File.ReadAllText(path));
    }

    [TestMethod]
    [DataRow("%GG")]
    [DataRow("% F")]
    [DataRow("%FF")]
    [DataRow("%ED%A0%80")]
    [DataRow("%00")]
    public async Task InvalidNetcattyEncodedKeyRemainsBlockedWithoutEchoingValue(string encodedKey)
    {
        using var workspace = new TestWorkspace();
        var path = workspace.Write("hosts.csv", "Hostname/IP,Protocol,Username,KeyPath\n" +
                                               $"key.example.test,ssh,alice,__netcatty_csv_keypath_v1__:{encodedKey}\n");

        var result = await TestWorkspace.ImportAsync(path, ImportFormat.Netcatty);

        var candidate = result.Candidates.Single();
        Assert.AreEqual(ImportCandidateState.Blocked, candidate.State);
        Assert.IsFalse(candidate.CanSubmit);
        Assert.IsNull(candidate.Host.PrivateKeyReference);
        Assert.AreEqual(SshAuthenticationMethod.PrivateKey, candidate.Host.SshOptions.AuthenticationMethod);
        Assert.IsTrue(candidate.Diagnostics.Any(diagnostic => diagnostic.Code == "private-key-required"));
        Assert.IsFalse(string.Join("\n", candidate.Diagnostics.Select(diagnostic => diagnostic.Message))
            .Contains(encodedKey, StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task NetcattyDecodedRoutesAndDuplicateProxyColumnsCannotBecomeDirectConnections()
    {
        using var workspace = new TestWorkspace();
        var path = workspace.Write("hosts.csv", "Hostname/IP,Protocol,Username,Proxy,Proxy,ProxyJump\n" +
                                               "proxy.example.test,ssh,alice,direct,__netcatty_csv_proxy_v1__:socks5%3A%2F%2Fproxy.example.test%3A1080,\n" +
                                               "jump.example.test,ssh,alice,direct,,__netcatty_csv_proxyjump_v1__:jump.example.test\n" +
                                               "invalid.example.test,ssh,alice,__netcatty_csv_proxy_v1__:%FF,,\n");

        var result = await TestWorkspace.ImportAsync(path, ImportFormat.Netcatty);

        Assert.AreEqual(3, result.Candidates.Count);
        Assert.IsTrue(result.Candidates.All(candidate => candidate.State == ImportCandidateState.Blocked));
        Assert.IsTrue(result.Candidates[0].Diagnostics.Any(diagnostic => diagnostic.Code == "proxy-blocked"));
        Assert.IsTrue(result.Candidates[1].Diagnostics.Any(diagnostic => diagnostic.Code == "proxy-jump-blocked"));
        Assert.IsTrue(result.Candidates[2].Diagnostics.Any(diagnostic => diagnostic.Code == "proxy-blocked"));
    }

    [TestMethod]
    public async Task NetcattyRelativeKeyNeedsSelectionWithoutChangingAuthentication()
    {
        using var workspace = new TestWorkspace();
        var path = workspace.Write("hosts.csv", "Hostname/IP,Protocol,Username,KeyPath\n" +
                                               "key.example.test,ssh,alice,'@relative-key.ppk\n");

        var result = await TestWorkspace.ImportAsync(path, ImportFormat.Netcatty);

        var candidate = result.Candidates.Single();
        Assert.AreEqual(ImportCandidateState.NeedsConfiguration, candidate.State);
        Assert.IsFalse(candidate.CanSubmit);
        Assert.IsNull(candidate.Host.PrivateKeyReference);
        Assert.AreEqual(SshAuthenticationMethod.PrivateKey, candidate.Host.SshOptions.AuthenticationMethod);
        CollectionAssert.Contains(candidate.PendingFields.ToArray(), "privateKey");
    }

    [TestMethod]
    [DataRow("KeyPath")]
    [DataRow("IdentityFile")]
    public async Task NetcattyDuplicateOrAliasKeyColumnCannotHidePrivateKeyAuthentication(string secondHeader)
    {
        using var workspace = new TestWorkspace();
        var key = Path.Combine(workspace.DirectoryPath, "unread-key");
        var path = workspace.Write("hosts.csv", "Hostname/IP,Protocol,Username,KeyPath," + secondHeader + "\n" +
            "web.example.test,ssh,alice,,__netcatty_csv_keypath_v1__:" + Uri.EscapeDataString(key) + "\n");

        var candidate = (await TestWorkspace.ImportAsync(path, ImportFormat.Netcatty)).Candidates.Single();

        Assert.IsTrue(candidate.CanSubmit);
        Assert.AreEqual(SshAuthenticationMethod.PrivateKey, candidate.Host.SshOptions.AuthenticationMethod);
        Assert.AreEqual(key, candidate.Host.PrivateKeyReference);
        Assert.IsFalse(File.Exists(key));
    }

    [TestMethod]
    public async Task NetcattyConflictingKeyColumnsRequireAnExplicitChoice()
    {
        using var workspace = new TestWorkspace();
        var key1 = Path.Combine(workspace.DirectoryPath, "key1");
        var key2 = Path.Combine(workspace.DirectoryPath, "key2");
        var path = workspace.Write("hosts.csv", "Hostname/IP,Protocol,Username,KeyPath,IdentityFile\n" +
            "web.example.test,ssh,alice,__netcatty_csv_keypath_v1__:" + Uri.EscapeDataString(key1) +
            ",__netcatty_csv_keypath_v1__:" + Uri.EscapeDataString(key2) + "\n");

        var candidate = (await TestWorkspace.ImportAsync(path, ImportFormat.Netcatty)).Candidates.Single();

        Assert.AreEqual(ImportCandidateState.Blocked, candidate.State);
        Assert.IsFalse(candidate.CanSubmit);
        Assert.AreEqual(SshAuthenticationMethod.PrivateKey, candidate.Host.SshOptions.AuthenticationMethod);
        Assert.IsNull(candidate.Host.PrivateKeyReference);
        CollectionAssert.Contains(candidate.PendingFields.ToArray(), "privateKey");
        Assert.IsTrue(candidate.Diagnostics.Any(diagnostic => diagnostic.Code == "private-key-required"));
    }

    [TestMethod]
    public async Task NetcattyEquivalentEncodedAndPlainKeysAreOneReference()
    {
        using var workspace = new TestWorkspace();
        var key = Path.Combine(workspace.DirectoryPath, "same-key");
        var path = workspace.Write("hosts.csv", "Hostname/IP,Protocol,Username,KeyPath,IdentityFile\n" +
            "web.example.test,ssh,alice," + key + ",__netcatty_csv_keypath_v1__:" + Uri.EscapeDataString(key) + "\n");

        var candidate = (await TestWorkspace.ImportAsync(path, ImportFormat.Netcatty)).Candidates.Single();

        Assert.IsTrue(candidate.CanSubmit);
        Assert.AreEqual(SshAuthenticationMethod.PrivateKey, candidate.Host.SshOptions.AuthenticationMethod);
        Assert.AreEqual(key, candidate.Host.PrivateKeyReference);
    }

    [TestMethod]
    public async Task NetcattyValidFirstKeyCannotHideAnInvalidLaterKeyMarker()
    {
        using var workspace = new TestWorkspace();
        var key = Path.Combine(workspace.DirectoryPath, "valid-key");
        var path = workspace.Write("hosts.csv", "Hostname/IP,Protocol,Username,KeyPath,KeyPath\n" +
            "web.example.test,ssh,alice," + key + ",__netcatty_csv_keypath_v1__:%FF\n");

        var candidate = (await TestWorkspace.ImportAsync(path, ImportFormat.Netcatty)).Candidates.Single();

        Assert.AreEqual(ImportCandidateState.Blocked, candidate.State);
        Assert.IsFalse(candidate.CanSubmit);
        Assert.AreEqual(SshAuthenticationMethod.PrivateKey, candidate.Host.SshOptions.AuthenticationMethod);
        Assert.IsNull(candidate.Host.PrivateKeyReference);
        Assert.IsTrue(candidate.Diagnostics.Any(diagnostic => diagnostic.Code == "private-key-required"));
    }
}
