using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Remote.UI.Models.Settings;
using Remote.UI.Platform;
using TKCode.Arc;
using DesignTokens = TKCode.Arc.DesignTokens;

namespace Remote.UI.Styles;

public static class Palette
{
    private static readonly (string Key, string Light, string Dark, string[] Tokens)[] Colors =
    [
        ("Canvas", "#38F1F6FD", "#4D11141C", []),
        ("Surface", "#94FFFFFF", "#B0242529", ["Surface"]),
        ("Panel", "#57FFFFFF", "#66242529", ["SurfaceMuted"]),
        ("Raised", "#EDFAFBFD", "#F2242529", ["SurfaceRaised"]),
        ("ImportGlass", "#94FFFFFF", "#AB242529", []),
        ("Ink", "#1D1D1F", "#F5F5F7", ["Foreground"]),
        ("Muted", "#414C60", "#CAD0DD", ["TextMuted", "TextSecondary"]),
        ("Line", "#16323943", "#1BFFFFFF", ["Border"]),
        ("Hairline", "#10323943", "#11FFFFFF", ["BorderSubtle"]),
        ("Accent", "#007AFF", "#0A84FF", ["Accent", "ControlOn", "Series1"]),
        ("AccentStrong", "#0066D6", "#409CFF", ["AccentStrong"]),
        ("AccentWash", "#16007AFF", "#1F0A84FF", ["AccentSubtle"]),
        ("AccentInk", "#FFFFFF", "#FFFFFF", ["AccentForeground"]),
        ("Success", "#248A3D", "#30D158", ["Success"]),
        ("SuccessWash", "#1434C759", "#1F30D158", ["SuccessSubtle"]),
        ("Blue", "#007AFF", "#64D2FF", ["Series2"]),
        ("Folder", "#D18A16", "#E0A327", []),
        ("FolderHighlight", "#FFD34E", "#FFD86B", []),
        ("Amber", "#A86400", "#FF9F0A", ["Warning", "Series4"]),
        ("AmberWash", "#17FF9500", "#1FFF9F0A", ["WarningSubtle"]),
        ("Danger", "#D92D20", "#FF453A", ["Danger"]),
        ("DangerWash", "#17FF3B30", "#21FF453A", ["DangerSubtle"]),
        ("Lavender", "#AF52DE", "#BF5AF2", ["Series3"]),
        ("RailGlass", "#3DFFFFFF", "#0FEBF1FF", []),
        ("HostGlass", "#8AFFFFFF", "#1AEBF2FF", []),
        ("HostPanel", "#40F7FBFF", "#3D151820", []),
        ("HostPrimary", "#066ADB", "#0870DF", []),
        ("HostActionWash", "#0F3C3C48", "#0FFFFFFF", []),
        ("HostControl", "#CCFFFFFF", "#26EBF2FF", []),
        ("HostLink", "#004CA6", "#94D4FF", []),
        ("HostLive", "#29BF56", "#30D158", []),
        ("HostSlider", "#FFFFFF", "#38EBF2FF", []),
        ("HostWell", "#17464650", "#17FFFFFF", []),
        ("HostRaised", "#B8FAFCFF", "#B821242E", []),
        ("HostVeil", "#4D191E29", "#66000000", []),
        ("FileGlass", "#94FFFFFF", "#AB18191D", []),
        ("TitleGlass", "#3BFFFFFF", "#47131417", []),
        ("MonitorPurple", "#5856D6", "#AC9AFF", []),
        ("TerminalSurface", "#C4FFFFFF", "#C7090B10", []),
        ("TerminalInk", "#1D1D1F", "#F5F5F7", []),
        ("TerminalMuted", "#6E6E73", "#A1A1A6", []),
        ("TerminalSelection", "#1C007AFF", "#290A84FF", []),
        ("TerminalCursor", "#007AFF", "#0A84FF", []),
        ("OpaqueFallback", "#F7F9FD", "#171A23", [])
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
        app.Resources["HostNameSize"] = 13.5 * scale;
        app.Resources["HostBodySize"] = 12.5 * scale;
        app.Resources["HostEndpointSize"] = 11.5 * scale;
        app.Resources["TerminalFontFamily"] = terminalFont;
        app.Resources["TerminalFontSize"] = (double)terminalSize;
        foreach (var size in FontSizes)
        {
            app.Resources[FontSizeResource(size)] = size * scale;
        }

        GlassMaterial.Apply(app.Resources, dark);
        SetTransparency(transparency);
        ThemeChanged?.Invoke(null, EventArgs.Empty);
    }

    public const int DefaultWindowTransparency = 64;

    public static void AttachWindow(ArcWindow window, bool workspace = false)
    {
        window.TransparencyLevelHint =
        [
            WindowTransparencyLevel.AcrylicBlur,
            WindowTransparencyLevel.Blur,
            WindowTransparencyLevel.Transparent
        ];
        window.Opened += OnWindowOpened;
        TextOptions.SetTextRenderingMode(window, TextRenderingMode.Antialias);
        window.Bind(TemplatedControl.BackgroundProperty, new DynamicResourceExtension(workspace ? "WorkspaceTint" : "WindowTint"));
        window.Bind(TemplatedControl.ForegroundProperty, new DynamicResourceExtension("Ink"));
        window.Bind(TemplatedControl.FontFamilyProperty, new DynamicResourceExtension("UiFontFamily"));
        window.Bind(TemplatedControl.FontSizeProperty, new DynamicResourceExtension(
            FontSizeResource(AppearancePreferences.DefaultUiFontSize)));
        window.Bind(TopLevel.TransparencyBackgroundFallbackProperty, new DynamicResourceExtension("OpaqueFallback"));
    }

    private static void OnWindowOpened(object? sender, EventArgs args)
    {
        if (sender is not ArcWindow window)
        {
            return;
        }

        var supported = OperatingSystem.IsWindows()
            ? WindowsBackdrop.TryEnable(window)
            : window.ActualTransparencyLevel != WindowTransparencyLevel.None;
        if (!supported)
        {
            window.TransparencyLevelHint = [WindowTransparencyLevel.None];
            window.Bind(TemplatedControl.BackgroundProperty, new DynamicResourceExtension("OpaqueFallback"));
        }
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

    public static void SetTransparency(int? transparency)
    {
        var resources = Application.Current!.Resources;
        var baseColor = ((ISolidColorBrush)resources["OpaqueFallback"]!).Color;
        var level = Math.Clamp(transparency ?? DefaultWindowTransparency, 0, 100);
        var alpha = (byte)Math.Round(255d * (1d - level * 0.0075), MidpointRounding.AwayFromZero);
        resources["WindowTint"] = new SolidColorBrush(
            Color.FromArgb(alpha, baseColor.R, baseColor.G, baseColor.B));
        ((DrawingBrush)resources["WorkspaceTint"]!).Opacity = alpha / 255d;
        ((SolidColorBrush)resources["WorkspaceWash"]!).Opacity = Math.Max(0, 1 - level / (double)DefaultWindowTransparency);
    }
}
