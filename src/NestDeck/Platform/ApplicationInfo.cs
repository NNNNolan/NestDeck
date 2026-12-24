using System.Reflection;
using NestDeck.Models.Updates;

namespace NestDeck.Platform;

internal static class ApplicationInfo
{
    public const string Author = "NNNNolan";
    public const string RepositoryUrl = "https://github.com/NNNNolan/NestDeck";
    public const string LatestReleaseUrl = RepositoryUrl + "/releases/latest";
    public const string ReleaseTagUrlPrefix = RepositoryUrl + "/releases/tag/";

    public static string Version { get; } = ReadVersion(typeof(App).Assembly);

    internal static string ReadVersion(Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        var informational = assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(informational))
        {
            var normalized = informational.Trim();
            var metadataIndex = normalized.IndexOf('+');
            if (metadataIndex >= 0)
            {
                normalized = normalized[..metadataIndex];
            }

            if (ReleaseVersion.TryParse(normalized, out var parsed))
            {
                return parsed.ToString();
            }
        }

        var assemblyVersion = assembly.GetName().Version;
        if (assemblyVersion is not null)
        {
            var normalized =
                $"{Math.Max(0, assemblyVersion.Major)}.{Math.Max(0, assemblyVersion.Minor)}.{Math.Max(0, assemblyVersion.Build)}";
            if (ReleaseVersion.TryParse(normalized, out var parsed))
            {
                return parsed.ToString();
            }
        }

        throw new InvalidOperationException(
            "The application version could not be read from assembly metadata.");
    }
}
