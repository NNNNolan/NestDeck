using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Remote.Core.Hosts;
using Remote.Services.Importing;
using Remote.Services.Hosts;
using Remote.UI.Models.Hosts;
using Remote.UI.Resources;
using Remote.UI.ViewModels.Imports;
using TKCode.Arc;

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
    private IReadOnlyList<string> _allGroups = Array.Empty<string>();
    private readonly HashSet<Guid> _selectedHostIds = [];
    private int _reloadVersion;
    private bool _initialized;
    private bool _syncingGroups;
    private bool _disposed;
    private LocalizedMessage? _errorMessage;
    private LocalizedMessage? _deleteTitle;
    private LocalizedMessage? _deleteError;
    private LocalizedMessage? _createGroupError;
    private LocalizedMessage? _deleteGroupError;
    private string? _pendingDeleteGroupPath;
    private IReadOnlyList<HostCardViewModel> _pendingBatchDelete =
        Array.Empty<HostCardViewModel>();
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
    private bool _isRecentSort = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNormalMode))]
    private bool _isSelectionMode;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowLoadingState))]
    [NotifyPropertyChangedFor(nameof(ShowEmptyLibrary))]
    [NotifyPropertyChangedFor(nameof(ShowEmptyResults))]
    private bool _isBusy;

    [ObservableProperty]
    private bool _isMutating;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasHosts))]
    [NotifyPropertyChangedFor(nameof(AllVisibleSelected))]
    [NotifyPropertyChangedFor(nameof(SelectAllLabel))]
    [NotifyPropertyChangedFor(nameof(SelectionSummary))]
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
    private IReadOnlyList<MenuEntry> _groupMenuItems = Array.Empty<MenuEntry>();

    [ObservableProperty]
    private IReadOnlyList<MenuEntry> _moveGroupMenuItems = Array.Empty<MenuEntry>();

    [ObservableProperty]
    private HostEditorViewModel? _editor;

    [ObservableProperty]
    private bool _isDeleteDialogOpen;

    [ObservableProperty]
    private bool _isCreateGroupDialogOpen;

    [ObservableProperty]
    private string _newGroupPath = string.Empty;

    [ObservableProperty]
    private bool _isDeleteGroupDialogOpen;

    [ObservableProperty]
    private bool _isBatchDeleteDialogOpen;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DeleteActionLabel))]
    private bool _isDeleteConflict;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DeleteDescription))]
    [NotifyPropertyChangedFor(nameof(DeleteSessionSummary))]
    private int _activeSessionCount;

    [ObservableProperty]
    private int _batchActiveSessionCount;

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

    public string? CreateGroupError => _createGroupError?.Text;

    public string? DeleteGroupError => _deleteGroupError?.Text;

    public bool HasSearch => !string.IsNullOrWhiteSpace(SearchText);

    public bool HasError => !string.IsNullOrWhiteSpace(ErrorMessage);

    public bool HasDeleteError => !string.IsNullOrWhiteSpace(DeleteError);

    public bool HasDeleteGroupError => !string.IsNullOrWhiteSpace(DeleteGroupError);

    public string DeleteActionLabel => Strings.Get(IsDeleteConflict ? "DeleteLatest" : "Delete");

    public string DeleteDescription => ActiveSessionCount == 0
        ? Strings.Get("DeleteHostDescription")
        : Strings.Get("DeleteHostSessionsImpact");

    public string DeleteSessionSummary => ActiveSessionCount == 0
        ? Strings.Get("DeleteNoActiveSessions")
        : Strings.Format("DeleteActiveSessions", ActiveSessionCount);

    public bool IsNormalMode => !IsSelectionMode;

    public bool HasHosts => Hosts.Count > 0;

    public bool HasSelection => _selectedHostIds.Count > 0;

    public int SelectionCount => _selectedHostIds.Count;

    public bool CanModifySelection => IsSelectionMode && HasSelection && !IsMutating;

    public bool CanChangeSelection => IsSelectionMode && !IsMutating;

    public bool CanSelectVisible => IsSelectionMode && Hosts.Count > 0 && !IsMutating;

    public bool AllVisibleSelected =>
        Hosts.Count > 0 && Hosts.All(card => card.IsSelected);

    public string SelectionSummary => Strings.Format("SelectedHostCount", SelectionCount);

    public string SelectAllLabel => Strings.Get(
        AllVisibleSelected ? "ClearSelection" : "SelectAllHosts");

    public string DeleteGroupTitle => _pendingDeleteGroupPath is null
        ? string.Empty
        : Strings.Format("DeleteGroupTitle", _pendingDeleteGroupPath);

    public string DeleteGroupDescription => Strings.Get("DeleteGroupDescription");

    public string DeleteSelectedHostsTitle => Strings.Format(
        "DeleteSelectedHostsTitle",
        _pendingBatchDelete.Count);

    public string BatchDeleteDescription => BatchActiveSessionCount == 0
        ? Strings.Get("DeleteSelectedHostsDescription")
        : Strings.Get("DeleteSelectedHostsSessionsImpact");

    public string BatchDeleteSessionSummary => BatchActiveSessionCount == 0
        ? Strings.Get("DeleteNoActiveSessions")
        : Strings.Format("DeleteActiveSessions", BatchActiveSessionCount);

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
    private void ToggleSelectionMode()
    {
        if (IsMutating)
        {
            return;
        }

        if (IsSelectionMode)
        {
            ExitSelectionMode();
            return;
        }

        SetError(null);
        IsSelectionMode = true;
        NotifySelectionStateChanged();
        foreach (var card in Hosts)
        {
            card.NotifySelectionModeChanged();
        }
    }

    [RelayCommand]
    private void ToggleSelectAllVisible()
    {
        if (!CanSelectVisible)
        {
            return;
        }

        var select = !AllVisibleSelected;
        if (select)
        {
            _selectedHostIds.UnionWith(Hosts.Select(card => card.Profile.Id));
        }
        else
        {
            _selectedHostIds.ExceptWith(Hosts.Select(card => card.Profile.Id));
        }

        foreach (var card in Hosts)
        {
            card.NotifyIsSelectedChanged();
        }

        NotifySelectionStateChanged();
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
    private void OpenCreateGroup()
    {
        if (IsMutating)
        {
            return;
        }

        NewGroupPath = string.Empty;
        SetCreateGroupError(null);
        IsCreateGroupDialogOpen = true;
    }

    [RelayCommand]
    private void CancelCreateGroup()
    {
        if (IsMutating)
        {
            return;
        }

        IsCreateGroupDialogOpen = false;
        NewGroupPath = string.Empty;
        SetCreateGroupError(null);
    }

    [RelayCommand]
    private async Task ConfirmCreateGroupAsync()
    {
        if (IsMutating)
        {
            return;
        }

        string groupPath;
        try
        {
            groupPath = HostProfileRules.NormalizeGroupPath(NewGroupPath);
            if (groupPath.Length == 0)
            {
                SetCreateGroupError(new LocalizedMessage("GroupPathInvalid"));
                return;
            }
        }
        catch (HostValidationException)
        {
            SetCreateGroupError(new LocalizedMessage("GroupPathInvalid"));
            return;
        }

        IsMutating = true;
        SetCreateGroupError(null);
        try
        {
            await _service.CreateGroupAsync(groupPath);
            IsCreateGroupDialogOpen = false;
            NewGroupPath = string.Empty;
            await ReloadAsync(showBusy: false, delayMilliseconds: 0);
        }
        catch (Exception)
        {
            SetCreateGroupError(new LocalizedMessage("GroupCreateFailed"));
        }
        finally
        {
            IsMutating = false;
        }
    }

    [RelayCommand]
    private void OpenDeleteGroup(string groupPath)
    {
        if (IsMutating || string.IsNullOrWhiteSpace(groupPath))
        {
            return;
        }

        _pendingDeleteGroupPath = groupPath;
        SetDeleteGroupError(null);
        OnPropertyChanged(nameof(DeleteGroupTitle));
        IsDeleteGroupDialogOpen = true;
    }

    [RelayCommand]
    private void CancelDeleteGroup()
    {
        if (IsMutating)
        {
            return;
        }

        CloseDeleteGroupDialog();
    }

    [RelayCommand]
    private async Task ConfirmDeleteGroupAsync()
    {
        if (IsMutating || _pendingDeleteGroupPath is null)
        {
            return;
        }

        var groupPath = _pendingDeleteGroupPath;
        IsMutating = true;
        SetDeleteGroupError(null);
        try
        {
            await _service.DeleteGroupAsync(groupPath);
            CloseDeleteGroupDialog();
            await ReloadAsync(showBusy: false, delayMilliseconds: 0);
        }
        catch (Exception)
        {
            SetDeleteGroupError(new LocalizedMessage("GroupDeleteFailed"));
        }
        finally
        {
            IsMutating = false;
        }
    }

    [RelayCommand]
    private void RequestBatchDelete()
    {
        if (!CanModifySelection)
        {
            return;
        }

        _pendingBatchDelete = SelectedCards();
        BatchActiveSessionCount = _pendingBatchDelete.Sum(
            card => _countHostSessions(card.Profile.Id));
        OnPropertyChanged(nameof(DeleteSelectedHostsTitle));
        OnPropertyChanged(nameof(BatchDeleteDescription));
        OnPropertyChanged(nameof(BatchDeleteSessionSummary));
        IsBatchDeleteDialogOpen = true;
    }

    [RelayCommand]
    private void CancelBatchDelete()
    {
        if (IsMutating)
        {
            return;
        }

        CloseBatchDeleteDialog();
    }

    [RelayCommand]
    private async Task ConfirmBatchDeleteAsync()
    {
        if (IsMutating || _pendingBatchDelete.Count == 0)
        {
            return;
        }

        var targets = _pendingBatchDelete.ToArray();
        var failedIds = new HashSet<Guid>();
        var cleanup = new List<SecretCleanupResult>();
        var deleted = 0;
        var conflicts = 0;
        var failed = 0;

        IsMutating = true;
        SetError(null);
        try
        {
            foreach (var card in targets)
            {
                var host = card.Profile;
                var activeSessions = _countHostSessions(host.Id);
                if (activeSessions > 0)
                {
                    try
                    {
                        await _closeHostSessions(host.Id);
                    }
                    catch (Exception)
                    {
                        failedIds.Add(host.Id);
                        failed++;
                        continue;
                    }

                    if (_countHostSessions(host.Id) > 0)
                    {
                        failedIds.Add(host.Id);
                        failed++;
                        continue;
                    }
                }

                try
                {
                    await _service.DeleteAsync(host.Id, host.Revision);
                    deleted++;
                }
                catch (HostRevisionConflictException)
                {
                    failedIds.Add(host.Id);
                    conflicts++;
                }
                catch (HostNotFoundException)
                {
                    deleted++;
                }
                catch (HostSecretCleanupPendingException exception)
                {
                    deleted++;
                    cleanup.Add(exception.Cleanup);
                }
                catch (Exception)
                {
                    failedIds.Add(host.Id);
                    failed++;
                }
            }

            CloseBatchDeleteDialog();
            _selectedHostIds.IntersectWith(failedIds);
            foreach (var card in Hosts)
            {
                card.NotifyIsSelectedChanged();
            }

            await ReloadAsync(showBusy: false, delayMilliseconds: 0);

            if (failedIds.Count == 0)
            {
                ExitSelectionMode();
            }
            else if (conflicts > 0 && failed == 0)
            {
                SetError(new LocalizedMessage(
                    "DeleteSelectedConflict",
                    deleted,
                    conflicts));
            }
            else
            {
                SetError(new LocalizedMessage(
                    "DeleteSelectedPartial",
                    deleted,
                    conflicts,
                    failed));
            }

            foreach (var result in cleanup)
            {
                AddWarning(new LocalizedMessage(
                    "HostDeleteCleanupPending",
                    (Func<string>)(() => SecretCleanupText.Describe(result))));
            }
        }
        finally
        {
            IsMutating = false;
            NotifySelectionStateChanged();
        }
    }

    [RelayCommand]
    private async Task MoveSelectedToGroupAsync(string? groupPath)
    {
        if (!CanModifySelection)
        {
            return;
        }

        var selected = SelectedCards();
        IsMutating = true;
        SetError(null);
        try
        {
            await _service.MoveHostsToGroupAsync(
                selected
                    .Select(card => new HostRevision(
                        card.Profile.Id,
                        card.Profile.Revision))
                    .ToArray(),
                groupPath);
            ExitSelectionMode();
            await ReloadAsync(showBusy: false, delayMilliseconds: 0);
        }
        catch (HostRevisionConflictException)
        {
            await ReloadAsync(showBusy: false, delayMilliseconds: 0);
            SetError(new LocalizedMessage("RevisionConflict"));
        }
        catch (HostNotFoundException)
        {
            await ReloadAsync(showBusy: false, delayMilliseconds: 0);
            SetError(new LocalizedMessage("HostDeleted"));
        }
        catch (HostValidationException exception) when (IsMissingGroup(exception))
        {
            await ReloadAsync(showBusy: false, delayMilliseconds: 0);
            SetError(new LocalizedMessage("GroupNotFound"));
        }
        catch (HostValidationException)
        {
            SetError(new LocalizedMessage("GroupPathInvalid"));
        }
        catch (Exception)
        {
            SetError(new LocalizedMessage("MoveHostsError"));
        }
        finally
        {
            IsMutating = false;
            NotifySelectionStateChanged();
        }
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

    internal bool IsHostSelected(Guid hostId)
    {
        return _selectedHostIds.Contains(hostId);
    }

    internal void SetCardSelection(HostCardViewModel card, bool isSelected)
    {
        if (CanChangeSelection)
        {
            if (isSelected)
            {
                _selectedHostIds.Add(card.Profile.Id);
            }
            else
            {
                _selectedHostIds.Remove(card.Profile.Id);
            }

            NotifySelectionStateChanged();
        }

        card.NotifyIsSelectedChanged();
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

    partial void OnIsMutatingChanged(bool value)
    {
        NotifySelectionStateChanged();
        foreach (var card in Hosts)
        {
            card.NotifySelectionModeChanged();
        }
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
            var allGroups = await _service.ListGroupsAsync(token);
            var requestedGroupPath = SelectedGroup?.Path ?? string.Empty;
            var selectedGroupPath =
                requestedGroupPath.Length == 0 ||
                allGroups.Any(path => string.Equals(
                    path,
                    requestedGroupPath,
                    StringComparison.OrdinalIgnoreCase))
                    ? requestedGroupPath
                    : string.Empty;
            var filteredHosts = HasSearch || selectedGroupPath.Length > 0
                ? await _service.ListAsync(
                    new HostLibraryQuery
                    {
                        SearchText = SearchText,
                        GroupPath = selectedGroupPath,
                        SortBy = IsRecentSort ? HostSortField.LastConnected : HostSortField.Name,
                        Descending = IsRecentSort
                    },
                    token)
                : SortLocally(allHosts);

            if (token.IsCancellationRequested || version != _reloadVersion)
            {
                return;
            }

            await Dispatcher.UIThread.InvokeAsync(() =>
                Apply(allHosts, allGroups, filteredHosts, selectedGroupPath));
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
        IReadOnlyList<string> allGroups,
        IReadOnlyList<HostProfile> filteredHosts,
        string selectedGroupPath)
    {
        _allHosts = allHosts;
        _allGroups = allGroups;
        SetError(null);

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
                string.Equals(group.Path, selectedGroupPath, StringComparison.OrdinalIgnoreCase)) ?? groups[0];
        }
        finally
        {
            _syncingGroups = false;
        }

        var visibleIds = filteredHosts.Select(host => host.Id).ToHashSet();
        _selectedHostIds.IntersectWith(visibleIds);

        var cards = filteredHosts
            .Select(host => new HostCardViewModel(host, this))
            .ToArray();
        Hosts = cards;
        RebuildGroupMenus();
        NotifySelectionStateChanged();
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
        return _allGroups
            .Where(path => path.Length > 0)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private void RebuildGroupMenus()
    {
        var groups = GetGroupPaths();
        var management = new List<MenuEntry>
        {
            new()
            {
                Header = Strings.Get("CreateGroup"),
                Icon = ArcIcons.Folder,
                Command = OpenCreateGroupCommand
            }
        };
        management.AddRange(groups.Select(groupPath => new MenuEntry
        {
            Header = Strings.Format("DeleteGroupNamed", groupPath),
            Icon = ArcIcons.Trash2,
            Command = OpenDeleteGroupCommand,
            CommandParameter = groupPath,
            IsDestructive = true
        }));

        GroupMenuItems = management.ToArray();
        MoveGroupMenuItems = new[]
        {
            new MenuEntry
            {
                Header = Strings.Get("GroupNone"),
                Icon = ArcIcons.Folder,
                Command = MoveSelectedToGroupCommand,
                CommandParameter = string.Empty
            }
        }.Concat(groups.Select(groupPath => new MenuEntry
        {
            Header = groupPath,
            Icon = ArcIcons.Folder,
            Command = MoveSelectedToGroupCommand,
            CommandParameter = groupPath
        })).ToArray();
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

    private void CloseDeleteGroupDialog()
    {
        IsDeleteGroupDialogOpen = false;
        _pendingDeleteGroupPath = null;
        SetDeleteGroupError(null);
        OnPropertyChanged(nameof(DeleteGroupTitle));
    }

    private void CloseBatchDeleteDialog()
    {
        IsBatchDeleteDialogOpen = false;
        _pendingBatchDelete = Array.Empty<HostCardViewModel>();
        BatchActiveSessionCount = 0;
        OnPropertyChanged(nameof(DeleteSelectedHostsTitle));
        OnPropertyChanged(nameof(BatchDeleteDescription));
        OnPropertyChanged(nameof(BatchDeleteSessionSummary));
    }

    private void ExitSelectionMode()
    {
        _selectedHostIds.Clear();
        IsSelectionMode = false;
        foreach (var card in Hosts)
        {
            card.NotifySelectionModeChanged();
            card.NotifyIsSelectedChanged();
        }

        NotifySelectionStateChanged();
    }

    private IReadOnlyList<HostCardViewModel> SelectedCards()
    {
        return Hosts.Where(card => card.IsSelected).ToArray();
    }

    private void NotifySelectionStateChanged()
    {
        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(SelectionCount));
        OnPropertyChanged(nameof(CanModifySelection));
        OnPropertyChanged(nameof(CanChangeSelection));
        OnPropertyChanged(nameof(CanSelectVisible));
        OnPropertyChanged(nameof(AllVisibleSelected));
        OnPropertyChanged(nameof(SelectionSummary));
        OnPropertyChanged(nameof(SelectAllLabel));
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
        OnPropertyChanged(nameof(CreateGroupError));
        OnPropertyChanged(nameof(DeleteGroupError));
        OnPropertyChanged(nameof(HasDeleteGroupError));
        OnPropertyChanged(nameof(DeleteGroupTitle));
        OnPropertyChanged(nameof(DeleteGroupDescription));
        OnPropertyChanged(nameof(DeleteSelectedHostsTitle));
        OnPropertyChanged(nameof(BatchDeleteDescription));
        OnPropertyChanged(nameof(BatchDeleteSessionSummary));
        RebuildGroupMenus();
        NotifySelectionStateChanged();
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

    private void SetCreateGroupError(LocalizedMessage? message)
    {
        _createGroupError = message;
        OnPropertyChanged(nameof(CreateGroupError));
    }

    private void SetDeleteGroupError(LocalizedMessage? message)
    {
        _deleteGroupError = message;
        OnPropertyChanged(nameof(DeleteGroupError));
        OnPropertyChanged(nameof(HasDeleteGroupError));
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

    private static bool IsMissingGroup(HostValidationException exception)
    {
        return exception.Errors.Any(error =>
            error.Field == "groupPath" &&
            error.Code == "not-found");
    }

    private static bool CanOpenHost(HostProfile host) =>
        host.Protocol is ConnectionProtocol.Ssh or ConnectionProtocol.Rdp;
}
