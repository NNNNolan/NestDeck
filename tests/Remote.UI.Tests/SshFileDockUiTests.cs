using System.Globalization;
using System.Reflection;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Remote.Core.Connections;
using Remote.Core.Files;
using Remote.Core.Hosts;
using Remote.Data.Hosts;
using Remote.Sftp;
using Remote.Services.Files;
using Remote.Services.Hosts;
using Remote.Services.Sessions;
using Remote.Services.Transfers;
using Remote.Transfers;
using Remote.UI.Models.Sftp;
using Remote.UI.Models.Transfers;
using Remote.UI.Resources;
using Remote.UI.Styles;
using Remote.UI.ViewModels.Sessions;
using Remote.UI.ViewModels.Sftp;
using Remote.UI.ViewModels.Workspace;
using Remote.UI.Views.Sessions;
using Remote.UI.Views.Sftp;
using Remote.UI.Views.Workspace;
using SkiaSharp;
using Arc = TKCode.Arc;
using TableToken = TKCode.Arc.DesignTokens.TableTokenKind;

namespace Remote.UI.Tests;

[TestClass]
public sealed class SshFileDockUiTests
{
    [TestMethod]
    public async Task AuthenticatedConnection_OpensFileDockAtStartupPath()
    {
        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var host = CreateHost(
                "Files host",
                "192.0.2.120",
                openFiles: true,
                startupPath: "/srv/app");
            var sshFactory = SshFactoryWithOneConnection();
            var remote = new UiSftpDirectorySession
            {
                WorkingDirectory = "/home/operator",
            };
            remote.SetEntries(
                "/srv/app",
                FileEntryFor("/srv/app/README.md", "README.md", 128),
                DirectoryEntryFor("/srv/app/config.d", "config.d"));
            remote.SetEntries(
                "/",
                DirectoryEntryFor("/srv", "srv"));
            var sftpFactory = new UiSftpConnectionFactory();
            sftpFactory.EnqueueSession(remote);
            var session = new SshSessionTabViewModel(
                host,
                sshFactory,
                filesFactory: sftpFactory);
            try
            {
                await session.ConnectAsync();
                await WaitUntilAsync(
                    () => session.Files is { Pane.IsReady: true },
                    "The file dock did not reach the ready state.");

                Assert.IsTrue(session.IsConnected);
                Assert.IsTrue(session.IsFileDockVisible);
                Assert.IsTrue(session.CanToggleFiles);
                Assert.AreEqual(1, sftpFactory.ConnectCount);
                Assert.AreNotSame(
                    session.Interaction,
                    session.Files!.Pane.Interaction);
                Assert.AreEqual(
                    "/srv/app",
                    session.Files.Pane.CurrentPath);
                Assert.AreEqual(
                    2,
                    session.Files.Pane.VisibleFiles.Count);
                Assert.AreEqual(
                    "config.d",
                    session.Files.Pane.VisibleFiles[0].Name);
            }
            finally
            {
                await session.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task ManualOpen_WorksWhenAutoOpenIsDisabled()
    {
        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var host = CreateHost(
                "Manual files",
                "192.0.2.129",
                openFiles: false,
                startupPath: "/manual");
            var remote = new UiSftpDirectorySession();
            remote.SetEntries(
                "/manual",
                FileEntryFor("/manual/manual.txt", "manual.txt", 4));
            var sftpFactory = new UiSftpConnectionFactory();
            sftpFactory.EnqueueSession(remote);
            var session = new SshSessionTabViewModel(
                host,
                SshFactoryWithOneConnection(),
                filesFactory: sftpFactory);
            try
            {
                await session.ConnectAsync();

                Assert.IsNotNull(session.Files);
                Assert.IsTrue(session.CanToggleFiles);
                Assert.IsFalse(session.IsFileDockVisible);
                Assert.AreEqual(0, sftpFactory.ConnectCount);

                await session.ToggleFilesCommand.ExecuteAsync(null);
                await WaitUntilAsync(
                    () => session.IsFileDockVisible &&
                          session.Files is { Pane.IsReady: true },
                    "The manually opened file dock did not become ready.");

                Assert.AreEqual(1, sftpFactory.ConnectCount);
                Assert.AreEqual(
                    "/manual",
                    session.Files!.Pane.CurrentPath);
                Assert.AreEqual(
                    "manual.txt",
                    session.Files.Pane.VisibleFiles[0].Name);
            }
            finally
            {
                await session.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task WorkingDirectory_IsUsedWhenStartupPathIsEmptyAndTreeSelectsPath()
    {
        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var host = CreateHost(
                "Working directory",
                "192.0.2.241",
                openFiles: true,
                startupPath: "");
            var remote = new UiSftpDirectorySession
            {
                WorkingDirectory = "/root",
            };
            remote.SetEntries(
                "/root",
                DirectoryEntryFor("/root/.cache", ".cache"),
                FileEntryFor("/root/notes.txt", "notes.txt", 32));
            remote.SetEntries(
                "/",
                DirectoryEntryFor("/root", "root"));
            var rootGate = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            remote.ListGate = rootGate;
            remote.ListGatePath = "/";
            var factory = new UiSftpConnectionFactory();
            factory.EnqueueSession(remote);
            var dock = new SshFileDockViewModel(host, factory);
            var view = new SshFileDockView
            {
                DataContext = dock,
            };
            var window = new Window
            {
                Width = 900,
                Height = 600,
                Content = view,
            };
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                await dock.EnsureOpenAsync(1);
                await WaitUntilAsync(
                    () => dock.Pane.IsReady && dock.Root.IsLoading,
                    "The root tree load did not start.");

                Assert.AreEqual("/root", dock.Pane.CurrentPath);
                Assert.AreEqual(
                    "/root",
                    view.PathBarControl.CurrentPath);
                Assert.IsTrue(
                    dock.Pane.VisibleFiles.Any(file =>
                        file.Name == "notes.txt"));
                Assert.IsNull(view.DirectoryTreeControl.SelectedItem);

                rootGate.TrySetResult();
                await WaitUntilAsync(
                    () => dock.Root.IsLoaded &&
                          view.DirectoryTreeControl.SelectedItem is
                              Arc.TreeViewItem
                              {
                                  Value: SshDirectoryNodeViewModel
                                  {
                                      Path: "/root",
                                  },
                              },
                    "The tree did not select the working directory.");
            }
            finally
            {
                rootGate.TrySetResult();
                window.Close();
                Dispatcher.UIThread.RunJobs();
                view.Dispose();
                await dock.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task DirectoryNavigation_ReusesTreeItemsAndPreservesExpansion()
    {
        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var host = CreateHost(
                "Stable tree",
                "192.0.2.242",
                openFiles: true,
                startupPath: "/srv/workspace");
            var remote = new UiSftpDirectorySession
            {
                WorkingDirectory = "/srv/workspace",
            };
            remote.SetEntries(
                "/",
                DirectoryEntryFor("/home", "home"),
                DirectoryEntryFor("/srv", "srv"));
            remote.SetEntries(
                "/home",
                DirectoryEntryFor("/home/operator", "operator"));
            remote.SetEntries(
                "/srv",
                DirectoryEntryFor("/srv/other", "other"),
                DirectoryEntryFor("/srv/workspace", "workspace"));
            remote.SetEntries(
                "/srv/other",
                FileEntryFor("/srv/other/other.txt", "other.txt", 16));
            remote.SetEntries(
                "/srv/workspace",
                FileEntryFor("/srv/workspace/app.txt", "app.txt", 24));
            var factory = new UiSftpConnectionFactory();
            factory.EnqueueSession(remote);
            var dock = new SshFileDockViewModel(host, factory);
            var view = new SshFileDockView
            {
                DataContext = dock,
            };
            var window = new Window
            {
                Width = 900,
                Height = 600,
                Content = view,
            };
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                await dock.EnsureOpenAsync(1);
                await WaitUntilAsync(
                    () => dock.Pane.IsReady &&
                          dock.Root.IsLoaded &&
                          view.DirectoryTreeControl.SelectedItem is
                              Arc.TreeViewItem
                              {
                                  Header: "workspace",
                              },
                    "The initial tree selection did not settle.");

                var tree = view.DirectoryTreeControl;
                var rootItem = tree.Items.OfType<Arc.TreeViewItem>().Single();
                var homeItem = rootItem.Items
                    .OfType<Arc.TreeViewItem>()
                    .Single(item => (string?)item.Header == "home");
                var srvItem = rootItem.Items
                    .OfType<Arc.TreeViewItem>()
                    .Single(item => (string?)item.Header == "srv");
                var workspaceItem = srvItem.Items
                    .OfType<Arc.TreeViewItem>()
                    .Single(item => (string?)item.Header == "workspace");
                homeItem.IsExpanded = true;
                await WaitUntilAsync(
                    () => dock.Root.Children
                        .Single(node => node.Name == "home")
                        .IsLoaded,
                    "The second tree branch did not load.");

                await dock.Pane.NavigateAsync("/srv/other");
                await WaitUntilAsync(
                    () => dock.Pane.IsReady &&
                          ReferenceEquals(
                              tree.SelectedItem,
                              srvItem.Items
                                  .OfType<Arc.TreeViewItem>()
                                  .Single(item =>
                                      (string?)item.Header == "other")),
                    "The navigated tree item was not selected.");

                Assert.AreSame(rootItem, tree.Items[0]);
                Assert.AreSame(
                    srvItem,
                    rootItem.Items
                        .OfType<Arc.TreeViewItem>()
                        .Single(item => (string?)item.Header == "srv"));
                Assert.AreSame(
                    workspaceItem,
                    srvItem.Items
                        .OfType<Arc.TreeViewItem>()
                        .Single(item => (string?)item.Header == "workspace"));
                Assert.IsTrue(homeItem.IsExpanded);
                Assert.IsTrue(srvItem.IsExpanded);
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
                view.Dispose();
                await dock.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task LateDirectoryLoad_DoesNotReplaceCurrentSelection()
    {
        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var host = CreateHost(
                "Late tree",
                "192.0.2.243",
                openFiles: true,
                startupPath: "/");
            var remote = new UiSftpDirectorySession
            {
                WorkingDirectory = "/",
            };
            remote.SetEntries(
                "/",
                DirectoryEntryFor("/fast", "fast"),
                DirectoryEntryFor("/slow", "slow"));
            remote.SetEntries(
                "/fast",
                FileEntryFor("/fast/fast.txt", "fast.txt", 8));
            remote.SetEntries(
                "/slow",
                FileEntryFor("/slow/slow.txt", "slow.txt", 9));
            var gate = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            remote.ListGate = gate;
            remote.ListGatePath = "/slow";
            var factory = new UiSftpConnectionFactory();
            factory.EnqueueSession(remote);
            var dock = new SshFileDockViewModel(host, factory);
            var view = new SshFileDockView
            {
                DataContext = dock,
            };
            var window = new Window
            {
                Width = 900,
                Height = 600,
                Content = view,
            };
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                await dock.EnsureOpenAsync(1);
                await WaitUntilAsync(
                    () => dock.Pane.IsReady && dock.Root.IsLoaded,
                    "The initial tree did not load.");

                var slow = dock.Pane.NavigateAsync("/slow");
                await WaitUntilAsync(
                    () => remote.ListCallCount("/slow") == 1,
                    "The late directory load did not start.");
                await dock.Pane.NavigateAsync("/fast");
                await WaitUntilAsync(
                    () => dock.Pane.IsReady &&
                          dock.Pane.CurrentPath == "/fast" &&
                          view.DirectoryTreeControl.SelectedItem is
                              Arc.TreeViewItem
                              {
                                  Header: "fast",
                              },
                    "The latest directory did not become selected.");

                gate.TrySetResult();
                await slow.WaitAsync(TimeSpan.FromSeconds(5));
                await Task.Delay(50);
                Dispatcher.UIThread.RunJobs();

                Assert.AreEqual("/fast", dock.Pane.CurrentPath);
                Assert.AreEqual(
                    "/fast",
                    view.PathBarControl.CurrentPath);
                var selected = view.DirectoryTreeControl.SelectedItem
                    as Arc.TreeViewItem;
                Assert.IsNotNull(selected);
                Assert.AreEqual(
                    "fast",
                    selected.Header);
            }
            finally
            {
                gate.TrySetResult();
                window.Close();
                Dispatcher.UIThread.RunJobs();
                view.Dispose();
                await dock.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task FileTable_UsesSshairyDensity()
    {
        await RunUiAsync(() =>
        {
            var view = new SshFileDockView();
            try
            {
                Assert.AreEqual(
                    21d,
                    view.FileTableControl.Resources[TableToken.HeaderHeight]);
                Assert.AreEqual(
                    27d,
                    view.FileTableControl.Resources[TableToken.RowHeight]);
                Assert.AreEqual(
                    12d,
                    view.FileTableControl.Resources[TableToken.CellInlinePadding]);
                Assert.AreEqual(
                    32d,
                    view.FileTableControl.Resources[TableToken.SelectColumnWidth]);
                Assert.AreEqual(
                    28d,
                    view.FileTableControl.Resources[TableToken.FooterHeight]);
            }
            finally
            {
                view.Dispose();
            }

            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public async Task FileColumns_FollowEffectiveTableWidth()
    {
        await RunUiAsync(() =>
        {
            UseTestTheme();
            var view = new SshFileDockView();
            try
            {
                AssertHeaders(
                    view,
                    SftpText.Name,
                    SftpText.Modified,
                    SftpText.Size,
                    SftpText.Permissions,
                    SftpText.Owner);
                view.UpdateColumnsForWidth(299);
                AssertHeaders(view, SftpText.Name);
                view.UpdateColumnsForWidth(300);
                AssertHeaders(view, SftpText.Name, SftpText.Size);
                view.UpdateColumnsForWidth(379);
                AssertHeaders(view, SftpText.Name, SftpText.Size);
                view.UpdateColumnsForWidth(380);
                AssertHeaders(
                    view,
                    SftpText.Name,
                    SftpText.Modified,
                    SftpText.Size);
                view.UpdateColumnsForWidth(599);
                AssertHeaders(
                    view,
                    SftpText.Name,
                    SftpText.Modified,
                    SftpText.Size);
                view.UpdateColumnsForWidth(600);
                AssertHeaders(
                    view,
                    SftpText.Name,
                    SftpText.Modified,
                    SftpText.Size,
                    SftpText.Permissions,
                    SftpText.Owner);
            }
            finally
            {
                view.Dispose();
            }

            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public async Task PathBar_KeepsLongPathInOneLineWithOverflow()
    {
        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var view = new SshFileDockView();
            var window = new Window
            {
                Width = 900,
                Height = 200,
                Content = view,
            };
            try
            {
                window.Show();
                Assert.AreEqual(
                    SftpText.CurrentDirectory,
                    view.PathBarControl.Label);
                Assert.AreEqual(
                    SftpText.MoreParents,
                    view.PathBarControl.OverflowLabel);
                const string path =
                    "/srv/workspace/platform/api-gateway/releases/2026-12";
                var items = new List<Arc.BreadcrumbItem>
                {
                    new()
                    {
                        Content = "/",
                        Tag = "/",
                    },
                };
                var currentPath = string.Empty;
                foreach (var segment in path.Split(
                             '/',
                             StringSplitOptions.RemoveEmptyEntries))
                {
                    currentPath += $"/{segment}";
                    items.Add(new Arc.BreadcrumbItem
                    {
                        Content = segment,
                        Tag = currentPath,
                    });
                }

                view.PathBarControl.SetPath(path, items);
                Dispatcher.UIThread.RunJobs();
                await WaitUntilAsync(
                    () =>
                        view.PathBarControl.Breadcrumb.Items
                            .OfType<Arc.BreadcrumbItem>()
                            .Count(item => item.IsEffectivelyVisible) == 3,
                    "The long path did not collapse to one line.");

                Assert.AreEqual(
                    2,
                    view.PathBarControl.Breadcrumb.MaxVisibleItems);
                Assert.AreEqual(path, view.PathBarControl.CurrentPath);
                Assert.IsTrue(
                    view.PathBarControl.Bounds.Height <= 28.5,
                    "The path bar wrapped onto a second line.");
                var visibleItems = view.PathBarControl.Breadcrumb.Items
                    .OfType<Arc.BreadcrumbItem>()
                    .Where(item => item.IsEffectivelyVisible)
                    .ToArray();
                Assert.AreEqual("/", visibleItems[0].Content);
                Assert.AreEqual(
                    "2026-12",
                    visibleItems[^1].Content);
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
                view.Dispose();
            }
        });
    }

    [TestMethod]
    public async Task FileTable_DoubleClickOpensDirectoryOnce()
    {
        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var host = CreateHost(
                "Double click",
                "192.0.2.244",
                openFiles: true,
                startupPath: "/work");
            var remote = new UiSftpDirectorySession
            {
                WorkingDirectory = "/work",
            };
            remote.SetEntries(
                "/work",
                DirectoryEntryFor("/work/nested", "nested"));
            remote.SetEntries(
                "/work/nested",
                FileEntryFor(
                    "/work/nested/result.txt",
                    "result.txt",
                    12));
            var gate = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            remote.ListGate = gate;
            remote.ListGatePath = "/work/nested";
            var factory = new UiSftpConnectionFactory();
            factory.EnqueueSession(remote);
            var dock = new SshFileDockViewModel(host, factory);
            var view = new SshFileDockView
            {
                DataContext = dock,
            };
            var window = new Window
            {
                Width = 900,
                Height = 600,
                Content = view,
            };
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                await dock.EnsureOpenAsync(1);
                await WaitUntilAsync(
                    () => dock.Pane.IsReady &&
                          HasText(view.FileTableControl, "nested"),
                    "The directory row did not render.");

                var table = view.FileTableControl;
                var nested = dock.Pane.VisibleFiles.Single(
                    file => file.Name == "nested");
                var fileNameControl = FindFileControl(table, nested);
                var row = fileNameControl
                    .GetVisualAncestors()
                    .OfType<Control>()
                    .First(control =>
                        control.GetType().Name == "TableRow");
                var point = row.TranslatePoint(
                    new Point(
                        Math.Max(1, row.Bounds.Width - 20),
                        row.Bounds.Height / 2),
                    window);
                Assert.IsNotNull(point);

                window.MouseDown(
                    point.Value,
                    MouseButton.Left,
                    RawInputModifiers.LeftMouseButton);
                window.MouseUp(
                    point.Value,
                    MouseButton.Left,
                    RawInputModifiers.None);
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual("/work", dock.Pane.CurrentPath);

                await Task.Delay(40);
                window.MouseDown(
                    point.Value,
                    MouseButton.Left,
                    RawInputModifiers.LeftMouseButton);
                window.MouseUp(
                    point.Value,
                    MouseButton.Left,
                    RawInputModifiers.None);
                await WaitUntilAsync(
                    () => dock.Pane.IsNavigating &&
                          remote.ListCallCount("/work/nested") == 1,
                    "The directory did not open on double click.");
                await Task.Delay(75);
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(
                    1,
                    remote.ListCallCount("/work/nested"));

                gate.TrySetResult();
                await WaitUntilAsync(
                    () => dock.Pane.IsReady &&
                          dock.Pane.CurrentPath == "/work/nested" &&
                          HasText(table, "result.txt"),
                    "The opened directory did not finish loading.");
            }
            finally
            {
                gate.TrySetResult();
                window.Close();
                Dispatcher.UIThread.RunJobs();
                view.Dispose();
                await dock.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task FileTable_ModifiedColumnSortsAcrossYears()
    {
        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var host = CreateHost(
                "Modified sort",
                "[REDACTED]",
                openFiles: true,
                startupPath: "/work");
            var remote = new UiSftpDirectorySession
            {
                WorkingDirectory = "/work",
            };
            remote.SetEntries(
                "/work",
                FileEntryFor("/work/newer.txt", "newer.txt", 10) with
                {
                    LastWriteTimeUtc = new DateTimeOffset(2025, 1, 10, 12, 0, 0, TimeSpan.Zero),
                },
                FileEntryFor("/work/older.txt", "older.txt", 20) with
                {
                    LastWriteTimeUtc = new DateTimeOffset(2024, 12, 20, 12, 0, 0, TimeSpan.Zero),
                },
                FileEntryFor("/work/middle.txt", "middle.txt", 30) with
                {
                    LastWriteTimeUtc = new DateTimeOffset(2025, 6, 15, 12, 0, 0, TimeSpan.Zero),
                });
            var factory = new UiSftpConnectionFactory();
            factory.EnqueueSession(remote);
            var dock = new SshFileDockViewModel(host, factory);
            var view = new SshFileDockView
            {
                DataContext = dock,
            };
            var window = new Window
            {
                Width = 900,
                Height = 600,
                Content = view,
            };
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                await dock.EnsureOpenAsync(1);
                await WaitUntilAsync(
                    () => dock.Pane.IsReady && dock.Pane.VisibleFiles.Count == 3,
                    "The remote file rows did not render.");

                var table = view.FileTableControl;
                var modified = table.Columns.Single(column => column.Key == "modified");
                string[] ascending =
                [
                    "older.txt",
                    "newer.txt",
                    "middle.txt",
                ];
                string[] descending = ascending.Reverse().ToArray();

                table.Sort(modified, Arc.DataTableSortDirection.Ascending);
                await WaitUntilAsync(
                    () => FileTableTestHelpers.RenderedFileNames(table)
                        .SequenceEqual(ascending),
                    $"The modified column did not sort across years. Actual order: {string.Join(", ", FileTableTestHelpers.RenderedFileNames(table))}");

                table.Sort(modified, Arc.DataTableSortDirection.Descending);
                await WaitUntilAsync(
                    () => FileTableTestHelpers.RenderedFileNames(table)
                        .SequenceEqual(descending),
                    $"The modified column did not reverse the cross-year order. Actual order: {string.Join(", ", FileTableTestHelpers.RenderedFileNames(table))}");
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
                view.Dispose();
                await dock.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task DownloadSelection_DoesNotCrossNavigation()
    {
        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var host = CreateHost(
                "Download gate",
                "192.0.2.245",
                openFiles: true,
                startupPath: "/one");
            var remote = new UiSftpDirectorySession
            {
                WorkingDirectory = "/one",
            };
            remote.SetEntries(
                "/one",
                FileEntryFor("/one/one.txt", "one.txt", 10));
            remote.SetEntries(
                "/two",
                FileEntryFor("/two/two.txt", "two.txt", 20));
            var gate = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            remote.ListGate = gate;
            remote.ListGatePath = "/two";
            var factory = new UiSftpConnectionFactory();
            factory.EnqueueSession(remote);
            var queue = new RecordingTransferQueue();
            var interaction = new SshConnectionInteractionViewModel();
            var dock = new SshFileDockViewModel(
                host,
                factory,
                queue,
                interaction);
            try
            {
                await dock.EnsureOpenAsync(1);
                await WaitUntilAsync(
                    () => dock.Pane.IsReady &&
                          dock.Pane.VisibleFiles.Any(file =>
                              file.Name == "one.txt"),
                    "The download source did not become ready.");
                var one = dock.Pane.VisibleFiles.Single(
                    file => file.Name == "one.txt");
                dock.Pane.SelectedItems.Add(one);
                var selection = dock.CaptureDownloadSelection();
                Assert.IsNotNull(selection);
                Assert.IsTrue(dock.CanDownload);

                var navigation = dock.Pane.NavigateAsync("/two");
                await WaitUntilAsync(
                    () => dock.Pane.IsNavigating &&
                          remote.ListCallCount("/two") == 1,
                    "The navigation did not start.");
                Assert.IsFalse(dock.CanDownload);
                Assert.IsFalse(dock.CanUpload);
                Assert.IsNull(dock.CaptureDownloadSelection());
                Assert.ThrowsExactly<InvalidOperationException>(() =>
                    dock.EnqueueDownload(
                        selection!,
                        Path.GetTempPath()));
                Assert.AreEqual(0, queue.Requests.Count);

                gate.TrySetResult();
                await navigation.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.ThrowsExactly<InvalidOperationException>(() =>
                    dock.EnqueueDownload(
                        selection!,
                        Path.GetTempPath()));
                Assert.AreEqual(0, queue.Requests.Count);
            }
            finally
            {
                gate.TrySetResult();
                await dock.DisposeAsync();
                interaction.Dispose();
            }
        });
    }

    private static void AssertHeaders(
        SshFileDockView view,
        params string[] expected)
    {
        CollectionAssert.AreEqual(
            expected,
            view.FileTableControl.Columns
                .Select(column => column.Header)
                .ToArray());
    }

    [TestMethod]
    public async Task HidingDock_KeepsFileSessionAndDoesNotAutoReopen()
    {
        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var host = CreateHost(
                "Reopen guard",
                "192.0.2.121",
                openFiles: true,
                startupPath: "/srv/app");
            var firstRemote = new UiSftpDirectorySession();
            firstRemote.SetEntries(
                "/srv/app",
                FileEntryFor("/srv/app/readme.md", "readme.md", 10));
            var sftpFactory = new UiSftpConnectionFactory();
            sftpFactory.EnqueueSession(firstRemote);
            var session = new SshSessionTabViewModel(
                host,
                SshFactoryWithOneConnection(),
                filesFactory: sftpFactory);
            try
            {
                await session.ConnectAsync();
                await WaitUntilAsync(
                    () => session.Files is { Pane.IsReady: true },
                    "The first file dock connection did not become ready.");

                await session.CloseFileDockCommand.ExecuteAsync(null);
                await WaitUntilAsync(
                    () => !session.IsFileDockVisible,
                    "Hiding the file dock did not update visibility.");

                var generation = session.Generation;
                session.EnsureFileDockForConnectedGeneration(generation);
                await Task.Delay(100);
                Dispatcher.UIThread.RunJobs();

                Assert.IsFalse(session.IsFileDockVisible);
                Assert.IsFalse(firstRemote.IsDisposed);
                Assert.AreEqual(1, sftpFactory.ConnectCount);

                await session.ToggleFilesCommand.ExecuteAsync(null);
                await WaitUntilAsync(
                    () => session.IsFileDockVisible &&
                          session.Files is { Pane.IsReady: true },
                    "Showing the file dock did not restore the ready pane.");

                Assert.AreEqual(1, sftpFactory.ConnectCount);
                Assert.IsFalse(firstRemote.IsDisposed);
            }
            finally
            {
                await session.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task ClosingDock_CancelsUnansweredSftpInteraction()
    {
        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var host = CreateHost(
                "Cancel SFTP prompt",
                "192.0.2.133",
                openFiles: true,
                startupPath: "/srv/app");
            var remote = new UiSftpDirectorySession();
            var sftpFactory = new UiSftpConnectionFactory();
            sftpFactory.Enqueue(async (requestHost, interaction, token) =>
            {
                await interaction.RequestCredentialAsync(
                    new SshCredentialRequest(
                        requestHost,
                        SshCredentialKind.Password),
                    token);
                return remote;
            });
            sftpFactory.Enqueue(async (requestHost, interaction, token) =>
            {
                await interaction.RequestCredentialAsync(
                    new SshCredentialRequest(
                        requestHost,
                        SshCredentialKind.Password),
                    token);
                return remote;
            });
            var session = new SshSessionTabViewModel(
                host,
                SshFactoryWithOneConnection(),
                filesFactory: sftpFactory);
            try
            {
                await session.ConnectAsync();
                await WaitUntilAsync(
                    () => session.Files is
                    {
                        Pane.Interaction.HasOpenDialog: true,
                    },
                    "The SFTP credential interaction did not open.");

                await session.CloseFileDockCommand.ExecuteAsync(null);
                await WaitUntilAsync(
                    () => !session.IsFileDockVisible &&
                          session.Files is
                          {
                              Pane.IsPending: true,
                              Pane.Interaction.HasOpenDialog: false,
                          },
                    "Closing the dock did not cancel the unanswered SFTP interaction.");
                Assert.IsTrue(session.IsConnected);

                var reopenTask =
                    session.ToggleFilesCommand.ExecuteAsync(null);
                await WaitUntilAsync(
                    () => session.IsFileDockVisible &&
                          session.Files is
                          {
                              Pane.Interaction.HasOpenDialog: true,
                          },
                    "Reopening the dock did not ask for SFTP credentials again.");
                await session.CloseFileDockCommand.ExecuteAsync(null);
                await WaitUntilAsync(
                    () => !session.IsFileDockVisible &&
                          session.Files is
                          {
                              Pane.IsPending: true,
                              Pane.Interaction.HasOpenDialog: false,
                          },
                    "Closing the reopened dock did not cancel the SFTP interaction.");
                await reopenTask.WaitAsync(TimeSpan.FromSeconds(5));
            }
            finally
            {
                await session.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task ClosingDockBeforeCredentialPrompt_PreventsHiddenInteraction()
    {
        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var host = CreateHost(
                "Cancel before prompt",
                "192.0.2.134",
                openFiles: true,
                startupPath: "/srv/app");
            var remote = new UiSftpDirectorySession();
            var sftpFactory = new UiSftpConnectionFactory();
            sftpFactory.Enqueue(async (requestHost, interaction, token) =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return remote;
            });
            var session = new SshSessionTabViewModel(
                host,
                SshFactoryWithOneConnection(),
                filesFactory: sftpFactory);
            try
            {
                await session.ConnectAsync();
                await WaitUntilAsync(
                    () => session.Files is { Pane.IsLoading: true },
                    "The SFTP connection did not start.");

                await session.CloseFileDockCommand.ExecuteAsync(null);

                Assert.IsFalse(session.IsFileDockVisible);
                Assert.IsTrue(session.Files!.Pane.IsPending);
                Assert.IsFalse(session.Files.Pane.Interaction.HasOpenDialog);
                await Task.Delay(50);
                Dispatcher.UIThread.RunJobs();
                Assert.IsFalse(session.Files.Pane.Interaction.HasOpenDialog);
            }
            finally
            {
                await session.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task RejectedSftp_LeavesConnectedShellAcceptingInput()
    {
        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var host = CreateHost(
                "Shell without files",
                "192.0.2.130",
                openFiles: true,
                startupPath: "/srv/app");
            var channel = new FakeSshTerminalChannel();
            var sshFactory = new UiSshConnectionFactory();
            sshFactory.EnqueueConnection(
                new FakeSshSessionConnection(channel));
            var sftpFactory = new UiSftpConnectionFactory();
            sftpFactory.EnqueueFailure(
                new HostConnectionException(
                    HostConnectionError.Protocol,
                    "The server rejected the SFTP subsystem."));
            var session = new SshSessionTabViewModel(
                host,
                sshFactory,
                filesFactory: sftpFactory);
            try
            {
                await session.ConnectAsync();
                await WaitUntilAsync(
                    () => session.Files is { Pane.HasError: true },
                    "The rejected SFTP subsystem was not surfaced.");

                Assert.IsTrue(session.IsConnected);
                Assert.IsNotNull(session.ActivePane);
                await session.SendTextInputAsync(
                    session.ActivePane,
                    "echo shell-alive\n");

                Assert.AreEqual(
                    "echo shell-alive\n",
                    Encoding.UTF8.GetString(channel.Writes[^1]));
                Assert.IsTrue(session.IsConnected);
            }
            finally
            {
                await session.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task SftpFailure_IsVisibleAndLeavesShellConnected()
    {
        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var host = CreateHost(
                "No subsystem",
                "192.0.2.122",
                openFiles: true,
                startupPath: "/srv/app");
            var sftpFactory = new UiSftpConnectionFactory();
            sftpFactory.EnqueueFailure(
                new HostConnectionException(
                    HostConnectionError.Protocol,
                    "The server rejected the SFTP subsystem."));
            var session = new SshSessionTabViewModel(
                host,
                SshFactoryWithOneConnection(),
                filesFactory: sftpFactory);
            try
            {
                await session.ConnectAsync();
                await WaitUntilAsync(
                    () => session.Files is { Pane.HasError: true },
                    "The rejected SFTP subsystem was not surfaced.");

                Assert.IsTrue(session.IsConnected);
                Assert.AreEqual(1, session.PaneCount);
                Assert.IsTrue(session.IsFileDockVisible);
                StringAssert.Contains(
                    session.Files!.Pane.ErrorTitle,
                    SftpText.ProtocolFailed);
            }
            finally
            {
                await session.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task PermissionFailure_KeepsPathAndDoesNotShowEmptyDirectory()
    {
        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var host = CreateHost(
                "Restricted files",
                "192.0.2.123",
                openFiles: true,
                startupPath: "/srv/restricted");
            var remote = new UiSftpDirectorySession
            {
                WorkingDirectory = "/srv/restricted",
            };
            remote.Fail(
                "/srv/restricted",
                new RemoteFileException(
                    RemoteFileError.PermissionDenied,
                    "Permission denied."));
            var sftpFactory = new UiSftpConnectionFactory();
            sftpFactory.EnqueueSession(remote);
            var session = new SshSessionTabViewModel(
                host,
                SshFactoryWithOneConnection(),
                filesFactory: sftpFactory);
            try
            {
                await session.ConnectAsync();
                await WaitUntilAsync(
                    () => session.Files is { Pane.HasError: true },
                    "The permission failure was not surfaced.");

                Assert.AreEqual(
                    "/srv/restricted",
                    session.Files!.Pane.CurrentPath);
                Assert.AreEqual(
                    "/srv/restricted",
                    session.Files.Pane.ErrorPath);
                Assert.AreEqual(
                    SftpText.PermissionDenied,
                    session.Files.Pane.ErrorTitle);
                Assert.AreEqual(
                    0,
                    session.Files.Pane.VisibleFiles.Count);
                Assert.IsTrue(session.IsConnected);
            }
            finally
            {
                await session.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task DirectoryTree_LoadsOneLevelAtATimeAndSkipsLinks()
    {
        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var host = CreateHost(
                "Lazy tree",
                "192.0.2.124",
                openFiles: true,
                startupPath: "/home/ops");
            var remote = new UiSftpDirectorySession
            {
                WorkingDirectory = "/home/ops",
            };
            remote.SetEntries(
                "/home/ops",
                DirectoryEntryFor("/home/ops/config.d", "config.d"),
                Link("/home/ops/linked-dir", "linked-dir"),
                FileEntryFor("/home/ops/README.md", "README.md", 64));
            remote.SetEntries(
                "/",
                DirectoryEntryFor("/home", "home"),
                Link("/root-link", "root-link"));
            remote.SetEntries(
                "/home",
                DirectoryEntryFor("/home/ops", "ops"));
            remote.SetEntries(
                "/home/ops/config.d",
                DirectoryEntryFor("/home/ops/config.d/nested", "nested"));
            var sftpFactory = new UiSftpConnectionFactory();
            sftpFactory.EnqueueSession(remote);
            var session = new SshSessionTabViewModel(
                host,
                SshFactoryWithOneConnection(),
                filesFactory: sftpFactory);
            try
            {
                await session.ConnectAsync();
                await WaitUntilAsync(
                    () => session.Files is
                    {
                        Pane.IsReady: true,
                        Root.IsLoaded: true,
                    },
                    "The root tree level did not load.");

                var files = session.Files!;
                Assert.AreEqual(1, files.Root.Children.Count);
                Assert.AreEqual("home", files.Root.Children[0].Name);
                Assert.AreEqual(0, remote.ListCallCount("/home"));

                var home = files.Root.Children[0];
                await files.ExpandNodeAsync(home);
                Assert.AreEqual(1, home.Children.Count);
                Assert.AreEqual("ops", home.Children[0].Name);
                Assert.AreEqual(0, remote.ListCallCount("/home/ops/config.d"));

                var ops = home.Children[0];
                await files.ExpandNodeAsync(ops);
                Assert.IsTrue(
                    ops.Children.Any(node => node.Name == "config.d"));
                Assert.IsFalse(
                    ops.Children.Any(node => node.Name == "linked-dir"));
                Assert.AreEqual(0, remote.ListCallCount("/home/ops/config.d"));

                var config = ops.Children.Single(
                    node => node.Name == "config.d");
                await files.ExpandNodeAsync(config);
                Assert.AreEqual(1, remote.ListCallCount("/home/ops/config.d"));
                Assert.AreEqual(1, config.Children.Count);
            }
            finally
            {
                await session.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task DirectoryTree_ShowsLoadFailureInsteadOfEmptyDirectory()
    {
        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var host = CreateHost(
                "Tree failure",
                "192.0.2.131",
                openFiles: true,
                startupPath: "/srv/app");
            var remote = new UiSftpDirectorySession
            {
                WorkingDirectory = "/srv/app",
            };
            remote.SetEntries(
                "/srv/app",
                FileEntryFor("/srv/app/readme.md", "readme.md", 10));
            remote.Fail(
                "/",
                new RemoteFileException(
                    RemoteFileError.PermissionDenied,
                    "Permission denied."));
            var sftpFactory = new UiSftpConnectionFactory();
            sftpFactory.EnqueueSession(remote);
            var session = new SshSessionTabViewModel(
                host,
                SshFactoryWithOneConnection(),
                filesFactory: sftpFactory);
            try
            {
                await session.ConnectAsync();
                await WaitUntilAsync(
                    () => session.Files is
                    {
                        Pane.IsReady: true,
                        Root.HasLoadError: true,
                    },
                    "The directory tree failure was not surfaced.");

                Assert.AreEqual(0, session.Files!.Root.Children.Count);
                StringAssert.Contains(
                    session.Files.Root.LoadError,
                    SftpText.PermissionDenied);
                Assert.AreEqual(
                    1,
                    session.Files.Pane.VisibleFiles.Count);
            }
            finally
            {
                await session.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task TwoSessions_KeepIndependentFileState()
    {
        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var firstRemote = new UiSftpDirectorySession();
            firstRemote.SetEntries(
                "/one",
                FileEntryFor("/one/one.txt", "one.txt", 1));
            var secondRemote = new UiSftpDirectorySession();
            secondRemote.SetEntries(
                "/two",
                FileEntryFor("/two/two.txt", "two.txt", 1));
            var sftpFactory = new UiSftpConnectionFactory();
            sftpFactory.EnqueueSession(firstRemote);
            sftpFactory.EnqueueSession(secondRemote);
            var sshFactory = new UiSshConnectionFactory();
            sshFactory.EnqueueConnection(
                new FakeSshSessionConnection(new FakeSshTerminalChannel()));
            sshFactory.EnqueueConnection(
                new FakeSshSessionConnection(new FakeSshTerminalChannel()));
            var first = new SshSessionTabViewModel(
                CreateHost(
                    "First",
                    "192.0.2.125",
                    openFiles: true,
                    startupPath: "/one"),
                sshFactory,
                filesFactory: sftpFactory);
            var second = new SshSessionTabViewModel(
                CreateHost(
                    "Second",
                    "192.0.2.126",
                    openFiles: true,
                    startupPath: "/two"),
                sshFactory,
                filesFactory: sftpFactory);
            try
            {
                await first.ConnectAsync();
                await second.ConnectAsync();
                await WaitUntilAsync(
                    () => first.Files is { Pane.IsReady: true } &&
                          second.Files is { Pane.IsReady: true },
                    "Both file docks did not become ready.");

                Assert.AreNotSame(first.Files, second.Files);
                Assert.AreNotSame(
                    first.Files!.Pane,
                    second.Files!.Pane);
                Assert.AreEqual("/one", first.Files.Pane.CurrentPath);
                Assert.AreEqual("/two", second.Files.Pane.CurrentPath);
                Assert.AreEqual(
                    "one.txt",
                    first.Files.Pane.VisibleFiles[0].Name);
                Assert.AreEqual(
                    "two.txt",
                    second.Files.Pane.VisibleFiles[0].Name);

                await first.CloseFileDockCommand.ExecuteAsync(null);
                await WaitUntilAsync(
                    () => !first.IsFileDockVisible,
                    "The first file dock did not close.");
                Assert.IsTrue(second.IsFileDockVisible);
                Assert.IsTrue(second.Files.Pane.IsReady);
            }
            finally
            {
                await first.DisposeAsync();
                await second.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task ShellDisconnect_ReleasesRemoteOnlyPane()
    {
        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var host = CreateHost(
                "Disconnect files",
                "192.0.2.127",
                openFiles: true,
                startupPath: "/home/ops");
            var remote = new UiSftpDirectorySession
            {
                WorkingDirectory = "/home/ops",
            };
            remote.SetEntries(
                "/home/ops",
                FileEntryFor("/home/ops/readme.md", "readme.md", 10));
            var sftpFactory = new UiSftpConnectionFactory();
            sftpFactory.EnqueueSession(remote);
            var dock = new SshFileDockViewModel(host, sftpFactory);
            try
            {
                await dock.EnsureOpenAsync(7);
                await WaitUntilAsync(
                    () => dock.Pane.IsReady,
                    "The file dock did not become ready.");

                await dock.ResetAsync();

                Assert.IsTrue(remote.IsDisposed);
                Assert.IsTrue(dock.Pane.IsPending);
                Assert.IsFalse(dock.Root.IsLoaded);
            }
            finally
            {
                await dock.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task ResetForOldGeneration_DoesNotCloseNewerSession()
    {
        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var host = CreateHost(
                "Generation reset",
                "192.0.2.135",
                openFiles: true,
                startupPath: "/srv/app");
            var firstRemote = new UiSftpDirectorySession();
            firstRemote.SetEntries(
                "/srv/app",
                FileEntryFor("/srv/app/before.txt", "before.txt", 1));
            var secondRemote = new UiSftpDirectorySession();
            secondRemote.SetEntries(
                "/srv/app",
                FileEntryFor("/srv/app/after.txt", "after.txt", 2));
            var releaseOpen = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var sftpFactory = new UiSftpConnectionFactory();
            sftpFactory.EnqueueSession(firstRemote);
            sftpFactory.Enqueue(async (_, _, _) =>
            {
                await releaseOpen.Task;
                return secondRemote;
            });
            var dock = new SshFileDockViewModel(host, sftpFactory);
            try
            {
                await dock.EnsureOpenAsync(1);
                await WaitUntilAsync(
                    () => dock.Pane.IsReady,
                    "The first SFTP generation did not become ready.");

                var open = dock.EnsureOpenAsync(2);
                var staleReset = dock.ResetAsync(1);
                releaseOpen.TrySetResult();
                await open.WaitAsync(TimeSpan.FromSeconds(5));
                await staleReset.WaitAsync(TimeSpan.FromSeconds(5));

                Assert.IsTrue(dock.Pane.IsReady);
                Assert.IsFalse(secondRemote.IsDisposed);
                Assert.AreEqual(
                    "after.txt",
                    dock.Pane.VisibleFiles[0].Name);
            }
            finally
            {
                releaseOpen.TrySetResult();
                await dock.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task ResetFailure_UsesLocalizedCloseReason()
    {
        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var host = CreateHost(
                "Close failure",
                "192.0.2.137",
                openFiles: true,
                startupPath: "/srv/app");
            var remote = new UiSftpDirectorySession();
            remote.SetEntries(
                "/srv/app",
                FileEntryFor("/srv/app/readme.md", "readme.md", 10));
            var sftpFactory = new UiSftpConnectionFactory();
            sftpFactory.EnqueueSession(remote);
            var dock = new SshFileDockViewModel(host, sftpFactory);
            try
            {
                await dock.EnsureOpenAsync(7);
                await WaitUntilAsync(
                    () => dock.Pane.IsReady,
                    "The file dock did not become ready.");

                remote.DisposeGate = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                remote.DisposeGate.SetException(
                    new IOException("raw close detail"));
                await dock.ResetAsync(7);

                Assert.AreEqual(SftpText.CloseSessionFailed, dock.Notice);
                Assert.IsFalse(
                    dock.Notice!.Contains(
                        "raw close detail",
                        StringComparison.Ordinal));
            }
            finally
            {
                remote.DisposeGate?.TrySetResult();
                await dock.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task Reconnect_DoesNotWaitForOldSftpRelease()
    {
        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var host = CreateHost(
                "Slow SFTP release",
                "192.0.2.136",
                openFiles: true,
                startupPath: "/srv/app");
            var sshFactory = new UiSshConnectionFactory();
            sshFactory.EnqueueConnection(
                new FakeSshSessionConnection(new FakeSshTerminalChannel()));
            var firstRemote = new UiSftpDirectorySession();
            firstRemote.SetEntries(
                "/srv/app",
                FileEntryFor("/srv/app/before.txt", "before.txt", 1));
            var secondRemote = new UiSftpDirectorySession();
            secondRemote.SetEntries(
                "/srv/app",
                FileEntryFor("/srv/app/after.txt", "after.txt", 2));
            var sftpFactory = new UiSftpConnectionFactory();
            sftpFactory.EnqueueSession(firstRemote);
            var session = new SshSessionTabViewModel(
                host,
                sshFactory,
                filesFactory: sftpFactory);
            try
            {
                await session.ConnectAsync();
                await WaitUntilAsync(
                    () => session.Files is { Pane.IsReady: true },
                    "The first SFTP generation did not become ready.");

                firstRemote.DisposeGate = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                await GetRuntime(session).DisconnectAsync();
                await WaitUntilAsync(
                    () => firstRemote.IsDisposed,
                    "The disconnected SFTP session was not released.");

                sshFactory.EnqueueConnection(
                    new FakeSshSessionConnection(
                        new FakeSshTerminalChannel()));
                sftpFactory.EnqueueSession(secondRemote);
                await session
                    .ReconnectCommand.ExecuteAsync(null)
                    .WaitAsync(TimeSpan.FromSeconds(5));

                Assert.IsTrue(session.IsConnected);
                Assert.AreEqual(1, sftpFactory.ConnectCount);

                firstRemote.DisposeGate.TrySetResult();
                await WaitUntilAsync(
                    () => sftpFactory.ConnectCount == 2 &&
                          session.Files is { Pane.IsReady: true },
                    "The new SFTP generation did not become ready.");
                Assert.AreEqual(
                    "after.txt",
                    session.Files!.Pane.VisibleFiles[0].Name);
            }
            finally
            {
                firstRemote.DisposeGate?.TrySetResult();
                await session.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task Reconnect_ReleasesOldGenerationAndAutoOpensNewOne()
    {
        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var host = CreateHost(
                "Reconnect files",
                "192.0.2.132",
                openFiles: true,
                startupPath: "/srv/app");
            var sshFactory = SshFactoryWithOneConnection();
            var firstRemote = new UiSftpDirectorySession();
            firstRemote.SetEntries(
                "/srv/app",
                FileEntryFor("/srv/app/before.txt", "before.txt", 1));
            var secondRemote = new UiSftpDirectorySession();
            secondRemote.SetEntries(
                "/srv/app",
                FileEntryFor("/srv/app/after.txt", "after.txt", 2));
            var sftpFactory = new UiSftpConnectionFactory();
            sftpFactory.EnqueueSession(firstRemote);
            var session = new SshSessionTabViewModel(
                host,
                sshFactory,
                filesFactory: sftpFactory);
            try
            {
                await session.ConnectAsync();
                await WaitUntilAsync(
                    () => session.Files is { Pane.IsReady: true },
                    "The first generation file dock did not become ready.");
                var firstGeneration = session.Generation;

                await GetRuntime(session).DisconnectAsync();
                await WaitUntilAsync(
                    () => session.State == SshSessionState.Disconnected &&
                          firstRemote.IsDisposed &&
                          session.Files is { Pane.IsPending: true },
                    "The first SFTP generation was not released.");
                Assert.IsFalse(session.IsFileDockVisible);

                sshFactory.EnqueueConnection(
                    new FakeSshSessionConnection(
                        new FakeSshTerminalChannel()));
                sftpFactory.EnqueueSession(secondRemote);
                await session.ReconnectCommand.ExecuteAsync(null);
                await WaitUntilAsync(
                    () => session.IsConnected &&
                          session.Files is { Pane.IsReady: true },
                    "The new SFTP generation did not open.");

                Assert.AreEqual(firstGeneration + 1, session.Generation);
                Assert.AreEqual(2, sftpFactory.ConnectCount);
                Assert.AreEqual(
                    "after.txt",
                    session.Files!.Pane.VisibleFiles[0].Name);
            }
            finally
            {
                await session.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task RemoteOnlyPane_DoesNotProvideLocalFallback()
    {
        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var host = CreateHost(
                "Remote only",
                "192.0.2.128",
                openFiles: false,
                startupPath: "/");
            var dock = new SshFileDockViewModel(
                host,
                new UiSftpConnectionFactory());
            try
            {
                await Assert.ThrowsExactlyAsync<InvalidOperationException>(
                    () => dock.Pane.OpenLocalAsync());
            }
            finally
            {
                await dock.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task FileOperationSnapshot_ExpiresOnNavigationReconnectAndDispose()
    {
        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var host = CreateHost(
                "Context host",
                "192.0.2.216",
                openFiles: true,
                startupPath: "/one");
            var first = new UiSftpDirectorySession
            {
                WorkingDirectory = "/one",
            };
            first.SetEntries(
                "/one",
                FileEntryFor("/one/one.txt", "one.txt", 10));
            first.SetEntries(
                "/two",
                FileEntryFor("/two/two.txt", "two.txt", 20));
            var second = new UiSftpDirectorySession
            {
                WorkingDirectory = "/one",
            };
            second.SetEntries(
                "/one",
                FileEntryFor("/one/new.txt", "new.txt", 30));
            var factory = new UiSftpConnectionFactory();
            factory.EnqueueSession(first);
            factory.EnqueueSession(second);
            var queue = new RecordingTransferQueue();
            var interaction = new SshConnectionInteractionViewModel();
            var dock = new SshFileDockViewModel(
                host,
                factory,
                queue,
                interaction);
            try
            {
                await dock.EnsureOpenAsync(1);
                await WaitUntilAsync(
                    () => dock.Pane.IsReady,
                    "The file dock did not become ready.");
                dock.Pane.SelectedItems.Add(dock.Pane.VisibleFiles[0]);
                var navigationContext =
                    dock.CaptureFileOperationContext();
                Assert.IsTrue(
                    dock.IsFileOperationContextCurrent(
                        navigationContext));
                Assert.IsTrue(
                    dock.TryEnqueueFileOperationDownloads(
                        navigationContext,
                        Path.GetTempPath()));
                Assert.AreEqual(1, queue.Requests.Count);
                Assert.AreEqual(
                    "/one/one.txt",
                    queue.Requests[0].SourcePath);

                await dock.Pane.NavigateAsync("/two");
                Assert.IsFalse(
                    dock.IsFileOperationContextCurrent(
                        navigationContext));
                Assert.IsFalse(
                    dock.TryEnqueueFileOperationDownloads(
                        navigationContext,
                        Path.GetTempPath()));
                Assert.AreEqual(1, queue.Requests.Count);

                await dock.Pane.NavigateAsync("/one");
                dock.Pane.SelectedItems.Add(dock.Pane.VisibleFiles[0]);
                var reconnectContext =
                    dock.CaptureFileOperationContext();
                Assert.IsTrue(
                    dock.IsFileOperationContextCurrent(
                        reconnectContext));

                await dock.ResetAsync(1);
                Assert.IsFalse(
                    dock.IsFileOperationContextCurrent(
                        reconnectContext));
                await dock.EnsureOpenAsync(2);
                await WaitUntilAsync(
                    () => dock.Pane.IsReady &&
                          dock.Pane.VisibleFiles[0].Name == "new.txt",
                    "The reconnected file dock did not become ready.");
                Assert.IsFalse(
                    dock.IsFileOperationContextCurrent(
                        reconnectContext));

                dock.Pane.SelectedItems.Add(dock.Pane.VisibleFiles[0]);
                var disposeContext =
                    dock.CaptureFileOperationContext();
                Assert.IsTrue(
                    dock.IsFileOperationContextCurrent(disposeContext));
                await dock.DisposeAsync();
                Assert.IsFalse(
                    dock.IsFileOperationContextCurrent(disposeContext));
                Assert.IsFalse(
                    dock.TryEnqueueFileOperationDownloads(
                        disposeContext,
                        Path.GetTempPath()));
                Assert.AreEqual(1, queue.Requests.Count);
            }
            finally
            {
                await dock.DisposeAsync();
                interaction.Dispose();
            }
        });
    }

    [TestMethod]
    public async Task FileContextMenu_UsesRealPointerKeyboardAndBlankSources()
    {
        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var host = CreateHost(
                "Menu host",
                "192.0.2.217",
                openFiles: true,
                startupPath: "/one");
            var remote = new UiSftpDirectorySession
            {
                WorkingDirectory = "/one",
            };
            remote.SetEntries(
                "/one",
                FileEntryFor("/one/one.txt", "one.txt", 10),
                FileEntryFor("/one/two.txt", "two.txt", 20));
            var factory = new UiSftpConnectionFactory();
            factory.EnqueueSession(remote);
            var queue = new RecordingTransferQueue();
            var interaction = new SshConnectionInteractionViewModel();
            var dock = new SshFileDockViewModel(
                host,
                factory,
                queue,
                interaction);
            var view = new SshFileDockView
            {
                DataContext = dock,
            };
            var hostElement = new Grid
            {
                Children = { view },
            };
            var window = new Window
            {
                Width = 900,
                Height = 600,
                Content = hostElement,
            };
            Arc.MenuSurface? surface = null;
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                await dock.EnsureOpenAsync(1);
                await WaitUntilAsync(
                    () => dock.Pane.IsReady &&
                          HasText(
                              view.FileTableControl,
                              "one.txt") &&
                          HasText(
                              view.FileTableControl,
                              "two.txt"),
                    "The file rows did not render.");
                var table = view.FileTableControl;
                var one = dock.Pane.VisibleFiles.Single(
                    file => file.Name == "one.txt");
                var two = dock.Pane.VisibleFiles.Single(
                    file => file.Name == "two.txt");
                var oneRow = table.GetVisualDescendants()
                    .OfType<Control>()
                    .First(control =>
                        ReferenceEquals(control.DataContext, one));
                surface = Arc.ContextMenu.GetMenu(table);
                Assert.IsNotNull(surface);
                Assert.AreEqual(0, surface.Items.Count);
                var menuOpened = 0;
                surface.Opened += (_, _) => menuOpened++;

                dock.Pane.SelectedItems.Add(two);
                var openedBefore = menuOpened;
                var rowPoint = CenterInWindow(window, oneRow);
                window.MouseDown(
                    rowPoint,
                    MouseButton.Right,
                    RawInputModifiers.RightMouseButton);
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(
                    0,
                    surface.Items.Count,
                    "The menu was populated before the popup opened.");
                window.MouseUp(
                    rowPoint,
                    MouseButton.Right,
                    RawInputModifiers.None);
                await WaitUntilAsync(
                    () => surface.Items.Count == 10 &&
                          menuOpened > openedBefore,
                    "The real right-click did not open the file menu.");
                CollectionAssert.AreEqual(
                    new[] { one },
                    dock.Pane.SelectedItems.ToArray());
                Assert.AreEqual(
                    9,
                    surface.Items.OfType<Arc.MenuEntry>().Count());
                CollectionAssert.AreEqual(
                    new object?[]
                    {
                        SftpText.Open,
                        SftpText.DownloadTo,
                        SftpText.Rename,
                        SftpText.Permissions,
                        SftpText.CopyPath,
                        SftpText.Delete,
                        SftpText.NewFolder,
                        SftpText.UploadMenu,
                        SftpText.Refresh,
                    },
                    surface.Items
                        .OfType<Arc.MenuEntry>()
                        .Select(entry => entry.Header)
                        .ToArray());
                Assert.IsInstanceOfType<Arc.MenuEntrySeparator>(
                    surface.Items[6]);
                Assert.IsTrue(
                    Entry(surface, SftpText.DownloadTo).IsEnabled);
                Assert.IsFalse(
                    Entry(surface, SftpText.UploadMenu).IsEnabled);
                Assert.AreSame(
                    Arc.ArcIcons.Download,
                    Entry(surface, SftpText.DownloadTo).Icon);
                Assert.AreSame(
                    Arc.ArcIcons.Lock,
                    Entry(surface, SftpText.Permissions).Icon);

                var previousFirst = surface.Items[0];
                surface.Close(false);
                dock.Pane.SelectedItems.Add(two);
                openedBefore = menuOpened;
                await WaitUntilAsync(
                    () => !surface.IsOpen,
                    "The file menu did not close.");
                RightClick(window, oneRow);
                await WaitUntilAsync(
                    () => surface.Items.Count == 10 &&
                          !ReferenceEquals(surface.Items[0], previousFirst) &&
                          menuOpened > openedBefore,
                    "The multi-selection menu did not reopen.");
                CollectionAssert.AreEqual(
                    new[] { one, two },
                    dock.Pane.SelectedItems.ToArray());

                previousFirst = surface.Items[0];
                surface.Close(false);
                openedBefore = menuOpened;
                await WaitUntilAsync(
                    () => !surface.IsOpen,
                    "The multi-selection menu did not close.");
                var blankPoint = new Point(
                    table.Bounds.Width / 2,
                    table.Bounds.Height - 4);
                var blankInWindow = table.TranslatePoint(
                    blankPoint,
                    window);
                Assert.IsNotNull(blankInWindow);
                window.MouseDown(
                    blankInWindow.Value,
                    MouseButton.Right,
                    RawInputModifiers.RightMouseButton);
                window.MouseUp(
                    blankInWindow.Value,
                    MouseButton.Right,
                    RawInputModifiers.None);
                await WaitUntilAsync(
                    () => surface.Items.Count == 3 &&
                          !ReferenceEquals(surface.Items[0], previousFirst) &&
                          menuOpened > openedBefore,
                    "The blank right-click did not open the file menu.");
                Assert.AreEqual(0, dock.Pane.SelectedItems.Count);
                CollectionAssert.AreEqual(
                    new object?[]
                    {
                        SftpText.NewFolder,
                        SftpText.UploadMenu,
                        SftpText.Refresh,
                    },
                    surface.Items
                        .OfType<Arc.MenuEntry>()
                        .Select(entry => entry.Header)
                        .ToArray());

                previousFirst = surface.Items[0];
                surface.Close(false);
                openedBefore = menuOpened;
                await WaitUntilAsync(
                    () => !surface.IsOpen,
                    "The blank menu did not close.");
                dock.Pane.FilterText = "two";
                Dispatcher.UIThread.RunJobs();
                await WaitUntilAsync(
                    () => dock.Pane.VisibleFiles.Count == 1 &&
                          HasText(table, "two.txt") &&
                          !HasText(table, "one.txt"),
                    "The table did not switch to a single visible row.");
                blankInWindow = table.TranslatePoint(blankPoint, window);
                Assert.IsNotNull(blankInWindow);
                window.MouseDown(
                    blankInWindow.Value,
                    MouseButton.Right,
                    RawInputModifiers.RightMouseButton);
                window.MouseUp(
                    blankInWindow.Value,
                    MouseButton.Right,
                    RawInputModifiers.None);
                await WaitUntilAsync(
                    () => surface.Items.Count == 3 &&
                          !ReferenceEquals(surface.Items[0], previousFirst) &&
                          menuOpened > openedBefore,
                    "The single-row blank right-click selected the row.");
                Assert.AreEqual(0, dock.Pane.SelectedItems.Count);

                previousFirst = surface.Items[0];
                surface.Close(false);
                openedBefore = menuOpened;
                await WaitUntilAsync(
                    () => !surface.IsOpen,
                    "The single-row blank menu did not close.");
                dock.Pane.FilterText = string.Empty;
                Dispatcher.UIThread.RunJobs();
                await WaitUntilAsync(
                    () => dock.Pane.VisibleFiles.Count == 2 &&
                          HasText(table, "one.txt") &&
                          HasText(table, "two.txt"),
                    "The file filter did not reset.");
                dock.Pane.SelectedItems.Add(one);
                Dispatcher.UIThread.RunJobs();
                var keyboardRow = table.GetVisualDescendants()
                    .OfType<Control>()
                    .First(control =>
                        control.GetType().Name == "TableRow" &&
                        control.GetVisualDescendants()
                            .OfType<StyledElement>()
                            .Any(element =>
                                ReferenceEquals(
                                    element.DataContext,
                                    one)));
                Assert.IsTrue(keyboardRow.Focus());
                var shiftF10Seen = false;
                table.KeyDown += (_, e) =>
                {
                    shiftF10Seen |=
                        e.Key == Key.F10 &&
                        e.KeyModifiers.HasFlag(KeyModifiers.Shift);
                };
                window.KeyPress(
                    Key.F10,
                    RawInputModifiers.Shift,
                    PhysicalKey.F10,
                    string.Empty);
                window.KeyRelease(
                    Key.F10,
                    RawInputModifiers.Shift,
                    PhysicalKey.F10,
                    string.Empty);
                Dispatcher.UIThread.RunJobs();
                Assert.IsTrue(
                    shiftF10Seen,
                    "Shift+F10 did not reach the focused file table.");
                RaiseContextRequested(table);
                await WaitUntilAsync(
                    () => surface.Items.Count == 10 &&
                          !ReferenceEquals(surface.Items[0], previousFirst) &&
                          menuOpened > openedBefore,
                    "Shift+F10 did not open the file menu.");
                CollectionAssert.AreEqual(
                    new[] { one },
                    dock.Pane.SelectedItems.ToArray());
            }
            finally
            {
                surface?.Close(false);
                window.Close();
                Dispatcher.UIThread.RunJobs();
                view.Dispose();
                await dock.DisposeAsync();
                interaction.Dispose();
            }
        });
    }

    [TestMethod]
    public async Task FileDock_ShrinkingDirectoryCanReattachBeforeNextLayout()
    {
        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var host = CreateHost("Delete folder", "192.0.2.230", openFiles: true, startupPath: "/work");
            var remote = new UiSftpDirectorySession { WorkingDirectory = "/work" };
            var keep = FileEntryFor("/work/keep.txt", "keep.txt", 10);
            remote.SetEntries("/", DirectoryEntryFor("/work", "work"));
            remote.SetEntries("/work", DirectoryEntryFor("/work/folder", "folder"), keep);
            var factory = new UiSftpConnectionFactory();
            factory.EnqueueSession(remote);
            await using var dock = new SshFileDockViewModel(host, factory,
                fileOperations: new SftpFileOperations(new FileCopier()));
            var view = new SshFileDockView { DataContext = dock };
            var window = new Window { Width = 900, Height = 500, Content = view };
            try
            {
                window.Show();
                await dock.EnsureOpenAsync(1);
                await WaitUntilAsync(() => HasText(view.FileTableControl, "keep.txt"), "Missing initial rows.");
                var work = dock.Root.Children.Single();
                await dock.ExpandNodeAsync(work);
                Assert.AreEqual("folder", work.Children.Single().Name);
                dock.Pane.SelectedItems.Add(dock.Pane.VisibleFiles.Single(item => item.IsDirectory));
                remote.SetEntries("/work", keep);
                await dock.Pane.ReloadAsync();
                window.Content = null;
                window.Content = view;
                await WaitUntilAsync(() => HasText(view.FileTableControl, "keep.txt") &&
                    !HasText(view.FileTableControl, "folder"), "Deleted folder is still displayed.");
                Assert.IsTrue(dock.Pane.IsReady);
                Assert.IsEmpty(work.Children);
                Assert.IsEmpty(dock.Pane.SelectedItems);
                dock.Pane.FilterText = "missing";
                window.Content = null;
                window.Content = view;
                dock.Pane.FilterText = "";
                dock.Pane.SelectedItems.Add(dock.Pane.VisibleFiles.Single());
                Assert.AreEqual(1, view.FileTableControl.SelectedItems!.Count);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [TestMethod]
    public async Task FileContextMenu_RenamesDeletesFilesAndDirectories()
    {
        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var host = CreateHost(
                "File actions",
                "192.0.2.230",
                openFiles: true,
                startupPath: "/work");
            var remote = new UiSftpDirectorySession
            {
                WorkingDirectory = "/work",
            };
            remote.SetEntries(
                "/work",
                FileEntryFor("/work/one.txt", "one.txt", 10),
                FileEntryFor("/work/two.txt", "two.txt", 20),
                DirectoryEntryFor("/work/tools", "tools"));
            remote.SetFile("/work/one.txt", 1, 2, 3, 4, 5);
            var factory = new UiSftpConnectionFactory();
            factory.EnqueueSession(remote);
            var dock = new SshFileDockViewModel(
                host,
                factory,
                fileOperations: new SftpFileOperations(new FileCopier()));
            var prompt = new UiFileOperationPrompt();
            var view = new SshFileDockView
            {
                DataContext = dock,
                FileOperationPrompt = prompt,
            };
            var window = new Window
            {
                Width = 900,
                Height = 600,
                Content = new Grid
                {
                    Children = { view },
                },
            };
            Arc.MenuSurface? surface = null;
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                await dock.EnsureOpenAsync(1);
                await WaitUntilAsync(
                    () => dock.Pane.IsReady &&
                          dock.Pane.VisibleFiles.Count == 3,
                    "The writable file rows did not render.");
                surface = Arc.ContextMenu.GetMenu(view.FileTableControl);
                Assert.IsNotNull(surface);
                var menu = surface;

                var one = dock.Pane.VisibleFiles.Single(
                    file => file.Name == "one.txt");
                await SelectFileRowAsync(
                    window,
                    view.FileTableControl,
                    one,
                    RawInputModifiers.None,
                    () =>
                        dock.Pane.SelectedItems.Count == 1 &&
                        dock.Pane.SelectedItems.Contains(one),
                    "The first file row was not selected.");
                prompt.RenameName = "one-renamed.txt";
                await RaiseMenuAsync(
                    menu,
                    () => RaiseContextRequested(view.FileTableControl),
                    () => Entry(menu, SftpText.Rename).IsEnabled,
                    "The writable file menu did not open.");
                Entry(menu, SftpText.Rename).PerformClick();
                await WaitUntilAsync(
                    () =>
                        dock.Pane.IsReady &&
                        remote.Renames.Any(rename =>
                            rename.SourcePath == "/work/one.txt" &&
                            rename.DestinationPath == "/work/one-renamed.txt" &&
                            rename.Mode == FilePublishMode.FailIfExists) &&
                        dock.Pane.VisibleFiles.Any(file =>
                            file.Name == "one-renamed.txt"),
                    "The single selected file was not renamed.");

                menu.Close(false);
                await WaitUntilAsync(
                    () => !menu.IsOpen,
                    "The rename menu did not close.");
                var two = dock.Pane.VisibleFiles.Single(
                    file => file.Name == "two.txt");
                var renamed = dock.Pane.VisibleFiles.Single(
                    file => file.Name == "one-renamed.txt");
                await SelectFileRowAsync(
                    window,
                    view.FileTableControl,
                    renamed,
                    RawInputModifiers.None,
                    () =>
                        dock.Pane.SelectedItems.Count == 1 &&
                        dock.Pane.SelectedItems.Contains(renamed),
                    "The renamed file row was not selected.");
                await SelectFileRowAsync(
                    window,
                    view.FileTableControl,
                    two,
                    RawInputModifiers.Control,
                    () =>
                        dock.Pane.SelectedItems.Count == 2 &&
                        dock.Pane.SelectedItems.Contains(renamed) &&
                        dock.Pane.SelectedItems.Contains(two),
                    "The second file row was not added to the selection.");
                await RaiseMenuAsync(
                    menu,
                    () => RaiseContextRequested(view.FileTableControl),
                    () => menu.Items.Count == 10,
                    "The multi-selection file menu did not open.");
                Assert.IsTrue(Entry(menu, SftpText.Delete).IsEnabled);
                Entry(menu, SftpText.Delete).PerformClick();
                await WaitUntilAsync(
                    () =>
                        dock.Pane.IsReady &&
                        remote.DeletedPaths.Count == 2 &&
                        dock.Pane.VisibleFiles.Count == 1,
                    "The multi-selection delete did not remove both files.");

                menu.Close(false);
                await WaitUntilAsync(
                    () => !menu.IsOpen,
                    "The delete menu did not close.");
                var tools = dock.Pane.VisibleFiles.Single(
                    file => file.Name == "tools");
                await SelectFileRowAsync(
                    window,
                    view.FileTableControl,
                    tools,
                    RawInputModifiers.None,
                    () =>
                        dock.Pane.SelectedItems.Count == 1 &&
                        dock.Pane.SelectedItems.Contains(tools),
                    "The directory row was not selected.");
                await RaiseMenuAsync(
                    menu,
                    () => RaiseContextRequested(view.FileTableControl),
                    () => menu.Items.Count == 10,
                    "The directory menu did not open.");
                Assert.IsTrue(Entry(menu, SftpText.Open).IsEnabled);
                Assert.IsTrue(Entry(menu, SftpText.Delete).IsEnabled);
                Assert.IsTrue(Entry(menu, SftpText.Rename).IsEnabled);
                prompt.RenameName = "tools-renamed";
                Entry(menu, SftpText.Rename).PerformClick();
                await WaitUntilAsync(
                    () =>
                        dock.Pane.IsReady &&
                        remote.Renames.Any(rename =>
                            rename.SourcePath == "/work/tools" &&
                            rename.DestinationPath == "/work/tools-renamed" &&
                            rename.Mode == FilePublishMode.FailIfExists) &&
                        dock.Pane.VisibleFiles.Any(file =>
                            file.Name == "tools-renamed"),
                    "The selected directory was not renamed.");

                menu.Close(false);
                await WaitUntilAsync(
                    () => !menu.IsOpen,
                    "The directory rename menu did not close.");
                var renamedTools = dock.Pane.VisibleFiles.Single(
                    file => file.Name == "tools-renamed");
                dock.Pane.ClearSelectionForContextMenu();
                dock.Pane.SelectedItems.Add(renamedTools);
                await RaiseMenuAsync(
                    menu,
                    () => RaiseContextRequested(view.FileTableControl),
                    () => Entry(menu, SftpText.Delete).IsEnabled,
                    "The renamed directory menu did not open.");
                Entry(menu, SftpText.Delete).PerformClick();
                await WaitUntilAsync(
                    () =>
                        dock.Pane.IsReady &&
                        remote.DeletedPaths.Count == 3 &&
                        dock.Pane.VisibleFiles.Count == 0,
                    "The selected directory was not deleted.");

                menu.Close(false);
                await WaitUntilAsync(
                    () => !menu.IsOpen,
                    "The directory delete menu did not close.");
                remote.SetEntries(
                    "/work",
                    DirectoryEntryFor("/work/tools", "tools"),
                    FileEntryFor("/work/refreshed.txt", "refreshed.txt", 30));
                var listCount = remote.ListCallCount("/work");
                await RaiseMenuAsync(
                    menu,
                    () => RaiseContextRequested(view.FileTableControl),
                    () => menu.Items.Count == 3,
                    "The directory menu did not reopen for refresh.");
                Entry(menu, SftpText.Refresh).PerformClick();
                await WaitUntilAsync(
                    () =>
                        remote.ListCallCount("/work") > listCount &&
                        dock.Pane.VisibleFiles.Any(file =>
                            file.Name == "refreshed.txt"),
                    "The refresh command did not reload the current pane.");
            }
            finally
            {
                surface?.Close(false);
                window.Close();
                Dispatcher.UIThread.RunJobs();
                view.Dispose();
                await dock.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task FileContextMenu_AfterNavigationOrReconnectDoesNothing()
    {
        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var host = CreateHost(
                "Stale menu host",
                "192.0.2.218",
                openFiles: true,
                startupPath: "/one");
            var first = new UiSftpDirectorySession
            {
                WorkingDirectory = "/one",
            };
            first.SetEntries(
                "/one",
                FileEntryFor("/one/one.txt", "one.txt", 10));
            first.SetEntries(
                "/two",
                FileEntryFor("/two/two.txt", "two.txt", 20));
            var second = new UiSftpDirectorySession
            {
                WorkingDirectory = "/one",
            };
            second.SetEntries(
                "/one",
                FileEntryFor("/one/new.txt", "new.txt", 30));
            var factory = new UiSftpConnectionFactory();
            factory.EnqueueSession(first);
            factory.EnqueueSession(second);
            var queue = new RecordingTransferQueue();
            var interaction = new SshConnectionInteractionViewModel();
            var dock = new SshFileDockViewModel(
                host,
                factory,
                queue,
                interaction);
            var view = new SshFileDockView
            {
                DataContext = dock,
            };
            var chooserCalls = 0;
            view.ChooseDownloadDirectory = _ =>
            {
                chooserCalls++;
                return Task.FromResult<string?>(Path.GetTempPath());
            };
            var window = new Window
            {
                Width = 900,
                Height = 600,
                Content = view,
            };
            Arc.MenuSurface? surface = null;
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                await dock.EnsureOpenAsync(1);
                await WaitUntilAsync(
                    () => dock.Pane.IsReady &&
                          HasText(view.FileTableControl, "one.txt"),
                    "The file dock did not become ready.");
                var table = view.FileTableControl;
                surface = Arc.ContextMenu.GetMenu(table);
                Assert.IsNotNull(surface);
                var one = dock.Pane.VisibleFiles.Single(
                    file => file.Name == "one.txt");
                var oneRow = table.GetVisualDescendants()
                    .OfType<Control>()
                    .First(control =>
                        ReferenceEquals(control.DataContext, one));
                dock.Pane.SelectedItems.Add(one);
                await RaiseMenuAsync(
                    surface,
                    () => RightClick(window, oneRow),
                    () => surface.Items.Count == 10,
                    "The stale-menu test did not open the menu.");
                var download = Entry(surface, SftpText.DownloadTo);

                await dock.Pane.NavigateAsync("/two");
                download.PerformClick();
                await Task.Delay(100);
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(0, chooserCalls);
                Assert.AreEqual(0, queue.Requests.Count);

                surface.Close(false);
                await WaitUntilAsync(
                    () => !surface.IsOpen,
                    "The navigation menu did not close.");
                await dock.Pane.NavigateAsync("/one");
                await WaitUntilAsync(
                    () => dock.Pane.IsReady &&
                          HasText(table, "one.txt"),
                    "The source directory did not reload.");
                one = dock.Pane.VisibleFiles.Single(
                    file => file.Name == "one.txt");
                oneRow = table.GetVisualDescendants()
                    .OfType<Control>()
                    .First(control =>
                        ReferenceEquals(control.DataContext, one));
                dock.Pane.SelectedItems.Add(one);
                await RaiseMenuAsync(
                    surface,
                    () => RightClick(window, oneRow),
                    () => surface.Items.Count == 10,
                    "The reconnect test did not open the menu.");
                download = Entry(surface, SftpText.DownloadTo);

                await dock.ResetAsync(1);
                await dock.EnsureOpenAsync(2);
                await WaitUntilAsync(
                    () => dock.Pane.IsReady &&
                          HasText(table, "new.txt"),
                    "The replaced endpoint did not become ready.");
                download.PerformClick();
                await Task.Delay(100);
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(0, chooserCalls);
                Assert.AreEqual(0, queue.Requests.Count);
            }
            finally
            {
                surface?.Close(false);
                window.Close();
                Dispatcher.UIThread.RunJobs();
                view.Dispose();
                await dock.DisposeAsync();
                interaction.Dispose();
            }
        });
    }

    [TestMethod]
    public async Task UploadMenu_UsesOpenedContextAndRejectsPartialSelection()
    {
        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var localRoot = Path.Combine(
                Path.GetTempPath(),
                $"Remote.UI.Tests-upload-{Guid.NewGuid():N}");
            Directory.CreateDirectory(localRoot);
            var localFile = Path.Combine(localRoot, "note.txt");
            await File.WriteAllTextAsync(localFile, "upload");
            var host = CreateHost(
                "Upload host",
                "192.0.2.219",
                openFiles: true,
                startupPath: "/one");
            var remote = new UiSftpDirectorySession
            {
                WorkingDirectory = "/one",
            };
            remote.SetEntries(
                "/one",
                FileEntryFor("/one/one.txt", "one.txt", 10));
            remote.SetEntries(
                "/two",
                FileEntryFor("/two/two.txt", "two.txt", 20));
            var factory = new UiSftpConnectionFactory();
            factory.EnqueueSession(remote);
            var queue = new RecordingTransferQueue();
            var interaction = new SshConnectionInteractionViewModel();
            var dock = new SshFileDockViewModel(
                host,
                factory,
                queue,
                interaction,
                new LocalUploadBatchPlanner(new LocalFileSystem()));
            var view = new SshFileDockView
            {
                DataContext = dock,
            };
            var window = new Window
            {
                Width = 900,
                Height = 600,
                Content = view,
            };
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                await dock.EnsureOpenAsync(1);
                await WaitUntilAsync(
                    () => dock.Pane.IsReady && dock.CanUpload,
                    "The upload menu host did not become ready.");
                var menu = view.UploadMenuControl;
                var chooserCalls = 0;
                view.ChooseUploadSource = (_, _) =>
                {
                    chooserCalls++;
                    return Task.FromResult(
                        new UploadSourceSelection([localFile], 0));
                };
                menu.Open(true);
                await WaitUntilAsync(
                    () => menu.IsOpen &&
                          menu.Items.OfType<Arc.MenuEntry>().Count() == 2 &&
                          menu.Items
                              .OfType<Arc.MenuEntry>()
                              .All(entry => entry.IsEnabled),
                    "The upload menu did not open.");
                var staleEntry = menu.Items
                    .OfType<Arc.MenuEntry>()
                    .Single(entry =>
                        (string?)entry.Header == UploadText.ChooseFiles);

                await dock.Pane.NavigateAsync("/two");
                await WaitUntilAsync(
                    () => dock.Pane.CurrentPath == "/two" &&
                          dock.Pane.IsReady,
                    "The SFTP pane did not navigate.");
                staleEntry.PerformClick();
                Dispatcher.UIThread.RunJobs();

                Assert.AreEqual(0, chooserCalls);
                Assert.AreEqual(0, queue.UploadRequests.Count);

                menu.Close();
                await WaitUntilAsync(
                    () => !menu.IsOpen,
                    "The stale upload menu did not close.");
                view.ChooseUploadSource = (_, _) =>
                {
                    chooserCalls++;
                    return Task.FromResult(
                        new UploadSourceSelection([localFile], 1));
                };
                menu.Open(true);
                await WaitUntilAsync(
                    () => menu.IsOpen &&
                          menu.Items.OfType<Arc.MenuEntry>().Count() == 2,
                    "The current upload menu did not open.");
                menu.Items
                    .OfType<Arc.MenuEntry>()
                    .Single(entry =>
                        (string?)entry.Header == UploadText.ChooseFiles)
                    .PerformClick();
                await WaitUntilAsync(
                    () => chooserCalls == 1 && dock.HasNotice,
                    "The rejected upload selection was not reported.");

                Assert.AreEqual(0, queue.UploadRequests.Count);
                StringAssert.Contains(
                    dock.Notice ?? string.Empty,
                    UploadText.InvalidSource);
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
                view.Dispose();
                await dock.DisposeAsync();
                interaction.Dispose();
                Directory.Delete(localRoot, recursive: true);
            }
        });
    }

    [TestMethod]
    public async Task UploadDrop_RequiresCopyAndQueuesSingleBatch()
    {
        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var localRoot = Path.Combine(
                Path.GetTempPath(),
                $"Remote.UI.Tests-drop-{Guid.NewGuid():N}");
            Directory.CreateDirectory(localRoot);
            var localFile = Path.Combine(localRoot, "note.txt");
            await File.WriteAllTextAsync(localFile, "upload");
            var secondFile = Path.Combine(localRoot, "second.txt");
            await File.WriteAllTextAsync(secondFile, "second");
            var host = CreateHost(
                "Drop host",
                "192.0.2.220",
                openFiles: true,
                startupPath: "/one");
            var remote = new UiSftpDirectorySession
            {
                WorkingDirectory = "/one",
            };
            remote.SetEntries(
                "/one",
                FileEntryFor("/one/one.txt", "one.txt", 10));
            var factory = new UiSftpConnectionFactory();
            factory.EnqueueSession(remote);
            var queue = new RecordingTransferQueue();
            var interaction = new SshConnectionInteractionViewModel();
            var dock = new SshFileDockViewModel(
                host,
                factory,
                queue,
                interaction,
                new LocalUploadBatchPlanner(new LocalFileSystem()));
            var view = new SshFileDockView
            {
                DataContext = dock,
            };
            var window = new Window
            {
                Width = 900,
                Height = 600,
                Content = view,
            };
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                await dock.EnsureOpenAsync(1);
                await WaitUntilAsync(
                    () => dock.Pane.IsReady && dock.CanUpload,
                    "The upload drop host did not become ready.");
                var table = view.FileTableControl;
                var faulty = new FaultyFileDataTransfer();
                var faultyDragOver = RaiseDragEvent(
                    table,
                    DragDrop.DragOverEvent,
                    faulty,
                    DragDropEffects.Copy);
                Assert.AreEqual(
                    DragDropEffects.Copy,
                    faultyDragOver.DragEffects);
                Assert.IsTrue(faultyDragOver.Handled);

                var faultyDrop = RaiseDragEvent(
                    table,
                    DragDrop.DropEvent,
                    faulty,
                    DragDropEffects.Copy);
                Assert.AreEqual(
                    DragDropEffects.None,
                    faultyDrop.DragEffects);
                Assert.IsTrue(faultyDrop.Handled);
                Assert.AreEqual(UploadText.Failed, dock.Notice);
                Assert.AreEqual(0, queue.UploadRequests.Count);

                var local = FileTransfer(
                    StorageFileFor(localFile),
                    StorageFileFor(secondFile));
                var moveDragOver = RaiseDragEvent(
                    table,
                    DragDrop.DragOverEvent,
                    local,
                    DragDropEffects.Move);
                Assert.AreEqual(
                    DragDropEffects.None,
                    moveDragOver.DragEffects);
                var moveDrop = RaiseDragEvent(
                    table,
                    DragDrop.DropEvent,
                    local,
                    DragDropEffects.Move);
                Assert.AreEqual(DragDropEffects.None, moveDrop.DragEffects);
                Assert.AreEqual(0, queue.UploadRequests.Count);

                var copyDragOver = RaiseDragEvent(
                    table,
                    DragDrop.DragOverEvent,
                    local,
                    DragDropEffects.Copy);
                Assert.AreEqual(
                    DragDropEffects.Copy,
                    copyDragOver.DragEffects);
                var copyDrop = RaiseDragEvent(
                    table,
                    DragDrop.DropEvent,
                    local,
                    DragDropEffects.Copy);
                Assert.AreEqual(DragDropEffects.Copy, copyDrop.DragEffects);
                await WaitUntilAsync(
                    () => queue.UploadRequests.Count == 1,
                    "The valid local drop was not queued.");
                var request = queue.UploadRequests.Single();
                Assert.AreEqual("/one", request.DestinationDirectory);
                Assert.AreEqual(
                    TransferConflictPolicy.Fail,
                    request.ConflictPolicy);
                Assert.AreEqual(2, request.Entries.Count);
                Assert.AreEqual(
                    "note.txt",
                    request.Entries[0].RelativePath);
                Assert.AreEqual(
                    "second.txt",
                    request.Entries[1].RelativePath);
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
                view.Dispose();
                await dock.DisposeAsync();
                interaction.Dispose();
                Directory.Delete(localRoot, recursive: true);
            }
        });
    }

    [TestMethod]
    public async Task FileProperties_WaitsAndRejectsHiddenOrReplacedEndpoint()
    {
        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var host = CreateHost(
                "Properties host",
                "192.0.2.219",
                openFiles: true,
                startupPath: "/one");
            var first = new UiSftpDirectorySession
            {
                WorkingDirectory = "/one",
            };
            first.SetEntries(
                "/one",
                FileEntryFor("/one/one.txt", "one.txt", 10) with
                {
                    UnixMode =
                        UnixFileMode.UserRead |
                        UnixFileMode.UserWrite |
                        UnixFileMode.GroupRead |
                        UnixFileMode.OtherRead,
                });
            var replacement = new UiSftpDirectorySession
            {
                WorkingDirectory = "/one",
            };
            replacement.SetEntries(
                "/one",
                FileEntryFor("/one/new.txt", "new.txt", 20));
            var factory = new UiSftpConnectionFactory();
            factory.EnqueueSession(first);
            factory.EnqueueSession(replacement);
            var queue = new RecordingTransferQueue();
            var interaction = new SshConnectionInteractionViewModel();
            var dock = new SshFileDockViewModel(
                host,
                factory,
                queue,
                interaction);
            var view = new SshFileDockView
            {
                DataContext = dock,
            };
            var hostElement = new Grid
            {
                Children = { view },
            };
            var window = new Window
            {
                Width = 900,
                Height = 600,
                Content = hostElement,
            };
            Arc.MenuSurface? surface = null;
            TaskCompletionSource? hiddenGate = null;
            TaskCompletionSource? endpointGate = null;
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                await dock.EnsureOpenAsync(1);
                await WaitUntilAsync(
                    () => dock.Pane.IsReady &&
                          HasText(view.FileTableControl, "one.txt"),
                    "The properties dock did not become ready.");
                var table = view.FileTableControl;
                surface = Arc.ContextMenu.GetMenu(table);
                Assert.IsNotNull(surface);
                var one = dock.Pane.VisibleFiles.Single(
                    file => file.Name == "one.txt");
                var oneRow = table.GetVisualDescendants()
                    .OfType<Control>()
                    .First(control =>
                        ReferenceEquals(control.DataContext, one));

                hiddenGate = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                first.ListGate = hiddenGate;
                first.ListGatePath = "/one";
                first.ListGateIgnoresCancellation = true;
                dock.Pane.SelectedItems.Add(one);
                await RaiseMenuAsync(
                    surface,
                    () => RightClick(window, oneRow),
                    () => surface.Items.Count == 10,
                    "The hidden-properties menu did not open.");
                Assert.AreEqual("/one/one.txt", one.Path);
                Assert.IsTrue(
                    Entry(surface, SftpText.Permissions).IsEnabled,
                    "The properties action was disabled.");
                var initialListCount = first.ListCallCount("/one");
                Entry(surface, SftpText.Permissions).PerformClick();
                await WaitUntilAsync(
                    () => first.ListCallCount("/one") > initialListCount,
                    "Properties did not reload the selected path.");
                hostElement.IsVisible = false;
                Dispatcher.UIThread.RunJobs();
                hiddenGate.TrySetResult();
                await Task.Delay(100);
                Dispatcher.UIThread.RunJobs();
                hostElement.IsVisible = true;
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(50);
                Dispatcher.UIThread.RunJobs();
                Assert.IsNull(
                    FindVisibleDialog(window),
                    "A hidden file pane opened a late properties dialog.");

                surface.Close(false);
                await WaitUntilAsync(
                    () => !surface.IsOpen,
                    "The hidden-properties menu did not close.");
                first.ListGate = null;
                first.ListGatePath = null;
                one = dock.Pane.VisibleFiles.Single(
                    file => file.Name == "one.txt");
                oneRow = table.GetVisualDescendants()
                    .OfType<Control>()
                    .First(control =>
                        ReferenceEquals(control.DataContext, one));
                endpointGate = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                first.ListGate = endpointGate;
                first.ListGatePath = "/one";
                dock.Pane.SelectedItems.Clear();
                dock.Pane.SelectedItems.Add(one);
                await RaiseMenuAsync(
                    surface,
                    () => RightClick(window, oneRow),
                    () => surface.Items.Count == 10,
                    "The endpoint-properties menu did not open.");
                var endpointListCount = first.ListCallCount("/one");
                Entry(surface, SftpText.Permissions).PerformClick();
                await WaitUntilAsync(
                    () => first.ListCallCount("/one") > endpointListCount,
                    "Properties did not start the second reload.");
                var openHost = dock.Pane.OpenHostAsync(
                    CreateHost(
                        "Replacement host",
                        "192.0.2.220",
                        openFiles: true,
                        startupPath: "/one"));
                await WaitUntilAsync(
                    () => dock.Pane.IsLoading,
                    "The replacement endpoint did not start loading.");
                endpointGate.TrySetResult();
                await openHost;
                await WaitUntilAsync(
                    () => dock.Pane.IsReady &&
                          HasText(table, "new.txt"),
                    "The replacement endpoint did not become ready.");
                await Task.Delay(100);
                Dispatcher.UIThread.RunJobs();
                Assert.IsNull(
                    FindVisibleDialog(window),
                    "A replaced endpoint opened a late properties dialog.");
            }
            finally
            {
                hiddenGate?.TrySetResult();
                endpointGate?.TrySetResult();
                surface?.Close(false);
                window.Close();
                Dispatcher.UIThread.RunJobs();
                view.Dispose();
                await dock.DisposeAsync();
                interaction.Dispose();
            }
        });
    }

    [TestMethod]
    public async Task DockView_UsesFiveColumnsAndPrototypeBreakpoints()
    {
        await RunUiAsync(() =>
        {
            UseTestTheme();
            var view = new SshFileDockView();
            try
            {
                Assert.AreEqual(
                    5,
                    view.FileTableControl.Columns.Count);
                Assert.IsTrue(SshFileDockView.ShowsTreeAt(631));
                Assert.IsFalse(SshFileDockView.ShowsTreeAt(630));
                Assert.AreEqual(180d, SshFileDockView.TreeWidth);
                Assert.AreEqual(
                    200,
                    SshFileDockView.CalculateHeight(600),
                    0.01);
                Assert.AreEqual(
                    216,
                    SshFileDockView.CalculateHeight(900),
                    0.01);
                Assert.AreEqual(
                    216,
                    SshFileDockView.CalculateHeight(1200),
                    0.01);
            }
            finally
            {
                view.Dispose();
            }

            return Task.CompletedTask;
        });
    }

    [DataTestMethod]
    [DataRow(false, "light")]
    [DataRow(true, "dark")]
    public async Task WorkspaceFileDock_RendersAtPrototypeAndMinimumSizes(
        bool dark,
        string theme)
    {
        var testDirectory = Path.Combine(
            Path.GetTempPath(),
            "Remote.UI.Tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(testDirectory);
        var store = new SqliteHostStore(
            Path.Combine(testDirectory, "remote.db"));
        var secretStore = new UiMemorySecretStore();
        var service = new HostLibraryService(store, secretStore);
        var screenshotDirectory = Path.Combine(
            FindRepositoryRoot(),
            "artifacts",
            "ui-snapshots");
        Directory.CreateDirectory(screenshotDirectory);

        try
        {
            await RunUiAsync(async () =>
            {
                Strings.UseCulture(CultureInfo.GetCultureInfo("zh-Hans"));
                Palette.Apply(dark);

                const string currentPath =
                    "/srv/workspace/platform/api-gateway/releases/2026-12";
                var host = CreateHost(
                    "atlas-prod-01",
                    "192.0.2.140",
                    openFiles: true,
                    startupPath: currentPath);
                var sshFactory = SshFactoryWithOneConnection();
                var remote = new UiSftpDirectorySession
                {
                    WorkingDirectory = currentPath,
                };
                remote.SetEntries(
                    currentPath,
                    DirectoryEntryFor($"{currentPath}/config", "config"),
                    DirectoryEntryFor($"{currentPath}/logs", "logs"),
                    FileEntryFor(
                        $"{currentPath}/compose.yaml",
                        "compose.yaml",
                        1_229),
                    FileEntryFor(
                        $"{currentPath}/release-notes.md",
                        "release-notes.md",
                        3_891));
                remote.SetEntries(
                    "/",
                    DirectoryEntryFor("/etc", "etc"),
                    DirectoryEntryFor("/home", "home"),
                    DirectoryEntryFor("/srv", "srv"),
                    DirectoryEntryFor("/var", "var"));
                remote.SetEntries(
                    "/srv",
                    DirectoryEntryFor("/srv/workspace", "workspace"));
                remote.SetEntries(
                    "/srv/workspace",
                    DirectoryEntryFor(
                        "/srv/workspace/platform",
                        "platform"));
                remote.SetEntries(
                    "/srv/workspace/platform",
                    DirectoryEntryFor(
                        "/srv/workspace/platform/api-gateway",
                        "api-gateway"));
                remote.SetEntries(
                    "/srv/workspace/platform/api-gateway",
                    DirectoryEntryFor(
                        "/srv/workspace/platform/api-gateway/releases",
                        "releases"));
                remote.SetEntries(
                    "/srv/workspace/platform/api-gateway/releases",
                    DirectoryEntryFor(
                        currentPath,
                        "2026-12"));
                var sftpFactory = new UiSftpConnectionFactory();
                sftpFactory.EnqueueSession(remote);
                var workspace = new WorkspaceViewModel(
                    service,
                    sshFactory,
                    filesFactory: sftpFactory);
                var session = new SshSessionTabViewModel(
                    host,
                    sshFactory,
                    filesFactory: sftpFactory);
                workspace.AddSession(session);
                workspace.SelectedSession = session;
                var window = new WorkspaceWindow(workspace)
                {
                    Width = 1440,
                    Height = 900,
                };
                var closed = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                window.Closed += (_, _) => closed.TrySetResult();

                try
                {
                    window.Show();
                    Dispatcher.UIThread.RunJobs();
                    await session.ConnectAsync();
                    await WaitUntilAsync(
                        () => session.Files is
                        {
                            Pane.IsReady: true,
                            Root.IsLoaded: true,
                        },
                        "The SSH file dock did not render.");
                    await WaitUntilAsync(
                        () => HasText(window, "compose.yaml"),
                        "The remote file list did not render.");
                    await WaitUntilAsync(
                        () =>
                            FindNamed<TKCode.Arc.TreeView>(
                                window,
                                "DirectoryTree") is
                            {
                                SelectedItem: TKCode.Arc.TreeViewItem
                                {
                                    Header: "2026-12",
                                },
                            },
                        "The directory tree did not select the current path.");
                    AssertPathBarShowsPath(window, currentPath);

                    var compose = session.Files!.Pane.VisibleFiles
                        .Single(file => file.Name == "compose.yaml");
                    Assert.AreEqual("1.2 KB", compose.SizeText);
                    Assert.AreEqual("-rw-r--r--", compose.Permissions);

                    var filesButton =
                        FindNamed<Button>(window, "SessionFilesButton");
                    Assert.IsTrue(filesButton.IsEffectivelyVisible);
                    Assert.IsTrue(filesButton.IsEnabled);
                    Assert.AreEqual(
                        5,
                        FindNamed<TKCode.Arc.Table>(window, "FileTable")
                            .Columns.Count);
                    AssertFileTableGeometry(
                        window,
                        SftpText.Name,
                        SftpText.Modified,
                        SftpText.Size,
                        SftpText.Permissions,
                        SftpText.Owner);
                    Assert.AreEqual(
                        216,
                        FindNamed<Border>(window, "FileDockHost").Bounds.Height,
                        1);
                    CaptureScreenshot(
                        window,
                        screenshotDirectory,
                        $"ssh-files-1440-{theme}.png",
                        1440,
                        900);

                    window.Width = 900;
                    window.Height = 600;
                    await WaitUntilAsync(
                        () => Math.Abs(window.ClientSize.Width - 900) <= 0.5 &&
                              Math.Abs(window.ClientSize.Height - 600) <= 0.5 &&
                              Math.Abs(
                                  FindNamed<Border>(window, "FileDockHost").Bounds.Height -
                                  200) <= 1,
                        "The SSH file dock did not reach 900x600.");
                    Dispatcher.UIThread.RunJobs();
                    Assert.IsTrue(
                        FindNamed<TKCode.Arc.TreeView>(
                            window,
                            "DirectoryTree").IsEffectivelyVisible);
                    AssertFileTableGeometry(
                        window,
                        SftpText.Name,
                        SftpText.Modified,
                        SftpText.Size,
                        SftpText.Permissions,
                        SftpText.Owner);
                    AssertPathBarShowsPath(window, currentPath);
                    CaptureScreenshot(
                        window,
                        screenshotDirectory,
                        $"ssh-files-900-{theme}.png",
                        900,
                        600);
                    AssertFileDockMaterialTransmitsBackground(window, theme);

                    var dock = FindNamed<Border>(window, "FileDockHost");
                    var terminal = FindNamed<Control>(window, "LayoutScroll");
                    var terminalHeight = terminal.Bounds.Height;
                    var start = dock.TranslatePoint(new Point(dock.Bounds.Width / 2, 0), window)!.Value;
                    var end = start - new Vector(0, 80);
                    window.MouseDown(start, MouseButton.Left);
                    window.MouseMove(end, RawInputModifiers.LeftMouseButton);
                    window.MouseUp(end, MouseButton.Left);
                    await WaitUntilAsync(() => Math.Abs(dock.Bounds.Height - 280) <= 1 &&
                                              Math.Abs(terminal.Bounds.Height - terminalHeight + 80) <= 1,
                        "Dragging the file dock divider did not resize both panes.");
                    await session.CloseFileDockCommand.ExecuteAsync(null);
                    await WaitUntilAsync(() => terminal.Bounds.Height >= terminalHeight + 200,
                        "Closing the file dock did not release its space.");
                    await session.ToggleFilesCommand.ExecuteAsync(null);
                    await WaitUntilAsync(() => dock.IsEffectivelyVisible && Math.Abs(dock.Bounds.Height - 280) <= 1 &&
                                              Math.Abs(terminal.Bounds.Height - terminalHeight + 80) <= 1,
                        "Reopening the file dock lost the resized layout.");

                    var contentWidth = FindNamed<Grid>(
                        window,
                        "WorkspaceContent").Bounds.Width;
                    var fileTable = FindNamed<TKCode.Arc.Table>(
                        window,
                        "FileTable");
                    var directoryTree = FindNamed<TKCode.Arc.TreeView>(
                        window,
                        "DirectoryTree");
                    workspace.ToggleAssistantCommand.Execute(null);
                    await WaitUntilAsync(
                        () =>
                        {
                            Dispatcher.UIThread.RunJobs();
                            return workspace.IsAssistantOpen &&
                                   FindNamed<Border>(
                                       window,
                                       "AssistantDock").IsEffectivelyVisible &&
                                   Math.Abs(contentWidth - FindNamed<Grid>(window, "WorkspaceContent").Bounds.Width - 284) <= 1 &&
                                   !directoryTree.IsEffectivelyVisible &&
                                   fileTable.Columns.Count == 3;
                        },
                        "The assistant dock did not open at 900x600.");
                    Dispatcher.UIThread.RunJobs();
                    Assert.IsFalse(directoryTree.IsEffectivelyVisible);
                    Assert.IsFalse(FindNamed<TKCode.Arc.SearchField>(window, "FilterField").IsEffectivelyVisible);
                    Assert.AreEqual(3, fileTable.Columns.Count);
                    AssertFileTableGeometry(
                        window,
                        SftpText.Name,
                        SftpText.Modified,
                        SftpText.Size);
                    CaptureScreenshot(
                        window,
                        screenshotDirectory,
                        $"ssh-files-900-assistant-{theme}.png",
                        900,
                        600);
                }
                finally
                {
                    await workspace.DisposeAsync();
                    window.Close();
                    await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    Dispatcher.UIThread.RunJobs();
                }
            });
        }
        finally
        {
            service.Dispose();
            secretStore.Dispose();
            store.Dispose();
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(testDirectory))
            {
                Directory.Delete(testDirectory, recursive: true);
            }
        }
    }

    private static UiSshConnectionFactory SshFactoryWithOneConnection()
    {
        var factory = new UiSshConnectionFactory();
        factory.EnqueueConnection(
            new FakeSshSessionConnection(new FakeSshTerminalChannel()));
        return factory;
    }

    private static SshSessionRuntime GetRuntime(
        SshSessionTabViewModel session)
    {
        return (SshSessionRuntime?)typeof(SshSessionTabViewModel)
            .GetField(
                "_runtime",
                BindingFlags.Instance | BindingFlags.NonPublic)
            ?.GetValue(session)
            ?? throw new AssertFailedException(
                "The SSH session runtime was not available.");
    }

    private static HostProfile CreateHost(
        string name,
        string address,
        bool openFiles,
        string startupPath)
    {
        return new HostProfile
        {
            Name = name,
            Address = address,
            Port = 22,
            Username = "operator",
            Protocol = ConnectionProtocol.Ssh,
            Tags = [],
            Notes = string.Empty,
            SshOptions = new SshOptions
            {
                OpenSftpOnConnected = openFiles,
                SftpStartupPath = startupPath,
            },
        };
    }

    private static FileEntry FileEntryFor(
        string path,
        string name,
        long size)
    {
        return new FileEntry(
            path,
            name,
            FileEntryKind.File,
            size,
            DateTimeOffset.UnixEpoch,
            "-rw-r--r--",
            1000);
    }

    private static FileEntry DirectoryEntryFor(string path, string name)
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

    private static FileEntry Link(string path, string name)
    {
        return new FileEntry(
            path,
            name,
            FileEntryKind.SymbolicLink,
            0,
            null,
            "lrwxrwxrwx",
            1000);
    }

    private static void UseTestTheme()
    {
        Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
        Palette.Apply(dark: false);
    }

    private static void RaiseContextRequested(Control source)
    {
        source.RaiseEvent(new ContextRequestedEventArgs
        {
            RoutedEvent = InputElement.ContextRequestedEvent,
            Source = source,
        });
        Dispatcher.UIThread.RunJobs();
    }

    private static Point CenterInWindow(
        Window window,
        Control control)
    {
        return control.TranslatePoint(
            new Point(
                control.Bounds.Width / 2,
                control.Bounds.Height / 2),
            window)
            ?? throw new AssertFailedException(
                "The row could not be positioned in the window.");
    }

    private static void RightClick(
        Window window,
        Control target)
    {
        var point = CenterInWindow(window, target);
        window.MouseDown(
            point,
            MouseButton.Right,
            RawInputModifiers.RightMouseButton);
        window.MouseUp(
            point,
            MouseButton.Right,
            RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();
    }

    private static async Task RaiseMenuAsync(
        Arc.MenuSurface surface,
        Action raise,
        Func<bool> ready,
        string failureMessage)
    {
        var opened = false;
        void OnOpened(object? sender, EventArgs e)
        {
            opened = true;
        }

        surface.Opened += OnOpened;
        try
        {
            raise();
            await WaitUntilAsync(
                () => opened && ready(),
                failureMessage);
        }
        finally
        {
            surface.Opened -= OnOpened;
        }
    }

    private static Control FindFileControl(
        Arc.Table table,
        SftpFileItemViewModel file)
    {
        return table.GetVisualDescendants()
            .OfType<Control>()
            .First(control =>
                ReferenceEquals(control.DataContext, file));
    }

    private static async Task SelectFileRowAsync(
        Window window,
        Arc.Table table,
        SftpFileItemViewModel file,
        RawInputModifiers modifiers,
        Func<bool> selected,
        string failureMessage)
    {
        Control? row = null;
        await WaitUntilAsync(
            () =>
            {
                Dispatcher.UIThread.RunJobs();
                row = table.GetVisualDescendants()
                    .OfType<Control>()
                    .FirstOrDefault(control =>
                        control.IsEffectivelyVisible &&
                        ReferenceEquals(control.DataContext, file));
                return row is not null;
            },
            $"The row for '{file.Name}' did not render.");
        var point = CenterInWindow(window, row!);
        window.MouseDown(
            point,
            MouseButton.Left,
            modifiers);
        window.MouseUp(
            point,
            MouseButton.Left,
            modifiers);
        Dispatcher.UIThread.RunJobs();
        await WaitUntilAsync(
            selected,
            failureMessage);
    }

    private static Arc.DialogSurface? FindVisibleDialog(Window window)
    {
        return window.GetVisualDescendants()
            .OfType<Arc.DialogSurface>()
            .SingleOrDefault(surface => surface.IsEffectivelyVisible);
    }

    private static Arc.MenuEntry Entry(
        Arc.MenuSurface surface,
        string header)
    {
        return surface.Items
            .OfType<Arc.MenuEntry>()
            .Single(entry =>
                string.Equals(
                    entry.Header as string,
                    header,
                    StringComparison.Ordinal));
    }

    private static bool HasText(Visual root, string text)
    {
        return root.GetVisualDescendants()
            .OfType<TextBlock>()
            .Any(block => block.IsEffectivelyVisible && block.Text == text);
    }

    private static DataTransfer FileTransfer(
        params IStorageItem[] items)
    {
        var transfer = new DataTransfer();
        foreach (var storageItem in items)
        {
            var item = new DataTransferItem();
            item.SetFile(storageItem);
            transfer.Add(item);
        }

        return transfer;
    }

    private static DragEventArgs RaiseDragEvent(
        Arc.Table target,
        RoutedEvent<DragEventArgs> routedEvent,
        IDataTransfer dataTransfer,
        DragDropEffects effects)
    {
        var args = new DragEventArgs(
            routedEvent,
            dataTransfer,
            target,
            new Point(20, 20),
            KeyModifiers.None)
        {
            RoutedEvent = routedEvent,
            Source = target,
            DragEffects = effects,
        };
        target.RaiseEvent(args);
        Dispatcher.UIThread.RunJobs();
        return args;
    }

    private static readonly Lazy<FileTableReflection> s_fileTableReflection =
        new(FileTableReflection.Create);

    private sealed class FileTableReflection
    {
        private const BindingFlags InstanceMember =
            BindingFlags.Instance |
            BindingFlags.Public |
            BindingFlags.NonPublic;

        public required Type HeaderCellType { get; init; }

        public required PropertyInfo IsSelectAll { get; init; }

        public required PropertyInfo ColumnIndex { get; init; }

        public required PropertyInfo Column { get; init; }

        public required MethodInfo MeasureNaturalWidth { get; init; }

        public required PropertyInfo Layout { get; init; }

        public required PropertyInfo LayoutWidth { get; init; }

        public required MethodInfo ColumnX { get; init; }

        public required MethodInfo ColumnWidth { get; init; }

        public required PropertyInfo ColumnHeader { get; init; }

        public static FileTableReflection Create()
        {
            var layout = RequireProperty(typeof(Arc.Table), "Layout");
            var layoutType = layout.PropertyType;
            var headerCellType = typeof(Arc.Table).Assembly.GetType(
                "TKCode.Arc.TableHeaderCell",
                throwOnError: true)!;
            return new FileTableReflection
            {
                HeaderCellType = headerCellType,
                IsSelectAll = RequireProperty(headerCellType, "IsSelectAll"),
                ColumnIndex = RequireProperty(headerCellType, "ColumnIndex"),
                Column = RequireProperty(headerCellType, "Column"),
                MeasureNaturalWidth = RequireMethod(
                    headerCellType,
                    "MeasureNaturalWidth"),
                Layout = layout,
                LayoutWidth = RequireProperty(layoutType, "Width"),
                ColumnX = RequireMethod(layoutType, "ColumnX"),
                ColumnWidth = RequireMethod(layoutType, "ColumnWidth"),
                ColumnHeader = RequireProperty(typeof(Arc.DataTableColumn), "Header"),
            };
        }

        private static PropertyInfo RequireProperty(Type type, string name)
        {
            return type.GetProperty(name, InstanceMember)
                ?? throw new AssertFailedException(
                    $"The expected test member '{type.FullName}.{name}' is missing.");
        }

        private static MethodInfo RequireMethod(Type type, string name)
        {
            return type.GetMethod(name, InstanceMember)
                ?? throw new AssertFailedException(
                    $"The expected test method '{type.FullName}.{name}' is missing.");
        }
    }

    private static void AssertFileTableGeometry(
        Visual root,
        params string[] expectedHeaders)
    {
        var table = FindNamed<TKCode.Arc.Table>(root, "FileTable");
        var reflection = s_fileTableReflection.Value;
        var layout = reflection.Layout.GetValue(table);
        Assert.IsNotNull(layout);
        var layoutWidth = (double)reflection.LayoutWidth.GetValue(layout)!;
        double GetColumnX(int index) =>
            (double)reflection.ColumnX.Invoke(layout, [index])!;
        double GetColumnWidth(int index) =>
            (double)reflection.ColumnWidth.Invoke(layout, [index])!;
        Assert.IsTrue(
            layoutWidth <= table.Bounds.Width + 0.5,
            $"The file table layout is {layoutWidth}px wide inside " +
            $"{table.Bounds.Width}px.");
        Assert.AreEqual(expectedHeaders.Length, table.Columns.Count);
        for (var index = 0; index < expectedHeaders.Length; index++)
        {
            var dataLeft = GetColumnX(index);
            var dataWidth = GetColumnWidth(index);
            Assert.AreEqual(
                expectedHeaders[index],
                table.Columns[index].Header);
            Assert.IsTrue(
                dataWidth > 0.5,
                $"Column '{expectedHeaders[index]}' has no data width.");
        }

        var rows = table.GetVisualDescendants()
            .OfType<Control>()
            .Where(control =>
                control.GetType().Name == "TableRow" &&
                control.IsEffectivelyVisible &&
                control.Bounds.Height > 0.5)
            .ToArray();
        Assert.IsTrue(rows.Length > 0, "No file data rows were realized.");
        var firstRowOrigin = rows[0].TranslatePoint(new Point(0, 0), table);
        var firstRowRight = rows[0].TranslatePoint(
            new Point(rows[0].Bounds.Width, 0),
            table);
        Assert.IsNotNull(firstRowOrigin);
        Assert.IsNotNull(firstRowRight);
        var layoutOriginX = firstRowOrigin.Value.X;

        var cells = table.GetVisualDescendants()
            .OfType<Control>()
            .Where(control =>
                reflection.HeaderCellType.IsInstanceOfType(control) &&
                !(bool)reflection.IsSelectAll.GetValue(control)!)
            .OrderBy(control =>
                (int)reflection.ColumnIndex.GetValue(control)!)
            .ToArray();

        Assert.AreEqual(expectedHeaders.Length, cells.Length);
        for (var index = 0; index < expectedHeaders.Length; index++)
        {
            var cell = cells[index];
            Assert.IsTrue(
                cell.IsEffectivelyVisible,
                $"The '{expectedHeaders[index]}' header was hidden.");
            Assert.IsTrue(
                cell.Bounds.Width > 0.5,
                $"The '{expectedHeaders[index]}' header has no width.");
            var column = reflection.Column.GetValue(cell);
            Assert.IsNotNull(column);
            Assert.AreEqual(
                expectedHeaders[index],
                reflection.ColumnHeader.GetValue(column),
                $"The '{expectedHeaders[index]}' header is bound to the wrong column.");
            Assert.AreEqual(
                index,
                (int)reflection.ColumnIndex.GetValue(cell)!,
                $"The '{expectedHeaders[index]}' header column index differs.");

            var headerOrigin = cell.TranslatePoint(new Point(0, 0), table);
            var headerRight = cell.TranslatePoint(
                new Point(cell.Bounds.Width, 0),
                table);
            var headerBottom = cell.TranslatePoint(
                new Point(0, cell.Bounds.Height),
                table);
            Assert.IsNotNull(headerOrigin);
            Assert.IsNotNull(headerRight);
            Assert.IsNotNull(headerBottom);
            var dataLeft = layoutOriginX + GetColumnX(index);
            var dataRight = dataLeft + GetColumnWidth(index);
            Assert.IsTrue(
                headerOrigin.Value.X >= dataLeft - 0.5 &&
                headerRight.Value.X <= dataRight + 0.5,
                $"The '{expectedHeaders[index]}' header is misaligned " +
                $"with its data cells. Header X " +
                $"{headerOrigin.Value.X:0.###}..{headerRight.Value.X:0.###}, " +
                $"data X {dataLeft:0.###}..{dataRight:0.###}, " +
                $"layout origin {layoutOriginX:0.###}, " +
                $"layout column {GetColumnX(index):0.###}.." +
                $"{GetColumnX(index) + GetColumnWidth(index):0.###}, " +
                $"table width {table.Bounds.Width:0.###}.");

            Assert.IsTrue(
                dataLeft >= -0.5 &&
                dataRight <= table.Bounds.Width + 0.5,
                $"The '{expectedHeaders[index]}' data cell extends past " +
                $"the table edge. Data X {dataLeft:0.###}.." +
                $"{dataRight:0.###}, table width {table.Bounds.Width:0.###}.");
            Assert.IsTrue(
                headerOrigin.Value.X >= -0.5 &&
                headerRight.Value.X <= table.Bounds.Width + 0.5 &&
                headerOrigin.Value.Y >= -0.5 &&
                headerBottom.Value.Y <= table.Bounds.Height + 0.5,
                $"The '{expectedHeaders[index]}' header extends outside " +
                "the table container.");
            Assert.IsTrue(
                headerOrigin.Value.X >= -0.5 &&
                headerRight.Value.X <= root.Bounds.Width + 0.5,
                $"The '{expectedHeaders[index]}' header extends past " +
                "the visible window.");

            var naturalHeaderWidth =
                (double)reflection.MeasureNaturalWidth.Invoke(cell, null)!;
            Assert.IsTrue(
                naturalHeaderWidth > 0.5,
                $"The '{expectedHeaders[index]}' header text was not measured.");
            Assert.IsTrue(
                naturalHeaderWidth <= cell.Bounds.Width + 0.5,
                $"The '{expectedHeaders[index]}' header text overflows its cell.");
        }

        foreach (var row in rows)
        {
            var rowOrigin = row.TranslatePoint(new Point(0, 0), table);
            var rowRight = row.TranslatePoint(
                new Point(row.Bounds.Width, 0),
                table);
            Assert.IsNotNull(rowOrigin);
            Assert.IsNotNull(rowRight);
            Assert.IsTrue(
                rowOrigin.Value.X >= -0.5 &&
                rowRight.Value.X <= table.Bounds.Width + 0.5,
                "A file data row extends past the table edge.");

            var rowRightInRoot = row.TranslatePoint(
                new Point(row.Bounds.Width, 0),
                root);
            Assert.IsNotNull(rowRightInRoot);
            Assert.IsTrue(
                rowRightInRoot.Value.X <= root.Bounds.Width + 0.5,
                "A file data row extends past the visible window.");
        }
    }

    private static void AssertPathBarShowsPath(
        Visual root,
        string path)
    {
        var pathBar = FindNamed<PathBar>(root, "PathBar");
        Assert.AreEqual(path, pathBar.CurrentPath);
        Assert.AreEqual(
            2,
            pathBar.Breadcrumb.MaxVisibleItems);
        Assert.IsTrue(
            pathBar.Bounds.Height <= 28.5,
            "The path bar wrapped onto a second line.");
        var visibleItems = pathBar.Breadcrumb.Items
            .OfType<Arc.BreadcrumbItem>()
            .Where(item => item.IsEffectivelyVisible)
            .ToArray();
        Assert.AreEqual(3, visibleItems.Length);
        Assert.AreEqual("/", visibleItems[0].Content);
        var currentSegment = path.Split(
            '/',
            StringSplitOptions.RemoveEmptyEntries)[^1];
        Assert.AreEqual(
            currentSegment,
            visibleItems[^1].Content);
        Assert.IsTrue(
            HasText(pathBar, currentSegment),
            $"The path bar omitted or clipped '{currentSegment}'.");
    }

    private sealed class FaultyFileDataTransfer : IDataTransfer
    {
        public IReadOnlyList<DataFormat> Formats { get; } =
            [DataFormat.File];

        public IReadOnlyList<IDataTransferItem> Items =>
            throw new InvalidOperationException(
                "Drag-over must not enumerate data items.");

        public void Dispose()
        {
        }
    }

    private static IStorageItem StorageFileFor(string path)
    {
        var type = typeof(IStorageItem).Assembly.GetType(
            "Avalonia.Platform.Storage.FileIO.BclStorageFile",
            throwOnError: true)!;
        return (IStorageItem)Activator.CreateInstance(
            type,
            new FileInfo(path))!;
    }

    private static T FindNamed<T>(Visual root, string name)
        where T : Control
    {
        return root.GetVisualDescendants()
            .OfType<T>()
            .SingleOrDefault(control => control.Name == name)
            ?? throw new AssertFailedException(
                $"The control '{name}' was not found.");
    }

    private static void CaptureScreenshot(
        Window window,
        string directory,
        string fileName,
        double expectedWidth,
        double expectedHeight)
    {
        Dispatcher.UIThread.RunJobs();
        using var frame = window.CaptureRenderedFrame();
        if (frame is null)
        {
            Assert.Fail($"No rendered frame was captured for {fileName}.");
            return;
        }

        Assert.AreEqual(
            (int)Math.Round(expectedWidth),
            frame.PixelSize.Width,
            $"{fileName} width");
        Assert.AreEqual(
            (int)Math.Round(expectedHeight),
            frame.PixelSize.Height,
            $"{fileName} height");

        var path = Path.Combine(directory, fileName);
        frame.Save(path);
        Assert.IsTrue(
            new FileInfo(path).Length > 1_024,
            $"{fileName} should contain rendered content.");
    }

    private static void AssertFileDockMaterialTransmitsBackground(
        Window window,
        string theme)
    {
        var host = FindNamed<Border>(window, "FileDockHost");
        var table = FindNamed<Arc.Table>(window, "FileTable");
        var header = table.GetVisualDescendants()
            .OfType<Control>()
            .Single(control =>
                control.GetType().Name == "TableHeaderRow" &&
                control.IsEffectivelyVisible &&
                control.Bounds.Width > 0.5 &&
                control.Bounds.Height > 0.5);
        var row = table.GetVisualDescendants()
            .OfType<Control>()
            .First(control =>
                control.GetType().Name == "TableRow" &&
                control.IsEffectivelyVisible &&
                control.Bounds.Width > 0.5 &&
                control.Bounds.Height > 0.5);
        var originalBackground = host.Background;
        var originalTableBackground = table.Background;

        try
        {
            host.Background = Brushes.Black;
            using var materialOnBlack = CaptureWindowBitmap(window);
            host.Background = Brushes.White;
            using var materialOnWhite = CaptureWindowBitmap(window);
            var headerBounds = GetPixelBounds(header, window, materialOnBlack);
            var rowBounds = GetPixelBounds(row, window, materialOnBlack);
            var materialHeaderDelta =
                GetBackgroundDelta(materialOnBlack, materialOnWhite, headerBounds);
            var materialRowDelta =
                GetBackgroundDelta(materialOnBlack, materialOnWhite, rowBounds);

            host.Background = Brushes.Black;
            table.ClearValue(TemplatedControl.BackgroundProperty);
            using var fallbackOnBlack = CaptureWindowBitmap(window);
            host.Background = Brushes.White;
            using var fallbackOnWhite = CaptureWindowBitmap(window);
            var fallbackHeaderDelta =
                GetBackgroundDelta(fallbackOnBlack, fallbackOnWhite, headerBounds);
            var fallbackRowDelta =
                GetBackgroundDelta(fallbackOnBlack, fallbackOnWhite, rowBounds);

            AssertMaterialAddsBackgroundContrast(
                materialHeaderDelta,
                fallbackHeaderDelta,
                $"The native file table header does not transmit enough " +
                $"background in {theme} theme.");
            AssertMaterialAddsBackgroundContrast(
                materialRowDelta,
                fallbackRowDelta,
                $"A loaded native file table row does not transmit enough " +
                $"background in {theme} theme.");
        }
        finally
        {
            table.SetCurrentValue(
                TemplatedControl.BackgroundProperty,
                originalTableBackground);
            host.SetCurrentValue(Border.BackgroundProperty, originalBackground);
            Dispatcher.UIThread.RunJobs();
        }
    }

    private static SKBitmap CaptureWindowBitmap(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        using var frame = window.CaptureRenderedFrame()
            ?? throw new AssertFailedException(
                "No rendered frame was captured for the material check.");
        var alphaType = frame.AlphaFormat switch
        {
            AlphaFormat.Premul => SKAlphaType.Premul,
            AlphaFormat.Unpremul => SKAlphaType.Unpremul,
            AlphaFormat.Opaque => SKAlphaType.Opaque,
            null => throw new AssertFailedException(
                "The material frame has no rendered alpha format."),
            _ => throw new AssertFailedException(
                "The material frame has an unsupported rendered alpha format."),
        };
        var bitmap = new SKBitmap(new SKImageInfo(
            frame.PixelSize.Width,
            frame.PixelSize.Height,
            SKColorType.Bgra8888,
            alphaType));
        using var framebuffer = new SkiaLockedFramebuffer(bitmap);
        frame.CopyPixels(framebuffer);
        return bitmap;
    }

    private static PixelRect GetPixelBounds(
        Control control,
        Window window,
        SKBitmap frame)
    {
        var origin = control.TranslatePoint(default, window)
            ?? throw new AssertFailedException(
                "The file material surface is not in the rendered tree.");
        var scaleX = frame.Width / window.ClientSize.Width;
        var scaleY = frame.Height / window.ClientSize.Height;
        var left = Math.Max(1, (int)Math.Ceiling(origin.X * scaleX));
        var top = Math.Max(1, (int)Math.Ceiling(origin.Y * scaleY));
        var right = Math.Min(
            frame.Width - 1,
            (int)Math.Floor((origin.X + control.Bounds.Width) * scaleX));
        var bottom = Math.Min(
            frame.Height - 1,
            (int)Math.Floor((origin.Y + control.Bounds.Height) * scaleY));
        Assert.IsTrue(
            right - left >= 8 && bottom - top >= 8,
            "The file material surface is too small for a reliable pixel check.");
        return new PixelRect(left, top, right - left, bottom - top);
    }

    private static double GetBackgroundDelta(
        SKBitmap onBlack,
        SKBitmap onWhite,
        PixelRect bounds)
    {
        long channelDelta = 0;
        for (var y = bounds.Y; y < bounds.Bottom; y++)
        {
            for (var x = bounds.X; x < bounds.Right; x++)
            {
                var black = onBlack.GetPixel(x, y);
                var white = onWhite.GetPixel(x, y);
                channelDelta +=
                    Math.Abs(white.Red - black.Red) +
                    Math.Abs(white.Green - black.Green) +
                    Math.Abs(white.Blue - black.Blue);
            }
        }

        var averageChannelDelta =
            channelDelta / (double)(bounds.Width * bounds.Height * 3);
        return averageChannelDelta;
    }

    private static void AssertMaterialAddsBackgroundContrast(
        double materialDelta,
        double fallbackDelta,
        string message)
    {
        Assert.IsTrue(
            materialDelta - fallbackDelta >= 24,
            $"{message} The transparent material changed by " +
            $"{materialDelta:0.##} channels, while the native default " +
            $"Surface fallback changed by {fallbackDelta:0.##}. The " +
            "material must add at least 24 channels of black-to-white " +
            "contrast over that fallback.");
    }

    private static string FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory);
             directory is not null;
             directory = directory.Parent)
        {
            if (System.IO.File.Exists(
                    Path.Combine(directory.FullName, "Remote.slnx")))
            {
                return directory.FullName;
            }
        }

        throw new DirectoryNotFoundException(
            "Could not locate the repository root.");
    }

    private static Task RunUiAsync(Func<Task> action)
    {
        return UiTestRunner.RunAsync(action);
    }

    private static async Task WaitUntilAsync(
        Func<bool> condition,
        string failureMessage)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        while (!condition())
        {
            if (DateTimeOffset.UtcNow >= deadline)
            {
                Assert.Fail(failureMessage);
            }

            await Task.Delay(25);
        }
    }

    private sealed class SkiaLockedFramebuffer(SKBitmap bitmap)
        : ILockedFramebuffer
    {
        public IntPtr Address => bitmap.GetPixels();

        public PixelSize Size => new(bitmap.Width, bitmap.Height);

        public int RowBytes => bitmap.RowBytes;

        public Vector Dpi => new(96, 96);

        public PixelFormat Format => PixelFormat.Bgra8888;

        public AlphaFormat AlphaFormat => bitmap.AlphaType switch
        {
            SKAlphaType.Premul => Avalonia.Platform.AlphaFormat.Premul,
            SKAlphaType.Unpremul => Avalonia.Platform.AlphaFormat.Unpremul,
            SKAlphaType.Opaque => Avalonia.Platform.AlphaFormat.Opaque,
            _ => throw new InvalidOperationException(
                $"Unsupported Skia alpha type '{bitmap.AlphaType}'."),
        };

        public void Dispose()
        {
        }
    }
}
