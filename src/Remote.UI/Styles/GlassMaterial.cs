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
        var wash = new SolidColorBrush(((ISolidColorBrush)resources["OpaqueFallback"]!).Color);
        resources["WorkspaceWash"] = wash;
        resources["WorkspaceTint"] = CreateWorkspaceTint(dark, wash);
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

    private static DrawingBrush CreateWorkspaceTint(bool dark, IBrush wash)
    {
        var sky = dark
            ? Sweep((0, "#2262A3"), (.34, "#344684"), (.62, "#805184"), (.88, "#E07473"))
            : Sweep((0, "#61AFE9"), (.32, "#B9E0FF"), (.63, "#FFE2C8"), (.85, "#FF9384"));
        sky.EndPoint = new RelativePoint(1.14, .41, RelativeUnit.Relative);
        var sea = dark ? "#0D2052" : "#2650A7";
        var ridge = dark ? "#4D47A1" : "#9E9BE9";
        var coast = dark ? "#1C6491" : "#53ADD1";
        var area = new RectangleGeometry(new Rect(0, 0, 1, 1));
        var tint = new DrawingGroup();
        tint.Children.Add(new GeometryDrawing { Geometry = area, Brush = sky });
        tint.Children.Add(new GeometryDrawing { Geometry = area, Brush = Glow(1.06, 1.06, sea, ridge, .46) });
        tint.Children.Add(new GeometryDrawing { Geometry = area, Brush = Glow(-.12, 1.25, sea, coast, .32) });
        tint.Children.Add(new GeometryDrawing { Geometry = area, Brush = wash });
        return new DrawingBrush(tint) { Stretch = Stretch.Fill };
    }

    private static RadialGradientBrush Glow(double left, double top, string center, string edge, double innerRadius)
    {
        var origin = new RelativePoint(left, top, RelativeUnit.Relative);
        var color = Color.Parse(edge);
        return new RadialGradientBrush
        {
            Center = origin,
            GradientOrigin = origin,
            RadiusX = new RelativeScalar(1.1, RelativeUnit.Relative),
            RadiusY = new RelativeScalar(1.06, RelativeUnit.Relative),
            GradientStops =
            [
                new GradientStop(Color.Parse(center), innerRadius),
                new GradientStop(color, .72),
                new GradientStop(Color.FromArgb(0, color.R, color.G, color.B), .88)
            ]
        };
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
