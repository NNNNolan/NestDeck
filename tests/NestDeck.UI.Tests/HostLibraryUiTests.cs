using System.Diagnostics;
using System.Globalization;
using System.Xml.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.Core.Connections;
using NestDeck.Core.Hosts;
using NestDeck.Core.Security;
using NestDeck.Data.Hosts;
using NestDeck.Services.Hosts;
using NestDeck.Models.Hosts;
using NestDeck.Resources;
using NestDeck.Styles;
using NestDeck.ViewModels.Hosts;
using NestDeck.ViewModels.Workspace;
using NestDeck.Views.Hosts;
using NestDeck.Views.Workspace;
using TKCode.Arc;

namespace NestDeck.UI.Tests;

[TestClass]
public sealed class HostLibraryUiTests
{
    public TestContext TestContext { get; set; } = null!;

    private string _testDirectory = null!;
    private string _databasePath = null!;
    private SqliteHostStore _hostStore = null!;
    private UiMemorySecretStore _secretStore = null!;
    private HostLibraryService _service = null!;

    [TestInitialize]
    public void Initialize()
    {
        Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
        _testDirectory = Path.Combine(Path.GetTempPath(), "NestDeck.UI.Tests", Guid.NewGuid().ToString("N"));
        _databasePath = Path.Combine(_testDirectory, "remote.db");
        _hostStore = new SqliteHostStore(_databasePath);
        _secretStore = new UiMemorySecretStore();
        _service = new HostLibraryService(_hostStore, _secretStore);
    }

    [TestCleanup]
    public void Cleanup()
    {
        _service.Dispose();
        _hostStore.Dispose();
        _secretStore.Dispose();
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_testDirectory))
        {
            Directory.Delete(_testDirectory, recursive: true);
        }
    }

    [TestMethod]
    public async Task PrivateKeyPicker_SelectsReadOnlyPathAndPreservesCancellation()
    {
        await RunUiAsync(async () =>
        {
            Palette.Apply(dark: false);
            var workspace = new WorkspaceViewModel(_service, new UiSshConnectionFactory());
            var window = new WorkspaceWindow(workspace);
            try
            {
                window.Show();
                await OpenNewHostEditorAsync(window, workspace);
                var editor = workspace.HostLibrary.Editor;
                Assert.IsNotNull(editor);
                editor.Name = "Private key picker";
                editor.Address = "192.0.2.78";
                editor.Username = "operator";
                editor.SshAuthenticationMethod = SshAuthenticationMethod.PrivateKey;
                await WaitUntilAsync(
                    () => FindNamedOrDefault<TKCode.Arc.Button>(window, "ChoosePrivateKeyFileButton") is { IsEffectivelyVisible: true },
                    "The private key picker did not appear.");
                var input = FindNamed<TKCode.Arc.Input>(window, "PrivateKeyFileInput");
                var passphrase = FindNamed<PasswordField>(window, "PrivateKeyPassphraseField");
                Assert.IsTrue(passphrase.IsEffectivelyVisible);
                foreach (var dark in new[] { true, false })
                {
                    Palette.Apply(dark);
                    Dispatcher.UIThread.RunJobs();
                    var expected = ((ISolidColorBrush)Application.Current!.Resources["SurfaceSubtle"]!).Color;
                    foreach (var field in new Control[] { input, passphrase })
                    {
                        var sample = new Rect(0, field.Bounds.Height - 20, field.Bounds.Width, 12);
                        var pixel = RenderedFrameSampler.Sample(field, sample);
                        Assert.AreEqual(expected, Color.FromArgb(pixel.Alpha, pixel.Red, pixel.Green, pixel.Blue));
                    }
                }
                var button = FindNamed<TKCode.Arc.Button>(window, "ChoosePrivateKeyFileButton");
                var view = window.GetVisualDescendants().OfType<HostLibraryView>().Single();
                Assert.IsTrue(input.IsReadOnly);
                Assert.IsTrue(button.IsEnabled);

                var selectedPath = Path.Combine(_testDirectory, "selected-private-key");
                TopLevel? owner = null;
                view.ChoosePrivateKeyFile = topLevel =>
                {
                    owner = topLevel;
                    var hostLoaded = typeof(HostLibraryView)
                        .GetField("_loaded", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
                        ?.GetValue(view);
                    TestContext.WriteLine(
                        $"Private-key callback state hostLoaded={hostLoaded} hostOwnerMatchesWindow={ReferenceEquals(TopLevel.GetTopLevel(view), window)} callbackOwnerMatchesWindow={ReferenceEquals(topLevel, window)} editorOpen={editor.IsOpen} privateKeyMode={editor.ShowPrivateKeyReference} currentEditor={ReferenceEquals(workspace.HostLibrary.Editor, editor)}");
                    return Task.FromResult<string?>(selectedPath);
                };
                button.RaiseEvent(new RoutedEventArgs(TKCode.Arc.Button.ClickEvent));
                Assert.AreSame(window, owner, "The real private-key button must invoke the picker with its owning window.");
                Assert.AreEqual(selectedPath, editor.PrivateKeyReference,
                    "The completed picker callback must apply its result to the current open editor.");
                await WaitUntilAsync(() => input.Text == selectedPath, "The selected private key path did not appear.");
                Assert.IsFalse(File.Exists(selectedPath), "Choosing a path must not read or create the private key file.");
                Assert.IsTrue(input.Focus());
                window.KeyTextInput("manual-path");
                Assert.AreEqual(selectedPath, input.Text, "The file selection must remain read-only.");
                Assert.AreEqual("Private key picker", editor.Name, "Loading the name field must not steal focus from the picker.");

                view.ChoosePrivateKeyFile = _ => Task.FromResult<string?>(null);
                await view.PickPrivateKeyFileAsync();
                Assert.AreEqual(selectedPath, editor.PrivateKeyReference, "Cancelling must retain the selected file.");
                Assert.IsNull(editor.PrivateKeyReferenceError);

                const string sensitiveFailure = "private key contents must not be shown";
                view.ChoosePrivateKeyFile = _ => Task.FromException<string?>(new IOException(sensitiveFailure));
                await view.PickPrivateKeyFileAsync();
                Assert.AreEqual(Strings.Get("PrivateKeyFilePickerError"), editor.PrivateKeyReferenceError);
                Assert.IsNotNull(editor.PrivateKeyReferenceError);
                Assert.AreEqual(selectedPath, editor.PrivateKeyReference);
                Assert.IsFalse(editor.PrivateKeyReferenceError.Contains(sensitiveFailure, StringComparison.Ordinal));

                view.ChoosePrivateKeyFile = _ => Task.FromResult<string?>("relative-private-key");
                await view.PickPrivateKeyFileAsync();
                Assert.AreEqual(Strings.Get("PrivateKeyFilePickerError"), editor.PrivateKeyReferenceError);
                Assert.AreEqual(selectedPath, editor.PrivateKeyReference);

                view.ChoosePrivateKeyFile = _ => Task.FromResult<string?>(selectedPath);
                await view.PickPrivateKeyFileAsync();
                Assert.IsNull(editor.PrivateKeyReferenceError);
                await editor.SaveCommand.ExecuteAsync(null);
                Assert.IsFalse(editor.IsOpen, $"{editor.SaveError} {editor.AddressError} {editor.GroupPathError} {editor.PrivateKeyReferenceError}");
                var saved = (await _service.ListAsync()).Single(host => host.Name == "Private key picker");
                Assert.AreEqual(selectedPath, saved.PrivateKeyReference);
                Assert.AreEqual(SshAuthenticationMethod.PrivateKey, saved.SshOptions.AuthenticationMethod);
                Assert.IsNull(saved.SshOptions.PrivateKeyPassphraseReference);
            }
            finally
            {
                window.Close();
                await workspace.DisposeAsync();
            }
        });
    }

    [DataTestMethod]
    [DataRow("protocol")]
    [DataRow("authentication")]
    [DataRow("closed")]
    public async Task PrivateKeyPicker_RejectsLateSelectionsAfterEditorChanges(string change)
    {
        await RunUiAsync(async () =>
        {
            Palette.Apply(dark: false);
            var workspace = new WorkspaceViewModel(_service, new UiSshConnectionFactory());
            var window = new WorkspaceWindow(workspace);
            var selection = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                window.Show();
                await OpenNewHostEditorAsync(window, workspace);
                var editor = workspace.HostLibrary.Editor;
                Assert.IsNotNull(editor);
                editor.SshAuthenticationMethod = SshAuthenticationMethod.PrivateKey;
                editor.PrivateKeyReference = Path.Combine(_testDirectory, "original-private-key");
                await WaitUntilAsync(
                    () => FindNamedOrDefault<TKCode.Arc.Button>(window, "ChoosePrivateKeyFileButton") is { IsEffectivelyVisible: true },
                    "The private key picker did not appear.");
                var view = window.GetVisualDescendants().OfType<HostLibraryView>().Single();
                var calls = 0;
                view.ChoosePrivateKeyFile = _ => { calls++; return selection.Task; };
                var picking = view.PickPrivateKeyFileAsync();
                Assert.IsTrue(editor.IsChoosingPrivateKeyFile);
                Assert.IsFalse(editor.SaveCommand.CanExecute(null));
                Assert.IsFalse(editor.CanChoosePrivateKeyFile);
                await view.PickPrivateKeyFileAsync();
                Assert.AreEqual(1, calls, "A pending picker must not open another dialog.");

                if (change == "protocol")
                {
                    editor.Protocol = ConnectionProtocol.Rdp;
                    editor.Protocol = ConnectionProtocol.Ssh;
                }
                else if (change == "authentication")
                {
                    editor.SshAuthenticationMethod = SshAuthenticationMethod.Password;
                    editor.SshAuthenticationMethod = SshAuthenticationMethod.PrivateKey;
                }
                else
                {
                    editor.CancelCommand.Execute(null);
                }

                selection.SetResult(Path.Combine(_testDirectory, "late-private-key"));
                await picking;
                Assert.AreEqual(Path.Combine(_testDirectory, "original-private-key"), editor.PrivateKeyReference);
                Assert.IsFalse(editor.IsChoosingPrivateKeyFile);
                Assert.IsNull(editor.PrivateKeyReferenceError);
            }
            finally
            {
                selection.TrySetResult(null);
                window.Close();
                await workspace.DisposeAsync();
            }
        });
    }

    [TestMethod]
    public async Task RealDatabase_LoadsFiltersAndMutatesHosts()
    {
        var first = await _service.CreateAsync(CreateHost("Build runner", "10.0.0.8", "Ops/Build", "ci"));
        _ = await _service.CreateAsync(CreateHost("Windows desktop", "10.0.0.9", "Office", "design"));

        await RunUiAsync(async () =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
            Palette.Apply(dark: false);
            var viewModel = new HostLibraryViewModel(_service);
            try
            {
                await viewModel.InitializeAsync();

                Assert.AreEqual(2, viewModel.Hosts.Count);
                Assert.IsTrue(viewModel.Groups.Any(group => group.Path == "Ops/Build"));

                viewModel.SearchText = "ci";
                await WaitUntilAsync(
                    () => viewModel.Hosts.Count == 1,
                    "The database search did not update the host list.");
                Assert.AreEqual(first.Id, viewModel.Hosts[0].Profile.Id);

                viewModel.SearchText = string.Empty;
                await WaitUntilAsync(
                    () => viewModel.Hosts.Count == 2,
                    "Clearing the search did not restore the host list.");
                viewModel.SelectedGroup = viewModel.Groups.Single(group => group.Path == "Ops/Build");
                await WaitUntilAsync(
                    () => viewModel.Hosts.Count == 1 && viewModel.Hosts[0].Profile.Id == first.Id,
                    "The group filter did not limit the host list.");

                viewModel.NewHostCommand.Execute(null);
                Assert.IsNotNull(viewModel.Editor);
                viewModel.Editor.Name = "New database";
                viewModel.Editor.Address = "10.0.0.10";
                viewModel.Editor.Username = "admin";
                viewModel.Editor.Protocol = ConnectionProtocol.Rdp;
                viewModel.Editor.PortText = "3389";
                viewModel.Editor.TagsText = "new, critical";
                await viewModel.Editor.SaveCommand.ExecuteAsync(null);

                var created = await _service.ListAsync(new HostLibraryQuery { SearchText = "New database" });
                Assert.AreEqual(1, created.Count);
                Assert.AreEqual(ConnectionProtocol.Rdp, created[0].Protocol);
                CollectionAssert.AreEqual(new[] { "new", "critical" }, created[0].Tags.ToArray());

                await viewModel.Hosts[0].TogglePinCommand.ExecuteAsync(null);
                var pinned = await _service.GetAsync(first.Id);
                Assert.IsNotNull(pinned);
                Assert.IsTrue(pinned.IsPinned);

                viewModel.Hosts.Single(card => card.Profile.Id == first.Id).DeleteCommand.Execute(null);
                Assert.IsTrue(viewModel.IsDeleteDialogOpen);
                await viewModel.ConfirmDeleteCommand.ExecuteAsync(null);
                Assert.IsNull(await _service.GetAsync(first.Id));
            }
            finally
            {
                viewModel.Dispose();
            }
        });
    }

    [TestMethod]
    public async Task HostSelection_UsesVisibleHostsAndBatchMovesWithLatestLayout()
    {
        var now = DateTimeOffset.UtcNow;
        var older = await _service.CreateAsync(
            CreateHost("Older unpinned", "[REDACTED]", "Ops", "old"));
        older = await _service.RecordSuccessfulConnectionAsync(
            older,
            now.AddHours(-2)) ?? older;
        var newer = await _service.CreateAsync(
            CreateHost("Newer unpinned", "[REDACTED]", "Source", "new"));
        newer = await _service.RecordSuccessfulConnectionAsync(
            newer,
            now.AddMinutes(-5)) ?? newer;
        var pinned = await _service.CreateAsync(
            CreateHost("Pinned older", "[REDACTED]", "Pinned", "pin") with
            {
                IsPinned = true
            });
        pinned = await _service.RecordSuccessfulConnectionAsync(
            pinned,
            now.AddDays(-1)) ?? pinned;

        await RunUiAsync(async () =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
            Palette.Apply(dark: false);
            var viewModel = new WorkspaceViewModel(_service, new UiSshConnectionFactory());
            var window = new WorkspaceWindow(viewModel);
            try
            {
                window.Show();
                await WaitUntilAsync(
                    () => viewModel.HostLibrary.Hosts.Count == 3,
                    "The host library did not load for selection.");

                var library = viewModel.HostLibrary;
                Assert.IsTrue(library.IsRecentSort);
                CollectionAssert.AreEqual(
                    new[] { pinned.Id, newer.Id, older.Id },
                    library.Hosts.Select(card => card.Profile.Id).ToArray());
                var selectNames = library.Hosts
                    .Select(card => Strings.Format("SelectHost", card.Name))
                    .ToHashSet(StringComparer.Ordinal);

                var tools = FindNamed<DropdownMenu>(window, "HostToolsMenu");
                tools.IsOpen = true;
                await WaitUntilAsync(() => tools.Menu.IsOpen, "Host actions did not open.");
                tools.Items.OfType<MenuEntry>().Single(entry =>
                    entry.Header?.ToString() == Strings.Get("SelectHosts")).PerformClick();
                await WaitUntilAsync(
                    () => library.IsSelectionMode &&
                          !tools.IsEffectivelyVisible &&
                          window.GetVisualDescendants()
                              .OfType<TKCode.Arc.Checkbox>()
                              .Count(checkbox =>
                                  checkbox.IsEffectivelyVisible &&
                                  selectNames.Contains(
                                      AutomationProperties.GetName(checkbox) ?? string.Empty)) == 3,
                    "Selection mode did not open.");

                var visibleCheckboxes = window.GetVisualDescendants()
                    .OfType<TKCode.Arc.Checkbox>()
                    .Where(checkbox =>
                        checkbox.IsEffectivelyVisible &&
                        selectNames.Contains(
                            AutomationProperties.GetName(checkbox) ?? string.Empty))
                    .ToArray();
                Assert.AreEqual(3, visibleCheckboxes.Length);
                Assert.IsFalse(tools.IsEffectivelyVisible);
                Assert.IsFalse(window.GetVisualDescendants()
                    .OfType<TKCode.Arc.Button>()
                    .Any(button =>
                        button.IsEffectivelyVisible &&
                        AutomationProperties.GetName(button) ==
                        Strings.Format("ConnectHost", newer.Name)));

                var selectAll = window.GetVisualDescendants()
                    .OfType<TKCode.Arc.Button>()
                    .Single(button =>
                        button.IsEffectivelyVisible &&
                        AutomationProperties.GetName(button) == Strings.Get("SelectAllHosts"));
                selectAll.Command!.Execute(null);
                Assert.AreEqual(3, library.SelectionCount);

                library.SearchText = "Newer";
                await WaitUntilAsync(
                    () => library.Hosts.Count == 1 && library.SelectionCount == 1,
                    "Filtering did not limit the selected hosts to the visible result.");

                var moveMenu = FindNamed<DropdownMenu>(window, "MoveGroupMenu");
                await WaitUntilAsync(() => !tools.Menu.IsOpen && moveMenu.IsEffectivelyVisible && moveMenu.Bounds.Width > 0,
                    "The batch toolbar did not become available.");
                moveMenu.IsOpen = true;
                await WaitUntilAsync(
                    () => moveMenu.Menu.IsOpen &&
                          library.MoveGroupMenuItems
                              .OfType<MenuEntry>()
                              .Any(entry =>
                                  string.Equals(
                                      entry.Header?.ToString(),
                                      "Ops",
                                      StringComparison.Ordinal)),
                    "The move target menu did not expose the persisted group.");
                library.MoveGroupMenuItems
                    .Single(entry => entry.Header?.ToString() == "Ops")
                    .PerformClick();

                await WaitUntilAsync(
                    () => !library.IsSelectionMode &&
                          library.Hosts.Single().Profile.GroupPath == "Ops",
                    "The selected visible host was not moved.");
                var movedHost = await _service.GetAsync(newer.Id);
                Assert.IsNotNull(movedHost);
                Assert.AreEqual("Ops", movedHost.GroupPath);
                Assert.AreEqual(newer.Revision + 1, movedHost.Revision);
                Assert.AreEqual(
                    "Ops",
                    (await _service.GetAsync(older.Id))!.GroupPath);
                Assert.AreEqual(
                    "Pinned",
                    (await _service.GetAsync(pinned.Id))!.GroupPath);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [TestMethod]
    public async Task GroupHeader_CreatesEmptyGroupAndContextMenuDeletesSubtreeAfterConfirmation()
    {
        var host = await _service.CreateAsync(
            CreateHost("Grouped host", "[REDACTED]", "Ops/Prod", "api"));
        var originalRevision = host.Revision;

        await RunUiAsync(async () =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
            Palette.Apply(dark: false);
            var viewModel = new WorkspaceViewModel(_service, new UiSshConnectionFactory());
            var window = new WorkspaceWindow(viewModel);
            try
            {
                window.Show();
                await WaitUntilAsync(
                    () => !viewModel.HostLibrary.IsBusy &&
                          !viewModel.HostLibrary.IsMutating &&
                          viewModel.HostLibrary.Groups.Any(group => group.Path == "Ops/Prod"),
                    "The group tabs did not load.");

                Assert.IsNull(FindNamedOrDefault<DropdownMenu>(window, "HostGroupMenu"));
                var createGroupButton = window.GetVisualDescendants()
                    .OfType<TKCode.Arc.Button>()
                    .Single(button =>
                        button.IsEffectivelyVisible &&
                        AutomationProperties.GetName(button) == Strings.Get("CreateGroup"));
                var groupTree = FindNamed<TKCode.Arc.TreeView>(window, "GroupTree");
                var buttonTop = createGroupButton.TranslatePoint(new Point(0, 0), window)!.Value.Y;
                var treeTop = groupTree.TranslatePoint(new Point(0, 0), window)!.Value.Y;
                Assert.IsTrue(
                    buttonTop < treeTop,
                    "The create group button must sit in the group header above the group tree.");
                createGroupButton.Command!.Execute(null);
                await WaitUntilAsync(
                    () => viewModel.HostLibrary.IsCreateGroupDialogOpen &&
                          FindNamedOrDefault<TKCode.Arc.Dialog>(
                              window,
                              "CreateGroupDialog") is { IsOpen: true },
                    "The create group dialog did not open.");

                viewModel.HostLibrary.NewGroupPath = "Ops/Empty";
                await viewModel.HostLibrary.ConfirmCreateGroupCommand.ExecuteAsync(null);
                await WaitUntilAsync(
                    () => viewModel.HostLibrary.Groups.Any(group => group.Path == "Ops/Empty"),
                    "The empty group was not created.");

                viewModel.HostLibrary.SearchText = "Grouped host";
                viewModel.HostLibrary.SelectedGroup = viewModel.HostLibrary.Groups
                    .Single(group => group.Path == "Ops/Prod");
                await WaitUntilAsync(
                    () => viewModel.HostLibrary.Hosts.Count == 1 &&
                          viewModel.HostLibrary.Hosts[0].Profile.Id == host.Id,
                    "The current group filter did not load its host.");

                var groupMenu = TKCode.Arc.ContextMenu.GetMenu(groupTree);
                Assert.IsNotNull(groupMenu);
                RaiseContextRequested(GroupRow(groupTree, "Ops"));
                await WaitUntilAsync(
                    () => groupMenu.IsOpen &&
                          groupMenu.Items.OfType<MenuEntry>().Any(entry =>
                              entry.IsEnabled &&
                              entry.Header?.ToString() == Strings.Get("DeleteGroup")),
                    "The group context menu did not expose the delete action.");
                CollectionAssert.AreEqual(
                    new[] { Strings.Get("RenameGroup"), Strings.Get("DeleteGroup") },
                    groupMenu.Items.OfType<MenuEntry>()
                        .Select(entry => entry.Header?.ToString())
                        .ToArray());
                groupMenu.Items.OfType<MenuEntry>()
                    .Single(entry => entry.Header?.ToString() == Strings.Get("DeleteGroup"))
                    .PerformClick();
                await WaitUntilAsync(
                    () => viewModel.HostLibrary.IsDeleteGroupDialogOpen &&
                          FindNamedOrDefault<TKCode.Arc.Dialog>(
                              window,
                              "DeleteGroupDialog") is { IsOpen: true },
                    "The delete group confirmation did not open.");
                Assert.AreEqual(
                    Strings.Format("DeleteGroupTitle", "Ops"),
                    viewModel.HostLibrary.DeleteGroupTitle);

                await viewModel.HostLibrary.ConfirmDeleteGroupCommand.ExecuteAsync(null);
                await WaitUntilAsync(
                    () => viewModel.HostLibrary.Groups.All(group =>
                              !group.Path.Equals("Ops", StringComparison.OrdinalIgnoreCase) &&
                              !group.Path.StartsWith("Ops/", StringComparison.OrdinalIgnoreCase)) &&
                          viewModel.HostLibrary.SelectedGroup?.Path == string.Empty &&
                          viewModel.HostLibrary.SearchText == "Grouped host" &&
                          viewModel.HostLibrary.Hosts.Count == 1 &&
                          viewModel.HostLibrary.Hosts[0].Profile.Id == host.Id,
                    "Deleting the current group filter did not return its host in the search results.");

                var stored = await _service.GetAsync(host.Id);
                Assert.IsNotNull(stored);
                Assert.AreEqual(string.Empty, stored.GroupPath);
                Assert.AreEqual(originalRevision + 1, stored.Revision);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [TestMethod]
    public async Task GroupContextMenu_RenamesSubtreePreservesSelectionAndRejectsConflicts()
    {
        var host = await _service.CreateAsync(
            CreateHost("Grouped host", "[REDACTED]", "Ops/Prod", "api"));
        await _service.CreateGroupAsync("Keep");
        var originalRevision = host.Revision;

        await RunUiAsync(async () =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
            Palette.Apply(dark: false);
            var viewModel = new WorkspaceViewModel(_service, new UiSshConnectionFactory());
            var window = new WorkspaceWindow(viewModel);
            try
            {
                window.Show();
                var library = viewModel.HostLibrary;
                await WaitUntilAsync(
                    () => !library.IsBusy &&
                          library.Groups.Any(group => group.Path == "Ops/Prod"),
                    "The group tree did not load.");

                library.SelectScope(library.Groups.Single(group => group.Path == "Ops/Prod"));
                var groupTree = FindNamed<TKCode.Arc.TreeView>(window, "GroupTree");
                var groupMenu = TKCode.Arc.ContextMenu.GetMenu(groupTree);
                Assert.IsNotNull(groupMenu);
                RaiseContextRequested(GroupRow(groupTree, "Ops"));
                await WaitUntilAsync(
                    () => groupMenu.IsOpen &&
                          groupMenu.Items.OfType<MenuEntry>().Any(entry =>
                              entry.IsEnabled &&
                              entry.Header?.ToString() == Strings.Get("RenameGroup")),
                    "The group context menu did not open on the group row.");
                CollectionAssert.AreEqual(
                    new[] { Strings.Get("RenameGroup"), Strings.Get("DeleteGroup") },
                    groupMenu.Items.OfType<MenuEntry>()
                        .Select(entry => entry.Header?.ToString())
                        .ToArray());
                groupMenu.Items.OfType<MenuEntry>()
                    .Single(entry => entry.Header?.ToString() == Strings.Get("RenameGroup"))
                    .PerformClick();
                var renameDialog = FindNamed<TKCode.Arc.Dialog>(window, "RenameGroupDialog");
                await WaitUntilAsync(
                    () => library.IsRenameGroupDialogOpen && renameDialog.IsOpen,
                    "The rename group dialog did not open.");
                Assert.AreEqual("Ops", library.RenameGroupName);

                library.RenameGroupName = "Keep";
                await library.ConfirmRenameGroupCommand.ExecuteAsync(null);
                Assert.AreEqual(Strings.Get("GroupNameExists"), library.RenameGroupError);
                Assert.IsTrue(renameDialog.IsOpen);
                Assert.AreEqual("Ops/Prod", (await _service.GetAsync(host.Id))!.GroupPath);

                library.RenameGroupName = "Ops/New";
                await library.ConfirmRenameGroupCommand.ExecuteAsync(null);
                Assert.AreEqual(Strings.Get("GroupNameInvalid"), library.RenameGroupError);
                Assert.IsTrue(renameDialog.IsOpen);
                Assert.AreEqual("Ops/Prod", (await _service.GetAsync(host.Id))!.GroupPath);

                library.RenameGroupName = "Dev";
                await library.ConfirmRenameGroupCommand.ExecuteAsync(null);
                await WaitUntilAsync(
                    () => !library.IsRenameGroupDialogOpen &&
                          !renameDialog.IsOpen &&
                          library.Groups.Any(group => group.Path == "Dev/Prod") &&
                          library.Groups.All(group =>
                              !group.Path.Equals("Ops", StringComparison.OrdinalIgnoreCase) &&
                              !group.Path.StartsWith("Ops/", StringComparison.OrdinalIgnoreCase)) &&
                          library.SelectedGroup?.Path == "Dev/Prod" &&
                          library.Hosts.Count == 1 &&
                          library.Hosts[0].Profile.Id == host.Id,
                    "Renaming the group did not update the subtree and preserve the selection.");

                var stored = await _service.GetAsync(host.Id);
                Assert.IsNotNull(stored);
                Assert.AreEqual("Dev/Prod", stored.GroupPath);
                Assert.AreEqual(originalRevision + 1, stored.Revision);
                CollectionAssert.Contains((await _service.ListGroupsAsync()).ToArray(), "Keep");
            }
            finally
            {
                window.Close();
            }
        });
    }

    [TestMethod]
    public async Task MoveToDeletedGroup_ReportsMissingTargetAndRefreshesMenu()
    {
        var host = await _service.CreateAsync(
            CreateHost("Stale group host", "[REDACTED]", "Source", "stale"));
        await _service.CreateGroupAsync("Stale group");

        await RunUiAsync(async () =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
            var viewModel = new HostLibraryViewModel(_service);
            try
            {
                await viewModel.InitializeAsync();
                await _service.DeleteGroupAsync("Stale group");

                Assert.IsTrue(viewModel.MoveGroupMenuItems.Any(entry =>
                    entry.Header?.ToString() == "Stale group"));
                viewModel.ToggleSelectionModeCommand.Execute(null);
                var card = viewModel.Hosts.Single();
                card.IsSelected = true;
                Assert.AreEqual(1, viewModel.SelectionCount);

                viewModel.MoveGroupMenuItems
                    .Single(entry => entry.Header?.ToString() == "Stale group")
                    .PerformClick();

                await WaitUntilAsync(
                    () => viewModel.ErrorMessage == Strings.Get("GroupNotFound") &&
                          viewModel.MoveGroupMenuItems.All(entry =>
                              entry.Header?.ToString() != "Stale group") &&
                          viewModel.SelectionCount == 1 &&
                          viewModel.Hosts.Single().IsSelected,
                    "A deleted move target did not refresh the group menu and preserve the failed selection.");
                Assert.AreEqual(host.Id, viewModel.Hosts.Single().Profile.Id);
            }
            finally
            {
                viewModel.Dispose();
            }
        });
    }

    [TestMethod]
    public async Task BatchDelete_ClosesAvailableSessionsAndKeepsOnlyConflictSelected()
    {
        var first = await _service.CreateAsync(
            CreateHost("Batch active", "[REDACTED]", "Ops", "active"));
        var second = await _service.CreateAsync(
            CreateHost("Batch conflict", "[REDACTED]", "Ops", "conflict"));
        var activeHosts = new HashSet<Guid> { first.Id };

        await RunUiAsync(async () =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
            Palette.Apply(dark: false);
            var viewModel = new HostLibraryViewModel(
                _service,
                countHostSessions: id => activeHosts.Contains(id) ? 1 : 0,
                closeHostSessions: id =>
                {
                    activeHosts.Remove(id);
                    return Task.CompletedTask;
                });
            try
            {
                await viewModel.InitializeAsync();
                viewModel.ToggleSelectionModeCommand.Execute(null);
                viewModel.ToggleSelectAllVisibleCommand.Execute(null);
                Assert.AreEqual(2, viewModel.SelectionCount);

                var staleSecond = await _service.GetAsync(second.Id);
                Assert.IsNotNull(staleSecond);
                await _service.UpdateAsync(staleSecond with { Name = "Batch changed" });

                viewModel.RequestBatchDeleteCommand.Execute(null);
                Assert.IsTrue(viewModel.IsBatchDeleteDialogOpen);
                Assert.AreEqual(1, viewModel.BatchActiveSessionCount);
                Assert.AreEqual(
                    Strings.Format("DeleteSelectedHostsTitle", 2),
                    viewModel.DeleteSelectedHostsTitle);

                await viewModel.ConfirmBatchDeleteCommand.ExecuteAsync(null);
                await WaitUntilAsync(
                    () => viewModel.Hosts.Count == 1 &&
                          viewModel.SelectionCount == 1,
                    "Batch delete did not refresh the host list and selection.");

                Assert.IsFalse(viewModel.IsBatchDeleteDialogOpen);
                Assert.IsTrue(viewModel.IsSelectionMode);
                Assert.IsNull(await _service.GetAsync(first.Id));
                Assert.IsNotNull(await _service.GetAsync(second.Id));
                Assert.IsTrue(viewModel.Hosts.Single().IsSelected);
                Assert.AreEqual(second.Id, viewModel.Hosts.Single().Profile.Id);
                Assert.AreEqual(
                    Strings.Format("DeleteSelectedConflict", 1, 1),
                    viewModel.ErrorMessage);
                Assert.AreEqual(0, activeHosts.Count);
            }
            finally
            {
                viewModel.Dispose();
            }
        });
    }

    [TestMethod]
    public async Task HostEditor_SshNetworkSavesProxySeparatelyAndEditsForwardingRules()
    {
        var jump = await _service.CreateAsync(CreateHost("Jump", "jump.test", ""));
        await RunUiAsync(async () =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("zh-Hans"));
            Palette.Apply(dark: false);
            var workspace = new WorkspaceViewModel(_service, new UiSshConnectionFactory());
            var window = new WorkspaceWindow(workspace);
            try
            {
                window.Show();
                await WaitUntilAsync(() => workspace.HostLibrary.HasHosts, "Missing jump host.");
                var size = await SetWindowToMinimumAsync(window);
                var dialog = await OpenNewHostEditorAsync(window, workspace);
                var editor = workspace.HostLibrary.Editor!;
                editor.Name = "Private SSH";
                editor.Address = "target.test";
                editor.Username = "operator";
                var network = FindNamed<TKCode.Arc.Button>(window, "SshNetworkButton");
                network.Command!.Execute(null);
                await WaitUntilAsync(() => FindNamedOrDefault<Select>(window, "SshJumpHostSelect") is { IsEffectivelyVisible: true },
                    "SSH network settings did not open.");
                FindNamed<Select>(window, "SshJumpHostSelect").SelectedItem = editor.JumpHostChoices.Single(c => c.Id == jump.Id);
                FindNamed<Select>(window, "SshProxySelect").SelectedValue = SshProxyKind.Socks5;
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual("1080", editor.ProxyPort);
                FindNamed<TKCode.Arc.Input>(window, "SshProxyHostInput").Text = "proxy.test";
                editor.ProxyUsername = "proxy-user";
                var password = new string('p', 20);
                FindNamed<PasswordField>(window, "SshProxyPasswordField").Text = password;
                FindNamed<TKCode.Arc.Button>(window, "SshAddTunnelButton").Command!.Execute(null);
                var rule = editor.TunnelRules.Single();
                rule.BindPort = "8080";
                rule.TargetPort = "80";
                rule.AutoStart = true;
                await WaitUntilAsync(() => window.GetVisualDescendants().OfType<SshTunnelEditorView>()
                    .Any(view => view.Bounds.Height > 0), "Tunnel settings did not render.");
                var name = FindNamed<TKCode.Arc.Input>(window, "TunnelName");
                Assert.IsTrue(name.IsEffectivelyVisible);
                name.Text = "  应用预览  ";
                Assert.AreEqual(name.Text, rule.Name);
                AssertRectInside(GetWindowBounds(dialog.Surface!, window), new Rect(size), "SSH network settings");
                var directory = Path.Combine(FindRepositoryRoot(), "artifacts", "ui-snapshots");
                Directory.CreateDirectory(directory);
                CaptureScreenshot(window, directory, "editor-ssh-network.png", (int)size.Height, (int)size.Width);

                network.Command.Execute(null);
                await editor.SaveCommand.ExecuteAsync(null);
                Assert.IsFalse(editor.IsOpen, editor.OptionsError ?? editor.SaveError);
                var saved = (await _service.ListAsync()).Single(h => h.Id != jump.Id);
                Assert.AreEqual(jump.Id, saved.SshOptions.JumpHostId);
                Assert.AreEqual(new SshProxyOptions(SshProxyKind.Socks5, "proxy.test", 1080, "proxy-user"), saved.SshOptions.Proxy);
                Assert.AreEqual(new SshTunnel(SshTunnelKind.Local, "127.0.0.1", 8080, "127.0.0.1", 80, true, "应用预览"),
                    saved.SshOptions.Tunnels.Single());
                Assert.IsNull(saved.CredentialReference);
                Assert.IsTrue(HostSecretReferences.TryGetSshProxy(saved.Id, saved.SshOptions.ProxyCredentialReference, out var reference));
                using var stored = await _secretStore.ResolveAsync(reference, CancellationToken.None);
                Assert.IsTrue(stored?.CopyAsString() == password);
                Assert.AreEqual(string.Empty, editor.ProxyPassword);

                var edit = new HostEditorViewModel(_service, [], saved, static () => Task.CompletedTask, availableHosts: [jump, saved]);
                Assert.AreEqual("应用预览", edit.TunnelRules.Single().Name);
                edit.TunnelRules.Single().Name = "a\nb";
                await edit.SaveCommand.ExecuteAsync(null);
                Assert.AreEqual(Strings.Format("SshTunnelNameInvalid", SshTunnel.MaxNameLength), edit.OptionsError);
                edit.TunnelRules.Single().Name = string.Empty;
                Assert.IsFalse(edit.JumpHostChoices.Any(choice => choice.Id == saved.Id));
                Assert.AreEqual(Strings.Get("LoginPasswordKeep"), edit.ProxyPasswordPlaceholder);
                edit.ProxyHost = "different.test";
                await edit.SaveCommand.ExecuteAsync(null);
                Assert.AreEqual(Strings.Get("SshProxyPasswordInvalid"), edit.OptionsError);
                Assert.IsTrue(edit.IsSshNetworkOpen);
                edit.ProxyKind = SshProxyKind.None;
                edit.RemoveTunnelCommand.Execute(edit.TunnelRules.Single());
                await edit.SaveCommand.ExecuteAsync(null);
                Assert.IsFalse(edit.IsOpen, edit.SaveError);
                Assert.IsFalse(await _secretStore.ExistsAsync(reference, CancellationToken.None));
                var updated = await _service.GetAsync(saved.Id);
                Assert.IsNull(updated!.SshOptions.Proxy);
                Assert.IsEmpty(updated.SshOptions.Tunnels);
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
                Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
            }
        });
    }

    [TestMethod]
    public async Task SshRetryReloadsProxyPasswordAndSavedTunnelsForTheSameEndpoint()
    {
        using var original = SecretMaterial.FromString(Guid.NewGuid().ToString("N"));
        using var replacement = SecretMaterial.FromString(Guid.NewGuid().ToString("N"));
        var host = await _service.CreateAsync(CreateHost("Retry", "server.test", "") with
        {
            SshOptions = new SshOptions
            {
                Proxy = new SshProxyOptions(SshProxyKind.HttpConnect, "proxy.test", 8080, "operator"),
                Tunnels = [new(SshTunnelKind.Dynamic, "127.0.0.1", 1080, AutoStart: true)]
            }
        }, null, original);
        var ssh = new UiSshConnectionFactory();
        ssh.EnqueueFailure(new HostConnectionException(HostConnectionError.ProxyCredentials, "Missing"));
        ssh.EnqueueConnection(new FakeSshSessionConnection(new FakeSshTerminalChannel()));
        var files = new UiSftpConnectionFactory();
        files.EnqueueFailure(new HostConnectionException(HostConnectionError.ProxyCredentials, "Missing"));
        files.EnqueueSession(new UiSftpDirectorySession());

        await RunUiAsync(async () =>
        {
            await using var workspace = new WorkspaceViewModel(_service, ssh, filesFactory: files);
            await workspace.ConnectHostAsync(host);
            var tab = workspace.SelectedSession!;
            Assert.IsTrue(tab.CanReconnect);
            Assert.AreEqual(Strings.Get("SshProxyCredentialUnavailable", Strings.Culture), tab.StatusDescription);
            var updated = await _service.UpdateAsync(host with
            {
                SshOptions = host.SshOptions with { Tunnels = [] }
            }, null, replacement);
            Assert.AreNotEqual(host.SshOptions.ProxyCredentialReference, updated.SshOptions.ProxyCredentialReference);

            await tab.ReconnectCommand.ExecuteAsync(null);
            Assert.IsTrue(tab.IsConnected, tab.StatusDescription);
            Assert.IsEmpty(tab.Tunnels.Items);
            Assert.AreEqual(updated.SshOptions.ProxyCredentialReference, ssh.LastHost?.SshOptions.ProxyCredentialReference);
            await tab.ToggleFilesCommand.ExecuteAsync(null);
            var pane = tab.Files!.Pane;
            Assert.IsTrue(pane.CanRetry);
            Assert.AreEqual(updated.SshOptions.ProxyCredentialReference, files.LastHost?.SshOptions.ProxyCredentialReference);
            var latest = (await _service.GetAsync(host.Id))!;
            var rotated = await _service.UpdateAsync(latest, null, original);
            await pane.RetryAsync();
            Assert.IsTrue(pane.IsReady, pane.ErrorMessage);
            Assert.AreEqual(rotated.SshOptions.ProxyCredentialReference, files.LastHost?.SshOptions.ProxyCredentialReference);

            await tab.DisconnectCommand.ExecuteAsync(null);
            await WaitUntilAsync(() => tab.CanReconnect, "The SSH tab did not disconnect.");
            await _service.UpdateAsync(rotated with { Address = "other.test" });
            await tab.ReconnectCommand.ExecuteAsync(null);
            Assert.AreEqual(Strings.Get("ReconnectTargetChanged", Strings.Culture), tab.StatusDescription);
            Assert.AreEqual(2, ssh.ConnectCount);
        });
    }

    [TestMethod]
    public async Task HostEditor_OnlySocks5LimitsProxyPasswordTo255Utf8Bytes()
    {
        await RunUiAsync(async () =>
        {
            var password = new string('密', 85);
            var editor = new HostEditorViewModel(_service, [], null, static () => Task.CompletedTask)
            {
                Name = "Proxy",
                Address = "target.test",
                Username = "operator",
                ProxyKind = SshProxyKind.Socks5,
                ProxyHost = "proxy.test",
                ProxyUsername = "proxy-user",
                ProxyPassword = password
            };

            await editor.SaveCommand.ExecuteAsync(null);
            Assert.IsFalse(editor.IsOpen, editor.OptionsError ?? editor.SaveError);
            var saved = (await _service.ListAsync()).Single();
            var edit = new HostEditorViewModel(_service, [], saved, static () => Task.CompletedTask);
            edit.ProxyPassword = password + "x";
            await edit.SaveCommand.ExecuteAsync(null);

            Assert.IsTrue(edit.IsOpen);
            Assert.IsTrue(edit.IsSshNetworkOpen);
            Assert.AreEqual(Strings.Get("SshSocks5PasswordTooLong"), edit.OptionsError);
            Assert.AreEqual(1, _secretStore.SaveCount);

            edit.ProxyKind = SshProxyKind.HttpConnect;
            edit.ProxyPassword = password + "x";
            await edit.SaveCommand.ExecuteAsync(null);
            Assert.IsFalse(edit.IsOpen, edit.OptionsError ?? edit.SaveError);
            Assert.AreEqual(2, _secretStore.SaveCount);
        });
    }

    [TestMethod]
    public async Task HostEditor_SavesAndClearsPrivateKeyPassphrase()
    {
        await RunUiAsync(async () =>
        {
            var editor = new HostEditorViewModel(_service, [], null, static () => Task.CompletedTask)
            {
                Name = "Key",
                Address = "192.0.2.78",
                Username = "operator",
                SshAuthenticationMethod = SshAuthenticationMethod.PrivateKey,
                PrivateKeyReference = Path.Combine(_testDirectory, "private-key"),
                LoginPassword = new string('p', 24)
            };
            await editor.SaveCommand.ExecuteAsync(null);
            Assert.IsFalse(editor.IsOpen, editor.SaveError);
            var saved = (await _service.ListAsync()).Single();
            Assert.IsNull(saved.CredentialReference);
            Assert.IsTrue(HostSecretReferences.TryGetSshPrivateKeyPassphrase(
                saved.Id, saved.SshOptions.PrivateKeyPassphraseReference, out _));
            var reopened = new HostEditorViewModel(_service, [], saved, static () => Task.CompletedTask);
            await reopened.LoadStoredLoginPasswordAsync();
            Assert.AreEqual(new string('p', 24), reopened.LoginPassword);
            reopened.LoginPassword = string.Empty;
            await reopened.SaveCommand.ExecuteAsync(null);
            Assert.IsFalse(reopened.IsOpen, reopened.SaveError);
            Assert.IsNull((await _service.ListAsync()).Single().SshOptions.PrivateKeyPassphraseReference);
        });
    }

    [TestMethod]
    public async Task HostEditor_LoadsStoredPasswordAndKeepsTargetBoundReuseRules()
    {
        var storedPassword = new string('p', 24);
        var replacementPassword = new string('q', 24);
        HostProfile host;
        using (var secret = SecretMaterial.FromString(storedPassword))
        {
            host = await _service.CreateAsync(
                CreateHost("Stored password", "[REDACTED]", "Production") with
                {
                    CredentialStrategy = CredentialStrategy.StoredReference
                },
                secret);
        }

        var writesAfterCreate = _secretStore.SaveCount;

        await RunUiAsync(async () =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
            var editor = new HostEditorViewModel(
                _service,
                Array.Empty<string>(),
                host,
                static () => Task.CompletedTask);

            Assert.AreEqual(string.Empty, editor.LoginPassword);
            await editor.LoadStoredLoginPasswordAsync();

            Assert.AreEqual(storedPassword, editor.LoginPassword);
            Assert.IsFalse(editor.IsLoginPasswordRevealed);
            Assert.IsNull(editor.SaveError);

            editor.Name = "Stored password renamed";
            await editor.SaveCommand.ExecuteAsync(null);

            var unchanged = await _service.GetAsync(host.Id);
            Assert.IsNotNull(unchanged);
            Assert.AreEqual(host.CredentialReference, unchanged.CredentialReference);
            Assert.AreEqual(writesAfterCreate, _secretStore.SaveCount);

            editor = new HostEditorViewModel(
                _service,
                Array.Empty<string>(),
                unchanged,
                static () => Task.CompletedTask);
            await editor.LoadStoredLoginPasswordAsync();
            Assert.AreEqual(storedPassword, editor.LoginPassword);

            editor.Address = "editor-new-target.example";
            Assert.AreEqual(string.Empty, editor.LoginPassword);
            Assert.AreEqual(string.Empty, editor.LoginPasswordPlaceholder);
            await editor.SaveCommand.ExecuteAsync(null);

            Assert.IsTrue(editor.IsOpen);
            Assert.AreEqual(
                Strings.Get("LoginPasswordRequired"),
                editor.LoginPasswordError);
            var rejected = await _service.GetAsync(host.Id);
            Assert.IsNotNull(rejected);
            Assert.AreEqual(unchanged.Address, rejected.Address);
            Assert.AreEqual(unchanged.CredentialReference, rejected.CredentialReference);
            Assert.AreEqual(writesAfterCreate, _secretStore.SaveCount);

            editor.LoginPassword = replacementPassword;
            await editor.SaveCommand.ExecuteAsync(null);

            Assert.IsFalse(editor.IsOpen);
            Assert.IsNull(editor.LoginPasswordError);
            var changedTarget = await _service.GetAsync(host.Id);
            Assert.IsNotNull(changedTarget);
            Assert.AreEqual("editor-new-target.example", changedTarget.Address);
            Assert.AreNotEqual(unchanged.CredentialReference, changedTarget.CredentialReference);
            Assert.AreEqual(writesAfterCreate + 1, _secretStore.SaveCount);
            Assert.IsTrue(HostSecretReferences.TryGetSshLogin(
                changedTarget.Id,
                changedTarget.CredentialReference,
                out var changedReference));
            using var changedSecret = await _secretStore.ResolveAsync(
                changedReference,
                CancellationToken.None);
            Assert.IsNotNull(changedSecret);
            Assert.AreEqual(replacementPassword, changedSecret.CopyAsString());
        });
    }

    [TestMethod]
    public async Task Workspace_RendersBoundHostCardsAndAccessibleActions()
    {
        var host = await _service.CreateAsync(CreateHost("Atlas production", "192.0.2.24", "Production", "api"));

        await RunUiAsync(async () =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
            Palette.Apply(dark: false);
            var viewModel = new WorkspaceViewModel(_service, new UiSshConnectionFactory());
            var window = new WorkspaceWindow(viewModel);
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                await WaitUntilAsync(
                    () => window.GetVisualDescendants()
                        .OfType<TextBlock>()
                        .Any(text => text.Text == host.Name),
                    "The bound host card did not appear in the workspace.");

                Assert.AreEqual(1440d, window.Width);
                Assert.AreEqual(900d, window.Height);

                var names = window.GetVisualDescendants()
                    .OfType<TKCode.Arc.Button>()
                    .Select(button => AutomationProperties.GetName(button))
                    .Where(name => !string.IsNullOrWhiteSpace(name))
                    .ToArray();
                CollectionAssert.Contains(names, Strings.Get("NewHost"));
                Assert.IsTrue(names.Any(name => name!.Contains(host.Name, StringComparison.Ordinal)));

                var newHostButton = window.GetVisualDescendants()
                    .OfType<TKCode.Arc.Button>()
                    .First(button => AutomationProperties.GetName(button) == Strings.Get("NewHost"));
                newHostButton.Command?.Execute(null);
                Dispatcher.UIThread.RunJobs();
                Assert.IsNotNull(viewModel.HostLibrary.Editor);
                Assert.IsTrue(viewModel.HostLibrary.Editor.IsOpen);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [TestMethod]
    public async Task LanguageSwitch_RefreshesExistingHostCardWithoutChangingHost()
    {
        var host = await _service.CreateAsync(
            CreateRdpHost(
                "Remote desktop",
                "192.0.2.99",
                "Office",
                "design"));
        var storedBefore = await _service.GetAsync(host.Id);

        await RunUiAsync(async () =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
            Palette.Apply(dark: false);
            var viewModel = new WorkspaceViewModel(
                _service,
                new UiSshConnectionFactory());
            var window = new WorkspaceWindow(viewModel);
            try
            {
                window.Show();
                await WaitUntilAsync(
                    () => viewModel.HostLibrary.Hosts.Count == 1 &&
                          HasText(window, host.Name),
                    "The bound host card did not appear in the workspace.");
                Dispatcher.UIThread.RunJobs();

                var card = viewModel.HostLibrary.Hosts.Single();
                var profile = card.Profile;
                var cardSurface = window.GetVisualDescendants()
                    .OfType<Border>().Where(border => border.Classes.Contains("host-card"))
                    .Single(control =>
                        (AutomationProperties.GetName(control) ?? string.Empty)
                        .Contains(host.Name, StringComparison.Ordinal));
                var connect = FindCardButton(
                    cardSurface,
                    "ConnectHost",
                    host.Name);
                var more = FindCardButton(
                    cardSurface,
                    "MoreActions",
                    host.Name);
                var menu = cardSurface.GetVisualDescendants()
                    .OfType<DropdownMenu>()
                    .Single(candidate =>
                        ReferenceEquals(candidate.Trigger, more));
                var english = CultureInfo.GetCultureInfo("en");
                var chinese = CultureInfo.GetCultureInfo("zh-Hans");
                menu.IsOpen = true;
                await WaitUntilAsync(
                    () => menu.Menu.IsOpen,
                    "The host actions menu did not open.");
                var pinEntry = menu.Items
                    .OfType<MenuEntry>()
                    .ElementAt(3);
                Assert.AreSame(card, pinEntry.DataContext);
                Assert.AreEqual(card.PinActionLabel, pinEntry.Header);

                AssertHostCardChrome(
                    cardSurface,
                    connect,
                    menu,
                    more,
                    host,
                    english);

                Strings.UseCulture(chinese);
                await WaitUntilAsync(
                    () =>
                    {
                        Dispatcher.UIThread.RunJobs();
                        return AutomationProperties.GetName(cardSurface) ==
                               ExpectedHostCardName(host, chinese);
                    },
                    "The existing host card did not refresh.");

                Assert.AreEqual(
                    Strings.Get(card.IsPinned ? "Unpin" : "Pin", chinese),
                    card.PinActionLabel);
                Assert.AreSame(pinEntry, menu.Items
                    .OfType<MenuEntry>()
                    .ElementAt(3));
                Assert.AreSame(card, pinEntry.DataContext);
                Assert.AreEqual(card.PinActionLabel, pinEntry.Header);
                AssertHostCardChrome(
                    cardSurface,
                    connect,
                    menu,
                    more,
                    host,
                    chinese);
                Assert.AreSame(card, viewModel.HostLibrary.Hosts.Single());
                Assert.AreSame(profile, card.Profile);
                Assert.AreEqual(host.Id, card.HostId);
                Assert.IsTrue(
                    HasText(cardSurface, Strings.Get("Connect", chinese)));
                Assert.AreEqual(Strings.Get("More", chinese), ToolTip.GetTip(more));

                var storedAfter = await _service.GetAsync(host.Id);
                Assert.IsNotNull(storedBefore);
                Assert.IsNotNull(storedAfter);
                Assert.AreEqual(storedBefore.Id, storedAfter.Id);
                Assert.AreEqual(storedBefore.Revision, storedAfter.Revision);
                Assert.AreEqual(storedBefore.Name, storedAfter.Name);
                Assert.AreEqual(storedBefore.Address, storedAfter.Address);
                Assert.AreEqual(storedBefore.Protocol, storedAfter.Protocol);
                Assert.AreEqual(storedBefore.IsPinned, storedAfter.IsPinned);
            }
            finally
            {
                window.Close();
                Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
            }
        });
    }

    [TestMethod]
    public async Task HostEditor_RealControlsPersistRdpDomainGroupAndStoredLogin()
    {
        var screenshotDirectory = Path.Combine(
            FindRepositoryRoot(),
            "artifacts",
            "ui-snapshots");
        Directory.CreateDirectory(screenshotDirectory);

        await RunUiAsync(async () =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("zh-Hans"));
            Palette.Apply(dark: false);
            var viewModel = new WorkspaceViewModel(_service, new UiSshConnectionFactory());
            var window = new WorkspaceWindow(viewModel);
            try
            {
                window.Show();
                await WaitUntilAsync(
                    () => viewModel.HostLibrary.ShowEmptyLibrary,
                    "The empty host library did not render before opening the editor.");

                viewModel.HostLibrary.NewHostCommand.Execute(null);
                await WaitUntilAsync(
                    () => FindNamedOrDefault<TKCode.Arc.Dialog>(window, "HostEditorDialog")?.IsOpen == true,
                    "The host editor dialog did not open.");

                var hostPage = FindNamed<Grid>(window, "HostPageSurface");
                var dialog = FindNamed<TKCode.Arc.Dialog>(window, "HostEditorDialog");
                Assert.IsNull(hostPage.Effect);
                Assert.AreEqual(0d, dialog.BackdropBlur);
                var scrim = dialog.ScrimBrush as ISolidColorBrush;
                Assert.IsNotNull(scrim);
                Assert.AreEqual(Color.Parse("#61000000"), scrim.Color);

                var surface = dialog.Surface;
                Assert.IsNotNull(surface);
                Assert.IsNull(surface.BackdropEffect);
                Assert.AreSame(Application.Current!.Resources["Surface"], surface.Background);
                Assert.IsTrue(surface.Background is ISolidColorBrush { Color.A: 255 });
                Assert.AreEqual(
                    ((ISolidColorBrush)Application.Current!.Resources["Line"]!).Color,
                    ((ISolidColorBrush)surface.BorderBrush!).Color);

                var minimumClientSize = await SetWindowToMinimumAsync(window);

                var group = FindNamed<TKCode.Arc.Combobox>(window, "HostGroupCombobox");
                group.IsOpen = true;
                Dispatcher.UIThread.RunJobs();
                await WaitUntilAsync(
                    () => group.IsOpen,
                    "The group combobox did not open.");
                CommitComboboxQuery(window, group, "QA/Release");
                await WaitUntilAsync(
                    () => viewModel.HostLibrary.Editor?.GroupPath == "QA/Release",
                    "Typing a new group path did not reach the editor.");
                Assert.AreEqual("QA/Release", group.InputBox?.Text);

                var protocol = FindNamed<SegmentedControl>(
                    window,
                    "HostProtocolSelector");
                Assert.AreEqual(6, protocol.Items.Count);
                protocol.SelectedIndex = 1;
                Dispatcher.UIThread.RunJobs();
                await WaitUntilAsync(
                    () => viewModel.HostLibrary.Editor?.Protocol == ConnectionProtocol.Rdp,
                    "The protocol segment did not switch the editor to RDP.");

                var name = FindByLabel<TKCode.Arc.Input>(window, Strings.Get("Name"));
                var address = FindByLabel<TKCode.Arc.Input>(window, Strings.Get("Address"));
                var username = FindByLabel<TKCode.Arc.Input>(window, Strings.Get("Username"));
                name.Text = "RDP stored login";
                address.Text = "10.20.30.40";
                username.Text = "operator";

                await WaitUntilAsync(
                    () => window.GetVisualDescendants()
                        .OfType<TKCode.Arc.Input>()
                        .Any(input =>
                            input.Label == Strings.Get("RdpDomain") &&
                            input.IsVisible),
                    "The RDP domain field did not appear.");
                var domain = FindByLabel<TKCode.Arc.Input>(window, Strings.Get("RdpDomain"));
                domain.Text = "CONTOSO";

                var credential = window.GetVisualDescendants()
                    .OfType<TKCode.Arc.Select>()
                    .Single(select => select.Label == Strings.Get("CredentialStrategyLabel"));
                credential.SelectedValue = CredentialStrategy.StoredReference;
                Dispatcher.UIThread.RunJobs();
                await WaitUntilAsync(
                    () => viewModel.HostLibrary.Editor?.CredentialStrategy ==
                          CredentialStrategy.StoredReference,
                    "The credential select did not switch to the stored strategy.");

                var loginPassword = FindNamedOrDefault<TKCode.Arc.PasswordField>(
                    window,
                    "LoginPasswordField");
                Assert.IsNotNull(loginPassword);
                Assert.IsTrue(loginPassword.IsVisible);
                Assert.AreEqual(string.Empty, loginPassword.Placeholder);
                var secretValue = Guid.NewGuid().ToString("N");
                loginPassword.Text = secretValue;
                Assert.IsFalse(loginPassword.RevealPassword);
                Assert.IsFalse(loginPassword.IsRevealed);
                Dispatcher.UIThread.RunJobs();
                AssertEditorFormFits(window, dialog);

                var save = window.GetVisualDescendants()
                    .OfType<TKCode.Arc.Button>()
                    .Single(button => Equals(button.Content, Strings.Get("Save")));
                CaptureScreenshot(
                    window,
                    screenshotDirectory,
                    "editor-rdp-stored-login-minimum.png",
                    expectedHeight: (int)Math.Round(minimumClientSize.Height),
                    expectedWidth: (int)Math.Round(minimumClientSize.Width));

                var saveCommand = save.Command as IAsyncRelayCommand;
                Assert.IsNotNull(saveCommand);
                await saveCommand.ExecuteAsync(null);

                Assert.IsFalse(viewModel.HostLibrary.Editor?.IsOpen ?? true);
                await WaitUntilAsync(
                    () => !dialog.IsOpen &&
                          hostPage.Effect is null,
                    "Closing the editor did not restore the page effect.");

                var saved = (await _service.ListAsync(new HostLibraryQuery
                {
                    SearchText = "RDP stored login"
                })).Single();
                Assert.AreEqual("10.20.30.40", saved.Address);
                Assert.AreEqual("CONTOSO", saved.RdpOptions?.Domain);
                Assert.AreEqual("QA/Release", saved.GroupPath);
                Assert.AreEqual(CredentialStrategy.StoredReference, saved.CredentialStrategy);
                Assert.IsNotNull(saved.CredentialReference);
                Assert.IsTrue(HostSecretReferences.TryGetRdpLogin(
                    saved.Id,
                    saved.CredentialReference,
                    out var savedReference));
                Assert.AreNotEqual(secretValue, saved.CredentialReference);
                using var resolved = await _secretStore.ResolveAsync(
                    savedReference,
                    CancellationToken.None);
                Assert.IsNotNull(resolved);
                Assert.AreEqual(secretValue, resolved.CopyAsString());

                await WaitUntilAsync(
                    () => viewModel.HostLibrary.Hosts.Any(card => card.Profile.Id == saved.Id),
                    "The saved RDP host did not refresh into the library.");
                viewModel.HostLibrary.Hosts
                    .Single(card => card.Profile.Id == saved.Id)
                    .EditCommand.Execute(null);
                await WaitUntilAsync(
                    () => viewModel.HostLibrary.Editor is
                        {
                            IsOpen: true,
                            Domain: "CONTOSO",
                            GroupPath: "QA/Release"
                        } &&
                        dialog.IsOpen,
                    "The saved RDP host did not reopen with its domain and group.");

                var reopenedPassword = FindNamed<TKCode.Arc.PasswordField>(
                    window,
                    "LoginPasswordField");
                await WaitUntilAsync(
                    () => reopenedPassword.Text == secretValue,
                    "The reopened editor did not load the saved login password.");
                Assert.AreEqual(
                    Strings.Get("LoginPasswordKeep"),
                    reopenedPassword.Placeholder);
                Assert.IsFalse(reopenedPassword.IsRevealed);
                reopenedPassword.IsRevealed = true;
                Dispatcher.UIThread.RunJobs();
                Assert.IsTrue(reopenedPassword.IsRevealed);
                Assert.IsNull(hostPage.Effect);

                var cancel = window.GetVisualDescendants()
                    .OfType<TKCode.Arc.Button>()
                    .Single(button => Equals(button.Content, Strings.Get("Cancel")));
                cancel.Command!.Execute(null);
                await WaitUntilAsync(
                    () => !dialog.IsOpen && hostPage.Effect is null,
                    "Canceling the reopened editor did not restore the page.");

                await WaitUntilAsync(
                    () => viewModel.HostLibrary.Groups.Any(
                        group => group.Path == "QA/Release"),
                    "The saved group did not refresh into the library.");
                viewModel.HostLibrary.NewHostCommand.Execute(null);
                await WaitUntilAsync(
                    () => viewModel.HostLibrary.Editor is
                        {
                            IsOpen: true,
                            GroupPath: ""
                        } &&
                        dialog.IsOpen,
                    "A new editor did not open with an empty group.");
                var refreshedEditor = viewModel.HostLibrary.Editor;
                Assert.IsNotNull(refreshedEditor);
                var refreshedGroup = FindNamed<TKCode.Arc.Combobox>(
                    window,
                    "HostGroupCombobox");
                refreshedGroup.IsOpen = true;
                Dispatcher.UIThread.RunJobs();
                var refreshedChoice = refreshedEditor.GroupChoices.Single(
                    choice => choice.Path == "QA/Release");
                refreshedGroup.SelectedItem = refreshedChoice;
                Dispatcher.UIThread.RunJobs();
                await WaitUntilAsync(
                    () => refreshedEditor.GroupPath == "QA/Release" &&
                          refreshedGroup.SelectedText == "QA/Release",
                    "The refreshed group could not be selected in a new editor.");
                window.KeyPress(
                    Key.Tab,
                    RawInputModifiers.None,
                    PhysicalKey.Tab,
                    string.Empty);
                window.KeyRelease(
                    Key.Tab,
                    RawInputModifiers.None,
                    PhysicalKey.Tab,
                    string.Empty);
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual("QA/Release", refreshedGroup.SelectedText);

                var refreshedCancel = window.GetVisualDescendants()
                    .OfType<TKCode.Arc.Button>()
                    .Single(button => Equals(
                        button.Content,
                        Strings.Get("Cancel")));
                refreshedCancel.Command!.Execute(null);
                await WaitUntilAsync(
                    () => !dialog.IsOpen && hostPage.Effect is null,
                    "Canceling the refreshed group editor did not restore the page.");
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
                Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
            }
        });
    }

    [TestMethod]
    public async Task HostEditor_MinimumWindowFitsSshPasswordAndPrivateKeyErrors()
    {
        var screenshotDirectory = Path.Combine(
            FindRepositoryRoot(),
            "artifacts",
            "ui-snapshots");
        Directory.CreateDirectory(screenshotDirectory);

        await RunUiAsync(async () =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("zh-Hans"));
            Palette.Apply(dark: false);
            var viewModel = new WorkspaceViewModel(_service, new UiSshConnectionFactory());
            var window = new WorkspaceWindow(viewModel);
            try
            {
                window.Show();
                await WaitUntilAsync(
                    () => viewModel.HostLibrary.ShowEmptyLibrary,
                    "The empty host library did not render before the minimum-size checks.");
                var minimumClientSize = await SetWindowToMinimumAsync(window);

                Assert.IsTrue(
                    window.GetVisualDescendants()
                        .OfType<TKCode.Arc.ScrollArea>()
                        .Any(scroll => scroll.Label == Strings.Get("HostCards")),
                    "The host list should keep its own scroll area outside the editor form.");

                var dialog = await OpenNewHostEditorAsync(window, viewModel);
                var editor = viewModel.HostLibrary.Editor;
                Assert.IsNotNull(editor);
                editor.Name = "SSH stored password";
                editor.Address = "192.0.2.70";
                editor.Username = "operator";
                editor.Protocol = ConnectionProtocol.Ssh;
                editor.SshAuthenticationMethod = SshAuthenticationMethod.Password;
                editor.CredentialStrategy = CredentialStrategy.StoredReference;
                editor.TagsText = "ssh, stored, minimum";
                await WaitUntilAsync(
                    () => editor.ShowLoginPassword &&
                          FindNamedOrDefault<TKCode.Arc.PasswordField>(
                              window,
                              "LoginPasswordField") is { IsVisible: true },
                    "The SSH stored-password field did not appear.");

                var loginPassword = FindNamed<TKCode.Arc.PasswordField>(
                    window,
                    "LoginPasswordField");
                loginPassword.Text = "test-only-password";
                Dispatcher.UIThread.RunJobs();
                AssertEditorFormFits(window, dialog);

                loginPassword.Text = string.Empty;
                await WaitUntilAsync(
                    () => editor.LoginPassword.Length == 0,
                    "The SSH password field did not clear.");
                var save = FindEditorActionButton(window, Strings.Get("Save"));
                var saveCommand = save.Command as IAsyncRelayCommand;
                Assert.IsNotNull(saveCommand);
                await saveCommand.ExecuteAsync(null);
                await WaitUntilAsync(
                    () => editor.LoginPasswordError ==
                          Strings.Get("LoginPasswordRequired"),
                    "The SSH password error did not appear.");
                AssertEditorFormFits(
                    window,
                    dialog,
                    Strings.Get("LoginPasswordRequired"));
                CaptureScreenshot(
                    window,
                    screenshotDirectory,
                    "editor-ssh-login-error-minimum.png",
                    expectedHeight: (int)Math.Round(minimumClientSize.Height),
                    expectedWidth: (int)Math.Round(minimumClientSize.Width));

                editor.CancelCommand.Execute(null);
                await WaitUntilAsync(
                    () => !dialog.IsOpen && viewModel.HostLibrary.Editor?.IsOpen != true,
                    "The SSH password editor did not close.");

                dialog = await OpenNewHostEditorAsync(window, viewModel);
                editor = viewModel.HostLibrary.Editor;
                Assert.IsNotNull(editor);
                editor.Name = "SSH private key";
                editor.Address = "192.0.2.71";
                editor.Username = "operator";
                editor.Protocol = ConnectionProtocol.Ssh;
                editor.SshAuthenticationMethod = SshAuthenticationMethod.PrivateKey;
                editor.CredentialStrategy = CredentialStrategy.StoredReference;
                editor.TagsText = "ssh, private-key, minimum";
                await WaitUntilAsync(
                    () => editor.ShowPrivateKeyReference &&
                          window.GetVisualDescendants()
                              .OfType<TKCode.Arc.Input>()
                              .Any(input =>
                                  input.Label ==
                                  Strings.Get("PrivateKeyReferenceLabel") &&
                                  input.IsVisible),
                    "The SSH private-key field did not appear.");

                var privateKey = FindByLabel<TKCode.Arc.Input>(
                    window,
                    Strings.Get("PrivateKeyReferenceLabel"));
                Assert.IsTrue(privateKey.IsReadOnly);
                editor.PrivateKeyReference =
                    @"C:\Users\operator\.ssh\company-production-bastion-ed25519";
                editor.SetGroupPath(new string('g', 513));
                Dispatcher.UIThread.RunJobs();
                AssertEditorFormFits(window, dialog);

                editor.PrivateKeyReference = string.Empty;
                await WaitUntilAsync(
                    () => string.IsNullOrEmpty(editor.PrivateKeyReference),
                    "The SSH private-key field did not clear.");
                save = FindEditorActionButton(window, Strings.Get("Save"));
                saveCommand = save.Command as IAsyncRelayCommand;
                Assert.IsNotNull(saveCommand);
                await saveCommand.ExecuteAsync(null);
                await WaitUntilAsync(
                    () => editor.HasGroupPathError &&
                          editor.PrivateKeyReferenceError ==
                          Strings.Get("PrivateKeyReferenceRequired"),
                    "The SSH private-key and group errors did not appear.");
                AssertEditorFormFits(
                    window,
                    dialog,
                    Strings.Get("ValueTooLong"),
                    Strings.Get("PrivateKeyReferenceRequired"));
                CaptureScreenshot(
                    window,
                    screenshotDirectory,
                    "editor-ssh-private-key-error-minimum.png",
                    expectedHeight: (int)Math.Round(minimumClientSize.Height),
                    expectedWidth: (int)Math.Round(minimumClientSize.Width));

                editor.CancelCommand.Execute(null);
                await WaitUntilAsync(
                    () => !dialog.IsOpen && viewModel.HostLibrary.Editor?.IsOpen != true,
                    "The SSH private-key editor did not close.");
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
                Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
            }
        });
    }

    [TestMethod]
    public async Task HostEditor_ProtocolSegmentsAndMinimumWindowFitTelnetSerialAndVnc()
    {
        var screenshotDirectory = Path.Combine(
            FindRepositoryRoot(),
            "artifacts",
            "ui-snapshots");
        Directory.CreateDirectory(screenshotDirectory);

        await RunUiAsync(async () =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("zh-Hans"));
            Palette.Apply(dark: false);
            var viewModel = new WorkspaceViewModel(_service, new UiSshConnectionFactory());
            var window = new WorkspaceWindow(viewModel);
            try
            {
                window.Show();
                await WaitUntilAsync(
                    () => viewModel.HostLibrary.ShowEmptyLibrary,
                    "The empty host library did not render before opening the protocol editor.");
                var minimumClientSize = await SetWindowToMinimumAsync(window);
                var dialog = await OpenNewHostEditorAsync(window, viewModel);
                var editor = viewModel.HostLibrary.Editor;
                Assert.IsNotNull(editor);

                var protocol = FindNamed<SegmentedControl>(
                    window,
                    "HostProtocolSelector");
                Assert.AreEqual(6, protocol.Items.Count);
                await WaitUntilAsync(
                    () => protocol.IsKeyboardFocusWithin,
                    "The host editor did not focus the protocol selector first.");
                AssertControlsUseDistinctRows(
                    window,
                    protocol,
                    FindByLabel<TKCode.Arc.Input>(window, Strings.Get("Name")),
                    "Protocol before host details");
                var expectedProtocols = new[]
                {
                    ConnectionProtocol.Ssh,
                    ConnectionProtocol.Rdp,
                    ConnectionProtocol.Telnet,
                    ConnectionProtocol.Serial,
                    ConnectionProtocol.Vnc,
                    ConnectionProtocol.Local
                };
                for (var index = 0; index < expectedProtocols.Length; index++)
                {
                    protocol.SelectedIndex = index;
                    Dispatcher.UIThread.RunJobs();
                    await WaitUntilAsync(
                        () => editor.Protocol == expectedProtocols[index],
                        $"Protocol segment {index} did not select {expectedProtocols[index]}.");
                    if (editor.IsSerial)
                    {
                        AssertEditorFormFits(window, dialog);
                        AssertNotClipped(
                            FindVisibleEditorCheckbox(window, Strings.Get("SerialImplicitCr")),
                            window,
                            "Serial LF to CRLF");
                        CaptureScreenshot(
                            window,
                            screenshotDirectory,
                            "editor-serial-minimum.png",
                            expectedHeight: (int)Math.Round(minimumClientSize.Height),
                            expectedWidth: (int)Math.Round(minimumClientSize.Width));
                    }
                    else if (editor.IsLocal)
                    {
                        AssertEditorFormFits(window, dialog);
                        var shell = FindNamed<TKCode.Arc.Combobox>(window, "LocalShellSelector");
                        AssertNotClipped(shell, window, "Local shell");
                        Assert.IsNotNull(shell.SelectedItem);
                        Assert.AreEqual(editor.SelectedLocalShell, shell.SelectedItem);
                    }
                }

                protocol.SelectedIndex = 2;
                Dispatcher.UIThread.RunJobs();
                await WaitUntilAsync(
                    () => editor.Protocol == ConnectionProtocol.Telnet,
                    "The protocol segment did not switch the editor to Telnet.");
                editor.Name = "Telnet minimum";
                editor.Address = "[REDACTED]";
                editor.Username = "operator";

                var telnetTerminalType = FindNamed<TKCode.Arc.Input>(
                    window,
                    "TelnetTerminalTypeInput");
                var telnetEnterMode = FindNamed<TKCode.Arc.Select>(
                    window,
                    "TelnetEnterModeSelect");
                var telnetLocalEcho = FindNamed<TKCode.Arc.Select>(
                    window,
                    "TelnetLocalEchoSelect");
                telnetTerminalType.Text = "vt100";
                telnetEnterMode.SelectedValue = TelnetEnterMode.CrNul;
                telnetLocalEcho.SelectedValue = TelnetLocalEcho.Off;
                editor.TelnetRequestBinary = false;
                Dispatcher.UIThread.RunJobs();
                await WaitUntilAsync(
                    () => editor.TelnetTerminalType == "vt100" &&
                          editor.TelnetEnterMode == TelnetEnterMode.CrNul &&
                          editor.TelnetLocalEcho == TelnetLocalEcho.Off &&
                          !editor.TelnetRequestBinary,
                    "The Telnet option controls did not update the editor.");
                AssertEditorFormFits(window, dialog);
                AssertControlsUseDistinctRows(
                    window,
                    telnetTerminalType,
                    telnetLocalEcho,
                    "Telnet");
                var telnetCheckbox = FindVisibleEditorCheckbox(
                    window,
                    Strings.Get("TelnetRequestBinary"));
                AssertNotClipped(telnetCheckbox, window, "Telnet request binary");
                CaptureScreenshot(
                    window,
                    screenshotDirectory,
                    "editor-telnet-minimum.png",
                    expectedHeight: (int)Math.Round(minimumClientSize.Height),
                    expectedWidth: (int)Math.Round(minimumClientSize.Width));

                await SaveEditorAsync(window);
                await WaitUntilAsync(
                    () => !dialog.IsOpen && viewModel.HostLibrary.Editor?.IsOpen != true,
                    "The Telnet editor did not close after saving.");
                var savedTelnet = (await _service.ListAsync(new HostLibraryQuery
                {
                    SearchText = "Telnet minimum"
                })).Single();
                Assert.AreEqual(ConnectionProtocol.Telnet, savedTelnet.Protocol);
                Assert.AreEqual("vt100", savedTelnet.TelnetOptions?.TerminalType);
                Assert.AreEqual(TelnetEnterMode.CrNul, savedTelnet.TelnetOptions?.EnterMode);
                Assert.AreEqual(TelnetLocalEcho.Off, savedTelnet.TelnetOptions?.LocalEcho);
                Assert.IsFalse(savedTelnet.TelnetOptions?.RequestBinary ?? true);

                await ReopenHostAsync(window, viewModel, savedTelnet.Id);
                var reopenedTelnet = viewModel.HostLibrary.Editor;
                Assert.IsNotNull(reopenedTelnet);
                protocol = FindNamed<SegmentedControl>(window, "HostProtocolSelector");
                await WaitUntilAsync(
                    () => protocol.SelectedIndex == 2,
                    "The reopened Telnet host did not restore its protocol segment.");
                Assert.AreEqual(
                    "vt100",
                    FindNamed<TKCode.Arc.Input>(window, "TelnetTerminalTypeInput").Text);
                AssertEditorFormFits(window, dialog);
                reopenedTelnet.CancelCommand.Execute(null);
                await WaitUntilAsync(
                    () => !dialog.IsOpen && viewModel.HostLibrary.Editor?.IsOpen != true,
                    "The reopened Telnet editor did not close.");

                dialog = await OpenNewHostEditorAsync(window, viewModel);
                editor = viewModel.HostLibrary.Editor;
                Assert.IsNotNull(editor);
                protocol = FindNamed<SegmentedControl>(window, "HostProtocolSelector");
                protocol.SelectedIndex = 4;
                Dispatcher.UIThread.RunJobs();
                await WaitUntilAsync(
                    () => editor.Protocol == ConnectionProtocol.Vnc,
                    "The protocol segment did not switch the editor to VNC.");
                editor.Name = "VNC minimum";
                editor.Address = "[REDACTED]";
                editor.Username = "operator";
                var vncSecret = Guid.NewGuid().ToString("N");
                editor.CredentialStrategy = CredentialStrategy.StoredReference;
                editor.LoginPassword = vncSecret;

                var vncSecurity = FindNamed<TKCode.Arc.Select>(
                    window,
                    "VncSecuritySelect");
                var vncEncoding = FindNamed<TKCode.Arc.Select>(
                    window,
                    "VncEncodingSelect");
                var vncCompression = FindNamed<TKCode.Arc.Input>(
                    window,
                    "VncCompressionInput");
                vncSecurity.SelectedValue = VncSecurityMode.VncAuthentication;
                vncEncoding.SelectedValue = VncEncodingPreference.Tight;
                vncCompression.Text = "6";
                editor.VncShared = false;
                editor.VncTextClipboardEnabled = false;
                Dispatcher.UIThread.RunJobs();
                await WaitUntilAsync(
                    () => editor.VncSecurity == VncSecurityMode.VncAuthentication &&
                          editor.VncEncoding == VncEncodingPreference.Tight &&
                          editor.VncCompressionLevelText == "6" &&
                          !editor.VncShared &&
                          !editor.VncTextClipboardEnabled &&
                          editor.ShowLoginPassword &&
                          FindNamedOrDefault<TKCode.Arc.PasswordField>(
                              window,
                              "LoginPasswordField") is { IsVisible: true },
                    "The VNC option controls did not update the editor.");
                AssertEditorFormFits(window, dialog);
                AssertControlsUseDistinctRows(
                    window,
                    vncSecurity,
                    vncCompression,
                    "VNC");
                AssertNotClipped(
                    FindVisibleEditorCheckbox(window, Strings.Get("VncShared")),
                    window,
                    "VNC shared session");
                AssertNotClipped(
                    FindVisibleEditorCheckbox(window, Strings.Get("VncTextClipboard")),
                    window,
                    "VNC text clipboard");
                CaptureScreenshot(
                    window,
                    screenshotDirectory,
                    "editor-vnc-minimum.png",
                    expectedHeight: (int)Math.Round(minimumClientSize.Height),
                    expectedWidth: (int)Math.Round(minimumClientSize.Width));

                await SaveEditorAsync(window);
                await WaitUntilAsync(
                    () => !dialog.IsOpen && viewModel.HostLibrary.Editor?.IsOpen != true,
                    "The VNC editor did not close after saving.");
                var savedVnc = (await _service.ListAsync(new HostLibraryQuery
                {
                    SearchText = "VNC minimum"
                })).Single();
                Assert.AreEqual(ConnectionProtocol.Vnc, savedVnc.Protocol);
                Assert.AreEqual(VncSecurityMode.VncAuthentication, savedVnc.VncOptions?.Security);
                Assert.AreEqual(VncEncodingPreference.Tight, savedVnc.VncOptions?.Encoding);
                Assert.AreEqual(6, savedVnc.VncOptions?.CompressionLevel);
                Assert.IsFalse(savedVnc.VncOptions?.Shared ?? true);
                Assert.IsFalse(savedVnc.VncOptions?.TextClipboardEnabled ?? true);
                Assert.IsTrue(HostSecretReferences.TryGetVncLogin(
                    savedVnc.Id,
                    savedVnc.CredentialReference,
                    out var vncReference));
                using (var resolved = await _secretStore.ResolveAsync(
                           vncReference,
                           CancellationToken.None))
                {
                    Assert.IsNotNull(resolved);
                    Assert.AreEqual(vncSecret, resolved.CopyAsString());
                }

                await ReopenHostAsync(window, viewModel, savedVnc.Id);
                var reopenedVnc = viewModel.HostLibrary.Editor;
                Assert.IsNotNull(reopenedVnc);
                protocol = FindNamed<SegmentedControl>(window, "HostProtocolSelector");
                await WaitUntilAsync(
                    () => protocol.SelectedIndex == 4 &&
                          reopenedVnc.ShowLoginPassword &&
                          FindNamedOrDefault<TKCode.Arc.PasswordField>(
                              window,
                              "LoginPasswordField") is { IsVisible: true },
                    "The reopened VNC host did not restore its protocol and stored login.");
                AssertEditorFormFits(window, dialog);
                Assert.AreEqual(
                    VncEncodingPreference.Tight,
                    FindNamed<TKCode.Arc.Select>(window, "VncEncodingSelect").SelectedValue);
                reopenedVnc.CancelCommand.Execute(null);
                await WaitUntilAsync(
                    () => !dialog.IsOpen && viewModel.HostLibrary.Editor?.IsOpen != true,
                    "The reopened VNC editor did not close.");
            }
            finally
            {
                window.Close();
                await viewModel.DisposeAsync();
                Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
            }
        });
    }

    [TestMethod]
    public async Task HostGroupInput_ClearingDraftAndExplicitSelectionWinOverTypedText()
    {
        _ = await _service.CreateAsync(
            CreateHost("Group source", "192.0.2.25", "Ops/Prod", "group"));

        await RunUiAsync(async () =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
            Palette.Apply(dark: false);
            var viewModel = new WorkspaceViewModel(_service, new UiSshConnectionFactory());
            var window = new WorkspaceWindow(viewModel);
            try
            {
                window.Show();
                await WaitUntilAsync(
                    () => viewModel.HostLibrary.Groups.Any(group => group.Path == "Ops/Prod"),
                    "The existing group choices did not load.");

                viewModel.HostLibrary.NewHostCommand.Execute(null);
                await WaitUntilAsync(
                    () => FindNamedOrDefault<TKCode.Arc.Dialog>(
                        window,
                        "HostEditorDialog")?.IsOpen == true,
                    "The host editor dialog did not open.");

                var editor = viewModel.HostLibrary.Editor;
                Assert.IsNotNull(editor);
                var group = FindNamed<TKCode.Arc.Combobox>(window, "HostGroupCombobox");

                group.IsOpen = true;
                Dispatcher.UIThread.RunJobs();
                SetComboboxQuery(window, group, "QA/Release");
                Assert.AreEqual(string.Empty, editor.GroupPath);

                SetComboboxQuery(window, group, string.Empty);
                group.IsOpen = false;
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(string.Empty, editor.GroupPath);

                group.IsOpen = true;
                Dispatcher.UIThread.RunJobs();
                CommitComboboxQuery(window, group, "QA/Release");
                Assert.AreEqual("QA/Release", editor.GroupPath);

                group.IsOpen = true;
                Dispatcher.UIThread.RunJobs();
                SetComboboxQuery(window, group, "QA/Other");
                var existing = editor.GroupChoices.Single(choice => choice.Path == "Ops/Prod");
                group.SelectedItem = existing;
                Dispatcher.UIThread.RunJobs();
                group.IsOpen = false;
                Dispatcher.UIThread.RunJobs();

                Assert.AreEqual("Ops/Prod", editor.GroupPath);
                Assert.AreEqual("Ops/Prod", editor.SelectedGroupChoice?.Path);
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
                Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
            }
        });
    }

    [TestMethod]
    public async Task HostEditor_NativeClearExistingGroupPersistsNoGroup()
    {
        var host = await _service.CreateAsync(
            CreateHost("Group clear", "192.0.2.26", "Ops/Prod", "group"));

        await RunUiAsync(async () =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
            Palette.Apply(dark: false);
            var viewModel = new WorkspaceViewModel(
                _service,
                new UiSshConnectionFactory());
            var window = new WorkspaceWindow(viewModel);
            try
            {
                window.Show();
                await WaitUntilAsync(
                    () => viewModel.HostLibrary.Hosts.Any(
                        card => card.Profile.Id == host.Id),
                    "The grouped host did not render.");
                viewModel.HostLibrary.Hosts
                    .Single(card => card.Profile.Id == host.Id)
                    .EditCommand.Execute(null);
                await WaitUntilAsync(
                    () => viewModel.HostLibrary.Editor is
                        {
                            IsOpen: true,
                            GroupPath: "Ops/Prod"
                        },
                    "The grouped host did not open in the editor.");

                var editor = viewModel.HostLibrary.Editor;
                Assert.IsNotNull(editor);
                var group = FindNamed<TKCode.Arc.Combobox>(
                    window,
                    "HostGroupCombobox");
                await WaitUntilAsync(
                    () => group.SelectedText == "Ops/Prod" &&
                          group.SelectedItem is HostGroupChoice
                          {
                              Path: "Ops/Prod"
                          },
                    "The existing group selection was not ready for clearing.");
                group.Clear();
                Dispatcher.UIThread.RunJobs();
                await WaitForClearAsync();

                async Task WaitForClearAsync()
                {
                    var stopwatch = Stopwatch.StartNew();
                    while (editor.GroupPath != string.Empty ||
                           group.SelectedItem is HostGroupChoice
                           {
                               Path: "Ops/Prod"
                           })
                    {
                        if (stopwatch.Elapsed > TimeSpan.FromSeconds(5))
                        {
                            Assert.Fail(
                                "The native group clear did not remove the " +
                                "selected group. " +
                                $"SelectedItemIsNull={group.SelectedItem is null}, " +
                                $"SelectedItemPath=" +
                                $"{(group.SelectedItem as HostGroupChoice)?.Path ?? "<null>"}, " +
                                $"EditorChoiceIsNull=" +
                                $"{editor.SelectedGroupChoice is null}, " +
                                $"EditorChoicePath=" +
                                $"{editor.SelectedGroupChoice?.Path ?? "<null>"}, " +
                                $"GroupPath='{editor.GroupPath}'.");
                        }

                        await Task.Delay(25);
                    }
                }

                var save = window.GetVisualDescendants()
                    .OfType<TKCode.Arc.Button>()
                    .Single(button => Equals(
                        button.Content,
                        Strings.Get("Save")));
                var saveCommand = save.Command as IAsyncRelayCommand;
                Assert.IsNotNull(saveCommand);
                await saveCommand.ExecuteAsync(null);
                await WaitUntilAsync(
                    () => viewModel.HostLibrary.Editor?.IsOpen != true,
                    "The editor did not close after clearing its group.");

                var saved = await _service.GetAsync(host.Id);
                Assert.IsNotNull(saved);
                Assert.AreEqual(string.Empty, saved.GroupPath);
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
        });
    }

    [TestMethod]
    public async Task Editing_ConflictRequiresReloadAndDoesNotOverwriteExternalChange()
    {
        var host = await _service.CreateAsync(CreateHost("Original host", "192.0.2.31", "Ops", "api"));

        await RunUiAsync(async () =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
            Palette.Apply(dark: false);
            var viewModel = new HostLibraryViewModel(_service);
            try
            {
                await viewModel.InitializeAsync();
                viewModel.Hosts.Single().EditCommand.Execute(null);
                var editor = viewModel.Editor;
                Assert.IsNotNull(editor);
                editor.Name = "Local edit";

                var stale = await _service.GetAsync(host.Id);
                Assert.IsNotNull(stale);
                await _service.UpdateAsync(stale with
                {
                    Name = "External edit",
                    GroupPath = "External group"
                });

                await editor.SaveCommand.ExecuteAsync(null);

                Assert.IsTrue(editor.IsReloadRequired);
                Assert.IsFalse(editor.SaveCommand.CanExecute(null));
                Assert.AreEqual(Strings.Get("EditConflict"), editor.SaveError);
                var conflicted = await _service.GetAsync(host.Id);
                Assert.IsNotNull(conflicted);
                Assert.AreEqual("External edit", conflicted.Name);
                Assert.AreEqual("External group", conflicted.GroupPath);

                Assert.IsTrue(editor.ReloadCommand.CanExecute(null));
                await editor.ReloadCommand.ExecuteAsync(null);

                Assert.IsFalse(editor.IsReloadRequired);
                Assert.AreEqual("External edit", editor.Name);
                Assert.AreEqual("External group", editor.GroupPath);
                Assert.IsTrue(editor.SaveCommand.CanExecute(null));

                editor.TagsText = "saved, after, reload";
                await editor.SaveCommand.ExecuteAsync(null);

                var saved = await _service.GetAsync(host.Id);
                Assert.IsNotNull(saved);
                Assert.AreEqual("External edit", saved.Name);
                Assert.AreEqual("External group", saved.GroupPath);
                CollectionAssert.AreEqual(
                    new[] { "saved", "after", "reload" },
                    saved.Tags.ToArray());
                Assert.AreEqual(string.Empty, saved.Notes);
                Assert.IsFalse(editor.IsOpen);
            }
            finally
            {
                viewModel.Dispose();
            }
        });
    }

    [TestMethod]
    public async Task Deleting_ConflictLoadsLatestHostAndRequiresSecondConfirmation()
    {
        var host = await _service.CreateAsync(CreateHost("Delete original", "192.0.2.32", "Ops", "api"));

        await RunUiAsync(async () =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
            Palette.Apply(dark: false);
            var viewModel = new HostLibraryViewModel(_service);
            try
            {
                await viewModel.InitializeAsync();
                viewModel.Hosts.Single().DeleteCommand.Execute(null);
                Assert.IsTrue(viewModel.IsDeleteDialogOpen);

                var stale = await _service.GetAsync(host.Id);
                Assert.IsNotNull(stale);
                await _service.UpdateAsync(stale with { Name = "Delete updated" });

                await viewModel.ConfirmDeleteCommand.ExecuteAsync(null);

                Assert.IsTrue(viewModel.IsDeleteDialogOpen);
                Assert.IsTrue(viewModel.IsDeleteConflict);
                Assert.AreEqual(Strings.Get("DeleteConflict"), viewModel.DeleteError);
                Assert.AreEqual(Strings.Get("DeleteLatest"), viewModel.DeleteActionLabel);
                Assert.AreEqual(
                    Strings.Format("DeleteHostTitle", "Delete updated"),
                    viewModel.DeleteTitle);
                Assert.IsNotNull(await _service.GetAsync(host.Id));
                Assert.AreEqual("Delete updated", viewModel.Hosts.Single().Name);

                await viewModel.ConfirmDeleteCommand.ExecuteAsync(null);

                Assert.IsFalse(viewModel.IsDeleteDialogOpen);
                Assert.IsFalse(viewModel.IsDeleteConflict);
                Assert.AreEqual(Strings.Get("Delete"), viewModel.DeleteActionLabel);
                Assert.IsNull(await _service.GetAsync(host.Id));
                Assert.AreEqual(0, viewModel.Hosts.Count);
            }
            finally
            {
                viewModel.Dispose();
            }
        });
    }

    [TestMethod]
    public async Task Deleting_WhenSessionsCannotClose_KeepsHostAndDialog()
    {
        var host = await _service.CreateAsync(
            CreateHost("Delete with active sessions", "192.0.2.60", "Ops", "api"));

        await RunUiAsync(async () =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
            Palette.Apply(dark: false);
            var viewModel = new HostLibraryViewModel(
                _service,
                countHostSessions: _ => 1,
                closeHostSessions: _ => Task.FromException(
                    new InvalidOperationException("session close failed")));
            try
            {
                await viewModel.InitializeAsync();
                viewModel.Hosts.Single().DeleteCommand.Execute(null);

                Assert.IsTrue(viewModel.IsDeleteDialogOpen);
                Assert.AreEqual(1, viewModel.ActiveSessionCount);
                Assert.AreEqual(
                    Strings.Format("DeleteActiveSessions", 1),
                    viewModel.DeleteSessionSummary);

                await viewModel.ConfirmDeleteCommand.ExecuteAsync(null);

                Assert.IsTrue(viewModel.IsDeleteDialogOpen);
                Assert.IsTrue(viewModel.HasDeleteError);
                Assert.AreEqual(
                    Strings.Format("DeleteSessionsError", "session close failed"),
                    viewModel.DeleteError);
                Assert.IsNotNull(await _service.GetAsync(host.Id));
                Assert.AreEqual(1, viewModel.Hosts.Count);
            }
            finally
            {
                viewModel.Dispose();
            }
        });
    }

    [TestMethod]
    public async Task ExternalDeletion_DoesNotRecreateHostOrReportDeleteSuccess()
    {
        var editorHost = await _service.CreateAsync(
            CreateHost("Editor deleted", "192.0.2.33", "Ops", "api"));
        var deleteHost = await _service.CreateAsync(
            CreateHost("Delete dialog deleted", "192.0.2.34", "Ops", "api"));

        await RunUiAsync(async () =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
            Palette.Apply(dark: false);
            var viewModel = new HostLibraryViewModel(_service);
            try
            {
                await viewModel.InitializeAsync();
                viewModel.Hosts
                    .Single(card => card.Profile.Id == editorHost.Id)
                    .EditCommand.Execute(null);
                var editor = viewModel.Editor;
                Assert.IsNotNull(editor);
                editor.Name = "Must not be recreated";

                await _service.DeleteAsync(editorHost.Id, editorHost.Revision);
                await editor.SaveCommand.ExecuteAsync(null);

                Assert.IsTrue(editor.IsOpen);
                Assert.IsTrue(editor.IsMissing);
                Assert.IsFalse(editor.IsReloadRequired);
                Assert.IsFalse(editor.SaveCommand.CanExecute(null));
                Assert.AreEqual(Strings.Get("HostDeleted"), editor.SaveError);
                Assert.IsNull(await _service.GetAsync(editorHost.Id));
                var remaining = await _service.ListAsync();
                Assert.AreEqual(1, remaining.Count);
                Assert.AreEqual(deleteHost.Id, remaining[0].Id);

                editor.CancelCommand.Execute(null);
                viewModel.Hosts.Single().DeleteCommand.Execute(null);
                Assert.IsTrue(viewModel.IsDeleteDialogOpen);

                var latestDeleteHost = await _service.GetAsync(deleteHost.Id);
                Assert.IsNotNull(latestDeleteHost);
                await _service.DeleteAsync(deleteHost.Id, latestDeleteHost.Revision);
                await viewModel.ConfirmDeleteCommand.ExecuteAsync(null);

                Assert.IsFalse(viewModel.IsDeleteDialogOpen);
                Assert.IsFalse(viewModel.IsDeleteConflict);
                Assert.IsNull(viewModel.DeleteError);
                Assert.AreEqual(Strings.Get("HostDeleted"), viewModel.ErrorMessage);
                Assert.IsNull(await _service.GetAsync(deleteHost.Id));
                Assert.AreEqual(0, viewModel.Hosts.Count);
            }
            finally
            {
                viewModel.Dispose();
            }
        });
    }

    [TestMethod]
    public async Task DragGroup_PreservesSelectionSubtreeAndOrderAfterRefresh()
    {
        await _service.CreateGroupAsync("A/child");
        await _service.CreateGroupAsync("B");
        await _service.CreateGroupAsync("C");
        await RunUiAsync(async () =>
        {
            Palette.Apply(dark: false);
            await using var workspace = new WorkspaceViewModel(_service, new UiSshConnectionFactory());
            var window = new WorkspaceWindow(workspace);
            try
            {
                window.Show();
                var library = workspace.HostLibrary;
                await WaitUntilAsync(() => library.GroupRoots.Count == 3 && !library.IsBusy, "Groups did not load.");
                var tree = FindNamed<TKCode.Arc.TreeView>(window, "GroupTree");
                tree.Collapse(library.GroupRoots[0]);
                tree.SelectedItem = library.GroupRoots[1];
                Dispatcher.UIThread.RunJobs();
                Point Center(string path) => GetWindowBounds(tree.GetVisualDescendants().OfType<Grid>().Single(row =>
                    row.Classes.Contains("scopeRow") && row.DataContext is HostGroupFilter group && group.Path == path), window).Center;
                var start = Center("C");
                var end = Center("A") - new Vector(0, 4);
                window.MouseDown(start, MouseButton.Left, RawInputModifiers.None);
                window.MouseMove(end, RawInputModifiers.LeftMouseButton);
                Assert.IsTrue(FindNamed<Border>(window, "GroupDropLine").IsVisible);
                window.MouseUp(end, MouseButton.Left, RawInputModifiers.None);
                await WaitUntilAsync(() => library.GroupRoots[0].Path == "C", "Drag did not reorder the groups.");
                await library.RefreshCommand.ExecuteAsync(null);
                CollectionAssert.AreEqual(new[] { "C", "A", "B" }, library.GroupRoots.Select(group => group.Path).ToArray());
                Assert.AreEqual("A/child", library.GroupRoots[1].Children.Single().Path);
                Assert.IsFalse(tree.IsItemExpanded(library.GroupRoots[1]));
                Assert.AreEqual("B", library.SelectedGroup?.Path);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [TestMethod]
    public async Task GroupAndSearch_ReuseResultsAndRenderOnlyVisibleCards()
    {
        for (var index = 0; index < 80; index++)
        {
            await _service.CreateAsync(CreateHost($"node-{index:D2}", $"node-{index}.test", index < 40 ? "East" : "West"));
        }

        await RunUiAsync(async () =>
        {
            Palette.Apply(dark: false);
            await using var workspace = new WorkspaceViewModel(_service, new UiSshConnectionFactory());
            var window = new WorkspaceWindow(workspace) { Width = 1332, Height = 816 };
            try
            {
                window.Show();
                var library = workspace.HostLibrary;
                await WaitUntilAsync(() => !library.IsBusy && library.Hosts.Count == 80, "The catalog did not load.");
                var folders = FindNamed<TKCode.Arc.TreeView>(window, "GroupTree");
                var cardItems = FindNamed<ItemsControl>(window, "HostCardItems");
                var process = Process.GetCurrentProcess();
                var heapBefore = GC.GetTotalMemory(forceFullCollection: true);
                process.Refresh();
                var privateBytesBefore = process.PrivateMemorySize64;
                var maximumRealizedCards = 0;
                var memorySamples = new List<(int Switches, long ManagedBytes, long PrivateBytes)>();
                var watch = Stopwatch.StartNew();
                for (var index = 0; index < 40; index++)
                {
                    folders.SelectedItem = library.GroupRoots[index % 2];
                    Dispatcher.UIThread.RunJobs();
                    Assert.AreEqual(40, library.Hosts.Count);
                    var realizedCards = window.GetVisualDescendants()
                        .OfType<Border>().Where(border => border.Classes.Contains("host-card"))
                        .Count(card => card.IsEffectivelyVisible);
                    maximumRealizedCards = Math.Max(maximumRealizedCards, realizedCards);
                    var realizedRows = cardItems.GetVisualDescendants()
                        .OfType<Avalonia.Controls.Primitives.UniformGrid>()
                        .Count(grid => grid.DataContext is HostCardRow { IsSectionHeader: false });
                    Assert.IsTrue(realizedRows < cardItems.Items.Count,
                        $"A group realized {realizedRows} of {cardItems.Items.Count} rows.");

                    if ((index + 1) % 10 == 0)
                    {
                        var managedBytes = GC.GetTotalMemory(forceFullCollection: true);
                        process.Refresh();
                        memorySamples.Add((index + 1, managedBytes, process.PrivateMemorySize64));
                    }
                }

                var groupSwitchMilliseconds = watch.ElapsedMilliseconds;
                var (lastSwitches, heapAfter, privateBytesAfter) = memorySamples[^1];
                TestContext.WriteLine(
                    $"40 group switches with layout: {groupSwitchMilliseconds} ms, " +
                    $"max realized cards: {maximumRealizedCards}, " +
                    $"managed heap: {heapBefore / 1024 / 1024} -> {heapAfter / 1024 / 1024} MB, " +
                    $"process private bytes: {privateBytesBefore / 1024 / 1024} -> {privateBytesAfter / 1024 / 1024} MB");
                foreach (var sample in memorySamples)
                {
                    TestContext.WriteLine(
                        $"After {sample.Switches} switches: managed heap " +
                        $"{sample.ManagedBytes / 1024 / 1024} MB, process private bytes " +
                        $"{sample.PrivateBytes / 1024 / 1024} MB");
                }

                Assert.AreEqual(40, lastSwitches);
                Assert.AreEqual(14, cardItems.Items.Count);
                var original = library.Hosts;
                watch.Restart();
                foreach (var text in new[] { "n", "no", "nod", "node" })
                {
                    library.SearchText = text;
                    Dispatcher.UIThread.RunJobs();
                }

                TestContext.WriteLine($"4 searches with layout: {watch.ElapsedMilliseconds} ms");
                Assert.AreSame(original, library.Hosts);
                Assert.IsNull(FindNamed<Table>(window, "HostTable").ItemsSource);
                var cards = window.GetVisualDescendants().OfType<Border>().Where(border => border.Classes.Contains("host-card")).Where(card => card.IsEffectivelyVisible).ToArray();
                Assert.IsTrue(cards.Length is > 0 and < 40);
                Assert.IsTrue(cards.All(card => card.DataContext is HostCardViewModel { Profile.GroupPath: "West" }));
            }
            finally
            {
                window.Close();
            }
        });
    }

    [TestMethod]
    public async Task HostViews_ShareScopesSelectionAndLiveSessionState()
    {
        var host = await _service.CreateAsync(CreateHost("Atlas", "atlas.example.test", "Ops/DB", "Prod", "DB"));
        await _service.CreateAsync(CreateRdpHost("Desktop", "desktop.example.test", "Office", "prod"));
        await _service.CreateAsync(CreateHost("Agent", "agent.example.test", "Ops", "test"));
        await _service.SetPinnedAsync(host.Id, host.Revision, true);
        var factory = new UiSshConnectionFactory();
        factory.EnqueueConnection(new FakeSshSessionConnection(new FakeSshTerminalChannel()));
        factory.EnqueueConnection(new FakeSshSessionConnection(new FakeSshTerminalChannel()));

        await RunUiAsync(async () =>
        {
            Palette.Apply(dark: true);
            await using var workspace = new WorkspaceViewModel(_service, factory);
            var window = new WorkspaceWindow(workspace);
            try
            {
                window.Show();
                var library = workspace.HostLibrary;
                await WaitUntilAsync(() => !library.IsBusy && library.Hosts.Count == 3, "Host library did not load.");
                var folders = FindNamed<TKCode.Arc.TreeView>(window, "GroupTree");
                var scopes = FindNamed<TKCode.Arc.TreeView>(window, "ScopeTree");
                var tags = FindNamed<TKCode.Arc.TreeView>(window, "TagTree");
                var protocol = FindNamed<SegmentedControl>(window, "ProtocolFilter");
                Assert.AreEqual(0, protocol.SelectedIndex);
                CollectionAssert.AreEqual(
                    new[] { Strings.Get("AllProtocols", Strings.Culture), "Local", "SSH", "RDP", "Telnet", "Serial", "VNC" },
                    protocol.Items.Cast<SegmentedOption>().Select(option => option.Label).ToArray());
                var view = FindNamed<SegmentedControl>(window, "HostViewMode");
                var folder = library.GroupRoots.Single(group => group.Path == "Ops");
                Assert.AreEqual(2, folder.Count);
                Assert.AreEqual("DB", folder.Children.Single().Label);
                Assert.IsTrue(folders.IsItemExpanded(folder));
                folders.Collapse(folder);
                await library.RefreshCommand.ExecuteAsync(null);
                folder = library.GroupRoots.Single(group => group.Path == "Ops");
                Assert.IsFalse(folders.IsItemExpanded(folder));
                folders.SelectedItem = folder;
                Assert.AreEqual(2, library.Hosts.Count);
                tags.SelectedItem = library.Tags.Single(tag => tag.Count == 2);
                Assert.IsNull(folders.SelectedItem);
                protocol.SelectedIndex = 1;
                Assert.IsEmpty(library.Hosts);
                protocol.SelectedIndex = 2;
                Assert.AreEqual(host.Id, library.Hosts.Single().HostId);
                library.SearchText = "operator@atlas Ops/DB";
                library.ToggleSelectionModeCommand.Execute(null);
                library.Hosts.Single().IsSelected = true;
                view.SelectedIndex = 1;
                var table = FindNamed<Table>(window, "HostTable");
                await WaitUntilAsync(() => table.IsEffectivelyVisible && table.GetVisualDescendants()
                    .OfType<TKCode.Arc.Checkbox>().Any(box => box.IsChecked == true), "Table selection did not follow the cards.");
                library.ToggleSelectionModeCommand.Execute(null);
                protocol.SelectedIndex = 3;
                Assert.IsTrue(library.ShowEmptyResults,
                    $"Filter {library.ProtocolIndex}, query {library.SearchText}, visible {library.Hosts.Count}, busy {library.IsBusy}, error {library.ErrorMessage}");
                scopes.SelectedItem = library.Scopes.Single(scope => scope.Scope == HostScope.Pinned);
                Assert.AreEqual(string.Empty, library.SearchText);
                Assert.AreEqual(0, protocol.SelectedIndex);
                Assert.AreEqual(host.Id, library.Hosts.Single().HostId);
                await library.Hosts.Single().ConnectCommand.ExecuteAsync(null);
                var session = workspace.SelectedSession;
                Assert.IsNotNull(session);
                workspace.ShowHostsCommand.Execute(null);
                scopes.SelectedItem = library.Scopes.Single(scope => scope.Scope == HostScope.Recent);
                Assert.AreEqual(host.Id, library.Hosts.Single().HostId);
                Assert.IsTrue(library.Hosts.Single().IsConnected);
                Assert.AreEqual(Strings.Get("Connect"), library.Hosts.Single().ConnectLabel);
                await WaitUntilAsync(() => HasText(table, Strings.Get("Connect")), "The session action did not stay connectable.");
                await library.Hosts.Single().ConnectCommand.ExecuteAsync(null);
                var secondSession = workspace.SelectedSession;
                Assert.IsNotNull(secondSession);
                Assert.AreNotSame(session, secondSession);
                Assert.AreEqual(2, factory.ConnectCount);
                Assert.AreEqual(2, workspace.Sessions.Count);
                Assert.IsTrue(workspace.Sessions.All(candidate => candidate.IsConnected));

                await workspace.CloseSessionAsync(secondSession);
                Assert.IsTrue(library.Hosts.Single().IsConnected);
                await workspace.CloseSessionAsync(session);
                Assert.IsFalse(library.Hosts.Single().IsConnected);
                library.Hosts.Single().ShowInGroupCommand.Execute(null);
                Assert.AreEqual("Ops/DB", library.SelectedGroup?.Path);
                Assert.AreSame(library.SelectedGroup, folders.SelectedItem);
                Assert.IsTrue(folders.IsItemExpanded(library.GroupRoots.Single(group => group.Path == "Ops")));

                foreach (var expected in new[] { ConnectionProtocol.Ssh, ConnectionProtocol.Rdp })
                {
                    await workspace.ShowToolsCommand.ExecuteAsync(null);
                    Dispatcher.UIThread.RunJobs();
                    var shortcut = window.GetVisualDescendants().OfType<TKCode.Arc.Button>()
                        .Single(button => button.Command == workspace.ShowProtocolHostsCommand &&
                            Equals(button.CommandParameter, expected));
                    shortcut.Command!.Execute(shortcut.CommandParameter);
                    Assert.IsTrue(workspace.IsHostLibraryVisible);
                    Assert.AreEqual(expected, protocol.SelectedValue);
                    Assert.AreEqual(expected, library.Hosts.Select(card => card.Profile.Protocol).Distinct().Single());
                }
            }
            finally
            {
                window.Close();
            }
        });
    }

    [TestMethod]
    public async Task CompactLibrary_SidebarFloatsBesideAssistantAndPreservesActiveTag()
    {
        await _service.CreateAsync(CreateHost("Atlas", "atlas.test", "Ops", "a", "b", "c", "d", "e", "f"));
        await _service.CreateAsync(CreateHost("Other", "other.test", "Office", "a"));
        await RunUiAsync(async () =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("zh-Hans"));
            Palette.Apply(dark: false);
            await using var workspace = new WorkspaceViewModel(_service, new UiSshConnectionFactory());
            var window = new WorkspaceWindow(workspace) { Width = 900, Height = 600 };
            try
            {
                window.Show();
                var library = workspace.HostLibrary;
                await WaitUntilAsync(() => library.Hosts.Count == 2, "The two hosts did not load.");
                var content = FindNamed<Grid>(window, "LibraryContent");
                var tags = FindNamed<TKCode.Arc.TreeView>(window, "TagTree");
                library.ToggleTagsCommand.Execute(null);
                tags.SelectedItem = library.Tags.Last();
                library.ToggleTagsCommand.Execute(null);
                await library.RefreshCommand.ExecuteAsync(null);
                Assert.AreEqual("f", library.SelectedGroup?.Value);
                Assert.IsTrue(library.VisibleTags.Contains(library.SelectedGroup));
                Assert.AreEqual("Atlas", library.Hosts.Single().Name);
                await workspace.ToggleAssistantCommand.ExecuteAsync(null);
                await WaitUntilAsync(() => !library.IsSidebarOpen && content.Bounds.Width >= 500, "The sidebar did not collapse beside AI.");
                var bounds = GetWindowBounds(content, window);
                var tools = FindNamed<Grid>(window, "HostTools");
                foreach (var control in tools.Children.Where(control => control.IsEffectivelyVisible))
                {
                    AssertRectInside(GetWindowBounds(control, window), bounds, control.Name ?? control.GetType().Name);
                }

                library.ToggleSidebarCommand.Execute(null);
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(bounds, GetWindowBounds(content, window));
                FindNamed<TKCode.Arc.TreeView>(window, "ScopeTree").SelectedItem = library.Scopes[0];
                Assert.IsFalse(library.IsSidebarOpen);
                await workspace.ToggleAssistantCommand.ExecuteAsync(null);
                await WaitUntilAsync(() => library.IsSidebarOpen && content.Bounds.Width >= 570, "The wide host layout did not return.");
                library.ViewIndex = 1;
                await WaitUntilAsync(() => HasText(FindNamed<Table>(window, "HostTable"), "Other"), "The narrow list did not load.");
                var shots = Path.Combine(FindRepositoryRoot(), "artifacts", "ui-snapshots");
                Directory.CreateDirectory(shots);
                CaptureScreenshot(window, shots, "hosts-minimum-list-light.png", 600, 900);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [TestMethod]
    public async Task CompactLibrary_RendersThreeColumnsAndTwentyHosts()
    {
        HostProfile[] profiles =
        [
            CreateHost("prod-api-01", "api.test", "生产集群/核心网关", "网关", "华东一区"),
            CreateHost("prod-db-primary", "db.test", "生产集群/数据存储", "PostgreSQL", "主库"),
            CreateRdpHost("win-bastion-02", "bastion.test", "生产集群/跳板审计", "Windows 2025", "跳板"),
            CreateHost("edge-sg-01", "sg.edge.test", "边缘节点", "新加坡", "CDN"),
            CreateHost("prod-redis-cluster", "cache.test", "生产集群/数据存储", "缓存", "分片"),
            CreateHost("stage-k8s-node1", "node1.test", "预发环境", "K8s", "容器"),
            CreateHost("stage-worker-gpu", "gpu.test", "预发环境", "推理节点", "A100"),
            CreateRdpHost("fin-report-desk", "reports.test", "内网办公", "报表终端", "隔离区"),
            CreateHost("edge-hk-relay", "hk.edge.test", "边缘节点", "香港", "BGP"),
            CreateHost("build-macos-runner", "macos.build.test", "构建基础设施", "AOT", "签名机"),
            CreateHost("prod-api-02", "api2.prod.test", "生产集群/核心网关", "网关", "华东一区"),
            CreateHost("prod-db-replica", "db2.prod.test", "生产集群/数据存储", "PostgreSQL", "只读"),
            CreateHost("prod-audit-01", "logs.prod.test", "生产集群/跳板审计", "审计"),
            CreateRdpHost("stage-win-01", "win.stage.test", "预发环境", "Windows 2025", "测试"),
            CreateHost("stage-k8s-node2", "node2.stage.test", "预发环境", "K8s", "容器"),
            CreateHost("edge-tokyo", "jp.edge.test", "边缘节点", "东京", "CDN"),
            CreateRdpHost("design-desk", "design.test", "内网办公", "图形工作站", "GPU"),
            CreateHost("office-nas", "nas.test", "内网办公", "NAS", "备份"),
            CreateHost("build-linux-x64", "linux.build.test", "构建基础设施", "构建", "x64"),
            CreateRdpHost("build-windows", "win.build.test", "构建基础设施", "构建", "签名机")
        ];
        for (var index = 0; index < profiles.Length; index++)
        {
            profiles[index] = await _service.CreateAsync(profiles[index] with { IsPinned = index < 4, Username = "ops" });
            if (index is >= 4 and < 10)
            {
                await _service.RecordSuccessfulConnectionAsync(profiles[index], DateTimeOffset.UtcNow.AddHours(-index));
            }
        }

        var shots = Path.Combine(FindRepositoryRoot(), "artifacts", "ui-snapshots");
        Directory.CreateDirectory(shots);
        await RunUiAsync(async () =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("zh-Hans"));
            Palette.Apply(dark: false);
            var ssh = new UiSshConnectionFactory();
            ssh.EnqueueConnection(new FakeSshSessionConnection(new FakeSshTerminalChannel()));
            ssh.EnqueueConnection(new FakeSshSessionConnection(new FakeSshTerminalChannel()));
            var rdp = new UiRdpConnectionFactory();
            rdp.EnqueueConnection(new FakeRdpSessionConnection());
            await using var workspace = new WorkspaceViewModel(_service, ssh, rdpFactory: rdp);
            var window = new WorkspaceWindow(workspace, new FakeKeyboardGrab()) { Width = 1332, Height = 816 };
            try
            {
                window.Show();
                var library = workspace.HostLibrary;
                await WaitUntilAsync(() => !library.IsBusy && library.Hosts.Count == 20, "The catalog did not load.");
                foreach (var profile in profiles.Take(3))
                {
                    await workspace.ConnectHostAsync(profile);
                }

                workspace.ShowHostsCommand.Execute(null);
                await WaitUntilAsync(() => library.Hosts.Count(card => card.IsConnected) == 3 &&
                    library.Scopes.Single(scope => scope.Scope == HostScope.Recent).Count == 9, "Connection state did not refresh.");
                for (var index = 0; index < 3; index++)
                {
                    await _service.RecordSuccessfulConnectionAsync(profiles[index], DateTimeOffset.UtcNow.AddMinutes(-index));
                }

                await library.RefreshCommand.ExecuteAsync(null);
                Assert.AreEqual(4, library.PinnedHosts.Count);
                Assert.AreEqual(16, library.OtherHosts.Count);
                Assert.AreEqual(5, library.VisibleTags.Count);
                library.ToggleTagsCommand.Execute(null);
                Assert.AreEqual(library.Tags.Count, library.VisibleTags.Count);
                library.ToggleTagsCommand.Execute(null);
                Dispatcher.UIThread.RunJobs();
                var cards = window.GetVisualDescendants().OfType<Border>().Where(border => border.Classes.Contains("host-card")).Where(card => card.IsEffectivelyVisible).ToArray();
                Assert.AreEqual(20, library.Hosts.Count);
                Assert.IsTrue(cards.Length is >= 9 and <= 20);
                var bounds = cards.Select(card => GetWindowBounds(card, window)).ToArray();
                Assert.AreEqual(3, bounds.Count(rect => rect.Y == bounds[0].Y));
                Assert.IsTrue(bounds.All(rect => rect.Width >= 210));
                Assert.AreEqual(316d, FindNamed<Border>(window, "HostInspector").Bounds.Width);
                Assert.AreEqual(93d, bounds[0].Height, 1d);
                Assert.AreEqual(10d, bounds[1].X - bounds[0].Right, 1d);
                Assert.AreEqual(232d, FindNamed<Border>(window, "HostSidebar").Bounds.Width);
                Assert.AreEqual(32d, FindNamed<SegmentedControl>(window, "ProtocolFilter").Bounds.Height);
                CaptureScreenshot(window, shots, "02-hosts-light.png", 816, 1332);
                Palette.Apply(dark: true);
                CaptureScreenshot(window, shots, "01-hosts-dark.png", 816, 1332);
                library.ViewIndex = 1;
                var table = FindNamed<Table>(window, "HostTable");
                await WaitUntilAsync(() => HasText(table, library.Hosts[0].Name), "The first host row was not rendered.");
                Assert.AreEqual(20, table.ItemsSource!.Cast<object>().Count());
                CaptureScreenshot(window, shots, "03-hosts-table-dark.png", 816, 1332);
                var dialog = await OpenNewHostEditorAsync(window, workspace);
                var editor = library.Editor!;
                editor.Name = "prod-cache-03";
                editor.TagsText = "Redis, 华东一区";
                editor.Address = "cache03.test";
                editor.Username = "deploy";
                editor.SetGroupPath("生产集群/数据存储");
                editor.SshAuthenticationMethod = SshAuthenticationMethod.PrivateKey;
                editor.CredentialStrategy = CredentialStrategy.StoredReference;
                editor.PrivateKeyReference = "~/.ssh/id_ed25519_prod";
                CaptureScreenshot(window, shots, "04-host-editor-dark.png", 816, 1332);
                Assert.AreEqual(680d, dialog.Surface!.Bounds.Width, 1d);
                editor.CancelCommand.Execute(null);
                await WaitUntilAsync(() => !dialog.IsOpen, "Host editor did not close.");
                var desktop = library.Hosts.Single(card => card.HostId == profiles[2].Id);
                await desktop.ConnectCommand.ExecuteAsync(null);
                Assert.AreEqual(1, rdp.CreateCount);
                Assert.AreEqual(desktop.HostId, workspace.SelectedRdpSession?.Host.Id);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [TestMethod]
    public async Task Screenshots_LightAndDarkWorkspaceAndDialogs()
    {
        var screenshotDirectory = Path.Combine(FindRepositoryRoot(), "artifacts", "ui-snapshots");
        Directory.CreateDirectory(screenshotDirectory);

        await RunUiAsync(async () =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("zh-Hans"));
            Palette.Apply(dark: false);

            var viewModel = new WorkspaceViewModel(_service, new UiSshConnectionFactory());
            var window = new WorkspaceWindow(viewModel);
            try
            {
                window.Show();
                await WaitUntilAsync(
                    () => viewModel.HostLibrary.Groups.Count > 0 &&
                          viewModel.HostLibrary.ShowEmptyLibrary,
                    "The empty host library state did not render.");
                CaptureScreenshot(window, screenshotDirectory, "workspace-empty-light.png");

                var sshHost = await _service.CreateAsync(
                    CreateHost("构建服务器", "10.20.0.15", "运维", "ci", "linux"));
                var rdpHost = await _service.CreateAsync(
                    CreateRdpHost("设计工作站", "10.20.0.26", "办公", "design", "windows"));
                _ = await _service.CreateAsync(
                    CreateHost(
                        "跨区域生产环境发布与监控网关",
                        "prod-gateway.internal.example.com",
                        "生产",
                        "release",
                        "monitoring"));
                _ = await _service.CreateAsync(
                    CreateRdpHost("财务报表终端", "10.20.0.42", "办公", "finance"));
                _ = await _service.SetPinnedAsync(rdpHost.Id, rdpHost.Revision, true);

                await viewModel.HostLibrary.RefreshCommand.ExecuteAsync(null);
                await WaitUntilAsync(
                    () => viewModel.HostLibrary.Hosts.Count == 4 &&
                          HasText(window, sshHost.Name) &&
                          HasText(window, rdpHost.Name),
                    "The populated workspace did not render.");
                CaptureScreenshot(window, screenshotDirectory, "workspace-light.png");
                var hostGrid = window.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.UniformGrid>()
                    .First(grid => grid.Classes.Contains("hostGrid") && grid.IsVisible);
                Assert.AreEqual(3, hostGrid.Columns);

                var defaultWindowSize = new Size(window.Width, window.Height);
                var minimumClientSize = await SetWindowToMinimumAsync(window);
                CaptureScreenshot(window, screenshotDirectory, "hosts-minimum-light.png", 600, 900);
                Assert.AreEqual(2, hostGrid.Columns);
                viewModel.HostLibrary.NewHostCommand.Execute(null);
                var editor = viewModel.HostLibrary.Editor;
                Assert.IsNotNull(editor);
                editor.Name = "发布节点";
                editor.Address = "10.20.0.31";
                editor.Username = "deploy";
                editor.Protocol = ConnectionProtocol.Ssh;
                editor.SshAuthenticationMethod = SshAuthenticationMethod.PrivateKey;
                editor.CredentialStrategy = CredentialStrategy.StoredReference;
                editor.PrivateKeyReference =
                    @"C:\Users\deploy\.ssh\production-release-ed25519";
                editor.TagsText = "release, production";
                await WaitUntilAsync(
                    () => FindNamedOrDefault<TKCode.Arc.Dialog>(
                        window,
                        "HostEditorDialog") is { IsOpen: true } &&
                          window.GetVisualDescendants()
                              .OfType<TKCode.Arc.Input>()
                              .Any(input =>
                                  input.Label ==
                                  Strings.Get("PrivateKeyReferenceLabel") &&
                                  input.IsVisible),
                    "The minimum-size private-key editor did not render.");
                Dispatcher.UIThread.RunJobs();
                var dialog = FindNamed<TKCode.Arc.Dialog>(
                    window,
                    "HostEditorDialog");
                AssertEditorFormFits(window, dialog);
                CaptureScreenshot(
                    window,
                    screenshotDirectory,
                    "editor-light.png",
                    expectedHeight: (int)Math.Round(minimumClientSize.Height),
                    expectedWidth: (int)Math.Round(minimumClientSize.Width));

                Palette.Apply(dark: true);
                Dispatcher.UIThread.RunJobs();
                AssertEditorFormFits(window, dialog);
                CaptureScreenshot(
                    window,
                    screenshotDirectory,
                    "editor-dark.png",
                    expectedHeight: (int)Math.Round(minimumClientSize.Height),
                    expectedWidth: (int)Math.Round(minimumClientSize.Width));

                await RestoreWindowSizeAsync(window, defaultWindowSize);
                editor.IsOpen = false;
                Dispatcher.UIThread.RunJobs();
                await WaitUntilAsync(
                    () => viewModel.HostLibrary.Hosts.Count == 4 &&
                          HasText(window, sshHost.Name),
                    "The dark workspace did not render.");
                CaptureScreenshot(window, screenshotDirectory, "workspace-dark.png");
                viewModel.HostLibrary.ViewIndex = 1;
                var table = FindNamed<Table>(window, "HostTable");
                await WaitUntilAsync(() => HasText(table, sshHost.Name), "The host table did not render.");
                CaptureScreenshot(window, screenshotDirectory, "hosts-table-dark.png");
                viewModel.HostLibrary.ViewIndex = 0;

                viewModel.HostLibrary.Hosts
                    .Single(card => card.Profile.Id == rdpHost.Id)
                    .DeleteCommand.Execute(null);
                Assert.IsTrue(viewModel.HostLibrary.IsDeleteDialogOpen);
                Dispatcher.UIThread.RunJobs();
                CaptureScreenshot(window, screenshotDirectory, "delete-dark.png");
            }
            finally
            {
                window.Close();
            }
        });
    }

    [TestMethod]
    public async Task Palette_KeepsArcGlobalBackgroundOpaque()
    {
        await RunUiAsync(() =>
        {
            AssertArcBackgroundOpaque(dark: false);
            AssertArcBackgroundOpaque(dark: true);
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public void Xaml_UsesNativeArcTemplatesAndResourceCopyHasNoBannedSymbols()
    {
        var root = FindRepositoryRoot();
        var xamlFiles = Directory.GetFiles(
            Path.Combine(root, "src", "NestDeck"),
            "*.axaml",
            SearchOption.AllDirectories);
        Assert.IsTrue(xamlFiles.Length > 0);
        foreach (var file in xamlFiles)
        {
            var xaml = File.ReadAllText(file);
            Assert.IsFalse(xaml.Contains("<ControlTheme", StringComparison.Ordinal), file);
            Assert.IsFalse(xaml.Contains("<ControlTemplate", StringComparison.Ordinal), file);
        }

        var english = ReadResources(Path.Combine(root, "src", "NestDeck", "Resources", "Strings.resx"));
        var chinese = ReadResources(Path.Combine(root, "src", "NestDeck", "Resources", "Strings.zh-Hans.resx"));
        CollectionAssert.AreEquivalent(english.Keys.ToArray(), chinese.Keys.ToArray());
        foreach (var value in english.Values.Concat(chinese.Values))
        {
            Assert.IsFalse(value.Contains("·", StringComparison.Ordinal), value);
            Assert.IsFalse(value.Contains("：", StringComparison.Ordinal), value);
        }
    }

    private static Dictionary<string, string> ReadResources(string path)
    {
        return XDocument.Load(path)
            .Root!
            .Elements("data")
            .ToDictionary(
                element => element.Attribute("name")!.Value,
                element => element.Element("value")!.Value);
    }

    private static void AssertArcBackgroundOpaque(bool dark)
    {
        Palette.Apply(dark);
        var key = TKCode.Arc.DesignTokens.ArcDesignTokens.Key(
            TKCode.Arc.DesignTokens.ArcDesignTokenKind.Background);
        Assert.IsTrue(
            Application.Current!.TryFindResource(key, out var resource),
            $"Arc Background token was not published for {(dark ? "dark" : "light")}.");
        if (resource is not ISolidColorBrush brush)
        {
            Assert.Fail($"Arc Background token is not a solid color brush for {(dark ? "dark" : "light")}.");
            return;
        }

        Assert.AreEqual(
            (byte)255,
            brush.Color.A,
            $"Arc Background token must stay opaque for {(dark ? "dark" : "light")}.");
    }

    private static HostProfile CreateHost(
        string name,
        string address,
        string groupPath,
        params string[] tags)
    {
        return new HostProfile
        {
            Name = name,
            Address = address,
            Port = 22,
            Username = "operator",
            Protocol = ConnectionProtocol.Ssh,
            GroupPath = groupPath,
            Tags = tags,
            Notes = string.Empty
        };
    }

    private static HostProfile CreateRdpHost(
        string name,
        string address,
        string groupPath,
        params string[] tags)
    {
        return new HostProfile
        {
            Name = name,
            Address = address,
            Port = 3389,
            Username = "operator",
            Protocol = ConnectionProtocol.Rdp,
            GroupPath = groupPath,
            Tags = tags,
            Notes = string.Empty
        };
    }

    private static async Task RunUiAsync(Func<Task> action, CancellationToken cancellationToken = default)
    {
        await UiTestRunner.RunAsync(action, cancellationToken);
    }

    private static void CaptureScreenshot(
        Window window,
        string directory,
        string fileName,
        int expectedHeight = 900,
        int expectedWidth = 1440)
    {
        Dispatcher.UIThread.RunJobs();
        using var frame = window.CaptureRenderedFrame();
        if (frame is null)
        {
            Assert.Fail($"No rendered frame was captured for {fileName}.");
            return;
        }

        Assert.AreEqual(expectedWidth, frame.PixelSize.Width, $"{fileName} width");
        Assert.AreEqual(expectedHeight, frame.PixelSize.Height, $"{fileName} height");

        var path = Path.Combine(directory, fileName);
        using var buffer = frame.Lock();
        using var glass = new Bitmap(buffer.Format, AlphaFormat.Premul, buffer.Address, buffer.Size, buffer.Dpi, buffer.RowBytes);
        using var preview = new RenderTargetBitmap(frame.PixelSize, frame.Dpi);
        using (var drawing = preview.CreateDrawingContext())
        {
            var bounds = new Rect(preview.Size);
            drawing.FillRectangle(window.TransparencyBackgroundFallback!, bounds);
            drawing.DrawImage(glass, bounds);
        }

        preview.Save(path);
        Assert.IsTrue(
            new FileInfo(path).Length > 1024,
            $"{fileName} should contain rendered content.");
    }

    private static async Task<Size> SetWindowToMinimumAsync(Window window)
    {
        window.Width = window.MinWidth;
        window.Height = window.MinHeight;
        await WaitUntilAsync(
            () => Math.Abs(window.Bounds.Width - window.MinWidth) <= 0.5 &&
                  Math.Abs(window.Bounds.Height - window.MinHeight) <= 0.5 &&
                  window.ClientSize.Width > 0 &&
                  window.ClientSize.Height > 0,
            "The workspace did not reach its declared minimum size.");
        return window.ClientSize;
    }

    private static async Task RestoreWindowSizeAsync(Window window, Size size)
    {
        window.Width = size.Width;
        window.Height = size.Height;
        await WaitUntilAsync(
            () => Math.Abs(window.Bounds.Width - size.Width) <= 0.5 &&
                  Math.Abs(window.Bounds.Height - size.Height) <= 0.5,
            "The workspace did not restore its default size.");
    }

    private static async Task<TKCode.Arc.Dialog> OpenNewHostEditorAsync(
        Window window,
        WorkspaceViewModel viewModel)
    {
        viewModel.HostLibrary.NewHostCommand.Execute(null);
        await WaitUntilAsync(
            () => FindNamedOrDefault<TKCode.Arc.Dialog>(
                      window,
                      "HostEditorDialog") is { IsOpen: true } &&
                  viewModel.HostLibrary.Editor?.IsOpen == true &&
                  FindNamedOrDefault<ContentControl>(
                      window,
                      "HostEditorForm") is { IsEffectivelyVisible: true },
            "The host editor dialog did not open.");
        return FindNamed<TKCode.Arc.Dialog>(window, "HostEditorDialog");
    }

    private static void AssertEditorFormFits(
        Window window,
        TKCode.Arc.Dialog dialog,
        params string[] visibleTexts)
    {
        Dispatcher.UIThread.RunJobs();
        var surface = dialog.Surface;
        Assert.IsNotNull(surface);
        Assert.IsTrue(surface.IsEffectivelyVisible, "The host editor surface is not visible.");
        var workspaceContent = window.Content as Control ??
            throw new AssertFailedException("The workspace content was not found.");
        var form = FindNamed<ContentControl>(window, "HostEditorForm");
        Assert.IsTrue(form.IsEffectivelyVisible, "HostEditorForm is not visible.");
        Assert.AreSame(
            form,
            dialog.Content,
            "HostEditorForm must be the dialog content control.");
        Assert.IsNull(
            FindNamedOrDefault<TKCode.Arc.ScrollArea>(
                window,
                "HostEditorScroll"),
            "HostEditorScroll must not be restored.");
        AssertEditorFormHasNoScroll(form, surface);

        var windowBounds = new Rect(window.ClientSize);
        var workspaceBounds = GetWindowBounds(workspaceContent, window);
        var surfaceBounds = GetWindowBounds(surface, window);
        var formBounds = GetWindowBounds(form, window);
        AssertRectInside(workspaceBounds, windowBounds, "Workspace content");
        AssertRectInside(surfaceBounds, workspaceBounds, "Host editor surface");
        AssertRectInside(formBounds, surfaceBounds, "HostEditorForm");
        AssertRectInside(formBounds, workspaceBounds, "HostEditorForm");

        var fields = form.GetVisualDescendants()
            .OfType<Control>()
            .Where(control => control.IsEffectivelyVisible)
            .Where(IsEditorField)
            .Where(control => !HasEditorFieldAncestor(control, form))
            .ToArray();
        var minimumFields = form.Content is HostEditorViewModel { IsLocal: true } ? 5 : 6;
        Assert.IsTrue(
            fields.Length >= minimumFields,
            $"Expected at least {minimumFields} visible editor fields, found {fields.Length}.");
        foreach (var field in fields)
        {
            var label = string.IsNullOrWhiteSpace(field.Name)
                ? field.GetType().Name
                : field.Name;
            var bounds = GetWindowBounds(field, window);
            AssertRectInside(bounds, formBounds, label);
            AssertRectInside(bounds, surfaceBounds, label);
            AssertRectInside(bounds, workspaceBounds, label);
            AssertNotClipped(field, window, label);
        }

        foreach (var text in visibleTexts)
        {
            var textControl = form.GetVisualDescendants()
                .OfType<Control>()
                .SingleOrDefault(control => control switch
                {
                    TextBlock block when block.IsEffectivelyVisible =>
                        block.Text == text,
                    TKCode.Arc.FieldMessage message when
                        message.IsEffectivelyVisible =>
                        message.IsOpen &&
                        message.Kind == TKCode.Arc.FieldMessageKind.Error &&
                        message.Text == text,
                    _ => false
                }) ??
                throw new AssertFailedException(
                    $"The visible text '{text}' was not found.");
            Dispatcher.UIThread.RunJobs();
            var bounds = GetWindowBounds(textControl, window);
            Assert.IsTrue(
                bounds.Height > 0.5,
                $"The visible text '{text}' has no rendered height ({bounds}).");
            AssertRectInside(bounds, formBounds, text);
            AssertRectInside(bounds, surfaceBounds, text);
            AssertRectInside(bounds, workspaceBounds, text);
            AssertNotClipped(textControl, window, text);
        }

        foreach (var button in new[]
                 {
                     FindEditorActionButton(window, Strings.Get("Cancel")),
                     FindEditorActionButton(window, Strings.Get("Save"))
                 })
        {
            var label = $"Editor action '{button.Content}'";
            var bounds = GetWindowBounds(button, window);
            AssertRectInside(bounds, surfaceBounds, label);
            AssertRectInside(bounds, workspaceBounds, label);
            AssertNotClipped(button, window, label);
        }
    }

    private static void AssertEditorFormHasNoScroll(Control form, Control surface)
    {
        Assert.IsFalse(
            form is TKCode.Arc.ScrollArea or ScrollViewer,
            "HostEditorForm must not be a scroll container.");
        foreach (var ancestor in form.GetVisualAncestors()
                     .OfType<Control>()
                     .TakeWhile(ancestor => !ReferenceEquals(ancestor, surface)))
        {
            Assert.IsFalse(
                ancestor is TKCode.Arc.ScrollArea,
                "HostEditorForm must not be wrapped by a ScrollArea.");
        }

        var scrollables = form.GetVisualDescendants()
            .OfType<Control>()
            .Where(control => control is TKCode.Arc.ScrollArea or ScrollViewer)
            .Where(control => !HasEditorFieldAncestor(control, form))
            .ToArray();
        Assert.AreEqual(
            0,
            scrollables.Length,
            "HostEditorForm must not contain a scroll container outside " +
            "input internals: " +
            string.Join(", ", scrollables.Select(control => control.GetType().Name)));
    }

    private static bool IsEditorField(Control control)
    {
        return control is TKCode.Arc.FieldTextBox or
            TKCode.Arc.Combobox or
            TKCode.Arc.Select or
            SegmentedControl;
    }

    private static bool HasEditorFieldAncestor(Control control, Control form)
    {
        return control.GetVisualAncestors()
            .OfType<Control>()
            .TakeWhile(ancestor => !ReferenceEquals(ancestor, form))
            .Any(IsEditorField);
    }

    private static TKCode.Arc.Button FindEditorActionButton(
        Window window,
        string content)
    {
        return window.GetVisualDescendants()
            .OfType<TKCode.Arc.Button>()
            .Single(button =>
                button.IsEffectivelyVisible &&
                Equals(button.Content, content));
    }

    private static Rect GetWindowBounds(Control control, Window window)
    {
        var origin = control.TranslatePoint(new Point(0, 0), window);
        Assert.IsNotNull(
            origin,
            $"{control.GetType().Name} is not attached to the window.");
        return new Rect(origin.Value, control.Bounds.Size);
    }

    private static void AssertRectInside(Rect inner, Rect outer, string label)
    {
        const double tolerance = 0.5;
        Assert.IsTrue(
            inner.Left >= outer.Left - tolerance &&
            inner.Top >= outer.Top - tolerance &&
            inner.Right <= outer.Right + tolerance &&
            inner.Bottom <= outer.Bottom + tolerance,
            $"{label} bounds {inner} exceed {outer}.");
    }

    private static void AssertNotClipped(
        Control control,
        Window window,
        string label)
    {
        var bounds = GetWindowBounds(control, window);
        foreach (var ancestor in control.GetVisualAncestors()
                     .OfType<Control>()
                     .TakeWhile(ancestor => !ReferenceEquals(ancestor, window)))
        {
            if (!ancestor.ClipToBounds)
            {
                continue;
            }

            var ancestorBounds = GetWindowBounds(ancestor, window);
            AssertRectInside(
                bounds,
                ancestorBounds,
                $"{label} clipped by {ancestor.GetType().Name}");
        }
    }

    private static void AssertControlsUseDistinctRows(
        Window window,
        Control upper,
        Control lower,
        string label)
    {
        var upperBounds = GetWindowBounds(upper, window);
        var lowerBounds = GetWindowBounds(lower, window);
        Assert.IsTrue(
            lowerBounds.Top >= upperBounds.Bottom - 0.5,
            $"{label} controls overlap vertically: {upperBounds} and {lowerBounds}.");
    }

    private static TKCode.Arc.Checkbox FindVisibleEditorCheckbox(
        Window window,
        string content)
    {
        return window.GetVisualDescendants()
            .OfType<TKCode.Arc.Checkbox>()
            .Single(checkbox =>
                checkbox.IsEffectivelyVisible &&
                Equals(checkbox.Content, content));
    }

    private static async Task SaveEditorAsync(Window window)
    {
        var save = FindEditorActionButton(window, Strings.Get("Save"));
        var saveCommand = save.Command as IAsyncRelayCommand;
        Assert.IsNotNull(saveCommand);
        await saveCommand.ExecuteAsync(null);
    }

    private static async Task ReopenHostAsync(
        Window window,
        WorkspaceViewModel viewModel,
        Guid hostId)
    {
        await WaitUntilAsync(
            () => viewModel.HostLibrary.Hosts.Any(card => card.Profile.Id == hostId),
            "The saved host did not refresh into the library.");
        viewModel.HostLibrary.Hosts
            .Single(card => card.Profile.Id == hostId)
            .EditCommand.Execute(null);
        await WaitUntilAsync(
            () => viewModel.HostLibrary.Editor is { IsOpen: true } &&
                  FindNamedOrDefault<TKCode.Arc.Dialog>(
                      window,
                      "HostEditorDialog") is { IsOpen: true },
            "The saved host editor did not reopen.");
    }

    private static bool HasText(Visual root, string text)
    {
        return root.GetVisualDescendants()
            .OfType<TextBlock>()
            .Any(block => block.Text == text);
    }

    private static TKCode.Arc.Button FindCardButton(
        Border card,
        string key,
        string hostName)
    {
        var expected = Strings.Format(key, hostName);
        return card.GetVisualDescendants()
            .OfType<TKCode.Arc.Button>()
            .Single(button =>
                button.IsEffectivelyVisible &&
                string.Equals(
                    AutomationProperties.GetName(button),
                    expected,
                    StringComparison.Ordinal));
    }

    private static void AssertHostCardChrome(
        Border card,
        TKCode.Arc.Button connect,
        DropdownMenu menu,
        TKCode.Arc.Button more,
        HostProfile host,
        CultureInfo culture)
    {
        Assert.AreEqual(
            ExpectedHostCardName(host, culture),
            AutomationProperties.GetName(card));

        var connectName = string.Format(
            culture,
            Strings.Get("ConnectHost", culture),
            host.Name);
        Assert.AreEqual(
            connectName,
            AutomationProperties.GetName(connect));
        Assert.AreEqual(
            string.Empty,
            AutomationProperties.GetHelpText(connect));

        var moreName = string.Format(
            culture,
            Strings.Get("MoreActions", culture),
            host.Name);
        Assert.AreEqual(
            moreName,
            menu.Label);
        Assert.AreEqual(
            moreName,
            AutomationProperties.GetName(more));
        CollectionAssert.AreEqual(
            new[]
            {
                Strings.Get("Edit", culture),
                Strings.Get("CopyHostAddress", culture),
                Strings.Get("Duplicate", culture),
                Strings.Get("Pin", culture),
                Strings.Get("ShowInGroup", culture),
                Strings.Get("Delete", culture),
            },
            menu.Items
                .OfType<MenuEntry>()
                .Select(entry => entry.Header?.ToString())
                .ToArray());
    }

    private static string ExpectedHostCardName(
        HostProfile host,
        CultureInfo culture)
    {
        return string.Format(
            culture,
            Strings.Get("HostCardAccessible", culture),
            host.Name,
            "RDP",
            $"{host.Username}@{host.Address}");
    }

    private static T FindNamed<T>(Visual root, string name)
        where T : Control
    {
        return FindNamedOrDefault<T>(root, name)
            ?? throw new AssertFailedException($"The control '{name}' was not found.");
    }

    private static T? FindNamedOrDefault<T>(Visual root, string name)
        where T : Control
    {
        return root.GetVisualDescendants()
            .OfType<T>()
            .SingleOrDefault(control => control.Name == name);
    }

    private static Grid GroupRow(TKCode.Arc.TreeView tree, string path)
    {
        return tree.GetVisualDescendants()
            .OfType<Grid>()
            .Single(row =>
                row.Classes.Contains("scopeRow") &&
                row.DataContext is HostGroupFilter group &&
                group.Path == path);
    }

    private static void RaiseContextRequested(Control source)
    {
        source.RaiseEvent(new ContextRequestedEventArgs
        {
            RoutedEvent = InputElement.ContextRequestedEvent,
            Source = source
        });
        Dispatcher.UIThread.RunJobs();
    }

    private static T FindByLabel<T>(Visual root, string label)
        where T : TKCode.Arc.FieldTextBox
    {
        return root.GetVisualDescendants()
            .OfType<T>()
            .Single(control => control.Label == label && control.IsVisible);
    }

    private static void SetComboboxQuery(
        Window window,
        TKCode.Arc.Combobox combobox,
        string text)
    {
        var input = combobox.InputBox;
        Assert.IsNotNull(input);
        Assert.IsTrue(input.Focus());
        Assert.IsTrue(input.IsFocused);
        input.SelectAll();
        if (text.Length == 0)
        {
            window.KeyPress(
                Key.Back,
                RawInputModifiers.None,
                PhysicalKey.Backspace,
                string.Empty);
            window.KeyRelease(
                Key.Back,
                RawInputModifiers.None,
                PhysicalKey.Backspace,
                string.Empty);
        }
        else
        {
            window.KeyTextInput(text);
        }

        Dispatcher.UIThread.RunJobs();
    }

    private static void CommitComboboxQuery(
        Window window,
        TKCode.Arc.Combobox combobox,
        string text)
    {
        SetComboboxQuery(window, combobox, text);
        window.KeyPress(
            Key.Tab,
            RawInputModifiers.None,
            PhysicalKey.Tab,
            string.Empty);
        window.KeyRelease(
            Key.Tab,
            RawInputModifiers.None,
            PhysicalKey.Tab,
            string.Empty);
        Dispatcher.UIThread.RunJobs();
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string failureMessage)
    {
        var stopwatch = Stopwatch.StartNew();
        while (!condition())
        {
            if (stopwatch.Elapsed > TimeSpan.FromSeconds(5))
            {
                Assert.Fail(failureMessage);
            }

            await Task.Delay(25);
        }
    }

    private static string FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory);
             directory is not null;
             directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "NestDeck.slnx")))
            {
                return directory.FullName;
            }
        }

        throw new DirectoryNotFoundException("Could not locate the repository root.");
    }
}
