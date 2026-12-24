using System.Net;
using System.Net.Sockets;
using NestDeck.Core.Connections;
using NestDeck.Core.Files;
using NestDeck.Core.Security;
using NestDeck.Security;
using NestDeck.Sftp;
using NestDeck.Protocols.Ssh.Sftp;

namespace NestDeck.Sftp.Tests;

[TestClass]
public sealed class SftpBoundaryTests
{
    [TestMethod]
    public void Mapper_UsesSymlinkBeforeDirectoryAndFormatsUnixMetadata()
    {
        var directory = FakeSftpBackend.CreateEntry(
            "/srv/config.d",
            permissions: 0x1ED,
            size: 4096,
            directory: true);
        var file = FakeSftpBackend.CreateEntry(
            "/srv/readme.txt",
            permissions: 0x1A4,
            size: 123);
        var symlink = FakeSftpBackend.CreateEntry(
            "/srv/latest",
            permissions: 0x1ED,
            size: 7,
            symbolicLink: true);
        var socket = FakeSftpBackend.CreateEntry(
            "/srv/socket",
            permissions: 0x1A4) with
        {
            Attributes = FakeSftpBackend.CreateEntry(
                "/srv/socket",
                permissions: 0x1A4).Attributes with
            {
                Permissions = 0xC1A4,
            },
        };

        var directoryEntry = SftpEntryMapper.ToEntry(directory);
        var fileEntry = SftpEntryMapper.ToEntry(file);
        var symlinkEntry = SftpEntryMapper.ToEntry(symlink);
        var socketEntry = SftpEntryMapper.ToEntry(socket);

        Assert.AreEqual(FileEntryKind.Directory, directoryEntry.Kind);
        Assert.AreEqual(0, directoryEntry.Size);
        Assert.AreEqual("drwxr-xr-x", directoryEntry.Permissions);
        Assert.AreEqual(FileEntryKind.File, fileEntry.Kind);
        Assert.AreEqual(123, fileEntry.Size);
        Assert.AreEqual("-rw-r--r--", fileEntry.Permissions);
        Assert.AreEqual(FileEntryKind.SymbolicLink, symlinkEntry.Kind);
        Assert.AreEqual("lrwxr-xr-x", symlinkEntry.Permissions);
        Assert.AreEqual(FileEntryKind.Other, socketEntry.Kind);
        Assert.AreEqual(TimeSpan.Zero, fileEntry.LastWriteTimeUtc?.Offset);
    }

    [DataTestMethod]
    [DataRow(0x81A4, 0x1A4, "-rw-r--r--")]
    [DataRow(0x81E4, 0x1E4, "-rwxr--r--")]
    [DataRow(0x89ED, 0x9ED, "-rwsr-xr-x")]
    [DataRow(0x85ED, 0x5ED, "-rwxr-sr-x")]
    [DataRow(0x83ED, 0x3ED, "-rwxr-xr-t")]
    [DataRow(0x87ED, 0x7ED, "-rwxr-sr-t")]
    [DataRow(0x89A4, 0x9A4, "-rwSr--r--")]
    [DataRow(0x85A4, 0x5A4, "-rw-r-Sr--")]
    [DataRow(0x83A4, 0x3A4, "-rw-r--r-T")]
    public void Mapper_PreservesTheActualTwelveBitUnixMode(
        int attributesMode,
        int expectedMode,
        string expectedPermissions)
    {
        var entry = FakeSftpBackend.CreateEntry(
            "/srv/readme.txt",
            size: 123) with
        {
            Attributes = FakeSftpBackend.CreateEntry(
                "/srv/readme.txt",
                size: 123).Attributes with
            {
                Permissions = (uint)attributesMode,
            },
        };

        var mapped = SftpEntryMapper.ToEntry(entry);

        Assert.IsNotNull(mapped.UnixMode);
        Assert.AreEqual(
            (UnixFileMode)expectedMode,
            mapped.UnixMode.Value);
        Assert.AreEqual(expectedPermissions, mapped.Permissions);
    }

    [TestMethod]
    public void Mapper_DoesNotTreatMissingFileTypeAsRegularFile()
    {
        var entry = FakeSftpBackend.CreateEntry(
            "/srv/unknown") with
        {
            Attributes = FakeSftpBackend.CreateEntry(
                "/srv/unknown").Attributes with
            {
                Permissions = 0x1A4,
                Size = 0,
            },
        };

        var mapped = SftpEntryMapper.ToEntry(entry);

        Assert.AreEqual(FileEntryKind.Other, mapped.Kind);
        Assert.IsNull(mapped.UnixMode);
        Assert.IsNull(mapped.Permissions);
    }

    [TestMethod]
    public void Mapper_HidesMissingUnixIdentity()
    {
        var entry = FakeSftpBackend.CreateEntry(
            "/srv/readme.txt",
            size: 123) with
        {
            Attributes = FakeSftpBackend.CreateEntry(
                "/srv/readme.txt",
                size: 123).Attributes with
            {
                Flags = SftpAttributeFields.Size |
                    SftpAttributeFields.Permissions |
                    SftpAttributeFields.Times,
            },
        };

        var mapped = SftpEntryMapper.ToEntry(entry);

        Assert.IsNull(mapped.UserId);
        Assert.IsNull(mapped.GroupId);
    }

    [TestMethod]
    public void Mapper_DistinguishesKnownZeroPermissionsFromMissing()
    {
        var entry = FakeSftpBackend.CreateEntry(
            "/srv/readme.txt",
            size: 123) with
        {
            Attributes = FakeSftpBackend.CreateEntry(
                "/srv/readme.txt",
                size: 123).Attributes with
            {
                Permissions = 0x8000,
            },
        };

        var mapped = SftpEntryMapper.ToEntry(entry);

        Assert.IsNotNull(mapped.UnixMode);
        Assert.AreEqual(UnixFileMode.None, mapped.UnixMode.Value);
        Assert.AreEqual("----------", mapped.Permissions);
    }

    [TestMethod]
    public void Mapper_PreservesZeroUnixIdentity()
    {
        var entry = FakeSftpBackend.CreateEntry(
            "/srv/readme.txt",
            size: 123,
            userId: 0,
            groupId: 0);

        var mapped = SftpEntryMapper.ToEntry(entry);

        Assert.AreEqual(0, mapped.UserId);
        Assert.AreEqual(0, mapped.GroupId);
    }

    [TestMethod]
    public void PosixPathRules_KeepPathsRelativeAndRejectTraversalLeaves()
    {
        Assert.AreEqual("/srv", FilePathRules.GetDirectoryName("/srv/file.txt", FilePathStyle.Posix));
        Assert.AreEqual("/", FilePathRules.GetDirectoryName("/file.txt", FilePathStyle.Posix));
        Assert.AreEqual("file.txt", FilePathRules.GetFileName("/srv/file.txt", FilePathStyle.Posix));
        Assert.AreEqual("/srv/file.txt", FilePathRules.Combine("/srv", "file.txt", FilePathStyle.Posix));
        Assert.ThrowsExactly<ArgumentException>(() => FilePathRules.ValidateLeafName(".."));
        Assert.ThrowsExactly<ArgumentException>(() => FilePathRules.ValidateLeafName("../escape"));
    }

    [TestMethod]
    public async Task AlreadyCancelledConnect_DoesNotResolveCredentials()
    {
        var secrets = new CountingSecretProvider();
        var connector = new SftpConnector(secrets, new HostKeyTrustService());
        var spec = new SshConnectionSpec(
            NetworkEndpoint.Create("127.0.0.1", 1),
            "user",
            new SshAuthentication.Password(new SecretReference("sftp/password")));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var exception = await Assert.ThrowsAsync<OperationCanceledException>(
            async () => await connector.ConnectAsync(spec, cancellation.Token));

        Assert.AreEqual(cancellation.Token, exception.CancellationToken);
        Assert.AreEqual(0, secrets.ResolveCount);
    }

    [TestMethod]
    public async Task MissingPrivateKey_IsClassifiedAsPrivateKeyFailure()
    {
        var connector = new SftpConnector(new CountingSecretProvider(), new HostKeyTrustService());
        var spec = new SshConnectionSpec(
            NetworkEndpoint.Create("127.0.0.1", 1),
            "user",
            new SshAuthentication.PrivateKey(
                Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.missing-key")));

        var exception = await Assert.ThrowsExactlyAsync<HostConnectionException>(
            async () => await connector.ConnectAsync(spec, CancellationToken.None));

        Assert.AreEqual(HostConnectionError.PrivateKey, exception.Error);
    }

    [TestMethod]
    public async Task HandshakeTimeout_IsClassifiedAsTimeout()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var acceptTask = listener.AcceptTcpClientAsync();
        var connector = new SftpConnector(new CountingSecretProvider(), new HostKeyTrustService());
        var spec = new SshConnectionSpec(
            NetworkEndpoint.Create("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port),
            "user",
            new SshAuthentication.Password(new SecretReference("sftp/password")),
            connectTimeout: TimeSpan.FromMilliseconds(250));

        try
        {
            var exception = await Assert.ThrowsExactlyAsync<HostConnectionException>(
                async () => await connector.ConnectAsync(spec, CancellationToken.None));

            Assert.AreEqual(HostConnectionError.Timeout, exception.Error);
        }
        finally
        {
            listener.Stop();
            try
            {
                (await acceptTask).Dispose();
            }
            catch (ObjectDisposedException)
            {
            }
            catch (SocketException)
            {
            }
            catch (OperationCanceledException)
            {
            }
        }
    }

    [TestMethod]
    public async Task Dispose_ReleasesAllOwnedResourcesAndReturnsCleanupFailure()
    {
        var backend = new FakeSftpBackend { ThrowOnDispose = true };
        var lease = new FakeConnectionLease();
        var session = new SftpSession(
            backend,
            lease,
            NetworkEndpoint.Create("127.0.0.1", 1));

        var exception = await Assert.ThrowsExactlyAsync<AggregateException>(
            async () => await session.DisposeAsync());

        Assert.IsTrue(backend.Disposed);
        Assert.IsTrue(lease.Disposed);
        Assert.IsTrue(exception.InnerExceptions.Count > 0);
    }

    private sealed class CountingSecretProvider : ISecretProvider
    {
        public int ResolveCount { get; private set; }

        public ValueTask<SecretMaterial?> ResolveAsync(
            SecretReference reference,
            CancellationToken cancellationToken)
        {
            ResolveCount++;
            return ValueTask.FromResult<SecretMaterial?>(
                SecretMaterial.FromString("not-used"));
        }
    }
}
