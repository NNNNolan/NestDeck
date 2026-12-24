using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using SkiaSharp;

namespace NestDeck.UI.Tests;

internal static class RenderedFrameSampler
{
    public static SKColor Sample(Visual visual, Rect sample)
    {
        using var frame = new RenderTargetBitmap(new PixelSize(
            Math.Max(1, (int)Math.Ceiling(visual.Bounds.Width)),
            Math.Max(1, (int)Math.Ceiling(visual.Bounds.Height))));
        frame.Render(visual);

        var alphaFormat = frame.AlphaFormat ?? Avalonia.Platform.AlphaFormat.Premul;
        using var bitmap = new SKBitmap(new SKImageInfo(
            frame.PixelSize.Width,
            frame.PixelSize.Height,
            SKColorType.Bgra8888,
            ToSkiaAlphaType(alphaFormat)));
        using (var framebuffer = new SkiaLockedFramebuffer(bitmap, alphaFormat))
        {
            frame.CopyPixels(framebuffer);
        }

        var x = Math.Clamp(
            (int)Math.Round(sample.Center.X),
            0,
            bitmap.Width - 1);
        var y = Math.Clamp(
            (int)Math.Round(sample.Center.Y),
            0,
            bitmap.Height - 1);
        return bitmap.GetPixel(x, y);
    }

    private static SKAlphaType ToSkiaAlphaType(AlphaFormat alphaFormat) =>
        alphaFormat switch
        {
            AlphaFormat.Premul => SKAlphaType.Premul,
            AlphaFormat.Unpremul => SKAlphaType.Unpremul,
            AlphaFormat.Opaque => SKAlphaType.Opaque,
            _ => throw new InvalidOperationException(
                $"Unsupported alpha format '{alphaFormat}'.")
        };

    private sealed class SkiaLockedFramebuffer(
        SKBitmap bitmap,
        AlphaFormat alphaFormat) : ILockedFramebuffer
    {
        public IntPtr Address => bitmap.GetPixels();

        public PixelSize Size => new(bitmap.Width, bitmap.Height);

        public int RowBytes => bitmap.RowBytes;

        public Vector Dpi => new(96, 96);

        public PixelFormat Format => PixelFormat.Bgra8888;

        public AlphaFormat AlphaFormat => alphaFormat;

        public void Dispose()
        {
        }
    }
}
