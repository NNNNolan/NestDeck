using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using NestDeck.Core.Connections;
using NestDeck.Core.Files;
using NestDeck.Core.Hosts;
using NestDeck.Services.Files;
using NestDeck.Services.Transfers;
using NestDeck.Sftp;
using NestDeck.Models.Sftp;
using NestDeck.Resources;
using NestDeck.ViewModels.Sessions;
using NestDeck.Transfers;

namespace NestDeck.ViewModels.Sftp;

public enum SftpPaneState
{
    Pending,
    Loading,
    Ready,
    Failed,
}

public sealed partial class SftpPaneViewModel : LocalizedObservableObject, IAsyncDisposable
{
    private readonly SftpPaneLocalAccess _localAccess;
    private readonly ISftpConnectionFactory _sftpFactory;
    private readonly Func<Guid, CancellationToken, Task<HostProfile?>>? _reloadHost;
    private readonly Func<HostProfile, CancellationToken, Task>? _remoteOpenedAsync;
    private readonly Action<string, string?>? _reportNotice;
    private readonly Action<LocalizedMessage, string?>? _reportLocalizedNotice;
    private readonly SftpFileOperations? _fileOperations;
    private readonly List<string> _history = [];
    private readonly List<SftpFileItemViewModel> _allFiles = [];
    private readonly SemaphoreSlim _remoteGate = new(1, 1);
    private CancellationTokenSource _remoteCancellation = new();
    private CancellationTokenSource? _operationCancellation;
    private CancellationTokenSource? _deleteCancellation;
    private TaskCompletionSource? _operationCompletion;
    private ISftpDirectorySession? _remoteSession;
    private int _historyIndex = -1;
    private int _revision;
    private int _navigationRevision;
    private int _remoteGeneration;
    private int _navigationTransitionCount;
    private int _disposed;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPending))]
    [NotifyPropertyChangedFor(nameof(IsLoading))]
    [NotifyPropertyChangedFor(nameof(ShowFileTable))]
    [NotifyPropertyChangedFor(nameof(ShowProgress))]
    [NotifyPropertyChangedFor(nameof(IsReady))]
    [NotifyPropertyChangedFor(nameof(HasError))]
    [NotifyPropertyChangedFor(nameof(IsLocal))]
    [NotifyPropertyChangedFor(nameof(HeaderTitle))]
    [NotifyPropertyChangedFor(nameof(CanRetry))]
    private SftpPaneState _state = SftpPaneState.Pending;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRemote))]
    [NotifyPropertyChangedFor(nameof(IsLocal))]
    [NotifyPropertyChangedFor(nameof(UsesRemoteColumns))]
    [NotifyPropertyChangedFor(nameof(HeaderTitle))]
    [NotifyPropertyChangedFor(nameof(HeaderDetail))]
    [NotifyPropertyChangedFor(nameof(CanRetry))]
    private HostProfile? _host;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayPath))]
    [NotifyPropertyChangedFor(nameof(CanRetry))]
    private string _currentPath = string.Empty;

    [ObservableProperty]
    private IReadOnlyList<SftpBreadcrumb> _breadcrumbs = [];

    private LocalizedMessage _loadingMessage = new("SftpReadingDirectory");
    private LocalizedMessage _emptyMessage = new("SftpDirectoryEmpty");
    private SftpErrorInfo? _error;

    [ObservableProperty]
    private string _errorPath = string.Empty;

    [ObservableProperty]
    private bool _canGoBack;

    [ObservableProperty]
    private bool _canGoForward;

    [ObservableProperty]
    private bool _canGoUp;

    [ObservableProperty]
    private string _filterText = string.Empty;

    [ObservableProperty]
    private int _selectedCount;

    internal SftpPaneViewModel(SftpBrowserViewModel owner)
    {
        ArgumentNullException.ThrowIfNull(owner);
        _localAccess = new SftpPaneLocalAccess.Available(owner);
        _sftpFactory = owner.SftpFactory;
        _remoteOpenedAsync = owner.ReportRemoteSessionOpenedAsync;
        _reportNotice = owner.ReportNotice;
        _reportLocalizedNotice = owner.ReportLocalizedNotice;
        _fileOperations = owner.FileOperations;
        InitializeSelection();
    }

    internal SftpPaneViewModel(
        ISftpConnectionFactory sftpFactory,
        Action<string, string?> reportNotice,
        SftpFileOperations? fileOperations = null)
    {
        _localAccess = new SftpPaneLocalAccess.Unavailable();
        _sftpFactory = sftpFactory ??
            throw new ArgumentNullException(nameof(sftpFactory));
        _remoteOpenedAsync = null;
        _reportNotice = reportNotice ??
            throw new ArgumentNullException(nameof(reportNotice));
        _reportLocalizedNotice = null;
        _fileOperations = fileOperations;
        InitializeSelection();
    }

    internal SftpPaneViewModel(
        ISftpConnectionFactory sftpFactory,
        Action<LocalizedMessage, string?> reportNotice,
        SftpFileOperations? fileOperations = null,
        Func<Guid, CancellationToken, Task<HostProfile?>>? reloadHost = null)
    {
        _localAccess = new SftpPaneLocalAccess.Unavailable();
        _reloadHost = reloadHost;
        _sftpFactory = sftpFactory ??
            throw new ArgumentNullException(nameof(sftpFactory));
        _remoteOpenedAsync = null;
        _reportNotice = null;
        _reportLocalizedNotice = reportNotice ??
            throw new ArgumentNullException(nameof(reportNotice));
        _fileOperations = fileOperations;
        InitializeSelection();
    }

    private void InitializeSelection()
    {
        SelectedItems.CollectionChanged += (_, _) =>
        {
            SelectedCount = SelectedItems.Count;
        };
    }

    private IReadOnlyList<SftpFileItemViewModel> _visibleFiles = [];

    public IReadOnlyList<SftpFileItemViewModel> VisibleFiles
    {
        get => _visibleFiles;
        private set => SetProperty(ref _visibleFiles, value);
    }

    internal int RemoteGeneration => Volatile.Read(ref _remoteGeneration);

    internal CancellationToken RemoteSessionToken => _remoteCancellation.Token;

    internal string? RemoteWorkingDirectory => _remoteSession is { IsConnected: true } session
        ? session.WorkingDirectory
        : null;

    internal int NavigationRevision =>
        Volatile.Read(ref _navigationRevision);

    public bool IsNavigating =>
        Volatile.Read(ref _navigationTransitionCount) != 0;

    internal Guid InstanceId { get; } = Guid.NewGuid();

    internal bool CanMutateFiles =>
        _fileOperations is not null &&
        Host is not null &&
        !IsNavigating &&
        _remoteSession is { IsConnected: true } session &&
        _fileOperations.Supports(session);

    public ObservableCollection<SftpFileItemViewModel> SelectedItems { get; } = [];

    internal IEnumerable<SftpFileItemViewModel> CurrentDirectories =>
        _allFiles.Where(file => file.IsDirectory);

    public SshConnectionInteractionViewModel Interaction { get; } = new();

    public bool IsPending => State == SftpPaneState.Pending;

    public bool IsLoading => State == SftpPaneState.Loading;

    public bool IsReady => State == SftpPaneState.Ready;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowFileTable))]
    [NotifyPropertyChangedFor(nameof(ShowProgress))]
    [NotifyPropertyChangedFor(nameof(LoadingMessage))]
    [NotifyPropertyChangedFor(nameof(CanCancelDelete))]
    [NotifyPropertyChangedFor(nameof(IsDeleting))]
    private string? _deleteProgress;

    public bool ShowFileTable => IsReady && DeleteProgress is null;

    public bool ShowProgress => IsLoading || DeleteProgress is not null;

    public bool IsDeleting => DeleteProgress is not null;

    public bool CanCancelDelete => _deleteCancellation is { IsCancellationRequested: false };

    public void CancelDelete()
    {
        _deleteCancellation?.Cancel();
        OnPropertyChanged(nameof(CanCancelDelete));
        if (DeleteProgress is not null)
        {
            DeleteProgress = Strings.Get("SftpDeleteCanceling");
        }
    }

    public bool HasError => State == SftpPaneState.Failed;

    public bool IsRemote => Host is not null;

    public bool IsLocal => Host is null && State != SftpPaneState.Pending;

    public bool UsesRemoteColumns => Host is not null;

    public bool CanRetry =>
        HasError &&
        (Host is not null || !string.IsNullOrWhiteSpace(CurrentPath));

    public string LoadingMessage => DeleteProgress ?? _loadingMessage.Text;

    public string ErrorTitle => _error?.Title ?? string.Empty;

    public string ErrorMessage => _error?.Message ?? string.Empty;

    public string? ErrorDetail => _error?.Detail;

    public string EmptyMessage => _emptyMessage.Text;

    public string HeaderTitle => IsPending
        ? SftpText.ChooseEndpoint
        : Host?.Name ?? SftpText.Local;

    public string HeaderDetail => Host is null
        ? string.Empty
        : FormatEndpoint(Host);

    public string DisplayPath => CurrentPath;

    private FilePathStyle PathStyle =>
        Host is null && _localAccess is SftpPaneLocalAccess.Available local
            ? local.Owner.LocalFileSystem.PathStyle
            : FilePathStyle.Posix;

    internal FileOperationContext CaptureFileOperationContext()
    {
        var host = Host is { } currentHost
            ? currentHost with
            {
                Tags = currentHost.Tags?.ToArray() ?? [],
            }
            : null;
        return new FileOperationContext(
            InstanceId,
            host,
            RemoteGeneration,
            NavigationRevision,
            CurrentPath,
            SelectedItems
                .Where(VisibleFiles.Contains)
                .Select(static file => file.Entry)
                .ToArray());
    }

    internal void SelectFileForContextMenu(SftpFileItemViewModel file)
    {
        ArgumentNullException.ThrowIfNull(file);
        if (SelectedItems.Contains(file))
        {
            return;
        }

        ClearSelectedItems();
        SelectedItems.Add(file);
    }

    internal void ClearSelectionForContextMenu()
    {
        ClearSelectedItems();
    }

    internal bool IsFileOperationContextCurrent(
        FileOperationContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (Volatile.Read(ref _disposed) != 0 ||
            IsNavigating ||
            context.PaneId != InstanceId ||
            context.RemoteGeneration != RemoteGeneration ||
            context.NavigationRevision != NavigationRevision ||
            !string.Equals(
                context.SourceDirectory,
                CurrentPath,
                StringComparison.Ordinal) ||
            !IsReady)
        {
            return false;
        }

        if (context.Host is null)
        {
            return Host is null;
        }

        return Host is { } host &&
               host.Id == context.Host.Id &&
               HostIdentityComparer.AreSameEndpoint(host, context.Host);
    }

    internal async Task<RemoteFileBatchPlan?> PlanRemoteBatchAsync(
        RemoteFileBatchPlanner planner,
        FileOperationContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(planner);
        ArgumentNullException.ThrowIfNull(context);
        if (!IsFileOperationContextCurrent(context) ||
            context.Host is null ||
            !context.HasFileOrDirectoryItems ||
            _remoteSession is not
            {
                IsConnected: true,
            } session ||
            session is not IFileStorage
            {
                PathStyle: FilePathStyle.Posix,
            } storage)
        {
            return null;
        }

        var generation = _remoteGeneration;
        var generationToken = _remoteCancellation.Token;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            generationToken);
        await _remoteGate.WaitAsync(linked.Token).ConfigureAwait(true);
        try
        {
            EnsureRemoteSessionCurrent(session, generation, linked.Token);
            if (!IsFileOperationContextCurrent(context))
            {
                return null;
            }

            var plan = await planner
                .PlanAsync(
                    storage,
                    context.SourceDirectory,
                    context.Items,
                    linked.Token)
                .ConfigureAwait(true);
            if (!IsFileOperationContextCurrent(context))
            {
                return null;
            }

            EnsureRemoteSessionCurrent(session, generation, linked.Token);
            return plan;
        }
        finally
        {
            _remoteGate.Release();
        }
    }

    internal bool IsFileOperationResultContextCurrent(
        FileOperationContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (Volatile.Read(ref _disposed) != 0 ||
            context.PaneId != InstanceId ||
            context.RemoteGeneration != RemoteGeneration ||
            !string.Equals(
                context.SourceDirectory,
                CurrentPath,
                StringComparison.Ordinal))
        {
            return false;
        }

        if (context.Host is null)
        {
            return Host is null;
        }

        return Host is { } host &&
               host.Id == context.Host.Id &&
               HostIdentityComparer.AreSameEndpoint(host, context.Host);
    }

    internal async Task<FileEntry?> ReloadFileOperationEntryAsync(
        FileOperationContext context,
        FileEntry target,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(target);
        if (!IsFileOperationContextCurrent(context))
        {
            return null;
        }

        FileEntry? entry;
        if (Host is null)
        {
            entry = await RequireLocalOwner()
                .LocalFileSystem
                .GetEntryAsync(target.Path, cancellationToken)
                .ConfigureAwait(true);
        }
        else
        {
            var entries = await ListDirectoryAsync(
                    context.SourceDirectory,
                    cancellationToken)
                .ConfigureAwait(true);
            entry = entries.FirstOrDefault(candidate =>
                string.Equals(
                    candidate.Path,
                    target.Path,
                    StringComparison.Ordinal));
        }

        if (!IsFileOperationContextCurrent(context))
        {
            return null;
        }

        return entry is not null &&
               string.Equals(
                   entry.Path,
                   target.Path,
                   StringComparison.Ordinal) &&
               entry.Kind == target.Kind
            ? entry
            : null;
    }

    internal bool CanCreateFolder(FileOperationContext context)
    {
        if (!IsFileOperationContextCurrent(context) ||
            !IsReady ||
            IsNavigating ||
            string.IsNullOrWhiteSpace(CurrentPath))
        {
            return false;
        }

        if (Host is null)
        {
            return _localAccess is SftpPaneLocalAccess.Available available &&
                available.Owner.LocalFileStorage is not null;
        }

        return _fileOperations is { } operations &&
            _remoteSession is { IsConnected: true } session &&
            operations.Supports(session);
    }

    internal Task<SftpOperationResult?> CreateAiFolderAsync(
        FileOperationContext context,
        FileEntry selectedDirectory,
        string name,
        Func<bool> isViewCurrent,
        CancellationToken cancellationToken)
    {
        if (context.Items is not [{ Kind: FileEntryKind.Directory } item] ||
            item != selectedDirectory)
        {
            return Task.FromResult<SftpOperationResult?>(null);
        }

        return CreateFolderAsync(
            context, name, cancellationToken, isViewCurrent, selectedDirectory.Path);
    }

    internal async Task<SftpOperationResult?> CreateFolderAsync(
        FileOperationContext context,
        string name,
        CancellationToken cancellationToken = default,
        Func<bool>? isViewCurrent = null,
        string? parentDirectory = null)
    {
        EnsureUiThread();
        ArgumentNullException.ThrowIfNull(context);
        if (Volatile.Read(ref _disposed) != 0 ||
            !CanCreateFolder(context) ||
            !IsViewCurrent(isViewCurrent))
        {
            return null;
        }

        IFileStorage storage;
        ISftpDirectorySession? session = null;
        SftpFileOperations? remoteOperations = null;
        if (Host is null)
        {
            if (_localAccess is not SftpPaneLocalAccess.Available available ||
                available.Owner.LocalFileStorage is not { } localStorage)
            {
                return null;
            }

            storage = localStorage;
        }
        else
        {
            session = _remoteSession;
            if (session is not IFileStorage
                {
                    PathStyle: FilePathStyle.Posix,
                } remoteStorage)
            {
                return null;
            }

            storage = remoteStorage;
            remoteOperations = _fileOperations;
            if (remoteOperations is null)
            {
                return null;
            }
        }

        string targetPath;
        try
        {
            FilePathRules.ValidateLeafName(name);
            targetPath = FilePathRules.Combine(
                parentDirectory ?? context.SourceDirectory,
                name,
                storage.PathStyle);
        }
        catch (ArgumentException)
        {
            return FolderResult(
                name,
                SftpOperationItemState.Failed,
                SftpFileOperationFailure.NotSupported);
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            _remoteCancellation.Token);
        var enterGate = session is not null;
        if (enterGate)
        {
            await _remoteGate.WaitAsync(linked.Token).ConfigureAwait(true);
        }

        var state = SftpOperationItemState.Failed;
        SftpFileOperationFailure? failure = null;
        var resultName = name;
        try
        {
            if (!CanCreateFolder(context) ||
                !IsViewCurrent(isViewCurrent) ||
                session is { IsConnected: false } ||
                session is not null &&
                !ReferenceEquals(_remoteSession, session))
            {
                return null;
            }

            if (session is not null && remoteOperations is not null)
            {
                var created = await remoteOperations
                    .CreateDirectoryAsync(
                        session,
                        parentDirectory ?? context.SourceDirectory,
                        name,
                        linked.Token)
                    .ConfigureAwait(true);
                state = SftpOperationItemState.Succeeded;
                resultName = created.Name;
            }
            else
            {
                var existing = await storage.GetEntryAsync(
                        targetPath,
                        linked.Token)
                    .ConfigureAwait(true);
                if (existing is not null)
                {
                    state = SftpOperationItemState.Failed;
                    failure = SftpFileOperationFailure.Conflict;
                }
                else
                {
                    try
                    {
                        await storage.EnsureDirectoryAsync(
                                targetPath,
                                linked.Token)
                            .ConfigureAwait(true);
                    }
                    catch (RemoteFileException exception)
                    {
                        state = SftpOperationItemState.Failed;
                        failure = MapFailure(exception.Error);
                    }
                    catch (OperationCanceledException)
                    {
                        state = SftpOperationItemState.Failed;
                        failure = SftpFileOperationFailure.PublishUnconfirmed;
                    }
                    catch (ObjectDisposedException)
                    {
                        state = SftpOperationItemState.Failed;
                        failure = SftpFileOperationFailure.Disconnected;
                    }
                    catch (ArgumentException)
                    {
                        state = SftpOperationItemState.Failed;
                        failure = SftpFileOperationFailure.NotSupported;
                    }
                    catch (Exception)
                    {
                        state = SftpOperationItemState.Failed;
                        failure = SftpFileOperationFailure.PublishUnconfirmed;
                    }

                    if (failure is null)
                    {
                        try
                        {
                            var created = await storage.GetEntryAsync(
                                    targetPath,
                                    linked.Token)
                                .ConfigureAwait(true);
                            if (created is
                                {
                                    Kind: FileEntryKind.Directory,
                                } createdDirectory &&
                                string.Equals(
                                    createdDirectory.Path,
                                    targetPath,
                                    StringComparison.Ordinal))
                            {
                                state = SftpOperationItemState.Succeeded;
                                resultName = createdDirectory.Name;
                            }
                            else
                            {
                                state = SftpOperationItemState.Failed;
                                failure = SftpFileOperationFailure.PublishUnconfirmed;
                            }
                        }
                        catch (OperationCanceledException)
                        {
                            state = SftpOperationItemState.Failed;
                            failure = SftpFileOperationFailure.PublishUnconfirmed;
                        }
                        catch (RemoteFileException exception)
                        {
                            state = SftpOperationItemState.Failed;
                            failure = MapFailure(exception.Error);
                        }
                        catch (Exception)
                        {
                            state = SftpOperationItemState.Failed;
                            failure = SftpFileOperationFailure.PublishUnconfirmed;
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            state = SftpOperationItemState.Failed;
            failure = SftpFileOperationFailure.Canceled;
        }
        catch (RemoteFileException exception)
        {
            state = SftpOperationItemState.Failed;
            failure = MapFailure(exception.Error);
        }
        catch (ObjectDisposedException)
        {
            state = SftpOperationItemState.Failed;
            failure = SftpFileOperationFailure.Disconnected;
        }
        catch (Exception)
        {
            state = SftpOperationItemState.Failed;
            failure = SftpFileOperationFailure.PublishUnconfirmed;
        }
        finally
        {
            if (enterGate)
            {
                _remoteGate.Release();
            }
        }

        var result = FolderResult(resultName, state, failure);
        if (state == SftpOperationItemState.Succeeded &&
            IsFileOperationContextCurrent(context) &&
            IsViewCurrent(isViewCurrent))
        {
            await ReloadCurrentAsync(CancellationToken.None)
                .ConfigureAwait(true);
            if (State != SftpPaneState.Ready)
            {
                result = result with { RefreshFailed = true };
            }
        }

        return result;
    }

    private static SftpOperationResult FolderResult(
        string name,
        SftpOperationItemState state,
        SftpFileOperationFailure? failure) =>
        new([
            new SftpOperationItemResult(
                name,
                null,
                state,
                failure),
        ]);

    internal async Task<SftpOperationResult?> DeleteFileOperationAsync(
        FileOperationContext context,
        CancellationToken cancellationToken = default,
        Func<bool>? isViewCurrent = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (DeleteProgress is not null || !context.HasFileOrDirectoryItems || !IsFileOperationContextCurrent(context))
        {
            return null;
        }

        var deleted = 0;
        var index = 0;
        string? deletingPath = null;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _remoteCancellation.Token);
        _deleteCancellation = cancellation;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        timer.Tick += (_, _) => UpdateProgress();
        UpdateProgress();
        timer.Start();
        try
        {
            var result = await ExecuteFileOperationAsync(
                context,
                async (operations, session, file, token) =>
                {
                    index++;
                    await operations
                        .DeleteFileAsync(
                            session,
                            context.SourceDirectory,
                            file,
                            token,
                            _ => Interlocked.Increment(ref deleted),
                            path => Volatile.Write(ref deletingPath, path))
                        .ConfigureAwait(false);
                    return new SftpOperationItemResult(
                        file.Name,
                        null,
                        SftpOperationItemState.Succeeded,
                        null);
                },
                cancellation.Token,
                isViewCurrent)
                .ConfigureAwait(true);
            if (result is not null && result.ConfirmedCount == 0 &&
                (Volatile.Read(ref deleted) > 0 || cancellation.IsCancellationRequested || result.UnconfirmedCount > 0) &&
                IsFileOperationContextCurrent(context) && IsViewCurrent(isViewCurrent))
            {
                await ReloadCurrentAsync(CancellationToken.None);
                if (!IsReady)
                {
                    result = result with { RefreshFailed = true };
                }
            }
            return result is null ? null : result with { WasCanceled = cancellation.IsCancellationRequested };
        }
        finally
        {
            timer.Stop();
            _deleteCancellation = null;
            DeleteProgress = null;
        }

        void UpdateProgress()
        {
            var current = Math.Max(index, 1);
            DeleteProgress = cancellation.IsCancellationRequested ? Strings.Get("SftpDeleteCanceling")
                : Strings.Format("SftpDeleteProgress", current, context.Items.Count,
                    Volatile.Read(ref deletingPath) ?? context.Items[current - 1].Path, Volatile.Read(ref deleted));
        }
    }

    internal async Task<SftpOperationResult?> CopyFileOperationAsync(
        FileOperationContext context,
        string destinationDirectory,
        CancellationToken cancellationToken = default,
        Func<bool>? isViewCurrent = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationDirectory);
        return await ExecuteFileOperationAsync(
                context,
                async (operations, session, file, token) =>
                {
                    var copied = await operations
                        .CopyFileAsync(
                            session,
                            context.SourceDirectory,
                            file,
                            destinationDirectory,
                            progress: null,
                            token)
                        .ConfigureAwait(false);
                    return new SftpOperationItemResult(
                        file.Name,
                        FilePathRules.GetFileName(
                            copied.DestinationPath,
                            FilePathStyle.Posix),
                        SftpOperationItemState.Succeeded,
                        null);
                },
                cancellationToken,
                isViewCurrent)
            .ConfigureAwait(true);
    }

    internal async Task<SftpOperationResult?> RenameFileOperationAsync(
        FileOperationContext context,
        string newName,
        CancellationToken cancellationToken = default,
        Func<bool>? isViewCurrent = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentException.ThrowIfNullOrWhiteSpace(newName);
        if (!context.HasSingleItem)
        {
            return null;
        }

        return await ExecuteFileOperationAsync(
                context,
                async (operations, session, file, token) =>
                {
                    var renamed = await operations
                        .RenameFileAsync(
                            session,
                            context.SourceDirectory,
                            file,
                            newName,
                            token)
                        .ConfigureAwait(false);
                    return new SftpOperationItemResult(
                        file.Name,
                        renamed.Name,
                        SftpOperationItemState.Succeeded,
                        null);
                },
                cancellationToken,
                isViewCurrent)
            .ConfigureAwait(true);
    }

    private async Task<SftpOperationResult?> ExecuteFileOperationAsync(
        FileOperationContext context,
        Func<
            SftpFileOperations,
            ISftpDirectorySession,
            FileEntry,
            CancellationToken,
            ValueTask<SftpOperationItemResult>> itemOperation,
        CancellationToken cancellationToken,
        Func<bool>? isViewCurrent)
    {
        EnsureUiThread();
        ArgumentNullException.ThrowIfNull(itemOperation);
        if (_fileOperations is not { } operations ||
            _remoteSession is not { } session ||
            Host is null ||
            !operations.Supports(session) ||
            !IsFileOperationContextCurrent(context))
        {
            return null;
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            _remoteCancellation.Token);
        await _remoteGate.WaitAsync(linked.Token).ConfigureAwait(true);
        SftpOperationResult result;
        try
        {
            if (Volatile.Read(ref _disposed) != 0 ||
                !IsFileOperationContextCurrent(context) ||
                !ReferenceEquals(_remoteSession, session) ||
                !session.IsConnected ||
                !IsViewCurrent(isViewCurrent))
            {
                return null;
            }

            var items = new List<SftpOperationItemResult>(context.Items.Count);
            for (var index = 0; index < context.Items.Count; index++)
            {
                if (GetFileOperationStopFailure(
                        context,
                        session,
                        isViewCurrent,
                        linked.Token) is { } stopFailure)
                {
                    AddNotExecuted(
                        items,
                        context.Items,
                        index,
                        stopFailure);
                    break;
                }

                var file = context.Items[index];
                try
                {
                    items.Add(await ExecuteFileOperationItemAsync(
                            operations,
                            session,
                            file,
                            itemOperation,
                            linked.Token)
                        .ConfigureAwait(true));
                }
                catch (OperationCanceledException)
                {
                    AddNotExecuted(
                        items,
                        context.Items,
                        index,
                        GetFileOperationStopFailure(
                            context,
                            session,
                            isViewCurrent,
                            linked.Token)
                        ?? SftpFileOperationFailure.Canceled);
                    break;
                }
            }

            result = new SftpOperationResult(items);
        }
        finally
        {
            _remoteGate.Release();
        }

        if (result.ConfirmedCount > 0 &&
            IsFileOperationContextCurrent(context) &&
            IsViewCurrent(isViewCurrent))
        {
            await ReloadCurrentAsync(CancellationToken.None).ConfigureAwait(true);
            if (State != SftpPaneState.Ready)
            {
                result = result with { RefreshFailed = true };
            }
        }

        return result;
    }

    private SftpFileOperationFailure? GetFileOperationStopFailure(
        FileOperationContext context,
        ISftpDirectorySession session,
        Func<bool>? isViewCurrent,
        CancellationToken cancellationToken)
    {
        var contextCurrent = IsFileOperationContextCurrent(context);
        var viewCurrent = IsViewCurrent(isViewCurrent);
        if (Volatile.Read(ref _disposed) != 0 ||
            !contextCurrent ||
            !viewCurrent ||
            !ReferenceEquals(_remoteSession, session))
        {
            return SftpFileOperationFailure.ContextExpired;
        }

        if (!session.IsConnected)
        {
            return SftpFileOperationFailure.Disconnected;
        }

        return cancellationToken.IsCancellationRequested
            ? SftpFileOperationFailure.Canceled
            : null;
    }

    private static bool IsViewCurrent(Func<bool>? isViewCurrent)
    {
        if (isViewCurrent is null)
        {
            return true;
        }

        EnsureUiThread();
        return isViewCurrent();
    }

    private static void AddNotExecuted(
        List<SftpOperationItemResult> items,
        IReadOnlyList<FileEntry> files,
        int startIndex,
        SftpFileOperationFailure failure)
    {
        for (var index = startIndex; index < files.Count; index++)
        {
            items.Add(new SftpOperationItemResult(
                files[index].Name,
                null,
                SftpOperationItemState.NotExecuted,
                failure));
        }
    }

    private static async ValueTask<SftpOperationItemResult> ExecuteFileOperationItemAsync(
        SftpFileOperations operations,
        ISftpDirectorySession session,
        FileEntry file,
        Func<
            SftpFileOperations,
            ISftpDirectorySession,
            FileEntry,
            CancellationToken,
            ValueTask<SftpOperationItemResult>> itemOperation,
        CancellationToken cancellationToken)
    {
        try
        {
            return await itemOperation(
                    operations,
                    session,
                    file,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (FileCopyException exception)
        {
            return Failed(file, MapFailure(exception.Failure));
        }
        catch (RemoteFileException exception)
        {
            return Failed(file, MapFailure(exception.Error));
        }
        catch (HostConnectionException exception)
        {
            return Failed(
                file,
                exception.Error == HostConnectionError.Disconnected
                    ? SftpFileOperationFailure.Disconnected
                    : SftpFileOperationFailure.ConnectionFailed);
        }
        catch (ObjectDisposedException)
        {
            return Failed(file, SftpFileOperationFailure.Disconnected);
        }
        catch (ArgumentException)
        {
            return Failed(file, SftpFileOperationFailure.NotSupported);
        }
        catch (Exception)
        {
            return Failed(file, SftpFileOperationFailure.Unknown);
        }
    }

    private static SftpOperationItemResult Failed(
        FileEntry file,
        SftpFileOperationFailure failure) =>
        new(
            file.Name,
            null,
            SftpOperationItemState.Failed,
            failure);

    private static SftpFileOperationFailure MapFailure(
        FileCopyFailure failure) =>
        failure switch
        {
            FileCopyFailure.SourceMissing =>
                SftpFileOperationFailure.SourceMissing,
            FileCopyFailure.SourceNotFile =>
                SftpFileOperationFailure.SourceNotFile,
            FileCopyFailure.SourceMetadataUnavailable =>
                SftpFileOperationFailure.SourceChanged,
            FileCopyFailure.SourceChanged =>
                SftpFileOperationFailure.SourceChanged,
            FileCopyFailure.DestinationMissing =>
                SftpFileOperationFailure.DestinationMissing,
            FileCopyFailure.DestinationNotDirectory =>
                SftpFileOperationFailure.DestinationNotDirectory,
            FileCopyFailure.Conflict =>
                SftpFileOperationFailure.DestinationConflict,
            FileCopyFailure.PublishUnconfirmed =>
                SftpFileOperationFailure.PublishUnconfirmed,
            FileCopyFailure.PublishVerificationFailed =>
                SftpFileOperationFailure.PublishVerificationFailed,
            FileCopyFailure.CleanupFailed =>
                SftpFileOperationFailure.CleanupFailed,
            _ => SftpFileOperationFailure.Unknown,
        };

    private static SftpFileOperationFailure MapFailure(
        RemoteFileError error) =>
        error switch
        {
            RemoteFileError.NotFound =>
                SftpFileOperationFailure.PathMissing,
            RemoteFileError.PermissionDenied =>
                SftpFileOperationFailure.PermissionDenied,
            RemoteFileError.Conflict =>
                SftpFileOperationFailure.Conflict,
            RemoteFileError.Disconnected =>
                SftpFileOperationFailure.Disconnected,
            RemoteFileError.Unsupported =>
                SftpFileOperationFailure.NotSupported,
            RemoteFileError.Unconfirmed =>
                SftpFileOperationFailure.PublishUnconfirmed,
            RemoteFileError.Cancelled =>
                SftpFileOperationFailure.Canceled,
            RemoteFileError.Io => SftpFileOperationFailure.Io,
            _ => SftpFileOperationFailure.Unknown,
        };

    public async Task OpenLocalAsync(CancellationToken cancellationToken = default)
    {
        EnsureUiThread();
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        var local = RequireLocalOwner();
        var operation = BeginOperation(cancellationToken);
        try
        {
            var transition = BeginRemoteTransition();
            await ReleaseDetachedSessionAsync(transition.Session).ConfigureAwait(true);
            EnsureOperationCurrent(operation, transition.Generation);
            Host = null;
            ClearError();
            await LoadPathAsync(
                    local.InitialLocalPath,
                    resetHistory: true,
                    operation.Cancellation.Token,
                    operation.Revision,
                    new LocalizedMessage("SftpReadingDirectory"))
                .ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (operation.Cancellation.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (operation.Revision == _revision)
        {
            ShowDirectoryError(exception, local.InitialLocalPath);
        }
        finally
        {
            CompleteOperation(operation);
        }
    }

    public async Task OpenHostAsync(
        HostProfile host,
        CancellationToken cancellationToken = default)
    {
        EnsureUiThread();
        ArgumentNullException.ThrowIfNull(host);
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (host.Protocol != ConnectionProtocol.Ssh)
        {
            ShowConnectionError(
                new HostConnectionException(
                    HostConnectionError.Configuration,
                    "The host is not configured for SSH."),
                host);
            return;
        }

        if (CanReuseOpen(host))
        {
            return;
        }

        var operation = BeginOperation(cancellationToken);
        try
        {
            ClearFiles();
            State = SftpPaneState.Loading;
            SetLoadingMessage(new LocalizedMessage("SftpConnecting"));
            ClearError();
            ResetHistory();
            RefreshNavigationAvailability(canNavigate: false);
            Host = host;
            var transition = BeginRemoteTransition();
            await ReleaseDetachedSessionAsync(transition.Session).ConfigureAwait(true);
            EnsureOperationCurrent(operation, transition.Generation);

            if (_reloadHost is not null)
            {
                var latest = await _reloadHost(host.Id, operation.Cancellation.Token).ConfigureAwait(true);
                EnsureOperationCurrent(operation, transition.Generation);
                if (latest is null || latest.Id != host.Id || !HostIdentityComparer.AreSameEndpoint(host, latest))
                {
                    SetError(new SftpErrorInfo("SftpConfigurationFailed",
                        latest is null ? "SftpHostUnavailableMessage" : "ReconnectTargetChanged"));
                    State = SftpPaneState.Failed;
                    return;
                }

                host = latest;
                Host = latest;
            }

            var session = await _sftpFactory
                .ConnectSftpAsync(host, Interaction, operation.Cancellation.Token)
                .ConfigureAwait(true);
            if (operation.Revision != _revision ||
                !IsRemoteTransitionCurrent(transition.Generation) ||
                Volatile.Read(ref _disposed) != 0)
            {
                await DisposeStaleSessionAsync(session).ConfigureAwait(true);
                return;
            }

            if (!session.IsConnected)
            {
                await DisposeStaleSessionAsync(session).ConfigureAwait(true);
                EnsureOperationCurrent(operation, transition.Generation);
                ShowConnectionError(
                    new HostConnectionException(
                        HostConnectionError.Disconnected,
                        "The SFTP session disconnected before listing."),
                    host);
                return;
            }

            if (!IsRemoteTransitionCurrent(transition.Generation) ||
                _remoteSession is not null)
            {
                await DisposeStaleSessionAsync(session).ConfigureAwait(true);
                return;
            }

            _remoteSession = session;
            if (_remoteOpenedAsync is { } remoteOpenedAsync)
            {
                await remoteOpenedAsync(host, operation.Cancellation.Token)
                    .ConfigureAwait(true);
            }

            EnsureOperationCurrent(operation, transition.Generation);
            var startupPath = (host.SshOptions ?? new SshOptions()).SftpStartupPath;
            var initialPath = string.IsNullOrWhiteSpace(startupPath)
                ? session.WorkingDirectory
                : startupPath.Trim();
            if (!TryValidatePath(initialPath, out _))
            {
                var abandoned = BeginRemoteTransition();
                try
                {
                    await ReleaseDetachedSessionAsync(abandoned.Session)
                        .ConfigureAwait(true);
                }
                catch (Exception)
                {
                    ReportNotice(
                        new LocalizedMessage("SftpCloseSessionFailed"),
                        null);
                }

                EnsureOperationCurrent(operation, abandoned.Generation);
                ShowConnectionError(
                    new HostConnectionException(
                        HostConnectionError.Configuration,
                        "The SFTP startup path must be an absolute POSIX path."),
                    host);
                return;
            }

            await LoadPathAsync(
                    initialPath,
                    resetHistory: true,
                    operation.Cancellation.Token,
                    operation.Revision,
                    new LocalizedMessage("SftpReadingDirectory"))
                .ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (operation.Cancellation.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (operation.Revision == _revision)
        {
            if (HasRemoteSession() && !string.IsNullOrWhiteSpace(CurrentPath))
            {
                ShowDirectoryError(exception, CurrentPath);
            }
            else
            {
                ShowConnectionError(exception, host);
            }
        }
        finally
        {
            CompleteOperation(operation);
        }
    }

    public Task NavigateAsync(
        string path,
        CancellationToken cancellationToken = default)
    {
        return NavigateNewAsync(path, cancellationToken);
    }

    public async Task<bool> NavigateTypedAsync(
        string path,
        CancellationToken cancellationToken = default)
    {
        EnsureUiThread();
        if (Volatile.Read(ref _disposed) != 0 || IsPending)
        {
            return false;
        }

        string resolved;
        try
        {
            resolved = ResolveTypedPath(path);
        }
        catch (Exception exception)
        {
            ReportNavigationFailure(exception);
            return false;
        }

        return await NavigateNewAsync(resolved, cancellationToken)
            .ConfigureAwait(true);
    }

    public Task ReloadAsync(CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(CurrentPath))
        {
            return Task.CompletedTask;
        }

        return ReloadCurrentAsync(cancellationToken);
    }

    public Task GoBackAsync(CancellationToken cancellationToken = default)
    {
        if (!CanGoBack || IsLoading)
        {
            return Task.CompletedTask;
        }

        return NavigateHistoryAsync(
            _historyIndex - 1,
            cancellationToken);
    }

    public Task GoForwardAsync(CancellationToken cancellationToken = default)
    {
        if (!CanGoForward || IsLoading)
        {
            return Task.CompletedTask;
        }

        return NavigateHistoryAsync(
            _historyIndex + 1,
            cancellationToken);
    }

    public Task GoUpAsync(CancellationToken cancellationToken = default)
    {
        var parent = SftpPathRules.GetParent(CurrentPath, PathStyle);
        return parent is null
            ? Task.CompletedTask
            : NavigateNewAsync(parent, cancellationToken);
    }

    public Task OpenDirectoryAsync(
        SftpFileItemViewModel file,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(file);
        if (!file.IsDirectory || string.IsNullOrWhiteSpace(CurrentPath))
        {
            return Task.CompletedTask;
        }

        string path;
        try
        {
            path = SftpPathRules.Combine(CurrentPath, file.Name, PathStyle);
        }
        catch (ArgumentException exception)
        {
            ShowDirectoryError(exception, file.Path);
            return Task.CompletedTask;
        }

        return NavigateNewAsync(path, cancellationToken);
    }

    internal Task OpenDirectoryAsync(
        FileEntry entry,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.Kind != FileEntryKind.Directory ||
            string.IsNullOrWhiteSpace(CurrentPath))
        {
            return Task.CompletedTask;
        }

        string path;
        try
        {
            path = SftpPathRules.Combine(
                CurrentPath,
                entry.Name,
                PathStyle);
        }
        catch (ArgumentException exception)
        {
            ShowDirectoryError(exception, entry.Path);
            return Task.CompletedTask;
        }

        var comparison = PathStyle == FilePathStyle.Windows
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        if (!string.Equals(entry.Path, path, comparison))
        {
            ShowDirectoryError(
                new ArgumentException(
                    "The directory must be a direct child of the current folder.",
                    nameof(entry)),
                entry.Path);
            return Task.CompletedTask;
        }

        return NavigateNewAsync(path, cancellationToken);
    }

    public Task RetryAsync(CancellationToken cancellationToken = default)
    {
        if (!CanRetry)
        {
            return Task.CompletedTask;
        }

        if (Host is null || HasConnectedRemoteSession())
        {
            return ReloadAsync(cancellationToken);
        }

        return _localAccess is SftpPaneLocalAccess.Available local
            ? local.Owner.OpenEndpointAsync(this, Host, cancellationToken)
            : OpenHostAsync(Host, cancellationToken);
    }

    internal async Task<IReadOnlyList<FileEntry>> ListDirectoryAsync(
        string path,
        CancellationToken cancellationToken)
    {
        EnsureUiThread();
        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(SftpPaneViewModel));
        }

        if (Host is null)
        {
            throw new InvalidOperationException(
                "Remote directory access requires an SSH host.");
        }

        if (!TryValidatePath(path, out var validationError))
        {
            throw validationError!;
        }

        return await ListRemoteSessionAsync(path, cancellationToken)
            .ConfigureAwait(true);
    }

    internal Task ResetRemoteAsync()
    {
        return ResetHostAsync(throwOnCloseFailure: true);
    }

    public async ValueTask DisposeAsync()
    {
        EnsureUiThread();
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        var completion = _operationCompletion?.Task;
        Interlocked.Increment(ref _revision);
        CancelCurrentOperation();
        Interaction.Dispose();
        var transition = BeginRemoteTransition();
        if (completion is not null)
        {
            await completion.ConfigureAwait(false);
        }

        await ReleaseDetachedSessionAsync(transition.Session)
            .ConfigureAwait(false);
    }

    internal async Task HandleHostRemovedAsync()
    {
        await ResetHostAsync(throwOnCloseFailure: false).ConfigureAwait(true);
    }

    internal Task CloseHostForDeleteAsync()
    {
        return ResetHostAsync(throwOnCloseFailure: true);
    }

    internal async Task SuspendAsync()
    {
        EnsureUiThread();
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (State == SftpPaneState.Ready && HasConnectedRemoteSession())
        {
            return;
        }

        if (Host is null)
        {
            return;
        }

        var completion = _operationCompletion?.Task;
        var revision = Interlocked.Increment(ref _revision);
        CancelCurrentOperation();
        Interaction.CancelPendingRequests();
        if (completion is not null)
        {
            await completion.ConfigureAwait(true);
        }

        if (Volatile.Read(ref _disposed) != 0 ||
            revision != Volatile.Read(ref _revision))
        {
            return;
        }

        if (State == SftpPaneState.Ready && HasConnectedRemoteSession())
        {
            return;
        }

        var transition = BeginRemoteTransition();
        try
        {
            await ReleaseDetachedSessionAsync(transition.Session)
                .ConfigureAwait(true);
        }
        catch (Exception)
        {
            ReportNotice(
                new LocalizedMessage("SftpCloseSessionFailed"),
                null);
        }

        if (Volatile.Read(ref _disposed) != 0 ||
            revision != Volatile.Read(ref _revision) ||
            !IsRemoteTransitionCurrent(transition.Generation))
        {
            return;
        }

        ResetHostState();
        State = SftpPaneState.Pending;
    }

    private async Task ResetHostAsync(bool throwOnCloseFailure)
    {
        EnsureUiThread();
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        var completion = _operationCompletion?.Task;
        var revision = Interlocked.Increment(ref _revision);
        CancelCurrentOperation();
        Interaction.CancelPendingRequests();
        var transition = BeginRemoteTransition();
        if (completion is not null)
        {
            await completion.ConfigureAwait(true);
        }

        try
        {
            await ReleaseDetachedSessionAsync(transition.Session)
                .ConfigureAwait(true);
        }
        catch (Exception)
        {
            ResetIfCurrent();
            if (throwOnCloseFailure)
            {
                throw;
            }

            ReportNotice(
                new LocalizedMessage("SftpCloseSessionFailed"),
                null);
            return;
        }

        ResetIfCurrent();

        void ResetIfCurrent()
        {
            if (Volatile.Read(ref _disposed) == 0 &&
                revision == Volatile.Read(ref _revision) &&
                IsRemoteTransitionCurrent(transition.Generation))
            {
                ResetHostState();
                State = SftpPaneState.Pending;
            }
        }
    }

    private void ResetHostState()
    {
        Interlocked.Increment(ref _navigationRevision);
        Host = null;
        CurrentPath = string.Empty;
        Breadcrumbs = [];
        ClearFiles();
        ClearError();
        ResetHistory();
        RefreshNavigationAvailability(canNavigate: false);
    }

    internal async Task ShowUnavailableHostAsync()
    {
        EnsureUiThread();
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        var revision = Interlocked.Increment(ref _revision);
        Interlocked.Increment(ref _navigationRevision);
        CancelCurrentOperation();
        var transition = BeginRemoteTransition();
        try
        {
            await ReleaseDetachedSessionAsync(transition.Session)
                .ConfigureAwait(true);
        }
        catch (Exception)
        {
            ReportNotice(
                new LocalizedMessage("SftpCloseSessionFailed"),
                null);
        }

        if (Volatile.Read(ref _disposed) != 0 ||
            revision != Volatile.Read(ref _revision) ||
            !IsRemoteTransitionCurrent(transition.Generation))
        {
            return;
        }

        Host = null;
        CurrentPath = string.Empty;
        Breadcrumbs = [];
        ClearFiles();
        SetError(new SftpErrorInfo(
            "SftpConfigurationFailed",
            "SftpHostUnavailableMessage"));
        ErrorPath = string.Empty;
        ResetHistory();
        State = SftpPaneState.Failed;
        RefreshNavigationAvailability(canNavigate: false);
    }

    partial void OnCurrentPathChanged(string value)
    {
        Breadcrumbs = SftpPathRules.GetBreadcrumbs(value, PathStyle);
    }

    partial void OnFilterTextChanged(string value)
    {
        if (IsReady)
        {
            ApplyFilter();
        }
    }

    private async Task<bool> NavigateNewAsync(
        string path,
        CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _disposed) != 0 || IsPending)
        {
            return false;
        }

        if (!TryValidatePath(path, out var validationError))
        {
            ReportNavigationFailure(validationError!);
            return false;
        }

        BeginNavigation();
        var operation = BeginOperation(cancellationToken);
        Interlocked.Increment(ref _navigationRevision);
        try
        {
            var entries = await ReadPathEntriesAsync(
                    path,
                    operation.Cancellation.Token)
                .ConfigureAwait(true);
            if (operation.Revision != _revision ||
                Volatile.Read(ref _disposed) != 0)
            {
                return false;
            }

            CommitPath(path, entries, recordHistory: true);
            return true;
        }
        catch (OperationCanceledException) when (operation.Cancellation.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception exception)
        {
            if (operation.Revision == _revision &&
                Volatile.Read(ref _disposed) == 0)
            {
                ReportNavigationFailure(exception);
            }

            return false;
        }
        finally
        {
            Interlocked.Increment(ref _navigationRevision);
            EndNavigation();
            CompleteOperation(operation);
        }
    }

    private async Task ReloadCurrentAsync(CancellationToken cancellationToken)
    {
        if (!TryValidatePath(CurrentPath, out var validationError))
        {
            ShowDirectoryError(validationError!, CurrentPath);
            return;
        }

        var operation = BeginOperation(cancellationToken);
        try
        {
            await LoadPathAsync(
                    CurrentPath,
                    resetHistory: false,
                    operation.Cancellation.Token,
                    operation.Revision,
                    new LocalizedMessage("SftpReadingDirectory"))
                .ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (operation.Cancellation.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (operation.Revision == _revision)
        {
            ShowDirectoryError(exception, CurrentPath);
        }
        finally
        {
            CompleteOperation(operation);
        }
    }

    private async Task NavigateHistoryAsync(
        int targetIndex,
        CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _disposed) != 0 ||
            IsPending ||
            targetIndex < 0 ||
            targetIndex >= _history.Count)
        {
            return;
        }

        var path = _history[targetIndex];
        if (!TryValidatePath(path, out var validationError))
        {
            ReportNavigationFailure(validationError!);
            return;
        }

        BeginNavigation();
        var operation = BeginOperation(cancellationToken);
        Interlocked.Increment(ref _navigationRevision);
        try
        {
            var entries = await ReadPathEntriesAsync(
                    path,
                    operation.Cancellation.Token)
                .ConfigureAwait(true);
            if (operation.Revision != _revision ||
                Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            _historyIndex = targetIndex;
            CommitPath(path, entries, recordHistory: false);
        }
        catch (OperationCanceledException) when (operation.Cancellation.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            if (operation.Revision == _revision &&
                Volatile.Read(ref _disposed) == 0)
            {
                ReportNavigationFailure(exception);
            }
        }
        finally
        {
            Interlocked.Increment(ref _navigationRevision);
            EndNavigation();
            CompleteOperation(operation);
        }
    }

    private bool CanReuseOpen(HostProfile host)
    {
        if (Host is null ||
            Host.Id != host.Id ||
            !HostIdentityComparer.AreSameEndpoint(Host, host))
        {
            return false;
        }

        var hasConnectedSession = HasConnectedRemoteSession();
        if (hasConnectedSession && IsReady)
        {
            return true;
        }

        return IsLoading &&
               _operationCancellation is { IsCancellationRequested: false } &&
               (string.IsNullOrWhiteSpace(CurrentPath) ||
                hasConnectedSession);
    }

    private string ResolveTypedPath(string path)
    {
        var home = Host is null
            ? RequireLocalOwner().InitialLocalPath
            : _remoteSession is { IsConnected: true } session
                ? session.WorkingDirectory
                : throw DisconnectedRemoteSessionException();
        return SftpPathRules.ResolveTyped(
            path,
            CurrentPath,
            home,
            PathStyle);
    }

    private async Task<IReadOnlyList<FileEntry>> ReadPathEntriesAsync(
        string path,
        CancellationToken cancellationToken)
    {
        if (Host is null)
        {
            return await RequireLocalOwner()
                .LocalFileSystem
                .ListAsync(path, cancellationToken)
                .ConfigureAwait(true);
        }

        return await ListRemoteSessionAsync(path, cancellationToken)
            .ConfigureAwait(true);
    }

    private void CommitPath(
        string path,
        IReadOnlyList<FileEntry> entries,
        bool recordHistory)
    {
        var pathChanged = !string.Equals(
            CurrentPath,
            path,
            StringComparison.Ordinal);
        CurrentPath = path;
        if (recordHistory && pathChanged)
        {
            _history.RemoveRange(
                _historyIndex + 1,
                _history.Count - _historyIndex - 1);
            _history.Add(path);
            _historyIndex = _history.Count - 1;
        }

        ClearSelectedItems();
        _allFiles.Clear();
        _allFiles.AddRange(entries
            .Select(entry => new SftpFileItemViewModel(entry))
            .OrderByDescending(file => file.IsDirectory)
            .ThenBy(file => file.Name, StringComparer.OrdinalIgnoreCase));
        FilterText = string.Empty;
        ApplyFilter();
        ClearError();
        State = SftpPaneState.Ready;
        RefreshNavigationAvailability(canNavigate: true);
    }

    private void ReportNavigationFailure(Exception exception)
    {
        var error = SftpErrorPresenter.ForDirectory(exception);
        ReportNotice(
            new LocalizedMessage(error.TitleKey),
            error.Detail ?? error.Message);
    }

    private void BeginNavigation()
    {
        if (Interlocked.Increment(ref _navigationTransitionCount) == 1)
        {
            OnPropertyChanged(nameof(IsNavigating));
        }
    }

    private void EndNavigation()
    {
        if (Interlocked.Decrement(ref _navigationTransitionCount) == 0)
        {
            OnPropertyChanged(nameof(IsNavigating));
        }
    }

    private async Task LoadPathAsync(
        string path,
        bool resetHistory,
        CancellationToken cancellationToken,
        int revision,
        LocalizedMessage loadingMessage)
    {
        if (!TryValidatePath(path, out var validationError))
        {
            throw validationError!;
        }

        Interlocked.Increment(ref _navigationRevision);
        CurrentPath = path;
        if (resetHistory)
        {
            _history.Clear();
            _history.Add(path);
            _historyIndex = 0;
        }

        ClearFiles();
        State = SftpPaneState.Loading;
        SetLoadingMessage(loadingMessage);
        ClearError();
        RefreshNavigationAvailability(canNavigate: false);
        SetEmptyMessage(new LocalizedMessage("SftpDirectoryEmpty"));

        var entries = await ReadPathEntriesAsync(path, cancellationToken)
            .ConfigureAwait(true);

        cancellationToken.ThrowIfCancellationRequested();
        if (revision != _revision || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        _allFiles.Clear();
        _allFiles.AddRange(entries
            .Select(entry => new SftpFileItemViewModel(entry))
            .OrderByDescending(file => file.IsDirectory)
            .ThenBy(file => file.Name, StringComparer.OrdinalIgnoreCase));
        ApplyFilter();
        State = SftpPaneState.Ready;
        RefreshNavigationAvailability(canNavigate: true);
    }

    private void ApplyFilter()
    {
        var filter = FilterText.Trim();
        var visibleFiles = filter.Length == 0
            ? _allFiles.ToArray()
            : _allFiles
                .Where(file => file.Name.Contains(
                    filter,
                    StringComparison.OrdinalIgnoreCase))
                .ToArray();

        if (SelectedItems.Count > 0)
        {
            var visible = new HashSet<SftpFileItemViewModel>(visibleFiles);
            for (var index = SelectedItems.Count - 1; index >= 0; index--)
            {
                if (!visible.Contains(SelectedItems[index]))
                {
                    SelectedItems.RemoveAt(index);
                }
            }
        }

        VisibleFiles = visibleFiles;

        SetEmptyMessage(new LocalizedMessage(
            filter.Length == 0
                ? "SftpDirectoryEmpty"
                : "SftpNoMatches"));
    }

    private bool TryValidatePath(string path, out Exception? error)
    {
        error = null;
        if (!SftpPathRules.IsAbsolute(path, PathStyle))
        {
            error = new ArgumentException("The directory path must be absolute.", nameof(path));
            return false;
        }

        if (path.Any(char.IsControl))
        {
            error = new ArgumentException("The directory path contains control characters.", nameof(path));
            return false;
        }

        return true;
    }

    private void ClearFiles()
    {
        ClearSelectedItems();
        VisibleFiles = [];
        _allFiles.Clear();
        FilterText = string.Empty;
    }

    private void ClearSelectedItems()
    {
        if (SelectedItems.Count > 0)
        {
            SelectedItems.Clear();
        }
    }

    private void ClearError()
    {
        SetError(null);
        ErrorPath = string.Empty;
    }

    private void ShowDirectoryError(Exception exception, string path)
    {
        var error = SftpErrorPresenter.ForDirectory(exception);
        SetError(error);
        ErrorPath = path;
        ClearFiles();
        State = SftpPaneState.Failed;
        RefreshNavigationAvailability(canNavigate: true);
    }

    private void ShowConnectionError(Exception exception, HostProfile host)
    {
        var error = SftpErrorPresenter.ForConnection(exception);
        SetError(error);
        ErrorPath = $"{host.Username}@{host.Address}";
        Host = host;
        ClearFiles();
        State = SftpPaneState.Failed;
        RefreshNavigationAvailability(canNavigate: false);
    }

    protected override void RefreshLocalizedProperties()
    {
        base.RefreshLocalizedProperties();
        OnPropertyChanged(nameof(HeaderTitle));
        OnPropertyChanged(nameof(LoadingMessage));
        OnPropertyChanged(nameof(ErrorTitle));
        OnPropertyChanged(nameof(ErrorMessage));
        OnPropertyChanged(nameof(ErrorDetail));
        OnPropertyChanged(nameof(EmptyMessage));
    }

    private void SetLoadingMessage(LocalizedMessage message)
    {
        _loadingMessage = message;
        OnPropertyChanged(nameof(LoadingMessage));
    }

    private void SetEmptyMessage(LocalizedMessage message)
    {
        _emptyMessage = message;
        OnPropertyChanged(nameof(EmptyMessage));
    }

    private void SetError(SftpErrorInfo? error)
    {
        _error = error;
        OnPropertyChanged(nameof(ErrorTitle));
        OnPropertyChanged(nameof(ErrorMessage));
        OnPropertyChanged(nameof(ErrorDetail));
    }

    private void ResetHistory()
    {
        _history.Clear();
        _historyIndex = -1;
        CurrentPath = string.Empty;
        Breadcrumbs = [];
        RefreshNavigationAvailability(canNavigate: false);
    }

    private void RefreshNavigationAvailability(bool canNavigate)
    {
        CanGoBack = canNavigate && _historyIndex > 0;
        CanGoForward = canNavigate && _historyIndex >= 0 && _historyIndex + 1 < _history.Count;
        CanGoUp = canNavigate &&
            !string.IsNullOrWhiteSpace(CurrentPath) &&
            SftpPathRules.GetParent(CurrentPath, PathStyle) is not null;
        OnPropertyChanged(nameof(CanRetry));
    }

    private PaneOperation BeginOperation(CancellationToken cancellationToken)
    {
        var completion = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var previous = _operationCancellation;
        _operationCancellation = cancellation;
        _operationCompletion = completion;
        previous?.Cancel();
        return new PaneOperation(
            cancellation,
            ++_revision,
            completion);
    }

    private void CompleteOperation(PaneOperation operation)
    {
        operation.Completion.TrySetResult();
        operation.Cancellation.Dispose();
        if (ReferenceEquals(_operationCancellation, operation.Cancellation))
        {
            _operationCancellation = null;
        }

        if (ReferenceEquals(_operationCompletion, operation.Completion))
        {
            _operationCompletion = null;
        }
    }

    private void CancelCurrentOperation()
    {
        _operationCancellation?.Cancel();
    }

    private void EnsureOperationCurrent(
        PaneOperation operation,
        int remoteGeneration)
    {
        operation.Cancellation.Token.ThrowIfCancellationRequested();
        if (operation.Revision != _revision ||
            !IsRemoteTransitionCurrent(remoteGeneration))
        {
            throw new OperationCanceledException(
                operation.Cancellation.Token);
        }
    }

    private (int Generation, ISftpDirectorySession? Session) BeginRemoteTransition()
    {
        EnsureUiThread();
        var previous = _remoteCancellation;
        var next = new CancellationTokenSource();
        _remoteCancellation = next;
        var generation = ++_remoteGeneration;
        var session = _remoteSession;
        _remoteSession = null;
        previous.Cancel();
        return (generation, session);
    }

    private bool IsRemoteTransitionCurrent(int generation)
    {
        return Volatile.Read(ref _disposed) == 0 &&
               generation == _remoteGeneration;
    }

    private bool HasConnectedRemoteSession()
    {
        return _remoteSession is { IsConnected: true };
    }

    private bool HasRemoteSession()
    {
        return _remoteSession is not null;
    }

    private async Task<IReadOnlyList<FileEntry>> ListRemoteSessionAsync(
        string path,
        CancellationToken cancellationToken)
    {
        var session = _remoteSession;
        if (session is not { IsConnected: true })
        {
            throw DisconnectedRemoteSessionException();
        }

        var generation = _remoteGeneration;
        var generationToken = _remoteCancellation.Token;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            generationToken);
        await _remoteGate.WaitAsync(linked.Token).ConfigureAwait(true);
        try
        {
            EnsureRemoteSessionCurrent(session, generation, linked.Token);
            var entries = await session
                .ListAsync(path, linked.Token)
                .ConfigureAwait(true);
            EnsureRemoteSessionCurrent(session, generation, linked.Token);
            return entries;
        }
        finally
        {
            _remoteGate.Release();
        }
    }

    private void EnsureRemoteSessionCurrent(
        ISftpDirectorySession session,
        int generation,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(SftpPaneViewModel));
        }

        if (generation != _remoteGeneration ||
            !ReferenceEquals(_remoteSession, session))
        {
            throw new OperationCanceledException(cancellationToken);
        }

        if (!session.IsConnected)
        {
            throw DisconnectedRemoteSessionException();
        }
    }

    private async Task ReleaseDetachedSessionAsync(
        ISftpDirectorySession? session)
    {
        if (session is null)
        {
            return;
        }

        await _remoteGate.WaitAsync().ConfigureAwait(true);
        try
        {
            await session.DisposeAsync().ConfigureAwait(true);
        }
        finally
        {
            _remoteGate.Release();
        }
    }

    private async Task DisposeStaleSessionAsync(ISftpDirectorySession session)
    {
        try
        {
            await ReleaseDetachedSessionAsync(session).ConfigureAwait(true);
        }
        catch (Exception)
        {
            ReportNotice(
                new LocalizedMessage("SftpCloseSessionFailed"),
                null);
        }
    }

    private void ReportNotice(
        LocalizedMessage title,
        string? detail)
    {
        if (_reportLocalizedNotice is not null)
        {
            _reportLocalizedNotice(title, detail);
            return;
        }

        _reportNotice?.Invoke(title.Text, detail);
    }

    private SftpBrowserViewModel RequireLocalOwner()
    {
        return _localAccess is SftpPaneLocalAccess.Available available
            ? available.Owner
            : throw new InvalidOperationException(
                "This SFTP pane was created for remote browsing only.");
    }

    private static RemoteFileException DisconnectedRemoteSessionException()
    {
        return new RemoteFileException(
            RemoteFileError.Disconnected,
            "The SFTP session is not connected.");
    }

    private static void EnsureUiThread()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            throw new InvalidOperationException(
                "SFTP panes must be changed on the UI thread.");
        }
    }

    private static string FormatEndpoint(HostProfile host)
    {
        var endpoint = $"{host.Username}@{host.Address}";
        return host.Port is 0 or 22
            ? endpoint
            : $"{endpoint} {host.Port}";
    }

    private sealed record PaneOperation(
        CancellationTokenSource Cancellation,
        int Revision,
        TaskCompletionSource Completion);

    private abstract record SftpPaneLocalAccess
    {
        internal sealed record Available(SftpBrowserViewModel Owner)
            : SftpPaneLocalAccess;

        internal sealed record Unavailable : SftpPaneLocalAccess;
    }
}
