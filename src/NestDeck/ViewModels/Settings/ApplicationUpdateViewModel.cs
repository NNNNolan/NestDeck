using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NestDeck.Models.Settings;
using NestDeck.Platform;
using NestDeck.Resources;

namespace NestDeck.ViewModels.Settings;

public sealed partial class ApplicationUpdateViewModel :
    LocalizedObservableObject,
    IDisposable
{
    private readonly ApplicationUpdateService? _service;
    private readonly Action<Uri> _openUrl;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Action<ProcessStartInfo> _launch = StartInstaller;
    internal Func<string, Task<bool>>? ConfirmUpdateAsync { get; set; }
    internal Action<ProcessStartInfo?>? InstallStarted { get; set; }
    internal Action<string>? NotifyStatus { get; set; }
    private UpdateState _state = UpdateState.NotChecked;
    private string? _latestVersion;
    private string? _releaseNotes;
    private Uri? _releaseUri;
    private int _startupCheckStarted;
    private int _disposed;

    internal ApplicationUpdateViewModel()
    {
        _openUrl = SystemBrowser.Open;
    }

    internal ApplicationUpdateViewModel(
        ApplicationUpdateService service,
        Action<Uri>? openUrl = null,
        Action<ProcessStartInfo>? launch = null)
    {
        _service = service ?? throw new ArgumentNullException(nameof(service));
        _openUrl = openUrl ?? SystemBrowser.Open;
        _launch = launch ?? StartInstaller;
    }

    public string Version => ApplicationInfo.Version;

    public string Author => ApplicationInfo.Author;

    public string RepositoryUrl => ApplicationInfo.RepositoryUrl;

    public string LatestVersion => _latestVersion ?? string.Empty;

    public bool ShowReleaseNotes => _releaseNotes is not null;

    public string ReleaseNotesTitle => Strings.Format("SettingsAboutReleaseNotes", LatestVersion);

    public string ReleaseNotes
    {
        get
        {
            if (_releaseNotes is null)
            {
                return string.Empty;
            }

            var heading = SupportedLanguages.SimplifiedChinese.MatchesSystemLanguage(Strings.Culture.Name)
                ? "## 简体中文" : "## English";
            var section = new StringBuilder();
            var selected = false;
            foreach (var line in _releaseNotes.AsSpan().TrimStart('\uFEFF').EnumerateLines())
            {
                if (line.StartsWith("## ", StringComparison.Ordinal))
                {
                    if (selected) { break; }
                    selected = line.TrimEnd().Equals(heading, StringComparison.OrdinalIgnoreCase);
                }
                else if (selected)
                {
                    section.Append(line).AppendLine();
                }
            }

            var text = section.ToString().Trim();
            return text.Length > 0 ? text : Strings.Get("SettingsAboutNotesUnavailable");
        }
    }

    public string UpdateActionText => Strings.Get("SettingsAboutDownloadUpdate");

    public bool HasAvailableUpdate => _releaseUri is not null;

    public bool CanCheckUpdates =>
        _service is not null &&
        !IsChecking && !IsInstalling &&
        Volatile.Read(ref _disposed) == 0;

    public bool IsStatusError =>
        _state is UpdateState.Failed or UpdateState.OpenFailed or UpdateState.InstallFailed;

    public string StatusText => _state switch
    {
        UpdateState.Checking => Strings.Get("SettingsAboutChecking"),
        UpdateState.UpToDate => Strings.Get("SettingsAboutUpToDate"),
        UpdateState.UpdateAvailable =>
            Strings.Format("SettingsAboutUpdateAvailable", LatestVersion),
        UpdateState.NoRelease => Strings.Get("SettingsAboutNoRelease"),
        UpdateState.Failed => Strings.Get("SettingsAboutUpdateFailed"),
        UpdateState.Downloading => Strings.Get("SettingsAboutDownloading"),
        UpdateState.Installing => Strings.Get("SettingsAboutInstalling"),
        UpdateState.InstallFailed => Strings.Get("SettingsAboutInstallFailed"),
        UpdateState.OpenFailed => Strings.Get("SettingsAboutOpenFailed"),
        _ => Strings.Get("SettingsAboutNotChecked"),
    };

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanCheckUpdates))]
    [NotifyCanExecuteChangedFor(nameof(CheckForUpdatesCommand))]
    [NotifyCanExecuteChangedFor(nameof(InstallUpdateCommand))]
    private bool _isChecking;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanCheckUpdates))]
    [NotifyCanExecuteChangedFor(nameof(CheckForUpdatesCommand))]
    [NotifyCanExecuteChangedFor(nameof(InstallUpdateCommand))]
    private bool _isInstalling;

    internal async Task<bool> CheckOnStartupAsync()
    {
        if (_service is null ||
            Interlocked.Exchange(ref _startupCheckStarted, 1) != 0)
        {
            return false;
        }

        return await CheckCoreAsync(includeCurrentNotes: false).ConfigureAwait(true);
    }

    [RelayCommand(CanExecute = nameof(CanCheckUpdates))]
    private async Task CheckForUpdatesAsync()
    {
        if (await CheckCoreAsync(includeCurrentNotes: true) && ConfirmUpdateAsync is not null)
        {
            await InstallUpdateAsync();
        }
    }

    [RelayCommand]
    private void OpenRepository()
    {
        Open(new Uri(ApplicationInfo.RepositoryUrl, UriKind.Absolute));
    }

    [RelayCommand(CanExecute = nameof(CanInstallUpdate))]
    private async Task InstallUpdateAsync()
    {
        if (!CanInstallUpdate() || _releaseUri is not { } release || _service is null)
        {
            return;
        }

        if (ConfirmUpdateAsync is not { } confirm)
        {
            return;
        }

        IsInstalling = true;
        var token = _lifetime.Token;
        try
        {
            if (!await confirm(LatestVersion) || token.IsCancellationRequested)
            {
                return;
            }

            SetState(UpdateState.Downloading);
            NotifyStatus?.Invoke(StatusText);
            var restart = await _service.InstallAsync(release, _launch, token);
            SetState(UpdateState.Installing);
            InstallStarted?.Invoke(restart);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (ApplicationUpdateService.IsCheckFailure(exception) ||
            exception is Win32Exception or UnauthorizedAccessException or OperationCanceledException or
                NotSupportedException or InvalidOperationException)
        {
            SetState(UpdateState.InstallFailed);
            NotifyStatus?.Invoke(StatusText);
        }
        finally
        {
            IsInstalling = _state == UpdateState.Installing;
        }
    }

    private static void StartInstaller(ProcessStartInfo start)
    {
        using var installer = Process.Start(start) ?? throw new InvalidOperationException("Installer did not start.");
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        // The service provider may resume disposal off the UI thread. Bound buttons
        // must not receive command notifications while the window is shutting down.
        _lifetime.Cancel();
        _lifetime.Dispose();
    }

    protected override void RefreshLocalizedProperties()
    {
        OnPropertyChanged(nameof(UpdateActionText));
        OnPropertyChanged(nameof(ReleaseNotesTitle));
        OnPropertyChanged(nameof(ReleaseNotes));
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(IsStatusError));
    }

    private async Task<bool> CheckCoreAsync(bool includeCurrentNotes)
    {
        var service = _service;
        if (service is null || !CanCheckUpdates)
        {
            return false;
        }

        var token = _lifetime.Token;
        SetState(UpdateState.Checking);
        IsChecking = true;
        try
        {
            var result = await service
                .CheckAsync(token, includeCurrentNotes)
                .ConfigureAwait(true);
            if (Volatile.Read(ref _disposed) != 0)
            {
                return false;
            }

            ApplyResult(result);
            return result.Status == UpdateCheckStatus.UpdateAvailable;
        }
        catch (OperationCanceledException)
            when (token.IsCancellationRequested ||
                  Volatile.Read(ref _disposed) != 0)
        {
            return false;
        }
        catch (OperationCanceledException)
        {
            if (Volatile.Read(ref _disposed) == 0)
            {
                SetState(UpdateState.Failed);
            }

            return false;
        }
        catch (Exception exception)
            when (ApplicationUpdateService.IsCheckFailure(exception))
        {
            if (Volatile.Read(ref _disposed) == 0)
            {
                SetState(UpdateState.Failed);
            }

            return false;
        }
        finally
        {
            if (Volatile.Read(ref _disposed) == 0)
            {
                IsChecking = false;
            }
        }
    }

    private void ApplyResult(UpdateCheckResult result)
    {
        _releaseNotes = result.ReleaseNotes;
        if (result.Status == UpdateCheckStatus.UpdateAvailable &&
            result.LatestVersion is not null &&
            result.ReleaseUri is not null)
        {
            _latestVersion = result.LatestVersion;
            _releaseUri = result.ReleaseUri;
            NotifyUpdateChanged();
            SetState(UpdateState.UpdateAvailable);
            return;
        }

        if (result.Status == UpdateCheckStatus.UpToDate &&
            result.LatestVersion is not null)
        {
            _latestVersion = result.LatestVersion;
            _releaseUri = null;
            NotifyUpdateChanged();
            SetState(UpdateState.UpToDate);
            return;
        }

        _latestVersion = null;
        _releaseUri = null;
        NotifyUpdateChanged();
        SetState(UpdateState.NoRelease);
    }

    private void Open(Uri uri)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        try
        {
            _openUrl(uri);
        }
        catch (Exception exception)
            when (exception is Win32Exception or IOException or
                InvalidOperationException or NotSupportedException)
        {
            if (Volatile.Read(ref _disposed) == 0)
            {
                SetState(UpdateState.OpenFailed);
            }
        }
    }

    private bool CanInstallUpdate()
    {
        return HasAvailableUpdate && CanCheckUpdates;
    }

    private void SetState(UpdateState state)
    {
        _state = state;
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(IsStatusError));
    }

    private void NotifyUpdateChanged()
    {
        OnPropertyChanged(nameof(LatestVersion));
        OnPropertyChanged(nameof(ShowReleaseNotes));
        OnPropertyChanged(nameof(ReleaseNotesTitle));
        OnPropertyChanged(nameof(ReleaseNotes));
        OnPropertyChanged(nameof(HasAvailableUpdate));
        InstallUpdateCommand.NotifyCanExecuteChanged();
    }

    private enum UpdateState
    {
        NotChecked,
        Checking,
        UpToDate,
        UpdateAvailable,
        NoRelease,
        Failed,
        OpenFailed,
        Downloading,
        Installing,
        InstallFailed,
    }
}
