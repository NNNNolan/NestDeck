using CommunityToolkit.Mvvm.ComponentModel;
using NestDeck.Core.Connections;
using NestDeck.Core.Hosts;
using NestDeck.Services.Sessions;
using NestDeck.Models.Sessions;
using NestDeck.Resources;
using NestDeck.Ssh;

namespace NestDeck.ViewModels.Sessions;

public sealed partial class SshDockerListViewModel :
    LocalizedObservableObject,
    IDisposable
{
    private readonly SshSessionRuntime? _terminalRuntime;
    private readonly Guid _sessionId;
    private readonly string _hostName;
    private readonly Func<long, CancellationToken, Task<SshDockerListResult>>
        _listContainers;
    private readonly Func<long, string, CancellationToken, Task<SshDockerDetailsResult>>?
        _loadDetails;
    private readonly Func<long, string, CancellationToken, Task<SshDockerLogsResult>>?
        _loadLogs;
    private readonly Func<
        long,
        string,
        SshDockerContainerAction,
        CancellationToken,
        Task<SshDockerActionResult>>? _runAction;
    private CancellationTokenSource? _overviewCancellation;
    private CancellationTokenSource? _requestCancellation;
    private DockerActionRequest? _actionRequest;
    private SshSessionState _sessionState = SshSessionState.Created;
    private long _generation;
    private bool _isOpen;
    private int _disposed;
    private LocalizedMessage? _actionMessage;
    private LocalizedMessage? _statusMessage;

    public SshDockerListViewModel(
        SshSessionRuntime runtime,
        HostProfile host)
        : this(
            runtime?.Id ?? throw new ArgumentNullException(nameof(runtime)),
            runtime.Generation,
            host?.Name ?? throw new ArgumentNullException(nameof(host)),
            (generation, cancellationToken) =>
                runtime.ListDockerContainersAsync(
                    generation,
                    cancellationToken),
            (generation, containerId, cancellationToken) =>
                runtime.GetDockerContainerDetailsAsync(
                    generation,
                    containerId,
                    cancellationToken),
            (generation, containerId, cancellationToken) =>
                runtime.GetDockerContainerLogsAsync(
                    generation,
                    containerId,
                    cancellationToken),
            (generation, containerId, action, cancellationToken) =>
                runtime.ExecuteDockerContainerActionAsync(
                    generation,
                    containerId,
                    action,
                    cancellationToken))
    {
        _terminalRuntime = runtime;
    }

    internal SshDockerListViewModel(
        Guid sessionId,
        long generation,
        string hostName,
        Func<long, CancellationToken, Task<SshDockerListResult>>
            listContainers)
        : this(
            sessionId,
            generation,
            hostName,
            listContainers,
            detailsLoader: null,
            logsLoader: null,
            actionRunner: null)
    {
    }

    internal SshDockerListViewModel(
        Guid sessionId,
        long generation,
        string hostName,
        Func<long, CancellationToken, Task<SshDockerListResult>>
            listContainers,
        Func<long, string, CancellationToken, Task<SshDockerDetailsResult>>?
            detailsLoader,
        Func<long, string, CancellationToken, Task<SshDockerLogsResult>>?
            logsLoader)
        : this(
            sessionId,
            generation,
            hostName,
            listContainers,
            detailsLoader,
            logsLoader,
            actionRunner: null)
    {
    }

    internal SshDockerListViewModel(
        Guid sessionId,
        long generation,
        string hostName,
        Func<long, CancellationToken, Task<SshDockerListResult>>
            listContainers,
        Func<long, string, CancellationToken, Task<SshDockerDetailsResult>>?
            detailsLoader,
        Func<long, string, CancellationToken, Task<SshDockerLogsResult>>?
            logsLoader,
        Func<
            long,
            string,
            SshDockerContainerAction,
            CancellationToken,
            Task<SshDockerActionResult>>? actionRunner)
    {
        if (sessionId == Guid.Empty)
        {
            throw new ArgumentException(
                "A session id is required.",
                nameof(sessionId));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(hostName);
        _sessionId = sessionId;
        _hostName = hostName;
        _generation = generation;
        _listContainers = listContainers
            ?? throw new ArgumentNullException(nameof(listContainers));
        _loadDetails = detailsLoader;
        _loadLogs = logsLoader;
        _runAction = actionRunner;
        _statusMessage = new LocalizedMessage(
            "DockerWaitingForConnection");
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsContainerPage))]
    private int _pageIndex;

    [ObservableProperty]
    private IReadOnlyList<DockerResource> _resources = [];

    [ObservableProperty]
    private string _overviewMessage = string.Empty;

    public bool IsContainerPage => PageIndex == 0;

    public string CpuText => Containers.Any(row => row.Usage is not null)
        ? $"{Containers.Sum(row => row.Usage?.CpuPercent ?? 0):0.##}%" : "—";

    public string MemoryText => Containers.Any(row => row.Usage is not null)
        ? DockerContainerRow.FormatMemory(Containers.Sum(row => row.Usage?.MemoryMiB ?? 0)) : "—";

    public int RunningCount => Containers.Count(container => container.DisplayState == DockerContainerDisplayState.Running);
    public int StoppedCount => Containers.Count(container => container.DisplayState == DockerContainerDisplayState.Stopped);

    partial void OnPageIndexChanged(int value) => _ = LoadOverviewAsync();

    private async Task LoadOverviewAsync()
    {
        _overviewCancellation?.Cancel();
        Resources = [];
        OverviewMessage = string.Empty;
        if (!_isOpen || !IsAvailable || PageIndex is < 0 or > 3)
        {
            return;
        }

        if (_terminalRuntime is null)
        {
            OverviewMessage = Strings.Get("DockerValueUnavailable");
            return;
        }

        var kind = (DockerOverviewKind)PageIndex;
        using var cancellation = new CancellationTokenSource();
        _overviewCancellation = cancellation;
        OverviewMessage = Strings.Get("DockerLoading");
        try
        {
            var overview = await _terminalRuntime.ReadDockerOverviewAsync(_generation, kind, cancellation.Token);
            if (cancellation.IsCancellationRequested)
            {
                return;
            }

            if (overview.Status != SshDockerListStatus.Available)
            {
                OverviewMessage = DescribeStatus(overview.Status).Text;
                return;
            }

            Resources = overview.Resources;
            OverviewMessage = !IsContainerPage && Resources.Count == 0 ? Strings.Get("DockerResourceEmpty") : string.Empty;
            if (IsContainerPage)
            {
                foreach (var container in Containers)
                {
                    container.Usage = overview.Usage.GetValueOrDefault(container.Id);
                }
                NotifyCounts();
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            return;
        }
        finally
        {
            if (ReferenceEquals(_overviewCancellation, cancellation))
            {
                _overviewCancellation = null;
            }
        }
    }

    public Guid SessionId => _sessionId;

    public long Generation => _generation;

    public SshContainerEngine? ContainerEngine
    {
        get;
        private set
        {
            if (SetProperty(ref field, value))
            {
                OnPropertyChanged(nameof(WindowTitle));
            }
        }
    }

    public string WindowTitle => ContainerEngine is { } engine
        ? $"{engine} / {_hostName}"
        : Strings.Format("DockerWindowTitle", _hostName);

    public string ContainerCountText => Strings.Format(
        "DockerContainerCount",
        Containers.Count);

    public string RunningCountText => Strings.Format(
        "DockerRunningCount",
        RunningCount);

    public string StoppedCountText => Strings.Format(
        "DockerStoppedCount",
        StoppedCount);

    public string TableCaption => Strings.Get("DockerTableCaption");

    public string EmptyMessage => Strings.Get("DockerEmpty");

    public bool IsEmpty => Containers.Count == 0;

    public bool HasSelection => SelectedContainer is not null;

    public DockerContainerRow? SelectedContainer
    {
        get
        {
            if (SelectedKeys.Count != 1 ||
                SelectedKeys[0] is not string selectedId)
            {
                return null;
            }

            return Containers.FirstOrDefault(container =>
                string.Equals(
                    container.Id,
                    selectedId,
                    StringComparison.Ordinal));
        }
    }

    private string? _explicitAiSelection;

    internal DockerContainerRow? AiSelectedContainer =>
        SelectedContainer is { } selected && selected.Id == _explicitAiSelection
            ? selected
            : null;

    internal void MarkAiContainerSelection()
    {
        _explicitAiSelection = SelectedContainer?.Id;
        OnPropertyChanged(nameof(AiSelectedContainer));
    }

    public bool CanOpenDockerDetails =>
        IsAvailable &&
        _loadDetails is not null &&
        SelectedContainer is not null;

    public bool CanOpenDockerLogs =>
        IsAvailable &&
        _loadLogs is not null &&
        SelectedContainer is not null;

    public bool CanOpenDockerTerminal =>
        IsAvailable && SelectedContainer is { IsRunning: true } &&
        _terminalRuntime?.CanOpenDockerTerminal == true;

    internal Task<ISshTerminalChannel> OpenDockerTerminalAsync(
        DockerContainerRow container, long generation, PtySize size, CancellationToken cancellationToken)
    {
        if (!CanOpenDockerTerminal || generation != _generation ||
            !ReferenceEquals(SelectedContainer, container))
        {
            throw new OperationCanceledException("The selected Docker container changed.");
        }

        return _terminalRuntime!.OpenDockerTerminalAsync(generation, container.Id, size, cancellationToken);
    }

    public bool CanStart =>
        CanRunSelectionAction &&
        CanRunAction(
            SelectedContainer,
            SshDockerContainerAction.Start);

    public bool CanStop =>
        CanRunSelectionAction &&
        CanRunAction(
            SelectedContainer,
            SshDockerContainerAction.Stop);

    public bool CanRestart =>
        CanRunSelectionAction &&
        CanRunAction(
            SelectedContainer,
            SshDockerContainerAction.Restart);

    public bool CanDelete =>
        CanRunSelectionAction &&
        CanRunAction(
            SelectedContainer,
            SshDockerContainerAction.Delete);

    public bool IsActionRunning =>
        Volatile.Read(ref _actionRequest) is not null;

    public string ActionStatusText =>
        _actionMessage?.Text ?? string.Empty;

    public bool IsActionStatusVisible =>
        ActionStatusText.Length > 0;

    public event EventHandler? SessionInvalidated;

    public event EventHandler? ContainersRefreshed;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsStatusVisible))]
    [NotifyPropertyChangedFor(nameof(CanStart))]
    [NotifyPropertyChangedFor(nameof(CanStop))]
    [NotifyPropertyChangedFor(nameof(CanRestart))]
    [NotifyPropertyChangedFor(nameof(CanDelete))]
    private bool _isLoading;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsStatusVisible))]
    [NotifyPropertyChangedFor(nameof(CanOpenDockerDetails))]
    [NotifyPropertyChangedFor(nameof(CanOpenDockerLogs))]
    [NotifyPropertyChangedFor(nameof(CanOpenDockerTerminal))]
    [NotifyPropertyChangedFor(nameof(CanStart))]
    [NotifyPropertyChangedFor(nameof(CanStop))]
    [NotifyPropertyChangedFor(nameof(CanRestart))]
    [NotifyPropertyChangedFor(nameof(CanDelete))]
    private bool _isAvailable;

    [ObservableProperty]
    private IReadOnlyList<DockerContainerRow> _containers = [];

    [ObservableProperty]
    private IReadOnlyList<object> _selectedKeys = [];

    public string StatusText => _statusMessage?.Text ?? string.Empty;

    public bool IsStatusVisible => IsLoading || !IsAvailable;

    private bool CanRunSelectionAction =>
        IsAvailable &&
        !IsLoading &&
        Volatile.Read(ref _actionRequest) is null &&
        _runAction is not null &&
        SelectedContainer is not null;

    protected override void RefreshLocalizedProperties()
    {
        var selectedKeys = SelectedKeys.ToArray();
        if (Containers.Count > 0)
        {
            Containers = Containers.ToArray();
            SelectedKeys = selectedKeys;
        }

        OnPropertyChanged(nameof(WindowTitle));
        OnPropertyChanged(nameof(ContainerCountText));
        OnPropertyChanged(nameof(RunningCountText));
        OnPropertyChanged(nameof(StoppedCountText));
        OnPropertyChanged(nameof(TableCaption));
        OnPropertyChanged(nameof(EmptyMessage));
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(ActionStatusText));
        OnPropertyChanged(nameof(IsActionStatusVisible));
        NotifyActionCapabilities();
    }

    public Task OpenWindowAsync()
    {
        ObjectDisposedException.ThrowIf(
            Volatile.Read(ref _disposed) != 0,
            this);
        _isOpen = true;
        SetActionMessage(null);
        if (_sessionState == SshSessionState.Connected)
        {
            return StartRequest();
        }

        ShowSessionState(_sessionState);
        return Task.CompletedTask;
    }

    public void CloseWindow()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        _isOpen = false;
        CancelRequest();
        CancelAction();
        SetActionMessage(null);
    }

    public void SyncSession(SshSessionState state, long generation)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        var wasConnected = _sessionState == SshSessionState.Connected;
        var generationChanged = generation != _generation;
        var invalidated =
            generationChanged ||
            state != SshSessionState.Connected;
        _sessionState = state;
        _generation = generation;

        if (invalidated)
        {
            CancelRequest();
            CancelAction();
            SetActionMessage(null);
            ShowSessionState(state);
            ClearContainers();
            ContainerEngine = null;
            SessionInvalidated?.Invoke(this, EventArgs.Empty);
        }

        if (state != SshSessionState.Connected || wasConnected && !generationChanged)
        {
            return;
        }

        if (_isOpen)
        {
            _ = StartRequest();
        }
        else if (_terminalRuntime is not null)
        {
            _ = DetectContainerEngineAsync(_terminalRuntime, generation);
        }
    }

    private async Task DetectContainerEngineAsync(SshSessionRuntime runtime, long generation)
    {
        var engine = await runtime.DetectContainerEngineAsync(generation);
        if (engine is not null && _generation == generation && _sessionState == SshSessionState.Connected &&
            Volatile.Read(ref _disposed) == 0)
        {
            ContainerEngine = engine;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _isOpen = false;
        CancelRequest();
        CancelAction(notify: false);
        _actionMessage = null;
        ClearContainers();
    }

    internal Task RunContainerActionAsync(
        DockerContainerRow container,
        SshDockerContainerAction action)
    {
        ArgumentNullException.ThrowIfNull(container);
        if (_runAction is null)
        {
            throw new InvalidOperationException(
                "Docker actions are not configured.");
        }

        if (Volatile.Read(ref _disposed) != 0 ||
            !_isOpen ||
            _sessionState != SshSessionState.Connected ||
            !IsAvailable ||
            IsLoading ||
            Volatile.Read(ref _actionRequest) is not null ||
            !ReferenceEquals(FindContainer(container.Id), container) ||
            !CanRunAction(container, action))
        {
            return Task.CompletedTask;
        }

        var snapshot = new DockerActionSnapshot(
            _sessionId,
            _generation,
            container.Id,
            IndexOf(container.Id),
            action);
        var request = new DockerActionRequest(
            snapshot,
            new CancellationTokenSource());
        if (!TryStartActionRequest(request))
        {
            request.Cancellation.Dispose();
            return Task.CompletedTask;
        }

        SetActionMessage(new LocalizedMessage(
            "DockerActionInProgress",
            (Func<string>)(() => ActionLabel(action))));
        return RunContainerActionCoreAsync(
            request,
            _runAction);
    }

    internal SshDockerDetailsViewModel CreateDockerDetailsViewModel(
        DockerContainerRow container)
    {
        ArgumentNullException.ThrowIfNull(container);
        var loader = _loadDetails
            ?? throw new InvalidOperationException(
                "Docker details loading is not configured.");
        return new SshDockerDetailsViewModel(
            _sessionId,
            _generation,
            _hostName,
            container,
            loader);
    }

    internal SshDockerLogsViewModel CreateDockerLogsViewModel(
        DockerContainerRow container)
    {
        ArgumentNullException.ThrowIfNull(container);
        var loader = _loadLogs
            ?? throw new InvalidOperationException(
                "Docker logs loading is not configured.");
        return new SshDockerLogsViewModel(
            _sessionId,
            _generation,
            _hostName,
            container,
            loader);
    }

    private async Task RunContainerActionCoreAsync(
        DockerActionRequest request,
        Func<
            long,
            string,
            SshDockerContainerAction,
            CancellationToken,
            Task<SshDockerActionResult>> runAction)
    {
        var snapshot = request.Snapshot;
        var cancellation = request.Cancellation;
        try
        {
            var status = SshDockerActionStatus.Failed;
            try
            {
                var result = await runAction(
                        snapshot.Generation,
                        snapshot.ContainerId,
                        snapshot.Action,
                        cancellation.Token)
                    .ConfigureAwait(true);
                if (!IsCurrentAction(request))
                {
                    return;
                }

                status = IsMatchingResult(result, snapshot)
                    ? result.Status
                    : SshDockerActionStatus.Failed;
            }
            catch (OperationCanceledException)
                when (cancellation.IsCancellationRequested)
            {
                return;
            }
            catch (Exception)
            {
                if (!IsCurrentAction(request))
                {
                    return;
                }

                status = SshDockerActionStatus.Failed;
            }

            var refreshed = await RefreshAfterActionAsync(request)
                .ConfigureAwait(true);
            if (!IsCurrentAction(request))
            {
                return;
            }

            SetActionMessage(refreshed
                ? DescribeActionOutcome(
                    status,
                    snapshot,
                    FindContainer(snapshot.ContainerId))
                : new LocalizedMessage(
                    "DockerActionRefreshFailed"));
        }
        finally
        {
            EndActionRequest(request);
            cancellation.Dispose();
        }
    }

    private async Task<bool> RefreshAfterActionAsync(
        DockerActionRequest request)
    {
        var snapshot = request.Snapshot;
        var cancellation = request.Cancellation;
        try
        {
            var result = await _listContainers(
                    snapshot.Generation,
                    cancellation.Token)
                .ConfigureAwait(true);
            if (!IsCurrentAction(request))
            {
                return false;
            }

            if (result is null ||
                result.SessionId != _sessionId ||
                result.Generation != snapshot.Generation ||
                result.Generation != _generation)
            {
                ShowFailure();
                return false;
            }

            var targetExists =
                result.Status == SshDockerListStatus.Available &&
                result.Containers.Any(container =>
                    string.Equals(
                        container.Id,
                        snapshot.ContainerId,
                        StringComparison.Ordinal));
            var selectionAfterRefresh =
                snapshot.Action == SshDockerContainerAction.Delete &&
                result.Status == SshDockerListStatus.Available &&
                !targetExists
                    ? null
                    : SelectedContainer?.Id ??
                        snapshot.ContainerId;
            ApplyResult(
                result,
                selectionAfterRefresh,
                snapshot.Index);
            if (result.Status != SshDockerListStatus.Available)
            {
                return false;
            }

            ContainersRefreshed?.Invoke(this, EventArgs.Empty);
            return true;
        }
        catch (OperationCanceledException)
            when (cancellation.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception)
        {
            if (IsCurrentAction(request))
            {
                ShowFailure();
            }

            return false;
        }
    }

    private bool IsCurrentAction(DockerActionRequest request)
    {
        var snapshot = request.Snapshot;
        return Volatile.Read(ref _disposed) == 0 &&
            _isOpen &&
            !request.Cancellation.IsCancellationRequested &&
            ReferenceEquals(
                Volatile.Read(ref _actionRequest),
                request) &&
            snapshot.SessionId == _sessionId &&
            snapshot.Generation == _generation &&
            _sessionState == SshSessionState.Connected;
    }

    private static bool IsMatchingResult(
        SshDockerActionResult? result,
        DockerActionSnapshot snapshot)
    {
        return result is not null &&
            result.SessionId == snapshot.SessionId &&
            result.Generation == snapshot.Generation &&
            string.Equals(
                result.ContainerId,
                snapshot.ContainerId,
                StringComparison.Ordinal) &&
            result.Action == snapshot.Action;
    }

    private Task StartRequest()
    {
        if (Volatile.Read(ref _disposed) != 0 ||
            !_isOpen ||
            _sessionState != SshSessionState.Connected)
        {
            return Task.CompletedTask;
        }

        CancelRequest();
        var generation = _generation;
        var cancellation = new CancellationTokenSource();
        _requestCancellation = cancellation;
        IsAvailable = false;
        IsLoading = true;
        SetStatus(new LocalizedMessage("DockerLoading"));
        ClearContainers();
        return RunRequestAsync(generation, cancellation);
    }

    private async Task RunRequestAsync(
        long generation,
        CancellationTokenSource cancellation)
    {
        try
        {
            var result = await _listContainers(
                    generation,
                    cancellation.Token)
                .ConfigureAwait(true);
            if (!IsCurrentRequest(generation, cancellation))
            {
                return;
            }

            if (result is null ||
                result.SessionId != _sessionId ||
                result.Generation != generation ||
                result.Generation != _generation)
            {
                ShowFailure();
                return;
            }

            ApplyResult(
                result,
                preferredSelectionId: null,
                fallbackIndex: 0);
        }
        catch (OperationCanceledException)
            when (cancellation.IsCancellationRequested)
        {
        }
        catch (Exception)
        {
            if (IsCurrentRequest(generation, cancellation))
            {
                ShowFailure();
            }
        }
        finally
        {
            if (ReferenceEquals(_requestCancellation, cancellation))
            {
                _requestCancellation = null;
            }

            cancellation.Dispose();
        }
    }

    private bool IsCurrentRequest(
        long generation,
        CancellationTokenSource cancellation)
    {
        return Volatile.Read(ref _disposed) == 0 &&
            _isOpen &&
            !cancellation.IsCancellationRequested &&
            ReferenceEquals(_requestCancellation, cancellation) &&
            generation == _generation &&
            _sessionState == SshSessionState.Connected;
    }

    private void ApplyResult(
        SshDockerListResult result,
        string? preferredSelectionId,
        int fallbackIndex)
    {
        IsLoading = false;
        ContainerEngine ??= result.ContainerEngine;
        if (result.Status != SshDockerListStatus.Available)
        {
            Containers = [];
            SelectedKeys = [];
            IsAvailable = false;
            SetStatus(DescribeStatus(result.Status));
            return;
        }

        var existing = Containers.ToDictionary(
            container => container.Id,
            StringComparer.Ordinal);
        var rows = new DockerContainerRow[result.Containers.Count];
        for (var index = 0; index < rows.Length; index++)
        {
            var container = result.Containers[index];
            if (existing.TryGetValue(container.Id, out var row))
            {
                row.Apply(container);
            }
            else
            {
                row = DockerContainerRow.From(container);
            }

            rows[index] = row;
        }

        Containers = rows;
        IsAvailable = true;
        var selectedId = FindSelection(
            rows,
            preferredSelectionId,
            fallbackIndex);
        SelectedKeys = selectedId is null ? [] : [selectedId];
        SetStatus(null);
        _ = LoadOverviewAsync();
    }

    private static string? FindSelection(
        IReadOnlyList<DockerContainerRow> rows,
        string? preferredSelectionId,
        int fallbackIndex)
    {
        if (rows.Count == 0)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(preferredSelectionId) &&
            rows.Any(row => string.Equals(
                row.Id,
                preferredSelectionId,
                StringComparison.Ordinal)))
        {
            return preferredSelectionId;
        }

        var index = Math.Clamp(fallbackIndex, 0, rows.Count - 1);
        return rows[index].Id;
    }

    internal void ShowFailure()
    {
        IsLoading = false;
        IsAvailable = false;
        ClearContainers();
        SetStatus(DescribeStatus(SshDockerListStatus.Failed));
    }

    private void ShowSessionState(SshSessionState state)
    {
        IsLoading = false;
        IsAvailable = false;
        SetStatus(state == SshSessionState.Connected
            ? new LocalizedMessage("DockerWaitingForConnection")
            : DescribeStatus(SshDockerListStatus.SessionUnavailable));
    }

    private void CancelRequest()
    {
        _overviewCancellation?.Cancel();
        Resources = [];
        OverviewMessage = string.Empty;
        var cancellation = _requestCancellation;
        _requestCancellation = null;
        if (cancellation is null)
        {
            return;
        }

        try
        {
            cancellation.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void CancelAction(bool notify = true)
    {
        var request = Interlocked.Exchange(ref _actionRequest, null);
        if (request is null)
        {
            return;
        }

        if (notify)
        {
            NotifyActionRequestChanged();
        }

        try
        {
            request.Cancellation.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private bool TryStartActionRequest(DockerActionRequest request)
    {
        if (Interlocked.CompareExchange(
                ref _actionRequest,
                request,
                null) is not null)
        {
            return false;
        }

        NotifyActionRequestChanged();
        return true;
    }

    private void EndActionRequest(DockerActionRequest request)
    {
        if (!ReferenceEquals(
                Interlocked.CompareExchange(
                    ref _actionRequest,
                    null,
                    request),
                request))
        {
            return;
        }

        NotifyActionRequestChanged();
    }

    private void NotifyActionRequestChanged()
    {
        OnPropertyChanged(nameof(IsActionRunning));
        NotifyActionCapabilities();
    }

    private void ClearContainers()
    {
        if (Containers.Count == 0 && SelectedKeys.Count == 0)
        {
            return;
        }

        Containers = [];
        SelectedKeys = [];
    }

    private int IndexOf(string containerId)
    {
        for (var index = 0; index < Containers.Count; index++)
        {
            if (string.Equals(
                    Containers[index].Id,
                    containerId,
                    StringComparison.Ordinal))
            {
                return index;
            }
        }

        return 0;
    }

    private DockerContainerRow? FindContainer(string containerId)
    {
        return Containers.FirstOrDefault(container =>
            string.Equals(
                container.Id,
                containerId,
                StringComparison.Ordinal));
    }

    private static bool CanRunAction(
        DockerContainerRow? container,
        SshDockerContainerAction action)
    {
        return container is not null &&
            (action switch
            {
                SshDockerContainerAction.Start =>
                    !container.IsRunning && container.DisplayState != DockerContainerDisplayState.Stopping,
                SshDockerContainerAction.Stop or
                    SshDockerContainerAction.Restart =>
                    container.IsRunning,
                SshDockerContainerAction.Delete =>
                    true,
                _ => false,
            });
    }

    private void SetActionMessage(LocalizedMessage? message)
    {
        if (ReferenceEquals(_actionMessage, message))
        {
            return;
        }

        _actionMessage = message;
        OnPropertyChanged(nameof(ActionStatusText));
        OnPropertyChanged(nameof(IsActionStatusVisible));
    }

    private void NotifyCounts()
    {
        OnPropertyChanged(nameof(RunningCount));
        OnPropertyChanged(nameof(StoppedCount));
        OnPropertyChanged(nameof(CpuText));
        OnPropertyChanged(nameof(MemoryText));
        OnPropertyChanged(nameof(ContainerCountText));
        OnPropertyChanged(nameof(RunningCountText));
        OnPropertyChanged(nameof(StoppedCountText));
    }

    private void NotifySelection()
    {
        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(SelectedContainer));
        OnPropertyChanged(nameof(CanOpenDockerDetails));
        OnPropertyChanged(nameof(CanOpenDockerLogs));
        OnPropertyChanged(nameof(CanOpenDockerTerminal));
        NotifyActionCapabilities();
    }

    private void NotifyActionCapabilities()
    {
        OnPropertyChanged(nameof(CanStart));
        OnPropertyChanged(nameof(CanStop));
        OnPropertyChanged(nameof(CanRestart));
        OnPropertyChanged(nameof(CanDelete));
    }

    partial void OnContainersChanged(
        IReadOnlyList<DockerContainerRow> value)
    {
        OnPropertyChanged(nameof(IsEmpty));
        NotifyCounts();
        NotifySelection();
    }

    partial void OnSelectedKeysChanged(
        IReadOnlyList<object> value)
    {
        if (SelectedContainer?.Id != _explicitAiSelection)
        {
            _explicitAiSelection = null;
            OnPropertyChanged(nameof(AiSelectedContainer));
        }

        NotifySelection();
    }

    private void SetStatus(LocalizedMessage? message)
    {
        if (ReferenceEquals(_statusMessage, message))
        {
            return;
        }

        _statusMessage = message;
        OnPropertyChanged(nameof(StatusText));
    }

    private static LocalizedMessage DescribeActionOutcome(
        SshDockerActionStatus status,
        DockerActionSnapshot snapshot,
        DockerContainerRow? container)
    {
        if (status == SshDockerActionStatus.Succeeded)
        {
            if (snapshot.Action == SshDockerContainerAction.Delete &&
                container is null)
            {
                return new LocalizedMessage("DockerDeleteCompleted");
            }

            var stateMatches = snapshot.Action switch
            {
                SshDockerContainerAction.Start =>
                    container?.DisplayState ==
                        DockerContainerDisplayState.Running,
                SshDockerContainerAction.Stop =>
                    container?.DisplayState ==
                        DockerContainerDisplayState.Stopped,
                SshDockerContainerAction.Restart =>
                    container?.DisplayState ==
                        DockerContainerDisplayState.Running,
                _ => false,
            };
            if (stateMatches)
            {
                return new LocalizedMessage(snapshot.Action switch
                {
                    SshDockerContainerAction.Start =>
                        "DockerStartCompleted",
                    SshDockerContainerAction.Stop =>
                        "DockerStopCompleted",
                    SshDockerContainerAction.Restart =>
                        "DockerRestartCompleted",
                    _ => "DockerActionFailed",
                });
            }

            return new LocalizedMessage(
                "DockerActionStateMismatch",
                (Func<string>)(() => ActionLabel(snapshot.Action)),
                (Func<string>)(() =>
                    container?.StateText ??
                        Strings.Get("DockerContainerMissing")));
        }

        var key = status switch
        {
            SshDockerActionStatus.SessionUnavailable =>
                "DockerSessionUnavailable",
            SshDockerActionStatus.Unsupported =>
                "DockerUnsupported",
            SshDockerActionStatus.DockerUnavailable =>
                "DockerUnavailable",
            SshDockerActionStatus.PermissionDenied =>
                "DockerPermissionDenied",
            SshDockerActionStatus.ContainerMissing =>
                "DockerContainerMissing",
            SshDockerActionStatus.ContainerRunning =>
                "DockerDeleteRunning",
            SshDockerActionStatus.TimedOut =>
                "DockerActionTimedOut",
            _ => "DockerActionFailed",
        };
        return new LocalizedMessage(key);
    }

    private static string ActionLabel(
        SshDockerContainerAction action) =>
        Strings.Get(action switch
        {
            SshDockerContainerAction.Start => "DockerStart",
            SshDockerContainerAction.Stop => "DockerStop",
            SshDockerContainerAction.Restart => "DockerRestart",
            SshDockerContainerAction.Delete => "DockerDelete",
            _ => "DockerFailed",
        });

    private static LocalizedMessage DescribeStatus(
        SshDockerListStatus status) =>
        new(status switch
        {
            SshDockerListStatus.SessionUnavailable =>
                "DockerSessionUnavailable",
            SshDockerListStatus.Unsupported =>
                "DockerUnsupported",
            SshDockerListStatus.DockerUnavailable =>
                "DockerUnavailable",
            SshDockerListStatus.PermissionDenied =>
                "DockerPermissionDenied",
            SshDockerListStatus.TimedOut =>
                "DockerTimedOut",
            SshDockerListStatus.MalformedOutput =>
                "DockerMalformedOutput",
            SshDockerListStatus.Failed =>
                "DockerFailed",
            _ => "DockerFailed",
        });

    private readonly record struct DockerActionSnapshot(
        Guid SessionId,
        long Generation,
        string ContainerId,
        int Index,
        SshDockerContainerAction Action);

    private sealed class DockerActionRequest(
        DockerActionSnapshot snapshot,
        CancellationTokenSource cancellation)
    {
        public DockerActionSnapshot Snapshot { get; } = snapshot;

        public CancellationTokenSource Cancellation { get; } = cancellation;
    }
}
