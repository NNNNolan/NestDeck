using System.Net;
using System.Text.RegularExpressions;

namespace NestDeck.Ssh.OhMyPosh;

public sealed class OhMyPoshThemeStore
{
    public const string DownloadedPrefix = "download:";
    public const int MaximumThemeBytes = 64 * 1024;
    private const int MaximumNameCharacters = 64;
    private static readonly Uri ThemeBaseUri = new(
        "https://raw.githubusercontent.com/JanDeDobbeleer/oh-my-posh/main/themes/");
    private static readonly Regex ThemeNamePattern = new(
        "^[a-z0-9](?:[a-z0-9._-]{0,62})$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly HttpClient SharedHttpClient = new(
        new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
        })
    {
        Timeout = TimeSpan.FromSeconds(15),
    };
    private readonly HttpClient _httpClient;

    public OhMyPoshThemeStore(
        string builtInDirectory,
        string cacheDirectory,
        HttpClient? httpClient = null)
        : this(cacheDirectory, httpClient)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(builtInDirectory);
        BuiltInDirectory = Path.GetFullPath(builtInDirectory);
    }

    private OhMyPoshThemeStore(string cacheDirectory, HttpClient? httpClient)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cacheDirectory);
        CacheDirectory = Path.GetFullPath(cacheDirectory);
        _httpClient = httpClient ?? SharedHttpClient;
    }

    public string? BuiltInDirectory { get; }

    public string CacheDirectory { get; }

    public static OhMyPoshThemeStore CreateDefault(
        string cacheDirectory,
        HttpClient? httpClient = null) => new(cacheDirectory, httpClient);

    public string ResolveThemeFile(string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        if (key is "simple" or "powerline")
        {
            return Path.Combine(
                BuiltInDirectory ?? throw new InvalidOperationException(
                    "Embedded Oh My Posh themes do not have file paths."),
                key + ".omp.json");
        }

        if (!TryReadDownloadedName(key, out var name))
        {
            throw new ArgumentException("The Oh My Posh theme key is invalid.", nameof(key));
        }

        return Path.Combine(CacheDirectory, name + ".omp.json");
    }

    public OhMyPoshTheme? TryLoad(string key)
    {
        if (BuiltInDirectory is null && key is ("simple" or "powerline"))
        {
            using var resource = typeof(OhMyPoshThemeStore).Assembly.GetManifestResourceStream(
                $"NestDeck.Ssh.Assets.OhMyPosh.{key}.omp.json") ??
                throw new InvalidOperationException($"The embedded Oh My Posh theme '{key}' is missing.");
            return ReadTheme(key, resource);
        }

        try
        {
            var path = ResolveThemeFile(key);
            using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 4096,
                FileOptions.SequentialScan);
            return ReadTheme(key, stream);
        }
        catch (Exception exception) when (
            exception is ArgumentException or IOException or
            UnauthorizedAccessException or InvalidDataException)
        {
            return null;
        }
    }

    private static OhMyPoshTheme ReadTheme(string key, Stream stream)
    {
        if (stream.Length is <= 0 or > MaximumThemeBytes)
        {
            throw new InvalidDataException("The Oh My Posh theme size is invalid.");
        }

        var bytes = new byte[checked((int)stream.Length)];
        stream.ReadExactly(bytes);
        return OhMyPoshTheme.Parse(key, bytes);
    }

    public IReadOnlyList<string> ListDownloaded()
    {
        if (!Directory.Exists(CacheDirectory))
        {
            return [];
        }

        try
        {
            return Directory
                .EnumerateFiles(CacheDirectory, "*.omp.json", SearchOption.TopDirectoryOnly)
                .Select(Path.GetFileNameWithoutExtension)
                .Where(static name => name is not null)
                .Select(static name => name!.EndsWith(".omp", StringComparison.Ordinal)
                    ? name[..^4]
                    : name)
                .Where(IsValidThemeName)
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)
                .ToArray();
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    public async Task<OhMyPoshTheme> DownloadAsync(
        string name,
        CancellationToken cancellationToken = default)
    {
        var normalized = NormalizeDownloadedName(name);
        var uri = new Uri(ThemeBaseUri, normalized + ".omp.json");
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.UserAgent.ParseAdd("NestDeck/1.0");
        using var response = await _httpClient
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            throw new FileNotFoundException("The Oh My Posh theme was not found.");
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException(
                "The Oh My Posh theme could not be downloaded.",
                inner: null,
                response.StatusCode);
        }

        if (response.Content.Headers.ContentLength is > MaximumThemeBytes)
        {
            throw new InvalidDataException("The Oh My Posh theme is too large.");
        }

        await using var source = await response.Content
            .ReadAsStreamAsync(cancellationToken)
            .ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        while (true)
        {
            var read = await source.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            if (buffer.Length + read > MaximumThemeBytes)
            {
                throw new InvalidDataException("The Oh My Posh theme is too large.");
            }

            buffer.Write(chunk, 0, read);
        }

        var bytes = buffer.ToArray();
        var theme = OhMyPoshTheme.Parse(DownloadedPrefix + normalized, bytes);
        Directory.CreateDirectory(CacheDirectory);
        var targetPath = Path.Combine(CacheDirectory, normalized + ".omp.json");
        var temporaryPath = Path.Combine(
            CacheDirectory,
            $".{normalized}.{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var target = new FileStream(
                             temporaryPath,
                             FileMode.CreateNew,
                             FileAccess.Write,
                             FileShare.None,
                             bufferSize: 4096,
                             FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await target.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
                await target.FlushAsync(cancellationToken).ConfigureAwait(false);
                target.Flush(flushToDisk: true);
            }

            File.Move(temporaryPath, targetPath, overwrite: true);
        }
        catch
        {
            try
            {
                if (File.Exists(temporaryPath))
                {
                    File.Delete(temporaryPath);
                }
            }
            catch (Exception cleanupFailure)
            {
                throw new AggregateException(
                    "The downloaded theme could not be published or cleaned up.",
                    cleanupFailure);
            }

            throw;
        }

        return theme;
    }

    public static string DownloadKey(string name) =>
        DownloadedPrefix + NormalizeDownloadedName(name);

    public static bool TryReadDownloadedName(string key, out string name)
    {
        name = string.Empty;
        if (!key.StartsWith(DownloadedPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        var candidate = key[DownloadedPrefix.Length..];
        if (!IsValidThemeName(candidate))
        {
            return false;
        }

        name = candidate;
        return true;
    }

    private static string NormalizeDownloadedName(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var value = name.Trim();
        if (value.EndsWith(".omp.json", StringComparison.OrdinalIgnoreCase))
        {
            value = value[..^9];
        }
        else if (value.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            value = value[..^5];
        }

        if (!IsValidThemeName(value))
        {
            throw new ArgumentException(
                "The Oh My Posh theme name is invalid.",
                nameof(name));
        }

        return value;
    }

    private static bool IsValidThemeName(string value) =>
        value.Length is > 0 and <= MaximumNameCharacters &&
        ThemeNamePattern.IsMatch(value) &&
        !value.Contains("..", StringComparison.Ordinal);
}
