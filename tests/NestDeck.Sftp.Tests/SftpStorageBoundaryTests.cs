using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.Core.Connections;
using NestDeck.Core.Files;
using NestDeck.Sftp;
using NestDeck.Protocols.Ssh.Sftp;

namespace NestDeck.Sftp.Tests;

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

    [TestMethod]
    public async Task WorkingDirectory_RejectsRelativeServerPath()
    {
        var backend = new FakeSftpBackend { WorkingDirectory = "." };
        await using var session = CreateSession(backend);

        var exception = Assert.ThrowsExactly<HostConnectionException>(
            () => _ = session.WorkingDirectory);

        Assert.AreEqual(HostConnectionError.Protocol, exception.Error);
    }

    [TestMethod]
    public async Task CreateNew_PipelinesExclusiveWritesWithoutTruncate()
    {
        var backend = new FakeSftpBackend();
        backend.AddDirectory("/downloads");
        await using var session = CreateSession(backend);

        await using var stream = await session.CreateNewAsync(
            "/downloads/new.part",
            CancellationToken.None);

        Assert.IsNotNull(backend.LastOpen);
        Assert.AreEqual(
            SftpOpenModes.Write | SftpOpenModes.Create | SftpOpenModes.Exclusive,
            backend.LastOpen.Value.Modes);
        Assert.AreEqual(
            SftpOpenModes.None,
            backend.LastOpen.Value.Modes & SftpOpenModes.Truncate);
        Assert.AreEqual(
            SftpWriteMode.Pipelined,
            backend.LastOpen.Value.WriteMode);
    }

    [TestMethod]
    public async Task Checkpoint_PipelinesResumedWritesWithoutTruncate()
    {
        var backend = new FakeSftpBackend();
        backend.AddDirectory("/downloads");
        backend.AddFile("/downloads/.remote.part", size: 4096);
        await using var session = CreateSession(backend);

        await using var checkpoint = await session.OpenCheckpointAsync(
            "/downloads/.remote.part",
            CancellationToken.None);

        Assert.IsNotNull(backend.LastOpen);
        Assert.AreEqual(
            SftpOpenModes.Read | SftpOpenModes.Write,
            backend.LastOpen.Value.Modes);
        Assert.AreEqual(
            SftpOpenModes.None,
            backend.LastOpen.Value.Modes & SftpOpenModes.Truncate);
        Assert.AreEqual(
            SftpWriteMode.Pipelined,
            backend.LastOpen.Value.WriteMode);
    }

    [TestMethod]
    public async Task Rename_ReplaceRequiresAndUsesAtomicServerRename()
    {
        var backend = new FakeSftpBackend { SupportsAtomicRename = true };
        backend.AddDirectory("/downloads");
        await using var session = CreateSession(backend);

        await session.RenameAsync(
            "/downloads/staging.part",
            "/downloads/alpha.txt",
            FilePublishMode.Replace,
            CancellationToken.None);

        CollectionAssert.AreEqual(
            new (string, string, bool)[]
            {
                ("/downloads/staging.part", "/downloads/alpha.txt", true),
            },
            backend.Renames);
    }

    [TestMethod]
    public async Task Rename_ReplaceNeverFallsBackWhenAtomicRenameIsUnavailable()
    {
        var backend = new FakeSftpBackend { SupportsAtomicRename = false };
        backend.AddDirectory("/downloads");
        await using var session = CreateSession(backend);

        var exception = await Assert.ThrowsExactlyAsync<RemoteFileException>(
            () => session.RenameAsync(
                "/downloads/staging.part",
                "/downloads/alpha.txt",
                FilePublishMode.Replace,
                CancellationToken.None).AsTask());

        Assert.AreEqual(RemoteFileError.Unsupported, exception.Error);
        Assert.AreEqual(0, backend.Renames.Count);
    }

    [TestMethod]
    public async Task RenameDirectory_UsesNonOverwritingServerRename()
    {
        var backend = new FakeSftpBackend { SupportsAtomicRename = true };
        backend.AddDirectory("/downloads");
        backend.AddDirectory("/downloads/source");
        await using var session = CreateSession(backend);

        await session.RenameDirectoryAsync(
            "/downloads/source",
            "/downloads/target",
            FilePublishMode.FailIfExists,
            CancellationToken.None);

        CollectionAssert.AreEqual(
            new (string, string, bool)[]
            {
                ("/downloads/source", "/downloads/target", false),
            },
            backend.Renames);
    }

    [TestMethod]
    public async Task RenameDirectory_RejectsCrossDirectoryMove()
    {
        var backend = new FakeSftpBackend();
        backend.AddDirectory("/downloads");
        backend.AddDirectory("/other");
        backend.AddDirectory("/downloads/source");
        await using var session = CreateSession(backend);

        var exception = await Assert.ThrowsExactlyAsync<RemoteFileException>(
            () => session.RenameDirectoryAsync(
                "/downloads/source",
                "/other/target",
                FilePublishMode.FailIfExists,
                CancellationToken.None).AsTask());

        Assert.AreEqual(RemoteFileError.Unsupported, exception.Error);
        Assert.AreEqual(0, backend.Renames.Count);
    }

    [TestMethod]
    public async Task DeleteDirectory_RejectsSymbolicLinkWithoutFollowing()
    {
        var backend = new FakeSftpBackend();
        backend.AddDirectory("/downloads");
        backend.AddSymbolicLink("/downloads/latest");
        await using var session = CreateSession(backend);

        var exception = await Assert.ThrowsExactlyAsync<RemoteFileException>(
            () => session.DeleteDirectoryAsync(
                "/downloads/latest",
                CancellationToken.None).AsTask());

        Assert.AreEqual(RemoteFileError.Unsupported, exception.Error);
        Assert.IsTrue(backend.Entries.ContainsKey("/downloads/latest"));
    }

    [TestMethod]
    public async Task CreateNew_RejectsSymlinkAncestorBeforeOpening()
    {
        var backend = new FakeSftpBackend();
        backend.AddSymbolicLink("/downloads");
        await using var session = CreateSession(backend);

        var exception = await Assert.ThrowsExactlyAsync<RemoteFileException>(
            () => session.CreateNewAsync(
                "/downloads/new.part",
                CancellationToken.None).AsTask());

        Assert.AreEqual(RemoteFileError.Conflict, exception.Error);
        Assert.IsNull(backend.LastOpen);
    }

    [TestMethod]
    public async Task SetPermissions_PassesAllTwelveBits()
    {
        var backend = new FakeSftpBackend();
        backend.AddDirectory("/downloads");
        backend.AddFile("/downloads/alpha.txt");
        await using var session = CreateSession(backend);

        await session.SetPermissionsAsync(
            "/downloads/alpha.txt",
            (UnixFileMode)0x9ED,
            CancellationToken.None);

        CollectionAssert.AreEqual(
            new (string, uint)[] { ("/downloads/alpha.txt", 0x9EDu) },
            backend.PermissionChanges);
    }

    [TestMethod]
    public async Task List_MapsProtocolEntriesAndMetadata()
    {
        var backend = new FakeSftpBackend();
        backend.AddDirectory("/downloads");
        backend.AddDirectory("/downloads/nested");
        backend.AddFile("/downloads/alpha.txt", size: 12);
        backend.AddSymbolicLink("/downloads/latest");
        await using var session = CreateSession(backend);

        var entries = await session.ListAsync(
            "/downloads",
            CancellationToken.None);

        Assert.AreEqual(3, entries.Count);
        var file = entries.Single(entry => entry.Name == "alpha.txt");
        Assert.AreEqual("/downloads/alpha.txt", file.Path);
        Assert.AreEqual(FileEntryKind.File, file.Kind);
        Assert.AreEqual(12, file.Size);
        Assert.AreEqual("-rw-r--r--", file.Permissions);
        Assert.AreEqual(
            TimeSpan.Zero,
            file.LastWriteTimeUtc?.Offset);
        var directory = entries.Single(entry => entry.Name == "nested");
        Assert.AreEqual(FileEntryKind.Directory, directory.Kind);
        Assert.AreEqual(0, directory.Size);
        var link = entries.Single(entry => entry.Name == "latest");
        Assert.AreEqual(FileEntryKind.SymbolicLink, link.Kind);
        Assert.AreEqual("lrwxr-xr-x", link.Permissions);
    }

    [TestMethod]
    public async Task List_RejectsSymbolicLinkDirectoryWithoutFollowing()
    {
        var backend = new FakeSftpBackend();
        backend.AddSymbolicLink("/downloads");
        backend.AddFile("/downloads/secret.txt");
        await using var session = CreateSession(backend);

        var exception = await Assert.ThrowsExactlyAsync<RemoteFileException>(
            () => session.ListAsync(
                "/downloads",
                CancellationToken.None).AsTask());

        Assert.AreEqual(RemoteFileError.Unsupported, exception.Error);
    }

    [TestMethod]
    public async Task List_PlainDirectoryStillListsChildren()
    {
        var backend = new FakeSftpBackend();
        backend.AddDirectory("/downloads");
        backend.AddFile("/downloads/alpha.txt");
        await using var session = CreateSession(backend);

        var entries = await session.ListAsync(
            "/downloads",
            CancellationToken.None);

        Assert.AreEqual(1, entries.Count);
        Assert.AreEqual("alpha.txt", entries[0].Name);
    }

    [TestMethod]
    public async Task List_RootStillListsChildren()
    {
        var backend = new FakeSftpBackend();
        backend.AddDirectory("/downloads");
        backend.AddFile("/root.txt");
        await using var session = CreateSession(backend);

        var entries = await session.ListAsync("/", CancellationToken.None);

        CollectionAssert.AreEquivalent(
            new[] { "downloads", "root.txt" },
            entries.Select(entry => entry.Name).ToArray());
    }

    [TestMethod]
    public async Task OpenRead_ReportsLinkMetadataButRejectsReadingLink()
    {
        var backend = new FakeSftpBackend();
        backend.AddDirectory("/downloads");
        backend.AddSymbolicLink("/downloads/latest");
        await using var session = CreateSession(backend);

        var entry = await session.GetEntryAsync(
            "/downloads/latest",
            CancellationToken.None);
        Assert.IsNotNull(entry);
        Assert.AreEqual(FileEntryKind.SymbolicLink, entry.Kind);

        var exception = await Assert.ThrowsExactlyAsync<RemoteFileException>(
            () => session.OpenReadAsync(
                "/downloads/latest",
                CancellationToken.None).AsTask());

        Assert.AreEqual(RemoteFileError.Unsupported, exception.Error);
        Assert.AreEqual(0, backend.OpenReadCount);
    }

    [TestMethod]
    public async Task OpenRead_RejectsSymbolicLinkAncestorBeforeOpening()
    {
        var backend = new FakeSftpBackend();
        backend.AddSymbolicLink("/downloads");
        backend.AddFile("/downloads/alpha.txt");
        await using var session = CreateSession(backend);

        var exception = await Assert.ThrowsExactlyAsync<RemoteFileException>(
            () => session.OpenReadAsync(
                "/downloads/alpha.txt",
                CancellationToken.None).AsTask());

        Assert.AreEqual(RemoteFileError.Conflict, exception.Error);
        Assert.AreEqual(0, backend.OpenReadCount);
    }

    [TestMethod]
    public async Task SetPermissions_RejectsSymbolicLinkWithoutFollowing()
    {
        var backend = new FakeSftpBackend();
        backend.AddDirectory("/downloads");
        backend.AddSymbolicLink("/downloads/latest");
        await using var session = CreateSession(backend);

        var exception = await Assert.ThrowsExactlyAsync<RemoteFileException>(
            () => session.SetPermissionsAsync(
                "/downloads/latest",
                (UnixFileMode)0x1A4,
                CancellationToken.None).AsTask());

        Assert.AreEqual(RemoteFileError.Unsupported, exception.Error);
        Assert.AreEqual(0, backend.PermissionChanges.Count);
    }

    [TestMethod]
    public void FileErrors_PreserveServerStatusClasses()
    {
        var cases = new (SftpStatusCode Status, RemoteFileError Error)[]
        {
            (SftpStatusCode.NoSuchFile, RemoteFileError.NotFound),
            (SftpStatusCode.NoSuchPath, RemoteFileError.NotFound),
            (SftpStatusCode.PermissionDenied, RemoteFileError.PermissionDenied),
            (SftpStatusCode.OperationUnsupported, RemoteFileError.Unsupported),
            (SftpStatusCode.NoConnection, RemoteFileError.Disconnected),
            (SftpStatusCode.ConnectionLost, RemoteFileError.Disconnected),
            (SftpStatusCode.Failure, RemoteFileError.Io),
        };

        foreach (var (status, expectedError) in cases)
        {
            var mapped = SftpSession.MapFileException(
                "test",
                "/downloads/file",
                new SftpException(status, "server"));

            Assert.AreEqual(expectedError, mapped.Error);
        }
    }

    private static SftpSession CreateSession(FakeSftpBackend? backend = null)
    {
        backend ??= new FakeSftpBackend { IsConnected = false };
        return new SftpSession(
            backend,
            new FakeConnectionLease(),
            NetworkEndpoint.Create("127.0.0.1", 1),
            "SHA256:test");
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
