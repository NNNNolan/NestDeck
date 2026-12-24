using System.Diagnostics;
using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.Core.Connections;
using NestDeck.Core.Files;
using NestDeck.Core.Hosts;
using NestDeck.Services.Files;
using NestDeck.Transfers;
using NestDeck.Models.Sftp;
using NestDeck.Resources;
using NestDeck.Styles;
using NestDeck.ViewModels.Sftp;
using NestDeck.Views;
using NestDeck.Views.Sftp;
using Arc = TKCode.Arc;

namespace NestDeck.UI.Tests;

[TestClass]
public sealed class FilePropertiesUiTests
{
    [DataTestMethod]
    [DataRow("0644")]
    [DataRow("0744")]
    [DataRow("4755")]
    [DataRow("2755")]
    [DataRow("1755")]
    public async Task PermissionModes_RenderExactReadOnlyBitsAndOctal(
        string octal)
    {
        await RunUiAsync(() =>
        {
            UseTestTheme();
            var mode = (UnixFileMode)Convert.ToInt32(octal, 8);
            var entry = FileEntry(
                "/srv/app/readme.md",
                "readme.md",
                unixMode: mode,
                userId: 0,
                groupId: 0);
            var content = FilePropertiesDialog.BuildContent(
                Context(CreateHost(), entry),
                entry);

            var inputs = Inputs(content);
            Assert.AreEqual(1, inputs.Length);
            Assert.IsTrue(inputs.All(input => input.IsReadOnly));
            Assert.AreEqual(
                octal,
                FindInput(
                    content,
                    Strings.Get("SftpFilePermissionOctal")).Text);

            var owner = SftpText.Owner;
            var group = Strings.Get("SftpFilePermissionGroup");
            var others = Strings.Get("SftpFilePermissionOthers");
            AssertMode(
                content,
                $"{owner} R",
                mode,
                UnixFileMode.UserRead);
            AssertMode(
                content,
                $"{owner} W",
                mode,
                UnixFileMode.UserWrite);
            AssertMode(
                content,
                $"{owner} X",
                mode,
                UnixFileMode.UserExecute);
            AssertMode(
                content,
                $"{owner} {Strings.Get("SftpFilePermissionSetUid")}",
                mode,
                UnixFileMode.SetUser);
            AssertMode(
                content,
                $"{group} R",
                mode,
                UnixFileMode.GroupRead);
            AssertMode(
                content,
                $"{group} W",
                mode,
                UnixFileMode.GroupWrite);
            AssertMode(
                content,
                $"{group} X",
                mode,
                UnixFileMode.GroupExecute);
            AssertMode(
                content,
                $"{group} {Strings.Get("SftpFilePermissionSetGid")}",
                mode,
                UnixFileMode.SetGroup);
            AssertMode(
                content,
                $"{others} R",
                mode,
                UnixFileMode.OtherRead);
            AssertMode(
                content,
                $"{others} W",
                mode,
                UnixFileMode.OtherWrite);
            AssertMode(
                content,
                $"{others} X",
                mode,
                UnixFileMode.OtherExecute);
            AssertMode(
                content,
                $"{others} {Strings.Get("SftpFilePermissionSticky")}",
                mode,
                UnixFileMode.StickyBit);
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public async Task PropertyValues_RemainReadOnlyAndUseCompactRows()
    {
        await RunUiAsync(() =>
        {
            UseTestTheme();
            var entry = FileEntry(
                "/srv/app/readme.md",
                "readme.md",
                unixMode:
                    UnixFileMode.UserRead |
                    UnixFileMode.UserWrite |
                    UnixFileMode.GroupRead |
                    UnixFileMode.OtherRead,
                userId: 1000,
                groupId: 1001);
            var content = FilePropertiesDialog.BuildContent(
                Context(CreateHost(), entry),
                entry);

            var text = TextValues(content);
            CollectionAssert.Contains(text, SftpText.Location);
            CollectionAssert.Contains(text, "/srv/app");
            CollectionAssert.Contains(text, SftpText.Size);
            CollectionAssert.Contains(text, "1000");
            CollectionAssert.Contains(text, SftpText.GroupGid);
            CollectionAssert.Contains(text, "1001");

            var inputs = Inputs(content);
            Assert.AreEqual(1, inputs.Length);
            Assert.AreEqual(
                Strings.Get("SftpFilePermissionOctal"),
                AutomationProperties.GetName(inputs[0]));
            Assert.IsTrue(
                inputs.All(input => input.IsReadOnly),
                "Every property value must remain read-only.");

            var checkboxes = Descendants(content)
                .OfType<Arc.Checkbox>()
                .ToArray();
            Assert.AreEqual(12, checkboxes.Length);
            Assert.IsTrue(
                checkboxes.All(checkbox => !checkbox.IsEnabled),
                "Every permission choice must remain read-only.");
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public async Task OwnerAndGroupIds_KeepZeroAndNeverInventNames()
    {
        await RunUiAsync(() =>
        {
            UseTestTheme();
            var zero = FileEntry(
                "/srv/app/readme.md",
                "readme.md",
                userId: 0,
                groupId: 0);
            var zeroContent = FilePropertiesDialog.BuildContent(
                Context(CreateHost(), zero),
                zero);
            var zeroText = TextValues(zeroContent);
            Assert.AreEqual(
                2,
                zeroText.Count(value => value == "0"),
                "Owner and group IDs must both preserve the value 0.");
            Assert.IsFalse(
                zeroText.Any(text =>
                    text.Contains("root", StringComparison.OrdinalIgnoreCase)),
                "The dialog invented an owner name.");

            var missing = FileEntry(
                "/srv/app/readme.md",
                "readme.md");
            var missingContent = FilePropertiesDialog.BuildContent(
                Context(CreateHost(), missing),
                missing);
            Assert.IsFalse(
                TextValues(missingContent).Contains(SftpText.OwnerUid));
            Assert.IsFalse(
                TextValues(missingContent).Contains(SftpText.GroupGid));

            var ownerOnly = FileEntry(
                "/srv/app/readme.md",
                "readme.md",
                userId: 1000);
            var ownerContent = FilePropertiesDialog.BuildContent(
                Context(CreateHost(), ownerOnly),
                ownerOnly);
            Assert.IsTrue(
                TextValues(ownerContent).Contains(SftpText.OwnerUid));
            Assert.IsFalse(
                TextValues(ownerContent).Contains(SftpText.GroupGid));
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public async Task WindowsEntry_ShowsOnlyAvailableMetadata()
    {
        await RunUiAsync(() =>
        {
            UseTestTheme();
            var entry = FileEntry(
                @"C:\Users\operator\readme.txt",
                "readme.txt",
                size: 512,
                permissions: "-rw-r--r--");
            var content = FilePropertiesDialog.BuildContent(
                Context(null, entry),
                entry);

            var inputs = Inputs(content);
            Assert.AreEqual(0, inputs.Length);
            Assert.AreEqual(
                0,
                Descendants(content).OfType<Arc.Checkbox>().Count());

            var text = TextValues(content);
            CollectionAssert.Contains(text, SftpText.Location);
            CollectionAssert.Contains(text, SftpText.Size);
            Assert.IsFalse(text.Contains(SftpText.OwnerUid));
            Assert.IsFalse(text.Contains(SftpText.GroupGid));
            Assert.IsFalse(text.Contains(SftpText.Permissions));
            Assert.IsFalse(
                text.Contains(Strings.Get("SftpFilePermissionOctal")));
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public async Task UnknownUnixMode_DoesNotInventPermissions()
    {
        await RunUiAsync(() =>
        {
            UseTestTheme();
            var entry = FileEntry(
                "/srv/app/readme.md",
                "readme.md",
                permissions: "-rw-r--r--",
                userId: 1000,
                groupId: 1000);
            var content = FilePropertiesDialog.BuildContent(
                Context(CreateHost(), entry),
                entry);
            var text = TextValues(content);

            Assert.AreEqual(0, Inputs(content).Length);
            Assert.AreEqual(
                0,
                Descendants(content).OfType<Arc.Checkbox>().Count());
            Assert.IsFalse(text.Contains(SftpText.Permissions));
            Assert.IsFalse(
                text.Contains(Strings.Get("SftpFilePermissionOctal")));
            Assert.IsFalse(text.Contains("0644"));
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public async Task UiCopy_DoesNotUseMiddleDotOrFullWidthColon()
    {
        await RunUiAsync(() =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("zh-Hans"));
            Palette.Apply(dark: false);
            var entry = FileEntry(
                "/srv/app/readme.md",
                "readme.md",
                unixMode:
                    UnixFileMode.UserRead |
                    UnixFileMode.UserWrite |
                    UnixFileMode.GroupRead |
                    UnixFileMode.OtherRead,
                userId: 1000,
                groupId: 1001);
            var content = FilePropertiesDialog.BuildContent(
                Context(CreateHost(), entry),
                entry);
            var copy = TextValues(content)
                .Append(Strings.Format(
                    "SftpFilePropertiesTitle",
                    entry.Name))
                .Append(Strings.Get("Close"))
                .ToArray();

            foreach (var text in copy)
            {
                Assert.IsFalse(
                    text.Contains('·'),
                    $"UI copy contains a middle dot: {text}");
                Assert.IsFalse(
                    text.Contains('：'),
                    $"UI copy contains a full-width colon: {text}");
            }

            return Task.CompletedTask;
        });
    }

    [DataTestMethod]
    [DataRow(1440, 900, false, "light")]
    [DataRow(1440, 900, true, "dark")]
    [DataRow(900, 600, false, "light")]
    [DataRow(900, 600, true, "dark")]
    public async Task Dialog_RendersWithoutClippingAndCapturesScreenshot(
        int width,
        int height,
        bool dark,
        string theme)
    {
        var screenshotDirectory = GetScreenshotDirectory();
        Directory.CreateDirectory(screenshotDirectory);

        await RunUiAsync(async () =>
        {
            UseCulture("zh-Hans");
            Palette.Apply(dark);
            var entry = FileEntry(
                "/srv/app/releases/quarterly-infrastructure-readme.md",
                "quarterly-infrastructure-readme.md",
                size: 2_048,
                unixMode:
                    UnixFileMode.SetGroup |
                    UnixFileMode.UserRead |
                    UnixFileMode.UserWrite |
                    UnixFileMode.UserExecute |
                    UnixFileMode.GroupRead |
                    UnixFileMode.GroupExecute |
                    UnixFileMode.OtherRead |
                    UnixFileMode.OtherExecute,
                userId: 1000,
                groupId: 1001);
            var context = Context(CreateHost(), entry);
            var background = new Border();
            background.Bind(
                Border.BackgroundProperty,
                new DynamicResourceExtension("Canvas"));
            var window = new Window
            {
                Width = width,
                Height = height,
                Content = background,
            };
            Task? dialogTask = null;
            try
            {
                window.Show();
                await WaitUntilAsync(
                    () =>
                        Math.Abs(window.ClientSize.Width - width) <= 0.5 &&
                        Math.Abs(window.ClientSize.Height - height) <= 0.5,
                    $"The host window did not reach {width}x{height}.");

                dialogTask = FilePropertiesDialog.ShowAsync(
                    window,
                    context,
                    entry);
                var dialog = await WaitForDialogAsync(window);
                await Task.Delay(350);
                Dispatcher.UIThread.RunJobs();

                Assert.AreEqual(
                    Strings.Format(
                        "SftpFilePropertiesTitle",
                        entry.Name),
                    dialog.Title);
                AssertRectInside(
                    GetWindowBounds(dialog, window),
                    new Rect(new Point(0, 0), window.ClientSize),
                    "Properties dialog");

                var inputs = dialog.GetVisualDescendants()
                    .OfType<Arc.Input>()
                    .ToArray();
                Assert.AreEqual(1, inputs.Length);
                Assert.IsTrue(inputs.All(input => input.IsReadOnly));

                var checkboxes = dialog.GetVisualDescendants()
                    .OfType<Arc.Checkbox>()
                    .ToArray();
                Assert.AreEqual(12, checkboxes.Length);
                Assert.IsTrue(checkboxes.All(checkbox =>
                    !checkbox.IsEnabled));

                var close = dialog.GetVisualDescendants()
                    .OfType<Arc.Button>()
                    .Single(button =>
                        button.IsEffectivelyVisible &&
                        Equals(
                            button.Content,
                            Strings.Get("Close")));
                Assert.AreEqual(
                    Arc.ButtonVariant.Primary,
                    close.Variant);
                await DialogLayoutAssertions.WaitForActionsInsideAsync(
                    window,
                    dialog,
                    Strings.Get("Close"));

                var heading = dialog.GetVisualDescendants()
                    .OfType<TextBlock>()
                    .Single(block =>
                        block.IsEffectivelyVisible &&
                        block.Text == entry.Name);
                var permissionRows = new[]
                {
                    SftpText.Owner,
                    Strings.Get("SftpFilePermissionGroup"),
                    Strings.Get("SftpFilePermissionOthers"),
                }.Select(label => dialog.GetVisualDescendants()
                    .OfType<TextBlock>()
                    .First(block =>
                        block.IsEffectivelyVisible &&
                        block.Text == label))
                    .ToArray();
                var permissionTitle = FindVisibleText(
                    dialog,
                    SftpText.Permissions);
                var permissionHeaders = new[] { "R", "W", "X" }
                    .Select(label => FindNamedVisibleText(
                        dialog,
                        $"Permission {label}"))
                    .ToArray();
                var infoRows = new[]
                {
                    (Label: SftpText.Location, Value: context.SourceDirectory!),
                    (
                        Label: SftpText.Size,
                        Value: SftpFileItemViewModel.FormatBytes(entry.Size)),
                    (Label: SftpText.OwnerUid, Value: "1000"),
                    (Label: SftpText.GroupGid, Value: "1001"),
                }.Select(row => (
                    Label: FindVisibleText(dialog, row.Label),
                    Value: FindVisibleText(dialog, row.Value)))
                    .ToArray();

                var controls = inputs
                    .Cast<Control>()
                    .Concat(checkboxes)
                    .Append(close)
                    .Append(heading)
                    .Concat(permissionRows)
                    .Append(permissionTitle)
                    .Concat(permissionHeaders)
                    .Concat(infoRows.SelectMany(row =>
                        new Control[] { row.Label, row.Value }))
                    .ToArray();
                AssertControlsFit(dialog, window, controls);
                AssertHorizontalRows(window, infoRows);
                AssertPermissionHeaders(
                    window,
                    checkboxes,
                    permissionHeaders);
                AssertNoScrolling(dialog);

                CaptureScreenshot(
                    window,
                    screenshotDirectory,
                    $"properties-{width}x{height}-{theme}.png",
                    width,
                    height);

                window.KeyPress(
                    Key.Escape,
                    RawInputModifiers.None,
                    PhysicalKey.Escape,
                    string.Empty);
                window.KeyRelease(
                    Key.Escape,
                    RawInputModifiers.None,
                    PhysicalKey.Escape,
                    string.Empty);
                await WaitUntilAsync(
                    () => FindVisibleDialog(window) is null,
                    "The properties dialog did not close with Escape.");
                await dialogTask.WaitAsync(TimeSpan.FromSeconds(5));
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
                if (dialogTask is { IsCompleted: false })
                {
                    await Task.WhenAny(
                        dialogTask,
                        Task.Delay(TimeSpan.FromSeconds(1)));
                }

                Palette.Apply(dark: false);
                Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
            }
        });
    }

    [TestMethod]
    public async Task EditablePermissions_ShowCloseUntilEditedThenCancelApply()
    {
        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var remote = new UiSftpDirectorySession
            {
                WorkingDirectory = "/srv/app",
            };
            remote.SetEntries(
                "/srv/app",
                FileEntry(
                    "/srv/app/readme.md",
                    "readme.md",
                    unixMode: Mode("0644"),
                    userId: 1000,
                    groupId: 1001));
            var pane = await OpenPermissionPaneAsync(remote, "/srv/app");
            var root = new Grid();
            var activation = new ViewActivationTracker(root);
            var window = new Window
            {
                Width = 900,
                Height = 600,
                Content = root,
            };
            Task? dialogTask = null;
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                var context = pane.CaptureFileOperationContext();
                dialogTask = FilePropertiesDialog.ShowAsync(
                    window,
                    pane,
                    context,
                    activation.Capture(),
                    context.Items[0]);
                var dialog = await WaitForDialogAsync(window);
                Dispatcher.UIThread.RunJobs();

                var checkboxes = dialog.GetVisualDescendants()
                    .OfType<Arc.Checkbox>()
                    .ToArray();
                Assert.AreEqual(12, checkboxes.Length);
                Assert.IsTrue(checkboxes.All(checkbox =>
                    checkbox.IsEnabled));
                var octal = FindVisualInput(
                    dialog,
                    Strings.Get("SftpFilePermissionOctal"));
                Assert.IsFalse(octal.IsReadOnly);
                Assert.IsNotNull(FindVisibleButton(
                    dialog,
                    Strings.Get("Close")));
                Assert.IsNull(FindVisibleButton(
                    dialog,
                    Strings.Get("Cancel")));
                Assert.IsNull(FindVisibleButton(
                    dialog,
                    Strings.Get("SftpFilePermissionApply")));
                await DialogLayoutAssertions.WaitForActionsInsideAsync(
                    window,
                    dialog,
                    Strings.Get("Close"));

                var ownerExecute = FindVisualCheckbox(
                    dialog,
                    $"{SftpText.Owner} X");
                ownerExecute.IsChecked = true;

                await WaitUntilAsync(
                    () =>
                    {
                        Dispatcher.UIThread.RunJobs();
                        return FindVisibleButton(
                                dialog,
                                Strings.Get("Cancel")) is not null &&
                            FindVisibleButton(
                                dialog,
                                Strings.Get("SftpFilePermissionApply"))
                                is not null;
                    },
                    "Cancel and Apply did not appear after editing.");
                await DialogLayoutAssertions.WaitForActionsInsideAsync(
                    window,
                    dialog,
                    Strings.Get("Cancel"),
                    Strings.Get("SftpFilePermissionApply"));
                Assert.AreEqual("0744", octal.Text);

                window.KeyPress(
                    Key.Escape,
                    RawInputModifiers.None,
                    PhysicalKey.Escape,
                    string.Empty);
                window.KeyRelease(
                    Key.Escape,
                    RawInputModifiers.None,
                    PhysicalKey.Escape,
                    string.Empty);
                await WaitUntilAsync(
                    () => FindVisibleDialog(window) is null,
                    "The editable properties dialog did not close.");
                await dialogTask.WaitAsync(TimeSpan.FromSeconds(5));
                var actual = await remote.GetEntryAsync(
                    "/srv/app/readme.md",
                    CancellationToken.None);
                Assert.AreEqual(Mode("0644"), actual?.UnixMode);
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

    [TestMethod]
    public async Task EditablePermissions_ApplyClosesAfterServerReadback()
    {
        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var remote = new UiSftpDirectorySession
            {
                WorkingDirectory = "/srv/app",
            };
            remote.SetEntries(
                "/srv/app",
                FileEntry(
                    "/srv/app/readme.md",
                    "readme.md",
                    unixMode: Mode("0644"),
                    userId: 1000,
                    groupId: 1001));
            var pane = await OpenPermissionPaneAsync(remote, "/srv/app");
            var root = new Grid();
            var activation = new ViewActivationTracker(root);
            var window = new Window
            {
                Width = 900,
                Height = 600,
                Content = root,
            };
            Task? dialogTask = null;
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                var context = pane.CaptureFileOperationContext();
                dialogTask = FilePropertiesDialog.ShowAsync(
                    window,
                    pane,
                    context,
                    activation.Capture(),
                    context.Items[0]);
                var dialog = await WaitForDialogAsync(window);
                FindVisualCheckbox(
                    dialog,
                    $"{SftpText.Owner} X").IsChecked = true;
                var apply = await WaitForVisibleButtonAsync(
                    window,
                    dialog,
                    Strings.Get("SftpFilePermissionApply"));
                await DialogLayoutAssertions.WaitForActionsInsideAsync(
                    window,
                    dialog,
                    Strings.Get("Cancel"),
                    Strings.Get("SftpFilePermissionApply"));

                await ClickAsync(window, apply);
                await WaitUntilAsync(
                    () => FindVisibleDialog(window) is null,
                    "A successful permission change did not close.");
                await dialogTask.WaitAsync(TimeSpan.FromSeconds(5));

                var actual = await remote.GetEntryAsync(
                    "/srv/app/readme.md",
                    CancellationToken.None);
                Assert.AreEqual(Mode("0744"), actual?.UnixMode);
                Assert.AreEqual("/srv/app", pane.CurrentPath);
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

    [TestMethod]
    public async Task EditablePermissions_CancelWhileWritePendingDoesNotCommit()
    {
        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var remote = new UiSftpDirectorySession
            {
                WorkingDirectory = "/srv/app",
            };
            remote.SetEntries(
                "/srv/app",
                FileEntry(
                    "/srv/app/readme.md",
                    "readme.md",
                    unixMode: Mode("0644"),
                    userId: 1000,
                    groupId: 1001));
            var writeStarted = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var writeGate = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            remote.PermissionWriteStarted = writeStarted;
            remote.PermissionWriteGate = writeGate;
            var pane = await OpenPermissionPaneAsync(remote, "/srv/app");
            var root = new Grid();
            var activation = new ViewActivationTracker(root);
            var window = new Window
            {
                Width = 900,
                Height = 600,
                Content = root,
            };
            Task? dialogTask = null;
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                var context = pane.CaptureFileOperationContext();
                dialogTask = FilePropertiesDialog.ShowAsync(
                    window,
                    pane,
                    context,
                    activation.Capture(),
                    context.Items[0]);
                var dialog = await WaitForDialogAsync(window);
                FindVisualCheckbox(
                    dialog,
                    $"{SftpText.Owner} X").IsChecked = true;
                var apply = await WaitForVisibleButtonAsync(
                    window,
                    dialog,
                    Strings.Get("SftpFilePermissionApply"));

                await ClickAsync(window, apply);
                await writeStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                var cancel = await WaitForVisibleButtonAsync(
                    window,
                    dialog,
                    Strings.Get("Cancel"));
                await ClickAsync(window, cancel);
                writeGate.SetResult();

                await WaitUntilAsync(
                    () => FindVisibleDialog(window) is null,
                    "The canceled permission write did not close.");
                await dialogTask.WaitAsync(TimeSpan.FromSeconds(5));
                var actual = await remote.GetEntryAsync(
                    "/srv/app/readme.md",
                    CancellationToken.None);
                Assert.AreEqual(Mode("0644"), actual?.UnixMode);
            }
            finally
            {
                remote.PermissionWriteGate?.TrySetResult();
                window.Close();
                await pane.DisposeAsync();
                activation.Dispose();
                Dispatcher.UIThread.RunJobs();
                if (dialogTask is { IsCompleted: false })
                {
                    await Task.WhenAny(
                        dialogTask,
                        Task.Delay(TimeSpan.FromSeconds(1)));
                }
            }
        });
    }

    [TestMethod]
    public async Task EditablePermissions_InvalidatedResultClosesDialog()
    {
        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var remote = new UiSftpDirectorySession
            {
                WorkingDirectory = "/srv/app",
            };
            remote.SetEntries(
                "/srv/app",
                FileEntry(
                    "/srv/app/readme.md",
                    "readme.md",
                    unixMode: Mode("0644"),
                    userId: 1000,
                    groupId: 1001));
            var writeStarted = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var writeGate = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            remote.PermissionWriteStarted = writeStarted;
            remote.PermissionWriteGate = writeGate;
            var pane = await OpenPermissionPaneAsync(remote, "/srv/app");
            var root = new Grid();
            var activation = new ViewActivationTracker(root);
            var window = new Window
            {
                Width = 900,
                Height = 600,
                Content = root,
            };
            Task? dialogTask = null;
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                var context = pane.CaptureFileOperationContext();
                dialogTask = FilePropertiesDialog.ShowAsync(
                    window,
                    pane,
                    context,
                    activation.Capture(),
                    context.Items[0]);
                var dialog = await WaitForDialogAsync(window);
                FindVisualCheckbox(
                    dialog,
                    $"{SftpText.Owner} X").IsChecked = true;
                var apply = await WaitForVisibleButtonAsync(
                    window,
                    dialog,
                    Strings.Get("SftpFilePermissionApply"));

                await ClickAsync(window, apply);
                await writeStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                activation.Invalidate();
                writeGate.SetResult();

                await WaitUntilAsync(
                    () => FindVisibleDialog(window) is null,
                    "An invalidated permission result kept the dialog open.");
                await dialogTask.WaitAsync(TimeSpan.FromSeconds(5));
                var actual = await remote.GetEntryAsync(
                    "/srv/app/readme.md",
                    CancellationToken.None);
                Assert.AreEqual(Mode("0744"), actual?.UnixMode);
            }
            finally
            {
                remote.PermissionWriteGate?.TrySetResult();
                window.Close();
                await pane.DisposeAsync();
                activation.Dispose();
                Dispatcher.UIThread.RunJobs();
                if (dialogTask is { IsCompleted: false })
                {
                    await Task.WhenAny(
                        dialogTask,
                        Task.Delay(TimeSpan.FromSeconds(1)));
                }
            }
        });
    }

    [TestMethod]
    public async Task EditablePermissions_ConflictStaysExplicitWithoutRebaseline()
    {
        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var remote = new UiSftpDirectorySession
            {
                WorkingDirectory = "/srv/app",
            };
            remote.SetEntries(
                "/srv/app",
                FileEntry(
                    "/srv/app/readme.md",
                    "readme.md",
                    unixMode: Mode("0644"),
                    userId: 1000,
                    groupId: 1001));
            var pane = await OpenPermissionPaneAsync(remote, "/srv/app");
            var root = new Grid();
            var activation = new ViewActivationTracker(root);
            var window = new Window
            {
                Width = 900,
                Height = 600,
                Content = root,
            };
            Task? dialogTask = null;
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                var context = pane.CaptureFileOperationContext();
                dialogTask = FilePropertiesDialog.ShowAsync(
                    window,
                    pane,
                    context,
                    activation.Capture(),
                    context.Items[0]);
                var dialog = await WaitForDialogAsync(window);
                remote.SetEntries(
                    "/srv/app",
                    context.Items[0] with
                    {
                        UnixMode = Mode("0600"),
                    });
                FindVisualCheckbox(
                    dialog,
                    $"{SftpText.Owner} X").IsChecked = true;
                var apply = await WaitForVisibleButtonAsync(
                    window,
                    dialog,
                    Strings.Get("SftpFilePermissionApply"));

                var listings = remote.ListCallCount("/srv/app");
                await ClickAsync(window, apply);
                await WaitUntilAsync(
                    () =>
                    {
                        Dispatcher.UIThread.RunJobs();
                        return dialog.GetVisualDescendants()
                            .OfType<TextBlock>()
                            .Any(block =>
                                block.IsEffectivelyVisible &&
                                block.Text?.Contains(
                                    Strings.Get(
                                        "SftpFileOperationConflict"),
                                    StringComparison.Ordinal) == true);
                    },
                    "The permission conflict was not shown.");

                Assert.IsNotNull(FindVisibleDialog(window));
                Assert.IsNotNull(FindVisibleButton(
                    dialog,
                    Strings.Get("Close")));
                Assert.IsNull(FindVisibleButton(
                    dialog,
                    Strings.Get("Cancel")));
                Assert.IsNull(FindVisibleButton(
                    dialog,
                    Strings.Get("SftpFilePermissionApply")));
                AssertPermissionInputLocked(dialog);
                Assert.IsTrue(FindVisualCheckbox(
                    dialog,
                    $"{SftpText.Owner} X").IsChecked == true);
                Assert.AreEqual(
                    "0744",
                    FindVisualInput(
                        dialog,
                        Strings.Get("SftpFilePermissionOctal")).Text);
                Assert.AreEqual(
                    listings,
                    remote.ListCallCount("/srv/app"));
                var actual = await remote.GetEntryAsync(
                    "/srv/app/readme.md",
                    CancellationToken.None);
                Assert.AreEqual(Mode("0600"), actual?.UnixMode);
            }
            finally
            {
                window.Close();
                await pane.DisposeAsync();
                activation.Dispose();
                Dispatcher.UIThread.RunJobs();
                if (dialogTask is { IsCompleted: false })
                {
                    await Task.WhenAny(
                        dialogTask,
                        Task.Delay(TimeSpan.FromSeconds(1)));
                }
            }
        });
    }

    [TestMethod]
    public async Task EditablePermissions_UnconfirmedShowsNeedsReview()
    {
        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var remote = new UiSftpDirectorySession
            {
                WorkingDirectory = "/srv/app",
            };
            remote.SetEntries(
                "/srv/app",
                FileEntry(
                    "/srv/app/readme.md",
                    "readme.md",
                    unixMode: Mode("0644"),
                    userId: 1000,
                    groupId: 1001));
            remote.PermissionExceptionAfterApply =
                new IOException("The connection was lost.");
            var pane = await OpenPermissionPaneAsync(remote, "/srv/app");
            var root = new Grid();
            var activation = new ViewActivationTracker(root);
            var window = new Window
            {
                Width = 900,
                Height = 600,
                Content = root,
            };
            Task? dialogTask = null;
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                var context = pane.CaptureFileOperationContext();
                dialogTask = FilePropertiesDialog.ShowAsync(
                    window,
                    pane,
                    context,
                    activation.Capture(),
                    context.Items[0]);
                var dialog = await WaitForDialogAsync(window);
                FindVisualCheckbox(
                    dialog,
                    $"{SftpText.Owner} X").IsChecked = true;
                var apply = await WaitForVisibleButtonAsync(
                    window,
                    dialog,
                    Strings.Get("SftpFilePermissionApply"));

                await ClickAsync(window, apply);
                await WaitUntilAsync(
                    () =>
                    {
                        Dispatcher.UIThread.RunJobs();
                        return dialog.GetVisualDescendants()
                            .OfType<TextBlock>()
                            .Any(block =>
                                block.IsEffectivelyVisible &&
                                block.Text?.Contains(
                                    Strings.Get("TransferNeedsReview"),
                                    StringComparison.Ordinal) == true);
                    },
                    "The unconfirmed permission result was not shown.");

                Assert.IsNotNull(FindVisibleDialog(window));
                Assert.IsNotNull(FindVisibleButton(
                    dialog,
                    Strings.Get("Close")));
                Assert.IsNull(FindVisibleButton(
                    dialog,
                    Strings.Get("SftpFilePermissionApply")));
                Assert.IsNull(FindVisibleButton(
                    dialog,
                    Strings.Get("Cancel")));
                await DialogLayoutAssertions.WaitForActionsInsideAsync(
                    window,
                    dialog,
                    Strings.Get("Close"));
                AssertPermissionInputLocked(dialog);
                var actual = await remote.GetEntryAsync(
                    "/srv/app/readme.md",
                    CancellationToken.None);
                Assert.AreEqual(Mode("0744"), actual?.UnixMode);
            }
            finally
            {
                window.Close();
                await pane.DisposeAsync();
                activation.Dispose();
                Dispatcher.UIThread.RunJobs();
                if (dialogTask is { IsCompleted: false })
                {
                    await Task.WhenAny(
                        dialogTask,
                        Task.Delay(TimeSpan.FromSeconds(1)));
                }
            }
        });
    }

    [TestMethod]
    public async Task EditablePermissions_RefreshFailureStaysExplicit()
    {
        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var remote = new UiSftpDirectorySession
            {
                WorkingDirectory = "/srv/app",
            };
            remote.SetEntries(
                "/srv/app",
                FileEntry(
                    "/srv/app/readme.md",
                    "readme.md",
                    unixMode: Mode("0644"),
                    userId: 1000,
                    groupId: 1001));
            var pane = await OpenPermissionPaneAsync(remote, "/srv/app");
            var root = new Grid();
            var activation = new ViewActivationTracker(root);
            var window = new Window
            {
                Width = 900,
                Height = 600,
                Content = root,
            };
            Task? dialogTask = null;
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                var context = pane.CaptureFileOperationContext();
                dialogTask = FilePropertiesDialog.ShowAsync(
                    window,
                    pane,
                    context,
                    activation.Capture(),
                    context.Items[0]);
                var dialog = await WaitForDialogAsync(window);
                remote.Fail(
                    "/srv/app",
                    new IOException("The listing failed."));
                FindVisualCheckbox(
                    dialog,
                    $"{SftpText.Owner} X").IsChecked = true;
                var apply = await WaitForVisibleButtonAsync(
                    window,
                    dialog,
                    Strings.Get("SftpFilePermissionApply"));

                await ClickAsync(window, apply);
                await WaitUntilAsync(
                    () =>
                    {
                        Dispatcher.UIThread.RunJobs();
                        return dialog.GetVisualDescendants()
                            .OfType<TextBlock>()
                            .Any(block =>
                                block.IsEffectivelyVisible &&
                                block.Text == Strings.Get(
                                    "SftpFileOperationRefreshFailed"));
                    },
                    "The refresh failure was not shown in the dialog.");

                Assert.IsNotNull(FindVisibleDialog(window));
                Assert.IsNotNull(FindVisibleButton(
                    dialog,
                    Strings.Get("Close")));
                Assert.IsNull(FindVisibleButton(
                    dialog,
                    Strings.Get("SftpFilePermissionApply")));
                Assert.IsNull(FindVisibleButton(
                    dialog,
                    Strings.Get("Cancel")));
                AssertPermissionInputLocked(dialog);
                var actual = await remote.GetEntryAsync(
                    "/srv/app/readme.md",
                    CancellationToken.None);
                Assert.AreEqual(Mode("0744"), actual?.UnixMode);
            }
            finally
            {
                window.Close();
                await pane.DisposeAsync();
                activation.Dispose();
                Dispatcher.UIThread.RunJobs();
                if (dialogTask is { IsCompleted: false })
                {
                    await Task.WhenAny(
                        dialogTask,
                        Task.Delay(TimeSpan.FromSeconds(1)));
                }
            }
        });
    }

    [TestMethod]
    public async Task EditablePermissions_OwnerCloseDuringWriteDoesNotThrowLate()
    {
        await RunUiAsync(async () =>
        {
            UseTestTheme();
            var remote = new UiSftpDirectorySession
            {
                WorkingDirectory = "/srv/app",
            };
            remote.SetEntries(
                "/srv/app",
                FileEntry(
                    "/srv/app/readme.md",
                    "readme.md",
                    unixMode: Mode("0644"),
                    userId: 1000,
                    groupId: 1001));
            var writeStarted = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var writeGate = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var cancellationRequested = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var committed = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            remote.PermissionWriteStarted = writeStarted;
            remote.PermissionWriteGate = writeGate;
            remote.PermissionCancellationRequested = cancellationRequested;
            remote.PermissionCommitted = committed;
            var pane = await OpenPermissionPaneAsync(remote, "/srv/app");
            var root = new Grid();
            var activation = new ViewActivationTracker(root);
            var window = new Window
            {
                Width = 900,
                Height = 600,
                Content = root,
            };
            var unhandled = new List<Exception>();
            DispatcherUnhandledExceptionEventHandler handler =
                (_, args) =>
                {
                    unhandled.Add(args.Exception);
                    args.Handled = true;
                };
            Dispatcher.UIThread.UnhandledException += handler;
            Task? dialogTask = null;
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                var context = pane.CaptureFileOperationContext();
                dialogTask = FilePropertiesDialog.ShowAsync(
                    window,
                    pane,
                    context,
                    activation.Capture(),
                    context.Items[0]);
                var dialog = await WaitForDialogAsync(window);
                FindVisualCheckbox(
                    dialog,
                    $"{SftpText.Owner} X").IsChecked = true;
                var apply = await WaitForVisibleButtonAsync(
                    window,
                    dialog,
                    Strings.Get("SftpFilePermissionApply"));

                await ClickAsync(window, apply);
                await writeStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.AreEqual(1, remote.PermissionWriteCount);
                var inFlightActions = dialog.Actions;
                Assert.IsNotNull(inFlightActions);
                window.Close();
                Dispatcher.UIThread.RunJobs();

                Assert.IsTrue(
                    dialogTask.IsCompleted,
                    "Closing the owner did not complete the dialog.");
                await dialogTask.WaitAsync(TimeSpan.FromSeconds(5));
                await cancellationRequested.Task.WaitAsync(
                    TimeSpan.FromSeconds(5));

                writeGate.SetResult();
                await WaitUntilAsync(
                    () =>
                    {
                        Dispatcher.UIThread.RunJobs();
                        return !ReferenceEquals(
                            inFlightActions,
                            dialog.Actions);
                    },
                    "The in-flight dialog actions were not rebuilt.");

                Assert.AreEqual(1, remote.PermissionWriteCount);
                Assert.IsFalse(committed.Task.IsCompleted);
                var actual = await remote.GetEntryAsync(
                    "/srv/app/readme.md",
                    CancellationToken.None);
                Assert.AreEqual(Mode("0644"), actual?.UnixMode);
                Assert.AreEqual(
                    0,
                    unhandled.Count,
                    unhandled.FirstOrDefault()?.ToString());
            }
            finally
            {
                writeGate.TrySetResult();
                Dispatcher.UIThread.UnhandledException -= handler;
                if (window.IsVisible)
                {
                    window.Close();
                }

                await pane.DisposeAsync();
                activation.Dispose();
                Dispatcher.UIThread.RunJobs();
                if (dialogTask is { IsCompleted: false })
                {
                    await Task.WhenAny(
                        dialogTask,
                        Task.Delay(TimeSpan.FromSeconds(1)));
                }
            }
        });
    }

    private static Arc.Checkbox FindVisualCheckbox(
        Control root,
        string name)
    {
        return root.GetVisualDescendants()
            .OfType<Arc.Checkbox>()
            .Single(checkbox =>
                string.Equals(
                    AutomationProperties.GetName(checkbox),
                    name,
                    StringComparison.Ordinal));
    }

    private static Arc.Input FindVisualInput(
        Control root,
        string name)
    {
        return root.GetVisualDescendants()
            .OfType<Arc.Input>()
            .Single(input =>
                string.Equals(
                    AutomationProperties.GetName(input),
                    name,
                    StringComparison.Ordinal));
    }

    private static void AssertPermissionInputLocked(Control dialog)
    {
        Dispatcher.UIThread.RunJobs();
        var checkboxes = dialog.GetVisualDescendants()
            .OfType<Arc.Checkbox>()
            .ToArray();
        Assert.AreEqual(12, checkboxes.Length);
        Assert.IsTrue(checkboxes.All(checkbox =>
            !checkbox.IsEnabled));
        Assert.IsTrue(FindVisualInput(
            dialog,
            Strings.Get("SftpFilePermissionOctal")).IsReadOnly);
    }

    private static Arc.Button? FindVisibleButton(
        Control root,
        string content)
    {
        return root.GetVisualDescendants()
            .OfType<Arc.Button>()
            .SingleOrDefault(button =>
                button.IsEffectivelyVisible &&
                Equals(button.Content, content));
    }

    private static async Task<Arc.Button> WaitForVisibleButtonAsync(
        Window window,
        Control root,
        string content)
    {
        Arc.Button? button = null;
        await WaitUntilAsync(
            () =>
            {
                Dispatcher.UIThread.RunJobs();
                button = FindVisibleButton(root, content);
                return button is { IsEnabled: true } &&
                    TryGetHittableButtonPoint(
                        window,
                        button,
                        out _);
            },
            $"The visible button '{content}' did not become enabled.");
        return button!;
    }

    private static async Task ClickAsync(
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
            TryGetHittableButtonPoint(
                window,
                button,
                out var point),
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

    private static async Task<SftpPaneViewModel> OpenPermissionPaneAsync(
        UiSftpDirectorySession remote,
        string path)
    {
        var factory = new UiSftpConnectionFactory();
        factory.EnqueueSession(remote);
        var pane = new SftpPaneViewModel(
            factory,
            (Action<string, string?>)((_, _) => { }),
            new SftpFileOperations(new FileCopier()));
        await pane.OpenHostAsync(CreateHost());
        await WaitUntilAsync(
            () => pane.IsReady,
            "The fake permission pane did not become ready.");
        Assert.AreEqual(path, pane.CurrentPath);
        pane.SelectFileForContextMenu(
            pane.VisibleFiles.Single(file => file.Name == "readme.md"));
        return pane;
    }

    private static void AssertMode(
        Control root,
        string name,
        UnixFileMode mode,
        UnixFileMode flag)
    {
        var checkbox = Descendants(root)
            .OfType<Arc.Checkbox>()
            .Single(item => string.Equals(
                AutomationProperties.GetName(item),
                name,
                StringComparison.Ordinal));
        Assert.IsFalse(checkbox.IsEnabled);
        Assert.AreEqual<bool?>(mode.HasFlag(flag), checkbox.IsChecked);
    }

    private static Arc.Input FindInput(Control root, string label)
    {
        return Inputs(root)
            .Single(input => string.Equals(
                AutomationProperties.GetName(input),
                label,
                StringComparison.Ordinal));
    }

    private static Arc.Input[] Inputs(Control root)
    {
        return Descendants(root)
            .OfType<Arc.Input>()
            .ToArray();
    }

    private static string[] TextValues(Control root)
    {
        return Descendants(root)
            .SelectMany(control => control switch
            {
                TextBlock block =>
                    new[] { block.Text ?? string.Empty },
                Arc.Input input =>
                    new[]
                    {
                        input.Label ?? string.Empty,
                        input.Text ?? string.Empty,
                    },
                _ => Array.Empty<string>(),
            })
            .Where(text => text.Length > 0)
            .ToArray();
    }

    private static IEnumerable<Control> Descendants(Control root)
    {
        yield return root;
        if (root is Panel panel)
        {
            foreach (var child in panel.Children)
            {
                foreach (var descendant in Descendants(child))
                {
                    yield return descendant;
                }
            }
        }
    }

    private static FileOperationContext Context(
        HostProfile? host,
        params FileEntry[] items)
    {
        var style = items.Length > 0 &&
                    items[0].Path.Contains('\\')
            ? FilePathStyle.Windows
            : FilePathStyle.Posix;
        return new FileOperationContext(
            Guid.NewGuid(),
            host,
            RemoteGeneration: 1,
            NavigationRevision: 1,
            SourceDirectory: items.Length == 0
                ? "/srv/app"
                : SftpPathRules.GetParent(
                    items[0].Path,
                    style) ?? "/srv/app",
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
        string name,
        long size = 2_048,
        string? permissions = null,
        int? userId = null,
        int? groupId = null,
        UnixFileMode? unixMode = null)
    {
        return new FileEntry(
            path,
            name,
            FileEntryKind.File,
            size,
            DateTimeOffset.UnixEpoch,
            permissions,
            userId,
            groupId,
            unixMode);
    }

    private static UnixFileMode Mode(string octal) =>
        (UnixFileMode)Convert.ToInt32(octal, 8);

    private static async Task<Arc.DialogSurface> WaitForDialogAsync(
        Window window)
    {
        Arc.DialogSurface? dialog = null;
        await WaitUntilAsync(
            () =>
            {
                Dispatcher.UIThread.RunJobs();
                dialog = FindVisibleDialog(window);
                return dialog is not null;
            },
            "The native Arc properties dialog did not open.");
        return dialog!;
    }

    private static Arc.DialogSurface? FindVisibleDialog(Window window)
    {
        return window.GetVisualDescendants()
            .OfType<Arc.DialogSurface>()
            .SingleOrDefault(surface => surface.IsEffectivelyVisible);
    }

    private static void AssertControlsFit(
        Arc.DialogSurface dialog,
        Window window,
        IReadOnlyList<Control> controls)
    {
        var dialogBounds = GetWindowBounds(dialog, window);
        foreach (var control in controls)
        {
            var label = control switch
            {
                Arc.Input input =>
                    AutomationProperties.GetName(input) ??
                    input.Label ??
                    "property input",
                Arc.Checkbox checkbox =>
                    AutomationProperties.GetName(checkbox) ??
                    "permission choice",
                TextBlock block => block.Text ?? "label",
                _ => control.GetType().Name,
            };
            Assert.IsTrue(
                control.IsEffectivelyVisible,
                $"{label} is not visible.");
            Assert.IsTrue(
                control.Bounds.Width > 0.5 &&
                control.Bounds.Height > 0.5,
                $"{label} has no rendered size.");
            var bounds = GetWindowBounds(control, window);
                AssertRectInside(
                bounds,
                dialogBounds,
                label);
            AssertNotClipped(control, window, label);
        }
    }

    private static void AssertNotClipped(
        Control control,
        Window window,
        string label)
    {
        var bounds = GetWindowBounds(control, window);
        foreach (var ancestor in control.GetVisualAncestors()
                     .OfType<Control>()
                     .TakeWhile(ancestor =>
                         !ReferenceEquals(ancestor, window)))
        {
            if (!ancestor.ClipToBounds)
            {
                continue;
            }

            AssertRectInside(
                bounds,
                GetWindowBounds(ancestor, window),
                $"{label} clipped by {ancestor.GetType().Name}");
        }
    }

    private static void AssertNoScrolling(Control root)
    {
        foreach (var scroller in root.GetVisualDescendants()
                     .OfType<ScrollViewer>()
                     .Where(scroller => scroller.IsEffectivelyVisible))
        {
            Assert.IsTrue(
                scroller.Extent.Height <= scroller.Viewport.Height + 0.5,
                $"Properties content needs vertical scrolling. " +
                $"Extent {scroller.Extent.Height}, " +
                $"viewport {scroller.Viewport.Height}.");
            Assert.IsTrue(
                scroller.Extent.Width <= scroller.Viewport.Width + 0.5,
                $"Properties content needs horizontal scrolling. " +
                $"Extent {scroller.Extent.Width}, " +
                $"viewport {scroller.Viewport.Width}.");
        }
    }

    private static void AssertHorizontalRows(
        Window window,
        IReadOnlyList<(TextBlock Label, TextBlock Value)> rows)
    {
        var labelLeft = GetWindowBounds(rows[0].Label, window).Left;
        for (var index = 0; index < rows.Count; index++)
        {
            var labelBounds = GetWindowBounds(rows[index].Label, window);
            var valueBounds = GetWindowBounds(rows[index].Value, window);
            Assert.IsTrue(
                Math.Abs(labelLeft - labelBounds.Left) <= 0.5,
                "Field labels must share one vertical axis.");
            Assert.IsTrue(
                Math.Abs(
                    labelBounds.Center.Y -
                    valueBounds.Center.Y) <= 0.5,
                $"{rows[index].Label.Text} should align with its value.");
            Assert.IsTrue(
                valueBounds.Left >= labelBounds.Right - 0.5,
                $"{rows[index].Label.Text} value should be to the right.");

            if (index == 2)
            {
                var nextLabel = GetWindowBounds(
                    rows[index + 1].Label,
                    window);
                Assert.IsTrue(
                    labelBounds.Bottom <= nextLabel.Top + 0.5,
                    "Owner and group rows must stack vertically.");
            }
        }
    }

    private static void AssertPermissionHeaders(
        Window window,
        IReadOnlyList<Arc.Checkbox> checkboxes,
        IReadOnlyList<TextBlock> headers)
    {
        var labels = new[] { "R", "W", "X" };
        var previousLeft = double.MinValue;
        for (var index = 0; index < labels.Length; index++)
        {
            Assert.AreEqual(labels[index], headers[index].Text);
            var checkbox = checkboxes.Single(item =>
                string.Equals(
                    AutomationProperties.GetName(item),
                    $"{SftpText.Owner} {labels[index]}",
                    StringComparison.Ordinal));
            var headerBounds = GetWindowBounds(headers[index], window);
            var checkboxBounds = GetWindowBounds(checkbox, window);
            Assert.IsTrue(
                Math.Abs(headerBounds.Left - checkboxBounds.Left) <= 0.5,
                $"{labels[index]} header should be in its checkbox column.");
            Assert.IsTrue(
                headerBounds.Left > previousLeft,
                "R, W and X headers must follow their column order.");
            Assert.IsTrue(
                headerBounds.Bottom <= checkboxBounds.Top + 0.5,
                $"{labels[index]} header should be above the permission row.");
            previousLeft = headerBounds.Left;
        }
    }

    private static TextBlock FindVisibleText(
        Control root,
        string text)
    {
        return root.GetVisualDescendants()
            .OfType<TextBlock>()
            .Single(block =>
                block.IsEffectivelyVisible &&
                string.Equals(block.Text, text, StringComparison.Ordinal));
    }

    private static TextBlock FindNamedVisibleText(
        Control root,
        string name)
    {
        return root.GetVisualDescendants()
            .OfType<TextBlock>()
            .Single(block =>
                block.IsEffectivelyVisible &&
                string.Equals(
                    AutomationProperties.GetName(block),
                    name,
                    StringComparison.Ordinal));
    }

    private static Rect GetWindowBounds(Control control, Window window)
    {
        var origin = control.TranslatePoint(new Point(0, 0), window);
        Assert.IsNotNull(
            origin,
            $"{control.GetType().Name} is not attached to the window.");
        return new Rect(origin.Value, control.Bounds.Size);
    }

    private static void AssertRectInside(
        Rect inner,
        Rect outer,
        string label)
    {
        const double tolerance = 0.5;
        Assert.IsTrue(
            inner.Left >= outer.Left - tolerance &&
            inner.Top >= outer.Top - tolerance &&
            inner.Right <= outer.Right + tolerance &&
            inner.Bottom <= outer.Bottom + tolerance,
            $"{label} bounds {inner} exceed {outer}.");
    }

    private static void CaptureScreenshot(
        Window window,
        string directory,
        string fileName,
        int expectedWidth,
        int expectedHeight)
    {
        Dispatcher.UIThread.RunJobs();
        using var frame = window.CaptureRenderedFrame()
            ?? throw new AssertFailedException(
                $"No rendered frame was captured for {fileName}.");
        Assert.AreEqual(
            expectedWidth,
            frame.PixelSize.Width,
            $"{fileName} width");
        Assert.AreEqual(
            expectedHeight,
            frame.PixelSize.Height,
            $"{fileName} height");

        var path = Path.Combine(directory, fileName);
        frame.Save(path);
        Assert.IsTrue(
            new FileInfo(path).Length > 1_024,
            $"{fileName} should contain rendered content.");
    }

    private static string GetScreenshotDirectory() =>
        Path.Combine(
            FindRepositoryRoot(),
            "artifacts",
            "verify",
            "r07-properties-ui");

    private static string FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory);
             directory is not null;
             directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(
                    directory.FullName,
                    "NestDeck.slnx")))
            {
                return directory.FullName;
            }
        }

        throw new DirectoryNotFoundException(
            "Could not locate the repository root.");
    }

    private static void UseTestTheme()
    {
        Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
        Palette.Apply(dark: false);
    }

    private static void UseCulture(string cultureName)
    {
        Strings.UseCulture(CultureInfo.GetCultureInfo(cultureName));
        Palette.Apply(dark: false);
    }

    private static async Task RunUiAsync(Func<Task> action)
    {
        await UiTestRunner.RunAsync(action);
    }

    private static async Task WaitUntilAsync(
        Func<bool> condition,
        string failureMessage)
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
}
