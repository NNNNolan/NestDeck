using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.Core.Files;
using NestDeck.Sftp;
using NestDeck.Transfers;

namespace NestDeck.Transfers.Tests;

[TestClass]
public sealed class LocalFileStorageTests
{
    private readonly FileCopier _copier = new();
    private readonly LocalFileStorage _storage = new();

    [TestMethod]
    public async Task RenameAsync_FailIfExistsLeavesBothFilesUnchanged()
    {
        RequireWindowsPublish();
        using var temporary = new TemporaryDirectory();
        var source = temporary.CreateFile("source.part", [1, 2, 3]);
        var target = temporary.CreateFile("target.bin", [9, 9]);

        var exception = await Assert.ThrowsExactlyAsync<RemoteFileException>(
            () => _storage
                .RenameAsync(source, target, FilePublishMode.FailIfExists, CancellationToken.None)
                .AsTask());

        Assert.AreEqual(RemoteFileError.Conflict, exception.Error);
        CollectionAssert.AreEqual(new byte[] { 9, 9 }, File.ReadAllBytes(target));
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, File.ReadAllBytes(source));
    }

    [TestMethod]
    public async Task RenameAsync_RejectsReplaceWithoutTouchingEitherFile()
    {
        RequireWindowsPublish();
        using var temporary = new TemporaryDirectory();
        var source = temporary.CreateFile("source.part", [1, 2, 3]);
        var target = temporary.CreateFile("target.bin", [9, 9]);

        var exception = await Assert.ThrowsExactlyAsync<RemoteFileException>(
            () => _storage
                .RenameAsync(source, target, FilePublishMode.Replace, CancellationToken.None)
                .AsTask());

        Assert.AreEqual(RemoteFileError.Unsupported, exception.Error);
        CollectionAssert.AreEqual(new byte[] { 9, 9 }, File.ReadAllBytes(target));
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, File.ReadAllBytes(source));
    }

    [TestMethod]
    public async Task CreateNewAsync_DoesNotTruncateAnExistingFile()
    {
        RequireWindowsPublish();
        using var temporary = new TemporaryDirectory();
        var path = temporary.CreateFile("existing.bin", [4, 5, 6]);

        var exception = await Assert.ThrowsExactlyAsync<RemoteFileException>(
            () => _storage.CreateNewAsync(path, CancellationToken.None).AsTask());

        Assert.AreEqual(RemoteFileError.Conflict, exception.Error);
        CollectionAssert.AreEqual(new byte[] { 4, 5, 6 }, File.ReadAllBytes(path));
    }

    [TestMethod]
    public async Task EnsureDirectoryAsync_CreatesAndThenReusesAPlainDirectory()
    {
        using var temporary = new TemporaryDirectory();
        var path = System.IO.Path.Combine(temporary.Path, "upload", "empty");

        await _storage.EnsureDirectoryAsync(path, CancellationToken.None);
        await _storage.EnsureDirectoryAsync(path, CancellationToken.None);

        Assert.IsTrue(Directory.Exists(path));
        Assert.AreEqual(0, Directory.GetFileSystemEntries(path).Length);
    }

    [TestMethod]
    public async Task EnsureDirectoryAsync_DoesNotReplaceAnExistingFile()
    {
        using var temporary = new TemporaryDirectory();
        var path = temporary.CreateFile("existing.txt", [4, 5, 6]);

        var exception = await Assert.ThrowsExactlyAsync<RemoteFileException>(
            () => _storage.EnsureDirectoryAsync(path, CancellationToken.None).AsTask());

        Assert.AreEqual(RemoteFileError.Conflict, exception.Error);
        CollectionAssert.AreEqual(new byte[] { 4, 5, 6 }, File.ReadAllBytes(path));
    }

    [TestMethod]
    public async Task OpenReadAsync_RequiresTheSupportedLocalTransferPlatform()
    {
        using var temporary = new TemporaryDirectory();
        var path = temporary.CreateFile("source.bin", [1, 2, 3]);

        if (!OperatingSystem.IsWindows())
        {
            var exception = await Assert.ThrowsExactlyAsync<RemoteFileException>(
                () => _storage.OpenReadAsync(path, CancellationToken.None).AsTask());
            Assert.AreEqual(RemoteFileError.Unsupported, exception.Error);
            return;
        }

        await using var stream = await _storage.OpenReadAsync(path, CancellationToken.None);
        using var contents = new MemoryStream();
        await stream.CopyToAsync(contents);

        CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, contents.ToArray());
    }

    [TestMethod]
    public async Task GetEntryAsync_ReportsALeafLinkAsSymbolicLink()
    {
        using var temporary = new TemporaryDirectory();
        var target = temporary.CreateFile("target.txt", [1, 2, 3]);
        var link = System.IO.Path.Combine(temporary.Path, "link.zip");
        if (!TemporaryDirectory.TryCreateFileLink(link, target))
        {
            Assert.Inconclusive("This environment cannot create symbolic links without elevation.");
        }

        var entry = await _storage.GetEntryAsync(link, CancellationToken.None);

        Assert.IsNotNull(entry);
        Assert.AreEqual(FileEntryKind.SymbolicLink, entry.Kind);
        Assert.AreEqual(0, entry.Size);
        Assert.IsNull(entry.LastWriteTimeUtc);

        var exception = await Assert.ThrowsExactlyAsync<FileCopyException>(
            async () => await _copier.CopyAsync(
                new FileCopyRequest(_storage, link, _storage, temporary.Path, "copied.zip"),
                cancellationToken: CancellationToken.None));
        Assert.AreEqual(FileCopyFailure.SourceNotFile, exception.Failure);
        Assert.IsFalse(File.Exists(System.IO.Path.Combine(temporary.Path, "copied.zip")));
    }

    [TestMethod]
    public async Task CopyAsync_PublishesCompleteLocalFileWithoutLeavingStaging()
    {
        RequireWindowsPublish();
        using var temporary = new TemporaryDirectory();
        var sourceDirectory = temporary.CreateDirectory("source");
        var destinationDirectory = temporary.CreateDirectory("incoming");
        var sourcePath = System.IO.Path.Combine(sourceDirectory, "item.bin");
        File.WriteAllBytes(sourcePath, [1, 2, 3, 4, 5]);

        var result = await _copier.CopyAsync(
            new FileCopyRequest(
                _storage,
                sourcePath,
                _storage,
                destinationDirectory,
                "item.bin"),
            cancellationToken: CancellationToken.None);

        var expectedDestination = System.IO.Path.Combine(destinationDirectory, "item.bin");
        Assert.AreEqual(expectedDestination, result.DestinationPath);
        Assert.AreEqual(5, result.BytesCopied);
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3, 4, 5 }, File.ReadAllBytes(expectedDestination));
        Assert.AreEqual(0, Directory.GetFiles(destinationDirectory, ".remote-*.part").Length);
    }

    [TestMethod]
    public async Task RenameAsync_RejectsAStagingFileFromAnotherDirectory()
    {
        RequireWindowsPublish();
        using var temporary = new TemporaryDirectory();
        var sourceDirectory = temporary.CreateDirectory("source");
        var destinationDirectory = temporary.CreateDirectory("destination");
        var source = System.IO.Path.Combine(sourceDirectory, "source.part");
        var target = System.IO.Path.Combine(destinationDirectory, "target.bin");
        File.WriteAllBytes(source, [1, 2, 3]);

        var exception = await Assert.ThrowsExactlyAsync<RemoteFileException>(
            () => _storage
                .RenameAsync(source, target, FilePublishMode.FailIfExists, CancellationToken.None)
                .AsTask());

        Assert.AreEqual(RemoteFileError.Unsupported, exception.Error);
        Assert.IsTrue(File.Exists(source));
        Assert.IsFalse(File.Exists(target));
    }

    [TestMethod]
    public async Task CopyAsync_RealPublishRejectsATargetThatAppearsBeforeMove()
    {
        RequireWindowsPublish();
        using var temporary = new TemporaryDirectory();
        var sourceDirectory = temporary.CreateDirectory("source");
        var destinationDirectory = temporary.CreateDirectory("destination");
        var sourcePath = System.IO.Path.Combine(sourceDirectory, "item.bin");
        var targetPath = System.IO.Path.Combine(destinationDirectory, "item.bin");
        File.WriteAllBytes(sourcePath, [1, 2, 3]);
        var racingDestination = new RacingDestinationStorage(
            _storage,
            targetPath,
            [9, 9]);

        var exception = await Assert.ThrowsExactlyAsync<FileCopyException>(
            async () => await _copier.CopyAsync(
                new FileCopyRequest(
                    _storage,
                    sourcePath,
                    racingDestination,
                    destinationDirectory,
                    "item.bin"),
                cancellationToken: CancellationToken.None));

        Assert.AreEqual(FileCopyFailure.Conflict, exception.Failure);
        CollectionAssert.AreEqual(new byte[] { 9, 9 }, File.ReadAllBytes(targetPath));
        Assert.AreEqual(0, Directory.GetFiles(destinationDirectory, ".remote-*.part").Length);
    }

    [TestMethod]
    public async Task CopyAsync_LeavesAnExistingLocalTargetUntouched()
    {
        using var temporary = new TemporaryDirectory();
        var sourceDirectory = temporary.CreateDirectory("source");
        var destinationDirectory = temporary.CreateDirectory("incoming");
        var sourcePath = System.IO.Path.Combine(sourceDirectory, "item.bin");
        var targetPath = System.IO.Path.Combine(destinationDirectory, "item.bin");
        File.WriteAllBytes(sourcePath, [1, 2, 3]);
        File.WriteAllBytes(targetPath, [9, 9]);

        var exception = await Assert.ThrowsExactlyAsync<FileCopyException>(
            async () => await _copier.CopyAsync(
                new FileCopyRequest(
                    _storage,
                    sourcePath,
                    _storage,
                    destinationDirectory,
                    "item.bin"),
                cancellationToken: CancellationToken.None));

        Assert.AreEqual(FileCopyFailure.Conflict, exception.Failure);
        CollectionAssert.AreEqual(new byte[] { 9, 9 }, File.ReadAllBytes(targetPath));
        Assert.AreEqual(0, Directory.GetFiles(destinationDirectory, ".remote-*.part").Length);
    }

    [TestMethod]
    public async Task DeleteFileAsync_ReportsAMissingFile()
    {
        using var temporary = new TemporaryDirectory();
        var missing = System.IO.Path.Combine(temporary.Path, "missing.part");

        var exception = await Assert.ThrowsExactlyAsync<RemoteFileException>(
            () => _storage.DeleteFileAsync(missing, CancellationToken.None).AsTask());

        Assert.AreEqual(RemoteFileError.NotFound, exception.Error);
    }

    private static void RequireWindowsPublish()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Local transfer publishing is verified only on Windows.");
        }
    }

    private sealed class RacingDestinationStorage(
        LocalFileStorage inner,
        string targetPath,
        byte[] sentinel) : IFileStorage
    {
        public string DisplayName => inner.DisplayName;

        public FilePathStyle PathStyle => inner.PathStyle;

        public ValueTask<IReadOnlyList<FileEntry>> ListAsync(
            string path,
            CancellationToken cancellationToken) =>
            inner.ListAsync(path, cancellationToken);

        public ValueTask<FileEntry?> GetEntryAsync(
            string path,
            CancellationToken cancellationToken) =>
            inner.GetEntryAsync(path, cancellationToken);

        public ValueTask<Stream> OpenReadAsync(
            string path,
            CancellationToken cancellationToken) =>
            inner.OpenReadAsync(path, cancellationToken);

        public ValueTask EnsureDirectoryAsync(
            string path,
            CancellationToken cancellationToken) =>
            inner.EnsureDirectoryAsync(path, cancellationToken);

        public ValueTask<Stream> CreateNewAsync(
            string path,
            CancellationToken cancellationToken) =>
            inner.CreateNewAsync(path, cancellationToken);

        public ValueTask RenameAsync(
            string sourcePath,
            string destinationPath,
            FilePublishMode mode,
            CancellationToken cancellationToken)
        {
            Assert.AreEqual(targetPath, destinationPath);
            File.WriteAllBytes(destinationPath, sentinel);
            return inner.RenameAsync(sourcePath, destinationPath, mode, cancellationToken);
        }

        public ValueTask DeleteFileAsync(
            string path,
            CancellationToken cancellationToken) =>
            inner.DeleteFileAsync(path, cancellationToken);
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public TemporaryDirectory()
        {
            Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                $"NestDeck.Transfers.Tests-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public string CreateDirectory(string name)
        {
            var path = System.IO.Path.Combine(Path, name);
            Directory.CreateDirectory(path);
            return path;
        }

        public string CreateFile(string name, byte[] contents)
        {
            var path = System.IO.Path.Combine(Path, name);
            File.WriteAllBytes(path, contents);
            return path;
        }

        public static bool TryCreateFileLink(string linkPath, string targetPath)
        {
            try
            {
                File.CreateSymbolicLink(linkPath, targetPath);
                return true;
            }
            catch (UnauthorizedAccessException)
            {
                return false;
            }
            catch (PlatformNotSupportedException)
            {
                return false;
            }
        }

        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
