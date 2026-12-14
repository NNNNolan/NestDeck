using Avalonia;
using Avalonia.Headless;
using Remote.UI;
using Remote.UI.Platform;
using TKCode.Arc;
using TKCode.Arc.Motion;

[assembly: AvaloniaTestApplication(typeof(Remote.UI.Tests.TestAppBuilder))]
[assembly: AvaloniaTestIsolation(AvaloniaTestIsolationLevel.PerAssembly)]

namespace Remote.UI.Tests;

public static class TestAppBuilder
{
    public static AppBuilder BuildAvaloniaApp()
    {
        return AppBuilder.Configure<App>()
            .With(ApplicationFonts.CreateOptions())
            .UseSkia()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions
            {
                UseHeadlessDrawing = false,
                OverlayPopups = true
            })
            .UseArc(arc => arc
                .UseArcControls()
                .UseArcCodeEditor()
                .UseArcMarkdown()
                .UseArcBlocks(blocks => blocks.UseSettings())
                .UseArcBlocksAi(ai => ai.UseAiChat())
                .UseArcSpecial(special => special.UseGlass())
                .WithTheme(theme => theme.MotionLevel(ArcMotionLevel.Off)));
    }
}

internal static class UiTestRunner
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static readonly HeadlessUnitTestSession Session =
        HeadlessUnitTestSession.GetOrStartForAssembly(typeof(TestAppBuilder).Assembly);

    public static async Task RunAsync(
        Func<Task> action,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        await Gate.WaitAsync(cancellationToken);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            await Session.Dispatch<bool>(
                async () =>
                {
                    await action();
                    return true;
                },
                timeout.Token);
        }
        finally
        {
            Gate.Release();
        }
    }
}
