using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.Core.Files;
using NestDeck.Transfers;

namespace NestDeck.Transfers.Tests;

[TestClass]
public sealed class FileCopierTests
{
    private readonly FileCopier _copier = new();

    [TestMethod]
    public async Task CopyAsync_CopiesInBothDirections()
    {
        var first = CreateStorage();
        var second = CreateStorage();
        first.AddDirectory("/source");
        second.AddDirectory("/incoming");
        first.AddFile("/source/item.bin", [1, 2, 3, 4]);

        var firstResult = await _copier.CopyAsync(
            new FileCopyRequest(first, "/source/item.bin", second, "/incoming", "item.bin"),
            cancellationToken: CancellationToken.None);

        Assert.AreEqual("/incoming/item.bin", firstResult.DestinationPath);
        Assert.AreEqual(4, firstResult.BytesCopied);
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3, 4 }, second.Files["/incoming/item.bin"]);

        first.AddDirectory("/outgoing");
        var secondResult = await _copier.CopyAsync(
            new FileCopyRequest(second, "/incoming/item.bin", first, "/outgoing", "item.bin"),
            cancellationToken: CancellationToken.None);

        Assert.AreEqual("/outgoing/item.bin", secondResult.DestinationPath);
        Assert.AreEqual(4, secondResult.BytesCopied);
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3, 4 }, first.Files["/outgoing/item.bin"]);
    }

    [TestMethod]
    public async Task CopyAsync_PublishesAnEmptyFileAndReportsZero()
    {
        var source = CreateStorage();
        var destination = CreateStorage();
        source.AddDirectory("/source");
        destination.AddDirectory("/incoming");
        source.AddFile("/source/empty.txt", []);
        var progress = new InlineProgress<long>();

        var result = await _copier.CopyAsync(
            new FileCopyRequest(source, "/source/empty.txt", destination, "/incoming", "empty.txt"),
            progress,
            CancellationToken.None);

        Assert.AreEqual(0, result.BytesCopied);
        CollectionAssert.AreEqual(Array.Empty<byte>(), destination.Files["/incoming/empty.txt"]);
        CollectionAssert.AreEqual(new long[] { 0 }, progress.Values);
    }

    [TestMethod]
    public async Task CopyAsync_DoesNotOverwriteAFileThatAppearsDuringPublish()
    {
        var source = CreateStorage();
        var destination = CreateStorage();
        source.AddDirectory("/source");
        destination.AddDirectory("/incoming");
        source.AddFile("/source/item.bin", [1, 2, 3]);
        destination.TargetAppearsAtPublish = true;

        var exception = await Assert.ThrowsExactlyAsync<FileCopyException>(
            async () => await _copier.CopyAsync(
                new FileCopyRequest(source, "/source/item.bin", destination, "/incoming", "item.bin"),
                cancellationToken: CancellationToken.None));

        Assert.AreEqual(FileCopyFailure.Conflict, exception.Failure);
        CollectionAssert.AreEqual(new byte[] { 9, 9 }, destination.Files["/incoming/item.bin"]);
        Assert.AreEqual(1, destination.Renames.Count);
        Assert.AreEqual(FilePublishMode.FailIfExists, destination.Renames[0].Mode);
        Assert.IsFalse(destination.CreatedPaths.Any(destination.Files.ContainsKey));
    }

    [TestMethod]
    public async Task CopyAsync_CancelRemovesStagingAndLeavesTheTargetUntouched()
    {
        var source = CreateStorage();
        var destination = CreateStorage();
        source.AddDirectory("/source");
        destination.AddDirectory("/incoming");
        source.AddFile("/source/item.bin", [1, 2, 3, 4, 5, 6, 7, 8, 9, 10]);
        source.OpenReadStreamFactory = _ => new BlockingReadStream(
            [1, 2, 3, 4, 5, 6, 7, 8, 9, 10],
            4);
        destination.AddFile("/incoming/item.bin", [7, 7]);
        var progressObserved = new TaskCompletionSource<long>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var progress = new InlineProgress<long>(
            value =>
            {
                if (value > 0)
                {
                    progressObserved.TrySetResult(value);
                }
            });
        using var cancellation = new CancellationTokenSource();
        var copyTask = _copier.CopyAsync(
                new FileCopyRequest(source, "/source/item.bin", destination, "/incoming", "item.bin"),
                progress,
                cancellation.Token)
            .AsTask();

        await progressObserved.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();

        var exception = await Assert.ThrowsAsync<OperationCanceledException>(async () => await copyTask);
        Assert.AreEqual(cancellation.Token, exception.CancellationToken);
        CollectionAssert.AreEqual(new byte[] { 7, 7 }, destination.Files["/incoming/item.bin"]);
        Assert.IsTrue(destination.Files.Keys.Single() == "/incoming/item.bin");
        Assert.AreEqual(1, destination.DeletedPaths.Count);
    }

    [TestMethod]
    public async Task CopyAsync_RemovesStagingWhenCanceledBeforePublish()
    {
        var source = CreateStorage();
        var destination = CreateStorage();
        source.AddDirectory("/source");
        destination.AddDirectory("/incoming");
        source.AddFile("/source/item.bin", [1, 2, 3]);
        using var cancellation = new CancellationTokenSource();
        destination.EntryRead = path =>
        {
            if (path == "/incoming/item.bin")
            {
                cancellation.Cancel();
            }
        };

        var exception = await Assert.ThrowsExactlyAsync<OperationCanceledException>(
            async () => await _copier.CopyAsync(
                new FileCopyRequest(source, "/source/item.bin", destination, "/incoming", "item.bin"),
                cancellationToken: cancellation.Token));

        Assert.AreEqual(cancellation.Token, exception.CancellationToken);
        Assert.AreEqual(0, destination.Renames.Count);
        Assert.AreEqual(1, destination.DeletedPaths.Count);
        Assert.IsFalse(destination.Files.ContainsKey("/incoming/item.bin"));
    }

    [TestMethod]
    public async Task CopyAsync_LeavesStagingWhenPublishResultIsUnknown()
    {
        var source = CreateStorage();
        var destination = CreateStorage();
        source.AddDirectory("/source");
        destination.AddDirectory("/incoming");
        source.AddFile("/source/item.bin", [1, 2, 3]);
        destination.PublishException = new IOException("The connection was lost.");

        var exception = await Assert.ThrowsExactlyAsync<FileCopyException>(
            async () => await _copier.CopyAsync(
                new FileCopyRequest(source, "/source/item.bin", destination, "/incoming", "item.bin"),
                cancellationToken: CancellationToken.None));

        Assert.AreEqual(FileCopyFailure.PublishUnconfirmed, exception.Failure);
        Assert.AreEqual("/incoming/item.bin", exception.DestinationPath);
        Assert.IsNotNull(exception.StagingPath);
        Assert.IsTrue(destination.Files.ContainsKey(exception.StagingPath!));
        Assert.IsFalse(destination.Files.ContainsKey("/incoming/item.bin"));
        Assert.AreEqual(1, destination.Renames.Count);
        Assert.AreEqual(0, destination.DeletedPaths.Count);
    }

    [TestMethod]
    public async Task CopyAsync_CleansStagingAndExposesAnUnsupportedPublish()
    {
        var source = CreateStorage();
        var destination = CreateStorage();
        source.AddDirectory("/source");
        destination.AddDirectory("/incoming");
        source.AddFile("/source/item.bin", [1, 2, 3]);
        destination.PublishException =
            new RemoteFileException(RemoteFileError.Unsupported, "The publish mode is unsupported.");

        var exception = await Assert.ThrowsExactlyAsync<RemoteFileException>(
            async () => await _copier.CopyAsync(
                new FileCopyRequest(source, "/source/item.bin", destination, "/incoming", "item.bin"),
                cancellationToken: CancellationToken.None));

        Assert.AreEqual(RemoteFileError.Unsupported, exception.Error);
        Assert.IsFalse(destination.Files.ContainsKey("/incoming/item.bin"));
        Assert.AreEqual(1, destination.CreatedPaths.Count);
        Assert.AreEqual(1, destination.Renames.Count);
        Assert.AreEqual(1, destination.DeletedPaths.Count);
        Assert.AreEqual(0, destination.Files.Count);
    }

    [TestMethod]
    public async Task CopyAsync_DoesNotReportStagingWhenThePublishedFileCannotBeVerified()
    {
        var source = CreateStorage();
        var destination = CreateStorage();
        source.AddDirectory("/source");
        destination.AddDirectory("/incoming");
        source.AddFile("/source/item.bin", [1, 2, 3]);
        var targetLookups = 0;
        destination.EntryRead = path =>
        {
            if (path == "/incoming/item.bin" && ++targetLookups == 2)
            {
                throw new IOException("The connection was lost.");
            }
        };

        var exception = await Assert.ThrowsExactlyAsync<FileCopyException>(
            async () => await _copier.CopyAsync(
                new FileCopyRequest(source, "/source/item.bin", destination, "/incoming", "item.bin"),
                cancellationToken: CancellationToken.None));

        Assert.AreEqual(FileCopyFailure.PublishVerificationFailed, exception.Failure);
        Assert.AreEqual("/incoming/item.bin", exception.DestinationPath);
        Assert.IsNull(exception.StagingPath);
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, destination.Files["/incoming/item.bin"]);
        Assert.AreEqual(1, destination.Renames.Count);
        Assert.AreEqual(0, destination.DeletedPaths.Count);
    }

    [TestMethod]
    public async Task CopyAsync_RejectsASourceThatChangesDuringTheCopy()
    {
        var source = CreateStorage();
        var destination = CreateStorage();
        source.AddDirectory("/source");
        destination.AddDirectory("/incoming");
        source.AddFile("/source/item.bin", [1, 2, 3, 4]);
        var lookups = 0;
        source.GetEntryOverride = path =>
        {
            lookups++;
            return new FileEntry(
                path,
                "item.bin",
                FileEntryKind.File,
                lookups == 1 ? 4 : 3,
                new DateTimeOffset(2026, 12, 6, 1, 2, 3, TimeSpan.Zero));
        };

        var exception = await Assert.ThrowsExactlyAsync<FileCopyException>(
            async () => await _copier.CopyAsync(
                new FileCopyRequest(source, "/source/item.bin", destination, "/incoming", "item.bin"),
                cancellationToken: CancellationToken.None));

        Assert.AreEqual(FileCopyFailure.SourceChanged, exception.Failure);
        Assert.IsFalse(destination.Files.ContainsKey("/incoming/item.bin"));
        Assert.AreEqual(1, destination.DeletedPaths.Count);
    }

    [TestMethod]
    public async Task CopyAsync_RejectsASourceWithoutModificationTime()
    {
        var source = CreateStorage();
        var destination = CreateStorage();
        source.AddDirectory("/source");
        destination.AddDirectory("/incoming");
        source.GetEntryOverride = path =>
            new FileEntry(path, "item.bin", FileEntryKind.File, 4, null);

        var exception = await Assert.ThrowsExactlyAsync<FileCopyException>(
            async () => await _copier.CopyAsync(
                new FileCopyRequest(source, "/source/item.bin", destination, "/incoming", "item.bin"),
                cancellationToken: CancellationToken.None));

        Assert.AreEqual(FileCopyFailure.SourceMetadataUnavailable, exception.Failure);
        Assert.AreEqual(0, destination.CreatedPaths.Count);
    }

    [TestMethod]
    public async Task CopyAsync_RejectsASourceThatDoesNotMatchTheSelectedVersion()
    {
        var source = CreateStorage();
        var destination = CreateStorage();
        source.AddDirectory("/source");
        destination.AddDirectory("/incoming");
        var selected = new DateTimeOffset(2026, 12, 6, 1, 2, 3, TimeSpan.Zero);
        source.GetEntryOverride = path =>
            new FileEntry(path, "item.bin", FileEntryKind.File, 3, selected);

        var exception = await Assert.ThrowsExactlyAsync<FileCopyException>(
            async () => await _copier.CopyAsync(
                new FileCopyRequest(
                    source,
                    "/source/item.bin",
                    destination,
                    "/incoming",
                    "item.bin",
                    selected.AddSeconds(1)),
                cancellationToken: CancellationToken.None));

        Assert.AreEqual(FileCopyFailure.SourceChanged, exception.Failure);
        Assert.AreEqual(0, destination.CreatedPaths.Count);
    }

    [TestMethod]
    public async Task CopyAsync_RejectsASelectedSourceSizeWithTheMatchingMtime()
    {
        var source = CreateStorage();
        var destination = CreateStorage();
        source.AddDirectory("/source");
        destination.AddDirectory("/incoming");
        var selected = new DateTimeOffset(2026, 12, 6, 1, 2, 3, TimeSpan.Zero);
        source.GetEntryOverride = path =>
            new FileEntry(path, "item.bin", FileEntryKind.File, 4, selected);

        var exception = await Assert.ThrowsExactlyAsync<FileCopyException>(
            async () => await _copier.CopyAsync(
                new FileCopyRequest(
                    source,
                    "/source/item.bin",
                    destination,
                    "/incoming",
                    "item.bin",
                    selected,
                    SourceSize: 3),
                cancellationToken: CancellationToken.None));

        Assert.AreEqual(FileCopyFailure.SourceChanged, exception.Failure);
        Assert.AreEqual(0, destination.CreatedPaths.Count);
        Assert.AreEqual(0, destination.Renames.Count);
        Assert.IsFalse(destination.Files.ContainsKey("/incoming/item.bin"));
    }

    [TestMethod]
    public async Task CopyAsync_RejectsAStagedFileWithTheWrongActualSize()
    {
        var source = CreateStorage();
        var destination = CreateStorage();
        source.AddDirectory("/source");
        destination.AddDirectory("/incoming");
        source.AddFile("/source/item.bin", [1, 2, 3, 4]);
        destination.CommitTransform = contents => contents[..^1];

        var exception = await Assert.ThrowsExactlyAsync<FileCopyException>(
            async () => await _copier.CopyAsync(
                new FileCopyRequest(source, "/source/item.bin", destination, "/incoming", "item.bin"),
                cancellationToken: CancellationToken.None));

        Assert.AreEqual(FileCopyFailure.StagingVerificationFailed, exception.Failure);
        Assert.IsFalse(destination.Files.ContainsKey("/incoming/item.bin"));
        Assert.AreEqual(1, destination.DeletedPaths.Count);
    }

    [TestMethod]
    public async Task CopyAsync_DoesNotDeleteWhenCreateNewFails()
    {
        var source = CreateStorage();
        var destination = CreateStorage();
        source.AddDirectory("/source");
        destination.AddDirectory("/incoming");
        source.AddFile("/source/item.bin", [1, 2, 3]);
        destination.CreateNewException =
            new RemoteFileException(RemoteFileError.PermissionDenied, "Create was denied.");

        await Assert.ThrowsExactlyAsync<RemoteFileException>(
            async () => await _copier.CopyAsync(
                new FileCopyRequest(source, "/source/item.bin", destination, "/incoming", "item.bin"),
                cancellationToken: CancellationToken.None));

        Assert.AreEqual(0, destination.DeletedPaths.Count);
        Assert.IsFalse(destination.Files.ContainsKey("/incoming/item.bin"));
    }

    [TestMethod]
    public async Task CopyAsync_ReportsCleanupFailureWithoutHidingThePublishConflict()
    {
        var source = CreateStorage();
        var destination = CreateStorage();
        source.AddDirectory("/source");
        destination.AddDirectory("/incoming");
        source.AddFile("/source/item.bin", [1, 2, 3]);
        destination.TargetAppearsAtPublish = true;
        destination.DeleteException =
            new RemoteFileException(RemoteFileError.Io, "The staging file could not be removed.");

        var exception = await Assert.ThrowsExactlyAsync<FileCopyException>(
            async () => await _copier.CopyAsync(
                new FileCopyRequest(source, "/source/item.bin", destination, "/incoming", "item.bin"),
                cancellationToken: CancellationToken.None));

        Assert.AreEqual(FileCopyFailure.CleanupFailed, exception.Failure);
        Assert.IsNotNull(exception.StagingPath);
        Assert.IsInstanceOfType<AggregateException>(exception.InnerException);
        Assert.IsTrue(destination.Files.ContainsKey(exception.StagingPath!));
        CollectionAssert.AreEqual(new byte[] { 9, 9 }, destination.Files["/incoming/item.bin"]);
        Assert.AreEqual(1, destination.DeletedPaths.Count);
    }

    [TestMethod]
    public async Task CopyAsync_RejectsMissingOrInvalidEndpoints()
    {
        var emptySource = CreateStorage();
        var source = CreateStorage();
        var destination = CreateStorage();
        source.AddDirectory("/source");
        source.AddFile("/source/item.bin", [1]);

        var missingSource = await Assert.ThrowsExactlyAsync<FileCopyException>(
            async () => await _copier.CopyAsync(
                new FileCopyRequest(emptySource, "/source/item.bin", destination, "/incoming", "item.bin"),
                cancellationToken: CancellationToken.None));
        destination.AddDirectory("/incoming");
        var missingDestination = await Assert.ThrowsExactlyAsync<FileCopyException>(
            async () => await _copier.CopyAsync(
                new FileCopyRequest(source, "/source/item.bin", destination, "/missing", "item.bin"),
                cancellationToken: CancellationToken.None));
        destination.AddFile("/not-a-directory", [1]);
        var invalidDestination = await Assert.ThrowsExactlyAsync<FileCopyException>(
            async () => await _copier.CopyAsync(
                new FileCopyRequest(source, "/source/item.bin", destination, "/not-a-directory", "item.bin"),
                cancellationToken: CancellationToken.None));

        Assert.AreEqual(FileCopyFailure.SourceMissing, missingSource.Failure);
        Assert.AreEqual(FileCopyFailure.DestinationMissing, missingDestination.Failure);
        Assert.AreEqual(FileCopyFailure.DestinationNotDirectory, invalidDestination.Failure);
        Assert.AreEqual(0, destination.CreatedPaths.Count);
    }

    [TestMethod]
    public async Task CopyAsync_RejectsUnsafeDestinationNames()
    {
        var source = CreateStorage();
        var destination = CreateStorage();
        source.AddDirectory("/source");
        destination.AddDirectory("/incoming");
        source.AddFile("/source/item.bin", [1]);

        await Assert.ThrowsExactlyAsync<ArgumentException>(
            async () => await _copier.CopyAsync(
                new FileCopyRequest(source, "/source/item.bin", destination, "/incoming", "../escape"),
                cancellationToken: CancellationToken.None));
        await Assert.ThrowsExactlyAsync<ArgumentException>(
            async () => await _copier.CopyAsync(
                new FileCopyRequest(source, "/source/item.bin", destination, "relative", "item.bin"),
                cancellationToken: CancellationToken.None));

        var windowsDestination = CreateStorage(FilePathStyle.Windows);
        windowsDestination.AddDirectory(@"C:\incoming");
        foreach (var fileName in new[]
                 {
                     "CON",
                     "COM¹.txt",
                     "COM²",
                     "COM³.txt",
                     "LPT¹",
                     "LPT².txt",
                     "LPT³",
                 })
        {
            await Assert.ThrowsExactlyAsync<ArgumentException>(
                async () => await _copier.CopyAsync(
                    new FileCopyRequest(
                        source,
                        "/source/item.bin",
                        windowsDestination,
                        @"C:\incoming",
                        fileName),
                    cancellationToken: CancellationToken.None));
        }

        await Assert.ThrowsExactlyAsync<ArgumentException>(
            async () => await _copier.CopyAsync(
                new FileCopyRequest(source, "/source/item.bin", windowsDestination, @"C:\incoming", "item."),
                cancellationToken: CancellationToken.None));

        Assert.AreEqual(0, windowsDestination.CreatedPaths.Count);
    }

    [TestMethod]
    public async Task CopyAsync_RejectsRelativeTraversalAndNonFileSourcePaths()
    {
        var source = CreateStorage();
        var destination = CreateStorage();
        source.AddDirectory("/source");
        destination.AddDirectory("/incoming");
        source.AddFile("/source/item.bin", [1]);

        foreach (var sourcePath in new[]
                 {
                     "source/item.bin",
                     "/source/../source/item.bin",
                     "/",
                     "/source/",
                 })
        {
            await Assert.ThrowsExactlyAsync<ArgumentException>(
                async () => await _copier.CopyAsync(
                    new FileCopyRequest(source, sourcePath, destination, "/incoming", "item.bin"),
                    cancellationToken: CancellationToken.None));
        }

        Assert.AreEqual(0, destination.CreatedPaths.Count);
    }

    [TestMethod]
    public async Task CopyAsync_RejectsWindowsDeviceAndBareUncSourcePaths()
    {
        var source = CreateStorage(FilePathStyle.Windows);
        var destination = CreateStorage();
        destination.AddDirectory("/incoming");

        foreach (var sourcePath in new[]
                 {
                     @"\\server\share",
                     @"\\server",
                     @"\\?\C:\source\item.bin",
                     @"\\.\C:\source\item.bin",
                     @"C:\",
                     @"C:\source\..\item.bin",
                     @"C:\source\COM¹",
                 })
        {
            await Assert.ThrowsExactlyAsync<ArgumentException>(
                async () => await _copier.CopyAsync(
                    new FileCopyRequest(source, sourcePath, destination, "/incoming", "item.bin"),
                    cancellationToken: CancellationToken.None));
        }

        Assert.AreEqual(0, destination.CreatedPaths.Count);
    }

    [TestMethod]
    public async Task CopyAsync_AcceptsAUncDirectoryAndRejectsDeviceDirectories()
    {
        var source = CreateStorage();
        var destination = CreateStorage(FilePathStyle.Windows);
        source.AddDirectory("/source");
        source.AddFile("/source/item.bin", [1, 2]);
        destination.AddDirectory(@"\\server\share");

        var result = await _copier.CopyAsync(
            new FileCopyRequest(source, "/source/item.bin", destination, @"\\server\share", "item.bin"),
            cancellationToken: CancellationToken.None);

        Assert.AreEqual(@"\\server\share\item.bin", result.DestinationPath);
        CollectionAssert.AreEqual(new byte[] { 1, 2 }, destination.Files[result.DestinationPath]);

        foreach (var directory in new[]
                 {
                     @"\\?\C:\incoming",
                     @"\\.\C:\incoming",
                 })
        {
            await Assert.ThrowsExactlyAsync<ArgumentException>(
                async () => await _copier.CopyAsync(
                    new FileCopyRequest(source, "/source/item.bin", destination, directory, "item.bin"),
                    cancellationToken: CancellationToken.None));
        }
    }

    private static MemoryStorage CreateStorage(FilePathStyle pathStyle = FilePathStyle.Posix) =>
        new(pathStyle);

    private sealed class InlineProgress<T>(Action<T>? report = null) : IProgress<T>
    {
        public List<T> Values { get; } = [];

        public void Report(T value)
        {
            Values.Add(value);
            report?.Invoke(value);
        }
    }

    private sealed class MemoryStorage(FilePathStyle pathStyle) : IFileStorage
    {
        private static readonly DateTimeOffset Timestamp =
            new(2026, 12, 6, 1, 2, 3, TimeSpan.Zero);

        private readonly Dictionary<string, byte[]> _files = new(StringComparer.Ordinal);
        private readonly HashSet<string> _directories = new(StringComparer.Ordinal);

        public string DisplayName => "memory";

        public FilePathStyle PathStyle { get; } = pathStyle;

        public bool TargetAppearsAtPublish { get; set; }

        public Exception? PublishException { get; set; }

        public Exception? CreateNewException { get; set; }

        public Exception? DeleteException { get; set; }

        public Func<string, Stream>? OpenReadStreamFactory { get; set; }

        public Func<string, FileEntry?>? GetEntryOverride { get; set; }

        public Func<byte[], byte[]>? CommitTransform { get; set; }

        public Action<string>? EntryRead { get; set; }

        public IReadOnlyDictionary<string, byte[]> Files => _files;

        public List<(string SourcePath, string DestinationPath, FilePublishMode Mode)> Renames { get; } = [];

        public List<string> CreatedPaths { get; } = [];

        public List<string> DeletedPaths { get; } = [];

        public void AddDirectory(string path) => _directories.Add(path);

        public void AddFile(string path, byte[] contents) => _files[path] = contents;

        public ValueTask<IReadOnlyList<FileEntry>> ListAsync(
            string path,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new NotSupportedException();
        }

        public ValueTask<FileEntry?> GetEntryAsync(
            string path,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            FileEntry? entry;
            if (GetEntryOverride is not null)
            {
                entry = GetEntryOverride(path);
            }
            else if (_files.TryGetValue(path, out var contents))
            {
                entry = new FileEntry(path, GetName(path), FileEntryKind.File, contents.Length, Timestamp);
            }
            else
            {
                entry = _directories.Contains(path)
                    ? new FileEntry(path, GetName(path), FileEntryKind.Directory, 0, Timestamp)
                    : null;
            }

            EntryRead?.Invoke(path);
            return ValueTask.FromResult(entry);
        }

        public ValueTask<Stream> OpenReadAsync(string path, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (OpenReadStreamFactory is not null)
            {
                return ValueTask.FromResult(OpenReadStreamFactory(path));
            }

            return _files.TryGetValue(path, out var contents)
                ? ValueTask.FromResult<Stream>(new MemoryStream(contents, writable: false))
                : throw new RemoteFileException(RemoteFileError.NotFound, "Missing file.");
        }

        public ValueTask EnsureDirectoryAsync(
            string path,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_files.ContainsKey(path))
            {
                throw new RemoteFileException(RemoteFileError.Conflict, "Path already exists.");
            }

            _directories.Add(path);
            return ValueTask.CompletedTask;
        }

        public ValueTask<Stream> CreateNewAsync(string path, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (CreateNewException is not null)
            {
                throw CreateNewException;
            }

            if (_files.ContainsKey(path) || _directories.Contains(path))
            {
                throw new RemoteFileException(RemoteFileError.Conflict, "Path already exists.");
            }

            _files[path] = [];
            CreatedPaths.Add(path);
            return ValueTask.FromResult<Stream>(new StorageWriteStream(this, path));
        }

        public ValueTask RenameAsync(
            string sourcePath,
            string destinationPath,
            FilePublishMode mode,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Renames.Add((sourcePath, destinationPath, mode));
            if (PublishException is not null)
            {
                throw PublishException;
            }

            if (TargetAppearsAtPublish && !_files.ContainsKey(destinationPath))
            {
                _files[destinationPath] = [9, 9];
            }

            if (_files.ContainsKey(destinationPath) || _directories.Contains(destinationPath))
            {
                if (mode == FilePublishMode.FailIfExists)
                {
                    throw new RemoteFileException(RemoteFileError.Conflict, "Destination exists.");
                }
            }

            if (!_files.Remove(sourcePath, out var contents))
            {
                throw new RemoteFileException(RemoteFileError.NotFound, "Staging file is missing.");
            }

            _files[destinationPath] = contents;
            return ValueTask.CompletedTask;
        }

        public ValueTask DeleteFileAsync(string path, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            DeletedPaths.Add(path);
            if (DeleteException is not null)
            {
                throw DeleteException;
            }

            if (!_files.Remove(path))
            {
                throw new RemoteFileException(RemoteFileError.NotFound, "File is missing.");
            }

            return ValueTask.CompletedTask;
        }

        private string GetName(string path) =>
            path == "/" ? path : FilePathRules.GetFileName(path, PathStyle);

        private sealed class StorageWriteStream(MemoryStorage storage, string path) : MemoryStream
        {
            private bool _committed;

            protected override void Dispose(bool disposing)
            {
                if (disposing && !_committed)
                {
                    _committed = true;
                    var committed = ToArray();
                    storage._files[path] = storage.CommitTransform?.Invoke(committed) ?? committed;
                }

                base.Dispose(disposing);
            }

            public override ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class BlockingReadStream(byte[] contents, int firstChunkSize) : Stream
    {
        private int _position;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => contents.Length;

        public override long Position
        {
            get => _position;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_position > 0)
            {
                return 0;
            }

            var read = Math.Min(Math.Min(firstChunkSize, count), contents.Length);
            contents.AsSpan(0, read).CopyTo(buffer.AsSpan(offset, read));
            _position += read;
            return read;
        }

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            if (_position == 0)
            {
                var read = Math.Min(Math.Min(firstChunkSize, buffer.Length), contents.Length);
                contents.AsMemory(0, read).CopyTo(buffer);
                _position += read;
                return read;
            }

            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
