using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using TKCode.Arc.DesignTokens;

namespace Remote.UI.Styles;

internal static class GlassMaterial
{
    private static readonly Lazy<ImageBrush> Grain = new(CreateGrain);

    internal static void Apply(IResourceDictionary resources, bool dark)
    {
        resources["AmbientGlass"] = dark
            ? Sweep((0, "#58212C3C"), (.30, "#3A13202B"), (.68, "#4210171D"), (1, "#662B2934"))
            : Sweep((0, "#5DB7CFE7"), (.32, "#49E9F2F8"), (.70, "#54F0F2F5"), (1, "#5BDCCFDA"));
        resources["GlassDispersion"] = dark
            ? Sweep((0, "#00184D78"), (.18, "#123E9BDD"), (.43, "#00101218"), (.64, "#1158B8D8"), (.82, "#00101B29"), (1, "#0EB37BCB"))
            : Sweep((0, "#00FFFFFF"), (.18, "#1677C9FF"), (.43, "#00FFFFFF"), (.64, "#1086E7C9"), (.82, "#00FFFFFF"), (1, "#0F7D7BCA"));
        resources["ChromeLight"] = dark
            ? Sweep((0, "#653C4C60"), (.26, "#432A3440"), (.65, "#4C171B22"), (1, "#3D302D35"))
            : Sweep((0, "#88F5FCFF"), (.28, "#5FE4EFF8"), (.66, "#74FAFBFD"), (1, "#55EEE7EF"));
        resources["GlassEdge"] = dark
            ? Sweep((0, "#D8F6FEFF"), (.17, "#86B9E7FA"), (.45, "#182B3644"), (.73, "#3460B7DD"), (1, "#72D8B9E3"))
            : Sweep((0, "#FFFFFF"), (.18, "#D5F3FBFF"), (.44, "#56637A92"), (.73, "#477A8FA8"), (1, "#91DFC9DE"));
        resources["GlassLip"] = dark
            ? Sweep((0, "#78081018"), (.38, "#120A1118"), (.72, "#0F75B7D6"), (1, "#4E86C1DE"))
            : Sweep((0, "#663D5267"), (.36, "#0F60758A"), (.72, "#14FFFFFF"), (1, "#6BFFFFFF"));
        resources["GlassGrain"] = Grain.Value;

        resources[GlassPaneTokens.Key(GlassPaneTokenKind.Tint)] = Color.Parse(dark ? "#61242529" : "#5CFFFFFF");
        resources[GlassPaneTokens.Key(GlassPaneTokenKind.FallbackTint)] = Color.Parse(dark ? "#D91A1B1F" : "#DFFFFFFF");
        resources[GlassPaneTokens.Key(GlassPaneTokenKind.EdgeLight)] = Color.Parse(dark ? "#B4E5F5FF" : "#F2FFFFFF");
        resources[GlassPaneTokens.Key(GlassPaneTokenKind.EdgeShade)] = Color.Parse(dark ? "#79070F18" : "#6250667D");
        resources[GlassPaneTokens.Key(GlassPaneTokenKind.Glaze)] = Color.Parse(dark ? "#23506980" : "#5EF8FCFF");
        resources[GlassPaneTokens.Key(GlassPaneTokenKind.Sheen)] = Color.Parse(dark ? "#20D7EFFF" : "#40FFFFFF");
        resources[GlassPaneTokens.Key(GlassPaneTokenKind.SheenRadius)] = 210d;
        resources[GlassPaneTokens.Key(GlassPaneTokenKind.LensFill)] = Color.Parse(dark ? "#2F83A6BC" : "#48FFFFFF");
        resources[GlassPaneTokens.Key(GlassPaneTokenKind.LensRim)] = Color.Parse(dark ? "#78BDEBFA" : "#BEFFFFFF");
        resources[GlassPaneTokens.Key(GlassPaneTokenKind.BlurRadius)] = 26d;
    }

    private static LinearGradientBrush Sweep(params (double Offset, string Color)[] stops)
    {
        var brush = new LinearGradientBrush { StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                                              EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative) };
        foreach (var stop in stops)
        {
            brush.GradientStops.Add(new GradientStop(Color.Parse(stop.Color), stop.Offset));
        }

        return brush;
    }

    private static ImageBrush CreateGrain()
    {
        const int side = 96;
        var bitmap = new WriteableBitmap(new PixelSize(side, side), new Vector(96, 96),
            PixelFormat.Bgra8888, AlphaFormat.Premul);
        using var buffer = bitmap.Lock();
        var pixels = new byte[buffer.RowBytes * side];
        var random = new Random(127);
        for (var row = 0; row < side; row++)
        {
            for (var column = 0; column < side; column++)
            {
                var offset = row * buffer.RowBytes + column * 4;
                var alpha = random.Next(3) == 0 ? (byte)random.Next(2, 7) : (byte)0;
                var shade = random.Next(3) == 0 ? alpha : (byte)0;
                pixels[offset] = pixels[offset + 1] = pixels[offset + 2] = shade;
                pixels[offset + 3] = alpha;
            }
        }

        Marshal.Copy(pixels, 0, buffer.Address, pixels.Length);
        return new ImageBrush(bitmap)
        {
            DestinationRect = new RelativeRect(0, 0, side, side, RelativeUnit.Absolute),
            TileMode = TileMode.Tile,
        };
    }
}
