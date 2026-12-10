using Microsoft.VisualStudio.TestTools.UnitTesting;
using Remote.Rdp;
using Remote.Rdp.Native;
using Remote.Rdp.Tests.Fakes;

namespace Remote.Rdp.Tests;

[TestClass]
public sealed class RdpClipboardSaveTests
{
    private const ulong Generation = 7;

    [TestMethod]
    public async Task Save_RecreatesDirectoriesAndReadsKnownAndUnknownFiles()
    {
        using var directory = new TestDirectory();
        var fixture = CreateReadySession();
        try
        {
            var files = new RdpClipboardFileList(
                Generation,
                [
                    new RdpClipboardFile(0, "folder", true, false, 0),
                    new RdpClipboardFile(1, "folder\\known.bin", false, true, 5),
                    new RdpClipboardFile(2, "folder\\unknown.bin", false, false, 0),
                    new RdpClipboardFile(3, "empty", true, true, 0),
                    new RdpClipboardFile(4, "zero.bin", false, true, 0)
                ]);
            EmitFiles(fixture.Native, files);
            fixture.Native.RemoteFileResponder = request => request switch
            {
                { Kind: RdpNativeClipboardContentsKind.Size, ListIndex: 2 } =>
                    [Chunk(request, 5, ReadOnlyMemory<byte>.Empty)],
                {
                    Kind: RdpNativeClipboardContentsKind.Range,
                    ListIndex: 1,
                    Offset: 0
                } => [Chunk(request, 5, "known"u8.ToArray())],
                {
                    Kind: RdpNativeClipboardContentsKind.Range,
                    ListIndex: 2,
                    Offset: 0
                } => [Chunk(request, 5, "hello"u8.ToArray())],
                _ => []
            };

            var result = await fixture.Session.SaveClipboardFilesAsync(
                    files,
                    directory.Path)
                .WaitAsync(TimeSpan.FromSeconds(2));

            Assert.IsTrue(result.IsSuccess);
            Assert.AreEqual(5, result.Items.Count);
            Assert.IsTrue(result.Items.All(item =>
                item.State == RdpClipboardSaveItemState.Saved));
            Assert.IsTrue(Directory.Exists(
                Path.Combine(directory.Path, "folder")));
            Assert.IsTrue(Directory.Exists(
                Path.Combine(directory.Path, "empty")));
            CollectionAssert.AreEqual(
                "known"u8.ToArray(),
                File.ReadAllBytes(Path.Combine(
                    directory.Path,
                    "folder",
                    "known.bin")));
            CollectionAssert.AreEqual(
                "hello"u8.ToArray(),
                File.ReadAllBytes(Path.Combine(
                    directory.Path,
                    "folder",
                    "unknown.bin")));
            Assert.AreEqual(
                0,
                new FileInfo(Path.Combine(directory.Path, "zero.bin")).Length);
            CollectionAssert.AreEqual(
                new[]
                {
                    RdpNativeClipboardContentsKind.Range,
                    RdpNativeClipboardContentsKind.Size,
                    RdpNativeClipboardContentsKind.Range
                },
                fixture.Native.RemoteFileRequests
                    .Select(request => request.Kind)
                    .ToArray());
        }
        finally
        {
            await fixture.Session.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task Save_AppliesEachConflictPolicyWithoutPublishingPartialFiles()
    {
        using var directory = new TestDirectory();
        var fixture = CreateReadySession();
        try
        {
            var files = new RdpClipboardFileList(
                Generation,
                [new RdpClipboardFile(0, "same.txt", false, true, 4)]);
            EmitFiles(fixture.Native, files);
            fixture.Native.RemoteFileResponder = request =>
                [Chunk(request, 4, "new!"u8.ToArray())];

            var failDestination = CreateDestination(directory.Path, "fail");
            File.WriteAllText(Path.Combine(failDestination, "same.txt"), "old");
            var fail = await fixture.Session.SaveClipboardFilesAsync(
                    files,
                    failDestination,
                    new RdpClipboardSaveOptions
                    {
                        ConflictPolicy = RdpClipboardConflictPolicy.Fail
                    })
                .WaitAsync(TimeSpan.FromSeconds(2));
            Assert.AreEqual(RdpClipboardSaveState.Failed, fail.State);
            Assert.AreEqual(
                RdpClipboardSaveFailure.Conflict,
                fail.Items[0].Failure);
            Assert.AreEqual(
                "old",
                File.ReadAllText(Path.Combine(failDestination, "same.txt")));
            Assert.AreEqual(0, GetTemporaryFiles(failDestination).Length);

            var skipDestination = CreateDestination(directory.Path, "skip");
            File.WriteAllText(Path.Combine(skipDestination, "same.txt"), "old");
            var skip = await fixture.Session.SaveClipboardFilesAsync(
                    files,
                    skipDestination,
                    new RdpClipboardSaveOptions
                    {
                        ConflictPolicy = RdpClipboardConflictPolicy.Skip
                    })
                .WaitAsync(TimeSpan.FromSeconds(2));
            Assert.AreEqual(RdpClipboardSaveState.Completed, skip.State);
            Assert.AreEqual(
                RdpClipboardSaveItemState.Skipped,
                skip.Items[0].State);
            Assert.AreEqual(
                "old",
                File.ReadAllText(Path.Combine(skipDestination, "same.txt")));

            var renameDestination = CreateDestination(directory.Path, "rename");
            File.WriteAllText(Path.Combine(renameDestination, "same.txt"), "old");
            var rename = await fixture.Session.SaveClipboardFilesAsync(
                    files,
                    renameDestination,
                    new RdpClipboardSaveOptions
                    {
                        ConflictPolicy = RdpClipboardConflictPolicy.Rename
                    })
                .WaitAsync(TimeSpan.FromSeconds(2));
            Assert.AreEqual(RdpClipboardSaveState.Completed, rename.State);
            Assert.AreEqual(
                "old",
                File.ReadAllText(Path.Combine(renameDestination, "same.txt")));
            Assert.AreEqual(
                "new!",
                File.ReadAllText(Path.Combine(
                    renameDestination,
                    "same (1).txt")));

            var replaceDestination = CreateDestination(
                directory.Path,
                "replace");
            File.WriteAllText(
                Path.Combine(replaceDestination, "same.txt"),
                "old");
            var replace = await fixture.Session.SaveClipboardFilesAsync(
                    files,
                    replaceDestination,
                    new RdpClipboardSaveOptions
                    {
                        ConflictPolicy = RdpClipboardConflictPolicy.Replace
                    })
                .WaitAsync(TimeSpan.FromSeconds(2));
            Assert.AreEqual(RdpClipboardSaveState.Completed, replace.State);
            Assert.AreEqual(
                "new!",
                File.ReadAllText(Path.Combine(
                    replaceDestination,
                    "same.txt")));
            Assert.AreEqual(0, GetTemporaryFiles(replaceDestination).Length);
        }
        finally
        {
            await fixture.Session.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task Save_CancellationKeepsCompletedFilesAndRemovesTheActiveTemporaryFile()
    {
        using var directory = new TestDirectory();
        var fixture = CreateReadySession();
        try
        {
            var files = new RdpClipboardFileList(
                Generation,
                [
                    new RdpClipboardFile(0, "one.bin", false, true, 3),
                    new RdpClipboardFile(1, "two.bin", false, true, 3)
                ]);
            EmitFiles(fixture.Native, files);
            var secondRequested = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            fixture.Native.RemoteFileResponder = request =>
            {
                if (request.ListIndex == 0)
                {
                    return [Chunk(request, 3, "one"u8.ToArray())];
                }

                secondRequested.TrySetResult();
                return [];
            };
            using var cancellation = new CancellationTokenSource();

            var save = fixture.Session.SaveClipboardFilesAsync(
                files,
                directory.Path,
                cancellationToken: cancellation.Token);
            await secondRequested.Task.WaitAsync(TimeSpan.FromSeconds(1));
            cancellation.Cancel();
            var result = await save.WaitAsync(TimeSpan.FromSeconds(2));

            Assert.AreEqual(RdpClipboardSaveState.Canceled, result.State);
            Assert.AreEqual(
                RdpClipboardSaveItemState.Saved,
                result.Items[0].State);
            Assert.AreEqual(
                RdpClipboardSaveItemState.Canceled,
                result.Items[1].State);
            CollectionAssert.AreEqual(
                "one"u8.ToArray(),
                File.ReadAllBytes(Path.Combine(directory.Path, "one.bin")));
            Assert.IsFalse(File.Exists(Path.Combine(directory.Path, "two.bin")));
            Assert.AreEqual(0, GetTemporaryFiles(directory.Path).Length);
        }
        finally
        {
            await fixture.Session.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task Save_FailedNewFormatCancelsTheCapturedGeneration()
    {
        using var directory = new TestDirectory();
        var fixture = CreateReadySession();
        try
        {
            var files = new RdpClipboardFileList(
                Generation,
                [new RdpClipboardFile(0, "pending.bin", false, false, 0)]);
            EmitFiles(fixture.Native, files);
            var requested = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            fixture.Native.RemoteFileResponder = _ =>
            {
                requested.TrySetResult();
                return [];
            };

            var save = fixture.Session.SaveClipboardFilesAsync(
                files,
                directory.Path);
            await requested.Task.WaitAsync(TimeSpan.FromSeconds(1));
            fixture.Native.EmitClipboardText(
                string.Empty,
                generation: Generation + 1,
                status: (int)RdpNativeStatus.ClipboardFormatUnavailable);
            var result = await save.WaitAsync(TimeSpan.FromSeconds(2));

            Assert.AreEqual(RdpClipboardSaveState.Failed, result.State);
            Assert.AreEqual(
                RdpClipboardSaveFailure.StaleGeneration,
                result.Failure);
            Assert.AreEqual(Generation + 1, fixture.Session.ClipboardGeneration);
            Assert.IsNull(fixture.Session.ClipboardFiles);
            Assert.IsFalse(File.Exists(Path.Combine(
                directory.Path,
                "pending.bin")));
            Assert.AreEqual(0, GetTemporaryFiles(directory.Path).Length);
        }
        finally
        {
            await fixture.Session.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task Save_TimesOutAndCleansTheStagingFile()
    {
        using var directory = new TestDirectory();
        var fixture = CreateReadySession();
        try
        {
            var files = new RdpClipboardFileList(
                Generation,
                [new RdpClipboardFile(0, "timeout.bin", false, true, 4)]);
            EmitFiles(fixture.Native, files);
            fixture.Native.RemoteFileResponder = _ => [];

            var result = await fixture.Session.SaveClipboardFilesAsync(
                    files,
                    directory.Path,
                    new RdpClipboardSaveOptions
                    {
                        RequestTimeout = TimeSpan.FromMilliseconds(50)
                    })
                .WaitAsync(TimeSpan.FromSeconds(2));

            Assert.AreEqual(RdpClipboardSaveState.Failed, result.State);
            Assert.AreEqual(
                RdpClipboardSaveFailure.Timeout,
                result.Items[0].Failure);
            Assert.IsFalse(File.Exists(Path.Combine(
                directory.Path,
                "timeout.bin")));
            Assert.AreEqual(0, GetTemporaryFiles(directory.Path).Length);
        }
        finally
        {
            await fixture.Session.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task Save_IgnoresChunksForOtherStreamsAndGenerations()
    {
        using var directory = new TestDirectory();
        var fixture = CreateReadySession();
        try
        {
            var files = new RdpClipboardFileList(
                Generation,
                [new RdpClipboardFile(0, "value.bin", false, true, 5)]);
            EmitFiles(fixture.Native, files);
            fixture.Native.RemoteFileResponder = request =>
            [
                new RdpNativeClipboardRemoteFileChunk(
                    (int)RdpNativeStatus.Ok,
                    Generation + 1,
                    request.StreamId,
                    request.ListIndex,
                    request.Offset,
                    request.Length,
                    "wrong"u8.ToArray()),
                new RdpNativeClipboardRemoteFileChunk(
                    (int)RdpNativeStatus.Ok,
                    request.Generation,
                    request.StreamId + 1,
                    request.ListIndex,
                    request.Offset,
                    request.Length,
                    "wrong"u8.ToArray()),
                Chunk(request, request.Length, "value"u8.ToArray())
            ];

            var result = await fixture.Session.SaveClipboardFilesAsync(
                    files,
                    directory.Path)
                .WaitAsync(TimeSpan.FromSeconds(2));

            Assert.IsTrue(result.IsSuccess);
            CollectionAssert.AreEqual(
                "value"u8.ToArray(),
                File.ReadAllBytes(Path.Combine(
                    directory.Path,
                    "value.bin")));
        }
        finally
        {
            await fixture.Session.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task Save_MapsRemoteFailuresWithoutPublishingTheFile()
    {
        using var directory = new TestDirectory();
        var fixture = CreateReadySession();
        try
        {
            var files = new RdpClipboardFileList(
                Generation,
                [new RdpClipboardFile(0, "rejected.bin", false, true, 4)]);
            EmitFiles(fixture.Native, files);
            var cases = new[]
            {
                (
                    NativeStatus: RdpNativeStatus.ClipboardRemoteRejected,
                    Failure: RdpClipboardSaveFailure.RemoteRejected),
                (
                    NativeStatus: RdpNativeStatus.ClipboardFormatUnavailable,
                    Failure: RdpClipboardSaveFailure.FormatUnavailable),
                (
                    NativeStatus: RdpNativeStatus.NotConnected,
                    Failure: RdpClipboardSaveFailure.Unavailable)
            };

            foreach (var item in cases)
            {
                var destination = CreateDestination(
                    directory.Path,
                    item.Failure.ToString());
                fixture.Native.RemoteFileResponder = request =>
                [
                    new RdpNativeClipboardRemoteFileChunk(
                        (int)item.NativeStatus,
                        request.Generation,
                        request.StreamId,
                        request.ListIndex,
                        request.Offset,
                        request.Length,
                        ReadOnlyMemory<byte>.Empty)
                ];

                var result = await fixture.Session.SaveClipboardFilesAsync(
                        files,
                        destination)
                    .WaitAsync(TimeSpan.FromSeconds(2));

                Assert.AreEqual(
                    RdpClipboardSaveState.Failed,
                    result.State,
                    item.NativeStatus.ToString());
                Assert.AreEqual(
                    item.Failure,
                    result.Items[0].Failure,
                    item.NativeStatus.ToString());
                Assert.IsFalse(File.Exists(Path.Combine(
                    destination,
                    "rejected.bin")));
                Assert.AreEqual(0, GetTemporaryFiles(destination).Length);
            }
        }
        finally
        {
            await fixture.Session.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task Save_RejectsAnInvalidChunkWithoutPublishingTheFile()
    {
        using var directory = new TestDirectory();
        var fixture = CreateReadySession();
        try
        {
            var files = new RdpClipboardFileList(
                Generation,
                [new RdpClipboardFile(0, "invalid.bin", false, true, 4)]);
            EmitFiles(fixture.Native, files);
            fixture.Native.RemoteFileResponder = request =>
            [
                new RdpNativeClipboardRemoteFileChunk(
                    (int)RdpNativeStatus.Ok,
                    request.Generation,
                    request.StreamId,
                    request.ListIndex,
                    request.Offset + 1,
                    request.Length,
                    "bad!"u8.ToArray())
            ];

            var result = await fixture.Session.SaveClipboardFilesAsync(
                    files,
                    directory.Path)
                .WaitAsync(TimeSpan.FromSeconds(2));

            Assert.AreEqual(RdpClipboardSaveState.Failed, result.State);
            Assert.AreEqual(
                RdpClipboardSaveFailure.FormatUnavailable,
                result.Items[0].Failure);
            Assert.IsFalse(File.Exists(Path.Combine(
                directory.Path,
                "invalid.bin")));
            Assert.AreEqual(0, GetTemporaryFiles(directory.Path).Length);
        }
        finally
        {
            await fixture.Session.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task Save_ReportsBusyForAConcurrentOperation()
    {
        using var directory = new TestDirectory();
        var fixture = CreateReadySession();
        try
        {
            var files = new RdpClipboardFileList(
                Generation,
                [new RdpClipboardFile(0, "pending.bin", false, true, 4)]);
            EmitFiles(fixture.Native, files);
            fixture.Native.RemoteFileResponder = _ => [];
            using var cancellation = new CancellationTokenSource();

            var first = fixture.Session.SaveClipboardFilesAsync(
                files,
                directory.Path,
                cancellationToken: cancellation.Token);
            var second = await fixture.Session.SaveClipboardFilesAsync(
                files,
                directory.Path);

            Assert.AreEqual(RdpClipboardSaveState.Failed, second.State);
            Assert.AreEqual(RdpClipboardSaveFailure.Busy, second.Failure);
            Assert.AreEqual(0, second.Items.Count);

            cancellation.Cancel();
            await first.WaitAsync(TimeSpan.FromSeconds(2));
        }
        finally
        {
            await fixture.Session.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task Save_DisconnectCancelsTheActiveOperation()
    {
        using var directory = new TestDirectory();
        var fixture = CreateReadySession();
        try
        {
            var files = new RdpClipboardFileList(
                Generation,
                [new RdpClipboardFile(0, "pending.bin", false, true, 4)]);
            EmitFiles(fixture.Native, files);
            var requested = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            fixture.Native.RemoteFileResponder = _ =>
            {
                requested.TrySetResult();
                return [];
            };

            var save = fixture.Session.SaveClipboardFilesAsync(
                files,
                directory.Path);
            await requested.Task.WaitAsync(TimeSpan.FromSeconds(1));
            fixture.Native.EmitClipboardState(RdpNativeClipboardState.Disconnected);
            var result = await save.WaitAsync(TimeSpan.FromSeconds(2));

            Assert.AreEqual(RdpClipboardSaveState.Failed, result.State);
            Assert.AreEqual(
                RdpClipboardSaveFailure.Unavailable,
                result.Items[0].Failure);
            Assert.IsFalse(File.Exists(Path.Combine(
                directory.Path,
                "pending.bin")));
            Assert.AreEqual(0, GetTemporaryFiles(directory.Path).Length);
        }
        finally
        {
            await fixture.Session.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task Save_UnknownSizeAboveTheLimitIsRejectedBeforeCreatingAFile()
    {
        using var directory = new TestDirectory();
        var fixture = CreateReadySession();
        try
        {
            var files = new RdpClipboardFileList(
                Generation,
                [new RdpClipboardFile(0, "large.bin", false, false, 0)]);
            EmitFiles(fixture.Native, files);
            fixture.Native.RemoteFileResponder = request =>
            [
                Chunk(
                    request,
                    RdpNativeConstants.MaxClipboardFileBytes,
                    ReadOnlyMemory<byte>.Empty)
            ];

            var result = await fixture.Session.SaveClipboardFilesAsync(
                    files,
                    directory.Path)
                .WaitAsync(TimeSpan.FromSeconds(2));

            Assert.AreEqual(RdpClipboardSaveState.Failed, result.State);
            Assert.AreEqual(
                RdpClipboardSaveFailure.FileTooLarge,
                result.Items[0].Failure);
            Assert.IsFalse(File.Exists(Path.Combine(
                directory.Path,
                "large.bin")));
            Assert.AreEqual(0, GetTemporaryFiles(directory.Path).Length);
        }
        finally
        {
            await fixture.Session.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task Save_RejectsKnownTotalAboveTheLimitBeforeStarting()
    {
        using var directory = new TestDirectory();
        var fixture = CreateReadySession();
        try
        {
            var files = new RdpClipboardFileList(
                Generation,
                [
                    new RdpClipboardFile(
                        0,
                        "large.bin",
                        false,
                        true,
                        RdpNativeConstants.MaxClipboardTotalBytes - 1),
                    new RdpClipboardFile(1, "tail.bin", false, true, 2)
                ]);
            EmitFiles(fixture.Native, files);
            fixture.Native.RemoteFileResponder = _ =>
                throw new AssertFailedException(
                    "An over-limit manifest must not issue a remote request.");

            var result = await fixture.Session.SaveClipboardFilesAsync(
                    files,
                    directory.Path)
                .WaitAsync(TimeSpan.FromSeconds(2));

            Assert.AreEqual(RdpClipboardSaveState.Failed, result.State);
            Assert.AreEqual(
                RdpClipboardSaveFailure.FileTooLarge,
                result.Failure);
            Assert.IsTrue(result.Items.All(item =>
                item.Failure == RdpClipboardSaveFailure.FileTooLarge));
            Assert.AreEqual(0, fixture.Native.RemoteFileRequests.Count);
            Assert.AreEqual(0, GetTemporaryFiles(directory.Path).Length);
        }
        finally
        {
            await fixture.Session.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task Save_AcceptsKnownTotalAtTheLimit()
    {
        using var directory = new TestDirectory();
        var fixture = CreateReadySession();
        try
        {
            var files = new RdpClipboardFileList(
                Generation,
                [
                    new RdpClipboardFile(0, "small.bin", false, true, 1),
                    new RdpClipboardFile(
                        1,
                        "large.bin",
                        false,
                        true,
                        RdpNativeConstants.MaxClipboardTotalBytes - 1)
                ]);
            EmitFiles(fixture.Native, files);
            File.WriteAllBytes(
                Path.Combine(directory.Path, "large.bin"),
                []);
            fixture.Native.RemoteFileResponder = request =>
                request is
                {
                    Kind: RdpNativeClipboardContentsKind.Range,
                    ListIndex: 0,
                    Offset: 0
                }
                    ? [Chunk(request, 1, "a"u8.ToArray())]
                    : [];

            var result = await fixture.Session.SaveClipboardFilesAsync(
                    files,
                    directory.Path,
                    new RdpClipboardSaveOptions
                    {
                        ConflictPolicy = RdpClipboardConflictPolicy.Skip
                    })
                .WaitAsync(TimeSpan.FromSeconds(2));

            Assert.AreEqual(RdpClipboardSaveState.Completed, result.State);
            Assert.AreEqual(
                RdpClipboardSaveItemState.Saved,
                result.Items[0].State);
            Assert.AreEqual(
                RdpClipboardSaveItemState.Skipped,
                result.Items[1].State);
            Assert.IsFalse(result.Items.Any(item =>
                item.Failure == RdpClipboardSaveFailure.FileTooLarge));
            Assert.IsFalse(fixture.Native.RemoteFileRequests.Any(request =>
                request.ListIndex == 1));
            Assert.AreEqual(0, GetTemporaryFiles(directory.Path).Length);
        }
        finally
        {
            await fixture.Session.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task Save_UnknownSizeAboveRemainingTotalIsRejectedBeforeRange()
    {
        using var directory = new TestDirectory();
        var fixture = CreateReadySession();
        try
        {
            var files = new RdpClipboardFileList(
                Generation,
                [
                    new RdpClipboardFile(0, "unknown.bin", false, false, 0),
                    new RdpClipboardFile(1, "known.bin", false, true, 2)
                ]);
            EmitFiles(fixture.Native, files);
            fixture.Native.RemoteFileResponder = request =>
                request is
                {
                    Kind: RdpNativeClipboardContentsKind.Size,
                    ListIndex: 0
                }
                    ? [
                        Chunk(
                            request,
                            RdpNativeConstants.MaxClipboardTotalBytes - 1,
                            ReadOnlyMemory<byte>.Empty)
                    ]
                    : [];

            var result = await fixture.Session.SaveClipboardFilesAsync(
                    files,
                    directory.Path)
                .WaitAsync(TimeSpan.FromSeconds(2));

            Assert.AreEqual(RdpClipboardSaveState.Failed, result.State);
            Assert.AreEqual(
                RdpClipboardSaveFailure.FileTooLarge,
                result.Failure);
            Assert.AreEqual(1, fixture.Native.RemoteFileRequests.Count);
            Assert.AreEqual(
                RdpNativeClipboardContentsKind.Size,
                fixture.Native.RemoteFileRequests[0].Kind);
            Assert.IsFalse(fixture.Native.RemoteFileRequests.Any(request =>
                request.Kind == RdpNativeClipboardContentsKind.Range));
            Assert.AreEqual(0, GetTemporaryFiles(directory.Path).Length);
        }
        finally
        {
            await fixture.Session.DisposeAsync();
        }
    }

    [TestMethod]
    public void Save_RejectsTraversalBeforeStarting()
    {
        using var directory = new TestDirectory();
        var fixture = CreateReadySession();
        try
        {
            var invalid = new[]
            {
                "..\\escape.txt",
                "safe\\..\\escape.txt",
                "C:\\escape.txt",
                "\\\\server\\share\\escape.txt"
            };

            foreach (var path in invalid)
            {
                var files = new RdpClipboardFileList(
                    Generation,
                    [new RdpClipboardFile(0, path, false, true, 1)]);
                Assert.Throws<ArgumentException>(
                    () => fixture.Session.SaveClipboardFilesAsync(
                        files,
                        directory.Path));
            }
        }
        finally
        {
            fixture.Session.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    private static (
        FakeRdpNativeBridge Bridge,
        FakeRdpNativeSession Native,
        RdpSession Session) CreateReadySession()
    {
        var fixture = RdpTestFixtures.CreateConnectedSession();
        fixture.Native.ClipboardGeneration = 1;
        fixture.Native.EmitClipboardState(RdpNativeClipboardState.Ready);
        return fixture;
    }

    private static void EmitFiles(
        FakeRdpNativeSession native,
        RdpClipboardFileList files)
    {
        native.ClipboardGeneration = files.Generation;
        native.EmitClipboardFiles(
            files.Files
                .Select(file => new RdpNativeClipboardFile(
                    file.ListIndex,
                    (file.IsDirectory
                        ? RdpNativeConstants.ClipboardFileDirectory
                        : 0) |
                    (file.IsSizeKnown
                        ? RdpNativeConstants.ClipboardFileSizeKnown
                        : 0),
                    file.Size,
                    file.RelativePath))
                .ToArray(),
            files.Generation);
    }

    private static RdpNativeClipboardRemoteFileChunk Chunk(
        RdpNativeClipboardLocalFileRequest request,
        ulong fileSize,
        ReadOnlyMemory<byte> data) =>
        new(
            (int)RdpNativeStatus.Ok,
            request.Generation,
            request.StreamId,
            request.ListIndex,
            request.Offset,
            fileSize,
            data);

    private static string CreateDestination(string root, string name)
    {
        var path = Path.Combine(root, name);
        Directory.CreateDirectory(path);
        return path;
    }

    private static string[] GetTemporaryFiles(string directory) =>
        Directory.GetFiles(
            directory,
            ".remote-clipboard-*.tmp",
            SearchOption.AllDirectories);

    private sealed class TestDirectory : IDisposable
    {
        internal TestDirectory()
        {
            Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                $"remote-rdp-clipboard-save-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path);
        }

        internal string Path { get; }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Path, recursive: true);
            }
            catch (DirectoryNotFoundException)
            {
            }
        }
    }
}
