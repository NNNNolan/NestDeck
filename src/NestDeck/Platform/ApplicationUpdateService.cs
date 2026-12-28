using System.Diagnostics;
using System.Net;
using System.Text;
using NestDeck.Models.Updates;

namespace NestDeck.Platform;

internal enum UpdateCheckStatus
{
    UpToDate,
    UpdateAvailable,
    NoRelease,
}

internal sealed record UpdateCheckResult(
    UpdateCheckStatus Status,
    string? LatestVersion,
    Uri? ReleaseUri)
{
    public string? ReleaseNotes { get; init; }

    public static UpdateCheckResult NoRelease { get; } =
        new(UpdateCheckStatus.NoRelease, null, null);

    public static UpdateCheckResult UpToDate(string version) =>
        new(UpdateCheckStatus.UpToDate, version, null);

    public static UpdateCheckResult UpdateAvailable(string version, Uri releaseUri) =>
        new(UpdateCheckStatus.UpdateAvailable, version, releaseUri);
}

internal sealed partial class ApplicationUpdateService
{
    private static readonly string RepositoryPath =
        new Uri(ApplicationInfo.RepositoryUrl, UriKind.Absolute)
            .AbsolutePath
            .TrimEnd('/');
    private static readonly string ReleaseTagPath =
        RepositoryPath + "/releases/tag/";
    private static readonly Uri LatestReleaseUri =
        new(ApplicationInfo.LatestReleaseUrl, UriKind.Absolute);
    private readonly HttpMessageHandler? _handler;
    private readonly ReleaseVersion _currentVersion;
    private readonly Func<FileStream, UpdateTarget, CancellationToken, Task<ProcessStartInfo?>> _installUnix;

    internal ApplicationUpdateService(
        HttpMessageHandler? handler = null,
        string? currentVersion = null,
        Func<FileStream, UpdateTarget, CancellationToken, Task<ProcessStartInfo?>>? installUnix = null)
    {
        _handler = handler;
        _installUnix = installUnix ?? ((file, target, token) => target.InstallUnixAsync(file, token));
        var version = currentVersion ?? ApplicationInfo.Version;
        if (!ReleaseVersion.TryParse(version, out var parsed))
        {
            throw new ArgumentException(
                $"Invalid application version '{version}'.",
                nameof(currentVersion));
        }

        _currentVersion = parsed;
    }

    internal async Task<UpdateCheckResult> CheckAsync(
        CancellationToken cancellationToken = default, bool includeCurrentNotes = false)
    {
        using var http = CreateClient();
        http.Timeout = TimeSpan.FromSeconds(10);
        using var request = new HttpRequestMessage(HttpMethod.Get, LatestReleaseUri);
        request.Headers.Accept.ParseAdd("text/html");

        using var response = await http
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound ||
            IsNoReleaseRedirect(response))
        {
            return UpdateCheckResult.NoRelease;
        }

        var releaseUri = ResolveReleaseUri(response);
        if (releaseUri is null)
        {
            response.EnsureSuccessStatusCode();
            throw new InvalidDataException("GitHub did not return a release tag.");
        }

        var tag = ParseTag(releaseUri);
        if (!ReleaseVersion.TryParse(tag, out var latest))
        {
            throw new InvalidDataException(
                "The latest GitHub release tag is not a valid version.");
        }

        var comparison = latest.CompareTo(_currentVersion);
        if (comparison < 0 || comparison == 0 && !includeCurrentNotes)
        {
            return UpdateCheckResult.UpToDate(latest.ToString());
        }

        var version = latest.ToString();
        var result = comparison == 0
            ? UpdateCheckResult.UpToDate(version)
            : UpdateCheckResult.UpdateAvailable(version, new Uri(ApplicationInfo.ReleaseTagUrlPrefix + tag));
        return result with
        {
            ReleaseNotes = await ReadReleaseNotesAsync(http, tag, version, cancellationToken).ConfigureAwait(false)
        };
    }

    private static async Task<string> ReadReleaseNotesAsync(
        HttpClient http, string tag, string version, CancellationToken cancellationToken)
    {
        var uri = new Uri($"https://raw.githubusercontent.com{RepositoryPath}/refs/tags/{Uri.EscapeDataString(tag)}/changelogs/release-notes-{version}.md");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(4));
        try
        {
            using var content = new MemoryStream();
            await DownloadAsync(http, uri, content, 64 * 1024, timeout.Token).ConfigureAwait(false);
            return Encoding.UTF8.GetString(content.GetBuffer(), 0, (int)content.Length);
        }
        catch (Exception error) when (!cancellationToken.IsCancellationRequested &&
            (IsCheckFailure(error) || error is OperationCanceledException))
        {
            // Missing notes are reported independently of update availability.
            return string.Empty;
        }
    }

    internal static bool IsCheckFailure(Exception exception)
    {
        return exception is HttpRequestException or IOException or
            InvalidDataException or UriFormatException;
    }

    private static bool IsNoReleaseRedirect(HttpResponseMessage response)
    {
        if (!IsRedirect(response.StatusCode) ||
            response.Headers.Location is not { } location)
        {
            return false;
        }

        var target = ResolveLocation(location);
        if (target is null || !IsRepositoryUri(target))
        {
            return false;
        }

        return string.Equals(
            target.AbsolutePath.TrimEnd('/'),
            RepositoryPath + "/releases",
            StringComparison.OrdinalIgnoreCase);
    }

    private static Uri? ResolveReleaseUri(HttpResponseMessage response)
    {
        if (IsRedirect(response.StatusCode))
        {
            if (response.Headers.Location is not { } location)
            {
                return null;
            }

            var target = ResolveLocation(location);
            return target is not null && TryReadTag(target, out _) ? target : null;
        }

        if (response.StatusCode == HttpStatusCode.OK &&
            response.RequestMessage?.RequestUri is { } requestUri &&
            TryReadTag(requestUri, out _))
        {
            return requestUri;
        }

        return null;
    }

    private static string ParseTag(Uri releaseUri)
    {
        if (!TryReadTag(releaseUri, out var tag))
        {
            throw new InvalidDataException(
                "GitHub returned a release address outside the expected repository.");
        }

        return tag;
    }

    private static bool TryReadTag(Uri uri, out string tag)
    {
        tag = string.Empty;
        if (!IsRepositoryUri(uri))
        {
            return false;
        }

        var path = Uri.UnescapeDataString(uri.AbsolutePath).TrimEnd('/');
        if (!path.StartsWith(ReleaseTagPath, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        tag = path[ReleaseTagPath.Length..];
        return tag.Length != 0 && !tag.Contains('/');
    }

    private static bool IsRepositoryUri(Uri uri)
    {
        return uri.IsAbsoluteUri &&
               uri.Scheme == Uri.UriSchemeHttps &&
               uri.IsDefaultPort &&
               string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase);
    }

    private static Uri? ResolveLocation(Uri location)
    {
        if (location.IsAbsoluteUri)
        {
            return location;
        }

        return Uri.TryCreate(LatestReleaseUri, location, out var resolved)
            ? resolved
            : null;
    }

    private static bool IsRedirect(HttpStatusCode statusCode)
    {
        return statusCode is HttpStatusCode.MovedPermanently or
            HttpStatusCode.Found or
            HttpStatusCode.SeeOther or
            HttpStatusCode.TemporaryRedirect or
            HttpStatusCode.PermanentRedirect;
    }
}
