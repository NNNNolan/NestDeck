using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Avalonia.Controls;
using Microsoft.Win32;

namespace Remote.UI.Platform;

[SupportedOSPlatform("windows")]
internal static class WindowsBackdrop
{
    private const int SystemBackdropType = 38;
    private const int DesktopAcrylic = 3;

    internal static bool TryEnable(Window window)
    {
        if (window.TryGetPlatformHandle() is not { HandleDescriptor: "HWND" } handle)
        {
            return window.ActualTransparencyLevel != WindowTransparencyLevel.None;
        }

        try
        {
            if (Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                    "EnableTransparency", null) is 0)
            {
                return false;
            }
        }
        catch (Exception error) when (error is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            Trace.TraceWarning("Cannot read Windows transparency preference: {0}", error.Message);
            return false;
        }

        if (window.ActualTransparencyLevel != WindowTransparencyLevel.Transparent)
        {
            return window.ActualTransparencyLevel != WindowTransparencyLevel.None;
        }

        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22621))
        {
            var result = DwmSetWindowAttribute(handle.Handle, SystemBackdropType, DesktopAcrylic, sizeof(int));
            if (result >= 0)
            {
                return true;
            }

            Trace.TraceWarning("Desktop Acrylic failed with HRESULT 0x{0:X8}.", result);
        }

        return false;
    }

    [DllImport("dwmapi.dll", ExactSpelling = true)]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, in int value, int size);
}
