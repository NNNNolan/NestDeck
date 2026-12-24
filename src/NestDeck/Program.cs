using Avalonia;
using Avalonia.Controls;
using NestDeck.Mcp;
using NestDeck.Platform;
using TKCode.Arc;
using TKCode.Arc.Motion;

namespace NestDeck;

internal static class Program
{
    internal static System.Diagnostics.ProcessStartInfo? RestartAfterExit { get; set; }

    [STAThread]
    public static int Main(string[] args)
    {
        if (args is ["--mcp"])
        {
            try
            {
                EmbeddedNativeLibraries.Initialize(smokeTest: false);
                McpTools.RunStdioAsync().GetAwaiter().GetResult();
                return 0;
            }
            catch (Exception error)
            {
                Console.Error.WriteLine($"NestDeck MCP failed ({error.GetType().Name}).");
                return 1;
            }
        }

        EmbeddedNativeLibraries.Initialize(args is ["--smoke-test"]);
        if (args is ["--smoke-test"])
        {
            return AotSmokeTest.Run();
        }

        var startHidden = args.Contains(LaunchAtLoginService.HiddenStartupArgument, StringComparer.Ordinal);
        var result = SingleInstance.Run(SingleInstance.UserEndpoint(), instance =>
            BuildAvaloniaApp(instance, startHidden).StartWithClassicDesktopLifetime(args, ShutdownMode.OnMainWindowClose),
            activateExisting: !startHidden);
        if (RestartAfterExit is { } restart)
        {
            using var process = System.Diagnostics.Process.Start(restart)
                ?? throw new InvalidOperationException("Could not restart NestDeck.");
        }

        return result;
    }

    public static AppBuilder BuildAvaloniaApp() => BuildAvaloniaApp(null);

    private static AppBuilder BuildAvaloniaApp(SingleInstance? instance, bool startHidden = false)
    {
        return AppBuilder.Configure(() => new App { Instance = instance, StartHidden = startHidden })
            .With(ApplicationFonts.CreateOptions())
            .UsePlatformDetect()
            .UseArc(arc => arc
                .UseArcControls()
                .UseArcCodeEditor()
                .UseArcMarkdown()
                .UseArcBlocks(blocks => blocks.UseSettings())
                .UseArcBlocksAi(ai => ai.UseAiChat())
                .WithTheme(theme => theme.MotionLevel(ArcMotionLevel.Full)));
    }
}
