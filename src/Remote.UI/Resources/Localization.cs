using System.Globalization;
using System.Runtime.InteropServices;
using System.Security;
using Remote.UI.Models.Settings;

namespace Remote.UI.Resources;

public static class Localization
{
    private const uint MuiLanguageName = 0x00000008;

    public static void ApplyPreference(string? uiLanguage)
    {
        Strings.UseCulture(ResolvePreference(uiLanguage));
    }

    internal static void ApplyPreference(
        string? uiLanguage,
        Func<string?> readSystemLanguage)
    {
        Strings.UseCulture(
            ResolvePreference(uiLanguage, readSystemLanguage));
    }

    public static CultureInfo ResolvePreference(string? uiLanguage)
    {
        return ResolvePreference(uiLanguage, ReadSystemLanguage);
    }

    internal static CultureInfo ResolvePreference(
        string? uiLanguage,
        Func<string?> readSystemLanguage)
    {
        ArgumentNullException.ThrowIfNull(readSystemLanguage);
        if (uiLanguage is null)
        {
            throw new ArgumentException(
                "A UI language preference is required.",
                nameof(uiLanguage));
        }

        if (string.Equals(
                uiLanguage,
                SupportedLanguages.SystemValue,
                StringComparison.Ordinal))
        {
            return ResolveSystemCultureSafely(readSystemLanguage);
        }

        return SupportedLanguages.Find(uiLanguage)?.Culture
            ?? throw new ArgumentException(
                $"Unsupported UI language '{uiLanguage}'.",
                nameof(uiLanguage));
    }

    internal static CultureInfo ResolveSystemCulture(string? systemLanguage)
    {
        return SupportedLanguages
            .MatchSystemLanguage(systemLanguage)
            .Culture;
    }

    internal static string? ReadLinuxSystemLanguage(
        Func<string, string?> readEnvironmentVariable)
    {
        ArgumentNullException.ThrowIfNull(readEnvironmentVariable);

        var value = readEnvironmentVariable("LC_ALL");
        if (!string.IsNullOrWhiteSpace(value))
        {
            return value;
        }

        value = readEnvironmentVariable("LC_MESSAGES");
        if (!string.IsNullOrWhiteSpace(value))
        {
            return value;
        }

        value = readEnvironmentVariable("LANG");
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    internal static string? ReadSystemLanguage()
    {
        if (OperatingSystem.IsWindows())
        {
            return ReadWindowsPreferredLanguage();
        }

        return OperatingSystem.IsLinux()
            ? ReadLinuxSystemLanguage(Environment.GetEnvironmentVariable)
            : null;
    }

    private static CultureInfo ResolveSystemCultureSafely(
        Func<string?> readSystemLanguage)
    {
        try
        {
            return ResolveSystemCulture(readSystemLanguage());
        }
        catch (Exception exception) when (
            exception is SecurityException or
                DllNotFoundException or
                EntryPointNotFoundException)
        {
            return SupportedLanguages.English.Culture;
        }
    }

    private static string? ReadWindowsPreferredLanguage()
    {
        uint languageCount;
        uint bufferLength = 0;
        _ = GetUserPreferredUILanguages(
            MuiLanguageName,
            out languageCount,
            null,
            ref bufferLength);

        if (languageCount == 0 || bufferLength == 0)
        {
            return null;
        }

        var buffer = new char[checked((int)bufferLength)];
        if (!GetUserPreferredUILanguages(
                MuiLanguageName,
                out _,
                buffer,
                ref bufferLength))
        {
            return null;
        }

        var terminator = Array.IndexOf(buffer, '\0');
        var length = terminator < 0 ? buffer.Length : terminator;
        return length == 0 ? null : new string(buffer, 0, length);
    }

    [DllImport(
        "kernel32.dll",
        CharSet = CharSet.Unicode,
        ExactSpelling = true,
        SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetUserPreferredUILanguages(
        uint flags,
        out uint languageCount,
        [Out] char[]? languages,
        ref uint bufferLength);
}
