using Microsoft.VisualStudio.TestTools.UnitTesting;
using Remote.Core.Connections;
using Remote.Core.Files;
using Remote.Sftp;
using Renci.SshNet;

namespace Remote.Sftp.Tests;

[TestClass]
public sealed class SftpStorageBoundaryTests
{
    [TestMethod]
    public void StoragePaths_RequireAbsolutePosixWithoutTraversal()
    {
        Assert.AreEqual("/downloads", SftpSession.ValidateDirectoryPath("/downloads/"));
        Assert.AreEqual(
            "/",
            FilePathRules.GetDirectoryName("/root.txt", FilePathStyle.Posix));

        foreach (var path in new[]
                 {
                     "relative",
                     "/bad\npath",
                     "/downloads/../escape",
                     "/downloads//file.txt",
                     "//server/file.txt"
                 })
        {
            Assert.ThrowsExactly<ArgumentException>(
                () => SftpSession.ValidateDirectoryPath(path));
        }
    }

    [TestMethod]
    public async Task Reads_ValidateThePathBeforeCheckingTheConnection()
    {
        await using var session = CreateSession();

        await Assert.ThrowsExactlyAsync<ArgumentException>(
            async () =>
            {
                _ = await session.GetEntryAsync("relative", CancellationToken.None);
            });
        await Assert.ThrowsExactlyAsync<ArgumentException>(
            async () =>
            {
                _ = await session.OpenReadAsync("/downloads/../escape", CancellationToken.None);
            });
    }

    [TestMethod]
    public async Task Writes_ValidatePathsAndUnsupportedModesBeforeConnecting()
    {
        await using var session = CreateSession();

        await Assert.ThrowsExactlyAsync<ArgumentException>(
            () => session.CreateNewAsync(
                "/downloads/../escape",
                CancellationToken.None).AsTask());
        await Assert.ThrowsExactlyAsync<ArgumentException>(
            () => session.EnsureDirectoryAsync(
                "relative",
                CancellationToken.None).AsTask());
        await AssertWriteUnsupportedAsync(
            () => session.RenameAsync(
                "/downloads/staging.part",
                "/downloads/alpha.txt",
                FilePublishMode.Replace,
                CancellationToken.None).AsTask());
        await AssertWriteUnsupportedAsync(
            () => session.RenameDirectoryAsync(
                "/downloads/source",
                "/downloads/target",
                FilePublishMode.Replace,
                CancellationToken.None).AsTask());
        await Assert.ThrowsExactlyAsync<ArgumentException>(
            () => session.DeleteDirectoryAsync(
                "relative",
                CancellationToken.None).AsTask());
        await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(
            () => session.SetPermissionsAsync(
                "/downloads/alpha.txt",
                (UnixFileMode)0x1000,
                CancellationToken.None).AsTask());
        await Assert.ThrowsExactlyAsync<ArgumentException>(
            () => session.SetPermissionsAsync(
                "/downloads/../escape",
                (UnixFileMode)0x1A4,
                CancellationToken.None).AsTask());
    }

    [TestMethod]
    public async Task ValidWrites_ReportDisconnectedBeforeMutating()
    {
        await using var session = CreateSession();

        await AssertDisconnectedAsync(
            () => session.CreateNewAsync(
                "/downloads/created.txt",
                CancellationToken.None).AsTask());
        await AssertDisconnectedAsync(
            () => session.EnsureDirectoryAsync(
                "/downloads/created",
                CancellationToken.None).AsTask());
        await AssertDisconnectedAsync(
            () => session.RenameAsync(
                "/downloads/staging.part",
                "/downloads/alpha.txt",
                FilePublishMode.FailIfExists,
                CancellationToken.None).AsTask());
        await AssertDisconnectedAsync(
            () => session.DeleteFileAsync(
                "/downloads/alpha.txt",
                CancellationToken.None).AsTask());
        await AssertDisconnectedAsync(
            () => session.RenameDirectoryAsync(
                "/downloads/source",
                "/downloads/target",
                FilePublishMode.FailIfExists,
                CancellationToken.None).AsTask());
        await AssertDisconnectedAsync(
            () => session.DeleteDirectoryAsync(
                "/downloads/source",
                CancellationToken.None).AsTask());
        await AssertDisconnectedAsync(
            () => session.SetPermissionsAsync(
                "/downloads/alpha.txt",
                (UnixFileMode)0x1A4,
                CancellationToken.None).AsTask());
    }

    [TestMethod]
    public async Task Writes_PreserveCancellationBeforeConnecting()
    {
        await using var session = CreateSession();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var exception = await Assert.ThrowsExactlyAsync<OperationCanceledException>(
            async () =>
            {
                _ = await session.CreateNewAsync("/downloads/created.txt", cancellation.Token);
            });

        Assert.AreEqual(cancellation.Token, exception.CancellationToken);
        exception = await Assert.ThrowsExactlyAsync<OperationCanceledException>(
            async () =>
            {
                await session.EnsureDirectoryAsync("/downloads/created", cancellation.Token);
            });
        Assert.AreEqual(cancellation.Token, exception.CancellationToken);
        exception = await Assert.ThrowsExactlyAsync<OperationCanceledException>(
            async () =>
            {
                await session.RenameAsync(
                    "/downloads/staging.part",
                    "/downloads/alpha.txt",
                    FilePublishMode.Replace,
                    cancellation.Token);
            });
        Assert.AreEqual(cancellation.Token, exception.CancellationToken);
        exception = await Assert.ThrowsExactlyAsync<OperationCanceledException>(
            async () =>
            {
                await session.RenameDirectoryAsync(
                    "/downloads/source",
                    "/downloads/target",
                    FilePublishMode.FailIfExists,
                    cancellation.Token);
            });
        Assert.AreEqual(cancellation.Token, exception.CancellationToken);
        exception = await Assert.ThrowsExactlyAsync<OperationCanceledException>(
            async () =>
            {
                await session.DeleteDirectoryAsync(
                    "/downloads/source",
                    cancellation.Token);
            });
        Assert.AreEqual(cancellation.Token, exception.CancellationToken);
        exception = await Assert.ThrowsExactlyAsync<OperationCanceledException>(
            async () =>
            {
                await session.SetPermissionsAsync(
                    "/downloads/alpha.txt",
                    (UnixFileMode)0x1A4,
                    cancellation.Token);
            });
        Assert.AreEqual(cancellation.Token, exception.CancellationToken);
    }

    [TestMethod]
    public void PermissionDigits_MapAllTwelvePosixBits()
    {
        Assert.AreEqual(
            4755,
            PosixPermissionRules.ToOctalDigits((UnixFileMode)0x9ED));
        Assert.AreEqual(
            2755,
            PosixPermissionRules.ToOctalDigits((UnixFileMode)0x5ED));
        Assert.AreEqual(
            1755,
            PosixPermissionRules.ToOctalDigits((UnixFileMode)0x3ED));
        Assert.AreEqual(
            644,
            PosixPermissionRules.ToOctalDigits((UnixFileMode)0x1A4));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(
            () => PosixPermissionRules.ToOctalDigits((UnixFileMode)0x1000));
    }

    private static SftpSession CreateSession()
    {
        return new SftpSession(
            new SftpClient("127.0.0.1", 1, "user", "not-used"),
            NetworkEndpoint.Create("127.0.0.1", 1),
            []);
    }

    private static async Task AssertWriteUnsupportedAsync(Func<Task> operation)
    {
        var exception = await Assert.ThrowsExactlyAsync<RemoteFileException>(operation);
        Assert.AreEqual(RemoteFileError.Unsupported, exception.Error);
    }

    private static async Task AssertDisconnectedAsync(Func<Task> operation)
    {
        var exception = await Assert.ThrowsExactlyAsync<HostConnectionException>(operation);
        Assert.AreEqual(HostConnectionError.Disconnected, exception.Error);
    }
}
