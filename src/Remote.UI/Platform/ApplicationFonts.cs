using Avalonia.Media;

namespace Remote.UI.Platform;

internal static class ApplicationFonts
{
    private static readonly string[] PreferredCjkFamilies =
        ["Microsoft YaHei UI", "DengXian", "等线", "Microsoft YaHei", "微软雅黑"];

    internal static FontManagerOptions CreateOptions() =>
        OperatingSystem.IsWindows()
            ? CreateOptions(SkiaSharp.SKFontManager.Default.FontFamilies, windows: true)
            : new FontManagerOptions();

    internal static FontManagerOptions CreateOptions(IEnumerable<string> installedFamilies, bool windows)
    {
        if (!windows)
        {
            return new FontManagerOptions();
        }

        var installed = new HashSet<string>(installedFamilies, StringComparer.OrdinalIgnoreCase);
        var family = PreferredCjkFamilies.FirstOrDefault(installed.Contains);
        return family is null ? new FontManagerOptions() : new FontManagerOptions
        {
            // Use one installed sans-serif CJK family before regional system fallbacks.
            FontFallbacks =
            [
                new FontFallback
                {
                    FontFamily = new FontFamily(family),
                    UnicodeRange = UnicodeRange.Parse("2E80-2FFF,3000-303F,3400-4DBF,4E00-9FFF,F900-FAFF,FE30-FE4F,FF00-FFEF")
                }
            ]
        };
    }
}
