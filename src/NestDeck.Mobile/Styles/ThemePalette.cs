using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Styling;
using TKCode.Arc;

namespace NestDeck.Mobile.Styles;

public static class ThemePalette
{
    private static readonly (string Key, string Light, string Dark, string[] Tokens)[] Colors =
    [
        ("Canvas", "#F4F4F5", "#111111", []),
        ("Surface", "#FFFFFF", "#191919", ["Surface"]),
        ("SurfaceAlt", "#F8F8F8", "#202020", ["SurfaceMuted"]),
        ("SurfaceMuted", "#F0F0F2", "#242424", ["SurfaceRaised"]),
        ("Line", "#E9E9E9", "#2B2B2B", ["Border"]),
        ("Hairline", "#EEEEEE", "#262626", ["BorderSubtle"]),
        ("Ink", "#0B0B0B", "#F2F2F2", ["Foreground"]),
        ("Muted", "#585858", "#B4B4B4", ["TextSecondary"]),
        ("Subdued", "#7D7D7D", "#8C8C8C", ["TextMuted"]),
        ("Accent", "#0562EF", "#6BA3FF", ["Accent", "ControlOn"]),
        ("AccentStrong", "#0054D7", "#87B5FF", ["AccentStrong"]),
        ("AccentWash", "#E8F1FE", "#1D3151", ["AccentSubtle"]),
        ("AccentBorder", "#B7D2FB", "#355E9B", []),
        ("AccentInk", "#FFFFFF", "#111111", ["AccentForeground"]),
        ("Success", "#1B7F4B", "#6ECF9B", ["Success"]),
        ("SuccessWash", "#E3F0E7", "#1E2E23", ["SuccessSubtle"]),
        ("Warning", "#976000", "#E2B25E", ["Warning"]),
        ("WarningWash", "#FFF3D8", "#322818", ["WarningSubtle"]),
        ("Danger", "#C43227", "#FF8A80", ["Danger"]),
        ("DangerWash", "#FDECEA", "#391D1B", ["DangerSubtle"]),
        ("TerminalSurface", "#FAFAFA", "#111213", []),
        ("TerminalInk", "#24272C", "#E7E8EA", []),
        ("TerminalMuted", "#7D7D7D", "#8C8C8C", []),
        ("TerminalCursor", "#0562EF", "#6BA3FF", []),
        ("TerminalSelection", "#D3E4FD", "#28456F", []),
        ("Scrim", "#66000000", "#99000000", []),
        ("OpaqueFallback", "#FFFFFF", "#191919", []),
    ];

    public static bool IsDark { get; private set; }

    public static event EventHandler? ThemeChanged;

    public static bool ResolveDark(string mode)
    {
        return mode switch
        {
            "Dark" => true,
            "Light" => false,
            _ => Application.Current?.PlatformSettings?.GetColorValues().ThemeVariant
                == PlatformThemeVariant.Dark,
        };
    }

    public static void Apply(string mode, double terminalFontSize, double terminalLineHeight)
    {
        var app = Application.Current
            ?? throw new InvalidOperationException("The application must exist before applying the theme.");
        var dark = ResolveDark(mode);
        IsDark = dark;
        app.RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light;

        ArcTheme.Apply(theme =>
        {
            theme.Appearance(dark ? ArcAppearance.Dark : ArcAppearance.Light);
            theme.Token("RadiusControl", "10");
            theme.Token("RadiusPanel", "14");
            theme.Token("ControlSizeMD", "44");
            theme.Token("ControlSizeSM", "36");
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

        app.Resources["UiFontFamily"] = new FontFamily("Inter, Segoe UI, Microsoft YaHei UI, Helvetica, sans-serif");
        app.Resources["TerminalFontFamily"] = new FontFamily("Cascadia Mono, Consolas, Menlo, monospace");
        app.Resources["TerminalFontSize"] = terminalFontSize;
        app.Resources["TerminalLineHeight"] = terminalLineHeight;
        app.Resources["UiFontSize11"] = 11d;
        app.Resources["UiFontSize12"] = 12d;
        app.Resources["UiFontSize13"] = 13d;
        app.Resources["UiFontSize14"] = 14d;
        app.Resources["UiFontSize15"] = 15d;
        app.Resources["UiFontSize18"] = 18d;
        app.Resources["UiFontSize21"] = 21d;
        app.Resources["UiFontSize24"] = 24d;
        app.Resources["UiFontWeightBold"] = FontWeight.Bold.ToString(CultureInfo.InvariantCulture);

        ThemeChanged?.Invoke(null, EventArgs.Empty);
    }
}
