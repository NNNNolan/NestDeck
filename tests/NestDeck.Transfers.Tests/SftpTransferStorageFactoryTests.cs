using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.Core.Connections;
using NestDeck.Core.Files;
using NestDeck.Core.Hosts;
using NestDeck.Core.Security;
using NestDeck.Services.Transfers;
using NestDeck.Transfers;

namespace NestDeck.Transfers.Tests;

[TestClass]
public sealed class SftpTransferStorageFactoryTests
{
    [TestMethod]
    public async Task OpenSourceAsync_WrapsFileStorageAndDisposesTheSession()
    {
        var session = new FileStorageSession();
        var factory = new SftpTransferStorageFactory(new FakeConnectionFactory(session));

        var lease = await factory.OpenSourceAsync(
            CreateHost(),
            new NoopInteraction(),
            CancellationToken.None);

        Assert.AreSame(session, lease.Storage);
        await lease.DisposeAsync();
        Assert.IsTrue(session.IsDisposed);
    }

    [TestMethod]
    public async Task OpenSourceAsync_RejectsAndDisposesADirectoryOnlySession()
    {
        var session = new DirectoryOnlySession();
        var factory = new SftpTransferStorageFactory(new FakeConnectionFactory(session));

        var exception = await Assert.ThrowsExactlyAsync<RemoteFileException>(
            async () => await factory.OpenSourceAsync(
                CreateHost(),
                new NoopInteraction(),
                CancellationToken.None));

        Assert.AreEqual(RemoteFileError.Unsupported, exception.Error);
        Assert.IsTrue(session.IsDisposed);
    }

    private static HostProfile CreateHost() =>
        new()
        {
            Id = Guid.Parse("22222222-2222-2222-2222-222222222222"),
            Name = "sftp-host",
            Address = "127.0.0.1",
            Port = 22,
            Username = "operator",
            Protocol = ConnectionProtocol.Ssh,
        };

    private sealed class FakeConnectionFactory(ISftpDirectorySession session)
        : ISftpConnectionFactory
    {
        public ValueTask<ISftpDirectorySession> ConnectSftpAsync(
            HostProfile host,
            ISshConnectionInteraction interaction,
            CancellationToken cancellationToken) =>
            ValueTask.FromResult(session);
    }

    private sealed class NoopInteraction : ISshConnectionInteraction
    {
        public ValueTask<HostKeyDecision> ApproveAsync(
            HostKeyChallenge challenge,
            CancellationToken cancellationToken) =>
            ValueTask.FromResult(HostKeyDecision.Reject);

        public ValueTask<SecretMaterial?> RequestCredentialAsync(
            SshCredentialRequest request,
            CancellationToken token) =>
            ValueTask.FromResult<SecretMaterial?>(null);
    }

    private class BaseSession : ISftpDirectorySession
    {
        private int _disposed;

        public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

        public bool IsConnected => !IsDisposed;

        public string WorkingDirectory => "/home/operator";

        public ValueTask<IReadOnlyList<FileEntry>> ListAsync(
            string path,
            CancellationToken cancellationToken) =>
            ValueTask.FromResult<IReadOnlyList<FileEntry>>([]);

        public ValueTask DisposeAsync()
        {
            Interlocked.Exchange(ref _disposed, 1);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class DirectoryOnlySession : BaseSession
    {
    }

    private sealed class FileStorageSession : BaseSession, IFileStorage
    {
        public string DisplayName => "test";

        public FilePathStyle PathStyle => FilePathStyle.Posix;

        public ValueTask<FileEntry?> GetEntryAsync(
            string path,
            CancellationToken cancellationToken) =>
            ValueTask.FromResult<FileEntry?>(null);

        public ValueTask<Stream> OpenReadAsync(
            string path,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public ValueTask EnsureDirectoryAsync(
            string path,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public ValueTask<Stream> CreateNewAsync(
            string path,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public ValueTask RenameAsync(
            string sourcePath,
            string destinationPath,
            FilePublishMode mode,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public ValueTask DeleteFileAsync(
            string path,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
