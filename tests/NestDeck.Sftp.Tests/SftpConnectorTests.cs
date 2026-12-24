using System.Net.Sockets;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.Core.Connections;
using NestDeck.Core.Security;
using NestDeck.Security;
using NestDeck.Sftp;
using NestDeck.Protocols.Ssh.Channels;
using NestDeck.Protocols.Ssh.Diagnostics;
using NestDeck.Protocols.Ssh.Sftp;

namespace NestDeck.Sftp.Tests;

[TestClass]
public sealed class SftpConnectorTests
{
    [TestMethod]
    public void MapException_AuthenticationFailureRemainsAuthentication()
    {
        var failure = new HostConnectionException(
            HostConnectionError.Authentication,
            "authentication failed");

        Assert.AreSame(failure, SftpConnector.MapException(failure));
    }

    [TestMethod]
    public void MapException_ConnectionLossRemainsNetwork()
    {
        var failure = SftpConnector.MapException(
            new SshConnectionClosedException(
                SshFailureReason.ClosedByPeer,
                SshPhase.Open,
                "connection lost"));

        Assert.AreEqual(HostConnectionError.Network, failure.Error);
    }

    [TestMethod]
    public void MapException_SubsystemDenialIsProtocolNotPrivateKey()
    {
        var failure = SftpConnector.MapException(
            new SftpUnavailableException("Subsystem 'sftp' could not be executed.")
            {
                FailureKind = SftpUnavailableKind.SubsystemRejected,
            });

        Assert.AreEqual(HostConnectionError.Protocol, failure.Error);
    }

    [TestMethod]
    public void MapException_ChannelOpenDenialIsProtocol()
    {
        var failure = SftpConnector.MapException(
            new SshChannelException(
                SshFailureReason.ChannelOpenFailed,
                "channel rejected"));

        Assert.AreEqual(HostConnectionError.Protocol, failure.Error);
    }

    [TestMethod]
    public void MapException_SftpHandshakeTimeoutIsTimeout()
    {
        var failure = SftpConnector.MapException(
            new SftpUnavailableException("handshake paused")
            {
                FailureKind = SftpUnavailableKind.HandshakeTimeout,
            });

        Assert.AreEqual(HostConnectionError.Timeout, failure.Error);
    }

    [TestMethod]
    public void MapException_SocketFailureRemainsNetwork()
    {
        var failure = SftpConnector.MapException(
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
}
