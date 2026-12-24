using System.Security.Cryptography;
using System.Text.Json;
using NestDeck.Core.Hosts;
using NestDeck.Core.Importing;

namespace NestDeck.Importers.Tests;

[TestClass]
public sealed class SecureCrtImporterTests
{
    private const string SyntheticCredentialMarker = "synthetic-credential-marker";

    private static readonly string SshSession = $"""
        S:"Protocol Name"=SSH2
        S:"Hostname"=web.example.test
        D:"[SSH2] Port"=00000898
        S:"Username"="deploy"
        S:"Session Name"="Web primary"
        S:"Password V2"={SyntheticCredentialMarker}
        D:"Session password Saved"=00000001
        S:"Identity Filename V2"=C:\keys\production
        """;

    [TestMethod]
    public async Task FolderReadsSshSessionsAndPreservesNestedGroups()
    {
        using var workspace = new TestWorkspace();
        var path = workspace.Write(
            "Sessions/Production/Web/prod.ini",
            SshSession);
        workspace.Write(
            "Sessions/__FolderData__.ini",
            "S:\"Name\"=ignored folder marker");
        workspace.Write(
            "Sessions/Default.ini",
            "S:\"Protocol Name\"=SSH2");
        workspace.Write(
            "Sessions/Production/readme.ini",
            "unrelated text");
        workspace.Write(
            "Sessions/Production/notes.txt",
            "S:\"Protocol Name\"=SSH2\r\nS:\"Hostname\"=ignored.example.test");
        var sessionsPath = Path.Combine(workspace.DirectoryPath, "Sessions");
        var before = SHA256.HashData(await File.ReadAllBytesAsync(path));

        var result = await TestWorkspace.ImportAsync(
            sessionsPath,
            ImportFormat.SecureCrt);

        var candidate = result.Candidates.Single();
        Assert.AreEqual(ImportCandidateState.Ready, candidate.State);
        Assert.AreEqual("Web primary", candidate.Host.Name);
        Assert.AreEqual("Production/Web", candidate.Host.GroupPath);
        Assert.AreEqual("web.example.test", candidate.Host.Address);
        Assert.AreEqual(2200, candidate.Host.Port);
        Assert.AreEqual("deploy", candidate.Host.Username);
        Assert.AreEqual(@"C:\keys\production", candidate.Host.PrivateKeyReference);
        Assert.AreEqual(
            SshAuthenticationMethod.PrivateKey,
            candidate.Host.SshOptions.AuthenticationMethod);
        CollectionAssert.Contains(
            candidate.IgnoredFields.ToArray(),
            "credentialStore");
        var diagnosticsText = string.Join(
            "\n",
            candidate.Diagnostics.Select(diagnostic => diagnostic.ToString()));
        Assert.IsFalse(diagnosticsText.Contains(
            SyntheticCredentialMarker,
            StringComparison.Ordinal));
        Assert.IsFalse(JsonSerializer.Serialize(candidate).Contains(
            SyntheticCredentialMarker,
            StringComparison.Ordinal));

        var after = SHA256.HashData(await File.ReadAllBytesAsync(path));
        CollectionAssert.AreEqual(before, after);
    }

    [TestMethod]
    public async Task AutoDetectsSingleSessionFileWithoutAddingAGroup()
    {
        using var workspace = new TestWorkspace();
        var path = workspace.Write("web.ini", SshSession);

        var result = await TestWorkspace.ImportAsync(path, ImportFormat.Auto);

        Assert.AreEqual(ImportFormat.SecureCrt, result.Format);
        var candidate = result.Candidates.Single();
        Assert.AreEqual(string.Empty, candidate.Host.GroupPath);
        Assert.AreEqual(2200, candidate.Host.Port);
    }

    [TestMethod]
    public async Task UnknownProtocolsAndFirewallRoutesAreBlocked()
    {
        using var workspace = new TestWorkspace();
        workspace.Write(
            "Sessions/Lab/direct.ini",
            """
            S:"Protocol Name"=SSH2
            S:"Hostname"=direct.example.test
            S:"Username"=operator
            S:"Firewall Name"=None
            """);
        workspace.Write(
            "Sessions/Lab/rdp.ini",
            """
            S:"Protocol Name"=RDP
            S:"Hostname"=desktop.example.test
            S:"Username"=operator
            """);
        workspace.Write(
            "Sessions/Lab/ssh1.ini",
            """
            S:"Protocol Name"=SSH1
            S:"Hostname"=legacy.example.test
            S:"Username"=operator
            """);
        workspace.Write(
            "Sessions/Lab/routed.ini",
            """
            S:"Protocol Name"=SSH2
            S:"Hostname"=routed.example.test
            S:"Username"=operator
            S:"Firewall Name"=Office proxy
            """);

        var result = await TestWorkspace.ImportAsync(
            Path.Combine(workspace.DirectoryPath, "Sessions"),
            ImportFormat.SecureCrt);

        Assert.AreEqual(4, result.Candidates.Count);
        var direct = result.Candidates.Single(candidate =>
            candidate.Host.Address == "direct.example.test");
        Assert.AreEqual(ImportCandidateState.Ready, direct.State);

        var protocol = result.Candidates.Single(candidate =>
            candidate.Host.Address == "desktop.example.test");
        Assert.AreEqual(ImportCandidateState.Blocked, protocol.State);
        Assert.IsTrue(protocol.Diagnostics.Any(diagnostic =>
            diagnostic.Code == "protocol-unsupported"));

        var ssh1 = result.Candidates.Single(candidate =>
            candidate.Host.Address == "legacy.example.test");
        Assert.AreEqual(ImportCandidateState.Blocked, ssh1.State);
        Assert.IsTrue(ssh1.Diagnostics.Any(diagnostic =>
            diagnostic.Code == "protocol-unsupported"));

        var route = result.Candidates.Single(candidate =>
            candidate.Host.Address == "routed.example.test");
        Assert.AreEqual(ImportCandidateState.Blocked, route.State);
        Assert.IsTrue(route.Diagnostics.Any(diagnostic =>
            diagnostic.Code == "proxy-blocked"));
    }

    [TestMethod]
    public async Task ConfigFolderDoesNotTurnTheSessionsFolderIntoAGroup()
    {
        using var workspace = new TestWorkspace();
        workspace.Write(
            "Config/Sessions/Clients/web.ini",
            SshSession);
        workspace.Write(
            "Config/Credentials/ops.ini",
            "S:\"Username\"=deploy\r\nS:\"Password V2\"=03:00");

        var result = await TestWorkspace.ImportAsync(
            Path.Combine(workspace.DirectoryPath, "Config"),
            ImportFormat.SecureCrt);

        var candidate = result.Candidates.Single();
        Assert.AreEqual("Clients", candidate.Host.GroupPath);
    }

    [TestMethod]
    public async Task LegacyIdentityAndDisabledPasswordsKeepPasswordAuthentication()
    {
        using var workspace = new TestWorkspace();
        workspace.Write(
            "Sessions/key.ini",
            """
            S:"Protocol Name"=SSH2
            S:"Hostname"=key.example.test
            S:"Username"=deploy
            S:"Identity Filename"=C:\keys\legacy
            """);
        workspace.Write(
            "Sessions/saved.ini",
            """
            S:"Protocol Name"=SSH2
            S:"Hostname"=saved.example.test
            S:"Username"=deploy
            S:"Identity Filename V2"=None
            D:"Session password Saved"=00000000
            """);

        var result = await TestWorkspace.ImportAsync(
            Path.Combine(workspace.DirectoryPath, "Sessions"),
            ImportFormat.SecureCrt);

        var key = result.Candidates.Single(candidate =>
            candidate.Host.Address == "key.example.test");
        Assert.AreEqual(@"C:\keys\legacy", key.Host.PrivateKeyReference);
        Assert.AreEqual(
            SshAuthenticationMethod.PrivateKey,
            key.Host.SshOptions.AuthenticationMethod);

        var passwordCandidate = result.Candidates.Single(candidate =>
            candidate.Host.Address == "saved.example.test");
        Assert.IsNull(passwordCandidate.Host.PrivateKeyReference);
        Assert.AreEqual(
            SshAuthenticationMethod.Password,
            passwordCandidate.Host.SshOptions.AuthenticationMethod);
        CollectionAssert.DoesNotContain(
            passwordCandidate.IgnoredFields.ToArray(),
            "credentialStore");
    }

    [TestMethod]
    public async Task ScriptsAreSummarizedAndUnresolvedKeysKeepPrivateKeyAuthentication()
    {
        using var workspace = new TestWorkspace();
        var path = workspace.Write("session.ini", """
            S:"Protocol Name"=SSH2
            S:"Hostname"=web.example.test
            S:"Username"=deploy
            S:"Identity Filename V2"=${SOURCE_KEY}
            S:"Initial Command"=fixture-startup-marker
            S:"Script Filename"=fixture-script-marker
            """);
        var bytes = await File.ReadAllBytesAsync(path);

        var candidate = (await TestWorkspace.ImportAsync(path, ImportFormat.SecureCrt)).Candidates.Single();

        Assert.IsFalse(candidate.CanSubmit);
        Assert.AreEqual(SshAuthenticationMethod.PrivateKey, candidate.Host.SshOptions.AuthenticationMethod);
        Assert.IsNull(candidate.Host.PrivateKeyReference);
        CollectionAssert.Contains(candidate.PendingFields.ToArray(), "privateKeyReference");
        CollectionAssert.Contains(candidate.IgnoredFields.ToArray(), "startupCommand");
        Assert.IsTrue(candidate.Diagnostics.Any(item => item.Code == "command-not-executed"));
        Assert.IsFalse(JsonSerializer.Serialize(candidate).Contains("fixture-startup-marker", StringComparison.Ordinal));
        Assert.IsFalse(JsonSerializer.Serialize(candidate).Contains("fixture-script-marker", StringComparison.Ordinal));
        CollectionAssert.AreEqual(bytes, await File.ReadAllBytesAsync(path));
    }
}
