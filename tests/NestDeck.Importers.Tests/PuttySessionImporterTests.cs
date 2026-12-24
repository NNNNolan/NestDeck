using System.Text;
using NestDeck.Core.Hosts;
using NestDeck.Core.Importing;

namespace NestDeck.Importers.Tests;

[TestClass]
public sealed class PuttySessionImporterTests
{
    [TestMethod]
    public async Task ReadsUtf16ExportWithMixedCaseRootDecodedNameAndUserAtHost()
    {
        using var workspace = new TestWorkspace();
        var keyPath = Path.Combine(workspace.DirectoryPath, "keys", "id_ed25519");
        var registryKeyPath = keyPath.Replace("\\", "\\\\", StringComparison.Ordinal);
        var content = $"""
            Windows Registry Editor Version 5.00

            [hkey_current_user\software\simontatham\putty\sessions\Prod%20Web]
            "hostname"="web.example.com"
            "protocol"="SSH"
            "portnumber"=dword:000008ae
            "username"="deploy"
            "publickeyfile"="{registryKeyPath}"

            [HKEY_CURRENT_USER\Software\SimonTatham\PuTTY\Sessions\Default%20Settings]
            "HostName"=""
            "Protocol"="ssh"

            [HKEY_CURRENT_USER\Software\SimonTatham\PuTTY\Sessions\user%40db.example.com]
            "HostName"="root@db.example.com"
            "Protocol"="ssh"
            """;
        var bytes = Encoding.Unicode.GetPreamble()
            .Concat(Encoding.Unicode.GetBytes(content))
            .ToArray();
        var path = workspace.WriteBytes("putty.reg", bytes);

        var result = await TestWorkspace.ImportAsync(path, ImportFormat.Auto);

        Assert.AreEqual(ImportFormat.PuTTY, result.Format);
        Assert.IsTrue(result.IsComplete);
        Assert.AreEqual(2, result.Candidates.Count);

        var production = result.Candidates[0];
        Assert.AreEqual("Prod Web", production.Host.Name);
        Assert.AreEqual("web.example.com", production.Host.Address);
        Assert.AreEqual(2222, production.Host.Port);
        Assert.AreEqual("deploy", production.Host.Username);
        Assert.AreEqual(ConnectionProtocol.Ssh, production.Host.Protocol);
        Assert.AreEqual(keyPath, production.Host.PrivateKeyReference);
        Assert.AreEqual(
            SshAuthenticationMethod.PrivateKey,
            production.Host.SshOptions.AuthenticationMethod);
        Assert.AreEqual(ImportCandidateState.Ready, production.State);
        Assert.IsTrue(production.CanSubmit);
        Assert.AreEqual(ImportCredentialPresence.None, production.Credentials);
        Assert.AreEqual("Prod Web", production.Location.RecordId);
        Assert.AreEqual(3, production.Location.Line);

        var database = result.Candidates[1];
        Assert.AreEqual("user@db.example.com", database.Host.Name);
        Assert.AreEqual("db.example.com", database.Host.Address);
        Assert.AreEqual("root", database.Host.Username);
        Assert.AreEqual(22, database.Host.Port);
        Assert.AreEqual(ImportCandidateState.Ready, database.State);
    }

    [TestMethod]
    public async Task BlocksUnsupportedProtocolProxyAndInvalidPortOnlyForTheirSessions()
    {
        using var workspace = new TestWorkspace();
        var path = workspace.Write(
            "putty.reg",
            """
            Windows Registry Editor Version 5.00

            [HKEY_CURRENT_USER\Software\SimonTatham\PuTTY\Sessions\Telnet]
            "HostName"="telnet.example.com"
            "Protocol"="telnet"
            "PortNumber"=dword:00000017

            [HKEY_CURRENT_USER\Software\SimonTatham\PuTTY\Sessions\Proxied]
            "HostName"="inside.example.com"
            "Protocol"="ssh"
            "ProxyMethod"=dword:00000001

            [HKEY_CURRENT_USER\Software\SimonTatham\PuTTY\Sessions\BadPort]
            "HostName"="bad.example.com"
            "Protocol"="ssh"
            "PortNumber"=dword:00000000

            [HKEY_CURRENT_USER\Software\SimonTatham\PuTTY\Sessions\NoProtocol]
            "HostName"="unknown.example.com"
            "PortNumber"=dword:00000016

            [HKEY_CURRENT_USER\Software\SimonTatham\PuTTY\Sessions\EnvironmentUser]
            "HostName"="environment.example.com"
            "Protocol"="ssh"
            "UserNameFromEnvironment"=dword:00000001

            [HKEY_CURRENT_USER\Software\SimonTatham\PuTTY\Sessions\Valid]
            "HostName"="valid.example.com"
            "Protocol"="ssh"
            "UserName"="alice"
            """);

        var result = await TestWorkspace.ImportAsync(path, ImportFormat.PuTTY);

        Assert.AreEqual(6, result.Candidates.Count);
        Assert.AreEqual(ImportCandidateState.Blocked, result.Candidates[0].State);
        Assert.IsTrue(result.Candidates[0].Diagnostics.Any(
            item => item.Code == "putty-protocol-unsupported"));
        Assert.AreEqual(ImportCandidateState.Blocked, result.Candidates[1].State);
        Assert.IsTrue(result.Candidates[1].Diagnostics.Any(
            item => item.Code == "putty-proxy-unsupported"));
        Assert.AreEqual(ImportCandidateState.Blocked, result.Candidates[2].State);
        Assert.IsTrue(result.Candidates[2].Diagnostics.Any(
            item => item.Code == "port-invalid"));
        Assert.AreEqual(ImportCandidateState.Blocked, result.Candidates[3].State);
        Assert.IsTrue(result.Candidates[3].Diagnostics.Any(
            item => item.Code == "putty-protocol-missing"));
        Assert.AreEqual(ImportCandidateState.Blocked, result.Candidates[4].State);
        Assert.IsTrue(result.Candidates[4].Diagnostics.Any(
            item => item.Code == "putty-auth-unsupported"));
        Assert.AreEqual(ImportCandidateState.Ready, result.Candidates[5].State);
        Assert.IsTrue(result.Candidates[5].CanSubmit);
    }

    [TestMethod]
    public async Task MalformedOrEmptyPortValuesRemainInvalidAndBlockSubmission()
    {
        using var workspace = new TestWorkspace();
        var path = workspace.Write(
            "putty.reg",
            """
            Windows Registry Editor Version 5.00

            [HKEY_CURRENT_USER\Software\SimonTatham\PuTTY\Sessions\MalformedPort]
            "HostName"="malformed.example.com"
            "Protocol"="ssh"
            "PortNumber"=dword:not-hex

            [HKEY_CURRENT_USER\Software\SimonTatham\PuTTY\Sessions\EmptyPort]
            "HostName"="empty.example.com"
            "Protocol"="ssh"
            "PortNumber"=
            """);

        var result = await TestWorkspace.ImportAsync(path, ImportFormat.PuTTY);

        Assert.AreEqual(2, result.Candidates.Count);
        Assert.IsTrue(result.Candidates.All(
            candidate => candidate.State == ImportCandidateState.Blocked));
        Assert.IsTrue(result.Candidates.All(candidate => !candidate.CanSubmit));
        Assert.IsTrue(result.Candidates.All(candidate => candidate.Host.Port == 0));
        Assert.IsTrue(result.Candidates.All(candidate =>
            candidate.Diagnostics.Any(item =>
                item.Code == "port-invalid" &&
                item.Severity == ImportDiagnosticSeverity.Error)));
    }

    [TestMethod]
    public async Task MalformedOrEmptyProxyMethodValuesRemainBlocking()
    {
        using var workspace = new TestWorkspace();
        var path = workspace.Write(
            "putty.reg",
            """
            Windows Registry Editor Version 5.00

            [HKEY_CURRENT_USER\Software\SimonTatham\PuTTY\Sessions\MalformedProxy]
            "HostName"="malformed-proxy.example.com"
            "Protocol"="ssh"
            "ProxyMethod"=dword:not-hex

            [HKEY_CURRENT_USER\Software\SimonTatham\PuTTY\Sessions\EmptyProxy]
            "HostName"="empty-proxy.example.com"
            "Protocol"="ssh"
            "ProxyMethod"=
            """);

        var result = await TestWorkspace.ImportAsync(path, ImportFormat.PuTTY);

        Assert.AreEqual(2, result.Candidates.Count);
        Assert.IsTrue(result.Candidates.All(
            candidate => candidate.State == ImportCandidateState.Blocked));
        Assert.IsTrue(result.Candidates.All(candidate => !candidate.CanSubmit));
        Assert.IsTrue(result.Candidates.All(candidate =>
            candidate.Diagnostics.Any(item =>
                item.Code == "putty-proxy-unsupported" &&
                item.Severity == ImportDiagnosticSeverity.Error)));
    }

    [TestMethod]
    public async Task RejectsOtherRegistryExportsWithSpecificReason()
    {
        using var workspace = new TestWorkspace();
        var path = workspace.Write(
            "other.reg",
            """
            Windows Registry Editor Version 5.00

            [HKEY_CURRENT_USER\Software\OtherVendor\Sessions\Web]
            "HostName"="web.example.com"
            """);

        var exception = await Assert.ThrowsAsync<ImportFormatException>(
            () => TestWorkspace.ImportAsync(path, ImportFormat.Auto));

        Assert.AreEqual("putty-session-root-missing", exception.Code);
    }

    [TestMethod]
    public async Task OmitsOnlyDefaultSettingsAndReportsOtherMissingAddresses()
    {
        using var workspace = new TestWorkspace();
        var path = workspace.Write(
            "putty.reg",
            """
            Windows Registry Editor Version 5.00

            [HKEY_CURRENT_USER\Software\SimonTatham\PuTTY\Sessions\Default%20Settings]
            "HostName"=""
            "Protocol"="ssh"

            [HKEY_CURRENT_USER\Software\SimonTatham\PuTTY\Sessions\Broken]
            "HostName"=""
            "Protocol"="ssh"
            """);

        var result = await TestWorkspace.ImportAsync(path, ImportFormat.PuTTY);

        Assert.AreEqual(1, result.Candidates.Count);
        var candidate = result.Candidates[0];
        Assert.AreEqual("Broken", candidate.Host.Name);
        Assert.AreEqual(ImportCandidateState.Blocked, candidate.State);
        Assert.IsFalse(candidate.CanSubmit);
        Assert.IsTrue(candidate.Diagnostics.Any(item => item.Code == "address-invalid"));
    }

    [TestMethod]
    public async Task KeepsSupportedPpkReferenceAndNeverEmitsPasswordCommandOrSourceLines()
    {
        using var workspace = new TestWorkspace();
        var passwordMarker = "not-a-real-secret";
        var commandMarker = "not-an-executed-command";
        var keyPath = Path.Combine(workspace.DirectoryPath, "keys", "prod.ppk");
        var registryKeyPath = keyPath.Replace("\\", "\\\\", StringComparison.Ordinal);
        var content = $"""
            Windows Registry Editor Version 5.00

            [HKEY_CURRENT_USER\Software\SimonTatham\PuTTY\Sessions\KeyOnly]
            "HostName"="key.example.com"
            "Protocol"="ssh"
            "UserName"="alice"
            "PublicKeyFile"="{registryKeyPath}"
            "Password"="{passwordMarker}"
            "RemoteCommand"="{commandMarker}"
            """;
        var path = workspace.Write("putty.reg", content);

        var result = await TestWorkspace.ImportAsync(path, ImportFormat.Auto);

        Assert.AreEqual(1, result.Candidates.Count);
        var candidate = result.Candidates[0];
        Assert.AreEqual(ImportCandidateState.Ready, candidate.State);
        Assert.IsTrue(candidate.CanSubmit);
        Assert.AreEqual(ImportCredentialPresence.None, candidate.Credentials);
        Assert.AreEqual(keyPath, candidate.Host.PrivateKeyReference);
        Assert.AreEqual(
            SshAuthenticationMethod.PrivateKey,
            candidate.Host.SshOptions.AuthenticationMethod);
        Assert.AreEqual(0, candidate.PendingFields.Count);
        Assert.IsTrue(candidate.Diagnostics.Any(item => item.Code == "putty-command-ignored"));
        CollectionAssert.Contains(candidate.IgnoredFields.ToArray(), "remoteCommand");

        var visible = string.Join(
            "\n",
            candidate.Diagnostics.Select(item => item.Message)
                .Concat(result.Diagnostics.Select(item => item.Message)));
        Assert.IsFalse(visible.Contains(passwordMarker, StringComparison.Ordinal));
        Assert.IsFalse(visible.Contains(commandMarker, StringComparison.Ordinal));
        Assert.AreEqual(content, File.ReadAllText(path));
    }

    [TestMethod]
    public async Task RelativePuttyKeyIsPendingRatherThanResolvedAgainstProcessDirectory()
    {
        using var workspace = new TestWorkspace();
        var path = workspace.Write("putty.reg", """
            Windows Registry Editor Version 5.00
            [HKEY_CURRENT_USER\Software\SimonTatham\PuTTY\Sessions\Key]
            "HostName"="key.example.test"
            "Protocol"="ssh"
            "UserName"="alice"
            "PublicKeyFile"="keys/prod.ppk"
            """
        );

        var result = await TestWorkspace.ImportAsync(path, ImportFormat.PuTTY);

        var candidate = result.Candidates.Single();
        Assert.AreEqual(ImportCandidateState.NeedsConfiguration, candidate.State);
        Assert.IsNull(candidate.Host.PrivateKeyReference);
        Assert.AreEqual(SshAuthenticationMethod.PrivateKey, candidate.Host.SshOptions.AuthenticationMethod);
        Assert.IsFalse(candidate.CanSubmit);
    }

    [TestMethod]
    public async Task SanitizesControlCharactersFromSourceRecordId()
    {
        using var workspace = new TestWorkspace();
        var path = workspace.Write(
            "putty.reg",
            """
            Windows Registry Editor Version 5.00

            [HKEY_CURRENT_USER\Software\SimonTatham\PuTTY\Sessions\Line%0AInjection]
            "HostName"="safe.example.com"
            "Protocol"="ssh"
            "UserName"="alice"
            """);

        var result = await TestWorkspace.ImportAsync(path, ImportFormat.PuTTY);

        Assert.AreEqual(1, result.Candidates.Count);
        var candidate = result.Candidates[0];
        Assert.AreEqual("LineInjection", candidate.Location.RecordId);
        Assert.IsFalse(candidate.Location.ToString().Contains('\r'));
        Assert.IsFalse(candidate.Location.ToString().Contains('\n'));
    }
}
