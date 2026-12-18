using System.Diagnostics;

namespace Remote.UI.Platform;

internal static class SystemBrowser
{
    internal static void Open(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        if (!uri.IsAbsoluteUri || uri.Scheme != Uri.UriSchemeHttps)
        {
            throw new InvalidOperationException("Only HTTPS links can be opened.");
        }

        var startInfo = CreateStartInfo(uri);
        using var process = Process.Start(startInfo);
        if (process is null)
        {
            throw new IOException("The default browser could not be started.");
        }
    }

    internal static ProcessStartInfo CreateStartInfo(Uri uri)
    {
        if (OperatingSystem.IsWindows())
        {
            return new ProcessStartInfo(uri.AbsoluteUri)
            {
                UseShellExecute = true,
            };
        }

        var startInfo = new ProcessStartInfo(
            OperatingSystem.IsMacOS() ? "/usr/bin/open" : "xdg-open");
        startInfo.ArgumentList.Add(uri.AbsoluteUri);
        return startInfo;
    }
}
