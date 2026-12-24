using System.Reflection;
using CommunityToolkit.Mvvm.ComponentModel;
using NestDeck.Mobile.Platform;
using NestDeck.Mobile.Services;
using NestDeck.Mobile.Styles;

namespace NestDeck.Mobile.ViewModels;

public sealed partial class SettingsViewModel : ObservableObject
{
    private static readonly string AppVersion = ReadVersion(typeof(SettingsViewModel).Assembly);
    private readonly MobilePreferencesService _preferences;
    private readonly IMobilePlatform _platform;

    public SettingsViewModel(
        MobilePreferencesService preferences,
        IMobilePlatform platform)
    {
        _preferences = preferences;
        _platform = platform;
        _themeIndex = preferences.Current.Theme switch
        {
            "Light" => 1,
            "Dark" => 2,
            _ => 0,
        };
        _terminalFontSize = preferences.Current.TerminalFontSize;
        _terminalLineHeight = preferences.Current.TerminalLineHeight;
        _keepAwake = preferences.Current.KeepAwake;
        _haptics = preferences.Current.Haptics;
        _backgroundKeepAlive = preferences.Current.BackgroundKeepAlive;
        _biometricLock = preferences.Current.BiometricLock;
        _showKeyboardToolbar = preferences.Current.ShowKeyboardToolbar;
        UpdateFontSizeLabel();
    }

    public string Version => AppVersion;

    public string VersionText => $"NestDeck {AppVersion}";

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

            if (!string.IsNullOrWhiteSpace(normalized))
            {
                return normalized;
            }
        }

        if (assembly.GetName().Version is { } assemblyVersion)
        {
            return $"{Math.Max(0, assemblyVersion.Major)}.{Math.Max(0, assemblyVersion.Minor)}.{Math.Max(0, assemblyVersion.Build)}";
        }

        throw new InvalidOperationException("The application version could not be read from assembly metadata.");
    }

    public string AccentLabel => "钴蓝 #0562EF";

    [ObservableProperty]
    private bool _isAppearanceOpen;

    public bool IsSystemTheme => ThemeIndex == 0;

    public bool IsLightTheme => ThemeIndex == 1;

    public bool IsDarkTheme => ThemeIndex == 2;

    public bool IsFollowSystem
    {
        get => ThemeIndex == 0;
        set
        {
            if (value)
            {
                ThemeIndex = 0;
            }
            else if (ThemeIndex == 0)
            {
                ThemeIndex = 1;
            }
        }
    }

    public string ThemeLabel => ThemeIndex switch
    {
        1 => "浅色",
        2 => "深色",
        _ => "跟随系统",
    };

    public string LineHeightLabel => $"{TerminalLineHeight:0.00}";

    [ObservableProperty]
    private int _themeIndex;

    partial void OnThemeIndexChanged(int value)
    {
        _preferences.Current.Theme = value switch
        {
            1 => "Light",
            2 => "Dark",
            _ => "System",
        };
        ApplyTheme();
        Save();
        OnPropertyChanged(nameof(IsSystemTheme));
        OnPropertyChanged(nameof(IsLightTheme));
        OnPropertyChanged(nameof(IsDarkTheme));
        OnPropertyChanged(nameof(IsFollowSystem));
        OnPropertyChanged(nameof(ThemeLabel));
    }

    [ObservableProperty]
    private double _terminalFontSize;

    partial void OnTerminalFontSizeChanged(double value)
    {
        _preferences.Current.TerminalFontSize = value;
        ApplyTheme();
        Save();
    }

    [ObservableProperty]
    private double _terminalLineHeight;

    partial void OnTerminalLineHeightChanged(double value)
    {
        _preferences.Current.TerminalLineHeight = value;
        OnPropertyChanged(nameof(LineHeightLabel));
        Save();
    }

    [ObservableProperty]
    private bool _showKeyboardToolbar;

    partial void OnShowKeyboardToolbarChanged(bool value)
    {
        _preferences.Current.ShowKeyboardToolbar = value;
        Save();
    }

    [ObservableProperty]
    private bool _keepAwake;

    partial void OnKeepAwakeChanged(bool value)
    {
        _preferences.Current.KeepAwake = value;
        if (!value)
        {
            _ = _platform.SetKeepAwakeAsync(false);
        }

        Save();
    }

    [ObservableProperty]
    private bool _haptics;

    partial void OnHapticsChanged(bool value)
    {
        _preferences.Current.Haptics = value;
        Save();
    }

    [ObservableProperty]
    private bool _backgroundKeepAlive;

    partial void OnBackgroundKeepAliveChanged(bool value)
    {
        _preferences.Current.BackgroundKeepAlive = value;
        Save();
    }

    [ObservableProperty]
    private bool _biometricLock;

    partial void OnBiometricLockChanged(bool value)
    {
        _preferences.Current.BiometricLock = value;
        Save();
    }

    [ObservableProperty]
    private string _updateStatus = "检查更新";

    [ObservableProperty]
    private string _fontSizeLabel = "标准";

    public void DecreaseFontSize()
    {
        TerminalFontSize = Math.Clamp(Math.Round(TerminalFontSize - 0.5, 1), 9, 20);
        UpdateFontSizeLabel();
    }

    public void IncreaseFontSize()
    {
        TerminalFontSize = Math.Clamp(Math.Round(TerminalFontSize + 0.5, 1), 9, 20);
        UpdateFontSizeLabel();
    }

    public void DecreaseLineHeight()
    {
        TerminalLineHeight = Math.Clamp(Math.Round(TerminalLineHeight - 0.05, 2), 1.2, 2);
    }

    public void IncreaseLineHeight()
    {
        TerminalLineHeight = Math.Clamp(Math.Round(TerminalLineHeight + 0.05, 2), 1.2, 2);
    }

    public void CheckForUpdates()
    {
        UpdateStatus = "已是最新";
    }

    public void OpenAppearance()
    {
        UpdateFontSizeLabel();
        IsAppearanceOpen = true;
    }

    public void CloseAppearance()
    {
        IsAppearanceOpen = false;
    }

    public void SelectSystemTheme()
    {
        ThemeIndex = 0;
    }

    public void SelectLightTheme()
    {
        ThemeIndex = 1;
    }

    public void SelectDarkTheme()
    {
        ThemeIndex = 2;
    }

    private void ApplyTheme()
    {
        ThemePalette.Apply(
            _preferences.Current.Theme,
            _preferences.Current.TerminalFontSize,
            _preferences.Current.TerminalLineHeight);
    }

    private void Save()
    {
        _ = _preferences.SaveAsync();
    }

    private void UpdateFontSizeLabel()
    {
        FontSizeLabel = $"{TerminalFontSize:0.#}";
    }
}
