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

        var startHidden = args.Contains(LaunchAtLoginService.HiddenStartupArgument, StringComparer.Ordinal);
        return SingleInstance.Run(SingleInstance.UserEndpoint(), instance =>
            BuildAvaloniaApp(instance, startHidden).StartWithClassicDesktopLifetime(args, ShutdownMode.OnMainWindowClose),
            activateExisting: !startHidden);
    }

    public static AppBuilder BuildAvaloniaApp() => BuildAvaloniaApp(null);

    private static AppBuilder BuildAvaloniaApp(SingleInstance? instance, bool startHidden = false)
    {
        // Keep Avalonia's GPU-first Windows pipeline. Forced software composition
        // makes full-window glass redraws stall during resize and scrolling.
        return AppBuilder.Configure(() => new App { Instance = instance, StartHidden = startHidden })
            .With(ApplicationFonts.CreateOptions())
            .UsePlatformDetect()
            .UseArc(arc => arc
                .UseArcControls()
                .UseArcCodeEditor()
                .UseArcMarkdown()
                .UseArcBlocks(blocks => blocks.UseSettings())
                .UseArcBlocksAi(ai => ai.UseAiChat())
                .UseArcSpecial(special => special.UseGlass())
                .WithTheme(theme => theme.MotionLevel(ArcMotionLevel.Full)));
    }
}
