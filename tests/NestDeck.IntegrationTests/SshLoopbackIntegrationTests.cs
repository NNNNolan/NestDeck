using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.Core.Connections;
using NestDeck.Core.Events;
using NestDeck.Core.Files;
using NestDeck.Core.Hosts;
using NestDeck.Core.Security;
using NestDeck.Data.Hosts;
using NestDeck.Services;
using NestDeck.Services.Events;
using NestDeck.Services.Files;
using NestDeck.Services.Hosts;
using NestDeck.Services.Sessions;
using NestDeck.Ssh;
using NestDeck.Transfers;

namespace NestDeck.IntegrationTests;

[TestClass]
public sealed partial class SshLoopbackIntegrationTests
{
    private const int HandshakeAttemptCount = 8;
    private const string SyntheticShellCommand = "remote-shell-command";
    private const string SyntheticShellWorkingDirectory = "/workspace/team's files";
    private const string DirectoryGuardProbeCommand =
        "remote-shell-command; remote-shell-must-not-run || remote-shell-fallback";
    private const string MissingShellWorkingDirectory = "/workspace/missing";

    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    [Timeout(60000)]
    public async Task FactoryConnectsEightTimesWithFrozenKeyExchangePolicy()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(55));
        await using var fixture = await StartFixtureAsync(timeout.Token);
        var trustRepository = new InMemoryHostKeyTrustRepository();
        await trustRepository.SaveAsync(
            NetworkEndpoint.Create("127.0.0.1", fixture.Startup.Port),
            new HostKeyRecord("ssh-ed25519", fixture.Startup.Fingerprint),
            timeout.Token);
        using var factory = CreateFactory(trustRepository);
        var interaction = new FixtureInteraction(fixture.Startup.TestPassword)
        {
            Decision = HostKeyDecision.Reject
        };
        var host = CreateHost(fixture.Startup);

        for (var index = 0; index < HandshakeAttemptCount; index++)
        {
            await using var connection = await factory.ConnectAsync(
                host,
                interaction,
                progress: null,
                timeout.Token);
            await using var terminal = await connection.OpenTerminalAsync(
                new PtySize(80, 24),
                timeout.Token);
            await ReadUntilAsync(terminal, "ready", timeout.Token);
        }

        var stats = await WaitForFixtureIdleAsync(fixture, timeout.Token);
        Assert.AreEqual(0, interaction.ApprovalCount);
        Assert.AreEqual(HandshakeAttemptCount, stats.AuthenticationAttempts);
        Assert.AreEqual(HandshakeAttemptCount, stats.ConnectionCount);
        Assert.AreEqual(HandshakeAttemptCount, stats.AcceptedAuthentications);
        Assert.AreEqual(HandshakeAttemptCount, stats.PtyCount);
        Assert.AreEqual(0, stats.ActiveConnections);
        Assert.AreEqual(0, stats.ActivePtyCount);
        Assert.AreEqual(fixture.Startup.Fingerprint, stats.Fingerprint);

        var expectedKex = OperatingSystem.IsWindows()
            ? "ecdh-sha2-nistp256"
            : "curve25519-sha256";
        CollectionAssert.AreEqual(
            Enumerable.Repeat(expectedKex, HandshakeAttemptCount).ToArray(),
            stats.NegotiatedKex);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task PlainBashTerminalExposesPromptBoundariesWithoutDeployingTheme()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(55));
        await using var fixture = await StartFixtureAsync(timeout.Token, completionShell: true);
        var trustRepository = new InMemoryHostKeyTrustRepository();
        await trustRepository.SaveAsync(
            NetworkEndpoint.Create("127.0.0.1", fixture.Startup.Port),
            new HostKeyRecord("ssh-ed25519", fixture.Startup.Fingerprint),
            timeout.Token);
        using var factory = CreateFactory(trustRepository);
        await using var connection = await factory.ConnectAsync(CreateHost(fixture.Startup),
            new FixtureInteraction(fixture.Startup.TestPassword), progress: null, timeout.Token);

        await using var terminal = await connection.OpenTerminalAsync(new PtySize(80, 24), timeout.Token);
        var output = await ReadUntilAsync(terminal, "\u001b]133;B\a", timeout.Token);
        StringAssert.Contains(output, "\u001b]7;file:///work\a\u001b]133;A\afixture$ \u001b]133;B\a");
        await terminal.WriteAsync("ls"u8.ToArray(), timeout.Token);
        await ReadUntilAsync(terminal, "ls", timeout.Token);

        var stats = await fixture.GetStatsAsync(timeout.Token);
        Assert.AreEqual(1, stats.AuthenticationAttempts);
        Assert.AreEqual(1, stats.PtyRequestCount);
        Assert.AreEqual(0, stats.ExecCount);
        Assert.AreEqual(0, stats.SftpAttemptCount);
        Assert.AreEqual(0, stats.AcceptedSftpCount);
        Assert.AreEqual(1, stats.CompletionProbeCount);
        Assert.AreEqual(1, stats.CompletionShellCount);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task PlainBashTerminalReturnsBeforeCompletionPromptInitialization()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(55));
        await using var fixture = await StartFixtureAsync(timeout.Token, completionShell: true);
        await fixture.SetCompletionDelayAsync(8000, timeout.Token);
        var trustRepository = new InMemoryHostKeyTrustRepository();
        await trustRepository.SaveAsync(
            NetworkEndpoint.Create("127.0.0.1", fixture.Startup.Port),
            new HostKeyRecord("ssh-ed25519", fixture.Startup.Fingerprint),
            timeout.Token);
        using var factory = CreateFactory(trustRepository);
        await using var connection = await factory.ConnectAsync(CreateHost(fixture.Startup),
            new FixtureInteraction(fixture.Startup.TestPassword), progress: null, timeout.Token);

        var started = Stopwatch.StartNew();
        await using var terminal = await connection.OpenTerminalAsync(new PtySize(80, 24), timeout.Token);
        started.Stop();

        Assert.IsTrue(
            started.Elapsed < TimeSpan.FromSeconds(4),
            $"The plain terminal waited for prompt initialization for {started.Elapsed}.");
        await terminal.WriteAsync("ls"u8.ToArray(), timeout.Token);
        await ReadUntilAsync(terminal, "ls", timeout.Token);

        var stats = await fixture.GetStatsAsync(timeout.Token);
        Assert.AreEqual(1, stats.PtyRequestCount);
        Assert.AreEqual(0, stats.AcceptedSftpCount);
        Assert.AreEqual(1, stats.CompletionProbeCount);
        Assert.AreEqual(1, stats.CompletionShellCount);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task CompletionShellRejectionFallsBackToNativeTerminalAndCachesFallback()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(55));
        await using var fixture = await StartFixtureAsync(
            timeout.Token,
            completionShell: true,
            rejectEnhancedCompletionShell: true);
        var trustRepository = new InMemoryHostKeyTrustRepository();
        await trustRepository.SaveAsync(
            NetworkEndpoint.Create("127.0.0.1", fixture.Startup.Port),
            new HostKeyRecord("ssh-ed25519", fixture.Startup.Fingerprint),
            timeout.Token);
        using var factory = CreateFactory(trustRepository);
        await using var connection = await factory.ConnectAsync(
            CreateHost(fixture.Startup),
            new FixtureInteraction(fixture.Startup.TestPassword),
            progress: null,
            timeout.Token);

        await using var firstTerminal = await connection.OpenTerminalAsync(
            new PtySize(80, 24),
            timeout.Token);
        await ReadUntilAsync(firstTerminal, "ready", timeout.Token);
        await using var secondTerminal = await connection.OpenTerminalAsync(
            new PtySize(80, 24),
            timeout.Token);
        await ReadUntilAsync(secondTerminal, "ready", timeout.Token);

        var stats = await fixture.GetStatsAsync(timeout.Token);
        Assert.AreEqual(1, stats.CompletionProbeCount);
        Assert.AreEqual(0, stats.CompletionShellCount);
        Assert.AreEqual(2, stats.PtyCount);
        Assert.AreEqual(3, stats.PtyRequestCount);
        Assert.AreEqual(0, stats.ExecCount);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task TransferQueueUploadsDirectoryHierarchyAndEmptyDirectory()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Local upload sources are verified only on Windows.");
        }

        var testDirectory = Path.Combine(
            Path.GetTempPath(),
            "NestDeck.IntegrationTests",
            Guid.NewGuid().ToString("N"));
        var sourceDirectory = Path.Combine(testDirectory, "upload-source");
        Directory.CreateDirectory(Path.Combine(sourceDirectory, "nested"));
        Directory.CreateDirectory(Path.Combine(sourceDirectory, "empty"));
        var sourceFile = Path.Combine(sourceDirectory, "nested", "alpha-upload.txt");
        var uploadBytes = new byte[1_150_013];
        new Random(42).NextBytes(uploadBytes);
        await File.WriteAllBytesAsync(sourceFile, uploadBytes);
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(50));
            await using var fixture = await StartFixtureAsync(timeout.Token);
            using var secretStore = new RecordingSecretStore();
            var services = new ServiceCollection();
            services.AddNestDeckServices(Path.Combine(testDirectory, "remote.db"));
            services.AddSingleton<IHostKeyTrustRepository>(
                new InMemoryHostKeyTrustRepository());
            services.AddSingleton<ISecretStore>(secretStore);
            await using var provider = services.BuildServiceProvider();

            var host = CreateHost(fixture.Startup);
            var interaction = new FixtureInteraction(fixture.Startup.TestPassword)
            {
                Decision = HostKeyDecision.Trust
            };
            var queue = provider.GetRequiredService<ITransferQueue>();
            var timer = Stopwatch.StartNew();
            var tasks = queue.EnqueueUploadBatch(
                new TransferUploadBatchRequest(
                    host,
                    "/downloads",
                    [
                        new TransferUploadEntry(
                            sourceDirectory,
                            "upload-batch",
                            TransferEntryKind.Directory,
                            0,
                            null),
                        new TransferUploadEntry(
                            Path.Combine(sourceDirectory, "empty"),
                            "upload-batch/empty",
                            TransferEntryKind.Directory,
                            0,
                            null),
                        new TransferUploadEntry(
                            Path.Combine(sourceDirectory, "nested"),
                            "upload-batch/nested",
                            TransferEntryKind.Directory,
                            0,
                            null),
                        new TransferUploadEntry(
                            sourceFile,
                            "upload-batch/nested/alpha-upload.txt",
                            TransferEntryKind.File,
                            uploadBytes.Length,
                            new DateTimeOffset(File.GetLastWriteTimeUtc(sourceFile))),
                    ],
                    TransferConflictPolicy.Fail,
                    interaction));
            await queue.WaitForIdleAsync(timeout.Token);

            timer.Stop();
            var stats = await fixture.GetStatsAsync(timeout.Token);
            TestContext.WriteLine($"Upload batch {timer.ElapsedMilliseconds} ms, peak pending writes {stats.PeakPendingWrites}");
            Assert.AreEqual(4, tasks.Count);
            Assert.AreEqual(1, stats.AcceptedSftpCount);
            Assert.IsTrue(tasks.All(static task => task.Direction == TransferDirection.Upload));
            var completed = queue.GetTasks();
            Assert.IsTrue(completed.All(static task => task.State == TransferState.Succeeded));
            var uploadedTask = completed.Single(
                static task => task.EntryKind == TransferEntryKind.File);
            Assert.AreEqual(
                "/downloads/upload-batch/nested/alpha-upload.txt",
                uploadedTask.DestinationPath);

            var sftpFactory = provider.GetRequiredService<ISftpConnectionFactory>();
            await using (var browser = await sftpFactory.ConnectSftpAsync(
                             host,
                             interaction,
                             timeout.Token))
            {
                var directoryEntries = await browser.ListAsync(
                    "/downloads/upload-batch",
                    timeout.Token);
                Assert.IsTrue(directoryEntries.Any(static entry =>
                    entry.Name == "empty" &&
                    entry.Kind == FileEntryKind.Directory));
                Assert.IsFalse(directoryEntries.Any(static entry =>
                    entry.Name.EndsWith(".part", StringComparison.Ordinal)));
                var storage = browser as IFileStorage
                    ?? throw new AssertFailedException(
                        "The connected SFTP session did not expose its file storage contract.");
                await using var uploaded = await storage.OpenReadAsync(
                    "/downloads/upload-batch/nested/alpha-upload.txt",
                    timeout.Token);
                using var contents = new MemoryStream();
                await uploaded.CopyToAsync(contents, timeout.Token);
                Assert.IsTrue(contents.ToArray().AsSpan().SequenceEqual(uploadBytes));
                Assert.IsTrue(stats.PeakPendingWrites > 1, "The client waited for each WRITE acknowledgement.");
            }

            var skipped = queue.EnqueueUploadBatch(
                new TransferUploadBatchRequest(
                    host,
                    "/downloads/upload-batch/nested",
                    [
                        new TransferUploadEntry(
                            sourceFile,
                            "alpha-upload.txt",
                            TransferEntryKind.File,
                            uploadBytes.Length,
                            new DateTimeOffset(File.GetLastWriteTimeUtc(sourceFile))),
                    ],
                    TransferConflictPolicy.Skip,
                    interaction))
                .Single();
            await queue.WaitForIdleAsync(timeout.Token);
            Assert.AreEqual(
                TransferState.Skipped,
                queue.GetTasks().Single(task => task.Id == skipped.Id).State);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(testDirectory))
            {
                Directory.Delete(testDirectory, recursive: true);
            }
        }
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task SavedSshLoginConnectsWithoutPromptThenPromptStrategyUsesInteraction()
    {
        var testDirectory = Path.Combine(
            Path.GetTempPath(),
            "NestDeck.IntegrationTests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(testDirectory);
        var secretStore = new RecordingSecretStore();
        var hostStore = new SqliteHostStore(Path.Combine(testDirectory, "hosts.db"));
        var service = new HostLibraryService(hostStore, secretStore);
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            await using var fixture = await StartFixtureAsync(timeout.Token);
            var endpoint = NetworkEndpoint.Create("127.0.0.1", fixture.Startup.Port);
            var draft = new HostProfile
            {
                Name = "Persisted loopback login",
                Address = endpoint.Host,
                Port = endpoint.Port,
                Username = fixture.Startup.TestUsername,
                Protocol = ConnectionProtocol.Ssh,
                CredentialStrategy = CredentialStrategy.StoredReference,
                SshOptions = new SshOptions
                {
                    AuthenticationMethod = SshAuthenticationMethod.Password
                }
            };
            using var login = SecretMaterial.FromString(fixture.Startup.TestPassword);
            var created = await service.CreateAsync(draft, login, timeout.Token);
            var loaded = await service.GetAsync(created.Id, timeout.Token)
                ?? throw new AssertFailedException(
                    "The saved host could not be read from SQLite.");

            Assert.AreEqual(CredentialStrategy.StoredReference, loaded.CredentialStrategy);
            Assert.IsNotNull(loaded.CredentialReference);
            Assert.IsTrue(HostSecretReferences.TryGetSshLogin(
                loaded.Id,
                loaded.CredentialReference,
                out _));
            Assert.AreEqual(1, secretStore.SaveCount);

            var trustRepository = new InMemoryHostKeyTrustRepository();
            await trustRepository.SaveAsync(
                endpoint,
                new HostKeyRecord("ssh-ed25519", fixture.Startup.Fingerprint),
                timeout.Token);
            using var factory = new SshConnectionFactory(secretStore, trustRepository);
            var interaction = new FailingCredentialInteraction();

            {
                await using var connection = await factory.ConnectAsync(
                    loaded,
                    interaction,
                    progress: null,
                    timeout.Token);
                await using var terminal = await connection.OpenTerminalAsync(
                    new PtySize(80, 24),
                    timeout.Token);
                var output = await ReadUntilAsync(terminal, "ready", timeout.Token);
                Assert.IsTrue(output.Contains("ready", StringComparison.Ordinal));
            }

            Assert.AreEqual(0, interaction.CredentialRequestCount);
            Assert.AreEqual(0, interaction.ApprovalCount);
            Assert.AreEqual(1, secretStore.ResolveCount);
            Assert.AreEqual(0, secretStore.DeleteCount);

            var promptHost = loaded with
            {
                CredentialStrategy = CredentialStrategy.AskEveryTime,
                CredentialReference = null
            };
            var promptInteraction = new FixtureInteraction(fixture.Startup.TestPassword)
            {
                Decision = HostKeyDecision.Reject
            };
            {
                await using var connection = await factory.ConnectAsync(
                    promptHost,
                    promptInteraction,
                    progress: null,
                    timeout.Token);
                await using var terminal = await connection.OpenTerminalAsync(
                    new PtySize(80, 24),
                    timeout.Token);
                var output = await ReadUntilAsync(terminal, "ready", timeout.Token);
                Assert.IsTrue(output.Contains("ready", StringComparison.Ordinal));
            }

            Assert.AreEqual(1, promptInteraction.CredentialRequestCount);
            Assert.AreEqual(0, promptInteraction.ApprovalCount);
            Assert.AreEqual(1, secretStore.ResolveCount);
            Assert.AreEqual(0, secretStore.DeleteCount);
        }
        finally
        {
            service.Dispose();
            hostStore.Dispose();
            secretStore.Dispose();
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(testDirectory))
            {
                Directory.Delete(testDirectory, recursive: true);
            }
        }
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task SftpOnlyConnectionOpensNoPtyAndListsReadOnlyFixtureDirectory()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        await using var fixture = await StartFixtureAsync(timeout.Token);
        var trustRepository = new InMemoryHostKeyTrustRepository();
        await trustRepository.SaveAsync(
            NetworkEndpoint.Create("127.0.0.1", fixture.Startup.Port),
            new HostKeyRecord("ssh-ed25519", fixture.Startup.Fingerprint),
            timeout.Token);
        using var factory = CreateFactory(trustRepository);
        var interaction = new FixtureInteraction(fixture.Startup.TestPassword);

        {
            await using var session = await factory.ConnectSftpAsync(
                CreateHost(fixture.Startup),
                interaction,
                timeout.Token);
            Assert.IsTrue(session.IsConnected);
            Assert.AreEqual("/", session.WorkingDirectory);

            var entries = await session.ListAsync("/readonly", timeout.Token);
            var byName = entries.ToDictionary(static entry => entry.Name, StringComparer.Ordinal);
            Assert.AreEqual(2, byName.Count);
            Assert.AreEqual(FileEntryKind.File, byName["alpha.txt"].Kind);
            Assert.AreEqual(12, byName["alpha.txt"].Size);
            Assert.AreEqual("-rw-r--r--", byName["alpha.txt"].Permissions);
            Assert.AreEqual(FileEntryKind.Directory, byName["folder"].Kind);
        }

        var stats = await WaitForFixtureIdleAsync(fixture, timeout.Token);
        Assert.AreEqual(0, interaction.ApprovalCount);
        Assert.AreEqual(1, interaction.CredentialRequestCount);
        Assert.AreEqual(1, stats.AuthenticationAttempts);
        Assert.AreEqual(1, stats.AcceptedAuthentications);
        Assert.AreEqual(1, stats.ConnectionCount);
        Assert.AreEqual(1, stats.SftpAttemptCount);
        Assert.AreEqual(1, stats.AcceptedSftpCount);
        Assert.AreEqual(0, stats.ActiveSftpCount);
        Assert.AreEqual(0, stats.PtyRequestCount);
        Assert.AreEqual(0, stats.PtyCount);
        Assert.AreEqual(0, stats.ActivePtyCount);
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task SftpStorageReadsAndWritesWithoutFollowingLeafOrAncestorLinks()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        await using var fixture = await StartFixtureAsync(timeout.Token);
        var trustRepository = new InMemoryHostKeyTrustRepository();
        await trustRepository.SaveAsync(
            NetworkEndpoint.Create("127.0.0.1", fixture.Startup.Port),
            new HostKeyRecord("ssh-ed25519", fixture.Startup.Fingerprint),
            timeout.Token);
        using var factory = CreateFactory(trustRepository);
        var interaction = new FixtureInteraction(fixture.Startup.TestPassword);

        await using var session = await factory.ConnectSftpAsync(
            CreateHost(fixture.Startup),
            interaction,
            timeout.Token);
        var storage = session as IFileStorage
            ?? throw new AssertFailedException(
                "The connected SFTP session did not expose its file storage contract.");
        Assert.AreEqual(FilePathStyle.Posix, storage.PathStyle);

        var file = await storage.GetEntryAsync("/downloads/alpha.txt", timeout.Token);
        Assert.IsNotNull(file);
        Assert.AreEqual("/downloads/alpha.txt", file.Path);
        Assert.AreEqual("alpha.txt", file.Name);
        Assert.AreEqual(FileEntryKind.File, file.Kind);
        Assert.AreEqual(12, file.Size);
        Assert.AreEqual("-rw-r--r--", file.Permissions);
        Assert.IsNotNull(file.LastWriteTimeUtc);
        Assert.AreEqual(TimeSpan.Zero, file.LastWriteTimeUtc.Value.Offset);

        var rootFile = await storage.GetEntryAsync("/root.txt", timeout.Token);
        Assert.IsNotNull(rootFile);
        Assert.AreEqual("/root.txt", rootFile.Path);
        Assert.AreEqual("root.txt", rootFile.Name);
        Assert.AreEqual(FileEntryKind.File, rootFile.Kind);

        var link = await storage.GetEntryAsync("/downloads/alpha-link.txt", timeout.Token);
        Assert.IsNotNull(link);
        Assert.AreEqual(FileEntryKind.SymbolicLink, link.Kind);

        await AssertUnsupportedAsync(
            () => storage.OpenReadAsync("/downloads/alpha-link.txt", timeout.Token).AsTask());
        await AssertUnsupportedAsync(
            () => storage.OpenReadAsync("/downloads", timeout.Token).AsTask());

        var missing = await storage.GetEntryAsync("/downloads/missing.txt", timeout.Token);
        Assert.IsNull(missing);

        await using (var source = await storage.OpenReadAsync("/downloads/alpha.txt", timeout.Token))
        {
            using var downloaded = new MemoryStream();
            await source.CopyToAsync(downloaded, timeout.Token);
            CollectionAssert.AreEqual(
                Encoding.UTF8.GetBytes("hello remote"),
                downloaded.ToArray());
        }

        await storage.EnsureDirectoryAsync("/downloads/created-dir", timeout.Token);
        await storage.EnsureDirectoryAsync("/downloads/created-dir", timeout.Token);
        var createdDirectory = await storage.GetEntryAsync(
            "/downloads/created-dir",
            timeout.Token);
        Assert.IsNotNull(createdDirectory);
        Assert.AreEqual(FileEntryKind.Directory, createdDirectory.Kind);
        await AssertRemoteErrorAsync(
            RemoteFileError.Conflict,
            () => storage.EnsureDirectoryAsync("/downloads/alpha.txt", timeout.Token).AsTask());
        await AssertRemoteErrorAsync(
            RemoteFileError.Conflict,
            () => storage.EnsureDirectoryAsync(
                "/downloads/alpha-link.txt/child",
                timeout.Token).AsTask());
        await AssertRemoteErrorAsync(
            RemoteFileError.Conflict,
            () => storage.EnsureDirectoryAsync(
                "/downloads/link-folder/escape",
                timeout.Token).AsTask());

        var stagingPath = "/downloads/created-dir/.remote-test.part";
        await using (var created = await storage.CreateNewAsync(stagingPath, timeout.Token))
        {
            await created.WriteAsync(Encoding.UTF8.GetBytes("uploaded"), timeout.Token);
            await created.FlushAsync(timeout.Token);
        }

        await AssertRemoteErrorAsync(
            RemoteFileError.Conflict,
            () => storage.CreateNewAsync(stagingPath, timeout.Token).AsTask());
        await storage.RenameAsync(
            stagingPath,
            "/downloads/created-dir/uploaded.txt",
            FilePublishMode.FailIfExists,
            timeout.Token);
        await using (var uploaded = await storage.OpenReadAsync(
                         "/downloads/created-dir/uploaded.txt",
                         timeout.Token))
        {
            using var contents = new MemoryStream();
            await uploaded.CopyToAsync(contents, timeout.Token);
            CollectionAssert.AreEqual(
                Encoding.UTF8.GetBytes("uploaded"),
                contents.ToArray());
        }

        var conflictStagingPath = "/downloads/created-dir/.remote-conflict.part";
        await using (var conflict = await storage.CreateNewAsync(
                         conflictStagingPath,
                         timeout.Token))
        {
            await conflict.WriteAsync(Encoding.UTF8.GetBytes("replacement"), timeout.Token);
            await conflict.FlushAsync(timeout.Token);
        }

        await AssertRemoteErrorAsync(
            RemoteFileError.Conflict,
            () => storage.RenameAsync(
                conflictStagingPath,
                "/downloads/created-dir/uploaded.txt",
                FilePublishMode.FailIfExists,
                timeout.Token).AsTask());
        await using (var preserved = await storage.OpenReadAsync(
                         "/downloads/created-dir/uploaded.txt",
                         timeout.Token))
        {
            using var contents = new MemoryStream();
            await preserved.CopyToAsync(contents, timeout.Token);
            CollectionAssert.AreEqual(
                Encoding.UTF8.GetBytes("uploaded"),
                contents.ToArray());
        }

        await storage.DeleteFileAsync(conflictStagingPath, timeout.Token);
        await AssertRemoteErrorAsync(
            RemoteFileError.Unsupported,
            () => storage.RenameAsync(
                "/downloads/created-dir/uploaded.txt",
                "/downloads/alpha.txt",
                FilePublishMode.Replace,
                timeout.Token).AsTask());
        await storage.DeleteFileAsync("/downloads/created-dir/uploaded.txt", timeout.Token);
        Assert.IsNull(await storage.GetEntryAsync(
            "/downloads/created-dir/uploaded.txt",
            timeout.Token));

        var unchanged = await storage.GetEntryAsync("/downloads/alpha.txt", timeout.Token);
        Assert.IsNotNull(unchanged);
        Assert.AreEqual(file.Size, unchanged.Size);
        Assert.AreEqual(file.LastWriteTimeUtc, unchanged.LastWriteTimeUtc);

        await session.DisposeAsync();
        var stats = await WaitForFixtureIdleAsync(fixture, timeout.Token);
        Assert.AreEqual(1, stats.SftpAttemptCount);
        Assert.AreEqual(1, stats.AcceptedSftpCount);
        Assert.AreEqual(0, stats.ActiveSftpCount);
        Assert.AreEqual(0, stats.PtyRequestCount);
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task SftpFileOperationsCopyRenameAndDeleteRegularFileWithoutOverwriting()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        await using var fixture = await StartFixtureAsync(timeout.Token);
        var trustRepository = new InMemoryHostKeyTrustRepository();
        await trustRepository.SaveAsync(
            NetworkEndpoint.Create("127.0.0.1", fixture.Startup.Port),
            new HostKeyRecord("ssh-ed25519", fixture.Startup.Fingerprint),
            timeout.Token);
        using var factory = CreateFactory(trustRepository);
        var interaction = new FixtureInteraction(fixture.Startup.TestPassword);

        await using var session = await factory.ConnectSftpAsync(
            CreateHost(fixture.Startup),
            interaction,
            timeout.Token);
        var storage = session as IFileStorage
            ?? throw new AssertFailedException(
                "The connected SFTP session did not expose its file storage contract.");
        var operations = new SftpFileOperations(new FileCopier());
        const string root = "/downloads/file-operations";
        const string sourceDirectory = root + "/source";
        const string targetDirectory = root + "/target";
        await storage.EnsureDirectoryAsync(root, timeout.Token);
        await storage.EnsureDirectoryAsync(sourceDirectory, timeout.Token);
        await storage.EnsureDirectoryAsync(targetDirectory, timeout.Token);

        var sourcePath = sourceDirectory + "/B.bin";
        var sourceBytes = Encoding.UTF8.GetBytes("copy rename delete B");
        await using (var source = await storage.CreateNewAsync(sourcePath, timeout.Token))
        {
            await source.WriteAsync(sourceBytes, timeout.Token);
            await source.FlushAsync(timeout.Token);
        }

        var neighborBytes = Encoding.UTF8.GetBytes("neighbor");
        await using (var neighbor = await storage.CreateNewAsync(
                         targetDirectory + "/neighbor.txt",
                         timeout.Token))
        {
            await neighbor.WriteAsync(neighborBytes, timeout.Token);
            await neighbor.FlushAsync(timeout.Token);
        }

        var alphaEntryBefore = await storage.GetEntryAsync(
            "/downloads/alpha.txt",
            timeout.Token);
        var alphaBytesBefore = await ReadRemoteBytesAsync(
            storage,
            "/downloads/alpha.txt",
            timeout.Token);
        var sourceEntry = await storage.GetEntryAsync(sourcePath, timeout.Token);
        Assert.IsNotNull(sourceEntry);

        var copied = await operations.CopyFileAsync(
            session,
            sourceDirectory,
            sourceEntry,
            targetDirectory,
            progress: null,
            timeout.Token);
        Assert.AreEqual(targetDirectory + "/B.bin", copied.DestinationPath);
        CollectionAssert.AreEqual(
            sourceBytes,
            await ReadRemoteBytesAsync(storage, copied.DestinationPath, timeout.Token));

        var copiedEntry = await storage.GetEntryAsync(copied.DestinationPath, timeout.Token);
        Assert.IsNotNull(copiedEntry);
        var renamed = await operations.RenameFileAsync(
            session,
            targetDirectory,
            copiedEntry,
            "B-renamed.bin",
            timeout.Token);
        Assert.AreEqual(targetDirectory + "/B-renamed.bin", renamed.Path);
        Assert.IsNull(await storage.GetEntryAsync(copied.DestinationPath, timeout.Token));
        CollectionAssert.AreEqual(
            sourceBytes,
            await ReadRemoteBytesAsync(storage, renamed.Path, timeout.Token));

        await operations.DeleteFileAsync(
            session,
            targetDirectory,
            renamed,
            timeout.Token);
        Assert.IsNull(await storage.GetEntryAsync(renamed.Path, timeout.Token));
        CollectionAssert.AreEqual(
            neighborBytes,
            await ReadRemoteBytesAsync(
                storage,
                targetDirectory + "/neighbor.txt",
                timeout.Token));

        var conflictBytes = Encoding.UTF8.GetBytes("existing target");
        await using (var conflict = await storage.CreateNewAsync(
                         targetDirectory + "/B.bin",
                         timeout.Token))
        {
            await conflict.WriteAsync(conflictBytes, timeout.Token);
            await conflict.FlushAsync(timeout.Token);
        }

        var conflictException = await Assert.ThrowsExactlyAsync<FileCopyException>(
            async () => await operations.CopyFileAsync(
                session,
                sourceDirectory,
                sourceEntry,
                targetDirectory,
                progress: null,
                timeout.Token));
        Assert.AreEqual(FileCopyFailure.Conflict, conflictException.Failure);
        CollectionAssert.AreEqual(
            conflictBytes,
            await ReadRemoteBytesAsync(
                storage,
                targetDirectory + "/B.bin",
                timeout.Token));
        CollectionAssert.AreEqual(
            sourceBytes,
            await ReadRemoteBytesAsync(storage, sourcePath, timeout.Token));
        CollectionAssert.AreEqual(
            neighborBytes,
            await ReadRemoteBytesAsync(
                storage,
                targetDirectory + "/neighbor.txt",
                timeout.Token));
        var alphaEntryAfter = await storage.GetEntryAsync(
            "/downloads/alpha.txt",
            timeout.Token);
        Assert.IsNotNull(alphaEntryAfter);
        Assert.AreEqual(alphaEntryBefore?.Size, alphaEntryAfter.Size);
        Assert.AreEqual(alphaEntryBefore?.LastWriteTimeUtc, alphaEntryAfter.LastWriteTimeUtc);
        CollectionAssert.AreEqual(
            alphaBytesBefore,
            await ReadRemoteBytesAsync(storage, "/downloads/alpha.txt", timeout.Token));

        await session.DisposeAsync();
        var stats = await WaitForFixtureIdleAsync(fixture, timeout.Token);
        Assert.AreEqual(1, stats.SftpAttemptCount);
        Assert.AreEqual(1, stats.AcceptedSftpCount);
        Assert.AreEqual(0, stats.ActiveSftpCount);
        Assert.AreEqual(0, stats.PtyRequestCount);
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task SftpFileOperationsSetsOctalModesAndPreservesZeroOwner()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        await using var fixture = await StartFixtureAsync(
            timeout.Token,
            applySetStat: true);
        var trustRepository = new InMemoryHostKeyTrustRepository();
        await trustRepository.SaveAsync(
            NetworkEndpoint.Create("127.0.0.1", fixture.Startup.Port),
            new HostKeyRecord("ssh-ed25519", fixture.Startup.Fingerprint),
            timeout.Token);
        using var factory = CreateFactory(trustRepository);
        var interaction = new FixtureInteraction(fixture.Startup.TestPassword);

        await using var session = await factory.ConnectSftpAsync(
            CreateHost(fixture.Startup),
            interaction,
            timeout.Token);
        var storage = session as IFileStorage
            ?? throw new AssertFailedException(
                "The connected SFTP session did not expose its file storage contract.");
        var operations = new SftpFileOperations(new FileCopier());
        var selected = await storage.GetEntryAsync(
                "/permissions/mode.txt",
                timeout.Token)
            ?? throw new AssertFailedException(
                "The permission fixture file was not found.");
        Assert.AreEqual<UnixFileMode?>((UnixFileMode)0x1A4, selected.UnixMode);
        Assert.AreEqual(0, selected.UserId);
        Assert.AreEqual(0, selected.GroupId);

        selected = await operations.SetPermissionsAsync(
            session,
            "/permissions",
            selected,
            (UnixFileMode)0x1E4,
            timeout.Token);
        Assert.AreEqual<UnixFileMode?>((UnixFileMode)0x1E4, selected.UnixMode);
        Assert.AreEqual(0, selected.UserId);
        Assert.AreEqual(0, selected.GroupId);

        selected = await operations.SetPermissionsAsync(
            session,
            "/permissions",
            selected,
            (UnixFileMode)0x9ED,
            timeout.Token);
        Assert.AreEqual<UnixFileMode?>((UnixFileMode)0x9ED, selected.UnixMode);
        Assert.AreEqual(0, selected.UserId);
        Assert.AreEqual(0, selected.GroupId);

        selected = await operations.SetPermissionsAsync(
            session,
            "/permissions",
            selected,
            (UnixFileMode)0,
            timeout.Token);
        Assert.AreEqual<UnixFileMode?>(0, selected.UnixMode);
        Assert.AreEqual(0, selected.UserId);
        Assert.AreEqual(0, selected.GroupId);

        var readback = await storage.GetEntryAsync(
            "/permissions/mode.txt",
            timeout.Token);
        Assert.IsNotNull(readback);
        Assert.AreEqual<UnixFileMode?>(0, readback.UnixMode);
        Assert.AreEqual(0, readback.UserId);
        Assert.AreEqual(0, readback.GroupId);

        await session.DisposeAsync();
        var stats = await WaitForFixtureIdleAsync(fixture, timeout.Token);
        Assert.AreEqual(1, stats.SftpAttemptCount);
        Assert.AreEqual(1, stats.AcceptedSftpCount);
        Assert.AreEqual(0, stats.ActiveSftpCount);
        Assert.AreEqual(0, stats.PtyRequestCount);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task TransferQueueDownloadsBrowsedSftpFileAndRenamesConflictWithSameTaskId()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Local transfer publishing is supported only on Windows.");
        }

        var testDirectory = Path.Combine(
            Path.GetTempPath(),
            "NestDeck.IntegrationTests",
            Guid.NewGuid().ToString("N"));
        var destinationDirectory = Path.Combine(testDirectory, "downloads");
        Directory.CreateDirectory(destinationDirectory);
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(50));
            await using var fixture = await StartFixtureAsync(timeout.Token);
            using var secretStore = new RecordingSecretStore();
            var services = new ServiceCollection();
            services.AddNestDeckServices(Path.Combine(testDirectory, "remote.db"));
            services.AddSingleton<IHostKeyTrustRepository>(
                new InMemoryHostKeyTrustRepository());
            services.AddSingleton<ISecretStore>(secretStore);
            await using var provider = services.BuildServiceProvider();

            var host = CreateHost(fixture.Startup);
            var interaction = new FixtureInteraction(fixture.Startup.TestPassword)
            {
                Decision = HostKeyDecision.Trust
            };
            var sftpFactory = provider.GetRequiredService<ISftpConnectionFactory>();
            FileEntry sourceEntry;
            await using (var browser = await sftpFactory.ConnectSftpAsync(
                host,
                interaction,
                timeout.Token))
            {
                Assert.IsTrue(browser.IsConnected);
                var entries = await browser.ListAsync("/downloads", timeout.Token);
                sourceEntry = entries.Single(static entry => entry.Name == "alpha.txt");
                Assert.AreEqual(FileEntryKind.File, sourceEntry.Kind);
                Assert.AreEqual(12, sourceEntry.Size);
                Assert.IsNotNull(sourceEntry.LastWriteTimeUtc);
                Assert.AreEqual(TimeSpan.Zero, sourceEntry.LastWriteTimeUtc.Value.Offset);
            }

            var afterBrowse = await WaitForFixtureIdleAsync(fixture, timeout.Token);
            Assert.AreEqual(1, afterBrowse.SftpAttemptCount);
            Assert.AreEqual(0, afterBrowse.ActiveSftpCount);

            var queue = provider.GetRequiredService<ITransferQueue>();
            Assert.IsTrue(queue.CanDownload);
            var original = queue.EnqueueDownload(
                new TransferDownloadRequest(
                    host,
                    sourceEntry.Path,
                    sourceEntry.Size,
                    destinationDirectory,
                    "alpha.txt",
                    TransferConflictPolicy.Fail,
                    interaction,
                    sourceEntry.LastWriteTimeUtc));
            await queue.WaitForIdleAsync(timeout.Token);

            var completed = queue.GetTasks().Single(task => task.Id == original.Id);
            Assert.AreNotEqual(Guid.Empty, completed.Id);
            Assert.AreEqual(host.Id, completed.HostId);
            Assert.AreEqual(TransferState.Succeeded, completed.State);
            Assert.IsTrue(completed.IsFinished);
            Assert.AreEqual(12, completed.BytesTransferred);
            Assert.AreEqual(12, completed.TotalBytes);
            Assert.AreEqual(
                Path.Combine(destinationDirectory, "alpha.txt"),
                completed.DestinationPath);
            var expectedContent = Encoding.UTF8.GetBytes("hello remote");
            var downloaded = await File.ReadAllBytesAsync(
                completed.DestinationPath,
                timeout.Token);
            Assert.AreEqual(expectedContent.Length, downloaded.Length);
            Assert.IsTrue(
                downloaded.AsSpan().SequenceEqual(expectedContent),
                "The downloaded file bytes did not match the fixture file.");
            AssertNoStagingFiles(destinationDirectory);

            var afterDownload = await WaitForFixtureIdleAsync(fixture, timeout.Token);
            Assert.AreEqual(2, afterDownload.SftpAttemptCount);
            Assert.AreEqual(2, afterDownload.AcceptedSftpCount);
            Assert.AreEqual(0, afterDownload.ActiveSftpCount);

            var targetPath = Path.Combine(destinationDirectory, "alpha.txt");
            var sentinel = Encoding.UTF8.GetBytes("existing target");
            await File.WriteAllBytesAsync(targetPath, sentinel, timeout.Token);
            var conflict = queue.EnqueueDownload(
                new TransferDownloadRequest(
                    host,
                    sourceEntry.Path,
                    sourceEntry.Size,
                    destinationDirectory,
                    "alpha.txt",
                    TransferConflictPolicy.Fail,
                    interaction,
                    sourceEntry.LastWriteTimeUtc));
            await queue.WaitForIdleAsync(timeout.Token);

            var conflictTask = queue.GetTasks().Single(task => task.Id == conflict.Id);
            Assert.AreEqual(TransferState.Failed, conflictTask.State);
            Assert.AreEqual(TransferFailureReason.Conflict, conflictTask.FailureReason);
            Assert.IsTrue(conflictTask.IsFinished);
            var preserved = await File.ReadAllBytesAsync(targetPath, timeout.Token);
            Assert.AreEqual(sentinel.Length, preserved.Length);
            Assert.IsTrue(
                preserved.AsSpan().SequenceEqual(sentinel),
                "The existing target changed during a conflicted transfer.");
            AssertNoStagingFiles(destinationDirectory);

            Assert.IsTrue(queue.ResolveConflict(conflict.Id, TransferConflictPolicy.Rename));
            await queue.WaitForIdleAsync(timeout.Token);

            var resolved = queue.GetTasks().Single(task => task.Id == conflict.Id);
            Assert.AreEqual(conflict.Id, resolved.Id);
            Assert.AreEqual(TransferState.Succeeded, resolved.State);
            Assert.IsTrue(resolved.IsFinished);
            Assert.AreEqual(12, resolved.BytesTransferred);
            var renamedPath = Path.Combine(destinationDirectory, "alpha (1).txt");
            Assert.AreEqual(renamedPath, resolved.DestinationPath);
            var preservedAfterRename = await File.ReadAllBytesAsync(
                targetPath,
                timeout.Token);
            Assert.AreEqual(sentinel.Length, preservedAfterRename.Length);
            Assert.IsTrue(
                preservedAfterRename.AsSpan().SequenceEqual(sentinel),
                "The rename resolution changed the existing target.");
            var renamed = await File.ReadAllBytesAsync(renamedPath, timeout.Token);
            Assert.AreEqual(expectedContent.Length, renamed.Length);
            Assert.IsTrue(
                renamed.AsSpan().SequenceEqual(expectedContent),
                "The renamed file bytes did not match the fixture file.");
            AssertNoStagingFiles(destinationDirectory);

            var finalStats = await WaitForFixtureIdleAsync(fixture, timeout.Token);
            Assert.AreEqual(3, finalStats.SftpAttemptCount);
            Assert.AreEqual(3, finalStats.AcceptedSftpCount);
            Assert.AreEqual(0, finalStats.ActiveSftpCount);
            Assert.AreEqual(1, interaction.ApprovalCount);

            var eventLog = provider.GetRequiredService<IEventLogService>();
            var eventQuery = new EventLogQuery
            {
                FromUtc = DateTimeOffset.UtcNow.AddMinutes(-1),
                ToUtcExclusive = DateTimeOffset.UtcNow.AddMinutes(1),
                HostIds = [host.Id],
                Protocols = [EventProtocol.Sftp],
                Categories = [EventCategory.SftpTransfer],
            };
            IReadOnlyList<EventLogEntry> transferEvents = [];
            using (var eventTimeout =
                CancellationTokenSource.CreateLinkedTokenSource(timeout.Token))
            {
                eventTimeout.CancelAfter(TimeSpan.FromSeconds(5));
                try
                {
                    while (true)
                    {
                        transferEvents = await eventLog.QueryAsync(
                            eventQuery,
                            eventTimeout.Token);
                        if (transferEvents.Count >= 3)
                        {
                            break;
                        }

                        await Task.Delay(25, eventTimeout.Token);
                    }
                }
                catch (OperationCanceledException) when (!timeout.IsCancellationRequested)
                {
                    throw new AssertFailedException(
                        "The SFTP transfer events were not visible in SQLite in time.");
                }
            }

            var orderedEvents = transferEvents.OrderBy(entry => entry.Id).ToArray();
            Assert.AreEqual(3, orderedEvents.Length);
            CollectionAssert.AreEqual(
                new Guid?[] { original.Id, conflict.Id, conflict.Id },
                orderedEvents.Select(static entry => entry.TaskId).ToArray());
            CollectionAssert.AreEqual(
                new[]
                {
                    EventStage.Succeeded,
                    EventStage.Failed,
                    EventStage.Succeeded,
                },
                orderedEvents.Select(static entry => entry.Stage).ToArray());
            Assert.IsTrue(orderedEvents.All(entry =>
                entry.HostId == host.Id &&
                entry.SessionId is null));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(testDirectory))
            {
                Directory.Delete(testDirectory, recursive: true);
            }
        }
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task SftpSubsystemRejectionIsProtocolFailureWithoutPtyOrFallbackShell()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        await using var fixture = await StartFixtureAsync(
            timeout.Token,
            enableSftp: false);
        var trustRepository = new InMemoryHostKeyTrustRepository();
        await trustRepository.SaveAsync(
            NetworkEndpoint.Create("127.0.0.1", fixture.Startup.Port),
            new HostKeyRecord("ssh-ed25519", fixture.Startup.Fingerprint),
            timeout.Token);
        using var factory = CreateFactory(trustRepository);
        var interaction = new FixtureInteraction(fixture.Startup.TestPassword);

        var failure = await Assert.ThrowsExactlyAsync<HostConnectionException>(
            async () => await factory.ConnectSftpAsync(
                CreateHost(fixture.Startup),
                interaction,
                timeout.Token));

        Assert.AreEqual(HostConnectionError.Protocol, failure.Error);
        var stats = await WaitForFixtureIdleAsync(fixture, timeout.Token);
        Assert.AreEqual(1, interaction.CredentialRequestCount);
        Assert.AreEqual(0, interaction.ApprovalCount);
        Assert.AreEqual(1, stats.AuthenticationAttempts);
        Assert.AreEqual(1, stats.AcceptedAuthentications);
        Assert.AreEqual(1, stats.SftpAttemptCount);
        Assert.AreEqual(0, stats.AcceptedSftpCount);
        Assert.AreEqual(0, stats.ActiveSftpCount);
        Assert.AreEqual(0, stats.PtyRequestCount);
        Assert.AreEqual(0, stats.PtyCount);
        Assert.AreEqual(0, stats.ActivePtyCount);
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task RealSshPanesKeepIndependentStateAndApplyResize()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var fixture = await StartFixtureAsync(timeout.Token);
        WriteStage("Fixture started.");
        using var factory = CreateFactory();
        var interaction = new FixtureInteraction(fixture.Startup.TestPassword)
        {
            Decision = HostKeyDecision.TrustOnce
        };
        await using var runtime = new SshSessionRuntime(
            CreateHost(fixture.Startup),
            factory,
            interaction);

        var firstPane = (await runtime.StartAsync(
            new PtySize(90, 30),
            timeout.Token)).Single();
        WriteStage("Initial pane opened.");
        var secondPane = await runtime.OpenPaneAsync(
            new PtySize(80, 24),
            timeout.Token);
        WriteStage("Second pane opened.");
        var openedStats = await fixture.GetStatsAsync(timeout.Token);
        Assert.AreEqual(1, openedStats.CompletionProbeCount);
        Assert.AreEqual(0, openedStats.CompletionShellCount);
        Assert.AreEqual(0, openedStats.ExecCount);
        await ReadUntilAsync(firstPane, "ready", CancellationToken.None);
        await ReadUntilAsync(secondPane, "ready", CancellationToken.None);

        await WriteLineAsync(firstPane, "cd /alpha", CancellationToken.None);
        await WriteLineAsync(firstPane, "pwd", CancellationToken.None);
        var firstDirectory = await ReadUntilAsync(
            firstPane,
            "/alpha",
            CancellationToken.None);
        Assert.IsTrue(firstDirectory.Contains("/alpha", StringComparison.Ordinal));

        await WriteLineAsync(secondPane, "cd /beta", CancellationToken.None);
        await WriteLineAsync(secondPane, "pwd", CancellationToken.None);
        var secondDirectory = await ReadUntilAsync(
            secondPane,
            "/beta",
            CancellationToken.None);
        Assert.IsTrue(secondDirectory.Contains("/beta", StringComparison.Ordinal));
        Assert.IsFalse(secondDirectory.Contains("/alpha", StringComparison.Ordinal));

        firstPane.Resize(new PtySize(123, 47));
        var resizeOutput = await ReadUntilAsync(
            firstPane,
            "resize 123 47",
            CancellationToken.None);
        Assert.IsTrue(resizeOutput.Contains("resize 123 47", StringComparison.Ordinal));

        var challenge = interaction.LastChallenge;
        Assert.IsNotNull(challenge);
        Assert.AreEqual("ssh-ed25519", challenge.Algorithm);
        Assert.AreEqual(
            fixture.Startup.Fingerprint.TrimEnd('='),
            challenge.Sha256Fingerprint.TrimEnd('='));
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task ExitingOnePaneDoesNotAffectTheOtherPane()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var fixture = await StartFixtureAsync(timeout.Token);
        WriteStage("Fixture started.");
        using var factory = CreateFactory();
        var interaction = new FixtureInteraction(fixture.Startup.TestPassword)
        {
            Decision = HostKeyDecision.Trust
        };
        await using var runtime = new SshSessionRuntime(
            CreateHost(fixture.Startup),
            factory,
            interaction);

        var firstPane = (await runtime.StartAsync(
            new PtySize(90, 30),
            timeout.Token)).Single();
        WriteStage("Initial pane opened.");
        var secondPane = await runtime.OpenPaneAsync(
            new PtySize(80, 24),
            timeout.Token);
        WriteStage("Second pane opened.");
        await ReadUntilAsync(firstPane, "ready", CancellationToken.None);
        await ReadUntilAsync(secondPane, "ready", CancellationToken.None);

        await WriteLineAsync(firstPane, "echo before-exit", CancellationToken.None);
        await ReadUntilAsync(firstPane, "before-exit", CancellationToken.None);
        await WriteLineAsync(firstPane, "exit", CancellationToken.None);
        await ReadUntilClosedAsync(firstPane, CancellationToken.None);

        await WriteLineAsync(secondPane, "echo still-open", CancellationToken.None);
        var remainingOutput = await ReadUntilAsync(
            secondPane,
            "still-open",
            CancellationToken.None);
        Assert.IsTrue(remainingOutput.Contains("still-open", StringComparison.Ordinal));
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task ReconnectPreservesPaneIdAndDoesNotReplayOldCommands()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var fixture = await StartFixtureAsync(timeout.Token);
        WriteStage("Fixture started.");
        using var factory = CreateFactory();
        var interaction = new FixtureInteraction(fixture.Startup.TestPassword)
        {
            Decision = HostKeyDecision.Trust
        };
        await using var runtime = new SshSessionRuntime(
            CreateHost(fixture.Startup),
            factory,
            interaction);

        var firstPane = (await runtime.StartAsync(
            new PtySize(90, 30),
            timeout.Token)).Single();
        WriteStage("Initial pane opened.");
        await ReadUntilAsync(firstPane, "ready", CancellationToken.None);
        await WriteLineAsync(firstPane, "cd /before-reconnect", CancellationToken.None);
        await WriteLineAsync(firstPane, "echo old-command", CancellationToken.None);
        await ReadUntilAsync(firstPane, "old-command", CancellationToken.None);
        var paneId = firstPane.Id;
        var previousGeneration = firstPane.Generation;

        await runtime.DisconnectAsync();
        WriteStage("Disconnected.");
        var reconnectedPanes = await runtime.ReconnectAsync(timeout.Token);
        var reconnectedPane = reconnectedPanes.Single();
        WriteStage("Reconnected.");

        Assert.AreEqual(paneId, reconnectedPane.Id);
        Assert.AreEqual(previousGeneration + 1, reconnectedPane.Generation);
        Assert.AreEqual(previousGeneration + 1, runtime.Generation);

        var readyOutput = await ReadUntilAsync(
            reconnectedPane,
            "ready",
            CancellationToken.None);
        Assert.IsFalse(readyOutput.Contains("old-command", StringComparison.Ordinal));
        await WriteLineAsync(reconnectedPane, "pwd", CancellationToken.None);
        var directoryOutput = await ReadUntilAsync(
            reconnectedPane,
            "/\r\n",
            CancellationToken.None);
        Assert.IsTrue(directoryOutput.Contains("/\r\n", StringComparison.Ordinal));
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task RejectStopsAuthenticationAndTrustOnceIsLimitedToOneRuntime()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var fixture = await StartFixtureAsync(timeout.Token);
        WriteStage("Fixture started.");
        using var factory = CreateFactory();
        var host = CreateHost(fixture.Startup);

        var rejectedInteraction = new FixtureInteraction(fixture.Startup.TestPassword)
        {
            Decision = HostKeyDecision.Reject
        };
        await using (var rejectedRuntime = new SshSessionRuntime(
            host,
            factory,
            rejectedInteraction))
        {
            var failure = await Assert.ThrowsExactlyAsync<HostKeyRejectedException>(
                async () => await rejectedRuntime.StartAsync(
                    new PtySize(90, 30),
                    timeout.Token));
            Assert.AreEqual(HostConnectionError.HostKeyRejected, failure.Error);
        }

        WriteStage("Reject stage completed.");
        Assert.AreEqual(1, rejectedInteraction.ApprovalCount);
        Assert.AreEqual(HostKeyTrustState.Unknown, rejectedInteraction.LastChallenge?.State);
        var rejectedStats = await fixture.GetStatsAsync(timeout.Token);
        Assert.AreEqual(0, rejectedStats.AuthenticationAttempts);

        var firstOnceInteraction = new FixtureInteraction(fixture.Startup.TestPassword)
        {
            Decision = HostKeyDecision.TrustOnce
        };
        await using (var firstOnceRuntime = new SshSessionRuntime(
            host,
            factory,
            firstOnceInteraction))
        {
            var pane = (await firstOnceRuntime.StartAsync(
                new PtySize(90, 30),
                timeout.Token)).Single();
            await ReadUntilAsync(pane, "ready", CancellationToken.None);
        }

        WriteStage("First trust-once stage completed.");
        Assert.AreEqual(1, firstOnceInteraction.ApprovalCount);

        var secondOnceInteraction = new FixtureInteraction(fixture.Startup.TestPassword)
        {
            Decision = HostKeyDecision.TrustOnce
        };
        await using (var secondOnceRuntime = new SshSessionRuntime(
            host,
            factory,
            secondOnceInteraction))
        {
            var pane = (await secondOnceRuntime.StartAsync(
                new PtySize(90, 30),
                timeout.Token)).Single();
            await ReadUntilAsync(pane, "ready", CancellationToken.None);
        }

        WriteStage("Second trust-once stage completed.");
        Assert.AreEqual(1, secondOnceInteraction.ApprovalCount);
        var beforeFinalReject = await fixture.GetStatsAsync(timeout.Token);
        var finalRejectInteraction = new FixtureInteraction(fixture.Startup.TestPassword)
        {
            Decision = HostKeyDecision.Reject
        };
        await using (var finalRejectRuntime = new SshSessionRuntime(
            host,
            factory,
            finalRejectInteraction))
        {
            await Assert.ThrowsExactlyAsync<HostKeyRejectedException>(
                async () => await finalRejectRuntime.StartAsync(
                    new PtySize(90, 30),
                    timeout.Token));
        }

        WriteStage("Final reject stage completed.");
        Assert.AreEqual(1, finalRejectInteraction.ApprovalCount);
        var afterFinalReject = await fixture.GetStatsAsync(timeout.Token);
        Assert.AreEqual(
            beforeFinalReject.AuthenticationAttempts,
            afterFinalReject.AuthenticationAttempts);
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task RememberedTrustReusesDecisionAndChangedHostKeyBlocksAuthentication()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var fixture = await StartFixtureAsync(timeout.Token);
        WriteStage("Fixture started.");
        using var factory = CreateFactory();
        var host = CreateHost(fixture.Startup);
        var originalFingerprint = fixture.Startup.Fingerprint;

        var trustInteraction = new FixtureInteraction(fixture.Startup.TestPassword)
        {
            Decision = HostKeyDecision.Trust
        };
        await using (var trustRuntime = new SshSessionRuntime(
            host,
            factory,
            trustInteraction))
        {
            var pane = (await trustRuntime.StartAsync(
                new PtySize(90, 30),
                timeout.Token)).Single();
            await ReadUntilAsync(pane, "ready", CancellationToken.None);
        }

        WriteStage("Trust stage completed.");
        Assert.AreEqual(1, trustInteraction.ApprovalCount);

        var rememberedInteraction = new FixtureInteraction(fixture.Startup.TestPassword)
        {
            Decision = HostKeyDecision.Reject
        };
        await using (var rememberedRuntime = new SshSessionRuntime(
            host,
            factory,
            rememberedInteraction))
        {
            var pane = (await rememberedRuntime.StartAsync(
                new PtySize(90, 30),
                timeout.Token)).Single();
            await ReadUntilAsync(pane, "ready", CancellationToken.None);
        }

        WriteStage("Remembered-trust stage completed.");
        Assert.AreEqual(0, rememberedInteraction.ApprovalCount);

        var beforeRotation = await fixture.GetStatsAsync(timeout.Token);
        var rotatedFingerprint = await fixture.RotateAsync(timeout.Token);
        WriteStage("Host-key rotation completed.");
        Assert.AreNotEqual(originalFingerprint, rotatedFingerprint);

        var changedInteraction = new FixtureInteraction(fixture.Startup.TestPassword)
        {
            Decision = HostKeyDecision.Reject
        };
        await using (var changedRuntime = new SshSessionRuntime(
            host,
            factory,
            changedInteraction))
        {
            await Assert.ThrowsExactlyAsync<HostKeyRejectedException>(
                async () => await changedRuntime.StartAsync(
                    new PtySize(90, 30),
                    timeout.Token));
        }

        WriteStage("Changed-host-key stage completed.");
        Assert.AreEqual(1, changedInteraction.ApprovalCount);
        Assert.AreEqual(HostKeyTrustState.Changed, changedInteraction.LastChallenge?.State);
        Assert.AreEqual(
            originalFingerprint.TrimEnd('='),
            changedInteraction.LastChallenge?.PreviousSha256Fingerprint?.TrimEnd('='));
        var afterRotation = await fixture.GetStatsAsync(timeout.Token);
        Assert.AreEqual(
            beforeRotation.AuthenticationAttempts,
            afterRotation.AuthenticationAttempts);
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task CancelingPendingReadKeepsPaneAndConnectionUsable()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var fixture = await StartFixtureAsync(timeout.Token);
        WriteStage("Fixture started.");
        using var factory = CreateFactory();
        var interaction = new FixtureInteraction(fixture.Startup.TestPassword)
        {
            Decision = HostKeyDecision.TrustOnce
        };
        await using var runtime = new SshSessionRuntime(
            CreateHost(fixture.Startup),
            factory,
            interaction);

        var pane = (await runtime.StartAsync(
            new PtySize(90, 30),
            timeout.Token)).Single();
        WriteStage("Initial pane opened.");
        await ReadUntilAsync(pane, "ready 1\r\n", timeout.Token);
        WriteStage("Initial output drained.");

        using var pendingReadCancellation =
            CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        var pendingBuffer = new byte[1024];
        var pendingRead = pane
            .ReadAsync(pendingBuffer, pendingReadCancellation.Token)
            .AsTask();
        await Task.Delay(TimeSpan.FromMilliseconds(100), timeout.Token);
        Assert.IsFalse(pendingRead.IsCompleted);
        pendingReadCancellation.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(
            async () => await pendingRead);
        WriteStage("Pending read canceled.");

        await WriteLineAsync(pane, "echo after-cancel", timeout.Token);
        var output = await ReadUntilAsync(pane, "after-cancel", timeout.Token);
        Assert.IsTrue(output.Contains("after-cancel", StringComparison.Ordinal));
        Assert.AreEqual(SshSessionState.Connected, runtime.State);
        Assert.AreEqual(pane.Id, runtime.Panes.Single().Id);
        Assert.AreEqual(pane.Generation, runtime.Generation);
        WriteStage("Pane remained usable.");
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task MonitorSampleRunsSevenFixedExecsWithoutOpeningAnotherPty()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        await using var fixture = await StartFixtureAsync(timeout.Token);
        var trustRepository = new InMemoryHostKeyTrustRepository();
        await trustRepository.SaveAsync(
            NetworkEndpoint.Create("127.0.0.1", fixture.Startup.Port),
            new HostKeyRecord("ssh-ed25519", fixture.Startup.Fingerprint),
            timeout.Token);
        using var factory = CreateFactory(trustRepository);
        var interaction = new FixtureInteraction(fixture.Startup.TestPassword)
        {
            Decision = HostKeyDecision.TrustOnce
        };

        {
            await using var runtime = new SshSessionRuntime(
                CreateHost(fixture.Startup),
                factory,
                interaction);
            var pane = (await runtime.StartAsync(
                new PtySize(90, 30),
                timeout.Token)).Single();
            await ReadUntilAsync(pane, "ready 1\r\n", timeout.Token);
            Assert.IsTrue(runtime.CanSampleMonitor);

            var sample = await runtime.SampleMonitorAsync(timeout.Token);

            Assert.AreEqual(SshMonitorReadingState.Available, sample.Uptime.State);
            Assert.AreEqual(
                TimeSpan.FromSeconds(3.68),
                sample.Uptime.Value!.Duration);
            Assert.AreEqual(SshMonitorReadingState.Available, sample.Load.State);
            Assert.AreEqual(SshMonitorReadingState.Available, sample.Cpu.State);
            Assert.AreEqual(4, sample.Cpu.Value!.LogicalProcessorCount);
            Assert.IsNull(sample.Cpu.Value.UsagePercent);
            Assert.AreEqual(SshMonitorReadingState.Available, sample.Memory.State);
            Assert.AreEqual(
                (ulong)7_490_288 * 1024,
                sample.Memory.Value!.AvailableBytes);
            Assert.AreEqual(SshMonitorReadingState.Available, sample.Swap.State);
            Assert.AreEqual(SshMonitorReadingState.Available, sample.Processes.State);
            Assert.AreEqual(4, sample.Processes.Value!.Count);
            Assert.AreEqual(
                "remote-worker",
                sample.Processes.Value[0].Name);
            Assert.AreEqual(
                SshMonitorReadingState.Available,
                sample.NetworkInterfaces.State);
            Assert.AreEqual(
                "eth0",
                sample.NetworkInterfaces.Value!.Single().Name);
            Assert.IsNull(
                sample.NetworkInterfaces.Value[0].ReceivedBytesPerSecond);
            Assert.AreEqual(SshMonitorReadingState.Available, sample.Disks.State);
            Assert.AreEqual(2, sample.Disks.Value!.Count);

            var stats = await WaitForFixtureExecStateAsync(
                fixture,
                active: false,
                timeout.Token);
            Assert.AreEqual(1, stats.ConnectionCount);
            Assert.AreEqual(1, stats.PtyCount);
            Assert.AreEqual(7, stats.ExecCount);
            Assert.AreEqual(0, stats.ActiveExecCount);

            await WriteLineAsync(pane, "echo after-monitor", timeout.Token);
            var output = await ReadUntilAsync(
                pane,
                "after-monitor",
                timeout.Token);
            Assert.IsTrue(output.Contains("after-monitor", StringComparison.Ordinal));
        }

        var idle = await WaitForFixtureIdleAsync(fixture, timeout.Token);
        Assert.AreEqual(1, idle.PtyCount);
        Assert.AreEqual(7, idle.ExecCount);
    }

    [TestMethod]
    [Timeout(45000)]
    public async Task FixedExecLimitCancellationAndFollowingShellReuseConnection()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        await using var fixture = await StartFixtureAsync(timeout.Token);
        var trustRepository = new InMemoryHostKeyTrustRepository();
        await trustRepository.SaveAsync(
            NetworkEndpoint.Create("127.0.0.1", fixture.Startup.Port),
            new HostKeyRecord("ssh-ed25519", fixture.Startup.Fingerprint),
            timeout.Token);
        using var factory = CreateFactory(trustRepository);
        var interaction = new FixtureInteraction(fixture.Startup.TestPassword)
        {
            Decision = HostKeyDecision.TrustOnce
        };

        {
            await using var connection = await factory.ConnectAsync(
                CreateHost(fixture.Startup),
                interaction,
                progress: null,
                timeout.Token);
            var fixedCommands = connection as ISshFixedCommandSession
                ?? throw new AssertFailedException(
                    "The SSH connection did not expose fixed commands.");
            Assert.IsTrue(fixedCommands.CanRunFixedCommands);
            await using var terminal = await connection.OpenTerminalAsync(
                new PtySize(90, 30),
                timeout.Token);
            await ReadUntilAsync(terminal, "ready 1\r\n", timeout.Token);

            await fixture.SetExecModeAsync("large", timeout.Token);
            var large = await fixedCommands.RunFixedAsync(
                SshFixedAction.Uptime,
                timeout.Token);
            Assert.AreEqual(0, large.ExitStatus);
            Assert.IsTrue(large.Truncated);
            Assert.AreEqual(1024 * 1024, large.StandardOutput.Length);
            Assert.AreEqual(string.Empty, large.StandardError);

            await fixture.SetExecModeAsync("large-stderr", timeout.Token);
            var largeError = await fixedCommands.RunFixedAsync(
                SshFixedAction.Uptime,
                timeout.Token);
            Assert.AreEqual(0, largeError.ExitStatus);
            Assert.IsTrue(largeError.Truncated);
            Assert.AreEqual(string.Empty, largeError.StandardOutput);
            Assert.AreEqual(1024 * 1024, largeError.StandardError.Length);

            await fixture.SetExecModeAsync("hang", timeout.Token);
            using var execCancellation = CancellationTokenSource
                .CreateLinkedTokenSource(timeout.Token);
            var hangingExec = fixedCommands
                .RunFixedAsync(SshFixedAction.Uptime, execCancellation.Token)
                .AsTask();
            var active = await WaitForFixtureExecStateAsync(
                fixture,
                active: true,
                timeout.Token);
            Assert.AreEqual(1, active.ActiveExecCount);

            execCancellation.Cancel();
            await Assert.ThrowsAsync<OperationCanceledException>(
                async () => await hangingExec);
            var released = await WaitForFixtureExecStateAsync(
                fixture,
                active: false,
                timeout.Token);
            Assert.AreEqual(0, released.ActiveExecCount);

            await fixture.SetExecModeAsync("normal", timeout.Token);
            var normal = await fixedCommands.RunFixedAsync(
                SshFixedAction.Uptime,
                timeout.Token);
            Assert.AreEqual(0, normal.ExitStatus);
            Assert.IsFalse(normal.Truncated);
            Assert.AreEqual("3.68 9.50\n", normal.StandardOutput);

            await WriteLineAsync(terminal, "echo after-exec", timeout.Token);
            var output = await ReadUntilAsync(
                terminal,
                "after-exec",
                timeout.Token);
            Assert.IsTrue(output.Contains("after-exec", StringComparison.Ordinal));

            var stats = await WaitForFixtureExecStateAsync(
                fixture,
                active: false,
                timeout.Token);
            Assert.AreEqual(1, stats.ConnectionCount);
            Assert.AreEqual(1, stats.PtyCount);
            Assert.AreEqual(4, stats.ExecCount);
            Assert.AreEqual(0, stats.ActiveExecCount);
        }

        var idle = await WaitForFixtureIdleAsync(fixture, timeout.Token);
        Assert.AreEqual(4, idle.ExecCount);
    }

    [TestMethod]
    [Timeout(45000)]
    public async Task RunShellCommandQuotesDirectoryBoundsStreamsAndSurvivesCancellation()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        await using var fixture = await StartFixtureAsync(timeout.Token);
        var trustRepository = new InMemoryHostKeyTrustRepository();
        await trustRepository.SaveAsync(
            NetworkEndpoint.Create("127.0.0.1", fixture.Startup.Port),
            new HostKeyRecord("ssh-ed25519", fixture.Startup.Fingerprint),
            timeout.Token);
        using var factory = CreateFactory(trustRepository);
        await using (var connection = await factory.ConnectAsync(
                         CreateHost(fixture.Startup),
                         new FixtureInteraction(fixture.Startup.TestPassword)
                         {
                             Decision = HostKeyDecision.TrustOnce,
                         },
                         progress: null,
                         timeout.Token))
        {
            var shellCommands = connection as ISshShellCommandSession
                ?? throw new AssertFailedException(
                    "The SSH connection did not expose Shell commands.");
            Assert.IsTrue(shellCommands.CanRunShellCommands);
            await using var terminal = await connection.OpenTerminalAsync(
                new PtySize(90, 30),
                timeout.Token);
            await ReadUntilAsync(terminal, "ready 1\r\n", timeout.Token);

            var result = await shellCommands.RunShellCommandAsync(
                SyntheticShellCommand,
                SyntheticShellWorkingDirectory,
                TimeSpan.FromSeconds(5),
                timeout.Token);
            Assert.AreEqual(23, result.ExitStatus);
            Assert.AreEqual("synthetic stdout\n", result.StandardOutput);
            Assert.AreEqual("synthetic stderr\n", result.StandardError);
            Assert.IsNull(result.ExitSignal);
            Assert.IsFalse(result.Truncated);

            var directoryFailure = await shellCommands.RunShellCommandAsync(
                DirectoryGuardProbeCommand,
                MissingShellWorkingDirectory,
                TimeSpan.FromSeconds(5),
                timeout.Token);
            Assert.AreEqual(1, directoryFailure.ExitStatus);
            Assert.AreEqual(string.Empty, directoryFailure.StandardOutput);
            Assert.AreEqual(
                "remote-fixture: directory unavailable\n",
                directoryFailure.StandardError);

            await fixture.SetExecModeAsync("large", timeout.Token);
            var largeOutput = await shellCommands.RunShellCommandAsync(
                SyntheticShellCommand,
                SyntheticShellWorkingDirectory,
                TimeSpan.FromSeconds(5),
                timeout.Token);
            Assert.AreEqual(0, largeOutput.ExitStatus);
            Assert.AreEqual(1024 * 1024, largeOutput.StandardOutput.Length);
            Assert.AreEqual(string.Empty, largeOutput.StandardError);
            Assert.IsTrue(largeOutput.Truncated);

            await fixture.SetExecModeAsync("large-stderr", timeout.Token);
            var largeError = await shellCommands.RunShellCommandAsync(
                SyntheticShellCommand,
                SyntheticShellWorkingDirectory,
                TimeSpan.FromSeconds(5),
                timeout.Token);
            Assert.AreEqual(0, largeError.ExitStatus);
            Assert.AreEqual(string.Empty, largeError.StandardOutput);
            Assert.AreEqual(1024 * 1024, largeError.StandardError.Length);
            Assert.IsTrue(largeError.Truncated);

            await fixture.SetExecModeAsync("hang", timeout.Token);
            using var cancellation = CancellationTokenSource
                .CreateLinkedTokenSource(timeout.Token);
            var hanging = shellCommands
                .RunShellCommandAsync(
                    SyntheticShellCommand,
                    SyntheticShellWorkingDirectory,
                    TimeSpan.FromSeconds(5),
                    cancellation.Token)
                .AsTask();
            await WaitForFixtureExecStateAsync(
                fixture,
                active: true,
                timeout.Token);
            cancellation.Cancel();
            await Assert.ThrowsAsync<OperationCanceledException>(
                async () => await hanging);
            await WaitForFixtureExecStateAsync(
                fixture,
                active: false,
                timeout.Token);

            await fixture.SetExecModeAsync("normal", timeout.Token);
            var recovered = await shellCommands.RunShellCommandAsync(
                SyntheticShellCommand,
                SyntheticShellWorkingDirectory,
                TimeSpan.FromSeconds(5),
                timeout.Token);
            Assert.AreEqual(23, recovered.ExitStatus);
            Assert.AreEqual("synthetic stdout\n", recovered.StandardOutput);
            Assert.AreEqual("synthetic stderr\n", recovered.StandardError);
            Assert.IsFalse(recovered.Truncated);

            await WriteLineAsync(terminal, "echo after-shell-command", timeout.Token);
            var terminalOutput = await ReadUntilAsync(
                terminal,
                "after-shell-command",
                timeout.Token);
            Assert.IsTrue(
                terminalOutput.Contains(
                    "after-shell-command",
                    StringComparison.Ordinal));

            var activeStats = await WaitForFixtureExecStateAsync(
                fixture,
                active: false,
                timeout.Token);
            Assert.AreEqual(1, activeStats.ConnectionCount);
            Assert.AreEqual(1, activeStats.PtyCount);
            Assert.AreEqual(6, activeStats.ExecCount);
        }

        var idle = await WaitForFixtureIdleAsync(fixture, timeout.Token);
        Assert.AreEqual(6, idle.ExecCount);
    }

    [TestMethod]
    [Timeout(45000)]
    public async Task RuntimeShellTimeoutKeepsPaneUsableAndRejectsInvalidTargetsWithoutExec()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        await using var fixture = await StartFixtureAsync(timeout.Token);
        var trustRepository = new InMemoryHostKeyTrustRepository();
        await trustRepository.SaveAsync(
            NetworkEndpoint.Create("127.0.0.1", fixture.Startup.Port),
            new HostKeyRecord("ssh-ed25519", fixture.Startup.Fingerprint),
            timeout.Token);
        using var factory = CreateFactory(trustRepository);
        await using var runtime = new SshSessionRuntime(
            CreateHost(fixture.Startup),
            factory,
            new FixtureInteraction(fixture.Startup.TestPassword)
            {
                Decision = HostKeyDecision.TrustOnce,
            });
        var pane = (await runtime.StartAsync(
            new PtySize(90, 30),
            timeout.Token)).Single();
        await ReadUntilAsync(pane, "ready 1\r\n", timeout.Token);
        var openedStats = await fixture.GetStatsAsync(timeout.Token);
        Assert.AreEqual(1, openedStats.CompletionProbeCount);
        Assert.AreEqual(0, openedStats.CompletionShellCount);
        var generation = runtime.Generation;

        var staleGeneration = await runtime.ExecuteShellCommandAsync(
            generation + 1,
            pane.Id,
            SyntheticShellCommand,
            SyntheticShellWorkingDirectory,
            timeoutSeconds: 5,
            cancellationToken: timeout.Token);
        Assert.AreEqual(
            SshShellCommandStatus.SessionUnavailable,
            staleGeneration.Status);
        var missingPane = await runtime.ExecuteShellCommandAsync(
            generation,
            Guid.NewGuid(),
            SyntheticShellCommand,
            SyntheticShellWorkingDirectory,
            timeoutSeconds: 5,
            cancellationToken: timeout.Token);
        Assert.AreEqual(
            SshShellCommandStatus.SessionUnavailable,
            missingPane.Status);
        var beforeExec = await fixture.GetStatsAsync(timeout.Token);
        Assert.AreEqual(0, beforeExec.ExecCount);

        await fixture.SetExecModeAsync("hang", timeout.Token);
        var timedOut = await runtime.ExecuteShellCommandAsync(
            generation,
            pane.Id,
            SyntheticShellCommand,
            SyntheticShellWorkingDirectory,
            timeoutSeconds: 1,
            cancellationToken: timeout.Token);
        Assert.AreEqual(SshShellCommandStatus.TimedOut, timedOut.Status);
        Assert.IsNull(timedOut.Result);
        Assert.IsTrue(timedOut.Duration >= TimeSpan.FromSeconds(1));
        await WaitForFixtureExecStateAsync(
            fixture,
            active: false,
            timeout.Token);

        Assert.AreEqual(SshSessionState.Connected, runtime.State);
        Assert.AreEqual(generation, runtime.Generation);
        Assert.AreEqual(pane.Id, runtime.Panes.Single().Id);
        Assert.AreEqual(generation, pane.Generation);

        await fixture.SetExecModeAsync("normal", timeout.Token);
        var recovered = await runtime.ExecuteShellCommandAsync(
            generation,
            pane.Id,
            SyntheticShellCommand,
            SyntheticShellWorkingDirectory,
            timeoutSeconds: 5,
            cancellationToken: timeout.Token);
        Assert.AreEqual(SshShellCommandStatus.Completed, recovered.Status);
        Assert.IsNotNull(recovered.Result);
        Assert.AreEqual(23, recovered.Result.ExitStatus);
        Assert.AreEqual("synthetic stdout\n", recovered.Result.StandardOutput);
        Assert.AreEqual("synthetic stderr\n", recovered.Result.StandardError);

        await WriteLineAsync(pane, "echo after-runtime-timeout", timeout.Token);
        var terminalOutput = await ReadUntilAsync(
            pane,
            "after-runtime-timeout",
            timeout.Token);
        Assert.IsTrue(
            terminalOutput.Contains(
                "after-runtime-timeout",
                StringComparison.Ordinal));

        var activeStats = await WaitForFixtureExecStateAsync(
            fixture,
            active: false,
            timeout.Token);
        Assert.AreEqual(1, activeStats.ConnectionCount);
        Assert.AreEqual(1, activeStats.PtyCount);
        Assert.AreEqual(2, activeStats.ExecCount);

        await runtime.DisposeAsync();
        var idle = await WaitForFixtureIdleAsync(fixture, timeout.Token);
        Assert.AreEqual(2, idle.ExecCount);
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task RuntimeDockerListUsesExistingLoopbackConnectionAndIncludesStoppedContainers()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        await using var fixture = await StartFixtureAsync(timeout.Token);
        var trustRepository = new InMemoryHostKeyTrustRepository();
        await trustRepository.SaveAsync(
            NetworkEndpoint.Create("127.0.0.1", fixture.Startup.Port),
            new HostKeyRecord("ssh-ed25519", fixture.Startup.Fingerprint),
            timeout.Token);
        using var factory = CreateFactory(trustRepository);
        await using var runtime = new SshSessionRuntime(
            CreateHost(fixture.Startup),
            factory,
            new FixtureInteraction(fixture.Startup.TestPassword));
        _ = await runtime.StartAsync(
            new PtySize(90, 30),
            timeout.Token);

        var result = await runtime.ListDockerContainersAsync(
            runtime.Generation,
            timeout.Token);

        Assert.AreEqual(runtime.Id, result.SessionId);
        Assert.AreEqual(1, result.Generation);
        Assert.AreEqual(SshContainerEngine.Docker, result.ContainerEngine);
        Assert.AreEqual(SshDockerListStatus.Available, result.Status);
        Assert.AreEqual(2, result.Containers.Count);
        Assert.AreEqual("web", result.Containers[0].Name);
        Assert.AreEqual("running", result.Containers[0].State);
        Assert.AreEqual("nginx:1.27", result.Containers[0].Image);
        Assert.AreEqual("0.0.0.0:8080->80/tcp", result.Containers[0].Ports);
        Assert.IsTrue(result.Containers[0].IsRunning);
        Assert.AreEqual("batch", result.Containers[1].Name);
        Assert.AreEqual("exited", result.Containers[1].State);
        Assert.AreEqual("alpine:3.20", result.Containers[1].Image);
        Assert.AreEqual(string.Empty, result.Containers[1].Ports);
        Assert.IsFalse(result.Containers[1].IsRunning);

        var activeStats = await fixture.GetStatsAsync(timeout.Token);
        Assert.AreEqual(1, activeStats.ConnectionCount);
        Assert.AreEqual(1, activeStats.PtyCount);
        Assert.AreEqual(1, activeStats.PtyRequestCount);
        Assert.AreEqual(2, activeStats.ExecCount);

        var stale = await runtime.ListDockerContainersAsync(
            runtime.Generation - 1,
            timeout.Token);
        Assert.AreEqual(SshDockerListStatus.SessionUnavailable, stale.Status);
        Assert.AreEqual(0, stale.Containers.Count);
        var afterStaleStats = await fixture.GetStatsAsync(timeout.Token);
        Assert.AreEqual(2, afterStaleStats.ExecCount);

        await runtime.DisposeAsync();
        var idleStats = await WaitForFixtureIdleAsync(fixture, timeout.Token);
        Assert.AreEqual(1, idleStats.ConnectionCount);
        Assert.AreEqual(2, idleStats.ExecCount);
        Assert.AreEqual(0, idleStats.ActiveConnections);
        Assert.AreEqual(0, idleStats.ActivePtyCount);
        Assert.AreEqual(0, idleStats.ActiveExecCount);
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task RuntimePodmanFallbackUsesOneProbePerEngineAndRedetectsOnReconnect()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        await using var fixture = await StartFixtureAsync(timeout.Token);
        await fixture.SetExecModeAsync("podman", timeout.Token);
        var trustRepository = new InMemoryHostKeyTrustRepository();
        await trustRepository.SaveAsync(
            NetworkEndpoint.Create("127.0.0.1", fixture.Startup.Port),
            new HostKeyRecord("ssh-ed25519", fixture.Startup.Fingerprint),
            timeout.Token);
        using var factory = CreateFactory(trustRepository);
        await using var runtime = new SshSessionRuntime(
            CreateHost(fixture.Startup), factory, new FixtureInteraction(fixture.Startup.TestPassword));
        await runtime.StartAsync(new PtySize(90, 30), timeout.Token);
        var generation = runtime.Generation;
        var probe = runtime.DetectContainerEngineAsync(generation);
        var list = await runtime.ListDockerContainersAsync(generation, timeout.Token);
        Assert.AreEqual(SshContainerEngine.Podman, await probe);
        Assert.AreEqual(SshContainerEngine.Podman, list.ContainerEngine);
        Assert.AreEqual(SshDockerListStatus.Available, list.Status);
        var web = list.Containers.Single(container => container.Name == "web");
        Assert.AreEqual(3, (await fixture.GetStatsAsync(timeout.Token)).ExecCount);

        var details = await runtime.GetDockerContainerDetailsAsync(generation, web.Id, timeout.Token);
        Assert.AreEqual(SshDockerReadStatus.Available, details.Status);
        var logs = await runtime.GetDockerContainerLogsAsync(generation, web.Id, timeout.Token);
        Assert.AreEqual(SshDockerReadStatus.Available, logs.Status);
        var usage = await runtime.ReadDockerOverviewAsync(generation, DockerOverviewKind.Usage, timeout.Token);
        Assert.AreEqual(new DockerUsage(2.5, 64, 1024), usage.Usage[web.Id]);
        var networks = await runtime.ReadDockerOverviewAsync(generation, DockerOverviewKind.Networks, timeout.Token);
        Assert.AreEqual(new DockerResource("podman", "bridge", "a71d50"), networks.Resources.Single());
        await using (var shell = await runtime.OpenDockerTerminalAsync(generation, web.Id, new PtySize(), timeout.Token))
        {
            await ReadUntilAsync(shell, "ready 2", timeout.Token);
            await WriteLineAsync(shell, "echo podman-shell", timeout.Token);
            await ReadUntilAsync(shell, "podman-shell", timeout.Token);
        }

        var stopped = await runtime.ExecuteDockerContainerActionAsync(
            generation, web.Id, SshDockerContainerAction.Stop, timeout.Token);
        Assert.AreEqual(SshDockerActionStatus.Succeeded, stopped.Status);
        Assert.AreEqual(9, (await fixture.GetStatsAsync(timeout.Token)).ExecCount);

        await fixture.SetExecModeAsync("normal", timeout.Token);
        var staleEngine = await runtime.ListDockerContainersAsync(generation, timeout.Token);
        Assert.AreEqual(SshDockerListStatus.DockerUnavailable, staleEngine.Status);
        await runtime.ReconnectAsync(timeout.Token);
        Assert.IsNull(await runtime.DetectContainerEngineAsync(generation));
        Assert.AreEqual(SshContainerEngine.Docker, await runtime.DetectContainerEngineAsync(runtime.Generation));
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task RuntimeDockerDetailsAndLogsReuseExistingLoopbackConnection()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        await using var fixture = await StartFixtureAsync(timeout.Token);
        var trustRepository = new InMemoryHostKeyTrustRepository();
        await trustRepository.SaveAsync(
            NetworkEndpoint.Create("127.0.0.1", fixture.Startup.Port),
            new HostKeyRecord("ssh-ed25519", fixture.Startup.Fingerprint),
            timeout.Token);
        using var factory = CreateFactory(trustRepository);
        await using var runtime = new SshSessionRuntime(
            CreateHost(fixture.Startup),
            factory,
            new FixtureInteraction(fixture.Startup.TestPassword));
        var pane = (await runtime.StartAsync(
            new PtySize(90, 30),
            timeout.Token)).Single();
        await ReadUntilAsync(pane, "ready 1\r\n", timeout.Token);

        var list = await runtime.ListDockerContainersAsync(
            runtime.Generation,
            timeout.Token);
        Assert.AreEqual(SshDockerListStatus.Available, list.Status);
        var web = list.Containers.Single(container => container.Name == "web");

        var details = await runtime.GetDockerContainerDetailsAsync(
            runtime.Generation,
            web.Id,
            timeout.Token);

        Assert.AreEqual(runtime.Id, details.SessionId);
        Assert.AreEqual(runtime.Generation, details.Generation);
        Assert.AreEqual(web.Id, details.ContainerId);
        Assert.AreEqual(SshDockerReadStatus.Available, details.Status);
        var projected = details.Details
            ?? throw new AssertFailedException(
                "The Docker details did not include projected fields.");
        Assert.AreEqual("www-data", projected.User);
        Assert.AreEqual(2, projected.RestartCount);
        Assert.AreEqual("/etc/nginx", projected.WorkingDirectory);
        CollectionAssert.AreEqual(
            new[]
            {
                "/etc/hosts",
                "web-cache → /var/cache/nginx",
            },
            projected.Mounts.ToArray());

        var logs = await runtime.GetDockerContainerLogsAsync(
            runtime.Generation,
            web.Id,
            timeout.Token);

        Assert.AreEqual(runtime.Id, logs.SessionId);
        Assert.AreEqual(runtime.Generation, logs.Generation);
        Assert.AreEqual(web.Id, logs.ContainerId);
        Assert.AreEqual(SshDockerReadStatus.Available, logs.Status);
        Assert.AreEqual(
            "ready\n2026-01-01T00:00:01Z web listening\n",
            logs.Content);
        Assert.IsFalse(logs.Truncated);

        var staleDetails = await runtime.GetDockerContainerDetailsAsync(
            runtime.Generation - 1,
            web.Id,
            timeout.Token);
        var staleLogs = await runtime.GetDockerContainerLogsAsync(
            runtime.Generation - 1,
            web.Id,
            timeout.Token);
        Assert.AreEqual(
            SshDockerReadStatus.SessionUnavailable,
            staleDetails.Status);
        Assert.IsNull(staleDetails.Details);
        Assert.AreEqual(
            SshDockerReadStatus.SessionUnavailable,
            staleLogs.Status);
        Assert.AreEqual(string.Empty, staleLogs.Content);

        var stats = await fixture.GetStatsAsync(timeout.Token);
        Assert.AreEqual(1, stats.ConnectionCount);
        Assert.AreEqual(1, stats.PtyCount);
        Assert.AreEqual(1, stats.PtyRequestCount);
        Assert.AreEqual(4, stats.ExecCount);
        Assert.AreEqual(0, stats.ActiveExecCount);

        await WriteLineAsync(pane, "echo after-docker-read", timeout.Token);
        var output = await ReadUntilAsync(
            pane,
            "after-docker-read",
            timeout.Token);
        Assert.IsTrue(output.Contains(
            "after-docker-read",
            StringComparison.Ordinal));

        await runtime.DisposeAsync();
        var idle = await WaitForFixtureIdleAsync(fixture, timeout.Token);
        Assert.AreEqual(1, idle.ConnectionCount);
        Assert.AreEqual(4, idle.ExecCount);
        Assert.AreEqual(0, idle.ActiveConnections);
        Assert.AreEqual(0, idle.ActivePtyCount);
        Assert.AreEqual(0, idle.ActiveExecCount);
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task RuntimeDockerLifecycleUsesFixedExecsAndKeepsMainPtyUsable()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        await using var fixture = await StartFixtureAsync(timeout.Token);
        var trustRepository = new InMemoryHostKeyTrustRepository();
        await trustRepository.SaveAsync(
            NetworkEndpoint.Create("127.0.0.1", fixture.Startup.Port),
            new HostKeyRecord("ssh-ed25519", fixture.Startup.Fingerprint),
            timeout.Token);
        using var factory = CreateFactory(trustRepository);
        await using var runtime = new SshSessionRuntime(
            CreateHost(fixture.Startup),
            factory,
            new FixtureInteraction(fixture.Startup.TestPassword));
        var pane = (await runtime.StartAsync(
            new PtySize(90, 30),
            timeout.Token)).Single();
        await ReadUntilAsync(pane, "ready 1\r\n", timeout.Token);

        var initial = await runtime.ListDockerContainersAsync(
            runtime.Generation,
            timeout.Token);
        Assert.AreEqual(SshDockerListStatus.Available, initial.Status);
        var web = initial.Containers.Single(container => container.Name == "web");
        var batch = initial.Containers.Single(container => container.Name == "batch");
        Assert.IsTrue(web.IsRunning);
        Assert.IsFalse(batch.IsRunning);
        var idleBeforeAction = await WaitForFixtureExecStateAsync(
            fixture,
            active: false,
            timeout.Token);
        Assert.AreEqual(0, idleBeforeAction.ActiveExecCount);

        await fixture.HoldDockerActionAsync(timeout.Token);
        var startAction = runtime.ExecuteDockerContainerActionAsync(
            runtime.Generation,
            batch.Id,
            SshDockerContainerAction.Start,
            timeout.Token);
        try
        {
            var active = await WaitForFixtureExecStateAsync(
                fixture,
                active: true,
                timeout.Token);
            Assert.AreEqual(1, active.ActiveExecCount);

            await WriteLineAsync(
                pane,
                "echo during-docker-action",
                timeout.Token);
            var terminalOutput = await ReadUntilAsync(
                pane,
                "during-docker-action",
                timeout.Token);
            Assert.IsTrue(terminalOutput.Contains(
                "during-docker-action",
                StringComparison.Ordinal));
        }
        finally
        {
            await fixture.ReleaseDockerActionAsync(timeout.Token);
        }

        var started = await startAction;
        Assert.AreEqual(runtime.Id, started.SessionId);
        Assert.AreEqual(runtime.Generation, started.Generation);
        Assert.AreEqual(batch.Id, started.ContainerId);
        Assert.AreEqual(SshDockerContainerAction.Start, started.Action);
        Assert.AreEqual(SshDockerActionStatus.Succeeded, started.Status);

        var afterStart = await runtime.ListDockerContainersAsync(
            runtime.Generation,
            timeout.Token);
        Assert.AreEqual(SshDockerListStatus.Available, afterStart.Status);
        Assert.IsTrue(afterStart.Containers
            .Single(container => container.Id == batch.Id)
            .IsRunning);

        var restarted = await runtime.ExecuteDockerContainerActionAsync(
            runtime.Generation,
            batch.Id,
            SshDockerContainerAction.Restart,
            timeout.Token);
        Assert.AreEqual(SshDockerActionStatus.Succeeded, restarted.Status);

        var stopped = await runtime.ExecuteDockerContainerActionAsync(
            runtime.Generation,
            batch.Id,
            SshDockerContainerAction.Stop,
            timeout.Token);
        Assert.AreEqual(SshDockerActionStatus.Succeeded, stopped.Status);
        var afterStop = await runtime.ListDockerContainersAsync(
            runtime.Generation,
            timeout.Token);
        Assert.IsFalse(afterStop.Containers
            .Single(container => container.Id == batch.Id)
            .IsRunning);

        var runningDelete = await runtime.ExecuteDockerContainerActionAsync(
            runtime.Generation,
            web.Id,
            SshDockerContainerAction.Delete,
            timeout.Token);
        Assert.AreEqual(SshDockerActionStatus.ContainerRunning, runningDelete.Status);

        var webStopped = await runtime.ExecuteDockerContainerActionAsync(
            runtime.Generation,
            web.Id,
            SshDockerContainerAction.Stop,
            timeout.Token);
        Assert.AreEqual(SshDockerActionStatus.Succeeded, webStopped.Status);
        var webDeleted = await runtime.ExecuteDockerContainerActionAsync(
            runtime.Generation,
            web.Id,
            SshDockerContainerAction.Delete,
            timeout.Token);
        Assert.AreEqual(SshDockerActionStatus.Succeeded, webDeleted.Status);

        var afterDelete = await runtime.ListDockerContainersAsync(
            runtime.Generation,
            timeout.Token);
        Assert.AreEqual(SshDockerListStatus.Available, afterDelete.Status);
        Assert.AreEqual(1, afterDelete.Containers.Count);
        Assert.AreEqual(batch.Id, afterDelete.Containers[0].Id);

        var missing = await runtime.ExecuteDockerContainerActionAsync(
            runtime.Generation,
            web.Id,
            SshDockerContainerAction.Start,
            timeout.Token);
        Assert.AreEqual(SshDockerActionStatus.ContainerMissing, missing.Status);

        var stats = await WaitForFixtureExecStateAsync(
            fixture,
            active: false,
            timeout.Token);
        Assert.AreEqual(1, stats.ConnectionCount);
        Assert.AreEqual(1, stats.PtyCount);
        Assert.AreEqual(1, stats.PtyRequestCount);
        Assert.AreEqual(12, stats.ExecCount);
        Assert.AreEqual(0, stats.ActiveExecCount);

        await runtime.DisposeAsync();
        var idle = await WaitForFixtureIdleAsync(fixture, timeout.Token);
        Assert.AreEqual(1, idle.ConnectionCount);
        Assert.AreEqual(12, idle.ExecCount);
        Assert.AreEqual(0, idle.ActiveConnections);
        Assert.AreEqual(0, idle.ActivePtyCount);
        Assert.AreEqual(0, idle.ActiveExecCount);
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task EventRecordingSshSessionPersistsLoopbackEventsWithRuntimeSessionId()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var fixture = await StartFixtureAsync(timeout.Token);
        var testDirectory = Path.Combine(
            Path.GetTempPath(),
            "NestDeck.IntegrationTests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(testDirectory);
        var eventStore = new SqliteHostStore(Path.Combine(testDirectory, "events.db"));
        try
        {
            var eventLog = new EventLogService(eventStore);
            using var innerFactory = CreateFactory();
            var recordingFactory = new EventRecordingSshConnectionFactory(
                innerFactory,
                eventLog);
            var interaction = new FixtureInteraction(fixture.Startup.TestPassword)
            {
                Decision = HostKeyDecision.TrustOnce
            };
            var host = CreateHost(fixture.Startup);
            await using var runtime = new SshSessionRuntime(
                host,
                recordingFactory,
                interaction);

            var pane = (await runtime.StartAsync(
                new PtySize(90, 30),
                timeout.Token)).Single();
            await ReadUntilAsync(pane, "ready", timeout.Token);

            var now = DateTimeOffset.UtcNow;
            var entries = await eventLog.QueryAsync(
                new EventLogQuery
                {
                    FromUtc = now.AddMinutes(-1),
                    ToUtcExclusive = now.AddMinutes(1),
                    HostIds = [host.Id],
                    Protocols = [EventProtocol.Ssh],
                },
                timeout.Token);

            CollectionAssert.AreEqual(
                new[]
                {
                    EventCategory.Connection,
                    EventCategory.Authentication,
                    EventCategory.HostTrust,
                },
                entries.Select(entry => entry.Category).ToArray());
            Assert.IsTrue(entries.All(entry =>
                entry.SessionId == runtime.Id &&
                entry.Stage == EventStage.Succeeded &&
                entry.OccurredUtc.Offset == TimeSpan.Zero));
        }
        finally
        {
            eventStore.Dispose();
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(testDirectory))
            {
                Directory.Delete(testDirectory, recursive: true);
            }
        }
    }

    private static SshConnectionFactory CreateFactory(
        InMemoryHostKeyTrustRepository? trustRepository = null)
    {
        return new SshConnectionFactory(
            new NoStoredSecrets(),
            trustRepository ?? new InMemoryHostKeyTrustRepository());
    }

    private static HostProfile CreateHost(FixtureStartup startup)
    {
        return new HostProfile
        {
            Id = Guid.NewGuid(),
            Name = "SSH loopback fixture",
            Address = "127.0.0.1",
            Port = startup.Port,
            Username = startup.TestUsername,
            Protocol = ConnectionProtocol.Ssh,
            CredentialStrategy = CredentialStrategy.AskEveryTime,
            SshOptions = new SshOptions
            {
                AuthenticationMethod = SshAuthenticationMethod.Password
            }
        };
    }

    private static async Task<SshFixture> StartFixtureAsync(
        CancellationToken cancellationToken,
        bool enableSftp = true,
        bool applySetStat = false,
        bool completionShell = false,
        bool rejectEnhancedCompletionShell = false)
    {
        var modulePath = Environment.GetEnvironmentVariable("REMOTE_SSH2_MODULE");
        if (string.IsNullOrWhiteSpace(modulePath))
        {
            Assert.Inconclusive(
                "Set REMOTE_SSH2_MODULE to the absolute ssh2 module directory to run SSH integration tests.");
        }

        return await SshFixture.StartAsync(
            modulePath!,
            cancellationToken,
            enableSftp,
            applySetStat,
            completionShell,
            rejectEnhancedCompletionShell);
    }

    private static async Task AssertUnsupportedAsync(Func<Task> operation)
    {
        var exception = await Assert.ThrowsExactlyAsync<RemoteFileException>(operation);
        Assert.AreEqual(RemoteFileError.Unsupported, exception.Error);
    }

    private static async Task<byte[]> ReadRemoteBytesAsync(
        IFileStorage storage,
        string path,
        CancellationToken cancellationToken)
    {
        await using var source = await storage.OpenReadAsync(path, cancellationToken);
        using var contents = new MemoryStream();
        await source.CopyToAsync(contents, cancellationToken);
        return contents.ToArray();
    }

    private static async Task AssertRemoteErrorAsync(
        RemoteFileError expected,
        Func<Task> operation)
    {
        var exception = await Assert.ThrowsExactlyAsync<RemoteFileException>(operation);
        Assert.AreEqual(expected, exception.Error);
    }

    private static void AssertNoStagingFiles(string directory)
    {
        var stagingFiles = Directory
            .EnumerateFiles(directory, "*", SearchOption.TopDirectoryOnly)
            .Where(static path => path.EndsWith(".part", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        Assert.AreEqual(
            0,
            stagingFiles.Length,
            "A transfer staging file remained in the destination directory.");
    }

    private void WriteStage(string message) => TestContext.WriteLine(message);

    private static async Task WriteLineAsync(
        SshPaneHandle pane,
        string line,
        CancellationToken cancellationToken)
    {
        var bytes = Encoding.UTF8.GetBytes(line + "\n");
        await pane.WriteAsync(bytes, cancellationToken);
    }

    private static async Task WriteLineAsync(
        ISshTerminalChannel terminal,
        string line,
        CancellationToken cancellationToken)
    {
        var bytes = Encoding.UTF8.GetBytes(line + "\n");
        await terminal.WriteAsync(bytes, cancellationToken);
    }

    private static async Task<string> ReadUntilAsync(
        SshPaneHandle pane,
        string expected,
        CancellationToken cancellationToken)
    {
        return await ReadUntilAsync(
            pane.ReadAsync,
            expected,
            cancellationToken).ConfigureAwait(false);
    }

    private static async Task<string> ReadUntilAsync(
        ISshTerminalChannel terminal,
        string expected,
        CancellationToken cancellationToken)
    {
        return await ReadUntilAsync(
            terminal.ReadAsync,
            expected,
            cancellationToken).ConfigureAwait(false);
    }

    private static async Task<string> ReadUntilAsync(
        Func<Memory<byte>, CancellationToken, ValueTask<int>> readAsync,
        string expected,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var output = new StringBuilder();
        var buffer = new byte[1024];
        try
        {
            while (!output.ToString().Contains(expected, StringComparison.Ordinal))
            {
                var read = await readAsync(buffer, timeout.Token);
                if (read == 0)
                {
                    throw new AssertFailedException(
                        "The SSH pane closed before the expected fixture output arrived.");
                }

                output.Append(Encoding.UTF8.GetString(buffer, 0, read));
            }

            return output.ToString();
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new AssertFailedException(
                "The SSH pane did not produce the expected fixture output in time.");
        }
    }

    private static async Task<FixtureStats> WaitForFixtureIdleAsync(
        SshFixture fixture,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        while (true)
        {
            var stats = await fixture.GetStatsAsync(timeout.Token);
            if (stats.ActiveConnections == 0 &&
                stats.ActivePtyCount == 0 &&
                stats.ActiveSftpCount == 0 &&
                stats.ActiveExecCount == 0)
            {
                return stats;
            }

            await Task.Delay(25, timeout.Token);
        }
    }

    private static async Task<FixtureStats> WaitForFixtureExecStateAsync(
        SshFixture fixture,
        bool active,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        while (true)
        {
            var stats = await fixture.GetStatsAsync(timeout.Token);
            if ((stats.ActiveExecCount > 0) == active)
            {
                return stats;
            }

            await Task.Delay(25, timeout.Token);
        }
    }

    private static async Task<string> ReadUntilClosedAsync(
        SshPaneHandle pane,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var output = new StringBuilder();
        var buffer = new byte[1024];
        try
        {
            while (true)
            {
                var read = await pane.ReadAsync(buffer, timeout.Token);
                if (read == 0)
                {
                    return output.ToString();
                }

                output.Append(Encoding.UTF8.GetString(buffer, 0, read));
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new AssertFailedException(
                "The SSH pane did not close after the fixture exit command.");
        }
    }

    private sealed class FixtureInteraction : ISshConnectionInteraction
    {
        private readonly object _gate = new();
        private readonly string _password;
        private int _credentialRequestCount;
        private int _approvalCount;
        private HostKeyChallenge? _lastChallenge;

        public FixtureInteraction(string password)
        {
            _password = password;
        }

        public HostKeyDecision Decision { get; set; } = HostKeyDecision.Reject;

        public int CredentialRequestCount => Volatile.Read(ref _credentialRequestCount);

        public int ApprovalCount
        {
            get
            {
                lock (_gate)
                {
                    return _approvalCount;
                }
            }
        }

        public HostKeyChallenge? LastChallenge
        {
            get
            {
                lock (_gate)
                {
                    return _lastChallenge;
                }
            }
        }

        public ValueTask<HostKeyDecision> ApproveAsync(
            HostKeyChallenge challenge,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_gate)
            {
                _approvalCount++;
                _lastChallenge = challenge;
                return ValueTask.FromResult(Decision);
            }
        }

        public ValueTask<SecretMaterial?> RequestCredentialAsync(
            SshCredentialRequest request,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Interlocked.Increment(ref _credentialRequestCount);
            return request.Kind == SshCredentialKind.Password
                ? ValueTask.FromResult<SecretMaterial?>(SecretMaterial.FromString(_password))
                : ValueTask.FromResult<SecretMaterial?>(null);
        }
    }

    private sealed class NoStoredSecrets : ISecretProvider
    {
        public ValueTask<SecretMaterial?> ResolveAsync(
            SecretReference reference,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult<SecretMaterial?>(null);
        }
    }

    private sealed class FailingCredentialInteraction : ISshConnectionInteraction
    {
        private int _credentialRequestCount;
        private int _approvalCount;

        public int CredentialRequestCount => Volatile.Read(ref _credentialRequestCount);

        public int ApprovalCount => Volatile.Read(ref _approvalCount);

        public ValueTask<HostKeyDecision> ApproveAsync(
            HostKeyChallenge challenge,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _approvalCount);
            return ValueTask.FromException<HostKeyDecision>(
                new InvalidOperationException("The saved host key unexpectedly required approval."));
        }

        public ValueTask<SecretMaterial?> RequestCredentialAsync(
            SshCredentialRequest request,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _credentialRequestCount);
            return ValueTask.FromException<SecretMaterial?>(
                new InvalidOperationException("The stored SSH login unexpectedly prompted."));
        }
    }

    private sealed class RecordingSecretStore : ISecretStore, IDisposable
    {
        private readonly object _gate = new();
        private readonly Dictionary<string, SecretMaterial> _values = new(StringComparer.Ordinal);
        private int _saveCount;
        private int _resolveCount;
        private int _deleteCount;

        public int SaveCount
        {
            get
            {
                lock (_gate)
                {
                    return _saveCount;
                }
            }
        }

        public int ResolveCount
        {
            get
            {
                lock (_gate)
                {
                    return _resolveCount;
                }
            }
        }

        public int DeleteCount
        {
            get
            {
                lock (_gate)
                {
                    return _deleteCount;
                }
            }
        }

        public ValueTask<bool> ExistsAsync(
            SecretReference reference,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_gate)
            {
                return ValueTask.FromResult(_values.ContainsKey(reference.Value));
            }
        }

        public ValueTask SaveAsync(
            SecretReference reference,
            SecretMaterial value,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_gate)
            {
                _saveCount++;
                if (_values.Remove(reference.Value, out var previous))
                {
                    previous.Dispose();
                }

                _values[reference.Value] = value.Copy();
            }

            return ValueTask.CompletedTask;
        }

        public ValueTask<SecretMaterial?> ResolveAsync(
            SecretReference reference,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_gate)
            {
                _resolveCount++;
                return ValueTask.FromResult(
                    _values.TryGetValue(reference.Value, out var value)
                        ? value.Copy()
                        : null);
            }
        }

        public ValueTask DeleteAsync(
            SecretReference reference,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_gate)
            {
                _deleteCount++;
                if (_values.Remove(reference.Value, out var value))
                {
                    value.Dispose();
                }
            }

            return ValueTask.CompletedTask;
        }

        public void Dispose()
        {
            lock (_gate)
            {
                foreach (var value in _values.Values)
                {
                    value.Dispose();
                }

                _values.Clear();
            }
        }
    }

    private sealed class InMemoryHostKeyTrustRepository : IHostKeyTrustRepository
    {
        private readonly object _gate = new();
        private readonly Dictionary<(NetworkEndpoint Endpoint, string Algorithm), HostKeyRecord> _records = [];

        public ValueTask<IReadOnlyList<KeyValuePair<string, HostKeyRecord>>> ListAsync(
            NetworkEndpoint endpoint,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_gate)
            {
                var records = _records
                    .Where(item => item.Key.Endpoint == endpoint)
                    .Select(item => new KeyValuePair<string, HostKeyRecord>(
                        item.Key.Algorithm,
                        item.Value))
                    .ToArray();
                return ValueTask.FromResult<IReadOnlyList<KeyValuePair<string, HostKeyRecord>>>(
                    records);
            }
        }

        public ValueTask SaveAsync(
            NetworkEndpoint endpoint,
            HostKeyRecord record,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_gate)
            {
                _records[(endpoint, record.Algorithm)] = record;
            }

            return ValueTask.CompletedTask;
        }

        public ValueTask RemoveAsync(
            NetworkEndpoint endpoint,
            string algorithm,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_gate)
            {
                _records.Remove((endpoint, algorithm));
            }

            return ValueTask.CompletedTask;
        }
    }

    private sealed record FixtureStartup(
        int Port,
        string TestUsername,
        string TestPassword,
        string Fingerprint);

    private sealed record FixtureStats(
        int AuthenticationAttempts,
        int AcceptedAuthentications,
        int ConnectionCount,
        int ActiveConnections,
        int PtyCount,
        int ActivePtyCount,
        int PtyRequestCount,
        int SftpAttemptCount,
        int AcceptedSftpCount,
        int PeakPendingWrites,
        int ActiveSftpCount,
        int ExecCount,
        int ActiveExecCount,
        int CompletionProbeCount,
        int CompletionShellCount,
        string Fingerprint,
        string[] NegotiatedKex);

    private sealed class SshFixture : IAsyncDisposable
    {
        private static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan ControlTimeout = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan CleanupTimeout = TimeSpan.FromSeconds(5);
        private const int MaximumStandardErrorBytes = 8 * 1024;
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNameCaseInsensitive = true
        };

        private readonly Process _process;
        private readonly StreamReader _standardOutput;
        private readonly Task<string> _standardErrorDrain;
        private readonly SemaphoreSlim _controlLock = new(1, 1);
        private int _disposed;

        private SshFixture(
            Process process,
            StreamReader standardOutput,
            Task<string> standardErrorDrain,
            FixtureStartup startup)
        {
            _process = process;
            _standardOutput = standardOutput;
            _standardErrorDrain = standardErrorDrain;
            Startup = startup;
        }

        public FixtureStartup Startup { get; }

        public static async Task<SshFixture> StartAsync(
            string modulePath,
            CancellationToken cancellationToken,
            bool enableSftp = true,
            bool applySetStat = false,
            bool completionShell = false,
            bool rejectEnhancedCompletionShell = false)
        {
            var repositoryRoot = FindRepositoryRoot();
            var scriptPath = Path.Combine(
                repositoryRoot,
                "tests",
                "NestDeck.IntegrationTests",
                "Fixtures",
                "ssh-loopback.cjs");
            if (!File.Exists(scriptPath))
            {
                throw new InvalidOperationException("The SSH loopback fixture script is missing.");
            }

            var nodeExecutable = Environment.GetEnvironmentVariable("REMOTE_NODE_EXECUTABLE");
            if (string.IsNullOrWhiteSpace(nodeExecutable))
            {
                nodeExecutable = "node";
            }

            var startInfo = new ProcessStartInfo(nodeExecutable)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = repositoryRoot
            };
            startInfo.ArgumentList.Add(scriptPath);
            startInfo.Environment["REMOTE_SSH2_MODULE"] = modulePath;
            startInfo.Environment["REMOTE_SFTP_MODE"] = enableSftp ? "accept" : "reject";
            startInfo.Environment["REMOTE_SFTP_SETSTAT_MODE"] =
                applySetStat ? "apply" : "reject";
            var completionShellMode = completionShell ? "accept" : "reject";
            if (rejectEnhancedCompletionShell)
            {
                completionShellMode = "reject-enhanced";
            }

            startInfo.Environment["REMOTE_COMPLETION_SHELL"] = completionShellMode;

            var process = new Process { StartInfo = startInfo };
            if (!process.Start())
            {
                process.Dispose();
                throw new InvalidOperationException("The SSH loopback fixture process could not start.");
            }

            var standardOutput = process.StandardOutput;
            var standardErrorDrain = ReadBoundedStandardErrorAsync(
                process.StandardError.BaseStream,
                CancellationToken.None);
            try
            {
                var startupLine = await ReadLineWithTimeoutAsync(
                    standardOutput,
                    StartupTimeout,
                    cancellationToken);
                if (string.IsNullOrWhiteSpace(startupLine))
                {
                    throw new InvalidOperationException(
                        "The SSH loopback fixture did not publish startup data.");
                }

                var startup = JsonSerializer.Deserialize<FixtureStartup>(
                    startupLine,
                    JsonOptions);
                if (startup is null ||
                    startup.Port is <= 0 or > 65535 ||
                    string.IsNullOrWhiteSpace(startup.TestUsername) ||
                    string.IsNullOrWhiteSpace(startup.TestPassword) ||
                    string.IsNullOrWhiteSpace(startup.Fingerprint))
                {
                    throw new InvalidOperationException(
                        "The SSH loopback fixture published invalid startup data.");
                }

                return new SshFixture(
                    process,
                    standardOutput,
                    standardErrorDrain,
                    startup);
            }
            catch (JsonException)
            {
                var cleanupFailures = await TerminateProcessAsync(
                    process,
                    standardOutput,
                    standardErrorDrain);
                if (cleanupFailures.Count > 0)
                {
                    throw new AggregateException(
                        "The SSH loopback fixture published malformed startup data and did not clean up completely.",
                        cleanupFailures);
                }

                throw new InvalidOperationException(
                    "The SSH loopback fixture published malformed startup data. " +
                    FormatStandardError(standardErrorDrain));
            }
            catch (Exception startupFailure)
            {
                var cleanupFailures = await TerminateProcessAsync(
                    process,
                    standardOutput,
                    standardErrorDrain);
                if (cleanupFailures.Count == 0)
                {
                    if (startupFailure is OperationCanceledException)
                    {
                        startupFailure.Data["SSH fixture stderr"] = FormatStandardError(
                            standardErrorDrain);
                        throw;
                    }

                    throw new InvalidOperationException(
                        "The SSH loopback fixture failed to start. " +
                        FormatStandardError(standardErrorDrain),
                        startupFailure);
                }

                var failures = new List<Exception> { startupFailure };
                failures.AddRange(cleanupFailures);
                throw new AggregateException(
                    "The SSH loopback fixture failed to start and did not clean up completely.",
                    failures);
            }
        }

        public async Task<FixtureStats> GetStatsAsync(CancellationToken cancellationToken)
        {
            var response = await SendControlAsync("stats", cancellationToken);
            if (!response.TryGetProperty("type", out var type) ||
                type.GetString() != "stats")
            {
                throw new InvalidOperationException("The SSH fixture returned an invalid stats response.");
            }

            return new FixtureStats(
                response.GetProperty("authenticationAttempts").GetInt32(),
                response.GetProperty("acceptedAuthentications").GetInt32(),
                response.GetProperty("connectionCount").GetInt32(),
                response.GetProperty("activeConnections").GetInt32(),
                response.GetProperty("ptyCount").GetInt32(),
                response.GetProperty("activePtyCount").GetInt32(),
                response.GetProperty("ptyRequestCount").GetInt32(),
                response.GetProperty("sftpAttemptCount").GetInt32(),
                response.GetProperty("acceptedSftpCount").GetInt32(),
                response.GetProperty("peakPendingWrites").GetInt32(),
                response.GetProperty("activeSftpCount").GetInt32(),
                response.GetProperty("execCount").GetInt32(),
                response.GetProperty("activeExecCount").GetInt32(),
                response.GetProperty("completionProbeCount").GetInt32(),
                response.GetProperty("completionShellCount").GetInt32(),
                response.GetProperty("fingerprint").GetString() ?? string.Empty,
                response.GetProperty("negotiatedKex")
                    .EnumerateArray()
                    .Select(static value => value.GetString() ?? string.Empty)
                    .ToArray());
        }

        public async Task<string> RotateAsync(CancellationToken cancellationToken)
        {
            var response = await SendControlAsync("rotate", cancellationToken);
            if (!response.TryGetProperty("type", out var type) ||
                type.GetString() != "rotated")
            {
                throw new InvalidOperationException("The SSH fixture returned an invalid rotate response.");
            }

            return response.GetProperty("fingerprint").GetString() ?? string.Empty;
        }

        public async Task SetExecModeAsync(
            string mode,
            CancellationToken cancellationToken)
        {
            var response = await SendControlAsync(
                "exec-mode",
                cancellationToken,
                mode);
            if (!response.TryGetProperty("type", out var type) ||
                type.GetString() != "exec-mode")
            {
                throw new InvalidOperationException(
                    "The SSH fixture returned an invalid exec-mode response.");
            }
        }

        public async Task SetCompletionDelayAsync(int milliseconds, CancellationToken cancellationToken)
        {
            var response = await SendControlAsync(
                "completion-delay",
                cancellationToken,
                milliseconds: milliseconds);
            if (!response.TryGetProperty("type", out var type) ||
                type.GetString() != "completion-delay")
            {
                throw new InvalidOperationException(
                    "The SSH fixture returned an invalid completion-delay response.");
            }
        }

        public async Task HoldDockerActionAsync(CancellationToken cancellationToken)
        {
            var response = await SendControlAsync(
                "hold-docker-action",
                cancellationToken);
            if (!response.TryGetProperty("type", out var type) ||
                type.GetString() != "docker-action-held")
            {
                throw new InvalidOperationException(
                    "The SSH fixture returned an invalid Docker hold response.");
            }
        }

        public async Task ReleaseDockerActionAsync(CancellationToken cancellationToken)
        {
            var response = await SendControlAsync(
                "release-docker-action",
                cancellationToken);
            if (!response.TryGetProperty("type", out var type) ||
                type.GetString() != "docker-action-released")
            {
                throw new InvalidOperationException(
                    "The SSH fixture returned an invalid Docker release response.");
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            var failures = new List<Exception>();
            try
            {
                _process.StandardInput.Close();
            }
            catch (Exception exception)
            {
                failures.Add(exception);
            }

            try
            {
                if (!_process.HasExited)
                {
                    _process.Kill(entireProcessTree: true);
                }
            }
            catch (Exception) when (IsProcessAlreadyExited(_process))
            {
            }
            catch (Exception exception)
            {
                failures.Add(exception);
            }

            try
            {
                await _process
                    .WaitForExitAsync(CancellationToken.None)
                    .WaitAsync(CleanupTimeout, CancellationToken.None);
            }
            catch (Exception exception)
            {
                failures.Add(exception);
            }

            try
            {
                await _standardErrorDrain.WaitAsync(CleanupTimeout, CancellationToken.None);
            }
            catch (Exception exception)
            {
                failures.Add(exception);
            }

            try
            {
                await _standardOutput
                    .ReadToEndAsync(CancellationToken.None)
                    .WaitAsync(CleanupTimeout, CancellationToken.None);
            }
            catch (Exception exception)
            {
                failures.Add(exception);
            }

            _standardOutput.Dispose();
            _controlLock.Dispose();
            _process.Dispose();
            if (failures.Count > 0)
            {
                throw new AggregateException(
                    "The SSH loopback fixture did not clean up completely.",
                    failures);
            }
        }

        private async Task<JsonElement> SendControlAsync(
            string command,
            CancellationToken cancellationToken,
            string? mode = null,
            int? milliseconds = null)
        {
            await _controlLock.WaitAsync(cancellationToken);
            try
            {
                var fields = new Dictionary<string, string>
                {
                    ["command"] = command
                };
                if (mode is not null)
                {
                    fields["mode"] = mode;
                }

                if (milliseconds is { } value)
                {
                    fields["milliseconds"] = value.ToString(System.Globalization.CultureInfo.InvariantCulture);
                }

                var payload = JsonSerializer.Serialize(fields);
                await _process.StandardInput.WriteLineAsync(payload);
                await _process.StandardInput.FlushAsync();
                var responseLine = await ReadLineWithTimeoutAsync(
                    _standardOutput,
                    ControlTimeout,
                    cancellationToken);
                if (string.IsNullOrWhiteSpace(responseLine))
                {
                    throw new InvalidOperationException(
                        "The SSH fixture closed its response stream.");
                }

                using var document = JsonDocument.Parse(responseLine);
                return document.RootElement.Clone();
            }
            finally
            {
                _controlLock.Release();
            }
        }

        private static async Task<string?> ReadLineWithTimeoutAsync(
            StreamReader reader,
            TimeSpan timeoutLimit,
            CancellationToken cancellationToken)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(timeoutLimit);
            try
            {
                return await reader.ReadLineAsync(timeout.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException("The SSH fixture did not respond in time.");
            }
        }

        private static async Task<List<Exception>> TerminateProcessAsync(
            Process process,
            StreamReader standardOutput,
            Task<string> standardErrorDrain)
        {
            var failures = new List<Exception>();
            try
            {
                process.StandardInput.Close();
            }
            catch (Exception exception)
            {
                failures.Add(exception);
            }

            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch (Exception) when (IsProcessAlreadyExited(process))
            {
            }
            catch (Exception exception)
            {
                failures.Add(exception);
            }

            try
            {
                await process
                    .WaitForExitAsync(CancellationToken.None)
                    .WaitAsync(CleanupTimeout, CancellationToken.None);
            }
            catch (Exception exception)
            {
                failures.Add(exception);
            }

            try
            {
                await standardErrorDrain.WaitAsync(CleanupTimeout, CancellationToken.None);
            }
            catch (Exception exception)
            {
                failures.Add(exception);
            }

            try
            {
                await standardOutput
                    .ReadToEndAsync(CancellationToken.None)
                    .WaitAsync(CleanupTimeout, CancellationToken.None);
            }
            catch (Exception exception)
            {
                failures.Add(exception);
            }

            standardOutput.Dispose();
            process.Dispose();
            return failures;
        }

        private static async Task<string> ReadBoundedStandardErrorAsync(
            Stream stream,
            CancellationToken cancellationToken)
        {
            using var captured = new MemoryStream(MaximumStandardErrorBytes);
            var buffer = new byte[4096];
            while (true)
            {
                var read = await stream.ReadAsync(buffer, cancellationToken);
                if (read == 0)
                {
                    break;
                }

                var remaining = MaximumStandardErrorBytes - (int)captured.Length;
                if (remaining > 0)
                {
                    captured.Write(buffer, 0, Math.Min(read, remaining));
                }
            }

            return Encoding.UTF8.GetString(captured.ToArray());
        }

        private static string FormatStandardError(Task<string> standardError)
        {
            if (!standardError.IsCompletedSuccessfully ||
                string.IsNullOrWhiteSpace(standardError.Result))
            {
                return "No fixture stderr was captured.";
            }

            return "Fixture stderr: " + standardError.Result.Trim();
        }

        private static bool IsProcessAlreadyExited(Process process)
        {
            try
            {
                return process.HasExited;
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        }

        private static string FindRepositoryRoot()
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory is not null)
            {
                if (File.Exists(Path.Combine(directory.FullName, "NestDeck.slnx")))
                {
                    return directory.FullName;
                }

                directory = directory.Parent;
            }

            throw new InvalidOperationException(
                "The repository root containing NestDeck.slnx could not be found.");
        }
    }
}
