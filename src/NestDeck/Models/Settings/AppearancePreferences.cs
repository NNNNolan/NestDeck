using NestDeck.Core.Events;
using NestDeck.Services.Ai;
using NestDeck.Ssh.OhMyPosh;

namespace NestDeck.Models.Settings;

public enum AppearanceTheme
{
    Light,
    Dark
}

public sealed record AppearancePreferences(
    int Version,
    AppearanceTheme Theme,
    string? UiLanguage = AppearancePreferences.SystemLanguage,
    string? QuickLauncherShortcut = null,
    string SshPromptTheme = AppearancePreferences.NativePromptTheme,
    string? UiFontFamily = null,
    int UiFontSize = AppearancePreferences.DefaultUiFontSize,
    string? TerminalFontFamily = null,
    int TerminalFontSize = AppearancePreferences.DefaultTerminalFontSize,
    bool TranslatePublicDescriptions = false,
    string TranslationProvider = PublicDescriptionTranslationService.MyMemory,
    int LogRetentionDays = AppearancePreferences.DefaultLogRetentionDays,
    bool FollowSystemTheme = false,
    int CornerIndex = 1,
    int DensityIndex = 0,
    int DefaultProtocolIndex = 0,
    string? InitialLocalDirectory = null,
    bool RememberWindowPosition = false,
    bool ShareRdpDrives = false,
    string[]? RdpSharedFolders = null)
{
    public const int CurrentVersion = 1;
    public const string SystemLanguage = SupportedLanguages.SystemValue;
    public const string NativePromptTheme = "native";
    public const string SimplePromptTheme = "simple";
    public const string PowerlinePromptTheme = "powerline";
    public const int DefaultUiFontSize = 13;
    public const int DefaultTerminalFontSize = 13;
    public const int DefaultLogRetentionDays = EventLogRetention.DefaultDays;
    public const int MinimumLogRetentionDays = EventLogRetention.MinimumDays;
    public const int MaximumLogRetentionDays = EventLogRetention.MaximumDays;
    public const double MinimumFontSize = 10;
    public const double MaximumFontSize = 24;
    public const string EnglishLanguage =
        SupportedLanguages.EnglishCultureName;
    public const string SimplifiedChineseLanguage =
        SupportedLanguages.SimplifiedChineseCultureName;

    public static AppearancePreferences Default(AppearanceTheme theme)
    {
        return new AppearancePreferences(
            CurrentVersion,
            theme,
            UiLanguage: SystemLanguage);
    }

    public AppearancePreferences Validate()
    {
        if (Version != CurrentVersion)
        {
            throw new InvalidDataException(
                $"Unsupported appearance settings version {Version}.");
        }

        if (!Enum.IsDefined(typeof(AppearanceTheme), Theme))
        {
            throw new InvalidDataException(
                $"Unknown appearance theme {Theme}.");
        }

        if (CornerIndex is < 0 or > 2 || DensityIndex is < 0 or > 1 || DefaultProtocolIndex is < 0 or > 4)
        {
            throw new InvalidDataException("Invalid appearance or connection option.");
        }

        if (InitialLocalDirectory is not null &&
            (!Path.IsPathFullyQualified(InitialLocalDirectory) || InitialLocalDirectory.Any(char.IsControl)))
        {
            throw new InvalidDataException("The initial local directory must be an absolute path.");
        }

        if (RdpSharedFolders?.Any(path => !IsValidSharedFolder(path)) == true)
        {
            throw new InvalidDataException("Shared folders must be absolute paths.");
        }

        if (!EventLogRetention.IsValid(LogRetentionDays))
        {
            throw new InvalidDataException(
                $"Log retention must be between {MinimumLogRetentionDays} and {MaximumLogRetentionDays} days.");
        }

        if (UiLanguage is null)
        {
            throw new InvalidDataException(
                "UI language is required.");
        }

        if (!string.Equals(UiLanguage, SystemLanguage, StringComparison.Ordinal) &&
            SupportedLanguages.Find(UiLanguage) is null)
        {
            throw new InvalidDataException(
                $"Unsupported UI language '{UiLanguage}'.");
        }

        if (QuickLauncherShortcut is not null)
        {
            _ = LauncherShortcut.Parse(QuickLauncherShortcut);
        }

        if (SshPromptTheme is not (NativePromptTheme or SimplePromptTheme or PowerlinePromptTheme) &&
            !OhMyPoshThemeStore.TryReadDownloadedName(SshPromptTheme, out _))
        {
            throw new InvalidDataException("Unknown SSH prompt theme.");
        }

        if (TranslationProvider is not (PublicDescriptionTranslationService.MyMemory or PublicDescriptionTranslationService.CurrentAi))
        {
            throw new InvalidDataException("Unknown translation provider.");
        }

        if (UiFontSize < MinimumFontSize || UiFontSize > MaximumFontSize ||
            TerminalFontSize < MinimumFontSize || TerminalFontSize > MaximumFontSize)
        {
            throw new InvalidDataException("Appearance font size is out of range.");
        }

        if ((UiFontFamily is not null && !IsValidFontFamilyName(UiFontFamily)) ||
            (TerminalFontFamily is not null && !IsValidFontFamilyName(TerminalFontFamily)))
        {
            throw new InvalidDataException("Appearance font family is invalid.");
        }

        return this;
    }

    internal static bool IsValidSharedFolder(string? path) =>
        !string.IsNullOrWhiteSpace(path) && Path.IsPathFullyQualified(path) && !path.Any(char.IsControl);

    internal static bool IsValidFontFamilyName(string name) =>
        !string.IsNullOrWhiteSpace(name) && !name.Any(char.IsControl);
}
