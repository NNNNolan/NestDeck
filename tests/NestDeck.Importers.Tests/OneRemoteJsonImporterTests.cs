using System.Text;
using NestDeck.Core.Hosts;
using NestDeck.Core.Importing;

namespace NestDeck.Importers.Tests;

[TestClass]
public sealed class OneRemoteJsonImporterTests
{
    [TestMethod]
    public async Task MapsSshRdpAndSftpAndBlocksUnknownRecords()
    {
        using var workspace = new TestWorkspace();
        var password = $"credential-{Guid.NewGuid():N}";
        var json = """
            [
              {
                "Id": "ssh-1",
                "Protocol": "SSH",
                "ClassVersion": "Putty.SSH.V1",
                "DisplayName": "Web",
                "Address": "web.example.com",
                "Port": "22",
                "UserName": "alice",
                "Password": "__PASSWORD__",
                "OpenSftpOnConnected": true,
                "TreeNodes": ["Production", "Web"],
                "Tags": ["nginx"],
                "CommandBeforeConnected": "Write-Output should-not-run",
                "Note": "primary"
              },
              {
                "Id": "rdp-1",
                "Protocol": "RDP",
                "ClassVersion": "RDP.V1",
                "DisplayName": "Office",
                "Address": "rdp.example.com",
                "Port": "3390",
                "UserName": "alice",
                "Domain": "CORP",
                "GatewayMode": 2,
                "RdpWidth": 1920,
                "RdpHeight": 1080,
                "EnableClipboard": false
              },
              {
                "Id": "sftp-1",
                "Protocol": "SFTP",
                "ClassVersion": "SFTP.V1",
                "DisplayName": "Files",
                "Address": "files.example.com",
                "Port": "22",
                "UserName": "deploy",
                "UsePrivateKeyForConnect": true,
                "PrivateKey": "C:\\keys\\deploy.pem",
                "StartupPath": "/srv/app"
              },
              {
                "Id": "auto-gateway",
                "Protocol": "RDP",
                "ClassVersion": "RDP.V1",
                "DisplayName": "Auto",
                "Address": "auto.example.com",
                "Port": "3389",
                "UserName": "bob",
                "GatewayMode": 0,
                "GatewayHostName": "gateway.example.com",
                "GatewayUserName": "gateway-user"
              },
              {
                "Id": "ftp-1",
                "Protocol": "FTP",
                "ClassVersion": "FTP.V1",
                "DisplayName": "Legacy FTP",
                "Address": "ftp.example.com"
              }
            ]
            """.Replace("__PASSWORD__", password, StringComparison.Ordinal);
        var path = workspace.Write("1remote.json", json);

        var result = await TestWorkspace.ImportAsync(path, ImportFormat.OneRemoteJson);

        Assert.AreEqual(5, result.Candidates.Count);
        var ssh = result.Candidates[0];
        Assert.AreEqual(ImportCandidateState.NeedsConfiguration, ssh.State);
        Assert.IsTrue(ssh.CanSubmit);
        Assert.AreEqual("ssh-1", ssh.Location.RecordId);
        Assert.AreEqual("Production/Web", ssh.Host.GroupPath);
        Assert.AreEqual(SshDefaultEntry.Terminal, ssh.Host.SshOptions.DefaultEntry);
        Assert.IsTrue(ssh.Host.SshOptions.OpenSftpOnConnected);
        Assert.AreEqual(SshAuthenticationMethod.Password, ssh.Host.SshOptions.AuthenticationMethod);
        Assert.AreEqual(CredentialStrategy.AskEveryTime, ssh.Host.CredentialStrategy);
        Assert.IsNull(ssh.Host.CredentialReference);
        Assert.AreEqual(ImportCredentialPresence.Password, ssh.Credentials);
        CollectionAssert.Contains(ssh.PendingFields.ToArray(), "credential");
        CollectionAssert.Contains(ssh.IgnoredFields.ToArray(), "CommandBeforeConnected");
        Assert.IsFalse(ssh.ToString().Contains(password, StringComparison.Ordinal));
        Assert.IsTrue(File.ReadAllText(path).Contains(password, StringComparison.Ordinal));

        var rdp = result.Candidates[1];
        Assert.AreEqual(ImportCandidateState.Ready, rdp.State);
        Assert.AreEqual(ConnectionProtocol.Rdp, rdp.Host.Protocol);
        Assert.AreEqual("CORP", rdp.Host.RdpOptions.Domain);
        Assert.AreEqual(RdpGatewayMode.Direct, rdp.Host.RdpOptions.GatewayMode);
        Assert.AreEqual(1920, rdp.Host.RdpOptions.DesktopWidth);
        Assert.AreEqual(1080, rdp.Host.RdpOptions.DesktopHeight);
        Assert.IsFalse(rdp.Host.RdpOptions.TextClipboardEnabled);

        var sftp = result.Candidates[2];
        Assert.AreEqual(ImportCandidateState.Ready, sftp.State);
        Assert.AreEqual(ConnectionProtocol.Ssh, sftp.Host.Protocol);
        Assert.AreEqual(SshDefaultEntry.Sftp, sftp.Host.SshOptions.DefaultEntry);
        Assert.IsTrue(sftp.Host.SshOptions.OpenSftpOnConnected);
        Assert.AreEqual("/srv/app", sftp.Host.SshOptions.SftpStartupPath);
        Assert.AreEqual(SshAuthenticationMethod.PrivateKey, sftp.Host.SshOptions.AuthenticationMethod);
        Assert.AreEqual("C:\\keys\\deploy.pem", sftp.Host.PrivateKeyReference);

        var autoGateway = result.Candidates[3];
        Assert.AreEqual(ImportCandidateState.Blocked, autoGateway.State);
        Assert.IsTrue(autoGateway.Diagnostics.Any(item => item.Code == "gateway-auto-unsupported"));

        var unsupported = result.Candidates[4];
        Assert.AreEqual(ImportCandidateState.Blocked, unsupported.State);
        Assert.IsTrue(unsupported.Diagnostics.Any(item => item.Code == "unsupported-type"));
    }

    [TestMethod]
    public async Task OfficialExportWithoutIdMapsSupportedRecord()
    {
        using var workspace = new TestWorkspace();
        var path = workspace.Write(
            "20261211123000.json",
            """
            [
              {
                "Protocol": "SSH",
                "ClassVersion": "Putty.SSH.V1",
                "DisplayName": "Web",
                "Address": "web.example.com",
                "Port": "22",
                "UserName": "alice",
                "Password": "",
                "UsePrivateKeyForConnect": false,
                "AskPasswordWhenConnect": false,
                "OpenSftpOnConnected": false,
                "TreeNodes": ["Production", "Web"],
                "Tags": ["nginx"],
                "Note": "primary"
              }
            ]
            """);

        var result = await TestWorkspace.ImportAsync(path, ImportFormat.OneRemoteJson);

        Assert.AreEqual(ImportFormat.OneRemoteJson, result.Format);
        Assert.HasCount(1, result.Candidates);
        var candidate = result.Candidates[0];
        Assert.AreEqual(ImportFormat.OneRemoteJson, candidate.SourceFormat);
        Assert.AreEqual(ImportCandidateState.Ready, candidate.State);
        Assert.AreEqual("Web", candidate.Host.Name);
        Assert.AreEqual("Production/Web", candidate.Host.GroupPath);
        Assert.AreEqual("nginx", candidate.Host.Tags.Single());
        Assert.AreEqual("primary", candidate.Host.Notes);
        Assert.AreEqual("[0]", candidate.Location.RecordId);
        Assert.IsNull(candidate.StableSourceKey);
    }

    [TestMethod]
    public async Task RequiredGatewayMapsOnlyWhenHostAndUserAreKnown()
    {
        using var workspace = new TestWorkspace();
        var path = workspace.Write(
            "1remote.json",
            """
            [
              {
                "Protocol": "RDP",
                "ClassVersion": "RDP.V1",
                "DisplayName": "Gateway",
                "Address": "rdp.example.com",
                "Port": "3389",
                "UserName": "alice",
                "Domain": "CORP",
                "GatewayMode": 1,
                "GatewayHostName": "gateway.example.com",
                "GatewayPort": 443,
                "GatewayUserName": "gateway-user"
              }
            ]
            """);

        var result = await TestWorkspace.ImportAsync(path, ImportFormat.OneRemoteJson);

        Assert.AreEqual(1, result.Candidates.Count);
        var candidate = result.Candidates[0];
        Assert.AreEqual(ImportCandidateState.Ready, candidate.State);
        Assert.AreEqual(RdpGatewayMode.Required, candidate.Host.RdpOptions.GatewayMode);
        Assert.AreEqual("gateway.example.com", candidate.Host.RdpOptions.GatewayHost);
        Assert.AreEqual("gateway-user", candidate.Host.RdpOptions.GatewayUsername);
        Assert.IsNull(candidate.Host.RdpOptions.GatewayCredentialReference);
    }

    [TestMethod]
    public async Task RequiredGatewayCredentialKeepsProfileSubmittable()
    {
        using var workspace = new TestWorkspace();
        var gatewaySecret = "password";
        var path = workspace.Write(
            "1remote.json",
            """
            [
              {
                "Id": "gateway-with-credential",
                "Protocol": "RDP",
                "ClassVersion": "RDP.V1",
                "DisplayName": "Gateway",
                "Address": "rdp.example.com",
                "Port": "3389",
                "UserName": "alice",
                "GatewayMode": 1,
                "GatewayHostName": "gateway.example.com",
                "GatewayPort": 443,
                "GatewayUserName": "gateway-user",
                "GatewayPassword": "__GATEWAY_PASSWORD__"
              }
            ]
            """.Replace("__GATEWAY_PASSWORD__", gatewaySecret, StringComparison.Ordinal));

        var result = await TestWorkspace.ImportAsync(path, ImportFormat.OneRemoteJson);

        Assert.AreEqual(1, result.Candidates.Count);
        var candidate = result.Candidates[0];
        Assert.AreEqual(ImportCandidateState.NeedsConfiguration, candidate.State);
        Assert.IsTrue(candidate.CanSubmit);
        Assert.AreEqual(RdpGatewayMode.Required, candidate.Host.RdpOptions.GatewayMode);
        Assert.AreEqual("gateway.example.com", candidate.Host.RdpOptions.GatewayHost);
        Assert.AreEqual(443, candidate.Host.RdpOptions.GatewayPort);
        Assert.AreEqual("gateway-user", candidate.Host.RdpOptions.GatewayUsername);
        Assert.IsNull(candidate.Host.RdpOptions.GatewayCredentialReference);
        Assert.AreEqual(ImportCredentialPresence.GatewayPassword, candidate.Credentials);
        CollectionAssert.Contains(candidate.PendingFields.ToArray(), "gatewayCredential");
        Assert.IsTrue(candidate.Diagnostics.Any(item =>
            item.Code == "gateway-credential-needs-binding" &&
            item.Severity == ImportDiagnosticSeverity.Warning));
        Assert.IsFalse(candidate.Diagnostics.Any(item => item.Severity == ImportDiagnosticSeverity.Error));
        Assert.IsFalse(candidate.ToString().Contains(gatewaySecret, StringComparison.Ordinal));
        Assert.IsFalse(candidate.Diagnostics.Any(item =>
            item.Message.Contains(gatewaySecret, StringComparison.Ordinal)));
        Assert.IsTrue(File.ReadAllText(path).Contains(gatewaySecret, StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task RequiredGatewayInvalidModeHostOrUsernameStaysBlocked()
    {
        using var workspace = new TestWorkspace();
        var path = workspace.Write(
            "1remote.json",
            """
            [
              {
                "Id": "missing-gateway-host",
                "Protocol": "RDP",
                "ClassVersion": "RDP.V1",
                "DisplayName": "Missing host",
                "Address": "rdp.example.com",
                "Port": "3389",
                "UserName": "alice",
                "GatewayMode": 1,
                "GatewayPort": 443,
                "GatewayUserName": "gateway-user"
              },
              {
                "Id": "missing-gateway-user",
                "Protocol": "RDP",
                "ClassVersion": "RDP.V1",
                "DisplayName": "Missing user",
                "Address": "rdp.example.com",
                "Port": "3389",
                "UserName": "alice",
                "GatewayMode": 1,
                "GatewayHostName": "gateway.example.com",
                "GatewayPort": 443
              },
              {
                "Id": "invalid-gateway-host",
                "Protocol": "RDP",
                "ClassVersion": "RDP.V1",
                "DisplayName": "Invalid host",
                "Address": "rdp.example.com",
                "Port": "3389",
                "UserName": "alice",
                "GatewayMode": 1,
                "GatewayHostName": "bad host",
                "GatewayUserName": "gateway-user"
              },
              {
                "Id": "invalid-gateway-mode",
                "Protocol": "RDP",
                "ClassVersion": "RDP.V1",
                "DisplayName": "Invalid mode",
                "Address": "rdp.example.com",
                "Port": "3389",
                "UserName": "alice",
                "GatewayMode": 3,
                "GatewayHostName": "gateway.example.com",
                "GatewayUserName": "gateway-user"
              }
            ]
            """);

        var result = await TestWorkspace.ImportAsync(path, ImportFormat.OneRemoteJson);

        var missingHost = result.Candidates[0];
        Assert.AreEqual(ImportCandidateState.Blocked, missingHost.State);
        Assert.IsFalse(missingHost.CanSubmit);
        Assert.AreEqual(RdpGatewayMode.Required, missingHost.Host.RdpOptions.GatewayMode);
        Assert.AreEqual("gateway-user", missingHost.Host.RdpOptions.GatewayUsername);
        Assert.IsTrue(missingHost.Diagnostics.Any(item => item.Code == "gateway-host-missing"));

        var missingUser = result.Candidates[1];
        Assert.AreEqual(ImportCandidateState.Blocked, missingUser.State);
        Assert.IsFalse(missingUser.CanSubmit);
        Assert.AreEqual(RdpGatewayMode.Required, missingUser.Host.RdpOptions.GatewayMode);
        Assert.AreEqual("gateway.example.com", missingUser.Host.RdpOptions.GatewayHost);
        Assert.IsTrue(missingUser.Diagnostics.Any(item => item.Code == "gateway-user-missing"));

        var invalidHost = result.Candidates[2];
        Assert.AreEqual(ImportCandidateState.Blocked, invalidHost.State);
        Assert.IsFalse(invalidHost.CanSubmit);
        Assert.AreEqual(RdpGatewayMode.Required, invalidHost.Host.RdpOptions.GatewayMode);
        Assert.IsTrue(invalidHost.Diagnostics.Any(item => item.Code == "rdpGatewayHost-invalid"));

        var invalidMode = result.Candidates[3];
        Assert.AreEqual(ImportCandidateState.Blocked, invalidMode.State);
        Assert.IsFalse(invalidMode.CanSubmit);
        Assert.IsTrue(invalidMode.Diagnostics.Any(item => item.Code == "gateway-mode-unsupported"));
    }

    [TestMethod]
    public async Task NonArrayExportFailsExplicitly()
    {
        using var workspace = new TestWorkspace();
        var path = workspace.Write(
            "1remote.json",
            """
            { "Protocol": "SSH", "ClassVersion": "Putty.SSH.V1" }
            """);

        var exception = await Assert.ThrowsAsync<ImportFormatException>(
            () => TestWorkspace.ImportAsync(path, ImportFormat.OneRemoteJson));

        Assert.AreEqual("one-remote-array-required", exception.Code);
    }

    [TestMethod]
    [DataRow(ImportFormat.Auto, "format-unknown")]
    [DataRow(ImportFormat.OneRemoteSqlite, "format-not-supported")]
    public async Task LegacySqliteFileHasNoRemainingImportEngine(ImportFormat format, string expectedCode)
    {
        using var workspace = new TestWorkspace();
        var path = workspace.WriteBytes(
            "legacy.db",
            Encoding.ASCII.GetBytes("SQLite format 3\0"));

        var exception = await Assert.ThrowsAsync<ImportFormatException>(
            () => TestWorkspace.ImportAsync(path, format));

        Assert.AreEqual(expectedCode, exception.Code);
        Assert.IsFalse(exception.Code.StartsWith("one-remote-database-", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task SshHonorsExplicitPasswordModeAndSftpUsesKeyPath()
    {
        using var workspace = new TestWorkspace();
        var password = $"credential-{Guid.NewGuid():N}";
        var path = workspace.Write(
            "1remote.json",
            """
            [
              {
                "Id": "ssh-password",
                "Protocol": "SSH",
                "ClassVersion": "Putty.SSH.V1",
                "DisplayName": "Password",
                "Address": "password.example.com",
                "Port": "22",
                "UserName": "alice",
                "Password": "__PASSWORD__",
                "UsePrivateKeyForConnect": false,
                "PrivateKey": "C:\\keys\\stale.pem"
              },
              {
                "Id": "sftp-key",
                "Protocol": "SFTP",
                "ClassVersion": "SFTP.V1",
                "DisplayName": "Files",
                "Address": "files.example.com",
                "Port": "22",
                "UserName": "deploy",
                "UsePrivateKeyForConnect": false,
                "PrivateKey": "C:\\keys\\deploy.pem"
              },
              {
                "Id": "ssh-missing-key",
                "Protocol": "SSH",
                "ClassVersion": "Putty.SSH.V1",
                "DisplayName": "Missing key",
                "Address": "missing.example.com",
                "Port": "22",
                "UserName": "bob",
                "UsePrivateKeyForConnect": true
              }
            ]
            """.Replace("__PASSWORD__", password, StringComparison.Ordinal));

        var result = await TestWorkspace.ImportAsync(path, ImportFormat.OneRemoteJson);

        var passwordHost = result.Candidates[0];
        Assert.AreEqual(SshAuthenticationMethod.Password, passwordHost.Host.SshOptions.AuthenticationMethod);
        Assert.IsNull(passwordHost.Host.PrivateKeyReference);
        CollectionAssert.Contains(passwordHost.IgnoredFields.ToArray(), "PrivateKey");
        Assert.IsTrue(passwordHost.CanSubmit);
        Assert.IsFalse(passwordHost.ToString().Contains(password, StringComparison.Ordinal));
        Assert.IsTrue(File.ReadAllText(path).Contains(password, StringComparison.Ordinal));

        var keyHost = result.Candidates[1];
        Assert.AreEqual(SshAuthenticationMethod.PrivateKey, keyHost.Host.SshOptions.AuthenticationMethod);
        Assert.AreEqual("C:\\keys\\deploy.pem", keyHost.Host.PrivateKeyReference);
        Assert.IsTrue(keyHost.CanSubmit);

        var missingKey = result.Candidates[2];
        Assert.AreEqual(ImportCandidateState.NeedsConfiguration, missingKey.State);
        Assert.AreEqual(SshAuthenticationMethod.PrivateKey, missingKey.Host.SshOptions.AuthenticationMethod);
        Assert.IsFalse(missingKey.CanSubmit);
        CollectionAssert.Contains(missingKey.PendingFields.ToArray(), "privateKey");
    }

    [TestMethod]
    public async Task AlternateAndInheritedCredentialsRequireExplicitRebinding()
    {
        using var workspace = new TestWorkspace();
        var path = workspace.Write(
            "1remote.json",
            """
            [
              {
                "Id": "credentialed",
                "Protocol": "SSH",
                "ClassVersion": "Putty.SSH.V1",
                "DisplayName": "Credentialed",
                "Address": "credentialed.example.com",
                "Port": "22",
                "UserName": "alice",
                "InheritedCredentialName": "team-credential",
                "AlternateCredentials": [
                  { "Name": "backup", "UserName": "backup-user" }
                ]
              }
            ]
            """);

        var result = await TestWorkspace.ImportAsync(path, ImportFormat.OneRemoteJson);

        var candidate = result.Candidates[0];
        Assert.AreEqual(ImportCandidateState.NeedsConfiguration, candidate.State);
        Assert.IsFalse(candidate.CanSubmit);
        CollectionAssert.Contains(candidate.PendingFields.ToArray(), "inheritedCredential");
        CollectionAssert.Contains(candidate.PendingFields.ToArray(), "alternateCredentials");
        Assert.IsTrue(candidate.Diagnostics.Any(item => item.Code == "inherited-credential-unresolved"));
        Assert.IsTrue(candidate.Diagnostics.Any(item => item.Code == "alternate-credentials-unresolved"));
    }

    [TestMethod]
    public async Task InvalidRdpDimensionsBooleansAndGatewayDependenciesAreBlocked()
    {
        using var workspace = new TestWorkspace();
        var gatewayPassword = $"gateway-{Guid.NewGuid():N}";
        var path = workspace.Write(
            "1remote.json",
            """
            [
              {
                "Id": "invalid-display",
                "Protocol": "RDP",
                "ClassVersion": "RDP.V1",
                "DisplayName": "Display",
                "Address": "display.example.com",
                "Port": "3389",
                "UserName": "alice",
                "GatewayMode": 2,
                "RdpWidth": "wide",
                "RdpHeight": 900,
                "EnableClipboard": "false"
              },
              {
                "Id": "orphan-gateway",
                "Protocol": "RDP",
                "ClassVersion": "RDP.V1",
                "DisplayName": "Orphan",
                "Address": "orphan.example.com",
                "Port": "3389",
                "UserName": "bob",
                "GatewayHostName": "gateway.example.com",
                "GatewayUserName": "gateway-user"
              },
              {
                "Id": "bad-gateway",
                "Protocol": "RDP",
                "ClassVersion": "RDP.V1",
                "DisplayName": "Bad gateway",
                "Address": "gateway-target.example.com",
                "Port": "3389",
                "UserName": "carol",
                "GatewayMode": 1,
                "GatewayHostName": "gateway.example.com",
                "GatewayPassword": "__GATEWAY_PASSWORD__",
                "GatewayLogonMethod": 2
              },
              {
                "Id": "partial-size",
                "Protocol": "RDP",
                "ClassVersion": "RDP.V1",
                "DisplayName": "Partial size",
                "Address": "partial.example.com",
                "Port": "3389",
                "UserName": "dave",
                "GatewayMode": 2,
                "RdpWidth": 1280
              }
            ]
            """.Replace("__GATEWAY_PASSWORD__", gatewayPassword, StringComparison.Ordinal));

        var result = await TestWorkspace.ImportAsync(path, ImportFormat.OneRemoteJson);

        var display = result.Candidates[0];
        Assert.AreEqual(ImportCandidateState.Blocked, display.State);
        Assert.IsFalse(display.CanSubmit);
        Assert.IsTrue(display.Diagnostics.Any(item => item.Code == "rdp-width-invalid"));
        Assert.IsTrue(display.Diagnostics.Any(item => item.Code == "clipboard-invalid"));

        var orphan = result.Candidates[1];
        Assert.AreEqual(ImportCandidateState.Blocked, orphan.State);
        Assert.IsTrue(orphan.Diagnostics.Any(item => item.Code == "gateway-mode-unsupported"));

        var badGateway = result.Candidates[2];
        Assert.AreEqual(ImportCandidateState.Blocked, badGateway.State);
        Assert.IsFalse(badGateway.CanSubmit);
        Assert.IsTrue(badGateway.Diagnostics.Any(item => item.Code == "gateway-user-missing"));
        Assert.IsTrue(badGateway.Diagnostics.Any(item => item.Code == "gateway-logon-unsupported"));
        CollectionAssert.Contains(badGateway.PendingFields.ToArray(), "gatewayCredential");
        Assert.IsFalse(badGateway.ToString().Contains(gatewayPassword, StringComparison.Ordinal));
        Assert.IsTrue(File.ReadAllText(path).Contains(gatewayPassword, StringComparison.Ordinal));

        var partialSize = result.Candidates[3];
        Assert.AreEqual(ImportCandidateState.Blocked, partialSize.State);
        Assert.IsTrue(partialSize.Diagnostics.Any(item => item.Code == "rdp-size-incomplete"));
    }
}
