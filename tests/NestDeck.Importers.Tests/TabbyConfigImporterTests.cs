using System.Security.Cryptography;
using System.Text.Json;
using NestDeck.Core.Hosts;
using NestDeck.Core.Importing;

namespace NestDeck.Importers.Tests;

[TestClass]
public sealed class TabbyConfigImporterTests
{
    [TestMethod]
    public async Task ImportsExplicitPasswordSshProfileWithNativeIdAndGroup()
    {
        using var workspace = new TestWorkspace();
        var path = workspace.Write(
            "config.yaml",
            """
            profiles:
              - id: ssh:custom:web
                type: ssh
                name: Web
                group: production
                options:
                  host: web.example.test
                  port: 2222
                  user: deploy
                  auth: "password"
              - id: local:one
                type: local
                name: Local shell
                options: {}
            groups:
              - id: production
                name: Production
            """);

        var result = await TestWorkspace.ImportAsync(path, ImportFormat.Tabby);

        Assert.AreEqual(ImportFormat.Tabby, result.Format);
        var candidate = result.Candidates.Single();
        Assert.AreEqual(ImportCandidateState.Ready, candidate.State);
        Assert.AreEqual("Web", candidate.Host.Name);
        Assert.AreEqual("web.example.test", candidate.Host.Address);
        Assert.AreEqual(2222, candidate.Host.Port);
        Assert.AreEqual("deploy", candidate.Host.Username);
        Assert.AreEqual("Production", candidate.Host.GroupPath);
        Assert.AreEqual(
            SshAuthenticationMethod.Password,
            candidate.Host.SshOptions.AuthenticationMethod);
        Assert.AreEqual("ssh:custom:web", candidate.StableSourceKey?.RecordId);
        Assert.IsTrue(candidate.Location.Line > 0);
    }

    [TestMethod]
    public async Task ImportsExplicitPublicKeyProfilesWithoutReadingTheKey()
    {
        using var workspace = new TestWorkspace();
        var keyDirectory = Path.Combine(
            Path.GetTempPath(),
            "remote tabby keys");
        var keyPath = Path.GetFullPath(
            Path.Combine(keyDirectory, "id_ed25519"));
        var keyUri = $"file://{keyPath}";
        var path = workspace.Write(
            "config.yaml",
            $$"""
            profiles:
              - id: ssh:custom:key-uri
                type: ssh
                name: Key URI profile
                options:
                  host: key-uri.example.test
                  user: deploy
                  auth: publicKey
                  privateKeys:
                    - '{{keyUri}}'
              - id: ssh:custom:key-path
                type: ssh
                name: Raw key profile
                options:
                  host: key-path.example.test
                  user: deploy
                  auth: publicKey
                  privateKeys:
                    - '{{keyPath}}'
            """);

        var result = await TestWorkspace.ImportAsync(path, ImportFormat.Tabby);

        Assert.AreEqual(2, result.Candidates.Count);
        Assert.IsTrue(result.Candidates.All(candidate =>
            candidate.State == ImportCandidateState.Ready &&
            candidate.Host.SshOptions.AuthenticationMethod ==
                SshAuthenticationMethod.PrivateKey));
        Assert.AreEqual(
            keyPath,
            result.Candidates.Single(candidate =>
                candidate.Host.Name == "Key URI profile").Host.PrivateKeyReference);
        Assert.AreEqual(
            keyPath,
            result.Candidates.Single(candidate =>
                candidate.Host.Name == "Raw key profile").Host.PrivateKeyReference);
    }

    [TestMethod]
    public async Task ImportsPpkPrivateKeyReferenceWithoutReadingIt()
    {
        using var workspace = new TestWorkspace();
        var ppkPath = Path.GetFullPath(Path.Combine(
            Path.GetTempPath(),
            "remote tabby keys",
            "id_rsa.ppk"));
        var path = workspace.Write(
            "config.yaml",
            $$"""
            profiles:
              - id: ssh:custom:ppk
                type: ssh
                name: PPK profile
                options:
                  host: ppk.example.test
                  user: deploy
                  auth: publicKey
                  privateKeys:
                    - 'file://{{ppkPath}}'
            """);

        var result = await TestWorkspace.ImportAsync(path, ImportFormat.Tabby);

        var candidate = result.Candidates.Single();
        Assert.AreEqual(ImportCandidateState.Ready, candidate.State);
        Assert.AreEqual(ppkPath, candidate.Host.PrivateKeyReference);
        Assert.AreEqual(0, candidate.PendingFields.Count);
        Assert.AreEqual(0, candidate.Diagnostics.Count);
        Assert.AreEqual(
            SshAuthenticationMethod.PrivateKey,
            candidate.Host.SshOptions.AuthenticationMethod);
    }

    [TestMethod]
    public async Task BlocksUnsupportedPrivateKeysWithoutReportingMissingKey()
    {
        using var workspace = new TestWorkspace();
        var path = workspace.Write(
            "config.yaml",
            """
            profiles:
              - id: ssh:custom:vault-key
                type: ssh
                name: Vault key
                options:
                  host: vault-key.example.test
                  user: deploy
                  auth: publicKey
                  privateKeys:
                    - 'vault://identity'
              - id: ssh:custom:relative-key
                type: ssh
                name: Relative key
                options:
                  host: relative-key.example.test
                  user: deploy
                  auth: publicKey
                  privateKeys:
                    - 'keys/id_ed25519'
              - id: ssh:custom:unc-key
                type: ssh
                name: UNC key
                options:
                  host: unc-key.example.test
                  user: deploy
                  auth: publicKey
                  privateKeys:
                    - 'file:////server/share/id_ed25519'
              - id: ssh:custom:invalid-list
                type: ssh
                name: Invalid privateKeys
                options:
                  host: invalid-list.example.test
                  user: deploy
                  auth: publicKey
                  privateKeys: invalid
            """);

        var result = await TestWorkspace.ImportAsync(path, ImportFormat.Tabby);

        Assert.AreEqual(4, result.Candidates.Count);
        Assert.AreEqual(
            "tabby-key-unsupported",
            SingleCode(result, "Vault key"));
        Assert.AreEqual(
            "tabby-key-unsupported",
            SingleCode(result, "Relative key"));
        Assert.AreEqual(
            "tabby-key-unsupported",
            SingleCode(result, "UNC key"));
        var invalid = result.Candidates.Single(candidate =>
            candidate.Host.Name == "Invalid privateKeys");
        Assert.AreEqual("tabby-key-invalid", invalid.Diagnostics.Single().Code);
        Assert.IsFalse(invalid.PendingFields.Contains(
            "privateKey",
            StringComparer.OrdinalIgnoreCase));
    }

    [TestMethod]
    public async Task BlocksUnsafePrivateKeyPathBoundaries()
    {
        using var workspace = new TestWorkspace();
        var path = workspace.Write(
            "config.yaml",
            """
            profiles:
              - id: ssh:custom:query-key
                type: ssh
                name: Query key
                options:
                  host: query-key.example.test
                  user: deploy
                  auth: publicKey
                  privateKeys:
                    - 'C:\Temp\id_ed25519?query'
              - id: ssh:custom:ads-key
                type: ssh
                name: ADS key
                options:
                  host: ads-key.example.test
                  user: deploy
                  auth: publicKey
                  privateKeys:
                    - 'C:\Temp\id_ed25519:stream'
              - id: ssh:custom:device-key
                type: ssh
                name: Device key
                options:
                  host: device-key.example.test
                  user: deploy
                  auth: publicKey
                  privateKeys:
                    - '\\?\C:\Temp\id_ed25519'
              - id: ssh:custom:unc-key-path
                type: ssh
                name: UNC key path
                options:
                  host: unc-key-path.example.test
                  user: deploy
                  auth: publicKey
                  privateKeys:
                    - '\\server\share\id_ed25519'
              - id: ssh:custom:triple-slash-key
                type: ssh
                name: Triple slash key
                options:
                  host: triple-slash-key.example.test
                  user: deploy
                  auth: publicKey
                  privateKeys:
                    - 'file:///C:/Temp/id_ed25519'
            """);

        var result = await TestWorkspace.ImportAsync(path, ImportFormat.Tabby);

        Assert.AreEqual(5, result.Candidates.Count);
        foreach (var candidate in result.Candidates)
        {
            Assert.AreEqual(ImportCandidateState.Blocked, candidate.State);
            Assert.AreEqual(
                "tabby-key-unsupported",
                candidate.Diagnostics.Single().Code);
            Assert.IsFalse(candidate.PendingFields.Contains(
                "privateKey",
                StringComparer.OrdinalIgnoreCase));
        }
    }

    [TestMethod]
    public async Task ImportsHomeAndLiteralFilePrivateKeyPaths()
    {
        using var workspace = new TestWorkspace();
        var literalPath = Path.Combine(workspace.DirectoryPath, "tabby key # literal%20");
        var path = workspace.Write(
            "config.yaml",
            $$"""
            profiles:
              - type: ssh
                name: Home key
                options:
                  host: home-key.example.test
                  user: deploy
                  auth: publicKey
                  privateKeys:
                    - '~/.ssh/id_ed25519'
              - type: ssh
                name: Literal key
                options:
                  host: literal-key.example.test
                  user: deploy
                  auth: publicKey
                  privateKeys:
                    - 'file://{{literalPath}}'
            """);

        var result = await TestWorkspace.ImportAsync(path, ImportFormat.Tabby);

        Assert.IsTrue(result.Candidates.All(candidate => candidate.State == ImportCandidateState.Ready));
        Assert.AreEqual(
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh", "id_ed25519"),
            result.Candidates.Single(candidate => candidate.Host.Name == "Home key").Host.PrivateKeyReference);
        Assert.AreEqual(literalPath,
            result.Candidates.Single(candidate => candidate.Host.Name == "Literal key").Host.PrivateKeyReference);
        Assert.IsFalse(File.Exists(literalPath));
    }

    [TestMethod]
    public async Task BlocksPrivateKeysFromOtherPlatforms()
    {
        string[] foreignPaths;
        if (OperatingSystem.IsWindows())
        {
            foreignPaths =
            [
                "/home/deploy/id_ed25519",
                "file:///home/deploy/id_ed25519"
            ];
        }
        else if (OperatingSystem.IsLinux())
        {
            foreignPaths =
            [
                @"C:\Users\deploy\id_ed25519",
                "C:/Users/deploy/id_ed25519",
                "file:///C:/Users/deploy/id_ed25519"
            ];
        }
        else
        {
            Assert.Inconclusive("当前平台没有对应的跨平台私钥路径样例");
            return;
        }

        using var workspace = new TestWorkspace();
        var profiles = string.Join(
            "\n",
            foreignPaths.Select((foreignPath, index) => $"""
              - id: ssh:custom:foreign-{index}
                type: ssh
                name: Foreign path {index}
                options:
                  host: foreign-{index}.example.test
                  user: deploy
                  auth: publicKey
                  privateKeys:
                    - '{foreignPath}'
            """));
        var path = workspace.Write(
            "config.yaml",
            $"profiles:\n{profiles}\n");

        var result = await TestWorkspace.ImportAsync(path, ImportFormat.Tabby);

        Assert.AreEqual(foreignPaths.Length, result.Candidates.Count);
        Assert.IsTrue(result.Candidates.All(candidate =>
            candidate.State == ImportCandidateState.Blocked &&
            candidate.Diagnostics.Single().Code == "tabby-key-unsupported"));
    }

    [TestMethod]
    public async Task BlocksAutomaticAndUnsupportedAuthentication()
    {
        using var workspace = new TestWorkspace();
        var path = workspace.Write(
            "config.yaml",
            """
            profiles:
              - id: ssh:custom:missing
                type: ssh
                name: Missing auth
                options:
                  host: missing.example.test
                  user: operator
              - id: ssh:custom:null
                type: ssh
                name: Null auth
                options:
                  host: null.example.test
                  user: operator
                  auth: null
              - id: ssh:custom:invalid
                type: ssh
                name: Invalid auth
                options:
                  host: invalid.example.test
                  user: operator
                  auth: {}
              - id: ssh:custom:agent
                type: ssh
                name: Agent auth
                options:
                  host: agent.example.test
                  user: operator
                  auth: agent
              - id: ssh:custom:keyboard
                type: ssh
                name: Keyboard auth
                options:
                  host: keyboard.example.test
                  user: operator
                  auth: keyboardInteractive
            """);

        var result = await TestWorkspace.ImportAsync(path, ImportFormat.Tabby);

        Assert.AreEqual(5, result.Candidates.Count);
        Assert.IsTrue(result.Candidates.All(
            candidate => candidate.State == ImportCandidateState.Blocked));
        Assert.AreEqual(
            "tabby-authentication-auto-unsupported",
            SingleCode(result, "Missing auth"));
        Assert.AreEqual(
            "tabby-authentication-auto-unsupported",
            SingleCode(result, "Null auth"));
        Assert.AreEqual(
            "tabby-authentication-invalid",
            SingleCode(result, "Invalid auth"));
        Assert.AreEqual(
            "tabby-authentication-unsupported",
            SingleCode(result, "Agent auth"));
        Assert.AreEqual(
            "tabby-authentication-unsupported",
            SingleCode(result, "Keyboard auth"));
    }

    [TestMethod]
    public async Task ReadsNumericStringAndNullPortsWhileBlockingInvalidPorts()
    {
        using var workspace = new TestWorkspace();
        var path = workspace.Write(
            "config.yaml",
            """
            profiles:
              - id: ssh:custom:null-port
                type: ssh
                name: Null port
                options:
                  host: null-port.example.test
                  user: operator
                  auth: "password"
                  port: null
              - id: ssh:custom:string-port
                type: ssh
                name: String port
                options:
                  host: string-port.example.test
                  user: operator
                  auth: "password"
                  port: "22"
              - id: ssh:custom:map-port
                type: ssh
                name: Mapping port
                options:
                  host: map-port.example.test
                  user: operator
                  auth: "password"
                  port: {}
              - id: ssh:custom:range-port
                type: ssh
                name: Range port
                options:
                  host: range-port.example.test
                  user: operator
                  auth: "password"
                  port: 70000
            """);

        var result = await TestWorkspace.ImportAsync(path, ImportFormat.Tabby);

        Assert.AreEqual(4, result.Candidates.Count);
        Assert.IsTrue(result.Candidates.Take(2).All(candidate =>
            candidate.State == ImportCandidateState.Ready && candidate.Host.Port == 22));
        Assert.IsTrue(result.Candidates.Skip(2).All(candidate =>
            candidate.State == ImportCandidateState.Blocked &&
            candidate.Host.Port == 0 &&
            candidate.Diagnostics.Any(diagnostic =>
                diagnostic.Code == "port-invalid")));
    }

    [TestMethod]
    public async Task BlocksRouteDependenciesAndInvalidTypesButAllowsEmptyRoutes()
    {
        using var workspace = new TestWorkspace();
        var path = workspace.Write(
            "config.yaml",
            """
            profiles:
              - id: ssh:custom:routed
                type: ssh
                name: Routed
                options:
                  host: routed.example.test
                  user: operator
                  auth: "password"
                  jumpHost: ssh:custom:bastion
              - id: ssh:custom:empty-route
                type: ssh
                name: Empty route
                options:
                  host: empty-route.example.test
                  user: operator
                  auth: "password"
                  jumpHost: ""
              - id: ssh:custom:wrong-route
                type: ssh
                name: Wrong route
                options:
                  host: wrong-route.example.test
                  user: operator
                  auth: "password"
                  jumpHost: {}
              - id: ssh:custom:clear-route
                type: ssh
                name: Clear route
                options:
                  host: clear-route.example.test
                  user: operator
                  auth: "password"
                  jumpHost: null
            """);

        var result = await TestWorkspace.ImportAsync(path, ImportFormat.Tabby);

        Assert.AreEqual(
            "proxy-blocked",
            SingleCode(result, "Routed"));
        Assert.AreEqual(ImportCandidateState.Ready,
            result.Candidates.Single(candidate => candidate.Host.Name == "Empty route").State);
        Assert.AreEqual(
            "tabby-route-invalid",
            SingleCode(result, "Wrong route"));
        var clear = result.Candidates.Single(
            candidate => candidate.Host.Name == "Clear route");
        Assert.AreEqual(ImportCandidateState.Ready, clear.State);
    }

    [TestMethod]
    public async Task MergesGlobalAndImmediateGroupDefaultsWithProfileOverridesAndNullClears()
    {
        using var workspace = new TestWorkspace();
        var keyPath = Path.Combine(workspace.DirectoryPath, "unread-key.ppk");
        var path = workspace.Write(
            "config.yaml",
            $$"""
            profileDefaults:
              ssh:
                disableDynamicTitle: true
                options:
                  auth: publicKey
                  user: deploy
                  port: 2222
                  privateKeys:
                    - 'file://{{keyPath}}'
            groups:
              - id: parent
                name: Production
                defaults:
                  ssh:
                    options:
                      auth: agent
                      proxyCommand: synthetic-parent-command
              - id: child
                name: Web
                parentGroupId: parent
                defaults:
                  ssh:
                    options:
                      user: builder
                      port: 2200
            profiles:
              - type: ssh
                name: Inherited
                group: child
                options:
                  host: inherited.example.test
              - type: ssh
                name: Cleared
                group: child
                options:
                  host: cleared.example.test
                  auth: password
                  privateKeys: null
                  user: null
                  port: null
              - type: ssh
                name: Global
                options:
                  host: global.example.test
            """);

        var result = await TestWorkspace.ImportAsync(path, ImportFormat.Tabby);

        var inherited = result.Candidates.Single(candidate => candidate.Host.Name == "Inherited");
        Assert.AreEqual(ImportCandidateState.Ready, inherited.State);
        Assert.AreEqual("Production/Web", inherited.Host.GroupPath);
        Assert.AreEqual("builder", inherited.Host.Username);
        Assert.AreEqual(2200, inherited.Host.Port);
        Assert.AreEqual(keyPath, inherited.Host.PrivateKeyReference);
        Assert.AreEqual(SshAuthenticationMethod.PrivateKey, inherited.Host.SshOptions.AuthenticationMethod);
        var cleared = result.Candidates.Single(candidate => candidate.Host.Name == "Cleared");
        Assert.AreEqual(ImportCandidateState.NeedsConfiguration, cleared.State);
        Assert.AreEqual(string.Empty, cleared.Host.Username);
        Assert.AreEqual(22, cleared.Host.Port);
        Assert.IsNull(cleared.Host.PrivateKeyReference);
        Assert.AreEqual(SshAuthenticationMethod.Password, cleared.Host.SshOptions.AuthenticationMethod);
        CollectionAssert.AreEqual(new[] { "username" }, cleared.PendingFields.ToArray());
        var global = result.Candidates.Single(candidate => candidate.Host.Name == "Global");
        Assert.AreEqual(ImportCandidateState.Ready, global.State);
        Assert.AreEqual("deploy", global.Host.Username);
        Assert.AreEqual(2222, global.Host.Port);
        Assert.AreEqual(keyPath, global.Host.PrivateKeyReference);
        Assert.IsFalse(File.Exists(keyPath));
    }

    [TestMethod]
    public async Task DefaultsDoNotHideInvalidSettingsOrExplicitAutomaticAuthentication()
    {
        using var workspace = new TestWorkspace();
        var path = workspace.Write(
            "config.yaml",
            """
            profileDefaults:
              ssh:
                options:
                  auth: password
                  user: deploy
            groups:
              - id: broken
                name: Broken
                defaults:
                  ssh:
                    options: []
            profiles:
              - type: ssh
                name: Invalid defaults
                group: broken
                options:
                  host: invalid-defaults.example.test
              - type: ssh
                name: Automatic
                options:
                  host: automatic.example.test
                  auth: null
              - type: ssh
                name: Agent
                options:
                  host: agent.example.test
                  auth: agent
              - type: ssh
                name: Invalid options
                options: false
            """);

        var result = await TestWorkspace.ImportAsync(path, ImportFormat.Tabby);

        Assert.IsTrue(result.Candidates.All(candidate => candidate.State == ImportCandidateState.Blocked));
        Assert.AreEqual("tabby-defaults-unsupported", SingleCode(result, "Invalid defaults"));
        Assert.AreEqual("tabby-authentication-auto-unsupported", SingleCode(result, "Automatic"));
        Assert.AreEqual("tabby-authentication-unsupported", SingleCode(result, "Agent"));
        Assert.IsTrue(result.Candidates.Single(candidate => candidate.Host.Name == "Invalid options")
            .Diagnostics.Any(diagnostic => diagnostic.Code == "tabby-options-invalid"));
    }

    [TestMethod]
    public async Task BlocksRoutesInheritedFromGlobalAndGroupDefaults()
    {
        using var workspace = new TestWorkspace();
        var path = workspace.Write(
            "config.yaml",
            """
            profileDefaults:
              ssh:
                options:
                  proxyCommand: synthetic-command
            profiles:
              - id: ssh:custom:global
                type: ssh
                name: Global defaults
                options:
                  host: global-defaults.example.test
                  user: operator
                  auth: "password"
              - id: ssh:custom:group
                type: ssh
                name: Group defaults
                group: production
                options:
                  host: group-defaults.example.test
                  user: operator
                  auth: "password"
            groups:
              - id: production
                name: Production
                defaults:
                  ssh:
                    options:
                      proxyCommand: synthetic-command
            """);

        var result = await TestWorkspace.ImportAsync(path, ImportFormat.Tabby);

        Assert.AreEqual(2, result.Candidates.Count);
        Assert.IsTrue(result.Candidates.All(candidate =>
            candidate.State == ImportCandidateState.Blocked &&
            candidate.Diagnostics.Any(diagnostic =>
                diagnostic.Code == "proxy-blocked")));
    }

    [TestMethod]
    public async Task ParentGroupDefaultsDoNotAffectChildProfiles()
    {
        using var workspace = new TestWorkspace();
        var path = workspace.Write(
            "config.yaml",
            """
            profiles:
              - id: ssh:custom:inherited-defaults
                type: ssh
                name: Inherited defaults
                group: child
                options:
                  host: inherited-defaults.example.test
                  user: operator
                  auth: "password"
            groups:
              - id: child
                name: Child
                parentGroupId: parent
              - id: parent
                name: Parent
                defaults:
                  ssh:
                    options:
                      proxyCommand: synthetic-command
            """);

        var result = await TestWorkspace.ImportAsync(path, ImportFormat.Tabby);

        var candidate = result.Candidates.Single();
        Assert.AreEqual(ImportCandidateState.Ready, candidate.State);
        Assert.AreEqual("Parent/Child", candidate.Host.GroupPath);
        Assert.AreEqual(0, candidate.Diagnostics.Count);
    }

    [TestMethod]
    public async Task AllowsEmptySshDefaults()
    {
        using var workspace = new TestWorkspace();
        var path = workspace.Write(
            "config.yaml",
            """
            profileDefaults:
              ssh:
                options: {}
            profiles:
              - id: ssh:custom:empty-defaults
                type: ssh
                name: Empty defaults
                options:
                  host: empty-defaults.example.test
                  user: operator
                  auth: "password"
            """);

        var result = await TestWorkspace.ImportAsync(path, ImportFormat.Tabby);

        Assert.AreEqual(
            ImportCandidateState.Ready,
            result.Candidates.Single().State);
    }

    [TestMethod]
    public async Task DoesNotGuessUnknownGroupNames()
    {
        using var workspace = new TestWorkspace();
        var path = workspace.Write(
            "config.yaml",
            """
            profiles:
              - id: ssh:custom:group-name
                type: ssh
                name: Group name
                group: Production
                options:
                  host: group-name.example.test
                  user: operator
                  auth: "password"
            groups:
              - id: production-id
                name: Production
            """);

        var result = await TestWorkspace.ImportAsync(path, ImportFormat.Tabby);

        var candidate = result.Candidates.Single();
        Assert.AreEqual(ImportCandidateState.Blocked, candidate.State);
        Assert.IsTrue(candidate.Diagnostics.Any(diagnostic =>
            diagnostic.Code == "tabby-group-unresolved"));
    }

    [TestMethod]
    public async Task BlocksMissingInvalidDuplicateAndCyclicGroups()
    {
        using var workspace = new TestWorkspace();
        var path = workspace.Write(
            "config.yaml",
            """
            profiles:
              - id: ssh:custom:missing
                type: ssh
                name: Missing group
                group: orphan
                options:
                  host: missing-group.example.test
                  user: operator
                  auth: "password"
              - id: ssh:custom:duplicate
                type: ssh
                name: Duplicate group
                group: duplicate
                options:
                  host: duplicate-group.example.test
                  user: operator
                  auth: "password"
              - id: ssh:custom:cycle
                type: ssh
                name: Cyclic group
                group: cycle-one
                options:
                  host: cyclic-group.example.test
                  user: operator
                  auth: "password"
            groups:
              - id: orphan
                name: Orphan
                parentGroupId: absent-parent
              - id: duplicate
                name: First duplicate
              - id: duplicate
                name: Second duplicate
              - id: cycle-one
                name: Cycle one
                parentGroupId: cycle-two
              - id: cycle-two
                name: Cycle two
                parentGroupId: cycle-one
            """);

        var result = await TestWorkspace.ImportAsync(path, ImportFormat.Tabby);

        Assert.AreEqual(3, result.Candidates.Count);
        Assert.IsTrue(result.Candidates.All(
            candidate => candidate.State == ImportCandidateState.Blocked));
        Assert.AreEqual(
            "tabby-group-unresolved",
            SingleCode(result, "Missing group"));
        Assert.AreEqual(
            "tabby-group-ambiguous",
            SingleCode(result, "Duplicate group"));
        Assert.AreEqual(
            "tabby-group-cycle",
            SingleCode(result, "Cyclic group"));
    }

    [TestMethod]
    public async Task BlocksGroupIdsAndParentsWithInvalidCharacters()
    {
        using var workspace = new TestWorkspace();
        var path = workspace.Write(
            "config.yaml",
            """
            profiles:
              - id: ssh:custom:bad-group-id
                type: ssh
                name: Bad group id
                group: "bad\u0001id"
                options:
                  host: bad-group-id.example.test
                  user: operator
                  auth: "password"
              - id: ssh:custom:bad-parent-id
                type: ssh
                name: Bad parent id
                group: child
                options:
                  host: bad-parent-id.example.test
                  user: operator
                  auth: "password"
            groups:
              - id: "bad\u0001id"
                name: Bad group
              - id: child
                name: Child
                parentGroupId: "parent\u0001id"
            """);

        var result = await TestWorkspace.ImportAsync(path, ImportFormat.Tabby);

        Assert.AreEqual(2, result.Candidates.Count);
        Assert.AreEqual(
            "tabby-group-invalid",
            SingleCode(result, "Bad group id"));
        Assert.AreEqual(
            "tabby-group-invalid",
            SingleCode(result, "Bad parent id"));
    }

    [TestMethod]
    public async Task ImportsProfilesWithoutIdsWhileBlockingExplicitInvalidIds()
    {
        using var workspace = new TestWorkspace();
        var path = workspace.Write(
            "config.yaml",
            """
            profiles:
              - type: ssh
                name: Missing id
                options:
                  host: missing-id.example.test
                  user: operator
                  auth: "password"
              - id: 42
                type: ssh
                name: Invalid id
                options:
                  host: invalid-id.example.test
                  user: operator
                  auth: "password"
            """);

        var result = await TestWorkspace.ImportAsync(path, ImportFormat.Tabby);

        Assert.AreEqual(2, result.Candidates.Count);
        Assert.IsTrue(result.Candidates.All(candidate => candidate.StableSourceKey is null));
        var missingId = result.Candidates.Single(candidate => candidate.Host.Name == "Missing id");
        Assert.AreEqual(ImportCandidateState.Ready, missingId.State);
        Assert.IsTrue(missingId.Location.Line > 0);
        Assert.AreEqual("profile[1]", missingId.Location.RecordId);
        Assert.AreEqual(
            "tabby-profile-id-invalid",
            SingleCode(result, "Invalid id"));
    }

    [TestMethod]
    public async Task KeepsMissingHostAndUserRowsVisible()
    {
        using var workspace = new TestWorkspace();
        var path = workspace.Write(
            "config.yaml",
            """
            profiles:
              - id: ssh:custom:missing-host
                type: ssh
                name: Missing host
                options:
                  user: operator
                  auth: "password"
              - id: ssh:custom:missing-user
                type: ssh
                name: Missing user
                options:
                  host: missing-user.example.test
                  auth: "password"
            """);

        var result = await TestWorkspace.ImportAsync(path, ImportFormat.Tabby);

        var missingHost = result.Candidates.Single(
            candidate => candidate.Host.Name == "Missing host");
        Assert.AreEqual(ImportCandidateState.Blocked, missingHost.State);
        Assert.IsTrue(missingHost.Diagnostics.Any(diagnostic =>
            diagnostic.Code == "address-invalid"));
        var missingUser = result.Candidates.Single(
            candidate => candidate.Host.Name == "Missing user");
        Assert.AreEqual(ImportCandidateState.NeedsConfiguration, missingUser.State);
        CollectionAssert.Contains(
            missingUser.PendingFields.ToArray(),
            "username");
    }

    [TestMethod]
    public async Task RejectsEncryptedConfigAndAutoDetectsIt()
    {
        using var workspace = new TestWorkspace();
        var path = workspace.Write(
            "config.yaml",
            """
            encrypted: true
            vault: synthetic-vault-content
            """);

        var exception = await Assert.ThrowsAsync<ImportFormatException>(
            () => TestWorkspace.ImportAsync(path, ImportFormat.Auto));

        Assert.AreEqual("tabby-config-encrypted", exception.Code);
    }

    [TestMethod]
    public async Task ReadsPasswordPresenceWithoutSerializingTheValue()
    {
        using var workspace = new TestWorkspace();
        const string secret = "synthetic-secret-value";
        var path = workspace.Write(
            "config.yaml",
            $$"""
            profiles:
              - id: ssh:custom:password
                type: ssh
                name: Password profile
                options:
                  host: password.example.test
                  user: operator
                  auth: "password"
                  "password": {{secret}}
            """);

        var result = await TestWorkspace.ImportAsync(path, ImportFormat.Tabby);
        var candidate = result.Candidates.Single();

        Assert.AreEqual(
            ImportCredentialPresence.Password,
            candidate.Credentials);
        Assert.IsTrue(candidate.Diagnostics.Any(diagnostic =>
            diagnostic.Code == "credential-migration-disabled"));
        var serialized = JsonSerializer.Serialize(result);
        Assert.IsFalse(serialized.Contains(secret, StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task RejectsAliasesCustomTagsMergeAndDuplicateKeys()
    {
        using var workspace = new TestWorkspace();
        var aliasPath = workspace.Write(
            "alias.yaml",
            """
            profiles:
              - &base
                id: ssh:custom:one
                type: ssh
              - *base
            """);
        var tagPath = workspace.Write(
            "tag.yaml",
            "profiles: !custom []\n");
        var mergePath = workspace.Write(
            "merge.yaml",
            """
            profiles:
              - id: ssh:custom:one
                <<: {type: ssh}
            """);
        var duplicatePath = workspace.Write(
            "duplicate.yaml",
            "profiles: []\nprofiles: []\n");

        Assert.AreEqual(
            "tabby-yaml-alias-unsupported",
            (await ImportErrorAsync(aliasPath)).Code);
        Assert.AreEqual(
            "tabby-yaml-tag-unsupported",
            (await ImportErrorAsync(tagPath)).Code);
        Assert.AreEqual(
            "tabby-yaml-merge-unsupported",
            (await ImportErrorAsync(mergePath)).Code);
        Assert.AreEqual(
            "tabby-yaml-duplicate-key",
            (await ImportErrorAsync(duplicatePath)).Code);
    }

    [TestMethod]
    public async Task EnforcesYamlDocumentDepthAndNodeLimits()
    {
        using var workspace = new TestWorkspace();
        var documentsPath = workspace.Write(
            "documents.yaml",
            "profiles: []\n---\nprofiles: []\n");
        var deepPath = workspace.Write(
            "deep.yaml",
            $"profiles: {new string('[', 70)}{new string(']', 70)}\n");
        var nodesPath = workspace.Write(
            "nodes.yaml",
            "profiles: [" +
            string.Join(",", Enumerable.Repeat("0", 100_001)) +
            "]\n");

        Assert.AreEqual(
            "tabby-yaml-document-limit",
            (await ImportErrorAsync(documentsPath)).Code);
        Assert.AreEqual(
            "tabby-yaml-depth-limit",
            (await ImportErrorAsync(deepPath)).Code);
        Assert.AreEqual(
            "tabby-yaml-node-limit",
            (await ImportErrorAsync(nodesPath)).Code);
    }

    [TestMethod]
    public async Task LeavesTheSourceFileUnchanged()
    {
        using var workspace = new TestWorkspace();
        var path = workspace.Write(
            "config.yaml",
            """
            profiles:
              - id: ssh:custom:read-only
                type: ssh
                name: Read only
                options:
                  host: read-only.example.test
                  user: operator
                  auth: "password"
            """);
        var before = SHA256.HashData(await File.ReadAllBytesAsync(path));

        _ = await TestWorkspace.ImportAsync(path, ImportFormat.Tabby);

        var after = SHA256.HashData(await File.ReadAllBytesAsync(path));
        CollectionAssert.AreEqual(before, after);
    }

    [TestMethod]
    public async Task RejectsMalformedYamlWithAGenericError()
    {
        using var workspace = new TestWorkspace();
        const string secret = "synthetic-malformed-value";
        var path = workspace.Write(
            "config.yaml",
            $"profiles:\n  - name: {secret}\n   options: [");

        var exception = await ImportErrorAsync(path);

        Assert.AreEqual("tabby-config-invalid", exception.Code);
        Assert.AreEqual("Tabby 配置文件无法解析", exception.Message);
        Assert.IsFalse(exception.Message.Contains(secret, StringComparison.Ordinal));
    }

    private static string SingleCode(ImportResult result, string name)
    {
        var diagnostics = result.Candidates
            .Single(candidate => candidate.Host.Name == name)
            .Diagnostics
            .ToArray();
        Assert.AreEqual(
            1,
            diagnostics.Length,
            $"{name} should have exactly one diagnostic");
        return diagnostics[0].Code;
    }

    private static Task<ImportFormatException> ImportErrorAsync(string path)
    {
        return Assert.ThrowsAsync<ImportFormatException>(
            () => TestWorkspace.ImportAsync(path, ImportFormat.Tabby));
    }
}
