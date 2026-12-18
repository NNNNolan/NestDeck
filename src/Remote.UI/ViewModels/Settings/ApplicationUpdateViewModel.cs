using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Remote.UI.Platform;
using Remote.UI.Resources;

namespace Remote.UI.ViewModels.Settings;

public sealed partial class ApplicationUpdateViewModel :
    LocalizedObservableObject,
    IDisposable
{
    private readonly ApplicationUpdateService? _service;
    private readonly Action<Uri> _openUrl;
    private readonly object _gate = new();
    private CancellationTokenSource? _activeCheck;
    private UpdateState _state = UpdateState.NotChecked;
    private string? _latestVersion;
    private Uri? _releaseUri;
    private int _startupCheckStarted;
    private int _disposed;

    internal ApplicationUpdateViewModel()
    {
        _openUrl = SystemBrowser.Open;
    }

    internal ApplicationUpdateViewModel(
        ApplicationUpdateService service,
        Action<Uri>? openUrl = null)
    {
        _service = service ?? throw new ArgumentNullException(nameof(service));
        _openUrl = openUrl ?? SystemBrowser.Open;
    }

    public string Version => ApplicationInfo.Version;

    public string Author => ApplicationInfo.Author;

    public string RepositoryUrl => ApplicationInfo.RepositoryUrl;

    public string LatestVersion => _latestVersion ?? string.Empty;

    public string ReleaseUrl => _releaseUri?.AbsoluteUri ?? string.Empty;

    public bool HasAvailableUpdate => _releaseUri is not null;

    public bool CanCheckUpdates =>
        _service is not null &&
        !IsChecking &&
        Volatile.Read(ref _disposed) == 0;

    public bool IsStatusError =>
        _state is UpdateState.Failed or UpdateState.OpenFailed;

    public string StatusText => _state switch
    {
        UpdateState.Checking => Strings.Get("SettingsAboutChecking"),
        UpdateState.UpToDate => Strings.Get("SettingsAboutUpToDate"),
        UpdateState.UpdateAvailable =>
            Strings.Format("SettingsAboutUpdateAvailable", LatestVersion),
        UpdateState.NoRelease => Strings.Get("SettingsAboutNoRelease"),
        UpdateState.Failed => Strings.Get("SettingsAboutUpdateFailed"),
        UpdateState.OpenFailed => Strings.Get("SettingsAboutOpenFailed"),
        _ => Strings.Get("SettingsAboutNotChecked"),
    };

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanCheckUpdates))]
    [NotifyCanExecuteChangedFor(nameof(CheckForUpdatesCommand))]
    private bool _isChecking;

    internal async Task<bool> CheckOnStartupAsync()
    {
        if (_service is null ||
            Interlocked.Exchange(ref _startupCheckStarted, 1) != 0)
        {
            return false;
        }

        return await CheckCoreAsync().ConfigureAwait(true);
    }

    [RelayCommand(CanExecute = nameof(CanCheckUpdates))]
    private Task CheckForUpdatesAsync()
    {
        return CheckCoreAsync();
    }

    [RelayCommand]
    private void OpenRepository()
    {
        Open(new Uri(ApplicationInfo.RepositoryUrl, UriKind.Absolute));
    }

    [RelayCommand(CanExecute = nameof(CanOpenRelease))]
    private void OpenRelease()
    {
        if (_releaseUri is { } releaseUri)
        {
            Open(releaseUri);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        CancellationTokenSource? active;
        lock (_gate)
        {
            active = _activeCheck;
        }

        try
        {
            active?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        OnPropertyChanged(nameof(CanCheckUpdates));
        CheckForUpdatesCommand.NotifyCanExecuteChanged();
        OpenReleaseCommand.NotifyCanExecuteChanged();
    }

    protected override void RefreshLocalizedProperties()
    {
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(IsStatusError));
    }

    private async Task<bool> CheckCoreAsync()
    {
        var service = _service;
        if (service is null ||
            IsChecking ||
            Volatile.Read(ref _disposed) != 0)
        {
            return false;
        }

        var cancellation = new CancellationTokenSource();
        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                cancellation.Dispose();
                return false;
            }

            _activeCheck = cancellation;
        }

        SetState(UpdateState.Checking);
        IsChecking = true;
        try
        {
            var result = await service
                .CheckAsync(cancellation.Token)
                .ConfigureAwait(true);
            if (Volatile.Read(ref _disposed) != 0)
            {
                return false;
            }

            ApplyResult(result);
            return result.Status == UpdateCheckStatus.UpdateAvailable;
        }
        catch (OperationCanceledException)
            when (cancellation.IsCancellationRequested ||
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
            lock (_gate)
            {
                if (ReferenceEquals(_activeCheck, cancellation))
                {
                    _activeCheck = null;
                }
            }

            cancellation.Dispose();
            if (Volatile.Read(ref _disposed) == 0)
            {
                IsChecking = false;
            }
        }
    }

    private void ApplyResult(UpdateCheckResult result)
    {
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

    private bool CanOpenRelease()
    {
        return HasAvailableUpdate && Volatile.Read(ref _disposed) == 0;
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
        OnPropertyChanged(nameof(ReleaseUrl));
        OnPropertyChanged(nameof(HasAvailableUpdate));
        OpenReleaseCommand.NotifyCanExecuteChanged();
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
    }
}
