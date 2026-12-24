using System.Globalization;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.Core.Connections;
using NestDeck.Core.Files;
using NestDeck.Core.Hosts;
using NestDeck.Core.Importing;
using NestDeck.Core.Security;
using NestDeck.Services.Hosts;
using NestDeck.Sftp;
using NestDeck.Resources;
using NestDeck.Styles;
using NestDeck.ViewModels.Sftp;

namespace NestDeck.UI.Tests;

[TestClass]
public sealed class SftpPaneReuseUiTests
{
    [TestMethod]
    public async Task RemoteOnlyPane_ReusesNavigationAndListsTreeWithoutChangingViewState()
    {
        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var session = new TestSftpSession
            {
                WorkingDirectory = "/home/ops",
            };
            session.SetEntries(
                "/home/ops",
                DirectoryEntry("/home/ops/docs", "docs"),
                FileEntryFor("/home/ops/readme.md", "readme.md"));
            session.SetEntries(
                "/home/ops/docs",
                FileEntryFor("/home/ops/docs/note.txt", "note.txt"));
            var factory = new TestSftpFactory(session);
            var pane = new SftpPaneViewModel(factory, ReportNotice);
            try
            {
                await Assert.ThrowsExactlyAsync<InvalidOperationException>(
                    () => pane.OpenLocalAsync());

                var host = CreateHost("Dock host", "192.0.2.201", "/home/ops");
                await pane.OpenHostAsync(host);

                Assert.IsTrue(pane.IsReady);
                Assert.AreEqual("/home/ops", pane.CurrentPath);
                pane.FilterText = "readme";
                Assert.AreEqual(1, pane.VisibleFiles.Count);
                var selected = pane.VisibleFiles[0];
                pane.SelectedItems.Add(selected);

                var entries = await pane.ListDirectoryAsync(
                    "/home/ops/docs",
                    CancellationToken.None);

                Assert.AreEqual(1, entries.Count);
                Assert.AreEqual("note.txt", entries[0].Name);
                Assert.IsTrue(pane.IsReady);
                Assert.AreEqual("/home/ops", pane.CurrentPath);
                Assert.AreEqual("readme", pane.FilterText);
                Assert.AreEqual(1, pane.VisibleFiles.Count);
                Assert.AreEqual(1, pane.SelectedItems.Count);

                await pane.NavigateAsync("/home/ops/docs");
                Assert.AreEqual("/home/ops/docs", pane.CurrentPath);
                Assert.IsTrue(pane.CanGoBack);

                await pane.GoBackAsync();
                Assert.AreEqual("/home/ops", pane.CurrentPath);

                await pane.OpenHostAsync(host);
                Assert.AreEqual(1, factory.ConnectCount);
            }
            finally
            {
                await pane.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task ResetRemote_CancelsWaitsAndDiscardsBlockedTreeListing()
    {
        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var session = new TestSftpSession
            {
                WorkingDirectory = "/home/ops",
            };
            session.SetEntries("/home/ops");
            session.SetEntries(
                "/home/ops/lazy",
                DirectoryEntry("/home/ops/lazy/child", "child"));
            session.BlockOn("/home/ops/lazy");
            var factory = new TestSftpFactory(session);
            var pane = new SftpPaneViewModel(factory, ReportNotice);
            try
            {
                await pane.OpenHostAsync(
                    CreateHost("Reset host", "192.0.2.202", "/home/ops"));
                var listTask = pane.ListDirectoryAsync(
                    "/home/ops/lazy",
                    CancellationToken.None);
                await session.ListStarted.WaitAsync(TimeSpan.FromSeconds(5));

                var resetTask = pane.ResetRemoteAsync();
                await session.CancellationObserved.WaitAsync(TimeSpan.FromSeconds(5));
                await Task.Delay(50);
                Assert.IsFalse(resetTask.IsCompleted);

                session.ReleaseBlockedList();
                await Assert.ThrowsExactlyAsync<OperationCanceledException>(
                    () => listTask.WaitAsync(TimeSpan.FromSeconds(5)));
                await resetTask.WaitAsync(TimeSpan.FromSeconds(5));

                Assert.IsTrue(session.IsDisposed);
                Assert.IsTrue(pane.IsPending);
                Assert.IsNull(pane.Host);
                Assert.AreEqual(string.Empty, pane.CurrentPath);
                Assert.AreEqual(0, pane.VisibleFiles.Count);
            }
            finally
            {
                session.ReleaseBlockedList();
                await pane.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task Reconnect_DoesNotSendOldTreeListingToNewSession()
    {
        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var first = new TestSftpSession
            {
                WorkingDirectory = "/one",
            };
            first.SetEntries("/one");
            first.SetEntries(
                "/one/lazy",
                DirectoryEntry("/one/lazy/child", "child"));
            first.BlockOn("/one/lazy");
            var second = new TestSftpSession
            {
                WorkingDirectory = "/two",
            };
            second.SetEntries("/two");
            var factory = new TestSftpFactory(first, second);
            var pane = new SftpPaneViewModel(factory, ReportNotice);
            try
            {
                await pane.OpenHostAsync(
                    CreateHost("First host", "192.0.2.203", "/one"));
                var staleList = pane.ListDirectoryAsync(
                    "/one/lazy",
                    CancellationToken.None);
                await first.ListStarted.WaitAsync(TimeSpan.FromSeconds(5));

                var reconnect = pane.OpenHostAsync(
                    CreateHost("Second host", "192.0.2.204", "/two"));
                await first.CancellationObserved.WaitAsync(TimeSpan.FromSeconds(5));
                await Task.Delay(50);
                Assert.AreEqual(1, factory.ConnectCount);

                first.ReleaseBlockedList();
                await Assert.ThrowsExactlyAsync<OperationCanceledException>(
                    () => staleList.WaitAsync(TimeSpan.FromSeconds(5)));
                await reconnect.WaitAsync(TimeSpan.FromSeconds(5));

                Assert.IsTrue(first.IsDisposed);
                Assert.AreEqual(2, factory.ConnectCount);
                Assert.AreEqual("/two", pane.CurrentPath);
                Assert.AreEqual("Second host", pane.Host?.Name);
                Assert.IsFalse(
                    second.ListedPaths.Contains(
                        "/one/lazy",
                        StringComparer.Ordinal));
            }
            finally
            {
                first.ReleaseBlockedList();
                await pane.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task Dispose_CancelsAndWaitsForInFlightTreeListing()
    {
        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var session = new TestSftpSession
            {
                WorkingDirectory = "/home/ops",
            };
            session.SetEntries("/home/ops");
            session.SetEntries(
                "/home/ops/lazy",
                DirectoryEntry("/home/ops/lazy/child", "child"));
            session.BlockOn("/home/ops/lazy");
            var pane = new SftpPaneViewModel(
                new TestSftpFactory(session),
                ReportNotice);
            Task? disposeTask = null;
            try
            {
                await pane.OpenHostAsync(
                    CreateHost("Dispose host", "192.0.2.205", "/home/ops"));
                var listTask = pane.ListDirectoryAsync(
                    "/home/ops/lazy",
                    CancellationToken.None);
                await session.ListStarted.WaitAsync(TimeSpan.FromSeconds(5));

                disposeTask = pane.DisposeAsync().AsTask();
                await session.CancellationObserved.WaitAsync(TimeSpan.FromSeconds(5));
                await Task.Delay(50);
                Assert.IsFalse(disposeTask.IsCompleted);

                session.ReleaseBlockedList();
                await Assert.ThrowsExactlyAsync<OperationCanceledException>(
                    () => listTask.WaitAsync(TimeSpan.FromSeconds(5)));
                await disposeTask.WaitAsync(TimeSpan.FromSeconds(5));

                Assert.IsTrue(session.IsDisposed);
            }
            finally
            {
                session.ReleaseBlockedList();
                if (disposeTask is not null)
                {
                    await disposeTask.WaitAsync(TimeSpan.FromSeconds(5));
                }
                else
                {
                    await pane.DisposeAsync();
                }
            }
        });
    }

    [TestMethod]
    public async Task OpenLocal_StaleReleaseDoesNotOverwriteNewRemoteHost()
    {
        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var first = new TestSftpSession
            {
                WorkingDirectory = "/one",
            };
            first.SetEntries("/one");
            first.BlockDispose();
            var second = new TestSftpSession
            {
                WorkingDirectory = "/two",
            };
            second.SetEntries("/two");
            var factory = new TestSftpFactory(first, second);
            var fixture = new LocalPaneFixture(factory);
            var pane = fixture.Pane;
            try
            {
                await pane.OpenHostAsync(
                    CreateHost("First host", "192.0.2.206", "/one"));
                var openLocal = pane.OpenLocalAsync();
                await first.DisposeStarted.WaitAsync(TimeSpan.FromSeconds(5));

                var reconnect = pane.OpenHostAsync(
                    CreateHost("Second host", "192.0.2.207", "/two"));
                await WaitUntilAsync(
                    () => factory.ConnectCount == 2 &&
                          pane.Host?.Name == "Second host" &&
                          pane.CurrentPath == "/two",
                    "The replacement host did not reach its listing.");
                Assert.IsFalse(reconnect.IsCompleted);

                first.ReleaseDispose();
                await openLocal.WaitAsync(TimeSpan.FromSeconds(5));
                await reconnect.WaitAsync(TimeSpan.FromSeconds(5));

                Assert.AreEqual("Second host", pane.Host?.Name);
                Assert.AreEqual("/two", pane.CurrentPath);
                Assert.IsTrue(pane.IsReady);
            }
            finally
            {
                first.ReleaseDispose();
                await fixture.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task ShowUnavailable_StaleReleaseDoesNotOverwriteNewRemoteHost()
    {
        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var first = new TestSftpSession
            {
                WorkingDirectory = "/one",
            };
            first.SetEntries("/one");
            first.BlockDispose();
            var second = new TestSftpSession
            {
                WorkingDirectory = "/two",
            };
            second.SetEntries("/two");
            var factory = new TestSftpFactory(first, second);
            var pane = new SftpPaneViewModel(factory, ReportNotice);
            try
            {
                await pane.OpenHostAsync(
                    CreateHost("First host", "192.0.2.208", "/one"));
                var unavailable = pane.ShowUnavailableHostAsync();
                await first.DisposeStarted.WaitAsync(TimeSpan.FromSeconds(5));

                var reconnect = pane.OpenHostAsync(
                    CreateHost("Second host", "192.0.2.209", "/two"));
                await WaitUntilAsync(
                    () => factory.ConnectCount == 2 &&
                          pane.Host?.Name == "Second host" &&
                          pane.CurrentPath == "/two",
                    "The replacement host did not reach its listing.");
                Assert.IsFalse(reconnect.IsCompleted);

                first.ReleaseDispose();
                await unavailable.WaitAsync(TimeSpan.FromSeconds(5));
                await reconnect.WaitAsync(TimeSpan.FromSeconds(5));

                Assert.AreEqual("Second host", pane.Host?.Name);
                Assert.AreEqual("/two", pane.CurrentPath);
                Assert.IsTrue(pane.IsReady);
            }
            finally
            {
                first.ReleaseDispose();
                await pane.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task ContextMenuSelection_ReplacesOnlyUnselectedRows()
    {
        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var session = new TestSftpSession
            {
                WorkingDirectory = "/home/ops",
            };
            session.SetEntries(
                "/home/ops",
                FileEntryFor("/home/ops/one.txt", "one.txt"),
                FileEntryFor("/home/ops/two.txt", "two.txt"));
            var pane = new SftpPaneViewModel(
                new TestSftpFactory(session),
                ReportNotice);
            try
            {
                await pane.OpenHostAsync(
                    CreateHost("Selection host", "192.0.2.212", "/home/ops"));
                var one = pane.VisibleFiles.Single(
                    file => file.Name == "one.txt");
                var two = pane.VisibleFiles.Single(
                    file => file.Name == "two.txt");

                pane.SelectedItems.Add(one);
                pane.SelectFileForContextMenu(two);
                CollectionAssert.AreEqual(
                    new[] { two },
                    pane.SelectedItems.ToArray());

                pane.SelectedItems.Add(one);
                pane.SelectFileForContextMenu(two);
                CollectionAssert.AreEqual(
                    new[] { two, one },
                    pane.SelectedItems.ToArray());

                pane.ClearSelectionForContextMenu();
                Assert.AreEqual(0, pane.SelectedItems.Count);
            }
            finally
            {
                await pane.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task FileOperationContext_ExpiresAfterNavigationAndEndpointChange()
    {
        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var first = new TestSftpSession
            {
                WorkingDirectory = "/one",
            };
            first.SetEntries(
                "/one",
                FileEntryFor("/one/one.txt", "one.txt"));
            first.SetEntries(
                "/two",
                FileEntryFor("/two/two.txt", "two.txt"));
            var second = new TestSftpSession
            {
                WorkingDirectory = "/one",
            };
            second.SetEntries(
                "/one",
                FileEntryFor("/one/new.txt", "new.txt"));
            var pane = new SftpPaneViewModel(
                new TestSftpFactory(first, second),
                ReportNotice);
            try
            {
                var firstHost = CreateHost(
                    "First endpoint",
                    "192.0.2.213",
                    "/one");
                await pane.OpenHostAsync(firstHost);
                var oldFile = pane.VisibleFiles[0];
                pane.SelectedItems.Add(oldFile);

                var navigationContext =
                    pane.CaptureFileOperationContext();
                Assert.IsTrue(
                    pane.IsFileOperationContextCurrent(
                        navigationContext));

                await pane.NavigateAsync("/two");
                var currentFile = pane.VisibleFiles[0];
                pane.SelectedItems.Add(oldFile);
                pane.SelectedItems.Add(currentFile);
                CollectionAssert.AreEqual(
                    new[] { currentFile.Entry },
                    pane.CaptureFileOperationContext().Items.ToArray());
                Assert.IsFalse(
                    pane.IsFileOperationContextCurrent(
                        navigationContext));

                await pane.NavigateAsync("/one");
                pane.SelectedItems.Add(pane.VisibleFiles[0]);
                var endpointContext =
                    pane.CaptureFileOperationContext();
                Assert.IsTrue(
                    pane.IsFileOperationContextCurrent(
                        endpointContext));

                await pane.OpenHostAsync(
                    CreateHost(
                        "Second endpoint",
                        "192.0.2.214",
                        "/one"));
                Assert.IsFalse(
                    pane.IsFileOperationContextCurrent(
                        endpointContext));
            }
            finally
            {
                await pane.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task FileOperationReload_RequiresSamePathAndEntryKind()
    {
        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var original = FileEntryFor(
                "/home/ops/readme.md",
                "readme.md");
            var session = new TestSftpSession
            {
                WorkingDirectory = "/home/ops",
            };
            session.SetEntries("/home/ops", original);
            var pane = new SftpPaneViewModel(
                new TestSftpFactory(session),
                ReportNotice);
            try
            {
                await pane.OpenHostAsync(
                    CreateHost(
                        "Reload host",
                        "192.0.2.215",
                        "/home/ops"));
                pane.SelectedItems.Add(pane.VisibleFiles[0]);
                var context = pane.CaptureFileOperationContext();

                var refreshed = original with
                {
                    Size = 20,
                };
                session.SetEntries("/home/ops", refreshed);
                var entry = await pane.ReloadFileOperationEntryAsync(
                    context,
                    original,
                    CancellationToken.None);
                Assert.IsNotNull(entry);
                Assert.AreEqual(20, entry.Size);
                Assert.AreEqual(original.Path, entry.Path);

                session.SetEntries(
                    "/home/ops",
                    DirectoryEntry(original.Path, original.Name));
                Assert.IsNull(
                    await pane.ReloadFileOperationEntryAsync(
                        context,
                        original,
                        CancellationToken.None));
            }
            finally
            {
                await pane.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task Navigate_KeepsReadyListingUntilReplacementSucceeds()
    {
        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var session = new TestSftpSession
            {
                WorkingDirectory = "/one",
            };
            session.SetEntries(
                "/one",
                FileEntryFor("/one/one.txt", "one.txt"));
            session.SetEntries(
                "/two",
                FileEntryFor("/two/two.txt", "two.txt"));
            session.BlockOn("/two");
            var pane = new SftpPaneViewModel(
                new TestSftpFactory(session),
                ReportNotice);
            try
            {
                await pane.OpenHostAsync(
                    CreateHost("Ready", "192.0.2.216", "/one"));
                var oldFile = pane.VisibleFiles.Single();
                var oldContext =
                    pane.CaptureFileOperationContext();

                var navigation = pane.NavigateAsync("/two");
                await session.ListStarted.WaitAsync(TimeSpan.FromSeconds(5));

                Assert.IsTrue(pane.IsReady);
                Assert.IsTrue(pane.IsNavigating);
                Assert.AreEqual("/one", pane.CurrentPath);
                Assert.AreSame(oldFile, pane.VisibleFiles.Single());
                Assert.IsFalse(
                    pane.IsFileOperationContextCurrent(oldContext));

                session.ReleaseBlockedList();
                await navigation.WaitAsync(TimeSpan.FromSeconds(5));

                Assert.IsTrue(pane.IsReady);
                Assert.IsFalse(pane.IsNavigating);
                Assert.AreEqual("/two", pane.CurrentPath);
                Assert.AreEqual(
                    "two.txt",
                    pane.VisibleFiles.Single().Name);
                Assert.IsTrue(pane.CanGoBack);
            }
            finally
            {
                session.ReleaseBlockedList();
                await pane.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task NavigateFailure_KeepsPathFilesAndSelection()
    {
        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var notices = new List<string>();
            var session = new TestSftpSession
            {
                WorkingDirectory = "/one",
            };
            session.SetEntries(
                "/one",
                FileEntryFor("/one/one.txt", "one.txt"));
            session.FailOn(
                "/missing",
                new RemoteFileException(
                    RemoteFileError.PermissionDenied,
                    "Permission denied."));
            var pane = new SftpPaneViewModel(
                new TestSftpFactory(session),
                (title, _) => notices.Add(title));
            try
            {
                await pane.OpenHostAsync(
                    CreateHost("Failure", "192.0.2.217", "/one"));
                var file = pane.VisibleFiles.Single();
                pane.SelectedItems.Add(file);

                var succeeded = await pane.NavigateTypedAsync("/missing");

                Assert.IsFalse(succeeded);
                Assert.IsTrue(pane.IsReady);
                Assert.IsFalse(pane.IsNavigating);
                Assert.AreEqual("/one", pane.CurrentPath);
                Assert.AreSame(file, pane.VisibleFiles.Single());
                Assert.AreSame(file, pane.SelectedItems.Single());
                Assert.IsFalse(pane.CanGoBack);
                Assert.AreEqual(1, notices.Count);
            }
            finally
            {
                await pane.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task NavigateSamePath_DoesNotDuplicateHistory()
    {
        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var session = new TestSftpSession
            {
                WorkingDirectory = "/one",
            };
            session.SetEntries("/one");
            session.SetEntries("/two");
            var pane = new SftpPaneViewModel(
                new TestSftpFactory(session),
                ReportNotice);
            try
            {
                await pane.OpenHostAsync(
                    CreateHost("History", "192.0.2.218", "/one"));

                Assert.IsTrue(
                    await pane.NavigateTypedAsync("../two"));
                await pane.NavigateAsync("/two");
                await pane.GoBackAsync();

                Assert.AreEqual("/one", pane.CurrentPath);

                await pane.GoForwardAsync();
                Assert.AreEqual("/two", pane.CurrentPath);
                Assert.IsTrue(pane.CanGoBack);
            }
            finally
            {
                await pane.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task NavigateHistoryFailure_DoesNotMoveHistory()
    {
        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var notices = new List<string>();
            var session = new TestSftpSession
            {
                WorkingDirectory = "/one",
            };
            session.SetEntries("/one");
            session.SetEntries("/two");
            var pane = new SftpPaneViewModel(
                new TestSftpFactory(session),
                (title, _) => notices.Add(title));
            try
            {
                await pane.OpenHostAsync(
                    CreateHost("History failure", "192.0.2.220", "/one"));
                await pane.NavigateAsync("/two");

                session.FailOn(
                    "/one",
                    new RemoteFileException(
                        RemoteFileError.PermissionDenied,
                        "Permission denied."));
                await pane.GoBackAsync();
                Assert.AreEqual("/two", pane.CurrentPath);
                Assert.IsTrue(pane.CanGoBack);
                Assert.IsFalse(pane.CanGoForward);
                Assert.AreEqual(1, notices.Count);
            }
            finally
            {
                await pane.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task StaleNavigateFailure_IsNotReportedToPane()
    {
        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var notices = new List<string>();
            var session = new TestSftpSession
            {
                WorkingDirectory = "/one",
            };
            session.SetEntries("/one");
            session.SetEntries("/fast");
            session.BlockOn("/slow");
            session.FailOn(
                "/slow",
                new RemoteFileException(
                    RemoteFileError.PermissionDenied,
                    "Permission denied."));
            var pane = new SftpPaneViewModel(
                new TestSftpFactory(session),
                (title, _) => notices.Add(title));
            try
            {
                await pane.OpenHostAsync(
                    CreateHost("Stale", "192.0.2.219", "/one"));

                var slow = pane.NavigateAsync("/slow");
                await session.ListStarted.WaitAsync(TimeSpan.FromSeconds(5));
                var fast = pane.NavigateAsync("/fast");
                Assert.IsFalse(fast.IsCompleted);

                session.ReleaseBlockedList();
                await slow.WaitAsync(TimeSpan.FromSeconds(5));
                await fast.WaitAsync(TimeSpan.FromSeconds(5));

                Assert.AreEqual("/fast", pane.CurrentPath);
                Assert.IsTrue(pane.IsReady);
                Assert.AreEqual(0, notices.Count);
            }
            finally
            {
                session.ReleaseBlockedList();
                await pane.DisposeAsync();
            }
        });
    }

    private static HostProfile CreateHost(
        string name,
        string address,
        string startupPath)
    {
        return new HostProfile
        {
            Id = Guid.NewGuid(),
            Name = name,
            Address = address,
            Port = 22,
            Username = "operator",
            Protocol = ConnectionProtocol.Ssh,
            Tags = [],
            Notes = string.Empty,
            SshOptions = new SshOptions
            {
                SftpStartupPath = startupPath,
            },
        };
    }

    private static FileEntry FileEntryFor(string path, string name)
    {
        return new FileEntry(
            path,
            name,
            FileEntryKind.File,
            10,
            DateTimeOffset.UnixEpoch,
            "-rw-r--r--",
            1000);
    }

    private static FileEntry DirectoryEntry(string path, string name)
    {
        return new FileEntry(
            path,
            name,
            FileEntryKind.Directory,
            0,
            DateTimeOffset.UnixEpoch,
            "drwxr-xr-x",
            1000);
    }

    private static void ReportNotice(string title, string? detail)
    {
    }

    private static void UseTestTheme()
    {
        Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
        Palette.Apply(dark: false);
    }

    private static Task RunUiAsync(Func<Task> action)
    {
        return UiTestRunner.RunAsync(action);
    }

    private static async Task WaitUntilAsync(
        Func<bool> condition,
        string failureMessage)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline)
            {
                Assert.Fail(failureMessage);
            }

            await Task.Delay(20);
        }
    }

    private sealed class TestSftpFactory(
        params ISftpDirectorySession[] sessions) : ISftpConnectionFactory
    {
        private readonly Queue<ISftpDirectorySession> _sessions = new(sessions);

        public int ConnectCount { get; private set; }

        public ValueTask<ISftpDirectorySession> ConnectSftpAsync(
            HostProfile host,
            ISshConnectionInteraction interaction,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ConnectCount++;
            if (!_sessions.TryDequeue(out var session))
            {
                throw new InvalidOperationException(
                    "No test SFTP session was configured.");
            }

            return ValueTask.FromResult(session);
        }
    }

    private sealed class TestSftpSession : ISftpDirectorySession
    {
        private readonly object _gate = new();
        private readonly Dictionary<string, IReadOnlyList<FileEntry>> _entries =
            new(StringComparer.Ordinal);
        private readonly Dictionary<string, Exception> _failures =
            new(StringComparer.Ordinal);
        private readonly List<string> _listedPaths = [];
        private readonly TaskCompletionSource _blockedRelease = new(
            TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _listStarted = NewCompletion();
        private readonly TaskCompletionSource _cancellationObserved =
            NewCompletion();
        private readonly TaskCompletionSource _disposeStarted = NewCompletion();
        private string? _blockedPath;
        private TaskCompletionSource? _disposeRelease;
        private int _disposed;

        public string WorkingDirectory { get; set; } = "/home/operator";

        public Task ListStarted => _listStarted.Task;

        public Task CancellationObserved => _cancellationObserved.Task;

        public Task DisposeStarted => _disposeStarted.Task;

        public bool IsConnected => Volatile.Read(ref _disposed) == 0;

        public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

        public IReadOnlyList<string> ListedPaths
        {
            get
            {
                lock (_gate)
                {
                    return _listedPaths.ToArray();
                }
            }
        }

        public void SetEntries(string path, params FileEntry[] entries)
        {
            lock (_gate)
            {
                _entries[path] = entries;
            }
        }

        public void FailOn(string path, Exception exception)
        {
            lock (_gate)
            {
                _failures[path] = exception;
            }
        }

        public void BlockOn(string path)
        {
            lock (_gate)
            {
                _blockedPath = path;
            }
        }

        public void ReleaseBlockedList()
        {
            _blockedRelease.TrySetResult();
        }

        public void BlockDispose()
        {
            _disposeRelease = NewCompletion();
        }

        public void ReleaseDispose()
        {
            _disposeRelease?.TrySetResult();
        }

        public ValueTask<IReadOnlyList<FileEntry>> ListAsync(
            string path,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            IReadOnlyList<FileEntry> entries;
            bool isBlocked;
            Exception? failure;
            lock (_gate)
            {
                _listedPaths.Add(path);
                entries = _entries.TryGetValue(path, out var configured)
                    ? configured
                    : [];
                failure = _failures.GetValueOrDefault(path);
                isBlocked = string.Equals(
                    _blockedPath,
                    path,
                    StringComparison.Ordinal);
            }

            if (!isBlocked)
            {
                if (failure is not null)
                {
                    throw failure;
                }

                return ValueTask.FromResult(entries);
            }

            _listStarted.TrySetResult();
            return AwaitBlockedAsync(
                entries,
                failure,
                cancellationToken);
        }

        public async ValueTask DisposeAsync()
        {
            Interlocked.Exchange(ref _disposed, 1);
            _disposeStarted.TrySetResult();
            if (_disposeRelease is { } release)
            {
                await release.Task.ConfigureAwait(false);
            }
        }

        private async ValueTask<IReadOnlyList<FileEntry>> AwaitBlockedAsync(
            IReadOnlyList<FileEntry> entries,
            Exception? failure,
            CancellationToken cancellationToken)
        {
            using var registration = cancellationToken.Register(
                static state =>
                    ((TaskCompletionSource)state!).TrySetResult(),
                _cancellationObserved);
            await _blockedRelease.Task.ConfigureAwait(false);
            if (failure is not null)
            {
                throw failure;
            }

            cancellationToken.ThrowIfCancellationRequested();
            return entries;
        }

        private static TaskCompletionSource NewCompletion()
        {
            return new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    private sealed class LocalPaneFixture : IAsyncDisposable
    {
        private readonly string _directory;
        private readonly UiMemorySecretStore _secrets;
        private readonly HostLibraryService _hosts;

        public LocalPaneFixture(ISftpConnectionFactory factory)
        {
            _directory = Path.Combine(
                Path.GetTempPath(),
                "NestDeck.UI.Tests",
                Guid.NewGuid().ToString("N"));
            var localPath = Path.Combine(_directory, "local");
            Directory.CreateDirectory(localPath);
            _secrets = new UiMemorySecretStore();
            _hosts = new HostLibraryService(new EmptyHostStore(), _secrets);
            Browser = new SftpBrowserViewModel(
                _hosts,
                new LocalFileSystem(),
                factory,
                localPath);
        }

        public SftpBrowserViewModel Browser { get; }

        public SftpPaneViewModel Pane => Browser.Panes[0];

        public async ValueTask DisposeAsync()
        {
            try
            {
                await Browser.DisposeAsync();
            }
            finally
            {
                _hosts.Dispose();
                _secrets.Dispose();
                if (Directory.Exists(_directory))
                {
                    Directory.Delete(_directory, recursive: true);
                }
            }
        }
    }

    private sealed class EmptyHostStore : IHostStore
    {
        public Task<IReadOnlyList<HostProfile>> ListAsync(
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult<IReadOnlyList<HostProfile>>([]);
        }

        public Task<HostProfile?> GetAsync(
            Guid id,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult<HostProfile?>(null);
        }

        public Task<IReadOnlyList<string>> ListGroupsAsync(
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult<IReadOnlyList<string>>([]);
        }

        public Task SetGroupOrderAsync(IReadOnlyList<string> paths, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task CreateGroupAsync(
            string groupPath,
            CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public Task RenameGroupAsync(
            string groupPath,
            string newGroupName,
            CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public Task<HostProfile> SaveAsync(
            HostProfile host,
            CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public Task<HostProfile> SaveWithLoginSecretAsync(
            HostProfile host,
            Func<SecretReference, CancellationToken, ValueTask> writeLoginSecret,
            CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public Task DeleteAsync(
            Guid id,
            long expectedRevision,
            CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public Task DeleteGroupAsync(
            string groupPath,
            CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public Task<IReadOnlyList<HostProfile>> MoveHostsToGroupAsync(
            IReadOnlyList<HostRevision> hosts,
            string? groupPath,
            CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public Task<SecretCleanupResult> CleanupPendingSecretsAsync(
            ISecretStore secretStore,
            CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public Task<HostImportCatalog> GetImportCatalogAsync(
            CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public Task<bool> TryCommitImportAsync(
            HostImportCatalog expected,
            IReadOnlyList<HostProfile> hosts,
            IReadOnlyList<ImportSourceBinding> sourceBindings,
            CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }
    }
}
