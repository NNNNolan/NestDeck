using NestDeck.Core.Files;
using NestDeck.Sftp;

namespace NestDeck.Sftp.Tests;

[TestClass]
public sealed class LocalFileSystemTests
{
    private readonly LocalFileSystem _fileSystem = new();

    [TestMethod]
    public void PathStyle_MatchesTheHostPlatform()
    {
        var expected = Path.DirectorySeparatorChar == '\\'
            ? FilePathStyle.Windows
            : FilePathStyle.Posix;

        Assert.AreEqual(expected, _fileSystem.PathStyle);
    }

    [TestMethod]
    public async Task ListAsync_ReturnsNativeMetadataAndDistinguishesDirectoryAndFile()
    {
        using var temporary = new TemporaryDirectory();
        var directory = temporary.CreateDirectory("config.d");
        var file = temporary.CreateFile("README.md", [1, 2, 3, 4]);

        var entries = await _fileSystem.ListAsync(temporary.Path, CancellationToken.None);

        Assert.AreEqual(2, entries.Count);
        var directoryEntry = AssertSingle(entries, "config.d");
        var fileEntry = AssertSingle(entries, "README.md");
        Assert.AreEqual(FileEntryKind.Directory, directoryEntry.Kind);
        Assert.AreEqual(FileEntryKind.File, fileEntry.Kind);
        Assert.AreEqual(Path.GetFullPath(directory), directoryEntry.Path);
        Assert.AreEqual(Path.GetFullPath(file), fileEntry.Path);
        Assert.AreEqual(0, directoryEntry.Size);
        Assert.AreEqual(4, fileEntry.Size);
        Assert.IsNotNull(directoryEntry.LastWriteTimeUtc);
        Assert.IsNotNull(fileEntry.LastWriteTimeUtc);
        Assert.IsNull(directoryEntry.UnixMode);
        Assert.IsNull(fileEntry.UnixMode);
        Assert.AreEqual(TimeSpan.Zero, fileEntry.LastWriteTimeUtc.Value.Offset);
    }

    [TestMethod]
    public async Task ListAsync_ReturnsAnEmptyListForAnEmptyDirectory()
    {
        using var temporary = new TemporaryDirectory();

        var entries = await _fileSystem.ListAsync(temporary.Path, CancellationToken.None);

        Assert.AreEqual(0, entries.Count);
    }

    [TestMethod]
    public async Task GetParentAsync_ReturnsTheParentEntryAndStopsAtTheRoot()
    {
        using var temporary = new TemporaryDirectory();
        var child = temporary.CreateDirectory("child");
        var rootParent = Path.GetPathRoot(temporary.Path)
            ?? throw new InvalidOperationException("The temporary path has no root.");

        var childEntry = await _fileSystem.GetEntryAsync(child, CancellationToken.None);
        var parentEntry = await _fileSystem.GetParentAsync(child, CancellationToken.None);
        var aboveRoot = await _fileSystem.GetParentAsync(rootParent, CancellationToken.None);

        Assert.IsNotNull(childEntry);
        Assert.AreEqual(FileEntryKind.Directory, childEntry.Kind);
        Assert.IsNotNull(parentEntry);
        Assert.AreEqual(FileEntryKind.Directory, parentEntry.Kind);
        Assert.AreEqual(Path.GetFullPath(temporary.Path), parentEntry.Path);
        Assert.IsNull(aboveRoot);
    }

    [TestMethod]
    public async Task GetEntryAsync_ReturnsNullOnlyWhenNothingExists()
    {
        using var temporary = new TemporaryDirectory();
        var missing = Path.Combine(temporary.Path, "missing");

        var entry = await _fileSystem.GetEntryAsync(missing, CancellationToken.None);

        Assert.IsNull(entry);
    }

    [TestMethod]
    public async Task InvalidMissingAndEmptyPathsHaveDistinctSemantics()
    {
        using var temporary = new TemporaryDirectory();
        var empty = temporary.CreateDirectory("empty");
        var file = temporary.CreateFile("file.txt", []);
        var missing = Path.Combine(temporary.Path, "missing");

        await Assert.ThrowsExactlyAsync<ArgumentException>(
            () => _fileSystem.ListAsync("relative", CancellationToken.None).AsTask());
        await Assert.ThrowsExactlyAsync<ArgumentException>(
            () => _fileSystem.ListAsync(" ", CancellationToken.None).AsTask());

        var missingException = await Assert.ThrowsExactlyAsync<RemoteFileException>(
            () => _fileSystem.ListAsync(missing, CancellationToken.None).AsTask());
        Assert.AreEqual(RemoteFileError.NotFound, missingException.Error);

        var fileException = await Assert.ThrowsExactlyAsync<RemoteFileException>(
            () => _fileSystem.ListAsync(file, CancellationToken.None).AsTask());
        Assert.AreEqual(RemoteFileError.Unsupported, fileException.Error);

        var entries = await _fileSystem.ListAsync(empty, CancellationToken.None);
        Assert.AreEqual(0, entries.Count);
    }

    [TestMethod]
    public void MapException_DistinguishesPermissionDeniedFromMissingPaths()
    {
        var denied = LocalFileSystem.MapException(
            "list",
            "synthetic",
            new UnauthorizedAccessException());
        var missing = LocalFileSystem.MapException(
            "list",
            "synthetic",
            new DirectoryNotFoundException());

        Assert.AreEqual(RemoteFileError.PermissionDenied, denied.Error);
        Assert.AreEqual(RemoteFileError.NotFound, missing.Error);
    }

    [TestMethod]
    public async Task ListAsync_PreservesCancellation()
    {
        using var temporary = new TemporaryDirectory();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var exception = await Assert.ThrowsExactlyAsync<OperationCanceledException>(
            () => _fileSystem.ListAsync(temporary.Path, cancellation.Token).AsTask());

        Assert.AreEqual(cancellation.Token, exception.CancellationToken);
    }

    [TestMethod]
    public async Task ListAsync_ReportsLinksWithoutFollowingThem()
    {
        using var temporary = new TemporaryDirectory();
        var targetDirectory = temporary.CreateDirectory("target");
        var targetFile = temporary.CreateFile("target.txt", [1, 2, 3, 4, 5]);
        var fileLink = Path.Combine(temporary.Path, "file-link.zip");
        var directoryLink = Path.Combine(temporary.Path, "directory-link");
        var brokenLink = Path.Combine(temporary.Path, "broken-link");
        if (!TemporaryDirectory.TryCreateFileLink(
                fileLink,
                targetFile) ||
            !TemporaryDirectory.TryCreateDirectoryLink(
                directoryLink,
                targetDirectory) ||
            !TemporaryDirectory.TryCreateFileLink(
                brokenLink,
                Path.Combine(temporary.Path, "missing")))
        {
            Assert.Inconclusive("This environment cannot create symbolic links without elevation.");
        }

        var entries = await _fileSystem.ListAsync(temporary.Path, CancellationToken.None);

        foreach (var name in new[] { "file-link.zip", "directory-link", "broken-link" })
        {
            var entry = AssertSingle(entries, name);
            Assert.AreEqual(FileEntryKind.SymbolicLink, entry.Kind);
            Assert.AreEqual(0, entry.Size);
            Assert.IsNull(entry.LastWriteTimeUtc);
        }

        var targetEntry = AssertSingle(entries, "target");
        Assert.AreEqual(FileEntryKind.Directory, targetEntry.Kind);

        var brokenEntry = await _fileSystem.GetEntryAsync(brokenLink, CancellationToken.None);
        Assert.IsNotNull(brokenEntry);
        Assert.AreEqual(FileEntryKind.SymbolicLink, brokenEntry.Kind);

        var listLinkException = await Assert.ThrowsExactlyAsync<RemoteFileException>(
            () => _fileSystem.ListAsync(directoryLink, CancellationToken.None).AsTask());
        Assert.AreEqual(RemoteFileError.Unsupported, listLinkException.Error);
    }

    private static FileEntry AssertSingle(
        IReadOnlyList<FileEntry> entries,
        string name) =>
        entries.Single(entry => string.Equals(
            entry.Name,
            name,
            StringComparison.OrdinalIgnoreCase));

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

        public static bool TryCreateDirectoryLink(string linkPath, string targetPath)
        {
            try
            {
                Directory.CreateSymbolicLink(linkPath, targetPath);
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
