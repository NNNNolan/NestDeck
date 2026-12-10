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
        return SingleInstance.Run(SingleInstance.UserEndpoint(), instance =>
            BuildAvaloniaApp(instance).StartWithClassicDesktopLifetime(args, ShutdownMode.OnMainWindowClose));
    }

    public static AppBuilder BuildAvaloniaApp() => BuildAvaloniaApp(null);

    private static AppBuilder BuildAvaloniaApp(SingleInstance? instance)
    {
        return AppBuilder.Configure(() => new App { Instance = instance })
            .UsePlatformDetect()
            .UseArc(arc => arc
                .UseArcControls()
                .UseArcMarkdown()
                .UseArcBlocks(blocks => blocks.UseSettings())
                .UseArcBlocksAi(ai => ai.UseAiChat())
                .UseArcSpecial(special => special.UseGlass())
                .WithTheme(theme => theme.MotionLevel(ArcMotionLevel.Full)));
    }
}
