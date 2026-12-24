using System.Text.Json;
using NestDeck.Core.Hosts;
using NestDeck.Core.Importing;

namespace NestDeck.Importers.Tests;

[TestClass]
public sealed class SessionFolderImporterTests
{
    private const string PasswordMarker = "fixture-only-password";
    private const string CommandMarker = "fixture-only-startup";

    private const string Xshell = """
        [CONNECTION]
        Protocol=SSH
        Host=web.example.test
        Port=2200
        [CONNECTION:AUTHENTICATION]
        UserName=deploy
        Method=0
        Password=fixture-only-password
        [CONNECTION:LOGIN]
        StartupCommand=fixture-only-startup
        """;

    private const string FinalShell = """
        {
          "name": "Web primary",
          "host": "web.example.test",
          "port": "2200",
          "user_name": "deploy",
          "type": 1,
          "chose_auth_type": 1,
          "key_id": "",
          "proxy_id": "",
          "password": "fixture-only-password",
          "startup_command": "fixture-only-startup"
        }
        """;

    [TestMethod]
    [DataRow(ImportFormat.Xshell, "Sessions/Production/Web/Web primary.xsh")]
    [DataRow(ImportFormat.FinalShell, "conn/Production/Web/demo_connect_config.json")]
    public async Task RecognizesMetadataAndLeavesSourceBytesUnchanged(
        ImportFormat format,
        string relativePath)
    {
        using var workspace = new TestWorkspace();
        var path = workspace.Write(relativePath, format == ImportFormat.Xshell ? Xshell : FinalShell);
        workspace.Write("unrelated.json", "{\"setting\":true}");
        var sourceBytes = await File.ReadAllBytesAsync(path);

        var folderResult = await TestWorkspace.ImportAsync(workspace.DirectoryPath, format);
        var automatic = await TestWorkspace.ImportAsync(path, ImportFormat.Auto);
        var entry = folderResult.Candidates.Single();

        Assert.AreEqual(format, automatic.Format);
        Assert.AreEqual(string.Empty, automatic.Candidates.Single().Host.GroupPath);
        Assert.AreEqual(format, entry.SourceFormat);
        Assert.AreEqual(relativePath, entry.Location.SourceName);
        Assert.AreEqual(1, entry.Location.Line);
        Assert.AreEqual(ConnectionProtocol.Ssh, entry.Host.Protocol);
        Assert.AreEqual("Web primary", entry.Host.Name);
        Assert.AreEqual("web.example.test", entry.Host.Address);
        Assert.AreEqual(2200, entry.Host.Port);
        Assert.AreEqual("deploy", entry.Host.Username);
        Assert.AreEqual("Production/Web", entry.Host.GroupPath);
        Assert.AreEqual(CredentialStrategy.AskEveryTime, entry.Host.CredentialStrategy);
        Assert.IsNull(entry.Host.CredentialReference);
        Assert.IsNull(entry.Host.PrivateKeyReference);
        Assert.IsTrue(entry.CanSubmit);
        Assert.IsTrue(entry.Diagnostics.Any(item => item.Code == "credential-migration-disabled"));
        Assert.IsTrue(entry.Diagnostics.Any(item => item.Code == "command-not-executed"));
        Assert.IsFalse(JsonSerializer.Serialize(entry).Contains(PasswordMarker, StringComparison.Ordinal));
        Assert.IsFalse(JsonSerializer.Serialize(entry).Contains(CommandMarker, StringComparison.Ordinal));
        CollectionAssert.AreEqual(sourceBytes, await File.ReadAllBytesAsync(path));
    }

    [TestMethod]
    [DataRow(ImportFormat.Xshell, "ProxyName=Fixture", "proxy-blocked")]
    [DataRow(ImportFormat.Xshell, "[CONNECTION:PROXY]\nHost=proxy.example.test", "proxy-blocked")]
    [DataRow(ImportFormat.Xshell, "Method=PublicKey", "session-authentication-unsupported")]
    [DataRow(ImportFormat.Xshell, "UserKey=Fixture", "session-authentication-unsupported")]
    [DataRow(ImportFormat.Xshell, "Protocol=SSH1", "protocol-unsupported")]
    [DataRow(ImportFormat.Xshell, "Port=bogus", "port-invalid")]
    [DataRow(ImportFormat.FinalShell, "\"proxy_id\": \"Fixture\"", "proxy-blocked")]
    [DataRow(ImportFormat.FinalShell, "\"extra\": {\"jump_host\": \"Fixture\"}", "proxy-blocked")]
    [DataRow(ImportFormat.FinalShell, "\"auth_type\": 2", "session-authentication-unsupported")]
    [DataRow(ImportFormat.FinalShell, "\"private_key_id\": \"Fixture\"", "session-authentication-unsupported")]
    [DataRow(ImportFormat.FinalShell, "\"type\": 2", "protocol-unsupported")]
    [DataRow(ImportFormat.FinalShell, "\"port\": true", "port-invalid")]
    public async Task BlocksUnsupportedOrInvalidSettings(
        ImportFormat format,
        string field,
        string diagnostic)
    {
        using var workspace = new TestWorkspace();
        var path = format == ImportFormat.Xshell
            ? workspace.Write(
                "session.xsh",
                "[CONNECTION]\nHost=web.example.test\n" +
                (field.StartsWith("Method", StringComparison.Ordinal) ||
                 field.StartsWith("UserKey", StringComparison.Ordinal)
                    ? "[CONNECTION:AUTHENTICATION]\nUserName=deploy\n" + field
                    : field + "\n[CONNECTION:AUTHENTICATION]\nUserName=deploy"))
            : workspace.Write(
                "demo_connect_config.json",
                "{\"name\":\"Web\",\"host\":\"web.example.test\",\"user_name\":\"deploy\"," + field + "}");

        var result = await TestWorkspace.ImportAsync(path, ImportFormat.Auto);

        var entry = result.Candidates.Single();
        Assert.IsFalse(entry.CanSubmit);
        Assert.AreEqual(ImportCandidateState.Blocked, entry.State);
        Assert.IsTrue(entry.Diagnostics.Any(item => item.Code == diagnostic));
    }

    [TestMethod]
    public async Task InvalidFinalShellRecordDoesNotHideOtherSessions()
    {
        using var workspace = new TestWorkspace();
        workspace.Write("one_connect_config.json", FinalShell);
        workspace.Write("bad_connect_config.json", "{invalid");
        workspace.Write("settings.json", "{\"setting\":true}");

        var result = await TestWorkspace.ImportAsync(workspace.DirectoryPath, ImportFormat.FinalShell);

        Assert.AreEqual(2, result.Candidates.Count);
        Assert.IsTrue(result.Candidates.Single(row => row.Location.SourceName == "one_connect_config.json").CanSubmit);
        var rejected = result.Candidates.Single(row => row.Location.SourceName == "bad_connect_config.json");
        Assert.IsFalse(rejected.CanSubmit);
        Assert.IsTrue(rejected.Diagnostics.Any(item => item.Code == "session-record-invalid"));
    }

    [TestMethod]
    [DataRow("101")]
    [DataRow("\"101\"")]
    [DataRow("true")]
    [DataRow("\"invalid\"")]
    public async Task FinalShellRealProtocolCannotFallBackToSsh(string connectionType)
    {
        using var workspace = new TestWorkspace();
        var path = workspace.Write("desktop_connect_config.json",
            "{\"name\":\"Desktop\",\"host\":\"desktop.example.test\",\"user_name\":\"operator\",\"conection_type\":" +
            connectionType + "}");

        var candidate = (await TestWorkspace.ImportAsync(path, ImportFormat.Auto)).Candidates.Single();

        Assert.IsFalse(candidate.CanSubmit);
        Assert.IsTrue(candidate.Diagnostics.Any(item => item.Code == "protocol-unsupported"));
    }

    [TestMethod]
    [DataRow("\"authentication_type\":2", false)]
    [DataRow("\"secret_key_id\":\"managed-key\"", true)]
    [DataRow("\"authentication_type\":1,\"secret_key_id\":\"managed-key\"", true)]
    public async Task FinalShellManagedAuthenticationIsBlocked(string field, bool privateKey)
    {
        using var workspace = new TestWorkspace();
        var path = workspace.Write("session_connect_config.json",
            "{\"name\":\"Session\",\"host\":\"web.example.test\",\"user_name\":\"deploy\",\"conection_type\":100," +
            field + "}");

        var candidate = (await TestWorkspace.ImportAsync(path, ImportFormat.FinalShell)).Candidates.Single();

        Assert.IsFalse(candidate.CanSubmit);
        Assert.IsTrue(candidate.Diagnostics.Any(item => item.Code == "session-authentication-unsupported"));
        if (privateKey)
        {
            Assert.AreEqual(SshAuthenticationMethod.PrivateKey, candidate.Host.SshOptions.AuthenticationMethod);
            Assert.IsNull(candidate.Host.PrivateKeyReference);
            CollectionAssert.Contains(candidate.PendingFields.ToArray(), "privateKeyReference");
        }
    }

    [TestMethod]
    [DataRow(ImportFormat.FinalShell)]
    [DataRow(ImportFormat.Auto)]
    public async Task FinalShellResolvesRealFolderNamesAndExcludesHistory(ImportFormat format)
    {
        using var workspace = new TestWorkspace();
        workspace.Write("conn/one/folder.json", "{\"id\":\"clients\",\"name\":\"Clients\",\"parent_id\":\"root\"}");
        workspace.Write("conn/two/folder.json", "{\"id\":\"acme\",\"name\":\"Acme\",\"parent_id\":\"clients\"}");
        var path = workspace.Write("conn/two/prod_connect_config.json",
            "{\"id\":\"h1\",\"name\":\"Production\",\"host\":\"prod.example.test\",\"port\":2222," +
            "\"user_name\":\"deploy\",\"authentication_type\":1,\"conection_type\":100,\"parent_id\":\"acme\"}");
        var bytes = await File.ReadAllBytesAsync(path);
        foreach (var directory in new[] { "backup", "deleted", "temp", "blur_image_cache" })
        {
            workspace.Write(directory + "/conn/old_connect_config.json", FinalShell);
            workspace.Write(directory + "/conn/folder.json", "{\"id\":\"acme\",\"name\":\"Stale\",\"parent_id\":\"root\"}");
        }

        var result = await TestWorkspace.ImportAsync(workspace.DirectoryPath, format);

        var candidate = result.Candidates.Single();
        Assert.IsTrue(candidate.CanSubmit);
        Assert.AreEqual(ImportFormat.FinalShell, result.Format);
        Assert.AreEqual("Clients/Acme", candidate.Host.GroupPath);
        Assert.AreEqual("prod.example.test", candidate.Host.Address);
        Assert.AreEqual(2222, candidate.Host.Port);
        Assert.AreEqual(0, result.Diagnostics.Count);
        Assert.IsTrue(result.IsComplete);
        CollectionAssert.AreEqual(bytes, await File.ReadAllBytesAsync(path));
    }

    [TestMethod]
    [DataRow("missing", "root", "session-group-unresolved")]
    [DataRow("a", "a", "session-group-cycle")]
    public async Task FinalShellMissingOrCyclicGroupsBlockOnlyTheirRecord(string parent, string ancestor, string code)
    {
        using var workspace = new TestWorkspace();
        workspace.Write("conn/a/folder.json", "{\"id\":\"a\",\"name\":\"A\",\"parent_id\":\"" + ancestor + "\"}");
        workspace.Write("conn/a/blocked_connect_config.json",
            "{\"host\":\"blocked.example.test\",\"user_name\":\"deploy\",\"conection_type\":100,\"parent_id\":\"" + parent + "\"}");
        workspace.Write("conn/ready_connect_config.json",
            "{\"host\":\"ready.example.test\",\"user_name\":\"deploy\",\"conection_type\":100,\"parent_id\":\"root\"}");

        var result = await TestWorkspace.ImportAsync(workspace.DirectoryPath, ImportFormat.FinalShell);

        var blocked = result.Candidates.Single(candidate => candidate.Host.Address == "blocked.example.test");
        Assert.IsFalse(blocked.CanSubmit);
        Assert.IsTrue(blocked.Diagnostics.Any(item => item.Code == code));
        Assert.IsTrue(result.Candidates.Single(candidate => candidate.Host.Address == "ready.example.test").CanSubmit);
    }

    [TestMethod]
    public async Task FinalShellDuplicateFolderIdsAreNotChosenByFileOrder()
    {
        using var workspace = new TestWorkspace();
        workspace.Write("conn/a/folder.json", "{\"id\":\"group\",\"name\":\"A\",\"parent_id\":\"root\"}");
        workspace.Write("conn/b/folder.json", "{\"id\":\"group\",\"name\":\"B\",\"parent_id\":\"root\"}");
        workspace.Write("conn/a/host_connect_config.json",
            "{\"host\":\"web.example.test\",\"user_name\":\"deploy\",\"conection_type\":100,\"parent_id\":\"group\"}");

        var candidate = (await TestWorkspace.ImportAsync(workspace.DirectoryPath, ImportFormat.FinalShell)).Candidates.Single();

        Assert.IsFalse(candidate.CanSubmit);
        Assert.IsTrue(candidate.Diagnostics.Any(item => item.Code == "session-group-ambiguous"));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task FinalShellInvalidFolderCannotLeaveAnotherVersionOfItsIdImportable(bool invalidFirst)
    {
        using var workspace = new TestWorkspace();
        const string valid = "{\"id\":\"group\",\"name\":\"Valid\",\"parent_id\":\"root\"}";
        const string invalid = "{\"name\":{},\"parent_id\":\"root\",\"id\":\"group\"}";
        workspace.Write("conn/a/folder.json", invalidFirst ? invalid : valid);
        workspace.Write("conn/b/folder.json", invalidFirst ? valid : invalid);
        workspace.Write("conn/host_connect_config.json",
            "{\"host\":\"web.example.test\",\"user_name\":\"deploy\",\"conection_type\":100,\"parent_id\":\"group\"}");

        var result = await TestWorkspace.ImportAsync(workspace.DirectoryPath, ImportFormat.FinalShell);

        var candidate = result.Candidates.Single();
        Assert.AreEqual(ImportCandidateState.Blocked, candidate.State);
        Assert.IsFalse(candidate.CanSubmit);
        Assert.AreEqual(string.Empty, candidate.Host.GroupPath);
        Assert.IsTrue(candidate.Diagnostics.Any(item => item.Code == "session-group-ambiguous"));
        Assert.IsTrue(result.Diagnostics.Any(item => item.Code == "session-folder-invalid"));
    }

    [TestMethod]
    public async Task FinalShellVerifiedIdWithInvalidFieldsBlocksOnlyDependentHost()
    {
        using var workspace = new TestWorkspace();
        workspace.Write("conn/group/folder.json", "{\"id\":\"group\",\"name\":\"Group\",\"parent_id\":42}");
        workspace.Write("conn/blocked_connect_config.json",
            "{\"host\":\"blocked.example.test\",\"user_name\":\"deploy\",\"conection_type\":100,\"parent_id\":\"group\"}");
        workspace.Write("conn/ready_connect_config.json",
            "{\"host\":\"ready.example.test\",\"user_name\":\"deploy\",\"conection_type\":100,\"parent_id\":\"root\"}");

        var result = await TestWorkspace.ImportAsync(workspace.DirectoryPath, ImportFormat.FinalShell);

        var blocked = result.Candidates.Single(candidate => candidate.Host.Address == "blocked.example.test");
        Assert.IsFalse(blocked.CanSubmit);
        Assert.IsTrue(blocked.Diagnostics.Any(item => item.Code == "session-group-invalid"));
        Assert.IsTrue(result.Candidates.Single(candidate => candidate.Host.Address == "ready.example.test").CanSubmit);
        Assert.IsTrue(result.Diagnostics.Any(item => item.Code == "session-folder-invalid"));
    }

    [TestMethod]
    public async Task FinalShellMissingOrInvalidFolderIdsRemainFileDiagnostics()
    {
        using var workspace = new TestWorkspace();
        workspace.Write("conn/a/folder.json", "{\"name\":\"Missing ID\",\"parent_id\":\"root\"}");
        workspace.Write("conn/b/folder.json", "{\"id\":42,\"name\":\"Invalid ID\",\"parent_id\":\"root\"}");
        workspace.Write("conn/ready_connect_config.json",
            "{\"host\":\"ready.example.test\",\"user_name\":\"deploy\",\"conection_type\":100,\"parent_id\":\"root\"}");

        var result = await TestWorkspace.ImportAsync(workspace.DirectoryPath, ImportFormat.FinalShell);

        Assert.IsTrue(result.Candidates.Single().CanSubmit);
        Assert.AreEqual(2, result.Diagnostics.Count(item => item.Code == "session-folder-invalid"));
    }

    [TestMethod]
    public async Task FinalShellSingleFileDoesNotReadUnselectedFolderMetadata()
    {
        using var workspace = new TestWorkspace();
        workspace.Write("conn/folder.json", "{\"id\":\"group\",\"name\":\"Group\",\"parent_id\":\"root\"}");
        var path = workspace.Write("conn/host_connect_config.json",
            "{\"host\":\"web.example.test\",\"user_name\":\"deploy\",\"conection_type\":100,\"parent_id\":\"group\"}");

        var candidate = (await TestWorkspace.ImportAsync(path, ImportFormat.FinalShell)).Candidates.Single();

        Assert.IsFalse(candidate.CanSubmit);
        Assert.IsTrue(candidate.Diagnostics.Any(item => item.Code == "session-group-unresolved"));
    }

    [TestMethod]
    public async Task FinalShellHistoryOnlyFolderDoesNotImportItsSingleRecord()
    {
        using var workspace = new TestWorkspace();
        workspace.Write("backup/conn/old_connect_config.json", FinalShell);

        var result = await TestWorkspace.ImportAsync(workspace.DirectoryPath, ImportFormat.Auto);

        Assert.AreEqual(0, result.Candidates.Count);
        Assert.IsTrue(result.Diagnostics.Any(item => item.Code == "files-not-found"));
    }

    [TestMethod]
    [DataRow("PublicKey")]
    [DataRow("1")]
    public async Task XshellKeepsOnlyAnExplicitPrivateKeyFileReference(string method)
    {
        using var workspace = new TestWorkspace();
        var key = Path.Combine(workspace.DirectoryPath, "unread-private-key");
        var path = workspace.Write("session.xsh", "[CONNECTION]\nProtocol=SSH\nHost=web.example.test\n" +
            "[CONNECTION:AUTHENTICATION]\nUserName=deploy\nMethod=" + method + "\nUserKey=" + key);
        var bytes = await File.ReadAllBytesAsync(path);

        var candidate = (await TestWorkspace.ImportAsync(path, ImportFormat.Xshell)).Candidates.Single();

        Assert.IsTrue(candidate.CanSubmit);
        Assert.AreEqual(SshAuthenticationMethod.PrivateKey, candidate.Host.SshOptions.AuthenticationMethod);
        Assert.AreEqual(key, candidate.Host.PrivateKeyReference);
        Assert.IsFalse(File.Exists(key));
        CollectionAssert.AreEqual(bytes, await File.ReadAllBytesAsync(path));
    }

    [TestMethod]
    public async Task XshellConflictingAuthenticationIsBlocked()
    {
        using var workspace = new TestWorkspace();
        var path = workspace.Write("session.xsh", "[CONNECTION]\nHost=web.example.test\n" +
            "[CONNECTION:AUTHENTICATION]\nUserName=deploy\nMethod=0\nUserKey=" +
            Path.Combine(workspace.DirectoryPath, "private-key"));

        var candidate = (await TestWorkspace.ImportAsync(path, ImportFormat.Xshell)).Candidates.Single();

        Assert.IsFalse(candidate.CanSubmit);
        Assert.IsTrue(candidate.Diagnostics.Any(item => item.Code == "session-authentication-unsupported"));
    }
}
