using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Remote.Services.Hosts;
using Remote.UI.Styles;
using Remote.UI.ViewModels.Workspace;
using Remote.UI.Views.Workspace;
using TKCode.Arc;
using TKCode.Arc.DesignTokens;

namespace Remote.UI.Tests;

[TestClass]
public sealed class Ui3PaletteUiTests
{
    [DataTestMethod]
    [DataRow(false, "#007AFF", "#248A3D", "#85F7F9FD", "#C4FFFFFF", "#1D1D1F")]
    [DataRow(true, "#0A84FF", "#30D158", "#85171A23", "#C7090B10", "#F5F5F7")]
    public Task Theme_SeparatesActionsStatusAndTerminalMaterial(
        bool dark,
        string accent,
        string success,
        string windowTint,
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
                Assert.AreEqual(Color.Parse(windowTint), ResourceColor("WindowTint"));
                Assert.AreEqual(Color.Parse(terminalSurface), ResourceColor("TerminalSurface"));
                Assert.AreEqual(Color.Parse(terminalInk), ResourceColor("TerminalInk"));
                Assert.AreEqual(ResourceColor("Accent"), ResourceColor("TerminalCursor"));
                Assert.AreNotEqual(ResourceColor("Accent"), ResourceColor("Success"));
                Assert.AreEqual(ResourceColor("Accent"), TokenColor(ArcDesignTokenKind.Accent));
                Assert.AreEqual(ResourceColor("Success"), TokenColor(ArcDesignTokenKind.Success));
                Assert.AreEqual(ResourceColor("Accent"), TokenColor(ArcDesignTokenKind.ControlOn));
                Assert.IsTrue(ResourceColor("Line").A < 40);
                Assert.IsTrue(ResourceColor("TerminalSelection").A < 50);
                Assert.AreEqual(26d, Application.Current!.Resources[
                    GlassPaneTokens.Key(GlassPaneTokenKind.BlurRadius)]);
            }
            finally
            {
                Palette.Apply(dark: false);
            }

            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public Task ThemeSwitch_RefreshesAttachedWindowAndPreservesExplicitTransparency()
    {
        return UiTestRunner.RunAsync(() =>
        {
            Palette.Apply(dark: false);
            var window = new ArcWindow();
            Palette.AttachWindow(window);
            try
            {
                Assert.AreEqual(ResourceColor("WindowTint"), ((ISolidColorBrush)window.Background!).Color);
                CollectionAssert.AreEqual(
                    new[] { WindowTransparencyLevel.AcrylicBlur, WindowTransparencyLevel.Blur, WindowTransparencyLevel.Transparent },
                    window.TransparencyLevelHint.ToArray());

                Palette.Apply(dark: true, transparency: 40);
                Assert.AreEqual((byte)179, ResourceColor("WindowTint").A);
                Assert.AreEqual(ResourceColor("WindowTint"), ((ISolidColorBrush)window.Background!).Color);
                Assert.AreEqual(ResourceColor("Ink"), ((ISolidColorBrush)window.Foreground!).Color);
                Assert.AreEqual(ResourceColor("OpaqueFallback"), ((ISolidColorBrush)window.TransparencyBackgroundFallback!).Color);
                Assert.AreEqual(Color.Parse("#C7090B10"), ResourceColor("TerminalSurface"));

                Palette.Apply(dark: false, transparency: 40);
                Assert.AreEqual((byte)179, ResourceColor("WindowTint").A);
                Assert.AreEqual(ResourceColor("WindowTint"), ((ISolidColorBrush)window.Background!).Color);
                Assert.AreEqual(Color.Parse("#C4FFFFFF"), ResourceColor("TerminalSurface"));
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
    public Task GlassOptics_BindWorkspaceAndRefreshWithTheme()
    {
        return UiTestRunner.RunAsync(async () =>
        {
            var directory = Path.Combine(
                Path.GetTempPath(),
                "Remote.UI.Tests",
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

                    var root = FindNamed<Grid>(window, "WorkspaceRoot");
                    var titleBar = FindNamed<TKCode.Arc.TitleBar>(
                        window,
                        "WorkspaceTitleBar");
                    var grain = root.Children.OfType<Border>().Single(layer =>
                        Grid.GetColumnSpan(layer) == 3 && !layer.IsHitTestVisible);

                    AssertGlassResources();
                    Assert.IsNull(root.Background);
                    var lightTint = (DrawingBrush)Resource("WorkspaceTint");
                    Assert.AreSame(lightTint, window.Background);
                    Assert.AreEqual(133 / 255d, lightTint.Opacity, .001);
                    Assert.AreSame(Resource("RailGlass"), titleBar.Background);
                    Assert.AreSame(Resource("GlassEdge"), titleBar.BorderBrush);
                    Assert.AreSame(Resource("GlassGrain"), grain.Background);
                    AssertGlassTokenRoles();

                    var normalAlpha = WorkspaceAlpha(window);
                    var card = Resource("HostGlass");
                    Palette.SetTransparency(0);
                    Assert.AreEqual(1, lightTint.Opacity);
                    Assert.AreEqual(byte.MaxValue, WorkspaceAlpha(window));
                    Palette.SetTransparency(100);
                    var transparentAlpha = WorkspaceAlpha(window);
                    Assert.IsTrue(transparentAlpha < normalAlpha && normalAlpha < byte.MaxValue);
                    Assert.AreSame(lightTint, window.Background);
                    Assert.AreEqual(64 / 255d, lightTint.Opacity, .001);
                    Assert.AreSame(card, Resource("HostGlass"));

                    var lightPane = GlassTokenColor(GlassPaneTokenKind.Tint);
                    Palette.Apply(dark: true, transparency: 100);
                    Dispatcher.UIThread.RunJobs();

                    Assert.AreNotSame(lightTint, window.Background);
                    Assert.AreSame(Resource("WorkspaceTint"), window.Background);
                    Assert.AreEqual(64 / 255d, window.Background!.Opacity, .001);
                    Assert.AreNotEqual(lightPane, GlassTokenColor(GlassPaneTokenKind.Tint));
                    Assert.AreSame(Resource("RailGlass"), titleBar.Background);
                    Assert.AreSame(Resource("GlassEdge"), titleBar.BorderBrush);
                    Assert.AreSame(Resource("GlassGrain"), grain.Background);
                    AssertGlassResources();
                    AssertGlassTokenRoles();
                    Assert.AreEqual(26d, Resource(GlassPaneTokens.Key(
                        GlassPaneTokenKind.BlurRadius)));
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

    private static object Resource(object key) =>
        Application.Current!.Resources[key]!;

    private static Color GlassTokenColor(GlassPaneTokenKind kind) =>
        (Color)Resource(GlassPaneTokens.Key(kind));

    private static void AssertGlassResources()
    {
        Assert.IsInstanceOfType<DrawingBrush>(Resource("WorkspaceTint"));
        foreach (var key in new[] { "GlassEdge", "GlassLip" })
        {
            Assert.IsInstanceOfType(Resource(key), typeof(LinearGradientBrush), key);
        }

        Assert.IsInstanceOfType(
            Resource("GlassGrain"),
            typeof(ImageBrush),
            "GlassGrain");
    }

    private static void AssertGlassTokenRoles()
    {
        Assert.IsTrue(
            GlassTokenColor(GlassPaneTokenKind.Tint).A <
            GlassTokenColor(GlassPaneTokenKind.FallbackTint).A);
        Assert.IsTrue(
            GlassTokenColor(GlassPaneTokenKind.EdgeLight).A >
            GlassTokenColor(GlassPaneTokenKind.EdgeShade).A);
        Assert.IsTrue(GlassTokenColor(GlassPaneTokenKind.Glaze).A > 0);
        Assert.IsTrue(GlassTokenColor(GlassPaneTokenKind.Sheen).A > 0);
        Assert.IsTrue(
            GlassTokenColor(GlassPaneTokenKind.LensRim).A >
            GlassTokenColor(GlassPaneTokenKind.LensFill).A);
    }

    private static T FindNamed<T>(Visual root, string name)
        where T : Control =>
        root.GetVisualDescendants()
            .OfType<T>()
            .Single(control => control.Name == name);

    [TestMethod]
    public Task PrimaryButton_KeepsNativeTemplateAndTracksAccent()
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
                    Assert.AreEqual(ResourceColor("Accent"), ((ISolidColorBrush)button.Background!).Color);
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
