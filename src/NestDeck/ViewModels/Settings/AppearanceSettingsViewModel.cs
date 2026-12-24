using System.Globalization;
using System.Security;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Platform;
using Avalonia.Input;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NestDeck.Core.Events;
using NestDeck.Services.Ai;
using NestDeck.Ssh.OhMyPosh;
using NestDeck.Models.Settings;
using NestDeck.Platform;
using NestDeck.Resources;
using NestDeck.Styles;

namespace NestDeck.ViewModels.Settings;

public sealed partial class AppearanceSettingsViewModel : LocalizedObservableObject
{
    private const string LightValue = "light";
    private const string DarkValue = "dark";

    private readonly IAppearanceSettingsStore _store;
    private readonly IEventLogService? _eventLog;
    private readonly Func<string?> _readSystemLanguage;
    private readonly AiSettingsViewModel? _aiSettings;
    private readonly ILaunchAtLoginService _launchAtLogin;
    private readonly ILauncherHotkeyService _launcherHotkey;
    private readonly OhMyPoshThemeStore? _promptThemes;
    private AppearancePreferences _saved;
    private LaunchAtLoginStatus _launchAtLoginStatus;
    private string? _loadErrorKey;
    private LocalizedMessage? _saveError;
    private string? _logRetentionErrorKey;
    private LocalizedMessage? _shortcutError;
    private LocalizedMessage? _launchAtLoginError;
    private bool _updatingFields;
    private bool _shortcutCaptureActive;
    private bool _updatingLaunchAtLogin;
    private bool _launchAtLoginChecked;
    private PromptThemeDownloadMessage? _promptThemeDownloadStatus;

    public AppearanceSettingsViewModel(AppearanceSettingsStore store)
        : this(
            store,
            Localization.ReadSystemLanguage,
            aiSettings: null,
            new StandaloneLaunchAtLoginService(),
            new StandaloneLauncherHotkeyService(),
            promptThemes: null)
    {
    }

    public AppearanceSettingsViewModel(
        AppearanceSettingsStore store,
        AiSettingsViewModel aiSettings)
        : this(
            store,
            Localization.ReadSystemLanguage,
            aiSettings,
            new StandaloneLaunchAtLoginService(),
            new StandaloneLauncherHotkeyService(),
            promptThemes: null)
    {
    }

    public AppearanceSettingsViewModel(
        AppearanceSettingsStore store,
        AiSettingsViewModel aiSettings,
        ILaunchAtLoginService launchAtLogin,
        ILauncherHotkeyService launcherHotkey)
        : this(
            store,
            Localization.ReadSystemLanguage,
            aiSettings,
            launchAtLogin,
            launcherHotkey,
            promptThemes: null)
    {
    }

    internal AppearanceSettingsViewModel(
        IAppearanceSettingsStore store,
        Func<string?> readSystemLanguage)
        : this(
            store,
            readSystemLanguage,
            aiSettings: null,
            new StandaloneLaunchAtLoginService(),
            new StandaloneLauncherHotkeyService(),
            promptThemes: null)
    {
    }

    internal AppearanceSettingsViewModel(
        IAppearanceSettingsStore store,
        ILaunchAtLoginService launchAtLogin,
        ILauncherHotkeyService launcherHotkey)
        : this(
            store,
            Localization.ReadSystemLanguage,
            aiSettings: null,
            launchAtLogin,
            launcherHotkey,
            promptThemes: null)
    {
    }

    internal AppearanceSettingsViewModel(
        IAppearanceSettingsStore store,
        OhMyPoshThemeStore promptThemes)
        : this(
            store,
            Localization.ReadSystemLanguage,
            aiSettings: null,
            new StandaloneLaunchAtLoginService(),
            new StandaloneLauncherHotkeyService(),
            promptThemes)
    {
    }

    public AppearanceSettingsViewModel(
        AppearanceSettingsStore store,
        AiSettingsViewModel aiSettings,
        ILaunchAtLoginService launchAtLogin,
        ILauncherHotkeyService launcherHotkey,
        OhMyPoshThemeStore promptThemes)
        : this(
            store,
            Localization.ReadSystemLanguage,
            aiSettings,
            launchAtLogin,
            launcherHotkey,
            promptThemes)
    {
    }

    public AppearanceSettingsViewModel(
        AppearanceSettingsStore store,
        AiSettingsViewModel aiSettings,
        ILaunchAtLoginService launchAtLogin,
        ILauncherHotkeyService launcherHotkey,
        OhMyPoshThemeStore promptThemes,
        IEventLogService eventLog,
        ApplicationUpdateViewModel? updates = null)
        : this(
            store,
            Localization.ReadSystemLanguage,
            aiSettings,
            launchAtLogin,
            launcherHotkey,
            promptThemes,
            eventLog,
            updates)
    {
    }

    internal AppearanceSettingsViewModel(
        IAppearanceSettingsStore store,
        ApplicationUpdateViewModel updates)
        : this(
            store,
            Localization.ReadSystemLanguage,
            aiSettings: null,
            new StandaloneLaunchAtLoginService(),
            new StandaloneLauncherHotkeyService(),
            promptThemes: null,
            eventLog: null,
            updates)
    {
    }

    internal AppearanceSettingsViewModel(
        IAppearanceSettingsStore store,
        IEventLogService eventLog)
        : this(
            store,
            Localization.ReadSystemLanguage,
            aiSettings: null,
            new StandaloneLaunchAtLoginService(),
            new StandaloneLauncherHotkeyService(),
            promptThemes: null,
            eventLog)
    {
    }

    private AppearanceSettingsViewModel(
        IAppearanceSettingsStore store,
        Func<string?> readSystemLanguage,
        AiSettingsViewModel? aiSettings,
        ILaunchAtLoginService launchAtLogin,
        ILauncherHotkeyService launcherHotkey,
        OhMyPoshThemeStore? promptThemes,
        IEventLogService? eventLog = null,
        ApplicationUpdateViewModel? updates = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _eventLog = eventLog;
        Updates = updates ?? new ApplicationUpdateViewModel();
        _readSystemLanguage = readSystemLanguage
            ?? throw new ArgumentNullException(nameof(readSystemLanguage));
        _aiSettings = aiSettings;
        _launchAtLogin = launchAtLogin
            ?? throw new ArgumentNullException(nameof(launchAtLogin));
        _launcherHotkey = launcherHotkey
            ?? throw new ArgumentNullException(nameof(launcherHotkey));
        _promptThemes = promptThemes;
        var fallbackTheme = Palette.IsDark
            ? AppearanceTheme.Dark
            : AppearanceTheme.Light;
        try
        {
            _saved = _store.Load(fallbackTheme);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or
                InvalidDataException or JsonException)
        {
            _saved = AppearancePreferences.Default(fallbackTheme);
            _loadErrorKey = "SettingsLoadFailed";
        }

        RestoreFieldsFromSaved();
        RefreshDownloadedPromptThemes();
        _launchAtLoginStatus = new LaunchAtLoginStatus(
            LaunchAtLoginState.NotRegistered);
        RefreshLaunchAtLoginDisplay();
        _launcherHotkey.StateChanged += OnLauncherHotkeyStateChanged;
    }

    public AiSettingsViewModel? Ai => _aiSettings;

    public bool HasAiSettings => _aiSettings is not null;

    public McpSettingsViewModel? Mcp { get; internal init; }

    public bool HasMcpSettings => Mcp is not null;

    public ApplicationUpdateViewModel Updates { get; }

    public bool HasChanges
    {
        get
        {
            try
            {
                return !CreatePreferences().Validate().Equals(_saved);
            }
            catch (Exception)
            {
                return true;
            }
        }
    }

    private IReadOnlyList<AppearanceFont>? _uiFontChoices;
    private IReadOnlyList<AppearanceFont>? _terminalFontChoices;

    public IReadOnlyList<AppearanceFont> UiFontChoices =>
        _uiFontChoices ??= AppearanceFonts.Current.Choices(_saved.UiFontFamily, terminal: false);

    public IReadOnlyList<AppearanceFont> TerminalFontChoices =>
        _terminalFontChoices ??= AppearanceFonts.Current.Choices(_saved.TerminalFontFamily, terminal: true);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasChanges))]
    private AppearanceFont? _selectedUiFont;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasChanges))]
    [NotifyPropertyChangedFor(nameof(ShowPowerlineFontHint))]
    private AppearanceFont? _selectedTerminalFont;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasChanges))]
    private double _uiFontSize = AppearancePreferences.DefaultUiFontSize;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasChanges))]
    private double _terminalFontSize = AppearancePreferences.DefaultTerminalFontSize;

    public string LauncherShortcutText => SavedShortcut.Text;

    internal AppearancePreferences SavedPreferences => _saved;
    internal bool IsCapturingShortcut => _shortcutCaptureActive;

    internal string SavedSshPromptTheme => _saved.SshPromptTheme;

    internal OhMyPoshThemeStore? PromptThemes => _promptThemes;

    internal event EventHandler? AppearanceSaved;

    internal bool TranslatePublicDescriptions => _saved.TranslatePublicDescriptions;

    internal string TranslationProvider => _saved.TranslationProvider;

    internal event EventHandler? TranslationSettingsChanged;

    internal void NotifyTranslationDestinationChanged() => TranslationSettingsChanged?.Invoke(this, EventArgs.Empty);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasChanges))]
    private bool _translatePublicDescriptionsDraft;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasChanges))]
    private string _translationProviderDraft = PublicDescriptionTranslationService.MyMemory;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasChanges))]
    private decimal _logRetentionDays = AppearancePreferences.DefaultLogRetentionDays;

    public decimal MinimumLogRetentionDays => AppearancePreferences.MinimumLogRetentionDays;

    public decimal MaximumLogRetentionDays => AppearancePreferences.MaximumLogRetentionDays;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasChanges))]
    [NotifyPropertyChangedFor(nameof(SshPromptPreview))]
    [NotifyPropertyChangedFor(nameof(IsPowerlinePromptSelected))]
    [NotifyPropertyChangedFor(nameof(ShowPowerlineFontHint))]
    private string _selectedSshPromptTheme = AppearancePreferences.NativePromptTheme;

    public IReadOnlyList<string> PromptThemeChoices { get; private set; } =
    [
        AppearancePreferences.NativePromptTheme,
        AppearancePreferences.SimplePromptTheme,
        AppearancePreferences.PowerlinePromptTheme,
    ];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(DownloadPromptThemeCommand))]
    private string _promptThemeDownloadName = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(DownloadPromptThemeCommand))]
    private bool _isDownloadingPromptTheme;

    public bool CanDownloadPromptTheme =>
        _promptThemes is not null &&
        !IsDownloadingPromptTheme &&
        !string.IsNullOrWhiteSpace(PromptThemeDownloadName);

    public bool HasPromptThemeDownloadStatus =>
        _promptThemeDownloadStatus is not null;

    public string PromptThemeDownloadStatus =>
        _promptThemeDownloadStatus?.Message.Text ?? string.Empty;

    public bool IsPromptThemeDownloadError =>
        _promptThemeDownloadStatus?.IsError == true;

    public string SshPromptPreview => SelectedSshPromptTheme switch
    {
        AppearancePreferences.SimplePromptTheme => "dev-box /work/demo [1] $",
        { } value when OhMyPoshThemeStore.TryReadDownloadedName(value, out _) =>
            RenderDownloadedSshPromptPreview(value),
        _ => "operator@dev-box:~/demo$"
    };

    public bool IsPowerlinePromptSelected => SelectedSshPromptTheme == AppearancePreferences.PowerlinePromptTheme;

    public bool ShowPowerlineFontHint =>
        IsPowerlinePromptSelected &&
        SelectedTerminalFont is { } selected &&
        (!FontManager.Current.TryGetGlyphTypeface(new Typeface(selected.Family), out var glyphs) ||
         !glyphs.CharacterToGlyphMap.ContainsGlyph(0xe0b0));

    private string RenderDownloadedSshPromptPreview(string key)
    {
        var theme = _promptThemes?.TryLoad(key);
        return theme is null
            ? "dev-box /work/demo [1] $"
            : RenderSshPromptPreview(theme);
    }

    internal static string RenderSshPromptPreview(OhMyPoshTheme theme)
    {
        ArgumentNullException.ThrowIfNull(theme);
        try
        {
            var rendered = theme.Render(
                new OhMyPoshPromptContext(
                    "dev-box",
                    "operator",
                    "/work/demo",
                    ExitCode: 1),
                maximumWidth: 120);
            var preview = AnsiControlSequence()
                .Replace(Encoding.UTF8.GetString(rendered), string.Empty)
                .Trim();
            return preview.Length == 0
                ? "dev-box /work/demo [1] $"
                : preview;
        }
        catch (InvalidDataException)
        {
            return "dev-box /work/demo [1] $";
        }
    }

    [GeneratedRegex(
        @"\x1B\[[0-?]*[ -/]*[@-~]",
        RegexOptions.CultureInvariant)]
    private static partial Regex AnsiControlSequence();

    [ObservableProperty]
    private bool _followSystemTheme;

    [ObservableProperty]
    private int _cornerIndex;

    [ObservableProperty]
    private int _densityIndex;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasChanges))]
    private int _defaultProtocolIndex;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasChanges))]
    private int _windowPositionIndex;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasChanges))]
    private string _initialLocalDirectory = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasChanges))]
    private bool _shareRdpDrives;

    public bool IsWindows => OperatingSystem.IsWindows();

    public IReadOnlyList<string> RdpSharedFolders { get; private set; } = [];

    internal void AddSharedFolders(IEnumerable<string> paths)
    {
        var selected = paths.ToArray();
        if (selected.Any(path => !AppearancePreferences.IsValidSharedFolder(path) || !Directory.Exists(path)))
        {
            ReportFolderPickerError();
            return;
        }

        SetSharedFolders(RdpSharedFolders.Concat(selected.Select(path => Path.TrimEndingDirectorySeparator(path)))
            .Distinct(StringComparer.Ordinal).ToArray());
    }

    internal void RemoveSharedFolder(string path) =>
        SetSharedFolders(RdpSharedFolders.Where(folder => folder != path).ToArray());

    private void SetSharedFolders(IReadOnlyList<string> folders)
    {
        RdpSharedFolders = folders;
        OnPropertyChanged(nameof(RdpSharedFolders));
        OnPropertyChanged(nameof(HasChanges));
        ClearSaveError();
    }

    internal void ReportFolderPickerError()
    {
        _saveError = new LocalizedMessage("SettingsSharedFolderUnavailable");
        NotifyErrorChanged();
    }

    public string? LanguageName => SupportedLanguages.Find(SelectedLanguage)?.NativeName;

    public bool IsSystemLanguage => SelectedLanguage == SupportedLanguages.SystemValue;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDarkTheme))]
    private string _selectedTheme = LightValue;

    public bool IsDarkTheme => SelectedTheme == DarkValue;

    internal void ToggleTheme()
    {
        var next = Palette.IsDark ? LightValue : DarkValue;
        FollowSystemTheme = false;
        SelectedTheme = next;
    }

    internal void RefreshSystemTheme()
    {
        if (FollowSystemTheme)
        {
            Preview();
        }
    }

    private static bool SystemDark =>
        Application.Current?.PlatformSettings?.GetColorValues().ThemeVariant == PlatformThemeVariant.Dark;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasChanges))]
    [NotifyPropertyChangedFor(nameof(LanguageName))]
    [NotifyPropertyChangedFor(nameof(IsSystemLanguage))]
    private string _selectedLanguage =
        AppearancePreferences.SystemLanguage;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNotSaving))]
    private bool _isSaving;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasChanges))]
    private string _shortcutDraft = LauncherShortcut.PlatformDefault.Text;

    public string? ErrorMessage =>
        _saveError?.Text ??
        (_loadErrorKey is null ? null : Strings.Get(_loadErrorKey)) ??
        (_logRetentionErrorKey is null ? null : Strings.Get(_logRetentionErrorKey));

    public bool HasError => ErrorMessage is not null;

    public bool IsNotSaving => !IsSaving;

    public string ShortcutScopeText => Strings.Get(
        _launcherHotkey.IsGlobal
            ? "SettingsShortcutScopeGlobal"
            : "SettingsShortcutScopeWindow");

    public string ShortcutStatusText
    {
        get
        {
            if (_shortcutError is not null)
            {
                return _shortcutError.Text;
            }

            var savedShortcut = SavedShortcut;
            if (_shortcutCaptureActive)
            {
                return string.Equals(
                    ShortcutDraft,
                    savedShortcut.Text,
                    StringComparison.Ordinal)
                    ? Strings.Get("SettingsShortcutCapture")
                    : Strings.Get("SettingsShortcutPending");
            }

            var state = _launcherHotkey.State;
            if (!state.IsAvailable)
            {
                return ShortcutFailureText(state.Failure);
            }

            return string.Equals(
                ShortcutDraft,
                state.Shortcut,
                StringComparison.Ordinal)
                ? Strings.Get("SettingsShortcutActive")
                : Strings.Get("SettingsShortcutPending");
        }
    }

    public bool HasShortcutError =>
        _shortcutError is not null ||
        (!_shortcutCaptureActive && !_launcherHotkey.State.IsAvailable);

    public bool IsLaunchAtLoginChecked
    {
        get => _launchAtLoginChecked;
        set
        {
            if (_updatingLaunchAtLogin ||
                !SetProperty(ref _launchAtLoginChecked, value) ||
                value == (_launchAtLoginStatus.State ==
                    LaunchAtLoginState.Enabled))
            {
                return;
            }

            ApplyLaunchAtLogin(value);
        }
    }

    public string LaunchAtLoginStatusText
    {
        get
        {
            if (_launchAtLoginError is not null)
            {
                return _launchAtLoginError.Text;
            }

            return _launchAtLoginStatus.State switch
            {
                LaunchAtLoginState.Enabled =>
                    Strings.Get("SettingsLaunchAtLoginEnabled"),
                LaunchAtLoginState.DisabledBySystem =>
                    Strings.Get("SettingsLaunchAtLoginDisabledBySystem"),
                LaunchAtLoginState.Unavailable =>
                    Strings.Get("SettingsLaunchAtLoginUnavailable"),
                _ => Strings.Get("SettingsLaunchAtLoginDisabled")
            };
        }
    }

    public bool HasLaunchAtLoginError =>
        _launchAtLoginError is not null ||
        !string.IsNullOrWhiteSpace(_launchAtLoginStatus.Detail) ||
        _launchAtLoginStatus.State is
            LaunchAtLoginState.DisabledBySystem or
            LaunchAtLoginState.Unavailable;

    public void ApplySaved()
    {
        Palette.Apply(_saved.FollowSystemTheme ? SystemDark : IsDark(_saved.Theme), _saved);
    }

    internal void ApplyStartupLanguage()
    {
        Localization.ApplyPreference(
            _saved.UiLanguage,
            _readSystemLanguage);
    }

    internal void ApplyStartupLanguage(Func<string?> readSystemLanguage)
    {
        Localization.ApplyPreference(_saved.UiLanguage, readSystemLanguage);
    }

    public Task PurgeExpiredLogsAsync(CancellationToken cancellationToken = default)
    {
        return ApplyLogRetentionAsync(_saved.LogRetentionDays, cancellationToken);
    }

    public void BeginEdit()
    {
        _aiSettings?.BeginSettings();
        ClearSaveError();
        RefreshDownloadedPromptThemes();
        RestoreFieldsFromSaved();
        _launchAtLoginStatus = ReadLaunchAtLoginSafely();
        _launchAtLoginError = null;
        RefreshLaunchAtLoginDisplay();
        OnPropertyChanged(nameof(ShortcutStatusText));
        OnPropertyChanged(nameof(HasShortcutError));
        ApplySaved();
    }

    public void LeavePreview()
    {
        EndShortcutCapture();
        _aiSettings?.EndSettings();
        ClearSaveError();
        RestoreFieldsFromSaved();
        ApplySaved();
    }

    [RelayCommand(CanExecute = nameof(CanEdit))]
    private async Task SaveAsync()
    {
        if (IsSaving)
        {
            return;
        }

        IsSaving = true;
        CultureInfo? languageCulture = null;
        EndShortcutCapture();
        try
        {
            if (!IsWindows && ShareRdpDrives && RdpSharedFolders.Count == 0)
            {
                _saveError = new LocalizedMessage("SettingsSharedFolderRequired");
                NotifyErrorChanged();
                return;
            }

            var snapshot = CreatePreferences().Validate();
            var shortcut = ParseShortcut(snapshot.QuickLauncherShortcut);
            using var hotkeyPreparation = shortcut == SavedShortcut.Text
                ? null
                : _launcherHotkey.PrepareChange(shortcut);
            if (hotkeyPreparation is { IsSuccess: false })
            {
                ShowShortcutFailure(hotkeyPreparation.Failure);
                return;
            }

            if (!string.Equals(
                    snapshot.UiLanguage,
                    _saved.UiLanguage,
                    StringComparison.Ordinal))
            {
                languageCulture = Localization.ResolvePreference(
                    snapshot.UiLanguage,
                    _readSystemLanguage);
            }

            await _store.SaveAsync(snapshot);
            if (hotkeyPreparation?.Commit() == false)
            {
                var rollbackSucceeded = await RestoreShortcutSaveAsync();
                _shortcutError = new LocalizedMessage(
                    rollbackSucceeded
                        ? "SettingsShortcutRegistrationFailed"
                        : "SettingsShortcutPersistenceUncertain");
                NotifyShortcutChanged();
                return;
            }

            var translationChanged = TranslatePublicDescriptions != snapshot.TranslatePublicDescriptions ||
                                     TranslationProvider != snapshot.TranslationProvider;
            _saved = snapshot;
            if (translationChanged)
            {
                NotifyTranslationDestinationChanged();
            }

            RestoreFontFields();
            OnPropertyChanged(nameof(SavedSshPromptTheme));
            _loadErrorKey = null;
            _saveError = null;
            _shortcutError = null;
            NotifyErrorChanged();
            NotifyShortcutChanged();
            ApplySaved();
            ApplySavedLanguage(languageCulture);
            OnPropertyChanged(nameof(HasChanges));
            await ApplyLogRetentionAsync(snapshot.LogRetentionDays).ConfigureAwait(true);
            AppearanceSaved?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception exception) when (IsSaveFailure(exception))
        {
            ShowSaveFailure();
        }
        finally
        {
            IsSaving = false;
        }
    }

    private async Task<bool> RestoreShortcutSaveAsync()
    {
        var succeeded = true;
        try
        {
            await _store.SaveAsync(_saved);
        }
        catch (Exception exception) when (IsSaveFailure(exception))
        {
            succeeded = false;
            _saveError = new LocalizedMessage("SettingsSaveFailed");
            NotifyErrorChanged();
        }

        RestoreFieldsFromSaved();
        ApplySaved();
        return succeeded;
    }

    private static bool IsSaveFailure(Exception exception)
    {
        return exception is InvalidDataException or IOException or
            UnauthorizedAccessException or SecurityException or JsonException;
    }

    [RelayCommand(CanExecute = nameof(CanDownloadPromptTheme))]
    private async Task DownloadPromptThemeAsync()
    {
        if (_promptThemes is null || !CanDownloadPromptTheme)
        {
            return;
        }

        IsDownloadingPromptTheme = true;
        SetPromptThemeDownloadStatus(null, isError: false);
        try
        {
            var theme = await _promptThemes
                .DownloadAsync(PromptThemeDownloadName)
                .ConfigureAwait(true);
            var name = OhMyPoshThemeStore.TryReadDownloadedName(
                theme.Name,
                out var downloadedName)
                ? downloadedName
                : string.Empty;
            RefreshDownloadedPromptThemes();
            if (name.Length != 0)
            {
                SelectedSshPromptTheme = OhMyPoshThemeStore.DownloadKey(name);
            }

            SetPromptThemeDownloadStatus(
                new LocalizedMessage("SettingsSshPromptDownloaded", name),
                isError: false);
        }
        catch (FileNotFoundException)
        {
            SetPromptThemeDownloadStatus(
                new LocalizedMessage("SettingsSshPromptNotFound"),
                isError: true);
        }
        catch (InvalidDataException exception)
        {
            SetPromptThemeDownloadStatus(
                new LocalizedMessage(
                    "SettingsSshPromptInvalid",
                    exception.Message),
                isError: true);
        }
        catch (Exception exception) when (
            exception is ArgumentException or HttpRequestException or
            IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            SetPromptThemeDownloadStatus(
                new LocalizedMessage("SettingsSshPromptDownloadFailed"),
                isError: true);
        }
        finally
        {
            IsDownloadingPromptTheme = false;
        }
    }

    private void RefreshDownloadedPromptThemes()
    {
        var downloaded = _promptThemes?.ListDownloaded() ?? [];
        var choices = new List<string>(downloaded.Count + 3)
        {
            AppearancePreferences.NativePromptTheme,
            AppearancePreferences.SimplePromptTheme,
            AppearancePreferences.PowerlinePromptTheme,
        };
        choices.AddRange(downloaded.Select(OhMyPoshThemeStore.DownloadKey));
        PromptThemeChoices = choices;
        OnPropertyChanged(nameof(PromptThemeChoices));
    }

    private void SetPromptThemeDownloadStatus(
        LocalizedMessage? message,
        bool isError)
    {
        _promptThemeDownloadStatus = message is null
            ? null
            : new PromptThemeDownloadMessage(message, isError);
        OnPropertyChanged(nameof(PromptThemeDownloadStatus));
        OnPropertyChanged(nameof(HasPromptThemeDownloadStatus));
        OnPropertyChanged(nameof(IsPromptThemeDownloadError));
    }

    private static void ApplySavedLanguage(CultureInfo? culture)
    {
        if (culture is not null)
        {
            Strings.UseCulture(culture);
        }
    }

    private void ShowSaveFailure()
    {
        RestoreFieldsFromSaved();
        ApplySaved();
        _saveError = new LocalizedMessage("SettingsSaveFailed");
        NotifyErrorChanged();
    }

    [RelayCommand(CanExecute = nameof(CanEdit))]
    private void Cancel()
    {
        LeavePreview();
    }

    [RelayCommand(CanExecute = nameof(CanEdit))]
    private void RestoreDefaultShortcut()
    {
        ShortcutDraft = LauncherShortcut.PlatformDefault.Text;
        _shortcutError = null;
        NotifyShortcutChanged();
    }

    public void BeginShortcutCapture()
    {
        if (!CanEdit() || _shortcutCaptureActive)
        {
            return;
        }

        _shortcutCaptureActive = true;
        _shortcutError = null;
        _launcherHotkey.BeginCapture();
        NotifyShortcutChanged();
    }

    public bool SetShortcutKey(Key key, KeyModifiers modifiers)
    {
        if (LauncherShortcut.IsModifierKey(key))
        {
            return false;
        }

        if (!LauncherShortcut.TryCreate(key, modifiers, out var shortcut))
        {
            _shortcutError = new LocalizedMessage(
                "SettingsShortcutModifierRequired");
            NotifyShortcutChanged();
            return true;
        }

        ShortcutDraft = shortcut.Text;
        _shortcutError = null;
        NotifyShortcutChanged();
        return true;
    }

    public void EndShortcutCapture()
    {
        if (!_shortcutCaptureActive)
        {
            return;
        }

        _shortcutCaptureActive = false;
        _launcherHotkey.EndCapture();
        NotifyShortcutChanged();
    }

    public void CancelShortcutCapture()
    {
        EndShortcutCapture();
        ShortcutDraft = SavedShortcut.Text;
        _shortcutError = null;
        NotifyShortcutChanged();
    }

    partial void OnFollowSystemThemeChanged(bool value) => Preview();
    partial void OnCornerIndexChanged(int value) => Preview();
    partial void OnDensityIndexChanged(int value) => Preview();

    partial void OnSelectedThemeChanged(string value) => Preview();

    partial void OnIsSavingChanged(bool value)
    {
        SaveCommand.NotifyCanExecuteChanged();
        CancelCommand.NotifyCanExecuteChanged();
        RestoreDefaultShortcutCommand.NotifyCanExecuteChanged();
    }

    partial void OnShortcutDraftChanged(string value)
    {
        NotifyShortcutChanged();
    }

    private bool CanEdit()
    {
        return !IsSaving;
    }

    private AppearancePreferences CreatePreferences()
    {
        return new AppearancePreferences(
            AppearancePreferences.CurrentVersion,
            ParseTheme(SelectedTheme),
            SelectedLanguage,
            StoredShortcut,
            SelectedSshPromptTheme,
            SelectedUiFont?.Name,
            (int)Math.Round(UiFontSize, MidpointRounding.AwayFromZero),
            SelectedTerminalFont?.Name,
            (int)Math.Round(TerminalFontSize, MidpointRounding.AwayFromZero),
            TranslatePublicDescriptionsDraft,
            TranslationProviderDraft,
            (int)Math.Round(LogRetentionDays, MidpointRounding.AwayFromZero),
            FollowSystemTheme,
            CornerIndex,
            DensityIndex,
            DefaultProtocolIndex,
            string.IsNullOrWhiteSpace(InitialLocalDirectory) ? null : InitialLocalDirectory.Trim(),
            RememberWindowPosition: WindowPositionIndex == 1,
            ShareRdpDrives: ShareRdpDrives,
            RdpSharedFolders: RdpSharedFolders.SequenceEqual(_saved.RdpSharedFolders ?? [])
                ? _saved.RdpSharedFolders
                : RdpSharedFolders.ToArray());
    }

    private void Preview()
    {
        if (_updatingFields)
        {
            return;
        }

        OnPropertyChanged(nameof(HasChanges));
        var dark = FollowSystemTheme ? SystemDark : IsDark(ParseTheme(SelectedTheme));
        if (Palette.IsDark == dark && Palette.CornerIndex == CornerIndex && Palette.DensityIndex == DensityIndex)
        {
            return;
        }

        Palette.Apply(dark, _saved with { CornerIndex = CornerIndex, DensityIndex = DensityIndex });
    }

    private void RestoreFieldsFromSaved()
    {
        _updatingFields = true;
        try
        {
            FollowSystemTheme = _saved.FollowSystemTheme;
            CornerIndex = _saved.CornerIndex;
            DensityIndex = _saved.DensityIndex;
            DefaultProtocolIndex = _saved.DefaultProtocolIndex;
            WindowPositionIndex = _saved.RememberWindowPosition ? 1 : 0;
            InitialLocalDirectory = _saved.InitialLocalDirectory ?? string.Empty;
            ShareRdpDrives = _saved.ShareRdpDrives;
            SetSharedFolders(_saved.RdpSharedFolders ?? []);
            SelectedTheme = IsDark(_saved.Theme)
                ? DarkValue
                : LightValue;
            SelectedLanguage = _saved.UiLanguage!;
            SelectedSshPromptTheme = _saved.SshPromptTheme;
            TranslatePublicDescriptionsDraft = _saved.TranslatePublicDescriptions;
            TranslationProviderDraft = _saved.TranslationProvider;
            LogRetentionDays = _saved.LogRetentionDays;
            ShortcutDraft = SavedShortcut.Text;
            RestoreFontFields();
        }
        finally
        {
            _updatingFields = false;
        }

        OnPropertyChanged(nameof(HasChanges));
    }

    private async Task ApplyLogRetentionAsync(
        int retentionDays,
        CancellationToken cancellationToken = default)
    {
        if (_eventLog is null)
        {
            return;
        }

        try
        {
            _ = await _eventLog
                .PurgeExpiredAsync(retentionDays, cancellationToken)
                .ConfigureAwait(true);
        }
        catch (EventLogException)
        {
            if (_logRetentionErrorKey != "SettingsLogRetentionCleanupFailed")
            {
                _logRetentionErrorKey = "SettingsLogRetentionCleanupFailed";
                NotifyErrorChanged();
            }

            return;
        }

        if (_logRetentionErrorKey is not null)
        {
            _logRetentionErrorKey = null;
            NotifyErrorChanged();
        }
    }

    private void RestoreFontFields()
    {
        var fonts = AppearanceFonts.Current;
        _uiFontChoices = null;
        _terminalFontChoices = null;
        OnPropertyChanged(nameof(UiFontChoices));
        OnPropertyChanged(nameof(TerminalFontChoices));
        SelectedUiFont = new(_saved.UiFontFamily, fonts.Resolve(_saved.UiFontFamily, terminal: false));
        SelectedTerminalFont = new(_saved.TerminalFontFamily, fonts.Resolve(_saved.TerminalFontFamily, terminal: true));
        UiFontSize = _saved.UiFontSize;
        TerminalFontSize = _saved.TerminalFontSize;
    }

    private void ClearSaveError()
    {
        if (_saveError is null)
        {
            return;
        }

        _saveError = null;
        NotifyErrorChanged();
    }

    private void ShowShortcutFailure(LauncherHotkeyFailure failure)
    {
        RestoreFieldsFromSaved();
        ApplySaved();
        _shortcutError = new LocalizedMessage(
            failure == LauncherHotkeyFailure.Conflict
                ? "SettingsShortcutConflict"
                : "SettingsShortcutRegistrationFailed");
        NotifyShortcutChanged();
    }

    private void NotifyErrorChanged()
    {
        OnPropertyChanged(nameof(ErrorMessage));
        OnPropertyChanged(nameof(HasError));
    }

    private void NotifyShortcutChanged()
    {
        OnPropertyChanged(nameof(ShortcutStatusText));
        OnPropertyChanged(nameof(HasShortcutError));
    }

    private void OnLauncherHotkeyStateChanged(object? sender, EventArgs e)
    {
        NotifyShortcutChanged();
    }

    private LaunchAtLoginStatus ReadLaunchAtLoginSafely()
    {
        try
        {
            return _launchAtLogin.Read();
        }
        catch (Exception exception) when (IsPlatformFailure(exception))
        {
            _launchAtLoginError = new LocalizedMessage(
                "SettingsLaunchAtLoginUpdateFailed");
            return new LaunchAtLoginStatus(
                LaunchAtLoginState.Unavailable,
                exception.Message);
        }
    }

    private void ApplyLaunchAtLogin(bool enabled)
    {
        _launchAtLoginError = null;
        try
        {
            _launchAtLoginStatus = _launchAtLogin.SetEnabled(enabled);
            var state = _launchAtLoginStatus.State;
            var hasDetail = !string.IsNullOrWhiteSpace(
                _launchAtLoginStatus.Detail);
            var requestedEnableDidNotApply =
                enabled && state == LaunchAtLoginState.NotRegistered;
            var requestedDisableDidNotApply =
                !enabled && state == LaunchAtLoginState.Enabled;
            if (hasDetail ||
                requestedEnableDidNotApply ||
                requestedDisableDidNotApply)
            {
                _launchAtLoginError = new LocalizedMessage(
                    "SettingsLaunchAtLoginUpdateFailed");
            }
        }
        catch (Exception exception) when (IsPlatformFailure(exception))
        {
            _launchAtLoginStatus = new LaunchAtLoginStatus(
                LaunchAtLoginState.Unavailable,
                exception.Message);
            _launchAtLoginError = new LocalizedMessage(
                "SettingsLaunchAtLoginUpdateFailed");
        }

        RefreshLaunchAtLoginDisplay();
    }

    private void RefreshLaunchAtLoginDisplay()
    {
        _updatingLaunchAtLogin = true;
        try
        {
            _launchAtLoginChecked =
                _launchAtLoginStatus.State == LaunchAtLoginState.Enabled;
            OnPropertyChanged(nameof(IsLaunchAtLoginChecked));
            OnPropertyChanged(nameof(LaunchAtLoginStatusText));
            OnPropertyChanged(nameof(HasLaunchAtLoginError));
        }
        finally
        {
            _updatingLaunchAtLogin = false;
        }
    }

    private static bool IsPlatformFailure(Exception exception)
    {
        return exception is IOException or UnauthorizedAccessException or
            SecurityException or InvalidDataException or ArgumentException or
            NotSupportedException;
    }

    private static string ShortcutFailureText(
        LauncherHotkeyFailure failure)
    {
        return Strings.Get(
            failure == LauncherHotkeyFailure.Conflict
                ? "SettingsShortcutConflict"
                : "SettingsShortcutRegistrationFailed");
    }

    private static string ParseShortcut(string? value)
    {
        return value is null
            ? LauncherShortcut.PlatformDefault.Text
            : LauncherShortcut.Parse(value).Text;
    }

    private LauncherShortcut SavedShortcut =>
        _saved.QuickLauncherShortcut is null
            ? LauncherShortcut.PlatformDefault
            : LauncherShortcut.Parse(_saved.QuickLauncherShortcut);

    private string? StoredShortcut
    {
        get
        {
            var shortcut = LauncherShortcut.Parse(ShortcutDraft);
            return shortcut == LauncherShortcut.PlatformDefault
                ? null
                : shortcut.Text;
        }
    }

    private static AppearanceTheme ParseTheme(string? value)
    {
        return string.Equals(value, DarkValue, StringComparison.Ordinal)
            ? AppearanceTheme.Dark
            : AppearanceTheme.Light;
    }

    private static bool IsDark(AppearanceTheme theme)
    {
        return theme == AppearanceTheme.Dark;
    }

    private sealed class StandaloneLaunchAtLoginService
        : ILaunchAtLoginService
    {
        public LaunchAtLoginStatus Read()
        {
            return new LaunchAtLoginStatus(
                LaunchAtLoginState.Unavailable);
        }

        public LaunchAtLoginStatus SetEnabled(bool enabled)
        {
            return Read();
        }
    }

    private sealed record PromptThemeDownloadMessage(
        LocalizedMessage Message,
        bool IsError);

    private sealed class StandaloneLauncherHotkeyService
        : ILauncherHotkeyService
    {
        private string _savedShortcut =
            LauncherShortcut.PlatformDefault.Text;

        public bool IsGlobal => false;

        public LauncherHotkeyState State { get; private set; } = new(
            false,
            LauncherShortcut.PlatformDefault.Text,
            LauncherHotkeyFailure.NotAttached);

        public LauncherShortcut? ActiveShortcut => null;

        public event EventHandler? Activated
        {
            add { }
            remove { }
        }

        public event EventHandler? StateChanged;

        public void Attach(Avalonia.Controls.Window window)
        {
        }

        public void ApplySaved(string shortcut)
        {
            _savedShortcut = ParseShortcut(shortcut);
            State = new LauncherHotkeyState(
                false,
                _savedShortcut,
                LauncherHotkeyFailure.NotAttached);
            StateChanged?.Invoke(this, EventArgs.Empty);
        }

        public bool MatchesForegroundShortcut(
            Key key,
            KeyModifiers modifiers,
            bool isComposing)
        {
            return false;
        }

        public LauncherHotkeyPreparation PrepareChange(string shortcut)
        {
            var parsed = ParseShortcut(shortcut);
            if (!string.Equals(
                    parsed,
                    _savedShortcut,
                    StringComparison.Ordinal))
            {
                return new LauncherHotkeyPreparation(
                    static () => { },
                    static () => { },
                    LauncherHotkeyFailure.NotAttached);
            }

            return new LauncherHotkeyPreparation(
                () =>
                {
                    _savedShortcut = parsed;
                    State = new LauncherHotkeyState(
                        false,
                        parsed,
                        LauncherHotkeyFailure.NotAttached);
                    StateChanged?.Invoke(this, EventArgs.Empty);
                },
                static () => { });
        }

        public void BeginCapture()
        {
        }

        public void EndCapture()
        {
        }

        public void Dispose()
        {
        }
    }
}
