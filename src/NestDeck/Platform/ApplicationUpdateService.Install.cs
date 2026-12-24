using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using NestDeck.Models.Updates;

namespace NestDeck.Platform;

internal sealed partial class ApplicationUpdateService
{
    private HttpClient CreateClient()
    {
        var client = new HttpClient(_handler ?? new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.None,
            UseCookies = false,
        }, disposeHandler: _handler is null);
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"NestDeck/{_currentVersion}");
        return client;
    }

    internal static string WindowsInstallerName(string version, Architecture architecture) =>
        architecture switch
        {
            Architecture.X64 => $"NestDeck-{version}-win-x64-setup.exe",
            Architecture.Arm64 => $"NestDeck-{version}-win-arm64-setup.exe",
            _ => throw new PlatformNotSupportedException(),
        };

    internal UpdateTarget? Target { get; init; }

    internal async Task<ProcessStartInfo?> InstallAsync(Uri release, Action<ProcessStartInfo> launch, CancellationToken cancellationToken)
    {
        var tag = ParseTag(release);
        if (!ReleaseVersion.TryParse(tag, out var version) || version.CompareTo(_currentVersion) <= 0)
        {
            throw new InvalidDataException("Invalid upgrade version.");
        }

        var target = Target ?? await UpdateTarget.DetectAsync(cancellationToken);
        var installer = target.AssetName(version.ToString());
        var root = new Uri($"{ApplicationInfo.RepositoryUrl}/releases/download/{Uri.EscapeDataString(tag)}/");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(10));
        var token = timeout.Token;
        using var http = CreateClient();
        using var checksums = new MemoryStream();
        await DownloadAsync(http, new Uri(root, "SHA256SUMS.txt"), checksums, 64 * 1024, token);
        checksums.Position = 0;
        using var reader = new StreamReader(checksums);
        var manifest = await reader.ReadToEndAsync(token);
        var entries = manifest.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(line => line.EndsWith("  " + installer, StringComparison.Ordinal)).ToArray();
        if (entries.Length != 1 || entries[0].Length != 66 + installer.Length ||
            !entries[0][..64].All(char.IsAsciiHexDigit))
        {
            throw new InvalidDataException("The installer checksum is missing or invalid.");
        }

        var directory = Directory.CreateTempSubdirectory("NestDeck-update-");
        var path = Path.Combine(directory.FullName, installer);
        var handedOff = false;
        try
        {
            await using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
            {
                await DownloadAsync(http, new Uri(root, installer), output, 512 * 1024 * 1024, token);
            }

            await using var file = File.OpenRead(path);
            var digest = await SHA256.HashDataAsync(file, token);
            if (!Convert.ToHexString(digest).Equals(entries[0][..64], StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("The installer checksum does not match.");
            }

            token.ThrowIfCancellationRequested();
            if (target.Kind != UpdateKind.Windows)
            {
                file.Position = 0;
                return await Task.Run(() => _installUnix(file, target, token), token);
            }

            var start = new ProcessStartInfo(path)
            {
                UseShellExecute = false,
                WorkingDirectory = directory.FullName,
                ArgumentList = { "/SP-", "/SILENT", "/NORESTART", "/NOCLOSEAPPLICATIONS", $"/RemoteUpdate={Environment.ProcessId}" },
            };
            if (Path.GetFileName(Environment.ProcessPath) is "NestDeck-win-x64.exe" or "NestDeck-win-arm64.exe")
            {
                start.ArgumentList.Add("/DIR=" + Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory));
            }

            token.ThrowIfCancellationRequested();
            launch(start);
            handedOff = true;
            return null;
        }
        finally
        {
            if (!handedOff)
            {
                File.Delete(path);
                directory.Delete();
            }
        }
    }

    private static async Task DownloadAsync(
        HttpClient http, Uri uri, Stream output, int limit, CancellationToken token)
    {
        for (var redirects = 0; redirects <= 4; redirects++)
        {
            using var response = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, token)
                .ConfigureAwait(false);
            if (IsRedirect(response.StatusCode) && response.Headers.Location is { } location)
            {
                uri = new Uri(uri, location);
                if (uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || uri.UserInfo.Length != 0 ||
                    uri.Host is not ("release-assets.githubusercontent.com" or "objects.githubusercontent.com"))
                {
                    throw new InvalidDataException("Unexpected release asset redirect.");
                }

                continue;
            }

            response.EnsureSuccessStatusCode();
            if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentLength > limit)
            {
                throw new InvalidDataException("Invalid update download.");
            }

            await using var input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            var buffer = new byte[81920];
            int count;
            while ((count = await input.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
            {
                if (count > limit - output.Length)
                {
                    throw new InvalidDataException("Update download exceeds the size limit.");
                }

                await output.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
            }

            if (output.Length == 0)
            {
                throw new InvalidDataException("Empty update download.");
            }

            return;
        }

        throw new InvalidDataException("Too many update redirects.");
    }
}
