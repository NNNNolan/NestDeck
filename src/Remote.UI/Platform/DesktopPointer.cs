using System.Runtime.InteropServices;
using Avalonia;

namespace Remote.UI.Platform;

internal static class DesktopPointer
{
    public static PixelPoint? GetPosition()
    {
        if (OperatingSystem.IsWindows())
        {
            return ShellTrayIcon.TryGetCursorRect(out var cursor) ? cursor.Position : null;
        }

        if (OperatingSystem.IsMacOS())
        {
            var snapshot = CGEventCreate(0);
            if (snapshot == 0)
            {
                return null;
            }

            try
            {
                var point = CGEventGetLocation(snapshot);
                return new PixelPoint((int)Math.Floor(point.X), (int)Math.Floor(point.Y));
            }
            finally
            {
                CFRelease(snapshot);
            }
        }

        if (!OperatingSystem.IsLinux() || string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")))
        {
            return null;
        }

        var display = XOpenDisplay(0);
        if (display == 0)
        {
            return null;
        }

        try
        {
            return XQueryPointer(display, XDefaultRootWindow(display), out _, out _,
                out var rootX, out var rootY, out _, out _, out _) != 0
                ? new PixelPoint(rootX, rootY)
                : null;
        }
        finally
        {
            XCloseDisplay(display);
        }
    }

    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")]
    private static extern nint CGEventCreate(nint source);

    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")]
    private static extern Point CGEventGetLocation(nint snapshot);

    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation")]
    private static extern void CFRelease(nint reference);

    [DllImport("libX11.so.6")]
    private static extern nint XOpenDisplay(nint name);

    [DllImport("libX11.so.6")]
    private static extern nint XDefaultRootWindow(nint display);

    [DllImport("libX11.so.6")]
    private static extern int XQueryPointer(nint display, nint window, out nint root,
        out nint child, out int rootX, out int rootY, out int windowX, out int windowY, out uint mask);

    [DllImport("libX11.so.6")]
    private static extern int XCloseDisplay(nint display);
}
