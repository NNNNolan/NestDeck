using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using NestDeck.Core.Connections;
using NestDeck.Core.Files;
using NestDeck.Core.Hosts;
using NestDeck.Services.Files;
using NestDeck.Services.Hosts;
using NestDeck.Services.Transfers;
using NestDeck.Sftp;
using NestDeck.Models.Sftp;
using NestDeck.Resources;
using NestDeck.Transfers;

namespace NestDeck.ViewModels.Sftp;

public sealed partial class SftpBrowserViewModel : LocalizedObservableObject, IAsyncDisposable
{
    private const int MaximumPaneCount = 4;

    private readonly HostLibraryService _hostLibrary;
    private readonly LocalFileSystem _localFileSystem;
    private readonly LocalFileStorage? _localFileStorage;
    private readonly ISftpConnectionFactory _sftpFactory;
    private readonly string _initialLocalPath;
    private readonly SftpFileOperations? _fileOperations;
    private readonly object _closingPanesLock = new();
    private readonly HashSet<Task> _closingPanes = [];
    private readonly object _refreshLock = new();
    private readonly List<SftpPaneViewModel> _refreshPanes = new(MaximumPaneCount);
    private readonly Action _refreshTransfers;
    private HashSet<(Guid? HostId, string Directory)> _pendingDirectories = [];
    private HashSet<(Guid? HostId, string Directory)> _refreshingDirectories = [];
    private bool _refreshScheduled;
    private ITransferQueue? _transferQueue;
    private ISshConnectionInteraction? _transferInteraction;
    private IRemoteBatchTransferQueue? _remoteBatchQueue;
    private RemoteFileBatchPlanner? _remoteBatchPlanner;
    private UploadTransferCoordinator? _uploadCoordinator;
    private int _initialized;
    private int _disposed;

    [ObservableProperty]
    private bool _hasEndpointError;

    private Func<string>? _notice;

    public SftpBrowserViewModel(
        HostLibraryService hostLibrary,
        LocalFileSystem localFileSystem,
        ISftpConnectionFactory sftpFactory,
        SftpFileOperations? fileOperations = null,
        LocalFileStorage? localFileStorage = null)
        : this(
            hostLibrary,
            localFileSystem,
            sftpFactory,
            GetDefaultLocalPath(),
            fileOperations,
            localFileStorage)
    {
    }

    internal SftpBrowserViewModel(
        HostLibraryService hostLibrary,
        LocalFileSystem localFileSystem,
        ISftpConnectionFactory sftpFactory,
        string initialLocalPath,
        SftpFileOperations? fileOperations = null,
        LocalFileStorage? localFileStorage = null)
    {
        _hostLibrary = hostLibrary ?? throw new ArgumentNullException(nameof(hostLibrary));
        _localFileSystem = localFileSystem ?? throw new ArgumentNullException(nameof(localFileSystem));
        _sftpFactory = sftpFactory ?? throw new ArgumentNullException(nameof(sftpFactory));
        _fileOperations = fileOperations;
        _localFileStorage = localFileStorage;
        ArgumentException.ThrowIfNullOrWhiteSpace(initialLocalPath);
        if (!SftpPathRules.IsAbsolute(initialLocalPath, localFileSystem.PathStyle))
        {
            throw new ArgumentException("The initial local path must be absolute.", nameof(initialLocalPath));
        }

        _initialLocalPath = initialLocalPath;
        _refreshTransfers = () => _ = RefreshTransferPanesAsync();
        var local = new SftpPaneViewModel(this);
        var remote = new SftpPaneViewModel(this);
        Panes.Add(local);
        Panes.Add(remote);
        AttachTransferTracking(local);
        AttachTransferTracking(remote);
    }

    public event EventHandler? EndpointsChanged;

    public event EventHandler? TransferDestinationsChanged;

    public ObservableCollection<SftpPaneViewModel> Panes { get; } = [];

    public ObservableCollection<HostProfile> SshHosts { get; } = [];

    public string? Notice => _notice?.Invoke();

    public bool HasNotice => _notice is not null;

    internal LocalFileSystem LocalFileSystem => _localFileSystem;

    internal LocalFileStorage? LocalFileStorage => _localFileStorage;

    internal ISftpConnectionFactory SftpFactory => _sftpFactory;

    internal SftpFileOperations? FileOperations => _fileOperations;

    internal string? InitialLocalDirectory { get; set; }
    internal string InitialLocalPath => InitialLocalDirectory ?? _initialLocalPath;

    internal bool CanTransfer =>
        _transferQueue is { CanDownload: true } &&
        _transferInteraction is not null;

    internal bool CanQueueRemoteBatch =>
        CanTransfer &&
        _remoteBatchQueue is not null &&
        _remoteBatchPlanner is not null;

    internal bool CanUpload => _uploadCoordinator?.CanUpload == true;

    internal Func<HostProfile, CancellationToken, Task>? RemoteSessionOpenedAsync
    {
        get;
        set;
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref _initialized, 1) != 0)
        {
            return;
        }

        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        await Panes[0].OpenLocalAsync(cancellationToken).ConfigureAwait(true);
        await RefreshEndpointsAsync(cancellationToken).ConfigureAwait(true);
    }

    public SftpPaneViewModel? AddPaneAfter(SftpPaneViewModel current)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentNullException.ThrowIfNull(current);
        if (Panes.Count >= MaximumPaneCount)
        {
            return null;
        }

        var index = Panes.IndexOf(current);
        if (index < 0)
        {
            return null;
        }

        var pane = new SftpPaneViewModel(this);
        Panes.Insert(index + 1, pane);
        AttachTransferTracking(pane);
        return pane;
    }

    public async Task ClosePaneAsync(SftpPaneViewModel pane)
    {
        ArgumentNullException.ThrowIfNull(pane);
        if (Volatile.Read(ref _disposed) != 0 ||
            Panes.Count <= 1 ||
            !Panes.Contains(pane))
        {
            return;
        }

        DetachTransferTracking(pane);
        Panes.Remove(pane);
        TransferDestinationsChanged?.Invoke(this, EventArgs.Empty);
        var closing = ClosePaneCoreAsync(pane);
        lock (_closingPanesLock)
        {
            _closingPanes.Add(closing);
        }

        try
        {
            await closing.ConfigureAwait(true);
        }
        finally
        {
            lock (_closingPanesLock)
            {
                _closingPanes.Remove(closing);
            }
        }
    }

    public async Task OpenEndpointAsync(
        SftpPaneViewModel pane,
        HostProfile? host,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pane);
        if (!Panes.Contains(pane))
        {
            return;
        }

        if (host is null)
        {
            await pane.OpenLocalAsync(cancellationToken).ConfigureAwait(true);
            return;
        }

        var latest = await _hostLibrary
            .GetAsync(host.Id, cancellationToken)
            .ConfigureAwait(true);
        if (latest is null || latest.Protocol != ConnectionProtocol.Ssh)
        {
            await pane.ShowUnavailableHostAsync().ConfigureAwait(true);
            return;
        }

        await pane.OpenHostAsync(latest, cancellationToken).ConfigureAwait(true);
    }

    public async Task<bool> OpenHostAsync(
        HostProfile host,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentNullException.ThrowIfNull(host);
        var latest = await _hostLibrary
            .GetAsync(host.Id, cancellationToken)
            .ConfigureAwait(true);
        if (latest is null || latest.Protocol != ConnectionProtocol.Ssh)
        {
            return false;
        }

        var pane = Panes.FirstOrDefault(candidate => candidate.Host?.Id == latest.Id)
            ?? Panes.FirstOrDefault(candidate => candidate.IsPending)
            ?? AddPaneAfter(Panes[^1]);
        if (pane is null)
        {
            ReportLocalizedNotice(
                new LocalizedMessage("SftpPaneLimit"),
                null);
            return true;
        }

        await pane.OpenHostAsync(latest, cancellationToken).ConfigureAwait(true);
        return true;
    }

    public IReadOnlyList<SftpPaneViewModel> GetLocalTransferDestinations(
        SftpPaneViewModel source)
    {
        return GetTransferDestinations(source)
            .Where(static candidate => candidate.IsLocal)
            .ToArray();
    }

    public IReadOnlyList<SftpPaneViewModel> GetTransferDestinations(
        SftpPaneViewModel source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (Volatile.Read(ref _disposed) != 0 ||
            !CanTransfer ||
            !source.IsRemote ||
            !source.IsReady)
        {
            return [];
        }

        return Panes
            .Where(candidate =>
                !ReferenceEquals(candidate, source) &&
                candidate.IsReady &&
                !candidate.IsNavigating)
            .ToArray();
    }

    internal IReadOnlyList<SftpPaneViewModel> GetTransferDestinations(
        SftpPaneViewModel source,
        FileOperationContext sourceContext)
    {
        ArgumentNullException.ThrowIfNull(sourceContext);
        return GetTransferDestinations(source)
            .Where(destination =>
                CanTransferSelection(sourceContext, destination))
            .ToArray();
    }

    internal bool CanTransferSelection(
        FileOperationContext sourceContext,
        SftpPaneViewModel destination)
    {
        ArgumentNullException.ThrowIfNull(sourceContext);
        ArgumentNullException.ThrowIfNull(destination);
        if (!CanTransfer ||
            !sourceContext.HasFileOrDirectoryItems)
        {
            return false;
        }

        return (sourceContext.HasOnlyFiles && destination.IsLocal) ||
               CanQueueRemoteBatch;
    }

    internal LocalTransferSelection? CaptureLocalTransferSelection(
        SftpPaneViewModel source,
        SftpPaneViewModel destination,
        IReadOnlyList<SftpFileItemViewModel> files)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(files);
        if (Volatile.Read(ref _disposed) != 0 ||
            !CanTransfer ||
            !Panes.Contains(source) ||
            !Panes.Contains(destination) ||
            !source.IsRemote ||
            !source.IsReady ||
            source.IsNavigating ||
            !destination.IsLocal ||
            !destination.IsReady ||
            destination.IsNavigating ||
            string.IsNullOrWhiteSpace(source.CurrentPath) ||
            string.IsNullOrWhiteSpace(destination.CurrentPath) ||
            files.Count == 0 ||
            files.Any(file => file.Kind != FileEntryKind.File))
        {
            return null;
        }

        var host = source.Host;
        if (host is null)
        {
            return null;
        }

        return new LocalTransferSelection(
            source,
            host,
            source.RemoteGeneration,
            source.CurrentPath,
            destination,
            destination.CurrentPath,
            files
                .Select(static file => new LocalTransferFile(
                    file.Name,
                    file.Entry.Size,
                    file.Entry.LastWriteTimeUtc))
                .ToArray());
    }

    internal bool TryEnqueueLocalTransfers(LocalTransferSelection selection)
    {
        ArgumentNullException.ThrowIfNull(selection);
        if (_transferQueue is not { CanDownload: true } queue ||
            _transferInteraction is null)
        {
            throw new InvalidOperationException(
                "Transfers are not available.");
        }

        var source = selection.Source;
        var destination = selection.Destination;
        if (Volatile.Read(ref _disposed) != 0 ||
            !Panes.Contains(source) ||
            !Panes.Contains(destination) ||
            !source.IsRemote ||
            !source.IsReady ||
            source.Host?.Id != selection.SourceHost.Id ||
            source.RemoteGeneration != selection.SourceGeneration ||
            !destination.IsLocal ||
            !destination.IsReady ||
            !GetLocalTransferDestinations(source).Contains(destination) ||
            selection.Files.Count == 0)
        {
            return false;
        }

        foreach (var file in selection.Files)
        {
            var sourcePath = SftpPathRules.Combine(
                selection.SourceDirectory,
                file.Name,
                FilePathStyle.Posix);
            queue.EnqueueDownload(
                new TransferDownloadRequest(
                    selection.SourceHost,
                    sourcePath,
                    file.Size,
                    selection.DestinationDirectory,
                    file.Name,
                    TransferConflictPolicy.Fail,
                    _transferInteraction,
                    file.LastWriteTimeUtc));
        }

        return true;
    }

    internal RemoteTransferSelection? CaptureRemoteTransferSelection(
        SftpPaneViewModel source,
        FileOperationContext sourceContext,
        SftpPaneViewModel destination,
        FileOperationContext destinationContext)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(sourceContext);
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(destinationContext);
        if (Volatile.Read(ref _disposed) != 0 ||
            !CanTransfer ||
            !Panes.Contains(source) ||
            !Panes.Contains(destination) ||
            !source.IsRemote ||
            !source.IsReady ||
            source.IsNavigating ||
            !destination.IsReady ||
            destination.IsNavigating ||
            !source.IsFileOperationContextCurrent(sourceContext) ||
            !destination.IsFileOperationContextCurrent(destinationContext) ||
            sourceContext.Host is null ||
            !CanTransferSelection(sourceContext, destination))
        {
            return null;
        }

        return new RemoteTransferSelection(
            source,
            sourceContext,
            destination,
            destinationContext);
    }

    internal async Task<bool> EnqueueRemoteTransfersAsync(
        RemoteTransferSelection selection,
        Func<bool> isViewCurrent,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(selection);
        ArgumentNullException.ThrowIfNull(isViewCurrent);
        if (Volatile.Read(ref _disposed) != 0 ||
            !isViewCurrent() ||
            !Panes.Contains(selection.Source) ||
            !Panes.Contains(selection.Destination) ||
            selection.SourceContext.Host is not { } sourceHost ||
            !selection.Source.IsFileOperationContextCurrent(
                selection.SourceContext) ||
            !selection.Destination.IsFileOperationContextCurrent(
                selection.DestinationContext) ||
            !CanTransferSelection(
                selection.SourceContext,
                selection.Destination))
        {
            return false;
        }

        if (selection.SourceContext.Items.All(
                static item => item.Kind == FileEntryKind.File) &&
            selection.Destination.IsLocal)
        {
            return TryEnqueueLocalTransfers(
                new LocalTransferSelection(
                    selection.Source,
                    sourceHost,
                    selection.SourceContext.RemoteGeneration,
                    selection.SourceContext.SourceDirectory,
                    selection.Destination,
                    selection.DestinationContext.SourceDirectory,
                    selection.SourceContext.Items
                        .Select(static item => new LocalTransferFile(
                            item.Name,
                            item.Size,
                            item.LastWriteTimeUtc))
                        .ToArray()));
        }

        if (_remoteBatchPlanner is not { } planner ||
            _remoteBatchQueue is not { } queue ||
            _transferInteraction is not { } interaction)
        {
            throw new InvalidOperationException(
                "Remote batch transfers are not available.");
        }

        var result = await RemoteBatchTransferCoordinator
            .EnqueueAsync(
                planner,
                queue,
                selection.Source,
                selection.SourceContext,
                selection.Destination,
                selection.DestinationContext,
                selection.DestinationContext.SourceDirectory,
                interaction,
                interaction,
                () =>
                    Volatile.Read(ref _disposed) == 0 &&
                    isViewCurrent() &&
                    Panes.Contains(selection.Source) &&
                    Panes.Contains(selection.Destination),
                cancellationToken)
            .ConfigureAwait(true);
        if (result is null)
        {
            return false;
        }

        ReportRemoteBatchResult(result);
        return true;
    }

    internal async Task<UploadEnqueueResult?> EnqueueUploadsAsync(
        SftpPaneViewModel source,
        FileOperationContext context,
        IReadOnlyList<string> sourcePaths,
        Func<bool> contextCurrent,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(sourcePaths);
        ArgumentNullException.ThrowIfNull(contextCurrent);
        if (Volatile.Read(ref _disposed) != 0 ||
            _uploadCoordinator is not { CanUpload: true } coordinator ||
            !Panes.Contains(source) ||
            !source.IsFileOperationContextCurrent(context))
        {
            return null;
        }

        return await coordinator
            .EnqueueAsync(
                context,
                sourcePaths,
                () =>
                    Volatile.Read(ref _disposed) == 0 &&
                    Panes.Contains(source) &&
                    source.IsFileOperationContextCurrent(context) &&
                    contextCurrent(),
                cancellationToken)
            .ConfigureAwait(true);
    }

    internal void ConfigureTransfers(
        ITransferQueue? queue,
        ISshConnectionInteraction? interaction,
        LocalUploadBatchPlanner? uploadPlanner = null,
        RemoteFileBatchPlanner? remotePlanner = null)
    {
        if (queue is not null && interaction is null)
        {
            throw new ArgumentNullException(nameof(interaction));
        }

        ObjectDisposedException.ThrowIf(
            Volatile.Read(ref _disposed) != 0,
            this);
        var uploadCoordinator =
            queue is not null && interaction is not null
                ? new UploadTransferCoordinator(
                    queue,
                    interaction,
                    uploadPlanner)
                : null;
        if (ReferenceEquals(_transferQueue, queue))
        {
            _transferInteraction = interaction;
            _remoteBatchQueue = queue as IRemoteBatchTransferQueue;
            _remoteBatchPlanner = remotePlanner;
            _uploadCoordinator = uploadCoordinator;
            OnPropertyChanged(nameof(CanTransfer));
            OnPropertyChanged(nameof(CanUpload));
            return;
        }

        if (_transferQueue is not null)
        {
            _transferQueue.TaskChanged -= OnTransferTaskChanged;
        }

        _transferQueue = queue;
        _transferInteraction = interaction;
        _remoteBatchQueue = queue as IRemoteBatchTransferQueue;
        _remoteBatchPlanner = remotePlanner;
        _uploadCoordinator = uploadCoordinator;
        if (_transferQueue is not null)
        {
            _transferQueue.TaskChanged += OnTransferTaskChanged;
        }

        OnPropertyChanged(nameof(CanTransfer));
        OnPropertyChanged(nameof(CanUpload));
    }

    public async Task RefreshEndpointsAsync(CancellationToken cancellationToken = default)
    {
        IReadOnlyList<HostProfile> hosts;
        try
        {
            hosts = await _hostLibrary
                .ListAsync(cancellationToken: cancellationToken)
                .ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            HasEndpointError = true;
            EndpointsChanged?.Invoke(this, EventArgs.Empty);
            return;
        }

        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        var sshHosts = hosts
            .Where(host => host.Protocol == ConnectionProtocol.Ssh)
            .ToArray();
        SshHosts.Clear();
        foreach (var host in sshHosts)
        {
            SshHosts.Add(host);
        }

        HasEndpointError = false;
        var availableIds = sshHosts.Select(host => host.Id).ToHashSet();
        foreach (var pane in Panes
                     .Where(candidate =>
                         candidate.Host is not null &&
                         !availableIds.Contains(candidate.Host.Id))
                     .ToArray())
        {
            await pane.HandleHostRemovedAsync().ConfigureAwait(true);
        }

        EndpointsChanged?.Invoke(this, EventArgs.Empty);
    }

    public void DismissNotice()
    {
        SetNotice(null);
    }

    public async Task SuspendAsync(CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        foreach (var pane in Panes.ToArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            await pane.SuspendAsync().ConfigureAwait(true);
        }
    }

    public int CountOpenPanes(Guid hostId)
    {
        return Panes.Count(pane => pane.Host?.Id == hostId);
    }

    public async Task CloseHostForDeleteAsync(Guid hostId)
    {
        if (hostId == Guid.Empty)
        {
            throw new ArgumentException("Host id is required.", nameof(hostId));
        }

        var panes = Panes
            .Where(pane => pane.Host?.Id == hostId)
            .ToArray();
        List<Exception>? failures = null;
        foreach (var pane in panes)
        {
            try
            {
                await pane.CloseHostForDeleteAsync().ConfigureAwait(true);
            }
            catch (Exception exception)
            {
                (failures ??= []).Add(exception);
            }
        }

        if (failures is not null)
        {
            throw new AggregateException(
                "One or more SFTP sessions could not be closed.",
                failures);
        }

        var endpoint = SshHosts.FirstOrDefault(host => host.Id == hostId);
        if (endpoint is not null)
        {
            SshHosts.Remove(endpoint);
            EndpointsChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    internal void ReportNotice(string title, string? detail)
    {
        SetNotice(() => FormatNotice(title, detail));
    }

    internal void ReportUploadResult(UploadEnqueueResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        SetNotice(() =>
        {
            var notice = UploadText.Describe(
                result.Tasks.Count,
                result.Skipped);
            return FormatNotice(notice.Title, notice.Detail);
        });
    }

    internal void ReportUploadFailure()
    {
        SetNotice(() => UploadText.Failed);
    }

    private void ReportRemoteBatchResult(
        RemoteBatchEnqueueResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        var notice = RemoteBatchText.Describe(result);
        if (notice is not null)
        {
            ReportNotice(notice.Title, notice.Detail);
        }
    }

    internal void ReportUploadInvalidSource()
    {
        SetNotice(() =>
            FormatNotice(
                UploadText.InvalidSource,
                UploadText.SelectSource));
    }

    internal void ReportLocalizedNotice(
        LocalizedMessage title,
        string? detail)
    {
        SetNotice(() => FormatNotice(title.Text, detail));
    }

    internal async Task ReportRemoteSessionOpenedAsync(
        HostProfile host,
        CancellationToken cancellationToken)
    {
        var handler = RemoteSessionOpenedAsync;
        if (handler is null)
        {
            return;
        }

        try
        {
            await handler(host, cancellationToken).ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            ReportLocalizedNotice(
                new LocalizedMessage(
                    "ConnectionRecordError",
                    exception.Message),
                null);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await DisposeCoreOnUiThreadAsync().ConfigureAwait(false);
    }

    private async Task DisposeCoreOnUiThreadAsync()
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            await DisposeCoreAsync().ConfigureAwait(true);
            return;
        }

        var completion = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        Dispatcher.UIThread.Post(
            async () =>
            {
                try
                {
                    await DisposeCoreAsync().ConfigureAwait(true);
                    completion.TrySetResult();
                }
                catch (Exception exception)
                {
                    completion.TrySetException(exception);
                }
            },
            DispatcherPriority.Send);
        await completion.Task.ConfigureAwait(false);
    }

    private async Task DisposeCoreAsync()
    {
        List<Exception>? errors = null;
        if (_transferQueue is not null)
        {
            _transferQueue.TaskChanged -= OnTransferTaskChanged;
            _transferQueue = null;
        }

        _transferInteraction = null;
        _uploadCoordinator = null;
        foreach (var pane in Panes)
        {
            DetachTransferTracking(pane);
        }

        Task[] closingPanes;
        lock (_closingPanesLock)
        {
            closingPanes = _closingPanes.ToArray();
        }

        foreach (var closing in closingPanes)
        {
            try
            {
                await closing.ConfigureAwait(true);
            }
            catch (Exception exception)
            {
                (errors ??= []).Add(exception);
            }
        }

        foreach (var pane in Panes.ToArray())
        {
            try
            {
                await pane.DisposeAsync().ConfigureAwait(true);
            }
            catch (Exception exception)
            {
                (errors ??= []).Add(exception);
            }
        }

        Panes.Clear();
        if (errors is not null)
        {
            throw new AggregateException("One or more SFTP panes could not close.", errors);
        }
    }

    private async Task ClosePaneCoreAsync(SftpPaneViewModel pane)
    {
        try
        {
            await pane.DisposeAsync().ConfigureAwait(true);
        }
        catch (Exception)
        {
            ReportLocalizedNotice(
                new LocalizedMessage("SftpCloseSessionFailed"),
                null);
        }
    }

    private void AttachTransferTracking(SftpPaneViewModel pane)
    {
        pane.PropertyChanged += OnPaneTransferStateChanged;
    }

    private void DetachTransferTracking(SftpPaneViewModel pane)
    {
        pane.PropertyChanged -= OnPaneTransferStateChanged;
    }

    private void OnPaneTransferStateChanged(
        object? sender,
        System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (Volatile.Read(ref _disposed) != 0 ||
            e.PropertyName is not
                (nameof(SftpPaneViewModel.State) or
                 nameof(SftpPaneViewModel.Host) or
                 nameof(SftpPaneViewModel.CurrentPath)))
        {
            return;
        }

        TransferDestinationsChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnTransferTaskChanged(
        object? sender,
        TransferTaskChangedEventArgs e)
    {
        if (e.IsProgress || e.Change != TransferChangeKind.Updated || !e.Task.IsFinished ||
            e.Task.State != TransferState.Succeeded ||
            Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        var local = e.Task.Direction == TransferDirection.Download;
        var hostId = local ? null : e.Task.DestinationHostId;
        var directory = SftpPathRules.GetParent(e.Task.DestinationPath,
            local ? _localFileSystem.PathStyle : FilePathStyle.Posix);
        if (directory is null || (!local && hostId is null))
        {
            return;
        }

        lock (_refreshLock)
        {
            _pendingDirectories.Add((hostId, directory));
            if (_refreshScheduled)
            {
                return;
            }

            _refreshScheduled = true;
        }

        Dispatcher.UIThread.Post(_refreshTransfers, DispatcherPriority.Background);
    }

    private async Task RefreshTransferPanesAsync()
    {
        while (Volatile.Read(ref _disposed) == 0)
        {
            lock (_refreshLock)
            {
                if (_pendingDirectories.Count == 0)
                {
                    _refreshScheduled = false;
                    return;
                }

                (_pendingDirectories, _refreshingDirectories) = (_refreshingDirectories, _pendingDirectories);
            }

            _refreshPanes.AddRange(Panes);
            foreach (var pane in _refreshPanes)
            {
                if (!pane.IsReady || pane.IsNavigating || !Panes.Contains(pane) ||
                    !MatchesDestination(pane))
                {
                    continue;
                }

                try
                {
                    await pane.ReloadAsync().ConfigureAwait(true);
                }
                catch (Exception)
                {
                    ReportLocalizedNotice(new LocalizedMessage("SftpReadDirectoryFailed"), null);
                }
            }

            _refreshPanes.Clear();
            _refreshingDirectories.Clear();
        }
    }

    private bool MatchesDestination(SftpPaneViewModel pane)
    {
        var windows = pane.IsLocal && _localFileSystem.PathStyle == FilePathStyle.Windows;
        var comparison = windows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var separator = windows ? '\\' : '/';
        var path = pane.CurrentPath.AsSpan().TrimEnd(separator);
        foreach (var (hostId, directory) in _refreshingDirectories)
        {
            if (pane.Host?.Id == hostId && path.Equals(directory.AsSpan().TrimEnd(separator), comparison))
            {
                return true;
            }
        }

        return false;
    }

    protected override void RefreshLocalizedProperties()
    {
        base.RefreshLocalizedProperties();
        OnPropertyChanged(nameof(Notice));
        OnPropertyChanged(nameof(HasNotice));
    }

    private void SetNotice(Func<string>? notice)
    {
        _notice = notice;
        OnPropertyChanged(nameof(Notice));
        OnPropertyChanged(nameof(HasNotice));
    }

    private static string FormatNotice(string title, string? detail) =>
        string.IsNullOrWhiteSpace(detail)
            ? title
            : $"{title}\n{detail}";

    private static string GetDefaultLocalPath()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(home) &&
            Path.IsPathFullyQualified(home) &&
            Directory.Exists(home))
        {
            return Path.GetFullPath(home);
        }

        var root = Path.GetPathRoot(Environment.CurrentDirectory);
        if (!string.IsNullOrWhiteSpace(root))
        {
            return root;
        }

        throw new InvalidOperationException("No readable local root was found.");
    }

    internal sealed record LocalTransferSelection(
        SftpPaneViewModel Source,
        HostProfile SourceHost,
        int SourceGeneration,
        string SourceDirectory,
        SftpPaneViewModel Destination,
        string DestinationDirectory,
        IReadOnlyList<LocalTransferFile> Files);

    internal sealed record LocalTransferFile(
        string Name,
        long Size,
        DateTimeOffset? LastWriteTimeUtc);

    internal sealed record RemoteTransferSelection(
        SftpPaneViewModel Source,
        FileOperationContext SourceContext,
        SftpPaneViewModel Destination,
        FileOperationContext DestinationContext);
}
