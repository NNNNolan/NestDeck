using CommunityToolkit.Mvvm.ComponentModel;
using Remote.Services.Sessions;
using Remote.UI.Models.Sessions;
using Remote.UI.Resources;

namespace Remote.UI.ViewModels.Sessions;

internal abstract partial class SshDockerReadViewModel<TResult> :
    LocalizedObservableObject,
    IDisposable
    where TResult : class
{
    private readonly Guid _sessionId;
    private readonly string _containerId;
    private readonly long _generation;
    private readonly Func<long, string, CancellationToken, Task<TResult>>
        _load;
    private readonly string _titleResourceKey;
    private readonly string _loadingResourceKey;
    private readonly string _failureResourceKey;
    private CancellationTokenSource? _requestCancellation;
    private bool _isOpen;
    private int _disposed;
    private LocalizedMessage? _statusMessage;

    protected SshDockerReadViewModel(
        Guid sessionId,
        long generation,
        string hostName,
        DockerContainerRow container,
        string titleResourceKey,
        string loadingResourceKey,
        string failureResourceKey,
        Func<long, string, CancellationToken, Task<TResult>> load)
    {
        if (sessionId == Guid.Empty)
        {
            throw new ArgumentException(
                "A session id is required.",
                nameof(sessionId));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(hostName);
        ArgumentNullException.ThrowIfNull(container);
        ArgumentException.ThrowIfNullOrWhiteSpace(titleResourceKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(loadingResourceKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(failureResourceKey);
        _sessionId = sessionId;
        _generation = generation;
        HostName = hostName;
        _containerId = container.Id;
        _containerName = container.Name;
        _titleResourceKey = titleResourceKey;
        _loadingResourceKey = loadingResourceKey;
        _failureResourceKey = failureResourceKey;
        _load = load ?? throw new ArgumentNullException(nameof(load));
        _statusMessage = new LocalizedMessage(loadingResourceKey);
    }

    public Guid SessionId => _sessionId;

    public string ContainerId => _containerId;

    public long Generation => _generation;

    public string HostName { get; }

    [ObservableProperty]
    private string _containerName;

    public string WindowTitle => Strings.Format(
        _titleResourceKey,
        ContainerName);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsStatusVisible))]
    private bool _isLoading;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsStatusVisible))]
    private bool _isAvailable;

    public string StatusText => _statusMessage?.Text ?? string.Empty;

    public bool IsStatusVisible => IsLoading || !IsAvailable;

    protected override void RefreshLocalizedProperties()
    {
        OnPropertyChanged(nameof(WindowTitle));
        OnPropertyChanged(nameof(StatusText));
    }

    public Task OpenWindowAsync()
    {
        ObjectDisposedException.ThrowIf(
            Volatile.Read(ref _disposed) != 0,
            this);
        _isOpen = true;
        return StartRequest();
    }

    internal Task RefreshAsync()
    {
        if (Volatile.Read(ref _disposed) != 0 || !_isOpen)
        {
            return Task.CompletedTask;
        }

        return StartRequest();
    }

    public void CloseWindow()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        _isOpen = false;
        CancelRequest();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _isOpen = false;
        CancelRequest();
        ClearContent();
    }

    protected abstract bool Matches(
        TResult result,
        long generation);

    protected abstract SshDockerReadStatus GetStatus(TResult result);

    protected abstract void ApplyAvailable(TResult result);

    protected abstract void ClearContent();

    protected virtual void OnContainerUpdated(
        DockerContainerRow container)
    {
    }

    internal void UpdateContainer(DockerContainerRow container)
    {
        ArgumentNullException.ThrowIfNull(container);
        if (!string.Equals(
                _containerId,
                container.Id,
                StringComparison.Ordinal))
        {
            throw new ArgumentException(
                "The container identity cannot change.",
                nameof(container));
        }

        ContainerName = container.Name;
        OnContainerUpdated(container);
    }

    internal void ShowFailure()
    {
        IsLoading = false;
        IsAvailable = false;
        ClearContent();
        SetStatus(DescribeStatus(SshDockerReadStatus.Failed));
    }

    partial void OnContainerNameChanged(string value)
    {
        OnPropertyChanged(nameof(WindowTitle));
    }

    private Task StartRequest()
    {
        if (Volatile.Read(ref _disposed) != 0 || !_isOpen)
        {
            return Task.CompletedTask;
        }

        CancelRequest();
        var cancellation = new CancellationTokenSource();
        _requestCancellation = cancellation;
        IsAvailable = false;
        IsLoading = true;
        SetStatus(new LocalizedMessage(_loadingResourceKey));
        ClearContent();
        return RunRequestAsync(cancellation);
    }

    private async Task RunRequestAsync(
        CancellationTokenSource cancellation)
    {
        try
        {
            var result = await _load(
                    _generation,
                    _containerId,
                    cancellation.Token)
                .ConfigureAwait(true);
            if (!IsCurrentRequest(cancellation))
            {
                return;
            }

            if (result is null || !Matches(result, _generation))
            {
                ShowFailure();
                return;
            }

            var status = GetStatus(result);
            if (status != SshDockerReadStatus.Available)
            {
                IsLoading = false;
                IsAvailable = false;
                ClearContent();
                SetStatus(DescribeStatus(status));
                return;
            }

            ApplyAvailable(result);
            IsLoading = false;
            IsAvailable = true;
            SetStatus(null);
        }
        catch (OperationCanceledException)
            when (cancellation.IsCancellationRequested)
        {
        }
        catch (Exception)
        {
            if (IsCurrentRequest(cancellation))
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
        CancellationTokenSource cancellation)
    {
        return Volatile.Read(ref _disposed) == 0 &&
            _isOpen &&
            !cancellation.IsCancellationRequested &&
            ReferenceEquals(_requestCancellation, cancellation);
    }

    private void CancelRequest()
    {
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

    private void SetStatus(LocalizedMessage? message)
    {
        if (ReferenceEquals(_statusMessage, message))
        {
            return;
        }

        _statusMessage = message;
        OnPropertyChanged(nameof(StatusText));
    }

    private LocalizedMessage DescribeStatus(SshDockerReadStatus status) =>
        new(status switch
        {
            SshDockerReadStatus.SessionUnavailable =>
                "DockerSessionUnavailable",
            SshDockerReadStatus.Unsupported =>
                "DockerUnsupported",
            SshDockerReadStatus.DockerUnavailable =>
                "DockerUnavailable",
            SshDockerReadStatus.PermissionDenied =>
                "DockerPermissionDenied",
            SshDockerReadStatus.ContainerMissing =>
                "DockerContainerMissing",
            SshDockerReadStatus.TimedOut =>
                "DockerTimedOut",
            SshDockerReadStatus.MalformedOutput =>
                "DockerMalformedOutput",
            _ => _failureResourceKey,
        });
}
