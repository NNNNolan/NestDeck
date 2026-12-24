using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.Core.Files;
using NestDeck.Services.Transfers;
using NestDeck.Transfers;

namespace NestDeck.Services.Tests.Transfers;

[TestClass]
public sealed class RemoteFileBatchPlannerTests
{
    private static readonly DateTimeOffset Timestamp =
        new(2026, 12, 6, 2, 3, 4, TimeSpan.Zero);

    [TestMethod]
    public async Task PlanAsync_PreservesHierarchyEmptyDirectoriesAndSkipsLinks()
    {
        var storage = new FakeRemoteStorage();
        storage.AddDirectory("/source");
        storage.AddDirectory("/source/folder");
        storage.AddDirectory("/source/folder/empty");
        storage.AddDirectory("/source/folder/nested");
        storage.AddFile("/source/folder/nested/data.bin", [1, 2, 3]);
        storage.AddSymbolicLink("/source/folder/link");
        storage.AddOther("/source/folder/socket");
        var selected = storage.GetEntry("/source/folder");
        var planner = new RemoteFileBatchPlanner();

        var plan = await planner.PlanAsync(
            storage,
            "/source",
            [selected],
            CancellationToken.None);

        CollectionAssert.AreEqual(
            new[]
            {
                "folder",
                "folder/empty",
                "folder/nested",
                "folder/nested/data.bin",
            },
            plan.Entries.Select(static entry => entry.RelativePath).ToArray());
        CollectionAssert.AreEqual(
            new[] { "folder/link", "folder/socket" },
            plan.Skipped.Select(static entry => entry.RelativePath).ToArray());
        Assert.AreEqual(
            RemoteFileBatchSkipReason.SymbolicLink,
            plan.Skipped[0].Reason);
        Assert.AreEqual(
            RemoteFileBatchSkipReason.UnsupportedType,
            plan.Skipped[1].Reason);
        Assert.AreEqual(
            TransferEntryKind.Directory,
            plan.Entries[1].Kind);
        var file = plan.Entries.Single(
            static entry => entry.RelativePath == "folder/nested/data.bin");
        Assert.AreEqual(3, file.Size);
        Assert.AreEqual(Timestamp, file.LastWriteTimeUtc);
    }

    [TestMethod]
    public async Task PlanAsync_RejectsASelectedEntryChangedAfterCapture()
    {
        var storage = new FakeRemoteStorage();
        storage.AddDirectory("/source");
        storage.AddFile("/source/note.txt", [1, 2, 3]);
        var selected = storage.GetEntry("/source/note.txt");
        storage.AddFile("/source/note.txt", [1, 2, 3, 4]);
        var planner = new RemoteFileBatchPlanner();

        var exception = await Assert.ThrowsExactlyAsync<FileCopyException>(
            async () => await planner.PlanAsync(
                storage,
                "/source",
                [selected],
                CancellationToken.None));

        Assert.AreEqual(FileCopyFailure.SourceChanged, exception.Failure);
    }

    [TestMethod]
    public async Task PlanAsync_RejectsDuplicateAndOutOfScopeSelections()
    {
        var storage = new FakeRemoteStorage();
        storage.AddDirectory("/source");
        storage.AddFile("/source/note.txt", [1, 2, 3]);
        var selected = storage.GetEntry("/source/note.txt");
        var planner = new RemoteFileBatchPlanner();

        await Assert.ThrowsExactlyAsync<ArgumentException>(
            async () => await planner.PlanAsync(
                storage,
                "/source",
                [selected, selected],
                CancellationToken.None));
        await Assert.ThrowsExactlyAsync<ArgumentException>(
            async () => await planner.PlanAsync(
                storage,
                "/source",
                [selected with { Path = "/other/note.txt" }],
                CancellationToken.None));
    }

    [TestMethod]
    public async Task PlanAsync_RejectsAListingEntryWithAnUnexpectedPath()
    {
        var storage = new FakeRemoteStorage();
        storage.AddDirectory("/source");
        storage.AddDirectory("/source/folder");
        storage.SetListing(
            "/source/folder",
            [
                new FileEntry(
                    "/elsewhere/evil.txt",
                    "evil.txt",
                    FileEntryKind.File,
                    1,
                    Timestamp),
            ]);
        var planner = new RemoteFileBatchPlanner();

        var exception = await Assert.ThrowsExactlyAsync<RemoteFileException>(
            async () => await planner.PlanAsync(
                storage,
                "/source",
                [storage.GetEntry("/source/folder")],
                CancellationToken.None));

        Assert.AreEqual(RemoteFileError.Conflict, exception.Error);
    }

    [TestMethod]
    public async Task PlanAsync_DoesNotRecurseWhenADirectoryChangesToALink()
    {
        var storage = new FakeRemoteStorage();
        storage.AddDirectory("/source");
        storage.AddDirectory("/source/folder");
        storage.AfterList = path =>
        {
            if (path == "/source")
            {
                storage.AddSymbolicLink("/source/folder");
            }
        };
        var planner = new RemoteFileBatchPlanner();

        var exception = await Assert.ThrowsExactlyAsync<FileCopyException>(
            async () => await planner.PlanAsync(
                storage,
                "/source",
                [storage.GetEntry("/source/folder")],
                CancellationToken.None));

        Assert.AreEqual(FileCopyFailure.SourceChanged, exception.Failure);
    }

    [TestMethod]
    public async Task PlanAsync_ReportsAMissingSourceDirectoryExplicitly()
    {
        var storage = new FakeRemoteStorage();
        var planner = new RemoteFileBatchPlanner();

        var exception = await Assert.ThrowsExactlyAsync<FileCopyException>(
            async () => await planner.PlanAsync(
                storage,
                "/missing",
                [
                    new FileEntry(
                        "/missing/item",
                        "item",
                        FileEntryKind.File,
                        1,
                        Timestamp),
                ],
                CancellationToken.None));

        Assert.AreEqual(FileCopyFailure.SourceMissing, exception.Failure);
    }

    [TestMethod]
    public async Task PlanAsync_EnforcesEntryAndDepthLimits()
    {
        var storage = new FakeRemoteStorage();
        storage.AddDirectory("/source");
        var selected = Enumerable.Range(0, TransferBatchLimits.MaxEntries + 1)
            .Select(index => new FileEntry(
                $"/source/item{index:D5}",
                $"item{index:D5}",
                FileEntryKind.File,
                1,
                Timestamp))
            .ToArray();
        var planner = new RemoteFileBatchPlanner();

        var entriesError = await Assert.ThrowsExactlyAsync<TransferBatchLimitException>(
            async () => await planner.PlanAsync(
                storage,
                "/source",
                selected,
                CancellationToken.None));
        Assert.AreEqual(TransferBatchLimit.Entries, entriesError.Limit);

        var deepStorage = new FakeRemoteStorage();
        deepStorage.AddDirectory("/source");
        var relative = string.Empty;
        for (var depth = 1; depth <= TransferBatchLimits.MaxDepth + 2; depth++)
        {
            relative = relative.Length == 0
                ? $"level{depth}"
                : $"{relative}/level{depth}";
            deepStorage.AddDirectory("/source/" + relative);
        }

        var depthError = await Assert.ThrowsExactlyAsync<TransferBatchLimitException>(
            async () => await planner.PlanAsync(
                deepStorage,
                "/source",
                [deepStorage.GetEntry("/source/level1")],
                CancellationToken.None));
        Assert.AreEqual(TransferBatchLimit.Depth, depthError.Limit);
    }

    private sealed class FakeRemoteStorage : IFileStorage
    {
        private readonly Dictionary<string, FileEntry> _entries =
            new(StringComparer.Ordinal);
        private readonly Dictionary<string, byte[]> _files =
            new(StringComparer.Ordinal);
        private readonly Dictionary<string, IReadOnlyList<FileEntry>> _listings =
            new(StringComparer.Ordinal);

        public string DisplayName => "fake-remote";

        public FilePathStyle PathStyle => FilePathStyle.Posix;

        public Action<string>? AfterList { get; set; }

        public void AddDirectory(string path) =>
            _entries[path] = new FileEntry(
                path,
                FilePathRules.GetFileName(path, PathStyle),
                FileEntryKind.Directory,
                0,
                Timestamp);

        public void AddFile(string path, byte[] contents)
        {
            _files[path] = contents;
            _entries[path] = new FileEntry(
                path,
                FilePathRules.GetFileName(path, PathStyle),
                FileEntryKind.File,
                contents.Length,
                Timestamp);
        }

        public void AddSymbolicLink(string path) =>
            _entries[path] = new FileEntry(
                path,
                FilePathRules.GetFileName(path, PathStyle),
                FileEntryKind.SymbolicLink,
                0,
                null);

        public void AddOther(string path) =>
            _entries[path] = new FileEntry(
                path,
                FilePathRules.GetFileName(path, PathStyle),
                FileEntryKind.Other,
                0,
                null);

        public FileEntry GetEntry(string path) => _entries[path];

        public void SetListing(string path, IReadOnlyList<FileEntry> entries) =>
            _listings[path] = entries;

        public ValueTask<IReadOnlyList<FileEntry>> ListAsync(
            string path,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            IReadOnlyList<FileEntry> entries = _listings.TryGetValue(path, out var listed)
                ? listed
                : _entries.Values
                    .Where(entry =>
                        string.Equals(
                            FilePathRules.GetDirectoryName(
                                entry.Path,
                                FilePathStyle.Posix),
                            path,
                            StringComparison.Ordinal))
                    .ToArray();
            AfterList?.Invoke(path);
            return ValueTask.FromResult(entries);
        }

        public ValueTask<FileEntry?> GetEntryAsync(
            string path,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (path == "/")
            {
                return ValueTask.FromResult<FileEntry?>(
                    new FileEntry("/", "/", FileEntryKind.Directory, 0, Timestamp));
            }

            return ValueTask.FromResult(
                _entries.TryGetValue(path, out var entry) ? entry : null);
        }

        public ValueTask<Stream> OpenReadAsync(
            string path,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult<Stream>(
                new MemoryStream(_files[path], writable: false));
        }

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
