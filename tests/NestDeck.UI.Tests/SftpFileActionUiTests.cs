using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.Core.Connections;
using NestDeck.Core.Files;
using NestDeck.Core.Hosts;
using NestDeck.Services.Files;
using NestDeck.Transfers;
using NestDeck.Models.Sftp;
using NestDeck.Platform;
using NestDeck.Resources;
using NestDeck.Styles;
using NestDeck.ViewModels.Sftp;
using NestDeck.ViewModels.Sessions;
using NestDeck.Views;
using NestDeck.Views.Sftp;
using NestDeck.Views.Sessions;
using Arc = TKCode.Arc;

namespace NestDeck.UI.Tests;

[TestClass]
public sealed class SftpFileActionUiTests
{
    [TestMethod]
    public void EditorPreference_PersistsExternalProgramAndUsesSystemAssociation()
    {
        var directory = Directory.CreateTempSubdirectory();
        var settings = Path.Combine(directory.FullName, "editor.txt");
        var program = Path.Combine(directory.FullName, "test editor.exe");
        var path = Path.Combine(directory.FullName, "a & b.txt");
        try
        {
            File.WriteAllText(program, "");
            var editor = new SftpEditor(settings);
            var original = editor.StartInfo(path).FileName;
            editor.SetPath(program);
            var launch = new SftpEditor(settings).StartInfo(path);
            Assert.AreEqual(program, launch.FileName);
            Assert.IsFalse(launch.UseShellExecute);
            Assert.AreEqual(path, launch.ArgumentList.Single());
            var temporary = Path.Combine(directory.FullName, "other.exe");
            File.WriteAllText(temporary, "");
            Assert.AreEqual(temporary, editor.StartInfo(path, application: temporary).FileName);
            Assert.AreEqual(program, editor.EditorPath);
            var system = editor.StartInfo(path, systemDefault: true);
            Assert.AreEqual(original, system.FileName);
            Assert.AreEqual(OperatingSystem.IsWindows(), system.UseShellExecute);
            if (OperatingSystem.IsWindows())
            {
                Assert.AreEqual(path, system.FileName);
                Assert.IsEmpty(system.ArgumentList);
            }
            File.Delete(program);
            Assert.Throws<IOException>(() => editor.StartInfo(path));
            editor.SetPath(null);
            Assert.AreEqual(original, new SftpEditor(settings).StartInfo(path).FileName);
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [TestMethod]
    public void EditorPreference_VsCodeUsesGuiEnvironmentAndTemporaryDirectory()
    {
        var directory = Directory.CreateTempSubdirectory();
        var settings = Path.Combine(directory.FullName, "editor.txt");
        var program = Path.Combine(directory.FullName, "Code.exe");
        var path = Path.Combine(directory.FullName, "a & b.txt");
        var previousNodeMode = Environment.GetEnvironmentVariable("ELECTRON_RUN_AS_NODE");
        var previousDevMode = Environment.GetEnvironmentVariable("VSCODE_DEV");
        try
        {
            File.WriteAllText(program, "");
            Environment.SetEnvironmentVariable("ELECTRON_RUN_AS_NODE", "1");
            Environment.SetEnvironmentVariable("VSCODE_DEV", "1");
            var editor = new SftpEditor(settings);
            editor.SetPath(program);

            var launch = new SftpEditor(settings).StartInfo(path);

            Assert.AreEqual(program, launch.FileName);
            Assert.AreEqual(directory.FullName, launch.WorkingDirectory);
            Assert.AreEqual(path, launch.ArgumentList.Single());
            Assert.IsFalse(launch.Environment.ContainsKey("ELECTRON_RUN_AS_NODE"));
            Assert.IsFalse(launch.Environment.ContainsKey("VSCODE_DEV"));
            Assert.AreEqual("1", launch.Environment["ELECTRON_NO_ATTACH_CONSOLE"]);
            Assert.AreEqual("1", Environment.GetEnvironmentVariable("ELECTRON_RUN_AS_NODE"));
            Assert.AreEqual("1", Environment.GetEnvironmentVariable("VSCODE_DEV"));
        }
        finally
        {
            Environment.SetEnvironmentVariable("ELECTRON_RUN_AS_NODE", previousNodeMode);
            Environment.SetEnvironmentVariable("VSCODE_DEV", previousDevMode);
            directory.Delete(true);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task DirectoryDelete_RequiresConfirmationAndShowsRecursiveProgress(bool cancel)
    {
        await UiTestRunner.RunAsync(async () =>
        {
            UseTestTheme();
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var fileGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var remote = new UiSftpDirectorySession
            {
                WorkingDirectory = "/one",
                DirectoryDeleteGate = gate.Task,
                BeforeFileDelete = _ => fileGate.Task,
            };
            remote.SetEntries("/one", new FileEntry("/one/docs", "docs", FileEntryKind.Directory, 0, DateTimeOffset.UnixEpoch));
            remote.SetEntries("/one/docs", FileEntry("/one/docs/readme", "readme"));
            var factory = new UiSftpConnectionFactory();
            factory.EnqueueSession(remote);
            await using var dock = new SshFileDockViewModel(CreateHost(), factory,
                fileOperations: new SftpFileOperations(new FileCopier()));
            var pane = dock.Pane;
            var window = new Window
            {
                Width = 900,
                Height = 600,
                Content = new SshFileDockView { DataContext = dock },
            };
            try
            {
                window.Show();
                await pane.OpenHostAsync(CreateHost());
                pane.SelectedItems.Add(pane.VisibleFiles.Single());
                var context = pane.CaptureFileOperationContext();
                var action = FileOperationActions.DeleteAsync(window, pane, context, () => true,
                    () => pane.IsFileOperationContextCurrent(context), () => true,
                    ArcFileOperationPrompt.Instance, (_, _) => { });
                var dialog = await WaitForDialogAsync(window);
                Assert.IsTrue(dialog.GetVisualDescendants().OfType<TextBlock>()
                    .Any(block => block.Text == Strings.Get("SftpDeleteTreeImpact")));
                Assert.IsEmpty(remote.DeletedPaths);
                Assert.IsFalse(pane.ShowProgress);
                await ClickAsync(window, FindButton(dialog, SftpText.Delete));
                await WaitUntilAsync(() => pane.ShowProgress &&
                    pane.LoadingMessage == Strings.Format("SftpDeleteProgress", 1, 1, "/one/docs/readme", 0),
                    "The current nested file path was not displayed.");
                fileGate.SetResult();
                await WaitUntilAsync(() => pane.ShowProgress &&
                    pane.LoadingMessage == Strings.Format("SftpDeleteProgress", 1, 1, "/one/docs", 1),
                    "The nested file deletion was not reported.");
                Assert.IsFalse(pane.ShowFileTable);
                if (cancel)
                {
                    var button = window.GetVisualDescendants().OfType<Arc.Button>()
                        .Single(item => item.Name == "CancelDeleteButton");
                    Assert.IsTrue(button.IsEffectivelyVisible && button.IsEnabled);
                    await ClickAsync(window, button);
                    Assert.IsFalse(pane.CanCancelDelete);
                }
                else
                {
                    gate.SetResult();
                }
                await action.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.IsTrue(pane.ShowFileTable);
                Assert.IsFalse(pane.ShowProgress);
                Assert.AreEqual(cancel ? 1 : 0, pane.VisibleFiles.Count);
                CollectionAssert.AreEqual(cancel ? new[] { "/one/docs/readme" }
                    : new[] { "/one/docs/readme", "/one/docs" }, remote.DeletedPaths.ToArray());
            }
            finally
            {
                gate.TrySetResult();
                fileGate.TrySetResult();
                window.Close();
            }
        });
    }

    [TestMethod]
    public async Task DeletePrompt_ShowsTheWholeBatchInsideACommonWindow()
    {
        await UiTestRunner.RunAsync(async () =>
        {
            UseTestTheme();
            var items = Enumerable.Range(0, 12)
                .Select(index => FileEntry(
                    "/srv/app/report-" +
                    index.ToString(CultureInfo.InvariantCulture) +
                    "-" +
                    new string('x', 180),
                    "report-" +
                    index.ToString(CultureInfo.InvariantCulture) +
                    "-" +
                    new string('x', 180)))
                .ToArray();
            var context = Context(items);
            var window = new Window
            {
                Width = 900,
                Height = 600,
                Content = new Grid(),
            };
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();

                var approval = ArcFileOperationPrompt.Instance.ConfirmDeleteAsync(
                    window,
                    context);

                var dialog = await WaitForDialogAsync(window);
                var names = dialog.GetVisualDescendants()
                    .OfType<TextBlock>()
                    .Select(static block => block.Text)
                    .Where(static text => !string.IsNullOrEmpty(text))
                    .ToArray();
                foreach (var item in items)
                {
                    CollectionAssert.Contains(names, item.Name);
                }

                var scroll = dialog.GetVisualDescendants()
                    .OfType<Arc.ScrollArea>()
                    .Single();
                Assert.AreEqual(180d, scroll.MaxHeight);

                var bounds = BoundsIn(dialog, window);
                Assert.IsTrue(
                    bounds.Left >= 0 &&
                    bounds.Top >= 0 &&
                    bounds.Right <= window.ClientSize.Width + 0.5 &&
                    bounds.Bottom <= window.ClientSize.Height + 0.5,
                    $"The file delete dialog exceeded the window bounds {bounds}.");

                await ClickAsync(
                    window,
                    FindButton(dialog, Strings.Get("Cancel")));
                Assert.IsFalse(await approval);
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
        });
    }

    [TestMethod]
    public async Task DeleteConfirmation_RechecksPaneAndViewActivationBeforeMutation()
    {
        await UiTestRunner.RunAsync(async () =>
        {
            UseTestTheme();
            var host = CreateHost();
            var remote = new UiSftpDirectorySession
            {
                WorkingDirectory = "/one",
            };
            remote.SetEntries(
                "/one",
                FileEntry("/one/one.txt", "one.txt"));
            remote.SetEntries(
                "/two",
                FileEntry("/two/two.txt", "two.txt"));
            var factory = new UiSftpConnectionFactory();
            factory.EnqueueSession(remote);
            var pane = new SftpPaneViewModel(
                factory,
                (Action<string, string?>)((_, _) => { }),
                new SftpFileOperations(new FileCopier()));
            var root = new Grid();
            var activation = new ViewActivationTracker(root);
            var window = new Window
            {
                Width = 900,
                Height = 600,
                Content = root,
            };
            var notices = new List<(string Title, string? Detail)>();
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                await pane.OpenHostAsync(host);
                await WaitUntilAsync(
                    () => pane.IsReady && pane.VisibleFiles.Count == 1,
                    "The fake SFTP pane did not become ready.");

                var first = await RunStaleDeleteAsync(
                    window,
                    root,
                    pane,
                    activation,
                    notices);
                Assert.IsTrue(first);
                Assert.AreEqual(0, remote.DeletedPaths.Count);
                Assert.AreEqual(1, notices.Count);
                Assert.AreEqual(
                    SftpText.OperationExpired,
                    notices[0].Title);

                await pane.NavigateAsync("/one");
                await WaitUntilAsync(
                    () => pane.IsReady &&
                          pane.VisibleFiles.Count == 1 &&
                          pane.VisibleFiles[0].Name == "one.txt",
                    "The source directory did not reload.");
                var second = await RunHiddenDeleteAsync(
                    window,
                    root,
                    pane,
                    activation,
                    notices);
                Assert.IsTrue(second);
                Assert.AreEqual(0, remote.DeletedPaths.Count);
                Assert.AreEqual(2, notices.Count);
                Assert.AreEqual(
                    SftpText.OperationExpired,
                    notices[1].Title);
            }
            finally
            {
                window.Close();
                await pane.DisposeAsync();
                activation.Dispose();
                Dispatcher.UIThread.RunJobs();
            }
        });
    }

    private static async Task<bool> RunStaleDeleteAsync(
        Window window,
        Grid root,
        SftpPaneViewModel pane,
        ViewActivationTracker activation,
        List<(string Title, string? Detail)> notices)
    {
        pane.SelectedItems.Clear();
        pane.SelectedItems.Add(pane.VisibleFiles[0]);
        var context = pane.CaptureFileOperationContext();
        var token = activation.Capture();
        var action = FileOperationActions.DeleteAsync(
            root,
            pane,
            context,
            () =>
                token.IsCurrent,
            () =>
                pane.IsFileOperationContextCurrent(context),
            () =>
                token.IsCurrent &&
                pane.IsFileOperationResultContextCurrent(context),
            ArcFileOperationPrompt.Instance,
            (title, detail) => notices.Add((title, detail)));

        var dialog = await WaitForDialogAsync(window);
        await pane.NavigateAsync("/two");
        await ClickAsync(window, FindButton(dialog, SftpText.Delete));
        await action;
        return true;
    }

    private static async Task<bool> RunHiddenDeleteAsync(
        Window window,
        Grid root,
        SftpPaneViewModel pane,
        ViewActivationTracker activation,
        List<(string Title, string? Detail)> notices)
    {
        pane.SelectedItems.Clear();
        pane.SelectedItems.Add(pane.VisibleFiles[0]);
        var context = pane.CaptureFileOperationContext();
        var token = activation.Capture();
        var action = FileOperationActions.DeleteAsync(
            root,
            pane,
            context,
            () =>
                token.IsCurrent,
            () =>
                pane.IsFileOperationContextCurrent(context),
            () =>
                token.IsCurrent &&
                pane.IsFileOperationResultContextCurrent(context),
            ArcFileOperationPrompt.Instance,
            (title, detail) => notices.Add((title, detail)));

        var dialog = await WaitForDialogAsync(window);
        root.IsVisible = false;
        Dispatcher.UIThread.RunJobs();
        await ClickAsync(window, FindButton(dialog, SftpText.Delete));
        await action;
        return true;
    }

    private static async Task<Arc.DialogSurface> WaitForDialogAsync(
        Window window)
    {
        Arc.DialogSurface? dialog = null;
        await WaitUntilAsync(
            () =>
            {
                dialog = FindVisibleDialog(window);
                return dialog is not null;
            },
            "The native Arc file operation dialog did not open.");
        return dialog!;
    }

    private static Arc.DialogSurface? FindVisibleDialog(Window window)
    {
        return window.GetVisualDescendants()
            .OfType<Arc.DialogSurface>()
            .SingleOrDefault(static surface =>
                surface.IsEffectivelyVisible);
    }

    private static Arc.Button FindButton(
        Arc.DialogSurface dialog,
        string content)
    {
        return dialog.GetVisualDescendants()
            .OfType<Arc.Button>()
            .Single(button =>
                button.IsEffectivelyVisible &&
                Equals(button.Content, content));
    }

    internal static async Task ClickAsync(
        Window window,
        Arc.Button button)
    {
        await WaitUntilAsync(
            () =>
            {
                Dispatcher.UIThread.RunJobs();
                return TryGetHittableButtonPoint(
                    window,
                    button,
                    out _);
            },
            "The native Arc button did not become hittable.");
        Assert.IsTrue(
            TryGetHittableButtonPoint(window, button, out var point),
            "The native Arc button is not hittable.");
        window.MouseDown(
            point,
            MouseButton.Left,
            RawInputModifiers.None);
        window.MouseUp(
            point,
            MouseButton.Left,
            RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();
        await Task.Delay(10);
        Dispatcher.UIThread.RunJobs();
    }

    private static bool TryGetHittableButtonPoint(
        Window window,
        Arc.Button button,
        out Point point)
    {
        point = default;
        if (!button.IsEffectivelyVisible ||
            !button.IsEnabled ||
            !button.IsHitTestVisible ||
            button.Bounds.Width <= 0.5 ||
            button.Bounds.Height <= 0.5 ||
            button.TranslatePoint(
                new Point(
                    button.Bounds.Width / 2,
                    button.Bounds.Height / 2),
                window) is not { } centre)
        {
            return false;
        }

        point = centre;
        var hit = window.InputHitTest(point) as Visual;
        return hit is not null &&
            (ReferenceEquals(hit, button) ||
             hit.GetVisualAncestors().Any(ancestor =>
                 ReferenceEquals(ancestor, button)));
    }

    private static Rect BoundsIn(
        Control control,
        Visual ancestor)
    {
        var origin = control.TranslatePoint(new Point(), ancestor)
            ?? throw new AssertFailedException(
                "The dialog is not in the window visual tree.");
        return new Rect(origin, control.Bounds.Size);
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
            Dispatcher.UIThread.RunJobs();
        }
    }

    private static FileOperationContext Context(
        params FileEntry[] items)
    {
        return new FileOperationContext(
            Guid.NewGuid(),
            CreateHost(),
            RemoteGeneration: 1,
            NavigationRevision: 1,
            SourceDirectory: "/srv/app",
            Items: items);
    }

    private static HostProfile CreateHost()
    {
        return new HostProfile
        {
            Id = Guid.NewGuid(),
            Name = "atlas-prod-01",
            Address = "192.0.2.180",
            Port = 22,
            Username = "ops",
            Protocol = ConnectionProtocol.Ssh,
            Tags = [],
            Notes = string.Empty,
        };
    }

    private static FileEntry FileEntry(
        string path,
        string name)
    {
        return new FileEntry(
            path,
            name,
            FileEntryKind.File,
            10,
            DateTimeOffset.UnixEpoch,
            "-rw-r--r--",
            1000,
            1000);
    }

    private static void UseTestTheme()
    {
        Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
        Palette.Apply(dark: false);
    }
}
