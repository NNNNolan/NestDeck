using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Remote.UI.Models.Settings;
using TKCode.Arc;
using DesignTokens = TKCode.Arc.DesignTokens;

namespace Remote.UI.Styles;

public static class Palette
{
    private static readonly (string Key, string Light, string Dark, string[] Tokens)[] Colors =
    [
        ("WindowTint", "#9EF4F9FC", "#AD111B26", []),
        ("Canvas", "#17F4F9FD", "#171C2933", []),
        ("Surface", "#8FF8FCFD", "#92283542", ["Surface"]),
        ("Panel", "#4DEDF4F8", "#5B26333E", ["SurfaceMuted"]),
        ("Raised", "#E8F8FAFC", "#EB293843", ["SurfaceRaised"]),
        ("ImportGlass", "#90F1F7FC", "#8A405466", []),
        ("Ink", "#1D303D", "#EDF3F6", ["Foreground"]),
        ("Muted", "#506575", "#ADBFCA", ["TextMuted", "TextSecondary"]),
        ("Line", "#738B9FAA", "#667E97A6", ["Border"]),
        ("Hairline", "#47839CA8", "#477C939F", ["BorderSubtle"]),
        ("Accent", "#176D64", "#8DE0C1", ["Accent", "Success", "Series1"]),
        ("AccentWash", "#ABDAECE5", "#9630524F", ["AccentSubtle", "SuccessSubtle"]),
        ("AccentInk", "#FFFFFF", "#102C29", ["AccentForeground"]),
        ("Blue", "#386D9B", "#8EC4E6", ["Series2"]),
        ("Amber", "#8D601F", "#E4BC81", ["Warning", "Series4"]),
        ("Lavender", "#755791", "#C6B1E1", ["Series3"]),
        ("RailGlass", "#61DDEEF5", "#66212D38", []),
        ("HostGlass", "#54EBF3F6", "#6324323C", []),
        ("FileGlass", "#70F0F6FA", "#6F27333D", []),
        ("TitleGlass", "#63EAF2F8", "#63202F3A", []),
        ("OpaqueFallback", "#EAF1F5", "#202C36", [])
    ];
    private static readonly int[] FontSizes = [10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 21, 22, 25, 26];
    private static readonly Lazy<(string Name, double Size)[]> ArcTypeSizes = new(ReadArcTypeSizes);

    public static event EventHandler? ThemeChanged;

    public static bool IsDark { get; private set; }

    public static void Apply(
        bool dark,
        int? transparency = null,
        AppearancePreferences? preferences = null)
    {
        var app = Application.Current
            ?? throw new InvalidOperationException("The application must exist before applying the palette.");

        var fonts = AppearanceFonts.Current;
        var uiFont = fonts.Resolve(preferences?.UiFontFamily, terminal: false);
        var terminalFont = fonts.Resolve(preferences?.TerminalFontFamily, terminal: true);
        var uiSize = preferences?.UiFontSize ?? AppearancePreferences.DefaultUiFontSize;
        var terminalSize = preferences?.TerminalFontSize ?? AppearancePreferences.DefaultTerminalFontSize;
        var scale = (double)uiSize / AppearancePreferences.DefaultUiFontSize;

        IsDark = dark;
        ArcTheme.Apply(theme =>
        {
            theme.Appearance(dark ? ArcAppearance.Dark : ArcAppearance.Light);
            theme.BodyFontFamily(uiFont);
            theme.DisplayFontFamily(uiFont);
            theme.MonoFontFamily(terminalFont);
            foreach (var (name, size) in ArcTypeSizes.Value)
            {
                theme.Token(name, (size * scale).ToString(CultureInfo.InvariantCulture));
            }

            foreach (var (key, light, night, tokens) in Colors)
            {
                var color = Color.Parse(dark ? night : light);
                app.Resources[key] = new SolidColorBrush(color);
                foreach (var token in tokens)
                {
                    theme.Token(token, color.ToString());
                }
            }
        });

        app.Resources["UiFontFamily"] = uiFont;
        app.Resources["TerminalFontFamily"] = terminalFont;
        app.Resources["TerminalFontSize"] = (double)terminalSize;
        foreach (var size in FontSizes)
        {
            app.Resources[FontSizeResource(size)] = size * scale;
        }

        PublishGlassDefaults(dark);
        PublishWindowTint(dark, transparency);
        ThemeChanged?.Invoke(null, EventArgs.Empty);
    }

    public static void SetTransparency(bool dark, int? transparency)
    {
        PublishWindowTint(dark, transparency);
    }

    public static int GetDefaultWindowTransparency(bool dark)
    {
        var windowTint = Colors.Single(item => item.Key == "WindowTint");
        var alpha = Color.Parse(dark ? windowTint.Dark : windowTint.Light).A;
        return (int)Math.Round(
            100d * (1d - alpha / 255d),
            MidpointRounding.AwayFromZero);
    }

    public static void AttachWindow(ArcWindow window)
    {
        window.TransparencyLevelHint =
        [
            WindowTransparencyLevel.AcrylicBlur,
            WindowTransparencyLevel.Blur,
            WindowTransparencyLevel.Transparent
        ];
        window.Bind(TemplatedControl.BackgroundProperty, new DynamicResourceExtension("WindowTint"));
        window.Bind(TemplatedControl.ForegroundProperty, new DynamicResourceExtension("Ink"));
        window.Bind(TemplatedControl.FontFamilyProperty, new DynamicResourceExtension("UiFontFamily"));
        window.Bind(TemplatedControl.FontSizeProperty, new DynamicResourceExtension(
            FontSizeResource(AppearancePreferences.DefaultUiFontSize)));
        window.Bind(TopLevel.TransparencyBackgroundFallbackProperty, new DynamicResourceExtension("OpaqueFallback"));
    }

    internal static DynamicResourceExtension UiFontSize(int size) =>
        new(FontSizeResource(size));

    private static string FontSizeResource(int size) =>
        "UiFontSize" + size.ToString(CultureInfo.InvariantCulture);

    private static (string Name, double Size)[] ReadArcTypeSizes()
    {
        var defaults = ArcTheme.Manager.Compute(ArcThemeState.Default, false);
        return Enum.GetValues<DesignTokens.ArcDesignTokenKind>()
            .Where(kind => kind.ToString().StartsWith("Type", StringComparison.Ordinal))
            .Select(kind => (kind.ToString(), (double)defaults[DesignTokens.ArcDesignTokens.Key(kind)]))
            .ToArray();
    }

    private static void PublishWindowTint(bool dark, int? transparency)
    {
        var windowTint = Colors.Single(item => item.Key == "WindowTint");
        var baseColor = Color.Parse(dark ? windowTint.Dark : windowTint.Light);
        var color = baseColor;
        if (transparency is int configured)
        {
            var alpha = (byte)Math.Round(
                255d * (1d - Math.Clamp(configured, 0, 100) / 100d),
                MidpointRounding.AwayFromZero);
            color = Color.FromArgb(
                alpha,
                baseColor.R,
                baseColor.G,
                baseColor.B);
        }

        Application.Current!.Resources["WindowTint"] = new SolidColorBrush(
            color);
    }

    private static void PublishGlassDefaults(bool dark)
    {
        var app = Application.Current!;
        var tint = dark
            ? Color.FromArgb(0x33, 0x10, 0x17, 0x1F)
            : Color.FromArgb(0x33, 0xF4, 0xF8, 0xFA);
        var fallbackTint = dark
            ? Color.FromArgb(0x61, 0x10, 0x17, 0x1F)
            : Color.FromArgb(0x61, 0xF4, 0xF8, 0xFA);
        app.Resources[
            DesignTokens.GlassPaneTokens.Key(
                DesignTokens.GlassPaneTokenKind.Tint)] = tint;
        app.Resources[
            DesignTokens.GlassPaneTokens.Key(
                DesignTokens.GlassPaneTokenKind.FallbackTint)] = fallbackTint;
        app.Resources[
            DesignTokens.GlassPaneTokens.Key(
                DesignTokens.GlassPaneTokenKind.BlurRadius)] = 0d;
    }
}
