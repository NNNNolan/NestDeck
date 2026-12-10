using System.Net.Sockets;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Remote.Core.Connections;
using Remote.Core.Security;
using Remote.Security;
using Remote.Sftp;
using Renci.SshNet.Common;
using Renci.SshNet.Messages.Transport;

namespace Remote.Sftp.Tests;

[TestClass]
public sealed class SftpConnectorTests
{
    [TestMethod]
    public void MapException_AuthenticationFailureRemainsAuthentication()
    {
        var connector = CreateConnector();

        var failure = connector.MapException(
            new SshAuthenticationException("bad password"));

        Assert.AreEqual(HostConnectionError.Authentication, failure.Error);
    }

    [TestMethod]
    public void MapException_ConnectionLossRemainsNetwork()
    {
        var connector = CreateConnector();

        var failure = connector.MapException(
            new SshConnectionException("connection lost", DisconnectReason.ConnectionLost));

        Assert.AreEqual(HostConnectionError.Network, failure.Error);
    }

    [TestMethod]
    public void MapException_SubsystemDenialIsProtocolNotPrivateKey()
    {
        var connector = CreateConnector();

        var failure = connector.MapException(
            new SshException("Subsystem 'sftp' could not be executed."));

        Assert.AreEqual(HostConnectionError.Protocol, failure.Error);
    }

    [TestMethod]
    public void MapException_SocketFailureRemainsNetwork()
    {
        var connector = CreateConnector();

        var failure = connector.MapException(
            new SocketException((int)SocketError.ConnectionRefused));

        Assert.AreEqual(HostConnectionError.Network, failure.Error);
    }

    [TestMethod]
    public void DirectoryPath_RequiresAbsolutePosix()
    {
        Assert.AreEqual("/readonly", SftpSession.ValidateDirectoryPath("/readonly"));
        foreach (var invalidPath in new[] { "relative", "C:\\remote", "/bad\npath", " " })
        {
            Assert.ThrowsExactly<ArgumentException>(
                () => SftpSession.ValidateDirectoryPath(invalidPath));
        }

        Assert.ThrowsExactly<ArgumentNullException>(
            () => SftpSession.ValidateDirectoryPath(null!));
    }

    private static SftpConnector CreateConnector()
    {
        return new SftpConnector(
            new NoSecrets(),
            new HostKeyTrustService());
    }

    private sealed class NoSecrets : ISecretProvider
    {
        public ValueTask<SecretMaterial?> ResolveAsync(
            SecretReference reference,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult<SecretMaterial?>(null);
        }
    }

}
