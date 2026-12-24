using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NestDeck.Core.Connections;
using NestDeck.Core.Files;
using NestDeck.Core.Hosts;
using NestDeck.Services.Files;
using NestDeck.Services.Transfers;
using NestDeck.Models.Sftp;
using NestDeck.Resources;
using NestDeck.ViewModels.Sftp;
using NestDeck.Transfers;

namespace NestDeck.ViewModels.Sessions;

/// <summary>
/// Adds the SSH-specific directory tree and tab lifecycle around one remote
/// <see cref="SftpPaneViewModel"/>. Navigation, filtering and selection stay in
/// the shared pane.
/// </summary>
public sealed partial class SshFileDockViewModel : LocalizedObservableObject, IAsyncDisposable
{
    private readonly HostProfile _host;
    private readonly ITransferQueue? _transferQueue;
    private readonly ISshConnectionInteraction? _transferInteraction;
    private readonly IRemoteBatchTransferQueue? _remoteBatchQueue;
    private readonly RemoteFileBatchPlanner? _remoteBatchPlanner;
    private readonly UploadTransferCoordinator? _uploadCoordinator;
    private readonly SemaphoreSlim _openGate = new(1, 1);
    private readonly object _treeTasksLock = new();
    private readonly HashSet<Task> _treeTasks = [];
    private CancellationTokenSource _treeLifetime = new();
    private CancellationTokenSource _generationLifetime = new();
    private long? _generation;
    private int _disposed;

    public SshFileDockViewModel(
        HostProfile host,
        ISftpConnectionFactory factory,
        ITransferQueue? transferQueue = null,
        ISshConnectionInteraction? transferInteraction = null,
        LocalUploadBatchPlanner? uploadPlanner = null,
        SftpFileOperations? fileOperations = null,
        RemoteFileBatchPlanner? remotePlanner = null,
        Func<Guid, CancellationToken, Task<HostProfile?>>? reloadHost = null)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        ArgumentNullException.ThrowIfNull(factory);
        _transferQueue = transferQueue;
        _transferInteraction = transferInteraction;
        _remoteBatchQueue = transferQueue as IRemoteBatchTransferQueue;
        _remoteBatchPlanner = remotePlanner;
        if (transferQueue is not null && transferInteraction is not null)
        {
            _uploadCoordinator = new UploadTransferCoordinator(
                transferQueue,
                transferInteraction,
                uploadPlanner);
        }

        Pane = new SftpPaneViewModel(
            factory,
            ReportLocalizedPaneNotice,
            fileOperations,
            reloadHost);
        Root = new SshDirectoryNodeViewModel("/", "/", isRoot: true);
        Roots.Add(Root);
        Pane.PropertyChanged += OnPanePropertyChanged;
        Pane.SelectedItems.CollectionChanged += OnSelectedItemsChanged;
    }

    public event EventHandler? CloseRequested;

    public SftpPaneViewModel Pane { get; }

    public SshDirectoryNodeViewModel Root { get; }

    public ObservableCollection<SshDirectoryNodeViewModel> Roots { get; } = [];

    public string FileListCaption => string.IsNullOrWhiteSpace(Pane.CurrentPath)
        ? SftpText.FileList
        : $"{Pane.Host?.Name ?? _host.Name} {Pane.CurrentPath}";

    public bool ShowTree => Pane.Host is not null;

    public bool CanDownload
    {
        get
        {
            if (_transferQueue is not { CanDownload: true } ||
                _transferInteraction is null ||
                !Pane.IsReady ||
                Pane.IsNavigating ||
                Pane.SelectedItems.Count == 0 ||
                !Pane.SelectedItems.All(static file =>
                    file.Kind is
                        FileEntryKind.File or FileEntryKind.Directory))
            {
                return false;
            }

            return Pane.SelectedItems.All(
                       static file => file.Kind == FileEntryKind.File) ||
                   _remoteBatchPlanner is not null &&
                   _remoteBatchQueue is not null;
        }
    }

    public bool CanUpload =>
        Volatile.Read(ref _disposed) == 0 &&
        Pane.IsRemote &&
        Pane.IsReady &&
        !Pane.IsNavigating &&
        _uploadCoordinator?.CanUpload == true;

    internal bool CanMutateFiles => Pane.CanMutateFiles;

    private Func<string>? _notice;

    public string? Notice => _notice?.Invoke();

    public bool HasNotice => _notice is not null;

    public async Task EnsureOpenAsync(
        long generation,
        CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (_generation is { } current && current != generation)
        {
            CancelGenerationLifetime();
        }

        await _openGate.WaitAsync(cancellationToken).ConfigureAwait(true);
        try
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (_generation != generation)
            {
                await ResetRemoteCoreAsync().ConfigureAwait(true);
                ReplaceGenerationLifetime();
                _generation = generation;
            }

            if (Pane.IsPending)
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(
                    cancellationToken,
                    _generationLifetime.Token);
                await Pane.OpenHostAsync(_host, linked.Token)
                    .ConfigureAwait(true);
            }
        }
        finally
        {
            _openGate.Release();
        }
    }

    /// <summary>
    /// Releases the SFTP session after SSH has disconnected. Hiding the dock
    /// alone intentionally keeps the existing file session.
    /// </summary>
    public async Task ResetAsync(long? expectedGeneration = null)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        await _openGate.WaitAsync().ConfigureAwait(true);
        try
        {
            if (Volatile.Read(ref _disposed) != 0 ||
                (expectedGeneration is { } expected &&
                 _generation is { } current &&
                 current != expected))
            {
                return;
            }

            CancelGenerationLifetime();
            await ResetRemoteCoreAsync().ConfigureAwait(true);
            ReplaceGenerationLifetime();
            _generation = null;
        }
        finally
        {
            _openGate.Release();
        }
    }

    public async Task CancelIncompleteOpenAsync()
    {
        if (Volatile.Read(ref _disposed) != 0 || Pane.IsReady)
        {
            return;
        }

        CancelGenerationLifetime();
        await _openGate.WaitAsync().ConfigureAwait(true);
        try
        {
            if (Volatile.Read(ref _disposed) != 0 || Pane.IsReady)
            {
                return;
            }

            await ResetRemoteCoreAsync().ConfigureAwait(true);
            ReplaceGenerationLifetime();
        }
        finally
        {
            _openGate.Release();
        }
    }

    public async Task ExpandNodeAsync(
        SshDirectoryNodeViewModel node,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(node);
        if (Volatile.Read(ref _disposed) != 0 ||
            Pane.Host is null ||
            !Pane.IsReady ||
            node.IsLoaded)
        {
            return;
        }

        if (node.LoadTask is { IsCompleted: false } activeLoad)
        {
            await activeLoad.WaitAsync(cancellationToken).ConfigureAwait(true);
            return;
        }

        var lifetime = _treeLifetime;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            lifetime.Token);
        var task = ExpandNodeCoreAsync(node, linked.Token);
        node.LoadTask = task;
        TrackTreeTask(task);
        try
        {
            await task.ConfigureAwait(true);
        }
        finally
        {
            if (ReferenceEquals(node.LoadTask, task))
            {
                node.LoadTask = null;
            }

            UntrackTreeTask(task);
        }
    }

    public void RequestClose()
    {
        CloseRequested?.Invoke(this, EventArgs.Empty);
    }

    internal FileOperationContext CaptureFileOperationContext()
    {
        return Pane.CaptureFileOperationContext();
    }

    internal bool IsFileOperationContextCurrent(
        FileOperationContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return Pane.IsFileOperationContextCurrent(context) &&
               context.Host is { } host &&
               host.Id == _host.Id &&
               HostIdentityComparer.AreSameEndpoint(host, _host);
    }

    internal Task<FileEntry?> ReloadFileOperationEntryAsync(
        FileOperationContext context,
        FileEntry target,
        CancellationToken cancellationToken)
    {
        return Pane.ReloadFileOperationEntryAsync(
            context,
            target,
            cancellationToken);
    }

    internal Task<SftpOperationResult?> DeleteFileOperationAsync(
        FileOperationContext context,
        CancellationToken cancellationToken = default,
        Func<bool>? isViewCurrent = null)
    {
        return Pane.DeleteFileOperationAsync(
            context,
            cancellationToken,
            isViewCurrent);
    }

    internal Task<SftpOperationResult?> CopyFileOperationAsync(
        FileOperationContext context,
        string destinationDirectory,
        CancellationToken cancellationToken = default,
        Func<bool>? isViewCurrent = null)
    {
        return Pane.CopyFileOperationAsync(
            context,
            destinationDirectory,
            cancellationToken,
            isViewCurrent);
    }

    internal Task<SftpOperationResult?> RenameFileOperationAsync(
        FileOperationContext context,
        string newName,
        CancellationToken cancellationToken = default,
        Func<bool>? isViewCurrent = null)
    {
        return Pane.RenameFileOperationAsync(
            context,
            newName,
            cancellationToken,
            isViewCurrent);
    }

    internal async Task<UploadEnqueueResult?> EnqueueUploadsAsync(
        FileOperationContext context,
        IReadOnlyList<string> sourcePaths,
        Func<bool> contextCurrent,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(sourcePaths);
        ArgumentNullException.ThrowIfNull(contextCurrent);
        if (Volatile.Read(ref _disposed) != 0 ||
            _uploadCoordinator is not { CanUpload: true } coordinator ||
            !contextCurrent() ||
            !IsFileOperationContextCurrent(context))
        {
            return null;
        }

        return await coordinator
            .EnqueueAsync(
                context,
                sourcePaths,
                () =>
                    Volatile.Read(ref _disposed) == 0 &&
                    IsFileOperationContextCurrent(context) &&
                    contextCurrent(),
                cancellationToken)
            .ConfigureAwait(true);
    }

    internal bool TryEnqueueFileOperationDownloads(
        FileOperationContext context,
        string destinationDirectory)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationDirectory);
        if (!IsFileOperationContextCurrent(context) ||
            !context.HasOnlyFiles ||
            context.Host is not { } host)
        {
            return false;
        }

        if (_transferQueue is not { CanDownload: true } queue ||
            _transferInteraction is null)
        {
            throw new InvalidOperationException(
                "Downloads are not available.");
        }

        foreach (var file in context.Items)
        {
            var sourcePath = SftpPathRules.Combine(
                context.SourceDirectory,
                file.Name,
                FilePathStyle.Posix);
            queue.EnqueueDownload(
                new TransferDownloadRequest(
                    host,
                    sourcePath,
                    file.Size,
                    destinationDirectory,
                    file.Name,
                    TransferConflictPolicy.Fail,
                    _transferInteraction,
                    file.LastWriteTimeUtc));
        }

        return true;
    }

    internal async Task<bool> EnqueueFileOperationDownloadsAsync(
        FileOperationContext context,
        string destinationDirectory,
        Func<bool> isViewCurrent,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationDirectory);
        ArgumentNullException.ThrowIfNull(isViewCurrent);
        if (Volatile.Read(ref _disposed) != 0 ||
            !isViewCurrent() ||
            !IsFileOperationContextCurrent(context) ||
            !context.HasFileOrDirectoryItems ||
            context.Host is null)
        {
            return false;
        }

        if (context.Items.All(
                static item => item.Kind == FileEntryKind.File))
        {
            return TryEnqueueFileOperationDownloads(
                context,
                destinationDirectory);
        }

        if (_remoteBatchPlanner is not { } planner ||
            _remoteBatchQueue is not { } queue ||
            _transferInteraction is not { } interaction)
        {
            throw new InvalidOperationException(
                "Remote batch downloads are not available.");
        }

        var result = await RemoteBatchTransferCoordinator
            .EnqueueAsync(
                planner,
                queue,
                Pane,
                context,
                null,
                null,
                destinationDirectory,
                interaction,
                null,
                () =>
                    Volatile.Read(ref _disposed) == 0 &&
                    isViewCurrent() &&
                    IsFileOperationContextCurrent(context),
                cancellationToken)
            .ConfigureAwait(true);
        if (result is null)
        {
            return false;
        }

        ReportRemoteBatchResult(result);
        return true;
    }

    internal void ReportFileOperationExpired()
    {
        SetNotice(() => FormatNotice(
            SftpText.OperationExpired,
            SftpText.OperationReselect));
    }

    internal void ReportFileOperationMissing()
    {
        SetNotice(() => FormatNotice(
            SftpText.OperationItemMissing,
            SftpText.OperationReselect));
    }

    internal void ReportFileOperationNotice(
        string title,
        string? detail)
    {
        SetNotice(() => FormatNotice(title, detail));
    }

    internal DownloadSelection? CaptureDownloadSelection()
    {
        if (Volatile.Read(ref _disposed) != 0 || !CanDownload || Pane.Host is not { } host)
        {
            return null;
        }

        var sourceDirectory = Pane.CurrentPath;
        var files = Pane.SelectedItems
            .Select(static file => new DownloadFile(
                file.Name,
                file.Entry.Size,
                file.Entry.LastWriteTimeUtc))
            .ToArray();
        return files.Length == 0
            ? null
            : new DownloadSelection(
                host,
                Pane.RemoteGeneration,
                Pane.NavigationRevision,
                sourceDirectory,
                files);
    }

    internal int EnqueueDownload(
        DownloadSelection selection,
        string destinationDirectory)
    {
        ArgumentNullException.ThrowIfNull(selection);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationDirectory);
        if (!IsDownloadSelectionCurrent(selection) ||
            selection.Files.Count == 0)
        {
            throw new InvalidOperationException(
                "The selected download is no longer available.");
        }

        if (_transferQueue is not { CanDownload: true } queue ||
            _transferInteraction is null)
        {
            throw new InvalidOperationException(
                "Downloads are not available.");
        }

        foreach (var file in selection.Files)
        {
            var sourcePath = SftpPathRules.Combine(
                selection.SourceDirectory,
                file.Name,
                FilePathStyle.Posix);
            queue.EnqueueDownload(
                new TransferDownloadRequest(
                    selection.Host,
                    sourcePath,
                    file.Size,
                    destinationDirectory,
                    file.Name,
                    TransferConflictPolicy.Fail,
                    _transferInteraction,
                    file.LastWriteTimeUtc));
        }

        return selection.Files.Count;
    }

    private bool IsDownloadSelectionCurrent(DownloadSelection selection)
    {
        return Volatile.Read(ref _disposed) == 0 &&
               Pane.IsReady &&
               !Pane.IsNavigating &&
               selection.RemoteGeneration == Pane.RemoteGeneration &&
               selection.NavigationRevision == Pane.NavigationRevision &&
               string.Equals(
                   selection.SourceDirectory,
                   Pane.CurrentPath,
                   StringComparison.Ordinal) &&
               selection.Host.Id == _host.Id &&
               HostIdentityComparer.AreSameEndpoint(selection.Host, _host);
    }

    internal void ReportDownloadFailure()
    {
        SetNotice(() => Strings.Get("TransferDownloadFailed"));
    }

    private void ReportRemoteBatchResult(
        RemoteBatchEnqueueResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        var notice = RemoteBatchText.Describe(result);
        if (notice is not null)
        {
            SetNotice(() => FormatNotice(
                notice.Title,
                notice.Detail));
        }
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

    internal void ReportUploadInvalidSource()
    {
        SetNotice(() => FormatNotice(
            UploadText.InvalidSource,
            UploadText.SelectSource));
    }

    internal void ReportUnexpected(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        var error = SftpErrorPresenter.ForDirectory(exception);
        SetNotice(() => FormatNotice(
            Strings.Get(error.TitleKey),
            error.Detail ?? Strings.Get(error.MessageKey)));
    }

    protected override void RefreshLocalizedProperties()
    {
        base.RefreshLocalizedProperties();
        OnPropertyChanged(nameof(FileListCaption));
        OnPropertyChanged(nameof(Notice));
        OnPropertyChanged(nameof(HasNotice));
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        CancelGenerationLifetime();
        await _openGate.WaitAsync().ConfigureAwait(true);
        Exception? failure = null;
        try
        {
            await ResetTreeOperationsAsync().ConfigureAwait(true);
            Pane.PropertyChanged -= OnPanePropertyChanged;
            Pane.SelectedItems.CollectionChanged -= OnSelectedItemsChanged;
            try
            {
                await Pane.DisposeAsync().ConfigureAwait(true);
            }
            catch (Exception exception)
            {
                failure = exception;
            }
        }
        finally
        {
            _openGate.Release();
            _openGate.Dispose();
            _treeLifetime.Dispose();
            _generationLifetime.Dispose();
        }

        if (failure is not null)
        {
            throw new AggregateException(
                "The SSH file dock could not be fully closed.",
                failure);
        }
    }

    private async Task ResetRemoteCoreAsync()
    {
        await ResetTreeOperationsAsync().ConfigureAwait(true);
        try
        {
            await Pane.ResetRemoteAsync().ConfigureAwait(true);
        }
        catch (Exception)
        {
            ReportLocalizedPaneNotice(
                new LocalizedMessage("SftpCloseSessionFailed"),
                null);
        }
    }

    private async Task ExpandNodeCoreAsync(
        SshDirectoryNodeViewModel node,
        CancellationToken cancellationToken)
    {
        node.IsLoading = true;
        try
        {
            var entries = await Pane
                .ListDirectoryAsync(node.Path, cancellationToken)
                .ConfigureAwait(true);
            cancellationToken.ThrowIfCancellationRequested();

            var children = entries
                .Where(entry => entry.Kind == FileEntryKind.Directory)
                .Select(entry => new SshDirectoryNodeViewModel(
                    entry.Name,
                    SftpPathRules.Combine(
                        node.Path,
                        entry.Name,
                        FilePathStyle.Posix)))
                .OrderBy(child => child.Name, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            node.ReplaceChildren(children);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            var error = SftpErrorPresenter.ForDirectory(exception);
            node.Fail($"{error.Title}\n{error.Message}");
        }
        finally
        {
            node.IsLoading = false;
        }
    }

    private void OnPanePropertyChanged(
        object? sender,
        PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(SftpPaneViewModel.Host):
                OnPropertyChanged(nameof(ShowTree));
                OnPropertyChanged(nameof(FileListCaption));
                OnPropertyChanged(nameof(CanUpload));
                break;
            case nameof(SftpPaneViewModel.CurrentPath):
                OnPropertyChanged(nameof(FileListCaption));
                break;
            case nameof(SftpPaneViewModel.IsNavigating):
                OnPropertyChanged(nameof(CanDownload));
                OnPropertyChanged(nameof(CanUpload));
                break;
            case nameof(SftpPaneViewModel.State):
                if (Pane.IsReady)
                {
                    SyncCurrentDirectory(Root);
                }
                if (Pane.IsReady && !Root.IsLoaded && !Root.IsLoading)
                {
                    StartRootLoad();
                }

                OnPropertyChanged(nameof(CanDownload));
                OnPropertyChanged(nameof(CanUpload));
                break;
        }
    }

    private void OnSelectedItemsChanged(
        object? sender,
        System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        OnPropertyChanged(nameof(CanDownload));
    }

    private void SyncCurrentDirectory(SshDirectoryNodeViewModel node)
    {
        if (node.Path == Pane.CurrentPath)
        {
            if (node.IsLoaded)
            {
                var paths = Pane.CurrentDirectories.Select(file => file.Path).ToHashSet(StringComparer.Ordinal);
                foreach (var removed in node.Children.Where(child => !paths.Contains(child.Path)).ToArray())
                {
                    node.Children.Remove(removed);
                }
            }
            return;
        }

        foreach (var child in node.Children)
        {
            if (Pane.CurrentPath.StartsWith(child.Path + "/", StringComparison.Ordinal) || child.Path == Pane.CurrentPath)
            {
                SyncCurrentDirectory(child);
            }
        }
    }

    private void StartRootLoad()
    {
        var lifetime = _treeLifetime;
        if (lifetime.IsCancellationRequested)
        {
            return;
        }

        _ = ObserveRootLoadAsync(ExpandNodeAsync(Root));
    }

    private async Task ObserveRootLoadAsync(Task task)
    {
        try
        {
            await task.ConfigureAwait(true);
        }
        finally
        {
            UntrackTreeTask(task);
        }
    }

    private async Task ResetTreeOperationsAsync()
    {
        var previous = _treeLifetime;
        _treeLifetime = new CancellationTokenSource();
        previous.Cancel();
        Task[] tasks;
        lock (_treeTasksLock)
        {
            tasks = _treeTasks.ToArray();
        }

        if (tasks.Length > 0)
        {
            await Task.WhenAll(tasks).ConfigureAwait(true);
        }

        previous.Dispose();
        Root.Reset();
    }

    private void TrackTreeTask(Task task)
    {
        lock (_treeTasksLock)
        {
            _treeTasks.Add(task);
        }
    }

    private void UntrackTreeTask(Task task)
    {
        lock (_treeTasksLock)
        {
            _treeTasks.Remove(task);
        }
    }

    private void ReportLocalizedPaneNotice(
        LocalizedMessage title,
        string? detail)
    {
        SetNotice(() => FormatNotice(title.Text, detail));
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

    private void CancelGenerationLifetime()
    {
        try
        {
            _generationLifetime.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void ReplaceGenerationLifetime()
    {
        var previous = _generationLifetime;
        _generationLifetime = new CancellationTokenSource();
        previous.Dispose();
    }

    [RelayCommand]
    private void DismissNotice() => SetNotice(null);

    internal sealed record DownloadSelection(
        HostProfile Host,
        int RemoteGeneration,
        int NavigationRevision,
        string SourceDirectory,
        IReadOnlyList<DownloadFile> Files);

    internal sealed record DownloadFile(
        string Name,
        long Size,
        DateTimeOffset? LastWriteTimeUtc);
}
