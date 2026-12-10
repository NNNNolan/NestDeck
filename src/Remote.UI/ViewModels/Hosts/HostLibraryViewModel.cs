using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Remote.Core.Hosts;
using Remote.Services.Importing;
using Remote.Services.Hosts;
using Remote.UI.Models.Hosts;
using Remote.UI.Resources;
using Remote.UI.ViewModels.Imports;

namespace Remote.UI.ViewModels.Hosts;

public sealed partial class HostLibraryViewModel : LocalizedObservableObject, IDisposable
{
    private readonly HostLibraryService _service;
    private readonly Func<HostProfile, Task>? _connect;
    private readonly Func<Guid, int> _countHostSessions;
    private readonly Func<Guid, Task> _closeHostSessions;
    private readonly object _reloadLock = new();
    private CancellationTokenSource? _reloadCancellation;
    private IReadOnlyList<HostProfile> _allHosts = Array.Empty<HostProfile>();
    private int _reloadVersion;
    private bool _initialized;
    private bool _syncingGroups;
    private bool _disposed;
    private LocalizedMessage? _errorMessage;
    private LocalizedMessage? _deleteTitle;
    private LocalizedMessage? _deleteError;
    private readonly List<LocalizedMessage> _warnings = [];

    public HostLibraryViewModel(
        HostLibraryService service,
        Func<HostProfile, Task>? connect = null,
        Func<Guid, int>? countHostSessions = null,
        Func<Guid, Task>? closeHostSessions = null,
        HostImportService? importService = null)
    {
        _service = service;
        _connect = connect;
        _countHostSessions = countHostSessions ?? (static _ => 0);
        _closeHostSessions = closeHostSessions ?? (static _ => Task.CompletedTask);
        Importer = importService is null
            ? null
            : new HostImportViewModel(importService, AfterImportAsync);
    }

    public event EventHandler? FocusSearchRequested;

    public event EventHandler? QuickLauncherRequested;

    public HostImportViewModel? Importer { get; }

    public bool HasImport => Importer is not null;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSearch))]
    [NotifyPropertyChangedFor(nameof(ShowEmptyLibrary))]
    [NotifyPropertyChangedFor(nameof(ShowEmptyResults))]
    private string _searchText = string.Empty;

    [ObservableProperty]
    private bool _isRecentSort;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowLoadingState))]
    [NotifyPropertyChangedFor(nameof(ShowEmptyLibrary))]
    [NotifyPropertyChangedFor(nameof(ShowEmptyResults))]
    private bool _isBusy;

    [ObservableProperty]
    private bool _isMutating;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowLoadingState))]
    [NotifyPropertyChangedFor(nameof(ShowEmptyLibrary))]
    [NotifyPropertyChangedFor(nameof(ShowEmptyResults))]
    private IReadOnlyList<HostCardViewModel> _hosts = Array.Empty<HostCardViewModel>();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowEmptyLibrary))]
    [NotifyPropertyChangedFor(nameof(ShowEmptyResults))]
    private IReadOnlyList<HostGroupFilter> _groups = Array.Empty<HostGroupFilter>();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowEmptyLibrary))]
    [NotifyPropertyChangedFor(nameof(ShowEmptyResults))]
    private HostGroupFilter? _selectedGroup;

    [ObservableProperty]
    private HostEditorViewModel? _editor;

    [ObservableProperty]
    private bool _isDeleteDialogOpen;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DeleteActionLabel))]
    private bool _isDeleteConflict;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DeleteDescription))]
    [NotifyPropertyChangedFor(nameof(DeleteSessionSummary))]
    private int _activeSessionCount;

    private HostCardViewModel? _pendingDelete;

    public string? ErrorMessage
    {
        get
        {
            if (_errorMessage is null && _warnings.Count == 0)
            {
                return null;
            }

            var messages = new List<string>(_warnings.Count + 1);
            if (_errorMessage is not null)
            {
                messages.Add(_errorMessage.Text);
            }

            messages.AddRange(_warnings.Select(warning => warning.Text));
            return string.Join(' ', messages);
        }
    }

    public string DeleteTitle => _deleteTitle?.Text ?? string.Empty;

    public string? DeleteError => _deleteError?.Text;

    public bool HasSearch => !string.IsNullOrWhiteSpace(SearchText);

    public bool HasError => !string.IsNullOrWhiteSpace(ErrorMessage);

    public bool HasDeleteError => !string.IsNullOrWhiteSpace(DeleteError);

    public string DeleteActionLabel => Strings.Get(IsDeleteConflict ? "DeleteLatest" : "Delete");

    public string DeleteDescription => ActiveSessionCount == 0
        ? Strings.Get("DeleteHostDescription")
        : Strings.Get("DeleteHostSessionsImpact");

    public string DeleteSessionSummary => ActiveSessionCount == 0
        ? Strings.Get("DeleteNoActiveSessions")
        : Strings.Format("DeleteActiveSessions", ActiveSessionCount);

    public bool ShowLoadingState => IsBusy && Hosts.Count == 0;

    public bool ShowEmptyLibrary =>
        !IsBusy &&
        !HasError &&
        Hosts.Count == 0 &&
        !HasSearch &&
        string.IsNullOrEmpty(SelectedGroup?.Path);

    public bool ShowEmptyResults =>
        !IsBusy &&
        !HasError &&
        Hosts.Count == 0 &&
        (HasSearch || !string.IsNullOrEmpty(SelectedGroup?.Path));

    public bool IsNameSort => !IsRecentSort;

    internal bool CanConnect => _connect is not null;

    public async Task InitializeAsync()
    {
        if (_initialized)
        {
            return;
        }

        _initialized = true;
        await RecoverAndReloadAsync(showBusy: true);
    }

    public void RequestSearchFocus()
    {
        FocusSearchRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void ShowQuickLauncher()
    {
        if (!_disposed)
        {
            QuickLauncherRequested?.Invoke(this, EventArgs.Empty);
        }
    }

    [RelayCommand]
    private Task RefreshAsync()
    {
        return RecoverAndReloadAsync(showBusy: true);
    }

    [RelayCommand]
    private void NewHost()
    {
        if (IsMutating)
        {
            return;
        }

        Editor = new HostEditorViewModel(
            _service,
            GetGroupPaths(),
            null,
            AfterEditorSavedAsync,
            OnEditorCleanupPending,
            SelectedGroup?.Path ?? string.Empty);
    }

    [RelayCommand]
    private void OpenImport()
    {
        Importer?.OpenCommand.Execute(null);
    }

    [RelayCommand]
    private void SetNameSort()
    {
        IsRecentSort = false;
    }

    [RelayCommand]
    private void SetRecentSort()
    {
        IsRecentSort = true;
    }

    [RelayCommand]
    private void CancelDelete()
    {
        if (IsMutating)
        {
            return;
        }

        CloseDeleteDialog();
    }

    [RelayCommand]
    private async Task ConfirmDeleteAsync()
    {
        if (IsMutating || _pendingDelete is null)
        {
            return;
        }

        var host = _pendingDelete.Profile;
        IsMutating = true;
        SetDeleteError(null);
        try
        {
            ActiveSessionCount = _countHostSessions(host.Id);
            if (ActiveSessionCount > 0)
            {
                try
                {
                    await _closeHostSessions(host.Id);
                }
                catch (Exception exception)
                {
                    ActiveSessionCount = _countHostSessions(host.Id);
                    SetDeleteError(new LocalizedMessage(
                        "DeleteSessionsError",
                        exception.Message));
                    return;
                }

                ActiveSessionCount = _countHostSessions(host.Id);
                if (ActiveSessionCount > 0)
                {
                    SetDeleteError(
                        new LocalizedMessage("DeleteSessionsRemaining"));
                    return;
                }
            }

            await _service.DeleteAsync(host.Id, host.Revision);
            CloseDeleteDialog();
            await ReloadAsync(showBusy: false, delayMilliseconds: 0);
        }
        catch (HostRevisionConflictException)
        {
            try
            {
                var latest = await _service.GetAsync(host.Id);
                if (latest is null)
                {
                    CloseDeleteDialog();
                    await ReloadAsync(showBusy: false, delayMilliseconds: 0);
                    SetError(new LocalizedMessage("HostDeleted"));
                    return;
                }

                _pendingDelete = new HostCardViewModel(latest, this);
                ActiveSessionCount = _countHostSessions(latest.Id);
                _deleteTitle = new LocalizedMessage(
                    "DeleteHostTitle",
                    latest.Name);
                OnPropertyChanged(nameof(DeleteTitle));
                IsDeleteConflict = true;
                SetDeleteError(new LocalizedMessage("DeleteConflict"));
            }
            catch (Exception exception)
            {
                SetDeleteError(new LocalizedMessage(
                    "HostOperationError",
                    exception.Message));
            }

            await ReloadAsync(showBusy: false, delayMilliseconds: 0);
        }
        catch (HostNotFoundException)
        {
            CloseDeleteDialog();
            await ReloadAsync(showBusy: false, delayMilliseconds: 0);
            SetError(new LocalizedMessage("HostDeleted"));
        }
        catch (HostSecretCleanupPendingException exception)
        {
            CloseDeleteDialog();
            await ReloadAsync(showBusy: false, delayMilliseconds: 0);
            AddWarning(new LocalizedMessage(
                "HostDeleteCleanupPending",
                (Func<string>)(() => SecretCleanupText.Describe(
                    exception.Cleanup))));
        }
        catch (Exception exception)
        {
            SetDeleteError(new LocalizedMessage(
                "HostOperationError",
                exception.Message));
        }
        finally
        {
            IsMutating = false;
        }
    }

    internal void Edit(HostCardViewModel card)
    {
        if (IsMutating)
        {
            return;
        }

        Editor = new HostEditorViewModel(
            _service,
            GetGroupPaths(),
            card.Profile,
            AfterEditorSavedAsync,
            OnEditorCleanupPending);
    }

    internal async Task ConnectAsync(HostCardViewModel card)
    {
        if (_connect is null || _disposed)
        {
            return;
        }

        SetError(null);
        try
        {
            var latest = await _service.GetAsync(card.Profile.Id);
            if (latest is null)
            {
                await ReloadAsync(showBusy: false, delayMilliseconds: 0);
                SetError(new LocalizedMessage("HostDeleted"));
                return;
            }

            if (!CanOpenHost(latest))
            {
                SetError(new LocalizedMessage("RdpUnavailable"));
                return;
            }

            await _connect(latest);
        }
        catch (Exception exception)
        {
            ReportOperationError(exception);
        }
    }

    internal async Task DuplicateAsync(HostCardViewModel card)
    {
        if (IsMutating)
        {
            return;
        }

        IsMutating = true;
        SetError(null);
        try
        {
            await _service.DuplicateAsync(card.Profile.Id, CreateCopyName(card.Name));
            await ReloadAsync(showBusy: false, delayMilliseconds: 0);
        }
        catch (Exception exception)
        {
            ReportOperationError(exception);
        }
        finally
        {
            IsMutating = false;
        }
    }

    internal async Task TogglePinAsync(HostCardViewModel card)
    {
        if (IsMutating)
        {
            return;
        }

        IsMutating = true;
        SetError(null);
        try
        {
            await _service.SetPinnedAsync(
                card.Profile.Id,
                card.Profile.Revision,
                !card.Profile.IsPinned);
            await ReloadAsync(showBusy: false, delayMilliseconds: 0);
        }
        catch (Exception exception)
        {
            ReportOperationError(exception);
        }
        finally
        {
            IsMutating = false;
        }
    }

    internal void RequestDelete(HostCardViewModel card)
    {
        if (IsMutating)
        {
            return;
        }

        _pendingDelete = card;
        ActiveSessionCount = _countHostSessions(card.Profile.Id);
        IsDeleteConflict = false;
        SetDeleteError(null);
        _deleteTitle = new LocalizedMessage("DeleteHostTitle", card.Name);
        OnPropertyChanged(nameof(DeleteTitle));
        IsDeleteDialogOpen = true;
    }

    partial void OnSearchTextChanged(string value)
    {
        QueueReload(delayMilliseconds: 220, showBusy: false);
    }

    partial void OnSelectedGroupChanged(HostGroupFilter? value)
    {
        if (!_syncingGroups)
        {
            QueueReload(delayMilliseconds: 0, showBusy: false);
        }
    }

    partial void OnIsRecentSortChanged(bool value)
    {
        OnPropertyChanged(nameof(IsNameSort));
        QueueReload(delayMilliseconds: 0, showBusy: false);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Importer?.Dispose();
        DisposeReload();
    }

    public async Task DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (Importer is not null)
        {
            await Importer.DisposeAsync();
        }

        DisposeReload();
    }

    private void DisposeReload()
    {
        lock (_reloadLock)
        {
            _reloadCancellation?.Cancel();
            _reloadCancellation?.Dispose();
            _reloadCancellation = null;
        }
    }

    private void QueueReload(int delayMilliseconds, bool showBusy)
    {
        if (!_initialized || _disposed)
        {
            return;
        }

        _ = ReloadAsync(showBusy, delayMilliseconds);
    }

    private async Task ReloadAsync(bool showBusy, int delayMilliseconds)
    {
        CancellationTokenSource cancellation;
        lock (_reloadLock)
        {
            _reloadCancellation?.Cancel();
            _reloadCancellation?.Dispose();
            cancellation = new CancellationTokenSource();
            _reloadCancellation = cancellation;
        }

        var version = Interlocked.Increment(ref _reloadVersion);
        var token = cancellation.Token;
        if (showBusy)
        {
            IsBusy = true;
        }

        try
        {
            if (delayMilliseconds > 0)
            {
                await Task.Delay(delayMilliseconds, token);
            }

            var allHosts = await _service.ListAsync(cancellationToken: token);
            var filteredHosts = HasSearch || !string.IsNullOrEmpty(SelectedGroup?.Path)
                ? await _service.ListAsync(
                    new HostLibraryQuery
                    {
                        SearchText = SearchText,
                        GroupPath = SelectedGroup?.Path,
                        SortBy = IsRecentSort ? HostSortField.LastConnected : HostSortField.Name,
                        Descending = IsRecentSort
                    },
                    token)
                : SortLocally(allHosts);

            if (token.IsCancellationRequested || version != _reloadVersion)
            {
                return;
            }

            await Dispatcher.UIThread.InvokeAsync(() => Apply(allHosts, filteredHosts));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            if (version == _reloadVersion && !token.IsCancellationRequested)
            {
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    SetError(new LocalizedMessage(
                        "LoadError",
                        exception.Message));
                });
            }
        }
        finally
        {
            if (version == _reloadVersion && !_disposed)
            {
                await Dispatcher.UIThread.InvokeAsync(() => IsBusy = false);
            }
        }
    }

    private void Apply(
        IReadOnlyList<HostProfile> allHosts,
        IReadOnlyList<HostProfile> filteredHosts)
    {
        _allHosts = allHosts;
        SetError(null);

        var selectedPath = SelectedGroup?.Path ?? string.Empty;
        var groups = new List<HostGroupFilter>
        {
            new(
                Strings.Get("AllHosts"),
                string.Empty,
                allHosts.Count,
                "AllHosts")
        };
        groups.AddRange(GetGroupPaths()
            .Select(path => new HostGroupFilter(
                path,
                path,
                allHosts.Count(host => IsInGroup(host, path)))));

        _syncingGroups = true;
        try
        {
            Groups = groups;
            SelectedGroup = groups.FirstOrDefault(group =>
                string.Equals(group.Path, selectedPath, StringComparison.OrdinalIgnoreCase)) ?? groups[0];
        }
        finally
        {
            _syncingGroups = false;
        }

        Hosts = filteredHosts
            .Select(host => new HostCardViewModel(host, this))
            .ToArray();
    }

    private IReadOnlyList<HostProfile> SortLocally(IReadOnlyList<HostProfile> hosts)
    {
        return hosts
            .OrderBy(host => host.IsPinned ? 0 : 1)
            .ThenByDescending(host => IsRecentSort ? host.LastConnectedUtc : null)
            .ThenBy(host => host.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(host => host.Id)
            .ToArray();
    }

    private IReadOnlyList<string> GetGroupPaths()
    {
        var groups = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var groupPath in _allHosts.Select(host => host.GroupPath).Where(path => path.Length > 0))
        {
            var segments = groupPath.Split('/');
            for (var index = 1; index <= segments.Length; index++)
            {
                groups.Add(string.Join('/', segments.Take(index)));
            }
        }

        return groups.Order(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private Task AfterEditorSavedAsync()
    {
        return ReloadAsync(showBusy: false, delayMilliseconds: 0);
    }

    private Task AfterImportAsync()
    {
        return ReloadAsync(showBusy: false, delayMilliseconds: 0);
    }

    private void OnEditorCleanupPending(SecretCleanupResult cleanup)
    {
        AddWarning(new LocalizedMessage(
            "HostSaveCleanupPending",
            (Func<string>)(() => SecretCleanupText.Describe(cleanup))));
    }

    private async Task RecoverAndReloadAsync(bool showBusy)
    {
        SecretCleanupResult cleanup;
        try
        {
            cleanup = await _service.RecoverSecretCleanupsAsync();
        }
        catch (Exception)
        {
            await ReloadAsync(showBusy, delayMilliseconds: 0);
            AddWarning(
                new LocalizedMessage("CredentialCleanupRecoveryError"));
            return;
        }

        await ReloadAsync(showBusy, delayMilliseconds: 0);
        if (cleanup.HasFailures)
        {
            AddWarning(new LocalizedMessage(
                "CredentialCleanupPending",
                (Func<string>)(() => SecretCleanupText.Describe(cleanup))));
        }
    }

    private void AddWarning(LocalizedMessage message)
    {
        _warnings.Add(message);
        NotifyErrorChanged();
    }

    private void CloseDeleteDialog()
    {
        IsDeleteDialogOpen = false;
        _pendingDelete = null;
        IsDeleteConflict = false;
        ActiveSessionCount = 0;
        SetDeleteError(null);
        _deleteTitle = null;
        OnPropertyChanged(nameof(DeleteTitle));
    }

    private string CreateCopyName(string originalName)
    {
        var baseName = Strings.Format("CopyHostName", originalName);
        var candidate = baseName;
        for (var index = 2;
             _allHosts.Any(host => string.Equals(host.Name, candidate, StringComparison.OrdinalIgnoreCase));
             index++)
        {
            candidate = $"{baseName} {index}";
        }

        return candidate;
    }

    internal void ReportOperationError(Exception exception)
    {
        SetError(exception is HostRevisionConflictException
            ? new LocalizedMessage("RevisionConflict")
            : new LocalizedMessage(
                "HostOperationError",
                exception.Message));
        if (exception is HostRevisionConflictException)
        {
            _ = ReloadAsync(showBusy: false, delayMilliseconds: 0);
        }
    }

    internal void ReportError(LocalizedMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        SetError(message);
    }

    internal async Task ReportDeletedHostAsync()
    {
        await ReloadAsync(showBusy: false, delayMilliseconds: 0).ConfigureAwait(true);
        SetError(new LocalizedMessage("HostDeleted"));
    }

    protected override void RefreshLocalizedProperties()
    {
        OnPropertyChanged(nameof(ErrorMessage));
        OnPropertyChanged(nameof(HasError));
        OnPropertyChanged(nameof(DeleteTitle));
        OnPropertyChanged(nameof(DeleteError));
        OnPropertyChanged(nameof(HasDeleteError));
        OnPropertyChanged(nameof(DeleteActionLabel));
        OnPropertyChanged(nameof(DeleteDescription));
        OnPropertyChanged(nameof(DeleteSessionSummary));
    }

    private void SetError(LocalizedMessage? message)
    {
        _errorMessage = message;
        _warnings.Clear();
        NotifyErrorChanged();
    }

    private void SetDeleteError(LocalizedMessage? message)
    {
        _deleteError = message;
        OnPropertyChanged(nameof(DeleteError));
        OnPropertyChanged(nameof(HasDeleteError));
    }

    private void NotifyErrorChanged()
    {
        OnPropertyChanged(nameof(ErrorMessage));
        OnPropertyChanged(nameof(HasError));
        OnPropertyChanged(nameof(ShowEmptyLibrary));
        OnPropertyChanged(nameof(ShowEmptyResults));
    }

    private static bool IsInGroup(HostProfile host, string groupPath)
    {
        return string.Equals(host.GroupPath, groupPath, StringComparison.OrdinalIgnoreCase) ||
               host.GroupPath.StartsWith(groupPath + "/", StringComparison.OrdinalIgnoreCase);
    }

    private static bool CanOpenHost(HostProfile host) =>
        host.Protocol is ConnectionProtocol.Ssh or ConnectionProtocol.Rdp;
}
