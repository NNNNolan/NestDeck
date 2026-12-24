using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.Services.Hosts;
using NestDeck.Styles;
using NestDeck.ViewModels.Workspace;
using NestDeck.Views.Workspace;
using TKCode.Arc;
using TKCode.Arc.DesignTokens;

namespace NestDeck.UI.Tests;

[TestClass]
public sealed class Ui3PaletteUiTests
{
    [DataTestMethod]
    [DataRow(false, "#0562EF", "#1B7F4B", "#F4F4F5", "#FAFAFA", "#24272C")]
    [DataRow(true, "#6BA3FF", "#6ECF9B", "#111111", "#111213", "#E7E8EA")]
    public Task Theme_SeparatesActionsStatusAndTerminalMaterial(
        bool dark,
        string accent,
        string success,
        string canvas,
        string terminalSurface,
        string terminalInk)
    {
        return UiTestRunner.RunAsync(() =>
        {
            try
            {
                Palette.Apply(dark);
                Assert.AreEqual(Color.Parse(accent), ResourceColor("Accent"));
                Assert.AreEqual(Color.Parse(success), ResourceColor("Success"));
                Assert.AreEqual(Color.Parse(canvas), ResourceColor("Canvas"));
                Assert.AreEqual(Color.Parse(terminalSurface), ResourceColor("TerminalSurface"));
                Assert.AreEqual(Color.Parse(terminalInk), ResourceColor("TerminalInk"));
                Assert.AreEqual(ResourceColor("Accent"), ResourceColor("TerminalCursor"));
                Assert.AreNotEqual(ResourceColor("Accent"), ResourceColor("Success"));
                Assert.AreEqual(ResourceColor("Accent"), TokenColor(ArcDesignTokenKind.Accent));
                Assert.AreEqual(ResourceColor("Success"), TokenColor(ArcDesignTokenKind.Success));
                Assert.AreEqual(ResourceColor("Accent"), TokenColor(ArcDesignTokenKind.ControlOn));
                Assert.AreEqual(byte.MaxValue, ResourceColor("Line").A);
                Assert.IsTrue(ResourceColor("TerminalSelection").A is > 0 and < 100);
            }
            finally
            {
                Palette.Apply(dark: false);
            }

            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public Task ThemeSwitch_RefreshesAttachedWindowAndKeepsItOpaque()
    {
        return UiTestRunner.RunAsync(() =>
        {
            Palette.Apply(dark: false);
            var window = new ArcWindow();
            Palette.AttachWindow(window, workspace: true);
            try
            {
                Assert.AreEqual(ResourceColor("Canvas"), ((ISolidColorBrush)window.Background!).Color);
                CollectionAssert.AreEqual(
                    new[] { WindowTransparencyLevel.None },
                    window.TransparencyLevelHint.ToArray());

                Palette.Apply(dark: true);
                Assert.AreEqual(1d, window.Opacity, 0.001);
                Assert.AreEqual(ResourceColor("Canvas"), ((ISolidColorBrush)window.Background!).Color);
                Assert.AreEqual(ResourceColor("Ink"), ((ISolidColorBrush)window.Foreground!).Color);
                Assert.AreEqual(ResourceColor("OpaqueFallback"), ((ISolidColorBrush)window.TransparencyBackgroundFallback!).Color);
                Assert.AreEqual(Color.Parse("#111213"), ResourceColor("TerminalSurface"));

                Palette.Apply(dark: false);
                Assert.AreEqual(1d, window.Opacity, 0.001);
                Assert.AreEqual(ResourceColor("Canvas"), ((ISolidColorBrush)window.Background!).Color);
                Assert.AreEqual(Color.Parse("#FAFAFA"), ResourceColor("TerminalSurface"));
            }
            finally
            {
                window.Close();
                Palette.Apply(dark: false);
            }

            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public Task Workspace_UsesSolidSurfacesAndRefreshesWithTheme()
    {
        return UiTestRunner.RunAsync(async () =>
        {
            var directory = Path.Combine(
                Path.GetTempPath(),
                "NestDeck.UI.Tests",
                Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                using var hostLibrary = HostLibraryService.CreateDefault(
                    Path.Combine(directory, "workspace.db"));
                await using var workspace = new WorkspaceViewModel(
                    hostLibrary,
                    new UiSshConnectionFactory());
                var window = new WorkspaceWindow(
                    workspace,
                    new FakeKeyboardGrab())
                {
                    Width = 900,
                    Height = 600,
                };
                try
                {
                    Palette.Apply(dark: false);
                    window.Show();
                    Dispatcher.UIThread.RunJobs();

                    var title = FindNamed<TKCode.Arc.TitleBar>(window, "WorkspaceTitleBar");
                    var rail = FindNamed<Border>(window, "NavigationRail");
                    foreach (var dark in new[] { false, true })
                    {
                        Palette.Apply(dark);
                        Dispatcher.UIThread.RunJobs();
                        Assert.AreSame(Resource("TitleBar"), title.Background);
                        Assert.AreSame(Resource("Rail"), rail.Background);
                        Assert.AreSame(Resource("Line"), rail.BorderBrush);
                        Assert.AreEqual(1d, window.Opacity);
                        Assert.AreEqual(byte.MaxValue, WorkspaceAlpha(window));
                        foreach (var key in new[] { "Surface", "Panel", "Workspace", "Rail", "TitleBar", "TerminalSurface" })
                        {
                            Assert.AreEqual(byte.MaxValue, ResourceColor(key).A, key);
                        }
                    }
                }
                finally
                {
                    window.Close();
                    Dispatcher.UIThread.RunJobs();
                }
            }
            finally
            {
                Palette.Apply(dark: false);
                SqliteConnection.ClearAllPools();
                if (Directory.Exists(directory))
                {
                    Directory.Delete(directory, recursive: true);
                }
            }
        });
    }

    private static byte WorkspaceAlpha(Window window)
    {
        using var frame = window.CaptureRenderedFrame();
        Assert.IsNotNull(frame);
        using var buffer = frame.Lock();
        Assert.AreEqual(32, buffer.Format.BitsPerPixel);
        return Marshal.ReadByte(buffer.Address, (buffer.Size.Height - 30) * buffer.RowBytes + (buffer.Size.Width - 40) * 4 + 3);
    }

    private static Color ResourceColor(string key) =>
        ((ISolidColorBrush)Application.Current!.Resources[key]!).Color;

    private static object Resource(string key) =>
        Application.Current!.Resources[key]!;

    private static T FindNamed<T>(Visual root, string name)
        where T : Control =>
        root.GetVisualDescendants()
            .OfType<T>()
            .Single(control => control.Name == name);

    [TestMethod]
    public Task PrimaryButton_KeepsNativeTemplateAndTracksInk()
    {
        return UiTestRunner.RunAsync(() =>
        {
            Palette.Apply(dark: false);
            var button = new TKCode.Arc.Button
            {
                Variant = ButtonVariant.Primary,
                Content = "Connect",
            };
            var window = new ArcWindow { Content = button, Width = 400, Height = 300 };
            Palette.AttachWindow(window);
            try
            {
                window.Show();
                foreach (var dark in new[] { false, true })
                {
                    Palette.Apply(dark);
                    Dispatcher.UIThread.RunJobs();
                    Assert.IsNotNull(button.Template);
                    Assert.AreEqual(ResourceColor("Ink"), ((ISolidColorBrush)button.Background!).Color);
                    Assert.AreEqual(ResourceColor("AccentInk"), ((ISolidColorBrush)button.Foreground!).Color);
                }
            }
            finally
            {
                window.Close();
                Palette.Apply(dark: false);
            }

            return Task.CompletedTask;
        });
    }

    private static Color TokenColor(ArcDesignTokenKind kind) =>
        ((ISolidColorBrush)ArcTheme.Manager.Resources[ArcDesignTokens.Key(kind)]!).Color;
}
