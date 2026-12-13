using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Remote.Core.Connections;
using Remote.Core.Hosts;
using Remote.Rdp;
using Remote.Services.Hosts;
using Remote.UI.Resources;
using Remote.UI.Styles;
using Remote.UI.ViewModels.Workspace;
using Remote.UI.Views.Sessions;
using Remote.UI.Views.Workspace;
using SkiaSharp;
using TKCode.Terminal.Core;

namespace Remote.UI.Tests;

[TestClass]
public sealed class Ui3WorkspaceVisualTests
{
    private const string SshOutput =
        "\u001b[38;2;74;144;226mops@ui3-lab\u001b[0m:~$ " +
        "\u001b[1m\u001b[48;2;0;103;192m\u001b[38;2;255;255;255m df -h \u001b[0m\r\n" +
        "\u001b[1mFilesystem      Size  Used Avail Use% Mounted on\u001b[0m\r\n" +
        "/dev/vda1        40G   12G   26G  32% /\r\n" +
        "/dev/vdb1       100G   18G   77G  19% /data\r\n" +
        "tmpfs           3.9G     0  3.9G   0% /run\r\n" +
        "\r\n" +
        "\u001b[38;2;74;144;226mops@ui3-lab\u001b[0m:~$ ";

    private static readonly Lazy<(RdpFrameInfo Frame, byte[] Bytes)> RdpTestFrame =
        new(LoadRdpTestFrame);

    private string _testDirectory = null!;
    private HostLibraryService _service = null!;

    [TestInitialize]
    public void Initialize()
    {
        _testDirectory = Path.Combine(
            Path.GetTempPath(),
            "Remote.UI.Tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_testDirectory);
        _service = HostLibraryService.CreateDefault(
            Path.Combine(_testDirectory, "remote.db"));
    }

    [TestCleanup]
    public void Cleanup()
    {
        _service.Dispose();
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_testDirectory))
        {
            Directory.Delete(_testDirectory, recursive: true);
        }
    }

    [DataTestMethod]
    [DataRow("ssh", 1440, 900, false, "light")]
    [DataRow("ssh", 1440, 900, true, "dark")]
    [DataRow("ssh", 900, 600, false, "light")]
    [DataRow("ssh", 900, 600, true, "dark")]
    [DataRow("rdp", 1440, 900, false, "light")]
    [DataRow("rdp", 1440, 900, true, "dark")]
    [DataRow("rdp", 900, 600, false, "light")]
    [DataRow("rdp", 900, 600, true, "dark")]
    public async Task Workspace_RendersUi3ShellAndSessionMedia(
        string protocol,
        int width,
        int height,
        bool dark,
        string theme)
    {
        var rdp = protocol == "rdp";
        var host = await CreateHostAsync(
            rdp ? "ui3-desktop" : "ui3-terminal",
            rdp ? ConnectionProtocol.Rdp : ConnectionProtocol.Ssh);
        var screenshotDirectory = GetScreenshotDirectory();

        await UiTestRunner.RunAsync(async () =>
        {
            Strings.UseCulture(CultureInfo.GetCultureInfo("zh-Hans"));
            Palette.Apply(dark);
            var sshFactory = new UiSshConnectionFactory();
            var rdpConnection = rdp ? new FakeRdpSessionConnection() : null;
            var rdpFactory = new UiRdpConnectionFactory();
            if (rdpConnection is { } connection)
            {
                rdpFactory.EnqueueConnection(connection);
            }
            else
            {
                sshFactory.EnqueueConnection(
                    new FakeSshSessionConnection(
                        new FakeSshTerminalChannel(SshOutput)));
            }

            var workspace = new WorkspaceViewModel(
                _service,
                sshFactory,
                rdpFactory: rdpFactory);
            var window = new WorkspaceWindow(
                workspace,
                new FakeKeyboardGrab())
            {
                Width = width,
                Height = height,
            };

            try
            {
                window.Show();
                window.Activate();
                Dispatcher.UIThread.RunJobs();
                await WaitUntilAsync(
                    () =>
                        Math.Abs(window.ClientSize.Width - width) <= 0.5 &&
                        Math.Abs(window.ClientSize.Height - height) <= 0.5,
                    $"The workspace did not reach {width}x{height}.");
                await workspace.ConnectHostAsync(host);
                AssertShell(window);

                var content = FindNamed<Grid>(
                    window,
                    "WorkspaceContent");
                string[] tools;
                if (rdpConnection is { } rdpSession)
                {
                    await WaitUntilAsync(
                        () => workspace.SelectedRdpSession?.IsConnected == true,
                        "The fake RDP session did not connect.");
                    var (frame, frameBytes) = RdpTestFrame.Value;
                    rdpSession.EmitFrame(frame, frameBytes);
                    await WaitUntilAsync(
                        () =>
                        {
                            Dispatcher.UIThread.RunJobs();
                            return workspace.SelectedRdpSession is
                                       { HasRemoteFrame: true } &&
                                   HasRenderedRdpFrame(window);
                        },
                        "The RDP test frame did not render.");

                    var sessionView = window.GetVisualDescendants()
                        .OfType<RdpSessionView>()
                        .Single(view => view.IsEffectivelyVisible);
                    AssertViewportFills(sessionView, content, "RDP");
                    var viewport = window.GetVisualDescendants()
                        .OfType<RdpViewportView>()
                        .Single(view => view.IsEffectivelyVisible);
                    Assert.IsTrue(
                        viewport.Bounds.Width >= content.Bounds.Width - 4 &&
                        viewport.Bounds.Height >= content.Bounds.Height - 28,
                        "The RDP viewport did not fill the workspace.");
                    Assert.IsTrue(
                        FindNamed<StackPanel>(window, "RdpTitleTools")
                            .IsEffectivelyVisible);
                    Assert.IsFalse(
                        FindNamed<StackPanel>(window, "TitleTools")
                            .IsEffectivelyVisible);
                    tools = ["RdpFullscreenButton", "RdpKeysButton"];
                }
                else
                {
                    await WaitUntilAsync(
                        () =>
                        {
                            Dispatcher.UIThread.RunJobs();
                            return workspace.SelectedSession is
                                       { IsConnected: true } &&
                                   window.GetVisualDescendants()
                                       .OfType<SshTerminalPaneView>()
                                       .Count(view => view.IsEffectivelyVisible) == 1 &&
                                   TerminalContains(workspace, "Filesystem");
                        },
                        "The SSH terminal did not render its ANSI output.");

                    var sessionView = window.GetVisualDescendants()
                        .OfType<SshSessionView>()
                        .Single(view => view.IsEffectivelyVisible);
                    AssertViewportFills(sessionView, content, "SSH");
                    var pane = window.GetVisualDescendants()
                        .OfType<SshTerminalPaneView>()
                        .Single(view => view.IsEffectivelyVisible);
                    Assert.IsFalse(
                        FindNamed<Control>(pane, "PaneHeader")
                            .IsEffectivelyVisible,
                        "The single SSH pane rendered a duplicate header.");
                    Assert.IsTrue(
                        FindNamed<StackPanel>(window, "TitleTools")
                            .IsEffectivelyVisible);
                    Assert.IsFalse(
                        FindNamed<StackPanel>(window, "RdpTitleTools")
                            .IsEffectivelyVisible);
                    var monitorButton = FindNamed<Control>(window, "SessionMonitorButton");
                    Assert.AreEqual(Strings.Get("SessionMonitor"), TKCode.Arc.Tooltip.GetTip(monitorButton));
                    TKCode.Arc.Tooltip.SetIsOpen(monitorButton, true);
                    Dispatcher.UIThread.RunJobs();
                    var tooltip = window.GetVisualDescendants().OfType<TKCode.Arc.Tooltip>().Single();
                    Assert.AreEqual(TextRenderingMode.Antialias, TextOptions.GetTextRenderingMode(tooltip));
                    Assert.IsTrue(tooltip.Background is ISolidColorBrush { Color.A: 255 });
                    Assert.AreNotEqual(((ISolidColorBrush)tooltip.Background!).Color, ((ISolidColorBrush)tooltip.Foreground!).Color);
                    TKCode.Arc.Tooltip.SetIsOpen(monitorButton, false);
                    tools =
                    [
                        "SessionMonitorButton",
                        "SplitButton",
                        "SessionDockerButton",
                    ];
                }

                foreach (var name in tools)
                {
                    AssertTitleTool(window, name);
                    await WaitUntilHittableAsync(
                        window,
                        FindNamed<Control>(window, name));
                }

                CaptureScreenshot(
                    window,
                    screenshotDirectory,
                    $"{protocol}-{theme}-{width}x{height}.png",
                    width,
                    height);

                if (rdp && width == 900)
                {
                    ClickControl(
                        window,
                        FindNamed<Control>(window, "RdpFullscreenButton"));
                    await WaitUntilAsync(
                        () =>
                            window.WindowState == WindowState.FullScreen &&
                            FindNamed<Grid>(
                                window,
                                "RdpFullscreenOverlay").IsVisible,
                        "The RDP workspace did not enter fullscreen.");

                    window.MouseMove(
                        new Point(window.Bounds.Width / 2, 1),
                        RawInputModifiers.None);
                    Dispatcher.UIThread.RunJobs();
                    await WaitUntilAsync(
                        () =>
                        {
                            var toolbar = FindNamed<Border>(
                                window,
                                "RdpFullscreenToolbar");
                            return toolbar.IsEffectivelyVisible &&
                                   toolbar.IsHitTestVisible &&
                                   toolbar.Opacity > 0.5 &&
                                   toolbar.Bounds.Width > 0 &&
                                   toolbar.Bounds.Height > 0 &&
                                   workspace.SelectedRdpSession is
                                       { HasRemoteFrame: true } &&
                                   HasRenderedRdpFrame(window);
                        },
                        "The RDP fullscreen toolbar or frame did not render.");

                    CaptureScreenshot(
                        window,
                        screenshotDirectory,
                        $"rdp-fullscreen-{theme}.png",
                        width,
                        height);
                }
            }
            finally
            {
                await workspace.DisposeAsync();
                window.Close();
                Dispatcher.UIThread.RunJobs();
                Palette.Apply(dark: false);
                Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
            }
        });
    }

    private async Task<HostProfile> CreateHostAsync(
        string name,
        ConnectionProtocol protocol)
    {
        return await _service.CreateAsync(new HostProfile
        {
            Name = name,
            Address = "192.0.2.40",
            Port = protocol == ConnectionProtocol.Rdp ? 3389 : 22,
            Username = protocol == ConnectionProtocol.Rdp ? "admin" : "ops",
            Protocol = protocol,
            Tags = [],
            Notes = string.Empty,
        });
    }

    private static void AssertShell(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        var titleBar = FindNamed<Control>(
            window,
            "WorkspaceTitleBar");
        Assert.AreEqual(38d, titleBar.Bounds.Height, 0.5);
        Assert.AreEqual(
            46d,
            FindNamed<Border>(window, "NavigationRail")
                .Bounds.Width,
            0.5);
        var content = FindNamed<Grid>(window, "WorkspaceContent");
        Assert.AreEqual(
            window.ClientSize.Width - 46,
            content.Bounds.Width,
            1);
        Assert.AreEqual(
            window.ClientSize.Height - titleBar.Bounds.Height,
            content.Bounds.Height,
            1);
    }

    private static void AssertViewportFills(
        Control viewport,
        Control content,
        string protocol)
    {
        Assert.IsTrue(viewport.IsEffectivelyVisible);
        Assert.AreEqual(
            content.Bounds.Width,
            viewport.Bounds.Width,
            2,
            $"{protocol} viewport width");
        Assert.AreEqual(
            content.Bounds.Height,
            viewport.Bounds.Height,
            2,
            $"{protocol} viewport height");
    }

    private static void AssertTitleTool(
        Window window,
        string name)
    {
        var titleBar = FindNamed<Control>(
            window,
            "WorkspaceTitleBar");
        var tool = FindNamed<Control>(window, name);
        Assert.IsTrue(
            tool.IsEffectivelyVisible &&
            tool.Bounds.Width > 0.5 &&
            tool.Bounds.Height > 0.5,
            $"The title tool '{name}' has no rendered size.");
        var titleOrigin = titleBar.TranslatePoint(new Point(0, 0), window);
        var toolOrigin = tool.TranslatePoint(new Point(0, 0), window);
        Assert.IsNotNull(titleOrigin);
        Assert.IsNotNull(toolOrigin);
        Assert.IsTrue(
            toolOrigin.Value.X >= titleOrigin.Value.X - 0.5 &&
            toolOrigin.Value.Y >= titleOrigin.Value.Y - 0.5 &&
            toolOrigin.Value.X + tool.Bounds.Width <=
                titleOrigin.Value.X + titleBar.Bounds.Width + 0.5 &&
            toolOrigin.Value.Y + tool.Bounds.Height <=
                titleOrigin.Value.Y + titleBar.Bounds.Height + 0.5,
            $"The title tool '{name}' is outside the title bar.");
    }

    private static async Task WaitUntilHittableAsync(
        Window window,
        Control control)
    {
        await WaitUntilAsync(
            () =>
            {
                Dispatcher.UIThread.RunJobs();
                if (!control.IsEffectivelyVisible ||
                    !control.IsEnabled ||
                    !control.IsHitTestVisible ||
                    control.TranslatePoint(
                        new Point(
                            control.Bounds.Width / 2,
                            control.Bounds.Height / 2),
                        window) is not { } center)
                {
                    return false;
                }

                var hit = window.InputHitTest(center) as Visual;
                return hit is not null &&
                       (ReferenceEquals(hit, control) ||
                        hit.GetVisualAncestors().Any(ancestor =>
                            ReferenceEquals(ancestor, control)));
            },
            $"The title tool '{control.Name}' is not hittable.");
    }

    private static void ClickControl(
        Window window,
        Control control)
    {
        Dispatcher.UIThread.RunJobs();
        var point = control.TranslatePoint(
            new Point(
                control.Bounds.Width / 2,
                control.Bounds.Height / 2),
            window) ?? throw new AssertFailedException(
                $"The control '{control.Name}' has no window position.");
        window.MouseDown(
            point,
            Avalonia.Input.MouseButton.Left,
            RawInputModifiers.None);
        window.MouseUp(
            point,
            Avalonia.Input.MouseButton.Left,
            RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();
    }

    private static bool HasRenderedRdpFrame(Window window)
    {
        var frameImage = window.GetVisualDescendants()
            .OfType<Image>()
            .SingleOrDefault(image => image.Name == "FrameImage");
        return frameImage is
                   {
                       IsEffectivelyVisible: true,
                       Source: Bitmap bitmap,
                   } &&
               bitmap.PixelSize.Width > 0 &&
               bitmap.PixelSize.Height > 0 &&
               frameImage.Bounds.Width > 0 &&
               frameImage.Bounds.Height > 0;
    }

    private static bool TerminalContains(
        WorkspaceViewModel workspace,
        string text)
    {
        var pane = workspace.SelectedSession?.Panes.SingleOrDefault();
        return pane?.Snapshot is { } snapshot &&
               snapshot.Rows.Any(row =>
                   RowText(row).Contains(text, StringComparison.Ordinal));
    }

    private static string RowText(RowSnapshot row)
    {
        var text = new StringBuilder(row.Cells.Length);
        for (var column = 0; column < row.Cells.Length; column++)
        {
            text.Append(row.TextAt(column) ?? " ");
        }

        return text.ToString();
    }

    private static (RdpFrameInfo Frame, byte[] Bytes) LoadRdpTestFrame()
    {
        using var frame = LoadTestDesktopBitmap();
        using (var canvas = new SKCanvas(frame))
        {
            DrawLocalTestFrameMarker(canvas, frame.Width);
        }

        var byteCount = checked(frame.RowBytes * frame.Height);
        var bytes = new byte[byteCount];
        Marshal.Copy(frame.GetPixels(), bytes, 0, byteCount);
        return (
            new RdpFrameInfo(
                frame.Width,
                frame.Height,
                frame.RowBytes,
                1,
                1,
                null),
            bytes);
    }

    private static SKBitmap LoadTestDesktopBitmap()
    {
        var path = GetPrototypeDesktopPath();
        if (!File.Exists(path))
        {
            return CreateLocalTestDesktop();
        }

        try
        {
            var bounds = SKBitmap.DecodeBounds(path);
            if (bounds.Width <= 0 || bounds.Height <= 0)
            {
                throw new InvalidDataException("The image has no usable bounds.");
            }

            return SKBitmap.Decode(path, new SKImageInfo(
                       bounds.Width,
                       bounds.Height,
                       SKColorType.Bgra8888,
                       SKAlphaType.Opaque))
                   ?? throw new InvalidDataException("The image could not be decoded.");
        }
        catch (Exception exception) when (exception is not AssertFailedException)
        {
            throw new AssertFailedException(
                $"The RDP desktop fixture '{path}' is corrupt or unreadable.",
                exception);
        }
    }

    private static SKBitmap CreateLocalTestDesktop()
    {
        const int width = 1440;
        const int height = 900;
        var bitmap = new SKBitmap(new SKImageInfo(
            width,
            height,
            SKColorType.Bgra8888,
            SKAlphaType.Opaque));
        using var canvas = new SKCanvas(bitmap);
        using var backgroundShader = SKShader.CreateLinearGradient(
            new SKPoint(0, 0),
            new SKPoint(width, height),
            [
                new SKColor(17, 27, 43),
                new SKColor(40, 60, 87),
                new SKColor(21, 35, 51),
            ],
            [0f, 0.48f, 1f],
            SKShaderTileMode.Clamp);
        using var backgroundPaint = new SKPaint
        {
            Shader = backgroundShader,
        };
        canvas.DrawRect(
            new SKRect(0, 0, width, height),
            backgroundPaint);

        using var coolGlow = new SKPaint
        {
            Color = new SKColor(49, 132, 220, 72),
            IsAntialias = true,
        };
        using var warmGlow = new SKPaint
        {
            Color = new SKColor(213, 117, 83, 52),
            IsAntialias = true,
        };
        canvas.DrawCircle(1130, 180, 310, coolGlow);
        canvas.DrawCircle(280, 770, 360, warmGlow);
        return bitmap;
    }

    private static void DrawLocalTestFrameMarker(
        SKCanvas canvas,
        int frameWidth)
    {
        const string label = "LOCAL TEST FRAME";
        using var font = new SKFont(
            SKTypeface.Default,
            22f,
            1f,
            0f);
        using var textPaint = new SKPaint
        {
            Color = SKColors.White,
            IsAntialias = true,
        };
        using var chipPaint = new SKPaint
        {
            Color = new SKColor(12, 20, 32, 220),
            IsAntialias = true,
        };
        using var accentPaint = new SKPaint
        {
            Color = new SKColor(32, 132, 232),
            IsAntialias = true,
        };
        var textWidth = font.MeasureText(label, textPaint);
        var left = frameWidth - textWidth - 56f;
        canvas.DrawRoundRect(
            new SKRect(left, 22f, left + textWidth + 32f, 66f),
            10f,
            10f,
            chipPaint);
        canvas.DrawRect(
            new SKRect(left, 22f, left + 5f, 66f),
            accentPaint);
        canvas.DrawText(label, left + 16f, 54f, font, textPaint);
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

        var alphaType = frame.AlphaFormat switch
        {
            AlphaFormat.Premul => SKAlphaType.Premul,
            AlphaFormat.Unpremul => SKAlphaType.Unpremul,
            AlphaFormat.Opaque => SKAlphaType.Opaque,
            null => throw new AssertFailedException(
                $"{fileName} has no rendered alpha format."),
            _ => throw new AssertFailedException(
                $"{fileName} has an unsupported rendered alpha format."),
        };
        using var windowBitmap = new SKBitmap(new SKImageInfo(
            frame.PixelSize.Width,
            frame.PixelSize.Height,
            SKColorType.Bgra8888,
            alphaType));
        using (var framebuffer = new SkiaLockedFramebuffer(windowBitmap))
        {
            frame.CopyPixels(framebuffer);
        }

        using var desktop = LoadTestDesktopBitmap();
        using var composite = new SKBitmap(new SKImageInfo(
            frame.PixelSize.Width,
            frame.PixelSize.Height,
            SKColorType.Bgra8888,
            SKAlphaType.Opaque));
        using (var canvas = new SKCanvas(composite))
        using (var desktopBlur = SKImageFilter.CreateBlur(24f, 24f))
        using (var desktopPaint = new SKPaint
        {
            IsAntialias = true,
            IsDither = true,
            FilterQuality = SKFilterQuality.High,
            ImageFilter = desktopBlur,
        })
        using (var windowPaint = new SKPaint
        {
            IsAntialias = true,
            IsDither = true,
            FilterQuality = SKFilterQuality.High,
        })
        {
            canvas.DrawBitmap(
                desktop,
                new SKRect(0, 0, composite.Width, composite.Height),
                desktopPaint);
            canvas.DrawBitmap(windowBitmap, 0, 0, windowPaint);
        }

        var path = Path.Combine(directory, fileName);
        using (var output = File.Create(path))
        {
            Assert.IsTrue(
                composite.Encode(output, SKEncodedImageFormat.Png, 100),
                $"{fileName} could not be encoded.");
        }

        Assert.IsTrue(
            new FileInfo(path).Length > 1_024,
            $"{fileName} should contain rendered content.");
    }

    private static string GetPrototypeDesktopPath()
    {
        return Path.Combine(
            FindRepositoryRoot(),
            "docs",
            "dev",
            "newui",
            "assets",
            "rdp-desktop.jpg");
    }

    private static string GetScreenshotDirectory()
    {
        var directory = Path.Combine(
            FindRepositoryRoot(),
            "artifacts",
            "verify",
            "ui3",
            "screenshots");
        Directory.CreateDirectory(directory);
        return directory;
    }

    private static string FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory);
             directory is not null;
             directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(
                    directory.FullName,
                    "Remote.slnx")))
            {
                return directory.FullName;
            }
        }

        throw new DirectoryNotFoundException(
            "Could not locate the repository root.");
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
