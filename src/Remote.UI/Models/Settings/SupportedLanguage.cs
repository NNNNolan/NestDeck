using System.Globalization;

namespace Remote.UI.Models.Settings;

public sealed record SupportedLanguage(
    string CultureName,
    string NativeName,
    IReadOnlyList<string> SystemLanguageTags)
{
    public CultureInfo Culture => CultureInfo.GetCultureInfo(CultureName);

    public bool MatchesSystemLanguage(string? systemLanguage)
    {
        var mainTag = SupportedLanguages.MainTag(systemLanguage);
        return mainTag.Length > 0 &&
               SystemLanguageTags.Contains(
                   mainTag,
                   StringComparer.OrdinalIgnoreCase);
    }
}

public static class SupportedLanguages
{
    public const string SystemValue = "system";
    public const string EnglishCultureName = "en";
    public const string SimplifiedChineseCultureName = "zh-Hans";

    public static IReadOnlyList<SupportedLanguage> All { get; } =
    [
        new(
            EnglishCultureName,
            "English",
            ["en"]),
        new(
            SimplifiedChineseCultureName,
            "简体中文",
            ["zh"]),
    ];

    public static SupportedLanguage English => All[0];

    public static SupportedLanguage SimplifiedChinese => All[1];

    public static SupportedLanguage? Find(string? cultureName)
    {
        return All.FirstOrDefault(language =>
            string.Equals(
                language.CultureName,
                cultureName,
                StringComparison.Ordinal));
    }

    public static SupportedLanguage MatchSystemLanguage(string? systemLanguage)
    {
        return All.FirstOrDefault(language =>
                   language.MatchesSystemLanguage(systemLanguage)) ??
               English;
    }

    internal static string MainTag(string? language)
    {
        var cultureName = language?.Trim();
        if (string.IsNullOrEmpty(cultureName))
        {
            return string.Empty;
        }

        var suffix = cultureName.IndexOfAny(['.', '@', '-', '_']);
        return suffix < 0 ? cultureName : cultureName[..suffix];
    }
}
