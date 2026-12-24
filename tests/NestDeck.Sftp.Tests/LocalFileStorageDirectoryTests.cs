using NestDeck.Core.Files;
using NestDeck.Sftp;

namespace NestDeck.Sftp.Tests;

[TestClass]
public sealed class LocalFileStorageDirectoryTests
{
    private readonly LocalFileStorage _storage = new();

    [TestMethod]
    public void Capabilities_ExposeDirectoriesButNotFabricatedPosixModes()
    {
        Assert.IsInstanceOfType<IFileDirectoryStorage>(_storage);
        Assert.IsFalse(_storage is IPosixPermissionStorage);
    }

    [TestMethod]
    public async Task RenameDirectoryAsync_MovesOnlyTheSelectedDirectory()
    {
        using var temporary = new TemporaryDirectory();
        var source = temporary.CreateDirectory("source");
        File.WriteAllBytes(
            Path.Combine(source, "item.txt"),
            [1, 2, 3]);
        var destination = Path.Combine(temporary.Path, "renamed");

        await _storage.RenameDirectoryAsync(
            source,
            destination,
            FilePublishMode.FailIfExists,
            CancellationToken.None);

        Assert.IsFalse(Directory.Exists(source));
        CollectionAssert.AreEqual(
            new byte[] { 1, 2, 3 },
            File.ReadAllBytes(Path.Combine(destination, "item.txt")));
    }

    [TestMethod]
    public async Task RenameDirectoryAsync_KeepsBothDirectoriesOnConflict()
    {
        using var temporary = new TemporaryDirectory();
        var source = temporary.CreateDirectory("source");
        var destination = temporary.CreateDirectory("existing");

        var exception = await Assert.ThrowsExactlyAsync<RemoteFileException>(
            () => _storage
                .RenameDirectoryAsync(
                    source,
                    destination,
                    FilePublishMode.FailIfExists,
                    CancellationToken.None)
                .AsTask());

        Assert.AreEqual(RemoteFileError.Conflict, exception.Error);
        Assert.IsTrue(Directory.Exists(source));
        Assert.IsTrue(Directory.Exists(destination));
    }

    [TestMethod]
    public async Task DeleteDirectoryAsync_DeletesOnlyAnEmptyDirectory()
    {
        using var temporary = new TemporaryDirectory();
        var empty = temporary.CreateDirectory("empty");
        var populated = temporary.CreateDirectory("populated");
        var item = Path.Combine(populated, "item.txt");
        File.WriteAllBytes(item, [1]);

        await _storage.DeleteDirectoryAsync(
            empty,
            CancellationToken.None);
        var exception = await Assert.ThrowsExactlyAsync<RemoteFileException>(
            () => _storage
                .DeleteDirectoryAsync(
                    populated,
                    CancellationToken.None)
                .AsTask());

        Assert.AreEqual(RemoteFileError.Io, exception.Error);
        Assert.IsFalse(Directory.Exists(empty));
        Assert.IsTrue(Directory.Exists(populated));
        CollectionAssert.AreEqual(
            new byte[] { 1 },
            File.ReadAllBytes(item));
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public TemporaryDirectory()
        {
            Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                $"NestDeck.Sftp.Tests-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public string CreateDirectory(string name)
        {
            var path = System.IO.Path.Combine(Path, name);
            Directory.CreateDirectory(path);
            return path;
        }

        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
