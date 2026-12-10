using System.Reflection;
using System.Net;
using System.Net.Sockets;
using Remote.Core.Connections;
using Remote.Core.Files;
using Remote.Core.Security;
using Remote.Security;
using Remote.Sftp;
using Renci.SshNet;
using Renci.SshNet.Sftp;

namespace Remote.Sftp.Tests;

[TestClass]
public sealed class SftpBoundaryTests
{
    private static readonly ConstructorInfo AttributesConstructor =
        typeof(SftpFileAttributes).GetConstructor(
            BindingFlags.Instance | BindingFlags.NonPublic,
            binder: null,
            [
                typeof(DateTime),
                typeof(DateTime),
                typeof(long),
                typeof(int),
                typeof(int),
                typeof(uint),
                typeof(Dictionary<string, string>)
            ],
            modifiers: null)
        ?? throw new InvalidOperationException("The SSH.NET attributes constructor was not found.");

    [TestMethod]
    public void Mapper_UsesSymlinkBeforeDirectoryAndFormatsUnixMetadata()
    {
        var timestamp = new DateTime(2026, 12, 6, 1, 2, 3, DateTimeKind.Utc);
        var directory = CreateAttributes(0x4000 | 0x1ED, 4096, timestamp);
        var file = CreateAttributes(0x8000 | 0x1A4, 123, timestamp);
        var symlink = CreateAttributes(0xA000 | 0x1ED, 7, timestamp);
        var socket = CreateAttributes(0xC000 | 0x1A4, 0, timestamp);

        var directoryEntry = SftpEntryMapper.ToEntry("/srv/config.d", "config.d", directory);
        var fileEntry = SftpEntryMapper.ToEntry("/srv/readme.txt", "readme.txt", file);
        var symlinkEntry = SftpEntryMapper.ToEntry("/srv/latest", "latest", symlink);
        var socketEntry = SftpEntryMapper.ToEntry("/srv/socket", "socket", socket);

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
        var attributes = CreateAttributes(
            (uint)attributesMode,
            123,
            new DateTime(2026, 12, 6, 1, 2, 3, DateTimeKind.Utc));

        var entry = SftpEntryMapper.ToEntry(
            "/srv/readme.txt",
            "readme.txt",
            attributes);

        Assert.IsNotNull(entry.UnixMode);
        Assert.AreEqual(
            (UnixFileMode)expectedMode,
            entry.UnixMode.Value);
        Assert.AreEqual(expectedPermissions, entry.Permissions);
    }

    [TestMethod]
    public void Mapper_DoesNotTreatMissingFileTypeAsRegularFile()
    {
        var unknown = CreateAttributes(0x1A4, 0, new DateTime(2026, 12, 6, 1, 2, 3, DateTimeKind.Utc));

        var entry = SftpEntryMapper.ToEntry("/srv/unknown", "unknown", unknown);

        Assert.AreEqual(FileEntryKind.Other, entry.Kind);
        Assert.IsNull(entry.UnixMode);
        Assert.IsNull(entry.Permissions);
    }

    [TestMethod]
    public void Mapper_HidesMissingUnixIdentity()
    {
        var attributes = CreateAttributes(
            0x81A4,
            123,
            new DateTime(2026, 12, 6, 1, 2, 3, DateTimeKind.Utc),
            userId: -1,
            groupId: -1);

        var entry = SftpEntryMapper.ToEntry(
            "/srv/readme.txt",
            "readme.txt",
            attributes);

        Assert.IsNull(entry.UserId);
        Assert.IsNull(entry.GroupId);
    }

    [TestMethod]
    public void Mapper_DistinguishesKnownZeroPermissionsFromMissing()
    {
        var attributes = CreateAttributes(
            0x8000,
            123,
            new DateTime(2026, 12, 6, 1, 2, 3, DateTimeKind.Utc));

        var entry = SftpEntryMapper.ToEntry(
            "/srv/readme.txt",
            "readme.txt",
            attributes);

        Assert.IsNotNull(entry.UnixMode);
        Assert.AreEqual(UnixFileMode.None, entry.UnixMode.Value);
        Assert.AreEqual("----------", entry.Permissions);
    }

    [TestMethod]
    public void Mapper_PreservesZeroUnixIdentity()
    {
        var attributes = CreateAttributes(
            0x81A4,
            123,
            new DateTime(2026, 12, 6, 1, 2, 3, DateTimeKind.Utc),
            userId: 0,
            groupId: 0);

        var entry = SftpEntryMapper.ToEntry(
            "/srv/readme.txt",
            "readme.txt",
            attributes);

        Assert.AreEqual(0, entry.UserId);
        Assert.AreEqual(0, entry.GroupId);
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
        var first = new TrackingDisposable(throwOnDispose: true);
        var second = new TrackingDisposable(throwOnDispose: false);
        var client = new SftpClient(
            "127.0.0.1",
            1,
            "user",
            string.Concat("test-", "password"));
        var session = new SftpSession(
            client,
            NetworkEndpoint.Create("127.0.0.1", 1),
            [first, second]);

        var exception = await Assert.ThrowsExactlyAsync<AggregateException>(
            async () => await session.DisposeAsync());

        Assert.IsTrue(first.Disposed);
        Assert.IsTrue(second.Disposed);
        Assert.IsTrue(exception.InnerExceptions.Count > 0);
    }

    private static SftpFileAttributes CreateAttributes(
        uint permissions,
        long size,
        DateTime timestamp,
        int userId = 1000,
        int groupId = 1000) =>
        (SftpFileAttributes)AttributesConstructor.Invoke(
            new object?[] { timestamp, timestamp, size, userId, groupId, permissions, new Dictionary<string, string>() });

    private sealed class CountingSecretProvider : ISecretProvider
    {
        public int ResolveCount { get; private set; }

        public ValueTask<SecretMaterial?> ResolveAsync(SecretReference reference, CancellationToken cancellationToken)
        {
            ResolveCount++;
            return ValueTask.FromResult<SecretMaterial?>(SecretMaterial.FromString("not-used"));
        }
    }

    private sealed class TrackingDisposable(bool throwOnDispose) : IDisposable
    {
        public bool Disposed { get; private set; }

        public void Dispose()
        {
            Disposed = true;
            if (throwOnDispose)
            {
                throw new InvalidOperationException("Dispose failed.");
            }
        }
    }
}
