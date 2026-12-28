using System.Globalization;
using System.Text;
using Window = Avalonia.Controls.Window;
using Grid = Avalonia.Controls.Grid;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.Resources;
using NestDeck.Styles;
using NestDeck.Views.Sftp;
using NestDeck.Core.Connections;
using NestDeck.Core.Hosts;
using NestDeck.Services.Files;
using NestDeck.Transfers;
using NestDeck.Models.Sftp;
using NestDeck.ViewModels.Sftp;
using TKCode.Arc;

namespace NestDeck.UI.Tests;

[TestClass]
public sealed class SftpCodeEditorUiTests
{
    [TestMethod]
    public async Task DirectEdit_OpensNativeEditorAndUploadsSavedText()
    {
        await UiTestRunner.RunAsync(async () =>
        {
            UseTestTheme();
            var remote = new UiSftpDirectorySession { WorkingDirectory = "/work", SupportsReplace = true };
            remote.SetFile("/work/settings.json", "{\"value\":1}\n"u8.ToArray());
            var factory = new UiSftpConnectionFactory();
            factory.EnqueueSession(remote);
            await using var pane = new SftpPaneViewModel(factory, (string _, string? _) => { },
                new SftpFileOperations(new FileCopier()));
            var host = new HostProfile
            {
                Id = Guid.NewGuid(),
                Name = "Editor test",
                Address = "192.0.2.80",
                Port = 22,
                Username = "operator",
                Protocol = ConnectionProtocol.Ssh,
                Tags = [],
                Notes = string.Empty,
            };
            var owner = new Window { Width = 900, Height = 600, Content = new Grid() };
            SftpCodeEditorWindow? window = null;
            Task? editing = null;
            try
            {
                owner.Show();
                await pane.OpenHostAsync(host);
                pane.SelectedItems.Add(pane.VisibleFiles.Single());
                editing = FileOperationActions.EditAsync(owner, pane, pane.CaptureFileOperationContext(),
                    FileOperationCommand.Edit, () => true);
                await WaitUntilAsync(() => (window = owner.OwnedWindows.OfType<SftpCodeEditorWindow>().SingleOrDefault())
                    is not null, "Direct editing did not open the application editor.");
                var editor = window!.GetVisualDescendants().OfType<CodeEditor>().Single();
                Assert.AreEqual("json", editor.LanguageId);
                Assert.AreEqual("{\"value\":1}\n", editor.Text);
                editor.Text = "{\"value\":2}\n";
                Assert.IsTrue(await window.SaveAsync());
                await WaitUntilAsync(() => remote.GetFileContents("/work/settings.json")!
                    .AsSpan().SequenceEqual("{\"value\":2}\n"u8), "Saving did not upload the edited file.");
                Assert.IsFalse(editing.IsCompleted);
                editor.Text = "{\"value\":3}\n";
                Assert.IsTrue(await window.SaveAsync());
                window.Close();
                window = null;
                await editing.WaitAsync(TimeSpan.FromSeconds(5));
                CollectionAssert.AreEqual("{\"value\":3}\n"u8.ToArray(), remote.GetFileContents("/work/settings.json"));
            }
            finally
            {
                window?.Close();
                await pane.DisposeAsync();
                if (editing is not null)
                {
                    await editing.WaitAsync(TimeSpan.FromSeconds(5));
                }
                owner.Close();
            }
        });
    }

    [TestMethod]
    public async Task DirectEdit_OpensAndUploadsUtf16File()
    {
        await UiTestRunner.RunAsync(async () =>
        {
            UseTestTheme();
            var original = Utf16LittleEndianFile("名称=原始\n");
            var remote = new UiSftpDirectorySession { WorkingDirectory = "/work", SupportsReplace = true };
            remote.SetFile("/work/settings.ini", original);
            var factory = new UiSftpConnectionFactory();
            factory.EnqueueSession(remote);
            await using var pane = new SftpPaneViewModel(factory, (string _, string? _) => { },
                new SftpFileOperations(new FileCopier()));
            var host = new HostProfile
            {
                Id = Guid.NewGuid(),
                Name = "Editor test",
                Address = "[REDACTED]",
                Port = 22,
                Username = "operator",
                Protocol = ConnectionProtocol.Ssh,
                Tags = [],
                Notes = string.Empty,
            };
            var owner = new Window { Width = 900, Height = 600, Content = new Grid() };
            SftpCodeEditorWindow? window = null;
            Task? editing = null;
            try
            {
                owner.Show();
                await pane.OpenHostAsync(host);
                pane.SelectedItems.Add(pane.VisibleFiles.Single());
                editing = FileOperationActions.EditAsync(
                    owner,
                    pane,
                    pane.CaptureFileOperationContext(),
                    FileOperationCommand.Edit,
                    () => true);
                await WaitUntilAsync(
                    () => (window = owner.OwnedWindows.OfType<SftpCodeEditorWindow>().SingleOrDefault())
                        is not null,
                    "Direct editing did not open the application editor.");
                var editor = window!.GetVisualDescendants().OfType<CodeEditor>().Single();
                Assert.AreEqual("名称=原始\n", editor.Text);
                editor.Text = "名称=修改\n";
                Assert.IsTrue(await window.SaveAsync());
                var expected = Utf16LittleEndianFile("名称=修改\n");
                await WaitUntilAsync(
                    () => remote.GetFileContents("/work/settings.ini")!.AsSpan().SequenceEqual(expected),
                    "Saving did not upload the UTF-16 file.");
                Assert.IsFalse(editing.IsCompleted);
            }
            finally
            {
                window?.Close();
                await pane.DisposeAsync();
                if (editing is not null)
                {
                    await editing.WaitAsync(TimeSpan.FromSeconds(5));
                }
                owner.Close();
            }
        });
    }

    [TestMethod]
    public async Task CodeEditor_SaveShortcutPreservesBomAndLineEndings()
    {
        await UiTestRunner.RunAsync(async () =>
        {
            UseTestTheme();
            var directory = Directory.CreateTempSubdirectory();
            var path = Path.Combine(directory.FullName, "config.json");
            await File.WriteAllTextAsync(path, "{\r\n  \"名称\": \"原始\"\r\n}\r\n", new UTF8Encoding(true));
            var window = new SftpCodeEditorWindow(path, "config.json", CancellationToken.None);
            try
            {
                await window.LoadAsync();
                window.Show();
                Dispatcher.UIThread.RunJobs();
                var editor = window.GetVisualDescendants().OfType<CodeEditor>().Single();
                Assert.AreEqual("json", editor.LanguageId);
                Assert.IsFalse(window.HasChanges);
                editor.Text = "{\n  \"名称\": \"已修改\"\n}\n";
                Assert.IsTrue(window.HasChanges);
                Assert.IsTrue(window.Title.EndsWith(" *", StringComparison.Ordinal));
                var modifiers = OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control;
                window.KeyPress(Key.S, modifiers, PhysicalKey.S, string.Empty);
                window.KeyRelease(Key.S, modifiers, PhysicalKey.S, string.Empty);
                await WaitUntilAsync(() => !window.HasChanges, "The save shortcut did not save the editor.");
                var bytes = await File.ReadAllBytesAsync(path);
                Assert.IsTrue(bytes.AsSpan().StartsWith(Encoding.UTF8.GetPreamble()));
                Assert.AreEqual("{\r\n  \"名称\": \"已修改\"\r\n}\r\n", Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3));
            }
            finally
            {
                window.Close();
                directory.Delete(true);
            }
        });
    }

    [TestMethod]
    public async Task CodeEditor_ClosingUnsavedTextCanCancelOrDiscard()
    {
        await UiTestRunner.RunAsync(async () =>
        {
            UseTestTheme();
            var directory = Directory.CreateTempSubdirectory();
            var path = Path.Combine(directory.FullName, "script.sh");
            await File.WriteAllTextAsync(path, "echo old\n");
            var window = new SftpCodeEditorWindow(path, "script.sh", CancellationToken.None);
            var closed = false;
            window.Closed += (_, _) => closed = true;
            try
            {
                await window.LoadAsync();
                window.Show();
                Dispatcher.UIThread.RunJobs();
                var editor = window.GetVisualDescendants().OfType<CodeEditor>().Single();
                Assert.AreEqual("shell", editor.LanguageId);
                editor.Text = "echo changed\n";
                window.Close();
                var cancel = await WaitForButtonAsync(window, Strings.Get("Cancel"));
                Assert.IsFalse(closed);
                await SftpFileActionUiTests.ClickAsync(window, cancel);
                await WaitUntilAsync(
                    () => !window.GetVisualDescendants().OfType<Button>().Any(button =>
                        button.IsEffectivelyVisible && Equals(button.Content, Strings.Get("SftpEditorDiscard"))),
                    "Cancel did not dismiss the unsaved dialog.");
                Assert.IsTrue(window.HasChanges);
                window.Close();
                var discard = await WaitForButtonAsync(window, Strings.Get("SftpEditorDiscard"));
                await SftpFileActionUiTests.ClickAsync(window, discard);
                await WaitUntilAsync(() => closed, "Discard did not close the editor.");
                var original = await File.ReadAllTextAsync(path);
                Assert.AreEqual("echo old\n", original);
            }
            finally
            {
                if (!closed)
                {
                    CloseWithoutChanges(window);
                }
                directory.Delete(true);
            }
        });

        static void CloseWithoutChanges(SftpCodeEditorWindow window)
        {
            var editor = window.GetVisualDescendants().OfType<CodeEditor>().FirstOrDefault();
            if (editor is not null)
            {
                editor.Text = "echo old\n";
            }
            window.Close();
        }
    }

    [TestMethod]
    public async Task CodeEditor_PreservesUtf16EncodingAndBom()
    {
        await UiTestRunner.RunAsync(async () =>
        {
            UseTestTheme();
            var directory = Directory.CreateTempSubdirectory();
            var path = Path.Combine(directory.FullName, "config.txt");
            await File.WriteAllBytesAsync(path, Utf16LittleEndianFile("名称=原始\n"));
            var window = new SftpCodeEditorWindow(path, "config", CancellationToken.None);
            try
            {
                await window.LoadAsync();
                window.Show();
                Dispatcher.UIThread.RunJobs();
                var editor = window.GetVisualDescendants().OfType<CodeEditor>().Single();
                Assert.AreEqual("名称=原始\n", editor.Text);
                editor.Text = "名称=修改\n";
                Assert.IsTrue(await window.SaveAsync());
                CollectionAssert.AreEqual(
                    Utf16LittleEndianFile("名称=修改\n"),
                    await File.ReadAllBytesAsync(path));
            }
            finally
            {
                window.Close();
                directory.Delete(true);
            }
        });
    }

    [TestMethod]
    public async Task CodeEditor_OpensAndPreservesGb18030Dockerfile()
    {
        await UiTestRunner.RunAsync(async () =>
        {
            UseTestTheme();
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            var encoding = Encoding.GetEncoding(
                54936,
                EncoderFallback.ExceptionFallback,
                DecoderFallback.ExceptionFallback);
            var directory = Directory.CreateTempSubdirectory();
            var path = Path.Combine(directory.FullName, "Dockerfile");
            await File.WriteAllBytesAsync(path, encoding.GetBytes("# 配置=原始\nFROM alpine\n"));
            var window = new SftpCodeEditorWindow(path, "Dockerfile", CancellationToken.None);
            try
            {
                await window.LoadAsync();
                window.Show();
                Dispatcher.UIThread.RunJobs();
                var editor = window.GetVisualDescendants().OfType<CodeEditor>().Single();
                Assert.AreEqual("dockerfile", editor.LanguageId);
                Assert.AreEqual("# 配置=原始\nFROM alpine\n", editor.Text);
                editor.Text = "# 配置=修改\nFROM alpine\n";
                Assert.IsTrue(await window.SaveAsync());
                CollectionAssert.AreEqual(
                    encoding.GetBytes("# 配置=修改\nFROM alpine\n"),
                    await File.ReadAllBytesAsync(path));
            }
            finally
            {
                window.Close();
                directory.Delete(true);
            }
        });
    }

    [TestMethod]
    public async Task CodeEditor_RejectsBinaryFilesAndShowsSaveFailures()
    {
        await UiTestRunner.RunAsync(async () =>
        {
            UseTestTheme();
            var directory = Directory.CreateTempSubdirectory();
            var path = Path.Combine(directory.FullName, "config");
            await File.WriteAllBytesAsync(path, [0x00, 0x01, 0x02, 0x03]);
            var invalid = new SftpCodeEditorWindow(path, "config", CancellationToken.None);
            await Assert.ThrowsAsync<IOException>(invalid.LoadAsync);
            invalid.Close();
            await File.WriteAllTextAsync(path, "before");
            var window = new SftpCodeEditorWindow(path, "config", CancellationToken.None);
            try
            {
                await window.LoadAsync();
                window.Show();
                Dispatcher.UIThread.RunJobs();
                var editor = window.GetVisualDescendants().OfType<CodeEditor>().Single();
                editor.Text = "after";
                directory.Delete(true);
                var saved = await window.SaveAsync();
                Assert.IsFalse(saved);
                Assert.IsTrue(window.HasChanges);
                Assert.IsTrue(window.GetVisualDescendants().OfType<Avalonia.Controls.TextBlock>()
                    .Any(block => block.IsEffectivelyVisible && block.Text?.StartsWith(Strings.Get("SftpEditorSaveFailed"), StringComparison.Ordinal) == true));
                editor.Text = "before";
            }
            finally
            {
                window.Close();
                if (Directory.Exists(directory.FullName))
                {
                    directory.Delete(true);
                }
            }
        });
    }

    private static async Task<Button> WaitForButtonAsync(SftpCodeEditorWindow window, string label)
    {
        Button? button = null;
        await WaitUntilAsync(() => (button = window.GetVisualDescendants().OfType<Button>()
            .FirstOrDefault(item => item.IsEffectivelyVisible && Equals(item.Content, label))) is not null,
            "The unsaved editor dialog did not open.");
        return button!;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string failure)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        while (!condition())
        {
            if (DateTimeOffset.UtcNow >= deadline)
            {
                Assert.Fail(failure);
            }
            await Task.Delay(20);
            Dispatcher.UIThread.RunJobs();
        }
    }

    private static void UseTestTheme()
    {
        Strings.UseCulture(CultureInfo.GetCultureInfo("zh-Hans"));
        Palette.Apply(true);
    }

    private static byte[] Utf16LittleEndianFile(string text)
    {
        var encoding = new UnicodeEncoding(false, true, true);
        return [.. encoding.GetPreamble(), .. encoding.GetBytes(text)];
    }
}
