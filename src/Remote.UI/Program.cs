using Avalonia;
using Avalonia.Controls;
using Remote.UI.Platform;
using TKCode.Arc;
using TKCode.Arc.Motion;

namespace Remote.UI;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        EmbeddedNativeLibraries.Initialize(args is ["--smoke-test"]);
        if (args is ["--smoke-test"])
        {
            return AotSmokeTest.Run();
        }

        return SingleInstance.Run(SingleInstance.UserEndpoint(), instance =>
            BuildAvaloniaApp(instance).StartWithClassicDesktopLifetime(args, ShutdownMode.OnMainWindowClose));
    }

    public static AppBuilder BuildAvaloniaApp() => BuildAvaloniaApp(null);

    private static AppBuilder BuildAvaloniaApp(SingleInstance? instance)
    {
        var builder = AppBuilder.Configure(() => new App { Instance = instance })
            .UsePlatformDetect();

        if (OperatingSystem.IsWindows())
        {
            // Avoid the ANGLE/WinUI GPU flush path that can fault natively during rendering.
            builder = builder.With(new Win32PlatformOptions
            {
                RenderingMode = [Win32RenderingMode.Software],
                CompositionMode = [Win32CompositionMode.RedirectionSurface]
            });
        }

        return builder.UseArc(arc => arc
            .UseArcControls()
            .UseArcCodeEditor()
            .UseArcMarkdown()
            .UseArcBlocks(blocks => blocks.UseSettings())
            .UseArcBlocksAi(ai => ai.UseAiChat())
            .UseArcSpecial(special => special.UseGlass())
            .WithTheme(theme => theme.MotionLevel(ArcMotionLevel.Full)));
    }
}
