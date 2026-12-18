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
        ("Canvas", "#F4F4F5", "#111111", []),
        ("TitleBar", "#FFFFFF", "#141414", []),
        ("Rail", "#FCFCFC", "#141414", []),
        ("Panel", "#FCFCFC", "#1E1E1E", ["SurfaceMuted"]),
        ("Workspace", "#FFFFFF", "#191919", []),
        ("Surface", "#FFFFFF", "#202020", ["Surface"]),
        ("Raised", "#FFFFFF", "#202020", ["SurfaceRaised"]),
        ("SurfaceSubtle", "#F8F8F8", "#242424", []),
        ("Line", "#E9E9E9", "#2B2B2B", ["Border"]),
        ("Hairline", "#EEEEEE", "#262626", ["BorderSubtle"]),
        ("Ink", "#0B0B0B", "#F2F2F2", ["Foreground"]),
        ("Muted", "#585858", "#B4B4B4", ["TextSecondary"]),
        ("Subdued", "#7D7D7D", "#8C8C8C", ["TextMuted"]),
        ("Accent", "#0562EF", "#6BA3FF", ["Accent", "ControlOn", "Series1"]),
        ("AccentStrong", "#0054D7", "#87B5FF", ["AccentStrong"]),
        ("AccentWash", "#E8F1FE", "#1D3151", ["AccentSubtle"]),
        ("AccentBorder", "#B7D2FB", "#355E9B", []),
        ("AccentInk", "#FFFFFF", "#111111", ["AccentForeground"]),
        ("Success", "#1B7F4B", "#6ECF9B", ["Success"]),
        ("SuccessWash", "#E3F0E7", "#1E2E23", ["SuccessSubtle"]),
        ("Amber", "#976000", "#E2B25E", ["Warning", "Series4"]),
        ("AmberWash", "#FFF3D8", "#322818", ["WarningSubtle"]),
        ("Danger", "#C43227", "#FF8A80", ["Danger"]),
        ("DangerWash", "#FDECEA", "#391D1B", ["DangerSubtle"]),
        ("Blue", "#0562EF", "#6BA3FF", ["Series2"]),
        ("Lavender", "#5856D6", "#AC9AFF", ["Series3"]),
        ("Folder", "#0562EF", "#6BA3FF", []),
        ("FolderHighlight", "#B7D2FB", "#355E9B", []),
        ("HostVeil", "#61000000", "#85000000", []),
        ("TerminalSurface", "#FAFAFA", "#111213", []),
        ("TerminalInk", "#24272C", "#E7E8EA", []),
        ("TerminalMuted", "#7D7D7D", "#8C8C8C", []),
        ("TerminalSelection", "#240562EF", "#406BA3FF", []),
        ("TerminalCursor", "#0562EF", "#6BA3FF", []),
        ("OpaqueFallback", "#FFFFFF", "#202020", [])
    ];
    private static readonly int[] FontSizes = [10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20, 21, 22, 25, 26];
    private static readonly Lazy<(string Name, double Size)[]> ArcTypeSizes = new(ReadArcTypeSizes);

    public static event EventHandler? ThemeChanged;

    public static bool IsDark { get; private set; }

    internal static int CornerIndex { get; private set; }
    internal static int DensityIndex { get; private set; }

    public static void Apply(
        bool dark,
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
        CornerIndex = preferences?.CornerIndex ?? 1;
        DensityIndex = preferences?.DensityIndex ?? 0;
        ArcTheme.Apply(theme =>
        {
            theme.Appearance(dark ? ArcAppearance.Dark : ArcAppearance.Light);
            theme.Token("RadiusControl", CornerIndex switch { 0 => "4", 2 => "10", _ => "7" });
            theme.Token("RadiusPanel", CornerIndex switch { 0 => "6", 2 => "16", _ => "12" });
            theme.Token("ControlSizeMD", DensityIndex == 1 ? "28" : "32");
            theme.Token("ControlSizeSM", DensityIndex == 1 ? "24" : "28");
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

        app.Resources[DesignTokens.SettingsPageTokens.Key(DesignTokens.SettingsPageTokenKind.NavBackground)] = app.Resources["Panel"];
        app.Resources[DesignTokens.SettingsPageTokens.Key(DesignTokens.SettingsPageTokenKind.NavWidth)] = 216d;
        app.Resources["UiFontFamily"] = uiFont;
        app.Resources["HostNameSize"] = 13.5 * scale;
        app.Resources["HostBodySize"] = 12.5 * scale;
        app.Resources["HostEndpointSize"] = 11.5 * scale;
        app.Resources["TerminalFontFamily"] = terminalFont;
        app.Resources["TerminalFontSize"] = (double)terminalSize;
        foreach (var size in FontSizes)
        {
            var key = FontSizeResource(size);
            if (!app.Resources.TryGetValue(key, out var current) || !Equals(current, size * scale))
            {
                app.Resources[key] = size * scale;
            }
        }

        ThemeChanged?.Invoke(null, EventArgs.Empty);
    }

    public static void AttachWindow(ArcWindow window, bool workspace = false)
    {
        window.TransparencyLevelHint = [WindowTransparencyLevel.None];
        TextOptions.SetTextRenderingMode(window, TextRenderingMode.Antialias);
        window.Bind(TemplatedControl.BackgroundProperty, new DynamicResourceExtension(workspace ? "Canvas" : "Surface"));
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
}
