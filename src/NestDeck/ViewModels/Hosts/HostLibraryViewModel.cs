using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NestDeck.Core.Hosts;
using NestDeck.Services.Importing;
using NestDeck.Services.Hosts;
using NestDeck.Models.Hosts;
using NestDeck.Resources;
using NestDeck.ViewModels.Imports;
using NestDeck.ViewModels.Sessions;
using TKCode.Arc;

namespace NestDeck.ViewModels.Hosts;

public sealed partial class HostLibraryViewModel : LocalizedObservableObject, IDisposable
{
    private const int CompactTagCount = 5;
    private static readonly ConnectionProtocol?[] ProtocolOrder =
    [
        null, ConnectionProtocol.Local, ConnectionProtocol.Ssh, ConnectionProtocol.Rdp,
        ConnectionProtocol.Telnet, ConnectionProtocol.Serial, ConnectionProtocol.Vnc
    ];
    private readonly HostLibraryService _service;
    private readonly Func<HostProfile, Task>? _connect;
    private readonly Func<Guid, int> _countHostSessions;
    private readonly Func<HostProfile, SessionTabViewModel?>? _findConnectedSession;
    private readonly Func<Guid, Task> _closeHostSessions;
    private readonly Func<Task>? _hostsReloaded;
    private readonly object _reloadLock = new();
    private CancellationTokenSource? _reloadCancellation;
    private TaskCompletionSource? _reloadsDrained;
    private int _activeReloads;
    private IReadOnlyList<HostProfile> _allHosts = Array.Empty<HostProfile>();
    private IReadOnlyList<HostProfile> _recentHosts = [];
    private Dictionary<Guid, HostCardViewModel> _cards = [];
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
    private LocalizedMessage? _renameGroupError;
    private LocalizedMessage? _deleteGroupError;
    private string? _pendingRenameGroupPath;
    private string? _pendingDeleteGroupPath;
    private IReadOnlyList<HostCardViewModel> _pendingBatchDelete =
        Array.Empty<HostCardViewModel>();
    private readonly List<LocalizedMessage> _warnings = [];

    public HostLibraryViewModel(
        HostLibraryService service,
        Func<HostProfile, Task>? connect = null,
        Func<Guid, int>? countHostSessions = null,
        Func<Guid, Task>? closeHostSessions = null,
        HostImportService? importService = null,
        Func<HostProfile, SessionTabViewModel?>? findConnectedSession = null,
        Func<Task>? hostsReloaded = null)
    {
        _service = service;
        _connect = connect;
        _findConnectedSession = findConnectedSession;
        _hostsReloaded = hostsReloaded;
        _countHostSessions = countHostSessions ?? (static _ => 0);
        _closeHostSessions = closeHostSessions ?? (static _ => Task.CompletedTask);
        Importer = importService is null
            ? null
            : new HostImportViewModel(importService, () => ReloadAsync());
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
    private bool _isSidebarOpen = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsTableView))]
    [NotifyPropertyChangedFor(nameof(TableHosts))]
    private int _viewIndex;

    internal static IEnumerable<ConnectionProtocol> FilterProtocols => ProtocolOrder.OfType<ConnectionProtocol>();

    [ObservableProperty]
    private int _protocolIndex;

    [ObservableProperty]
    private HostCardViewModel? _inspectedHost;

    partial void OnInspectedHostChanged(HostCardViewModel? oldValue, HostCardViewModel? newValue)
    {
        oldValue?.NotifyInspectedChanged();
        newValue?.NotifyInspectedChanged();
    }

    public IReadOnlyList<HostCardViewModel> QuickHosts => _recentHosts.Take(3).Select(host => _cards[host.Id]).ToArray();

    public string ConnectionSummary => Strings.Format("HostConnectionSummary",
        Hosts.Count(card => card.IsConnected), PinnedHosts.Count);

    [RelayCommand]
    private void ClearFilters() => SelectProtocol(null);

    internal void SelectProtocol(ConnectionProtocol? protocol) =>
        SelectScope(Scopes.Count > 0 ? Scopes[0] : null, protocol);

    public bool IsTableView => ViewIndex == 1;

    public IReadOnlyList<HostCardViewModel>? TableHosts => IsTableView ? Hosts : null;

    public string HostCount => Hosts.Count == 1 ? Strings.Get("HostCountOne") : Strings.Format("HostCount", Hosts.Count);

    public bool HasBothSections => PinnedHosts.Count > 0 && OtherHosts.Count > 0;

    public IReadOnlyList<HostCardViewModel> PinnedHosts { get; private set; } = [];

    public IReadOnlyList<HostCardViewModel> OtherHosts { get; private set; } = [];

    public IReadOnlyList<HostGroupFilter> Scopes { get; private set; } = [];

    public IReadOnlyList<HostGroupFilter> GroupRoots { get; private set; } = [];

    public IReadOnlyList<HostGroupFilter> Tags { get; private set; } = [];

    public bool HasMoreTags => Tags.Count > CompactTagCount;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VisibleTags))]
    private bool _areTagsExpanded;

    public IReadOnlyList<HostGroupFilter> VisibleTags
    {
        get
        {
            if (AreTagsExpanded || !HasMoreTags)
            {
                return Tags;
            }

            var visible = Tags.Take(CompactTagCount).ToArray();
            if (SelectedGroup is { Scope: HostScope.Tag } tag && !visible.Contains(tag))
            {
                visible[^1] = tag;
            }

            return visible;
        }
    }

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
    [NotifyPropertyChangedFor(nameof(HostCount))]
    [NotifyPropertyChangedFor(nameof(TableHosts))]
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
    private bool _isRenameGroupDialogOpen;

    [ObservableProperty]
    private string _renameGroupName = string.Empty;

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

    public string? RenameGroupError => _renameGroupError?.Text;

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
        !IsFiltered;

    public bool ShowEmptyResults =>
        !IsBusy &&
        !HasError &&
        Hosts.Count == 0 &&
        IsFiltered;

    private bool IsFiltered => HasSearch || ProtocolIndex > 0 ||
        SelectedGroup is { Scope: not HostScope.All };

    public bool IsNameSort => !IsRecentSort;

    internal bool CanConnect => _connect is not null;

    internal SessionTabViewModel? FindConnectedSession(HostProfile host) => _findConnectedSession?.Invoke(host);

    internal HostProfile? FindHost(Guid id) => _cards.GetValueOrDefault(id)?.Profile;

    internal async Task<HostProfile> AddSshTunnelAsync(
        HostProfile host,
        SshTunnel tunnel,
        CancellationToken cancellationToken)
    {
        var saved = await Task.Run(() => _service.AddSshTunnelAsync(host, tunnel, cancellationToken), cancellationToken);
        await ReloadAsync();
        return saved;
    }

    internal void NotifySessionChanged(Guid hostId)
    {
        _cards.GetValueOrDefault(hostId)?.NotifySessionChanged();
        OnPropertyChanged(nameof(ConnectionSummary));
    }

    [RelayCommand]
    private void ToggleSidebar() => IsSidebarOpen = !IsSidebarOpen;

    [RelayCommand]
    private void ToggleTags() => AreTagsExpanded = !AreTagsExpanded;

    internal void SelectScope(HostGroupFilter? scope, ConnectionProtocol? protocol = null)
    {
        var index = Array.IndexOf(ProtocolOrder, protocol);
        ArgumentOutOfRangeException.ThrowIfNegative(index, nameof(protocol));
        _syncingGroups = true;
        try
        {
            SearchText = string.Empty;
            ProtocolIndex = index;
            SelectedGroup = scope;
        }
        finally
        {
            _syncingGroups = false;
        }

        ApplyFilters();
    }

    internal void ShowInGroup(HostProfile host) => SelectGroupPath(host.GroupPath);

    internal async Task ReorderGroupAsync(HostGroupFilter source, HostGroupFilter target, bool after)
    {
        if (IsMutating || IsBusy || _disposed || source == target ||
            source.Scope != HostScope.Group || target.Scope != HostScope.Group)
        {
            return;
        }

        var parent = HostProfileRules.ParentGroup(source.Path);
        var siblings = parent.Length == 0 ? GroupRoots : Groups.FirstOrDefault(group =>
            group.Path.Equals(parent, StringComparison.OrdinalIgnoreCase))?.Children;
        if (siblings is null || !siblings.Contains(source) || !siblings.Contains(target))
        {
            return;
        }

        var ordered = siblings.ToList();
        ordered.Remove(source);
        ordered.Insert(ordered.IndexOf(target) + (after ? 1 : 0), source);
        if (ordered.SequenceEqual(siblings))
        {
            return;
        }

        IsMutating = true;
        try
        {
            await _service.SetGroupOrderAsync(ordered.Select(group => group.Path).ToArray());
            await RefreshGroupsAsync();
        }
        catch (Exception)
        {
            SetError(new LocalizedMessage("GroupOrderFailed"));
        }
        finally
        {
            IsMutating = false;
        }
    }

    private async Task RefreshGroupsAsync()
    {
        var paths = await _service.ListGroupsAsync();
        if (!_disposed)
        {
            ApplyGroups(_allHosts, paths);
            RebuildMoveGroupMenu();
        }
    }

    private void SelectGroupPath(string path)
    {
        var selected = Groups.FirstOrDefault(group => group.Path.Equals(path, StringComparison.OrdinalIgnoreCase));
        if (selected is null)
        {
            if (!HasError)
            {
                SetError(new LocalizedMessage("GroupNotFound"));
            }

            return;
        }

        SelectScope(selected);
        IsSidebarOpen = true;
    }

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

    internal int DefaultProtocolIndex { get; set; }

    [RelayCommand]
    private void NewHost()
    {
        if (IsMutating)
        {
            return;
        }

        Editor = new HostEditorViewModel(
            _service,
            _allGroups,
            null,
            () => ReloadAsync(),
            OnEditorCleanupPending,
            SelectedGroup?.Path ?? string.Empty,
            availableHosts: _allHosts)
        {
            ProtocolIndex = DefaultProtocolIndex,
        };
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
            await RefreshGroupsAsync();
            IsCreateGroupDialogOpen = false;
            NewGroupPath = string.Empty;
            SelectGroupPath(groupPath);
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
    private void OpenRenameGroup(string groupPath)
    {
        if (IsMutating || string.IsNullOrWhiteSpace(groupPath))
        {
            return;
        }

        _pendingRenameGroupPath = groupPath;
        RenameGroupName = groupPath[(groupPath.LastIndexOf('/') + 1)..];
        SetRenameGroupError(null);
        IsRenameGroupDialogOpen = true;
    }

    [RelayCommand]
    private void CancelRenameGroup()
    {
        if (IsMutating)
        {
            return;
        }

        CloseRenameGroupDialog();
    }

    [RelayCommand]
    private async Task ConfirmRenameGroupAsync()
    {
        if (IsMutating || _pendingRenameGroupPath is null)
        {
            return;
        }

        string groupName;
        try
        {
            groupName = HostProfileRules.NormalizeGroupName(RenameGroupName);
        }
        catch (HostValidationException)
        {
            SetRenameGroupError(new LocalizedMessage("GroupNameInvalid"));
            return;
        }

        var groupPath = _pendingRenameGroupPath;
        var parent = HostProfileRules.ParentGroup(groupPath);
        var targetPath = parent.Length == 0 ? groupName : $"{parent}/{groupName}";
        var selectedPath = SelectedGroup is { Scope: HostScope.Group } selected
            ? selected.Path
            : null;

        IsMutating = true;
        SetRenameGroupError(null);
        try
        {
            await _service.RenameGroupAsync(groupPath, groupName);
            CloseRenameGroupDialog();
            await ReloadAsync();
            if (selectedPath is not null &&
                (selectedPath.Equals(groupPath, StringComparison.OrdinalIgnoreCase) ||
                 selectedPath.StartsWith(groupPath + "/", StringComparison.OrdinalIgnoreCase)))
            {
                SelectGroupPath(targetPath + selectedPath[groupPath.Length..]);
            }
        }
        catch (HostValidationException exception) when (IsExistingGroup(exception))
        {
            SetRenameGroupError(new LocalizedMessage("GroupNameExists"));
        }
        catch (HostValidationException exception) when (IsMissingGroup(exception))
        {
            CloseRenameGroupDialog();
            await ReloadAsync();
            SetError(new LocalizedMessage("GroupNotFound"));
        }
        catch (Exception)
        {
            SetRenameGroupError(new LocalizedMessage("GroupRenameFailed"));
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
            await ReloadAsync();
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

            await ReloadAsync();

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
            await ReloadAsync();
        }
        catch (HostRevisionConflictException)
        {
            await ReloadAsync();
            SetError(new LocalizedMessage("RevisionConflict"));
        }
        catch (HostNotFoundException)
        {
            await ReloadAsync();
            SetError(new LocalizedMessage("HostDeleted"));
        }
        catch (HostValidationException exception) when (IsMissingGroup(exception))
        {
            await ReloadAsync();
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
            await ReloadAsync();
        }
        catch (HostRevisionConflictException)
        {
            try
            {
                var latest = await _service.GetAsync(host.Id);
                if (latest is null)
                {
                    CloseDeleteDialog();
                    await ReloadAsync();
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

            await ReloadAsync();
        }
        catch (HostNotFoundException)
        {
            CloseDeleteDialog();
            await ReloadAsync();
            SetError(new LocalizedMessage("HostDeleted"));
        }
        catch (HostSecretCleanupPendingException exception)
        {
            CloseDeleteDialog();
            await ReloadAsync();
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
            _allGroups,
            card.Profile,
            () => ReloadAsync(),
            OnEditorCleanupPending,
            availableHosts: _allHosts);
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
            if (_disposed)
            {
                return;
            }

            if (latest is null)
            {
                await ReloadAsync();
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
            await ReloadAsync();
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
            await ReloadAsync();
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

    partial void OnSearchTextChanged(string value) => ApplyFilters();

    partial void OnProtocolIndexChanged(int value) => ApplyFilters();

    partial void OnSelectedGroupChanged(HostGroupFilter? oldValue, HostGroupFilter? newValue)
    {
        if (!AreTagsExpanded && HasMoreTags && (oldValue?.IsTag == true || newValue?.IsTag == true))
        {
            OnPropertyChanged(nameof(VisibleTags));
        }

        ApplyFilters();
    }

    partial void OnIsRecentSortChanged(bool value)
    {
        OnPropertyChanged(nameof(IsNameSort));
        ApplyFilters();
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
        if (!TryBeginDispose(out _))
        {
            return;
        }

        Importer?.Dispose();
    }

    public async Task DisposeAsync()
    {
        if (!TryBeginDispose(out var reloadsDrained))
        {
            return;
        }

        if (Importer is not null)
        {
            await Importer.DisposeAsync();
        }

        if (reloadsDrained is not null)
        {
            await reloadsDrained;
        }
    }

    private bool TryBeginDispose(out Task? reloadsDrained)
    {
        lock (_reloadLock)
        {
            if (_disposed)
            {
                reloadsDrained = null;
                return false;
            }

            _disposed = true;
            _reloadCancellation?.Cancel();
            reloadsDrained = _activeReloads == 0
                ? null
                : (_reloadsDrained ??= new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously)).Task;
            return true;
        }
    }

    private async Task ReloadAsync(bool showBusy = false)
    {
        CancellationTokenSource cancellation;
        int version;
        lock (_reloadLock)
        {
            if (_disposed)
            {
                return;
            }

            _reloadCancellation?.Cancel();
            cancellation = new CancellationTokenSource();
            _reloadCancellation = cancellation;
            _activeReloads++;
            version = Interlocked.Increment(ref _reloadVersion);
        }

        var token = cancellation.Token;
        if (showBusy)
        {
            IsBusy = true;
        }

        try
        {
            var (allHosts, recentHosts, allGroups) = await Task.Run(async () =>
            {
                var hosts = await _service.ListAsync(cancellationToken: token);
                var recent = HostLibraryService.Filter(hosts, new HostLibraryQuery
                {
                    SortBy = HostSortField.LastConnected,
                    Descending = true
                });
                return (hosts, recent, await _service.ListGroupsAsync(token));
            }, token);
            await Dispatcher.UIThread.InvokeAsync(async () =>
            {
                if (!token.IsCancellationRequested && version == _reloadVersion)
                {
                    _recentHosts = recentHosts;
                    Apply(allHosts, allGroups);
                    if (_hostsReloaded is not null)
                    {
                        await _hostsReloaded();
                    }
                }
            });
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
            try
            {
                if (version == _reloadVersion && !_disposed)
                {
                    await Dispatcher.UIThread.InvokeAsync(() => IsBusy = false);
                }
            }
            finally
            {
                CompleteReload(cancellation);
            }
        }
    }

    private void CompleteReload(CancellationTokenSource cancellation)
    {
        TaskCompletionSource? drained = null;
        lock (_reloadLock)
        {
            if (ReferenceEquals(_reloadCancellation, cancellation))
            {
                _reloadCancellation = null;
            }

            cancellation.Dispose();
            _activeReloads--;
            if (_activeReloads == 0 && _reloadsDrained is not null)
            {
                drained = _reloadsDrained;
                _reloadsDrained = null;
            }
        }

        drained?.TrySetResult();
    }

    private void Apply(IReadOnlyList<HostProfile> allHosts, IReadOnlyList<string> allGroups)
    {
        _allHosts = allHosts;
        _cards = allHosts.ToDictionary(host => host.Id, host => new HostCardViewModel(host, this));
        OnPropertyChanged(nameof(QuickHosts));
        SetError(null);
        Scopes =
        [
            new(HostScope.All, allHosts.Count),
            new(HostScope.Pinned, allHosts.Count(host => host.IsPinned)),
            new(HostScope.Recent, allHosts.Count(host => host.LastConnectedUtc.HasValue))
        ];
        Tags = allHosts.SelectMany(host => host.Tags)
            .GroupBy(tag => tag, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(group => group.Count()).ThenBy(group => group.Key, StringComparer.OrdinalIgnoreCase)
            .Select((group, index) => new HostGroupFilter(HostScope.Tag, group.Count(), group.Key, index)).ToArray();
        ApplyGroups(allHosts, allGroups);
        RebuildMoveGroupMenu();
    }

    private void ApplyGroups(IReadOnlyList<HostProfile> allHosts, IReadOnlyList<string> allGroups)
    {
        var previous = SelectedGroup;
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var host in allHosts)
        {
            for (var path = host.GroupPath; path.Length > 0; path = HostProfileRules.ParentGroup(path))
            {
                counts[path] = counts.GetValueOrDefault(path) + 1;
            }
        }

        var folders = allGroups.ToDictionary(path => path, path =>
            new HostGroupFilter(HostScope.Group, counts.GetValueOrDefault(path), path),
            StringComparer.OrdinalIgnoreCase);
        var roots = new List<HostGroupFilter>();
        foreach (var folder in folders.Values)
        {
            var parent = HostProfileRules.ParentGroup(folder.Path);
            var siblings = parent.Length == 0 ? roots : folders[parent].Children;
            siblings.Add(folder);
        }

        static IEnumerable<HostGroupFilter> Flatten(IEnumerable<HostGroupFilter> groups) =>
            groups.SelectMany(group => Flatten(group.Children).Prepend(group));

        _syncingGroups = true;
        try
        {
            Groups = [Scopes[0], .. Flatten(roots)];
            _allGroups = Groups.Skip(1).Select(group => group.Path).ToArray();
            GroupRoots = roots;
            OnPropertyChanged(nameof(Scopes));
            OnPropertyChanged(nameof(GroupRoots));
            OnPropertyChanged(nameof(Tags));
            OnPropertyChanged(nameof(HasMoreTags));
            SelectedGroup = Scopes.Concat(folders.Values).Concat(Tags).FirstOrDefault(group =>
                group.Scope == previous?.Scope && group.Value.Equals(previous.Value, StringComparison.OrdinalIgnoreCase)) ?? Scopes[0];
            OnPropertyChanged(nameof(VisibleTags));
        }
        finally
        {
            _syncingGroups = false;
        }

        ApplyFilters();
    }

    private void ApplyFilters()
    {
        if (_syncingGroups || _disposed || !_initialized)
        {
            return;
        }

        var filtered = HostLibraryService.FilterInSourceOrder(IsRecentSort ? _recentHosts : _allHosts, new HostLibraryQuery
        {
            SearchText = SearchText,
            GroupPath = SelectedGroup?.Path,
            Tag = SelectedGroup?.Scope == HostScope.Tag ? SelectedGroup.Value : null,
            PinnedOnly = SelectedGroup?.Scope == HostScope.Pinned,
            RecentlyConnectedOnly = SelectedGroup?.Scope == HostScope.Recent,
            Protocol = ProtocolOrder.ElementAtOrDefault(ProtocolIndex)
        }, host => _cards[host.Id].SearchFields).Select(host => _cards[host.Id]).ToArray();
        if (Hosts.SequenceEqual(filtered))
        {
            return;
        }

        if (_selectedHostIds.Count > 0)
        {
            _selectedHostIds.IntersectWith(filtered.Select(card => card.HostId));
        }

        var pinnedCount = 0;
        while (pinnedCount < filtered.Length && filtered[pinnedCount].IsPinned)
        {
            pinnedCount++;
        }
        PinnedHosts = new ArraySegment<HostCardViewModel>(filtered, 0, pinnedCount);
        OtherHosts = new ArraySegment<HostCardViewModel>(filtered, pinnedCount, filtered.Length - pinnedCount);
        InspectedHost = filtered.FirstOrDefault(card => card.HostId == InspectedHost?.HostId)
            ?? filtered.FirstOrDefault();
        Hosts = filtered;
        OnPropertyChanged(nameof(ConnectionSummary));
        OnPropertyChanged(nameof(PinnedHosts));
        OnPropertyChanged(nameof(OtherHosts));
        OnPropertyChanged(nameof(HasBothSections));
        NotifySelectionStateChanged();
    }

    private void RebuildMoveGroupMenu()
    {
        MoveGroupMenuItems = new[]
        {
            new MenuEntry
            {
                Header = Strings.Get("GroupNone"),
                Icon = ArcIcons.Folder,
                Command = MoveSelectedToGroupCommand,
                CommandParameter = string.Empty
            }
        }.Concat(_allGroups.Select(groupPath => new MenuEntry
        {
            Header = groupPath,
            Icon = ArcIcons.Folder,
            Command = MoveSelectedToGroupCommand,
            CommandParameter = groupPath
        })).ToArray();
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
            await ReloadAsync(showBusy);
            AddWarning(
                new LocalizedMessage("CredentialCleanupRecoveryError"));
            return;
        }

        await ReloadAsync(showBusy);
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

    private void CloseRenameGroupDialog()
    {
        IsRenameGroupDialogOpen = false;
        _pendingRenameGroupPath = null;
        RenameGroupName = string.Empty;
        SetRenameGroupError(null);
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
            _ = ReloadAsync();
        }
    }

    internal void ReportError(LocalizedMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        SetError(message);
    }

    internal async Task ReportDeletedHostAsync()
    {
        await ReloadAsync().ConfigureAwait(true);
        SetError(new LocalizedMessage("HostDeleted"));
    }

    protected override void RefreshLocalizedProperties()
    {
        OnPropertyChanged(nameof(HostCount));
        OnPropertyChanged(nameof(ConnectionSummary));
        OnPropertyChanged(nameof(ErrorMessage));
        OnPropertyChanged(nameof(HasError));
        OnPropertyChanged(nameof(DeleteTitle));
        OnPropertyChanged(nameof(DeleteError));
        OnPropertyChanged(nameof(HasDeleteError));
        OnPropertyChanged(nameof(DeleteActionLabel));
        OnPropertyChanged(nameof(DeleteDescription));
        OnPropertyChanged(nameof(DeleteSessionSummary));
        OnPropertyChanged(nameof(CreateGroupError));
        OnPropertyChanged(nameof(RenameGroupError));
        OnPropertyChanged(nameof(DeleteGroupError));
        OnPropertyChanged(nameof(HasDeleteGroupError));
        OnPropertyChanged(nameof(DeleteGroupTitle));
        OnPropertyChanged(nameof(DeleteGroupDescription));
        OnPropertyChanged(nameof(DeleteSelectedHostsTitle));
        OnPropertyChanged(nameof(BatchDeleteDescription));
        OnPropertyChanged(nameof(BatchDeleteSessionSummary));
        RebuildMoveGroupMenu();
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

    private void SetRenameGroupError(LocalizedMessage? message)
    {
        _renameGroupError = message;
        OnPropertyChanged(nameof(RenameGroupError));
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

    private static bool IsMissingGroup(HostValidationException exception)
    {
        return exception.Errors.Any(error =>
            error.Field == "groupPath" &&
            error.Code == "not-found");
    }

    private static bool IsExistingGroup(HostValidationException exception)
    {
        return exception.Errors.Any(error =>
            error.Field == "groupPath" &&
            error.Code == "already-exists");
    }

    private static bool CanOpenHost(HostProfile host) =>
        host.Protocol is ConnectionProtocol.Ssh or
            ConnectionProtocol.Rdp or
            ConnectionProtocol.Telnet or
            ConnectionProtocol.Serial or
            ConnectionProtocol.Vnc or
            ConnectionProtocol.Local;
}
