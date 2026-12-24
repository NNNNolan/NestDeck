using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.Core.Hosts;
using NestDeck.Core.Security;

namespace NestDeck.Core.Tests.Hosts;

[TestClass]
public sealed class HostProfileRulesTests
{
    [TestMethod]
    public void NormalizeOrThrow_TrimsValuesAndDeduplicatesTags()
    {
        var host = CreateHost() with
        {
            Name = "  Production  ",
            Address = "  prod.example.com  ",
            Username = "  operator  ",
            GroupPath = " /Prod/DB/ ",
            Tags = ["database", " Database ", "", "critical"],
            CredentialReference = "  credential-1  "
        };

        var normalized = HostProfileRules.NormalizeOrThrow(host);

        Assert.AreEqual("Production", normalized.Name);
        Assert.AreEqual("prod.example.com", normalized.Address);
        Assert.AreEqual("operator", normalized.Username);
        Assert.AreEqual("Prod/DB", normalized.GroupPath);
        CollectionAssert.AreEqual(new[] { "database", "critical" }, normalized.Tags.ToArray());
        Assert.AreEqual("credential-1", normalized.CredentialReference);
    }

    [TestMethod]
    public void NormalizeOrThrow_RejectsInvalidFieldsTogether()
    {
        var host = CreateHost() with
        {
            Id = Guid.Empty,
            Name = " ",
            Address = "host name",
            Username = "",
            Protocol = (ConnectionProtocol)999,
            Port = 0,
            Revision = -1
        };

        var exception = Assert.Throws<HostValidationException>(
            () => HostProfileRules.NormalizeOrThrow(host));

        var fields = exception.Errors
            .Select(error => error.Field)
            .ToHashSet(StringComparer.Ordinal)
            .ToArray();
        CollectionAssert.IsSubsetOf(
            new[] { "id", "name", "address", "protocol", "port", "revision" },
            fields);
    }

    [TestMethod]
    public void NormalizeOrThrow_RequiresUsernameOnlyForSshAndRdp()
    {
        var ssh = CreateHost() with { Username = string.Empty };
        var sshError = Assert.Throws<HostValidationException>(
            () => HostProfileRules.NormalizeOrThrow(ssh));
        CollectionAssert.Contains(
            sshError.Errors.Select(error => error.Field).ToArray(),
            "username");

        var rdp = CreateHost() with
        {
            Protocol = ConnectionProtocol.Rdp,
            Port = 3389,
            Username = string.Empty
        };
        var rdpError = Assert.Throws<HostValidationException>(
            () => HostProfileRules.NormalizeOrThrow(rdp));
        CollectionAssert.Contains(
            rdpError.Errors.Select(error => error.Field).ToArray(),
            "username");

        var optionalUsernameHosts = new[]
        {
            CreateHost() with
            {
                Protocol = ConnectionProtocol.Telnet,
                Port = 23,
                Username = string.Empty
            },
            CreateHost() with
            {
                Protocol = ConnectionProtocol.Serial,
                Port = 1,
                Address = "COM3",
                Username = string.Empty
            },
            CreateHost() with
            {
                Protocol = ConnectionProtocol.Vnc,
                Port = 5900,
                Username = string.Empty
            }
        };
        foreach (var host in optionalUsernameHosts)
        {
            var normalized = HostProfileRules.NormalizeOrThrow(host);
            Assert.AreEqual(string.Empty, normalized.Username);
        }
    }

    [TestMethod]
    public void NormalizeOrThrow_TelnetTerminalTypeAcceptsPrintableAsciiAndDefaultsWhenEmpty()
    {
        var name = new string('x', 37) + " ~!";
        var host = CreateHost() with
        {
            Protocol = ConnectionProtocol.Telnet,
            Port = 23,
            TelnetOptions = new TelnetOptions { TerminalType = $"  {name}  " }
        };
        Assert.AreEqual(name, HostProfileRules.NormalizeOrThrow(host).TelnetOptions.TerminalType);
        var blank = host with { TelnetOptions = new TelnetOptions { TerminalType = "  " } };
        Assert.AreEqual("xterm-256color", HostProfileRules.NormalizeOrThrow(blank).TelnetOptions.TerminalType);
    }

    [TestMethod]
    [DataRow("12345678901234567890123456789012345678901", "too-long")]
    [DataRow("xterm终端", "invalid-character")]
    [DataRow("xterm\u007f256", "invalid-character")]
    [DataRow("xterm\t256", "invalid-character")]
    public void NormalizeOrThrow_RejectsInvalidTelnetTerminalType(string terminalType, string code)
    {
        var host = CreateHost() with
        {
            Protocol = ConnectionProtocol.Telnet,
            Port = 23,
            TelnetOptions = new TelnetOptions { TerminalType = terminalType }
        };
        var error = Assert.Throws<HostValidationException>(() => HostProfileRules.NormalizeOrThrow(host));
        Assert.AreEqual(code, error.Errors.Single(e => e.Field == "telnetTerminalType").Code);
    }

    [TestMethod]
    public void GetDefaultPort_ReturnsProtocolDefaults()
    {
        Assert.AreEqual(22, HostProfileRules.GetDefaultPort(ConnectionProtocol.Ssh));
        Assert.AreEqual(3389, HostProfileRules.GetDefaultPort(ConnectionProtocol.Rdp));
        Assert.Throws<ArgumentOutOfRangeException>(
            () => HostProfileRules.GetDefaultPort((ConnectionProtocol)999));
    }

    [TestMethod]
    public void NormalizeGroupPath_RemovesEmptySegments()
    {
        Assert.AreEqual("Prod/DB", HostProfileRules.NormalizeGroupPath(" /Prod//DB/ "));
        Assert.AreEqual(string.Empty, HostProfileRules.NormalizeGroupPath(null));
    }

    [TestMethod]
    public void AreSameEndpoint_UsesProtocolPortAddressAndExactUsername()
    {
        var left = CreateHost() with
        {
            Protocol = ConnectionProtocol.Ssh,
            Port = 22,
            Address = "SERVER.example.com.",
            Username = "Admin"
        };
        var caseInsensitiveAddress = left with { Address = "server.example.com" };
        var caseSensitiveUsername = left with { Username = "admin" };
        var differentProtocol = left with { Protocol = ConnectionProtocol.Rdp, Port = 3389 };

        Assert.IsTrue(HostIdentityComparer.AreSameEndpoint(left, caseInsensitiveAddress));
        Assert.IsFalse(HostIdentityComparer.AreSameEndpoint(left, caseSensitiveUsername));
        Assert.IsFalse(HostIdentityComparer.AreSameEndpoint(left, differentProtocol));
    }

    [TestMethod]
    public void NormalizeOrThrow_NormalizesOptionsAndClearsInapplicableCredentials()
    {
        var host = CreateHost() with
        {
            CredentialStrategy = CredentialStrategy.AskEveryTime,
            CredentialReference = "  login-ref  ",
            PrivateKeyReference = "stale-key-ref",
            SshOptions = new SshOptions
            {
                AuthenticationMethod = SshAuthenticationMethod.Password,
                OpenSftpOnConnected = true,
                SftpStartupPath = "/srv/application",
                DefaultEntry = SshDefaultEntry.Terminal
            },
            RdpOptions = new RdpOptions
            {
                Domain = "  EXAMPLE  ",
                GatewayMode = RdpGatewayMode.Direct,
                GatewayHost = "  GW.Example.com.  ",
                GatewayPort = 443,
                GatewayUsername = "  GatewayAdmin  ",
                GatewayCredentialReference = "gateway-ref",
                DesktopWidth = 1920,
                DesktopHeight = 1080,
                TextClipboardEnabled = false
            }
        };

        var normalized = HostProfileRules.NormalizeOrThrow(host);

        Assert.AreEqual("login-ref", normalized.CredentialReference);
        Assert.IsNull(normalized.PrivateKeyReference);
        Assert.IsNull(normalized.RdpOptions.GatewayCredentialReference);
        Assert.AreEqual("EXAMPLE", normalized.RdpOptions.Domain);
        Assert.AreEqual("gw.example.com", normalized.RdpOptions.GatewayHost);
        Assert.AreEqual(443, normalized.RdpOptions.GatewayPort.Value);
        Assert.AreEqual("GatewayAdmin", normalized.RdpOptions.GatewayUsername);
        Assert.AreEqual(1920, normalized.RdpOptions.DesktopWidth.Value);
        Assert.AreEqual(1080, normalized.RdpOptions.DesktopHeight.Value);
        Assert.IsFalse(normalized.RdpOptions.TextClipboardEnabled);
        Assert.IsTrue(normalized.SshOptions.OpenSftpOnConnected);
        Assert.AreEqual("/srv/application", normalized.SshOptions.SftpStartupPath);
    }

    [TestMethod]
    public void NormalizeOrThrow_PreservesGatewayReferenceWhenRdpLoginIsAsked()
    {
        var host = CreateHost();
        var gatewayReference = HostSecretReferences.CreateRdpGateway(host.Id, Guid.NewGuid());
        var rdpHost = host with
        {
            Protocol = ConnectionProtocol.Rdp,
            Port = 3389,
            CredentialStrategy = CredentialStrategy.AskEveryTime,
            CredentialReference = null,
            RdpOptions = new RdpOptions
            {
                GatewayMode = RdpGatewayMode.Required,
                GatewayHost = "gw.example.com",
                GatewayPort = 443,
                GatewayUsername = "GatewayAdmin",
                GatewayCredentialReference = gatewayReference.Value
            }
        };

        var normalized = HostProfileRules.NormalizeOrThrow(rdpHost);

        Assert.AreEqual(gatewayReference.Value, normalized.RdpOptions.GatewayCredentialReference);
    }

    [TestMethod]
    public void NormalizeOrThrow_ClearsGatewayReferenceForDirectRdpAndSsh()
    {
        var host = CreateHost();
        var gatewayReference = HostSecretReferences.CreateRdpGateway(host.Id, Guid.NewGuid());
        var direct = host with
        {
            Protocol = ConnectionProtocol.Rdp,
            Port = 3389,
            RdpOptions = new RdpOptions
            {
                GatewayMode = RdpGatewayMode.Direct,
                GatewayCredentialReference = gatewayReference.Value
            }
        };
        var ssh = host with
        {
            RdpOptions = new RdpOptions
            {
                GatewayMode = RdpGatewayMode.Required,
                GatewayHost = "gw.example.com",
                GatewayPort = 443,
                GatewayUsername = "GatewayAdmin",
                GatewayCredentialReference = gatewayReference.Value
            }
        };

        var normalizedDirect = HostProfileRules.NormalizeOrThrow(direct);
        var normalizedSsh = HostProfileRules.NormalizeOrThrow(ssh);

        Assert.IsNull(normalizedDirect.RdpOptions.GatewayCredentialReference);
        Assert.IsNull(normalizedSsh.RdpOptions.GatewayCredentialReference);
    }

    [TestMethod]
    public void NormalizeOrThrow_NormalizesAndValidatesPrivateKeyPassphraseReference()
    {
        var privateKey = CreateHost() with
        {
            PrivateKeyReference = "key-path",
            SshOptions = new SshOptions
            {
                AuthenticationMethod = SshAuthenticationMethod.PrivateKey,
                PrivateKeyPassphraseReference = "  passphrase-ref  "
            }
        };

        var normalized = HostProfileRules.NormalizeOrThrow(privateKey);

        Assert.AreEqual("passphrase-ref", normalized.SshOptions.PrivateKeyPassphraseReference);

        var password = HostProfileRules.NormalizeOrThrow(privateKey with
        {
            SshOptions = privateKey.SshOptions with
            {
                AuthenticationMethod = SshAuthenticationMethod.Password
            }
        });
        Assert.IsNull(password.SshOptions.PrivateKeyPassphraseReference);

        var exception = Assert.Throws<HostValidationException>(
            () => HostProfileRules.NormalizeOrThrow(privateKey with
            {
                SshOptions = privateKey.SshOptions with
                {
                    PrivateKeyPassphraseReference = new string('x', 4097)
                }
            }));
        CollectionAssert.Contains(
            exception.Errors.Select(error => error.Field).ToArray(),
            "sshPrivateKeyPassphraseReference");
    }

    [TestMethod]
    public void NormalizeOrThrow_RejectsExplicitInvalidOptions()
    {
        var host = CreateHost() with
        {
            Protocol = ConnectionProtocol.Rdp,
            Port = 0,
            CredentialStrategy = (CredentialStrategy)999,
            SshOptions = new SshOptions
            {
                AuthenticationMethod = (SshAuthenticationMethod)999,
                DefaultEntry = (SshDefaultEntry)999,
                SftpStartupPath = "bad\0path"
            },
            RdpOptions = new RdpOptions
            {
                GatewayMode = (RdpGatewayMode)999,
                GatewayHost = "bad host",
                GatewayPort = 0,
                DesktopWidth = 800
            }
        };

        var exception = Assert.Throws<HostValidationException>(
            () => HostProfileRules.NormalizeOrThrow(host));
        var fields = exception.Errors.Select(error => error.Field).ToArray();

        CollectionAssert.IsSubsetOf(
            new[]
            {
                "port",
                "credentialStrategy",
                "sshAuthenticationMethod",
                "sshDefaultEntry",
                "sftpStartupPath",
                "rdpGatewayMode",
                "rdpGatewayHost",
                "rdpGatewayPort",
                "rdpDesktopSize"
            },
            fields);
    }

    [TestMethod]
    public void NormalizeOrThrow_RequiresAReferenceForStoredCredentials()
    {
        var missingPassword = CreateHost() with
        {
            CredentialStrategy = CredentialStrategy.StoredReference,
            CredentialReference = null
        };
        var passwordException = Assert.Throws<HostValidationException>(
            () => HostProfileRules.NormalizeOrThrow(missingPassword));
        CollectionAssert.Contains(
            passwordException.Errors.Select(error => error.Field).ToArray(),
            "credentialReference");

        var missingKey = CreateHost() with
        {
            CredentialStrategy = CredentialStrategy.StoredReference,
            CredentialReference = "stale-password",
            PrivateKeyReference = null,
            SshOptions = new SshOptions
            {
                AuthenticationMethod = SshAuthenticationMethod.PrivateKey
            }
        };
        var keyException = Assert.Throws<HostValidationException>(
            () => HostProfileRules.NormalizeOrThrow(missingKey));
        CollectionAssert.Contains(
            keyException.Errors.Select(error => error.Field).ToArray(),
            "privateKeyReference");
    }

    [TestMethod]
    public void AreSameEndpoint_DistinguishesRouteDomainAndSshEntry()
    {
        var terminal = CreateHost();
        var sftp = terminal with
        {
            SshOptions = new SshOptions { DefaultEntry = SshDefaultEntry.Sftp }
        };
        Assert.IsFalse(HostIdentityComparer.AreSameEndpoint(terminal, sftp));

        var rdp = CreateHost() with
        {
            Protocol = ConnectionProtocol.Rdp,
            Port = 3389,
            RdpOptions = new RdpOptions
            {
                Domain = "EXAMPLE",
                GatewayMode = RdpGatewayMode.Required,
                GatewayHost = "GW.example.com.",
                GatewayPort = 443,
                GatewayUsername = "GatewayAdmin"
            }
        };
        var sameRdp = rdp with
        {
            RdpOptions = rdp.RdpOptions with
            {
                Domain = "example",
                GatewayHost = "gw.example.com"
            }
        };
        Assert.IsTrue(HostIdentityComparer.AreSameEndpoint(rdp, sameRdp));
        Assert.IsFalse(HostIdentityComparer.AreSameEndpoint(
            rdp,
            sameRdp with { RdpOptions = sameRdp.RdpOptions with { Domain = "OTHER" } }));
        Assert.IsFalse(HostIdentityComparer.AreSameEndpoint(
            rdp,
            sameRdp with { RdpOptions = sameRdp.RdpOptions with { GatewayPort = 8443 } }));
        Assert.IsFalse(HostIdentityComparer.AreSameEndpoint(
            rdp,
            sameRdp with { RdpOptions = sameRdp.RdpOptions with { GatewayUsername = "gatewayadmin" } }));
    }

    [TestMethod]
    public void ReconcileCredentialReferences_ClearsOnlyTheChangedScope()
    {
        var ssh = CreateHost() with
        {
            CredentialReference = "ssh-login",
            PrivateKeyReference = "ssh-key"
        };
        var renamed = HostProfileRules.ReconcileCredentialReferences(
            ssh,
            ssh with { Name = "Renamed" });
        Assert.AreEqual("ssh-login", renamed.CredentialReference);
        Assert.AreEqual("ssh-key", renamed.PrivateKeyReference);

        var changedTarget = HostProfileRules.ReconcileCredentialReferences(
            ssh,
            ssh with { Address = "new.example.com" });
        Assert.IsNull(changedTarget.CredentialReference);
        Assert.IsNull(changedTarget.PrivateKeyReference);

        var rebound = HostProfileRules.ReconcileCredentialReferences(
            ssh,
            ssh with
            {
                Address = "new.example.com",
                CredentialReference = "new-login",
                PrivateKeyReference = "new-key"
            });
        Assert.AreEqual("new-login", rebound.CredentialReference);
        Assert.AreEqual("new-key", rebound.PrivateKeyReference);

        var rdp = CreateHost() with
        {
            Protocol = ConnectionProtocol.Rdp,
            Port = 3389,
            CredentialReference = "rdp-login",
            RdpOptions = new RdpOptions
            {
                Domain = "EXAMPLE",
                GatewayMode = RdpGatewayMode.Required,
                GatewayHost = "gw.example.com",
                GatewayPort = 443,
                GatewayUsername = "GatewayAdmin",
                GatewayCredentialReference = "gateway-login"
            }
        };
        var changedRoute = HostProfileRules.ReconcileCredentialReferences(
            rdp,
            rdp with
            {
                RdpOptions = rdp.RdpOptions with { GatewayHost = "other-gw.example.com" }
            });
        Assert.AreEqual("rdp-login", changedRoute.CredentialReference);
        Assert.IsNull(changedRoute.RdpOptions.GatewayCredentialReference);

        var changedDomain = HostProfileRules.ReconcileCredentialReferences(
            rdp,
            rdp with { RdpOptions = rdp.RdpOptions with { Domain = "OTHER" } });
        Assert.IsNull(changedDomain.CredentialReference);
        Assert.AreEqual("gateway-login", changedDomain.RdpOptions.GatewayCredentialReference);
    }

    private static HostProfile CreateHost()
    {
        return new HostProfile
        {
            Id = Guid.NewGuid(),
            Name = "Production",
            Address = "prod.example.com",
            Port = 22,
            Username = "operator",
            Protocol = ConnectionProtocol.Ssh,
            GroupPath = "Prod",
            Tags = ["database"],
            Revision = 0
        };
    }
}
