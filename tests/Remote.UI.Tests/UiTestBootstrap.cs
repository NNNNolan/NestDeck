using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Remote.UI;
using Remote.UI.Platform;
using Remote.UI.ViewModels.Sftp;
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

internal static class FileTableTestHelpers
{
    internal static string[] RenderedFileNames(Table table)
    {
        Dispatcher.UIThread.RunJobs();
        return table.GetVisualDescendants()
            .OfType<TextBlock>()
            .Where(block =>
                block.IsEffectivelyVisible &&
                block.DataContext is SftpFileItemViewModel file &&
                block.Text == file.Name)
            .Select(block => (
                Name: block.Text!,
                Position: block.TranslatePoint(default, table)))
            .Where(item => item.Position is not null)
            .OrderBy(item => item.Position!.Value.Y)
            .Select(item => item.Name)
            .ToArray();
    }
}
