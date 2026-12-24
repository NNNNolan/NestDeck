using System.Diagnostics;
using System.Threading.Channels;
using NestDeck.Core.AI;
using NestDeck.Core.Connections;
using NestDeck.Core.Hosts;
using NestDeck.Ssh;

namespace NestDeck.Services.Sessions;

public enum SshSessionState
{
    Created,
    AwaitingCredentials,
    Connecting,
    Reconnecting,
    VerifyingHostKey,
    AwaitingHostKey,
    Authenticating,
    Connected,
    Disconnected,
    Failed,
    Canceled,
    Closed,
}

public sealed record SshSessionChange(
    Guid SessionId,
    long Generation,
    SshSessionState State,
    HostConnectionError? Error = null,
    string? Detail = null);

public enum SshShellCommandStatus
{
    Completed,
    TimedOut,
    SessionUnavailable,
    Unsupported,
    Failed,
}

public sealed record SshShellCommandExecution(
    Guid SessionId,
    long Generation,
    Guid PaneId,
    SshShellCommandStatus Status,
    SshCommandResult? Result,
    TimeSpan Duration);

internal interface IEventConnectionContext
{
    Guid SessionId { get; }
}

public sealed class SshSessionRuntime : IAsyncDisposable
{
    private static readonly TimeSpan DefaultDockerListTimeout =
        TimeSpan.FromSeconds(10);
    private static readonly TimeSpan DefaultDockerActionTimeout =
        TimeSpan.FromSeconds(30);
    private readonly ISshConnectionFactory _factory;
    private readonly ISshConnectionInteraction _interaction;
    private readonly TimeSpan _dockerListTimeout;
    private readonly TimeSpan _dockerActionTimeout;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private readonly TaskCompletionSource<Exception?> _disposeCompletion = new(
        TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Channel<SshSessionChange> _changes = Channel.CreateUnbounded<SshSessionChange>(
        new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false,
            AllowSynchronousContinuations = false,
        });
    private readonly Dictionary<Guid, PaneRecord> _panes = [];
    private ISshSessionConnection? _connection;
    private CommandGeneration? _commandGeneration;
    private PendingConnectionState? _pendingConnection;
    private ConnectionAttempt? _attemptCancellation;
    private TaskCompletionSource? _lifecycleDrained;
    private SshSessionState _state;
    private long _generation;
    private int _lifecycleUsers;
    private int _monitorBusy;
    private int _disposed;

    public SshSessionRuntime(
        HostProfile host,
        ISshConnectionFactory factory,
        ISshConnectionInteraction interaction)
        : this(
            host,
            factory,
            interaction,
            DefaultDockerListTimeout)
    {
    }

    internal SshSessionRuntime(
        HostProfile host,
        ISshConnectionFactory factory,
        ISshConnectionInteraction interaction,
        TimeSpan dockerListTimeout)
        : this(
            host,
            factory,
            interaction,
            dockerListTimeout,
            DefaultDockerActionTimeout)
    {
    }

    internal SshSessionRuntime(
        HostProfile host,
        ISshConnectionFactory factory,
        ISshConnectionInteraction interaction,
        TimeSpan dockerListTimeout,
        TimeSpan dockerActionTimeout)
    {
        HostSnapshot = host ?? throw new ArgumentNullException(nameof(host));
        if (host.Protocol != ConnectionProtocol.Ssh)
        {
            throw new ArgumentException("The host is not configured for SSH.", nameof(host));
        }

        _factory = factory ?? throw new ArgumentNullException(nameof(factory));
        _interaction = interaction ?? throw new ArgumentNullException(nameof(interaction));
        _dockerListTimeout = dockerListTimeout > TimeSpan.Zero
            ? dockerListTimeout
            : throw new ArgumentOutOfRangeException(nameof(dockerListTimeout));
        _dockerActionTimeout = dockerActionTimeout > TimeSpan.Zero
            ? dockerActionTimeout
            : throw new ArgumentOutOfRangeException(nameof(dockerActionTimeout));
        Id = Guid.NewGuid();
    }

    public Guid Id { get; }

    public HostProfile HostSnapshot { get; private set; }

    public void UpdateHostForReconnect(HostProfile host)
    {
        ArgumentNullException.ThrowIfNull(host);
        lock (_gate)
        {
            ThrowIfDisposedLocked();
            if (_state is not (SshSessionState.Disconnected or SshSessionState.Failed or SshSessionState.Canceled))
            {
                throw new InvalidOperationException("Only a disconnected SSH session can reload its host.");
            }

            if (host.Id != HostSnapshot.Id || !HostIdentityComparer.AreSameEndpoint(HostSnapshot, host))
            {
                throw new ArgumentException("The SSH connection target changed.", nameof(host));
            }

            HostSnapshot = host;
        }
    }

    public long Generation
    {
        get
        {
            lock (_gate)
            {
                return _generation;
            }
        }
    }

    public SshSessionState State
    {
        get
        {
            lock (_gate)
            {
                return _state;
            }
        }
    }

    public IReadOnlyList<SshPaneHandle> Panes
    {
        get
        {
            lock (_gate)
            {
                return _panes.Values
                    .Select(static pane => pane.Lease)
                    .Where(static lease => lease is { IsEnded: false })
                    .Select(static lease => lease!.Handle)
                    .ToArray();
            }
        }
    }

    public ChannelReader<SshSessionChange> Changes => _changes.Reader;

    public async ValueTask<IAsyncDisposable> OpenTunnelAsync(
        long generation, SshTunnel rule, Action? onForwardError, CancellationToken cancellationToken)
    {
        ISshTunnelSession session;
        CancellationToken generationToken;
        lock (_gate)
        {
            if (_disposed != 0 || _generation != generation || _state != SshSessionState.Connected ||
                _commandGeneration is null)
            {
                throw new OperationCanceledException("The SSH connection is no longer active.");
            }

            session = _connection as ISshTunnelSession
                ?? throw new NotSupportedException("The SSH connection does not support port forwarding.");
            generationToken = _commandGeneration.Token;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, generationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            var tunnel = await session.OpenTunnelAsync(rule, onForwardError, timeout.Token).ConfigureAwait(false);
            lock (_gate)
            {
                if (!timeout.IsCancellationRequested && _generation == generation &&
                    _state == SshSessionState.Connected && _disposed == 0)
                {
                    return tunnel;
                }
            }

            await tunnel.DisposeAsync().ConfigureAwait(false);
            throw new OperationCanceledException(timeout.Token);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested &&
            !cancellationToken.IsCancellationRequested && !generationToken.IsCancellationRequested)
        {
            throw new TimeoutException("Opening the SSH tunnel timed out.");
        }
    }

    public bool CanSampleMonitor
    {
        get
        {
            lock (_gate)
            {
                return _disposed == 0 &&
                       _state == SshSessionState.Connected &&
                       _connection is ISshFixedCommandSession
                       {
                           CanRunFixedCommands: true
                       };
            }
        }
    }

    public bool CanRunShellCommands
    {
        get
        {
            lock (_gate)
            {
                return _disposed == 0 &&
                       _state == SshSessionState.Connected &&
                       _connection is ISshShellCommandSession
                       {
                           CanRunShellCommands: true
                       };
            }
        }
    }

    public async Task<SshMonitorSample> SampleMonitorAsync(
        CancellationToken cancellationToken) =>
        await SampleMonitorAsync(expectedGeneration: null, cancellationToken)
            .ConfigureAwait(false);

    public async Task<SshMonitorSample> SampleMonitorAsync(
        long? expectedGeneration,
        CancellationToken cancellationToken)
    {
        if (Interlocked.CompareExchange(ref _monitorBusy, 1, 0) != 0)
        {
            throw new InvalidOperationException(
                "An SSH monitor sample is already in progress.");
        }

        try
        {
            long generation;
            ISshSessionConnection connection;
            CommandGeneration monitor;
            CancellationTokenSource operation;
            lock (_gate)
            {
                ThrowIfDisposedLocked();
                if (_state != SshSessionState.Connected ||
                    expectedGeneration.HasValue && expectedGeneration != _generation ||
                    _connection is null ||
                    _commandGeneration is null)
                {
                    throw new InvalidOperationException(
                        "The SSH session is not connected.");
                }

                generation = _generation;
                connection = _connection;
                monitor = _commandGeneration;
                operation = CancellationTokenSource.CreateLinkedTokenSource(
                    cancellationToken,
                    monitor.Token);
            }

            using (operation)
            {
                operation.Token.ThrowIfCancellationRequested();
                SshMonitorSample sample;
                try
                {
                    if (connection is ISshFixedCommandSession
                        {
                            CanRunFixedCommands: true
                        } fixedCommandSession)
                    {
                        sample = await monitor.Sampler
                            .SampleAsync(
                                Id,
                                generation,
                                fixedCommandSession,
                                operation.Token)
                            .ConfigureAwait(false);
                    }
                    else
                    {
                        sample = monitor.Sampler.CreateUnsupportedSample(
                            Id,
                            generation);
                    }
                }
                catch (HostConnectionException exception)
                    when (exception.Error is HostConnectionError.Disconnected or
                        HostConnectionError.Network)
                {
                    MarkDisconnected(generation, exception);
                    throw new OperationCanceledException(
                        "The SSH connection was lost while sampling monitor metrics.",
                        exception,
                        operation.Token);
                }

                operation.Token.ThrowIfCancellationRequested();
                var connectionLost = false;
                lock (_gate)
                {
                    if (_disposed != 0 ||
                        _generation != generation ||
                        _state != SshSessionState.Connected ||
                        !ReferenceEquals(_connection, connection))
                    {
                        throw new OperationCanceledException(
                            "The SSH monitor sample belongs to an earlier connection.");
                    }

                    connectionLost = !connection.IsConnected;
                }

                if (connectionLost)
                {
                    var failure = new HostConnectionException(
                        HostConnectionError.Disconnected,
                        "The SSH connection closed while sampling monitor metrics.");
                    MarkDisconnected(generation, failure);
                    throw new OperationCanceledException(
                        "The SSH connection was lost while sampling monitor metrics.",
                        failure,
                        operation.Token);
                }

                return sample;
            }
        }
        finally
        {
            Volatile.Write(ref _monitorBusy, 0);
        }
    }

    public async Task<SshContainerEngine?> DetectContainerEngineAsync(long generation)
    {
        var execution = await ExecuteDockerCommandAsync(
            generation, null, null, _dockerListTimeout, CancellationToken.None, SshFixedAction.DetectContainerEngine)
            .ConfigureAwait(false);
        return execution.Result?.ContainerEngine;
    }

    /// <summary>
    /// Lists all running and stopped containers on the current SSH connection.
    /// </summary>
    /// <param name="generation">The connection generation captured by the caller.</param>
    /// <param name="cancellationToken">Cancels the request without changing the SSH session.</param>
    /// <returns>
    /// A terminal result bound to this session. Stale generations never return container rows.
    /// </returns>
    public async Task<SshDockerListResult> ListDockerContainersAsync(
        long generation,
        CancellationToken cancellationToken = default)
    {
        var execution = await ExecuteDockerReadAsync(
                generation,
                dockerCommand: null,
                containerId: null,
                cancellationToken)
            .ConfigureAwait(false);
        var status = ToDockerListStatus(execution.Status);
        IReadOnlyList<SshDockerContainer> containers =
            Array.Empty<SshDockerContainer>();
        if (execution.Result is { } result)
        {
            status = SshDockerListParser.Parse(result, out containers);
        }

        if (status != SshDockerListStatus.Available)
        {
            containers = Array.Empty<SshDockerContainer>();
        }

        return new SshDockerListResult(
            Id,
            generation,
            status,
            containers)
        {
            ContainerEngine = execution.Result?.ContainerEngine,
        };
    }

    public async Task<SshDockerOverview> ReadDockerOverviewAsync(
        long generation,
        DockerOverviewKind kind,
        CancellationToken cancellationToken)
    {
        var action = kind switch
        {
            DockerOverviewKind.Usage => SshFixedAction.ContainerUsage,
            DockerOverviewKind.Images => SshFixedAction.ListDockerImages,
            DockerOverviewKind.Volumes => SshFixedAction.ListDockerVolumes,
            DockerOverviewKind.Networks => SshFixedAction.ListDockerNetworks,
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
        var execution = await ExecuteDockerCommandAsync(
            generation, null, null, _dockerListTimeout, cancellationToken, action).ConfigureAwait(false);
        return execution.Result is { } result
            ? SshDockerOverview.Parse(kind, result)
            : new SshDockerOverview(ToDockerListStatus(ToDockerReadStatus(execution.Status)), []);
    }

    public bool CanOpenDockerTerminal
    {
        get
        {
            lock (_gate)
            {
                return _state == SshSessionState.Connected &&
                    _connection is ISshDockerTerminalSession { CanOpenDockerTerminal: true };
            }
        }
    }

    public async Task<ISshTerminalChannel> OpenDockerTerminalAsync(
        long generation, string containerId, PtySize size, CancellationToken cancellationToken)
    {
        SshDockerContainerId.Validate(containerId);
        ArgumentNullException.ThrowIfNull(size);
        cancellationToken.ThrowIfCancellationRequested();
        var list = await ListDockerContainersAsync(generation, cancellationToken).ConfigureAwait(false);
        if (list.Status == SshDockerListStatus.TimedOut)
        {
            throw new TimeoutException("Checking Docker container state timed out.");
        }

        if (list.Status != SshDockerListStatus.Available)
        {
            throw new InvalidOperationException("Docker container state could not be verified.");
        }

        if (!list.Containers.Any(item => item.Id == containerId && item.IsRunning))
        {
            throw new SshDockerContainerNotRunningException();
        }

        ISshDockerTerminalSession terminal;
        CancellationToken generationToken;
        lock (_gate)
        {
            if (_disposed != 0 || _generation != generation ||
                _state != SshSessionState.Connected || _commandGeneration is null)
            {
                throw new OperationCanceledException("The Docker terminal belongs to an earlier SSH connection.");
            }

            terminal = _connection as ISshDockerTerminalSession
                ?? throw new NotSupportedException("The SSH connection does not support Docker terminals.");
            generationToken = _commandGeneration.Token;
        }

        using var operation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, generationToken);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(operation.Token);
        timeout.CancelAfter(_dockerListTimeout);
        ISshTerminalChannel? channel = null;
        try
        {
            channel = await terminal.OpenDockerTerminalAsync(containerId, size, timeout.Token).ConfigureAwait(false);
            timeout.Token.ThrowIfCancellationRequested();
            lock (_gate)
            {
                if (_disposed != 0 || _generation != generation ||
                    _state != SshSessionState.Connected || !ReferenceEquals(_connection, terminal))
                {
                    throw new OperationCanceledException("The Docker terminal belongs to an earlier SSH connection.");
                }

                var opened = channel;
                channel = null;
                return opened;
            }
        }
        catch (OperationCanceledException) when (!operation.IsCancellationRequested && timeout.IsCancellationRequested)
        {
            throw new TimeoutException("Opening the Docker terminal timed out.");
        }
        finally
        {
            if (channel is not null)
            {
                await channel.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Reads the projected detail fields for one existing Docker container.
    /// </summary>
    public async Task<SshDockerDetailsResult> GetDockerContainerDetailsAsync(
        long generation,
        string containerId,
        CancellationToken cancellationToken = default)
    {
        SshDockerContainerId.Validate(containerId);
        cancellationToken.ThrowIfCancellationRequested();

        var execution = await ExecuteDockerReadAsync(
                generation,
                SshDockerCommand.Inspect,
                containerId,
                cancellationToken)
            .ConfigureAwait(false);
        var status = execution.Status;
        SshDockerContainerDetails? details = null;
        if (execution.Result is { } result)
        {
            status = SshDockerReadParser.ParseDetails(
                result,
                containerId,
                out details);
        }

        if (status != SshDockerReadStatus.Available)
        {
            details = null;
        }

        return new SshDockerDetailsResult(
            Id,
            generation,
            containerId,
            status,
            details);
    }

    /// <summary>
    /// Reads a bounded tail of one existing container's logs.
    /// </summary>
    public async Task<SshDockerLogsResult> GetDockerContainerLogsAsync(
        long generation,
        string containerId,
        CancellationToken cancellationToken = default)
    {
        SshDockerContainerId.Validate(containerId);
        cancellationToken.ThrowIfCancellationRequested();

        var execution = await ExecuteDockerReadAsync(
                generation,
                SshDockerCommand.Logs,
                containerId,
                cancellationToken)
            .ConfigureAwait(false);
        var status = execution.Status;
        var content = string.Empty;
        var truncated = false;
        if (execution.Result is { } result)
        {
            status = SshDockerReadParser.ParseLogs(
                result,
                out content,
                out truncated);
        }

        if (status != SshDockerReadStatus.Available)
        {
            content = string.Empty;
            truncated = false;
        }

        return new SshDockerLogsResult(
            Id,
            generation,
            containerId,
            status,
            content,
            truncated);
    }

    /// <summary>
    /// Executes one fixed Docker container lifecycle command.
    /// </summary>
    /// <param name="generation">The connection generation captured by the caller.</param>
    /// <param name="containerId">The full validated container identifier.</param>
    /// <param name="action">The lifecycle action to execute.</param>
    /// <param name="cancellationToken">Cancels the request without changing the SSH session.</param>
    /// <returns>
    /// A terminal command result bound to this session. Successful commands still require
    /// a new list query to determine the final container state.
    /// </returns>
    public async Task<SshDockerActionResult> ExecuteDockerContainerActionAsync(
        long generation,
        string containerId,
        SshDockerContainerAction action,
        CancellationToken cancellationToken = default)
    {
        SshDockerContainerId.Validate(containerId);
        cancellationToken.ThrowIfCancellationRequested();
        var command = ToDockerCommand(action);

        var execution = await ExecuteDockerCommandAsync(
                generation,
                command,
                containerId,
                _dockerActionTimeout,
                cancellationToken)
            .ConfigureAwait(false);
        var status = execution.Status switch
        {
            SshDockerExecutionStatus.Completed when execution.Result is { } result =>
                SshDockerActionParser.Parse(result, action),
            SshDockerExecutionStatus.Completed =>
                throw new InvalidOperationException(
                    "The Docker action did not return a command result."),
            SshDockerExecutionStatus.SessionUnavailable =>
                SshDockerActionStatus.SessionUnavailable,
            SshDockerExecutionStatus.Unsupported =>
                SshDockerActionStatus.Unsupported,
            SshDockerExecutionStatus.TimedOut =>
                SshDockerActionStatus.TimedOut,
            _ => SshDockerActionStatus.Failed,
        };

        return new SshDockerActionResult(
            Id,
            generation,
            containerId,
            action,
            status);
    }

    public async Task<SshShellCommandExecution> ExecuteShellCommandAsync(
        long generation,
        Guid paneId,
        string command,
        string workingDirectory,
        int timeoutSeconds,
        CancellationToken cancellationToken = default)
    {
        if (paneId == Guid.Empty ||
            !ShellCommandPolicy.TryValidateCommand(command, out _) ||
            !ShellCommandPolicy.IsSafeWorkingDirectory(workingDirectory) ||
            !ShellCommandPolicy.TryValidateTimeout(timeoutSeconds, out _))
        {
            throw new ArgumentException("The Shell command request is invalid.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        ISshShellCommandSession connection;
        CommandGeneration commandGeneration;
        CancellationToken generationToken;
        lock (_gate)
        {
            if (_disposed != 0 ||
                generation != _generation ||
                _state != SshSessionState.Connected ||
                _connection is null ||
                _commandGeneration is null ||
                !_panes.TryGetValue(paneId, out var pane) ||
                pane.Lease is not { IsEnded: false } lease ||
                lease.Generation != generation)
            {
                return new(
                    Id,
                    generation,
                    paneId,
                    SshShellCommandStatus.SessionUnavailable,
                    null,
                    TimeSpan.Zero);
            }

            if (_connection is not ISshShellCommandSession
                {
                    CanRunShellCommands: true
                } shellCommandSession)
            {
                return new(
                    Id,
                    generation,
                    paneId,
                    SshShellCommandStatus.Unsupported,
                    null,
                    TimeSpan.Zero);
            }

            connection = shellCommandSession;
            commandGeneration = _commandGeneration;
            generationToken = commandGeneration.Token;
        }

        using var operation = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            generationToken);
        using var timeout =
            CancellationTokenSource.CreateLinkedTokenSource(operation.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        var started = Stopwatch.GetTimestamp();
        SshCommandResult? result = null;
        var status = SshShellCommandStatus.Failed;
        HostConnectionException? disconnectedFailure = null;
        try
        {
            result = await connection.RunShellCommandAsync(
                    command,
                    workingDirectory,
                    TimeSpan.FromSeconds(timeoutSeconds),
                    timeout.Token)
                .ConfigureAwait(false);
            status = SshShellCommandStatus.Completed;
        }
        catch (OperationCanceledException exception)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException(
                    "The Shell command was canceled.",
                    exception,
                    cancellationToken);
            }

            if (generationToken.IsCancellationRequested)
            {
                status = SshShellCommandStatus.SessionUnavailable;
            }
            else if (timeout.IsCancellationRequested)
            {
                status = SshShellCommandStatus.TimedOut;
            }
            else
            {
                throw;
            }
        }
        catch (HostConnectionException exception)
        {
            status = exception.Error switch
            {
                HostConnectionError.Timeout =>
                    SshShellCommandStatus.TimedOut,
                HostConnectionError.Disconnected or
                    HostConnectionError.Network =>
                    SshShellCommandStatus.SessionUnavailable,
                _ => SshShellCommandStatus.Failed,
            };
            if (exception.Error is HostConnectionError.Disconnected or
                HostConnectionError.Network)
            {
                disconnectedFailure = exception;
            }
        }
        catch (NotSupportedException)
        {
            status = SshShellCommandStatus.Unsupported;
        }
        catch (ObjectDisposedException)
        {
            status = SshShellCommandStatus.SessionUnavailable;
        }
        catch (ArgumentException)
        {
            status = SshShellCommandStatus.Failed;
        }

        var duration = Stopwatch.GetElapsedTime(started);
        var connectionLost = false;
        var sessionUnavailable = false;
        lock (_gate)
        {
            if (_disposed != 0 ||
                generation != _generation ||
                _state != SshSessionState.Connected ||
                generationToken.IsCancellationRequested ||
                !ReferenceEquals(_commandGeneration, commandGeneration) ||
                !ReferenceEquals(_connection, connection))
            {
                sessionUnavailable = true;
            }
            else if (disconnectedFailure is not null || !connection.IsConnected)
            {
                connectionLost = true;
            }
            else if (status == SshShellCommandStatus.Completed &&
                timeout.IsCancellationRequested)
            {
                status = SshShellCommandStatus.TimedOut;
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (sessionUnavailable)
        {
            return new(
                Id,
                generation,
                paneId,
                SshShellCommandStatus.SessionUnavailable,
                null,
                duration);
        }

        if (connectionLost)
        {
            MarkDisconnected(generation, disconnectedFailure);
            return new(
                Id,
                generation,
                paneId,
                SshShellCommandStatus.SessionUnavailable,
                null,
                duration);
        }

        return new(
            Id,
            generation,
            paneId,
            status,
            status == SshShellCommandStatus.Completed ? result : null,
            duration);
    }

    public async Task<IReadOnlyList<SshPaneHandle>> StartAsync(
        PtySize initialSize,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(initialSize);
        await EnterLifecycleAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            long generation;
            ConnectionAttempt attempt;
            var paneId = Guid.NewGuid();
            lock (_gate)
            {
                ThrowIfDisposedLocked();
                if (_panes.Count != 0 ||
                    _state is not (SshSessionState.Created or
                        SshSessionState.Disconnected or
                        SshSessionState.Failed or
                        SshSessionState.Canceled))
                {
                    throw new InvalidOperationException("The SSH session has already been started.");
                }

                generation = ++_generation;
                attempt = new ConnectionAttempt(cancellationToken, _lifetime.Token);
                _attemptCancellation = attempt;
                SetStateLocked(generation, SshSessionState.AwaitingCredentials);
            }

            try
            {
                PreparedConnection? prepared = null;
                try
                {
                    prepared = await ConnectAndOpenAsync(
                        generation,
                        [new PaneSpecification(paneId, initialSize)],
                        attempt.Token).ConfigureAwait(false);
                    return CommitInitial(generation, prepared);
                }
                catch (Exception exception)
                {
                    var failure = exception;
                    if (prepared is not null)
                    {
                        var cleanupErrors = await DisposePreparedAsync(prepared).ConfigureAwait(false);
                        failure = CombineFailure(exception, cleanupErrors);
                    }

                    TransitionAttemptFailure(generation, failure);
                    throw failure;
                }
            }
            finally
            {
                ClearAttempt(attempt);
            }
        }
        finally
        {
            ExitLifecycle();
        }
    }

    public async Task<SshPaneHandle> OpenPaneAsync(
        PtySize size,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(size);
        await EnterLifecycleAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            long generation;
            ISshSessionConnection connection;
            lock (_gate)
            {
                ThrowIfDisposedLocked();
                if (_state != SshSessionState.Connected || _connection is null)
                {
                    throw new InvalidOperationException("The SSH session is not connected.");
                }

                generation = _generation;
                connection = _connection;
            }

            using var operation = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                _lifetime.Token);
            operation.Token.ThrowIfCancellationRequested();
            ISshTerminalChannel? channel = null;
            try
            {
                channel = await connection.OpenTerminalAsync(size, operation.Token)
                    .ConfigureAwait(false);
                operation.Token.ThrowIfCancellationRequested();

                lock (_gate)
                {
                    if (_disposed != 0 ||
                        _generation != generation ||
                        _state != SshSessionState.Connected ||
                        !ReferenceEquals(_connection, connection))
                    {
                        throw new ObjectDisposedException(nameof(SshSessionRuntime));
                    }

                    var paneId = Guid.NewGuid();
                    var record = new PaneRecord(size);
                    var lease = new PaneLease(this, paneId, generation, size, channel);
                    record.Lease = lease;
                    _panes.Add(paneId, record);
                    channel = null;
                    return lease.Handle;
                }
            }
            catch (Exception exception)
            {
                var cleanupErrors = new List<Exception>();
                if (channel is not null)
                {
                    cleanupErrors = await DisposeResourcesAsync(
                        connection: null,
                        [channel]).ConfigureAwait(false);
                }

                throw CombineFailure(exception, cleanupErrors);
            }
        }
        finally
        {
            ExitLifecycle();
        }
    }

    public async Task<IReadOnlyList<SshPaneHandle>> ReconnectAsync(
        CancellationToken cancellationToken)
    {
        await EnterLifecycleAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            long generation;
            PaneSpecification[] paneSpecifications;
            ISshSessionConnection? oldConnection;
            ISshTerminalChannel[] oldChannels;
            CommandGeneration? commandGeneration;
            ConnectionAttempt attempt;

            lock (_gate)
            {
                ThrowIfDisposedLocked();
                if (_panes.Count == 0)
                {
                    throw new InvalidOperationException("The SSH session has no panes to reconnect.");
                }

                if (_state is not (SshSessionState.Connected or
                    SshSessionState.Disconnected or
                    SshSessionState.Failed or
                    SshSessionState.Canceled))
                {
                    throw new InvalidOperationException("The SSH session cannot reconnect in its current state.");
                }

                generation = ++_generation;
                paneSpecifications = _panes
                    .Select(static pair => new PaneSpecification(pair.Key, pair.Value.Size))
                    .ToArray();
                oldChannels = DetachLeasesLocked();
                oldConnection = _connection;
                _connection = null;
                commandGeneration = DetachCommandGenerationLocked();
                attempt = new ConnectionAttempt(cancellationToken, _lifetime.Token);
                _attemptCancellation = attempt;
                SetStateLocked(generation, SshSessionState.Reconnecting);
            }

            try
            {
                var commandFailure = CancelAndDisposeCommandGeneration(
                    commandGeneration);
                var oldCleanupErrors = await DisposeResourcesAsync(
                    oldConnection,
                    oldChannels).ConfigureAwait(false);
                if (commandFailure is not null)
                {
                    oldCleanupErrors.Insert(0, commandFailure);
                }

                if (oldCleanupErrors.Count > 0)
                {
                    var cleanupFailure = new AggregateException(
                        "The previous SSH connection could not be fully released.",
                        oldCleanupErrors);
                    TransitionAttemptFailure(generation, cleanupFailure);
                    throw cleanupFailure;
                }

                PreparedConnection? prepared = null;
                try
                {
                    prepared = await ConnectAndOpenAsync(
                        generation,
                        paneSpecifications,
                        attempt.Token).ConfigureAwait(false);
                    return CommitReconnect(generation, prepared);
                }
                catch (Exception exception)
                {
                    var failure = exception;
                    if (prepared is not null)
                    {
                        var cleanupErrors = await DisposePreparedAsync(prepared).ConfigureAwait(false);
                        failure = CombineFailure(exception, cleanupErrors);
                    }

                    TransitionAttemptFailure(generation, failure);
                    throw failure;
                }
            }
            finally
            {
                ClearAttempt(attempt);
            }
        }
        finally
        {
            ExitLifecycle();
        }
    }

    public async ValueTask ClosePaneAsync(Guid paneId)
    {
        ISshTerminalChannel? channel = null;
        ISshSessionConnection? connection = null;
        CommandGeneration? commandGeneration = null;
        PendingConnectionState? pendingConnection = null;
        var closedSession = false;
        lock (_gate)
        {
            if (!_panes.TryGetValue(paneId, out var record))
            {
                return;
            }

            ThrowIfDisposedLocked();
            if (_attemptCancellation is not null)
            {
                throw new InvalidOperationException("The SSH pane layout is frozen while connecting.");
            }

            _panes.Remove(paneId);
            if (record.Lease is { } lease)
            {
                lease.MarkEnded();
                record.Lease = null;
                channel = lease.Channel;
            }

            if (_panes.Count == 0)
            {
                connection = _connection;
                _connection = null;
                commandGeneration = DetachCommandGenerationLocked();
                pendingConnection = DetachPendingConnectionLocked();
                SetStateLocked(_generation, SshSessionState.Closed);
                _changes.Writer.TryComplete();
                closedSession = true;
            }
        }

        var errors = new List<Exception>();
        var commandFailure = CancelAndDisposeCommandGeneration(commandGeneration);
        if (commandFailure is not null)
        {
            errors.Add(commandFailure);
        }

        if (closedSession)
        {
            try
            {
                await _lifetime.CancelAsync().ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                errors.Add(exception);
            }

            try
            {
                await CancelCurrentAttemptAsync().ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                errors.Add(exception);
            }
        }

        if (pendingConnection is not null)
        {
            try
            {
                await pendingConnection.DisposeConnectionAsync().ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                errors.Add(exception);
            }
        }

        ISshTerminalChannel[] channels = channel is null
            ? Array.Empty<ISshTerminalChannel>()
            : [channel];
        errors.AddRange(
            await DisposeResourcesAsync(connection, channels).ConfigureAwait(false));
        if (errors.Count > 0)
        {
            throw new AggregateException("The SSH pane could not be fully closed.", errors);
        }
    }

    public async ValueTask DisconnectAsync()
    {
        PendingConnectionState? pendingConnection;
        CommandGeneration? commandGeneration;
        lock (_gate)
        {
            if (_disposed != 0 || _state == SshSessionState.Closed)
            {
                return;
            }

            pendingConnection = DetachPendingConnectionLocked();
            commandGeneration = DetachCommandGenerationLocked();
        }

        var errors = new List<Exception>();
        var commandFailure = CancelAndDisposeCommandGeneration(commandGeneration);
        if (commandFailure is not null)
        {
            errors.Add(commandFailure);
        }

        try
        {
            await CancelCurrentAttemptAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            errors.Add(exception);
        }

        if (pendingConnection is not null)
        {
            try
            {
                await pendingConnection.DisposeConnectionAsync().ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                errors.Add(exception);
            }
        }

        try
        {
            await EnterLifecycleAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            errors.Add(exception);
            throw new AggregateException("The SSH connection could not be fully closed.", errors);
        }

        try
        {
            ISshSessionConnection? connection;
            ISshTerminalChannel[] channels;
            lock (_gate)
            {
                if (_disposed != 0 || _state == SshSessionState.Closed)
                {
                    connection = null;
                    channels = Array.Empty<ISshTerminalChannel>();
                }
                else
                {
                    connection = _connection;
                    _connection = null;
                    channels = DetachLeasesLocked();
                    if (_state != SshSessionState.Disconnected)
                    {
                        SetStateLocked(_generation, SshSessionState.Disconnected);
                    }
                }
            }

            errors.AddRange(
                await DisposeResourcesAsync(connection, channels).ConfigureAwait(false));
        }
        finally
        {
            ExitLifecycle();
        }

        if (errors.Count > 0)
        {
            throw new AggregateException("The SSH connection could not be fully closed.", errors);
        }
    }

    public async ValueTask DisposeAsync()
    {
        bool ownedDisposal;
        lock (_gate)
        {
            ownedDisposal = _disposed == 0;
            if (ownedDisposal)
            {
                _disposed = 1;
            }
        }

        if (!ownedDisposal)
        {
            var existingFailure = await _disposeCompletion.Task.ConfigureAwait(false);
            if (existingFailure is not null)
            {
                throw existingFailure;
            }

            return;
        }

        try
        {
            await DisposeCoreAsync().ConfigureAwait(false);
            _disposeCompletion.TrySetResult(null);
        }
        catch (Exception exception)
        {
            _disposeCompletion.TrySetResult(exception);
            throw;
        }
    }

    private async Task DisposeCoreAsync()
    {
        var errors = new List<Exception>();
        Task lifetimeCancellation;
        try
        {
            lifetimeCancellation = _lifetime.CancelAsync();
        }
        catch (Exception exception)
        {
            lifetimeCancellation = Task.FromException(exception);
        }

        var attemptCancellation = CancelCurrentAttemptAsync();

        ISshSessionConnection? connection;
        PendingConnectionState? pendingConnection;
        CommandGeneration? commandGeneration;
        ISshTerminalChannel[] channels;
        lock (_gate)
        {
            connection = _connection;
            _connection = null;
            pendingConnection = DetachPendingConnectionLocked();
            commandGeneration = DetachCommandGenerationLocked();
            channels = DetachLeasesLocked();
            _panes.Clear();
            SetStateLocked(_generation, SshSessionState.Closed);
            _changes.Writer.TryComplete();
        }

        var commandFailure = CancelAndDisposeCommandGeneration(commandGeneration);
        if (commandFailure is not null)
        {
            errors.Add(commandFailure);
        }

        var pendingCleanup = pendingConnection?.DisposeConnectionAsync();
        var resourceCleanup = DisposeResourcesAsync(connection, channels);
        await WaitForLifecycleUsersAsync().ConfigureAwait(false);

        try
        {
            await lifetimeCancellation.ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            errors.Add(exception);
        }

        try
        {
            await attemptCancellation.ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            errors.Add(exception);
        }

        if (pendingCleanup is not null)
        {
            try
            {
                await pendingCleanup.ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                errors.Add(exception);
            }
        }

        errors.AddRange(await resourceCleanup.ConfigureAwait(false));
        try
        {
            _lifecycle.Dispose();
        }
        catch (Exception exception)
        {
            errors.Add(exception);
        }

        try
        {
            _lifetime.Dispose();
        }
        catch (Exception exception)
        {
            errors.Add(exception);
        }

        if (errors.Count > 0)
        {
            throw new AggregateException("The SSH session could not be fully closed.", errors);
        }
    }

    private async Task<PreparedConnection> ConnectAndOpenAsync(
        long generation,
        IReadOnlyList<PaneSpecification> paneSpecifications,
        CancellationToken cancellationToken)
    {
        ISshSessionConnection? connection = null;
        PendingConnectionState? pendingConnection = null;
        var panes = new List<PreparedPane>(paneSpecifications.Count);
        try
        {
            connection = await _factory.ConnectAsync(
                HostSnapshot,
                _interaction,
                new ConnectionProgress(this, generation),
                cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            lock (_gate)
            {
                if (_disposed != 0 ||
                    generation != _generation ||
                    _state == SshSessionState.Closed)
                {
                    throw new ObjectDisposedException(nameof(SshSessionRuntime));
                }

                if (cancellationToken.IsCancellationRequested)
                {
                    throw new OperationCanceledException(cancellationToken);
                }

                pendingConnection = new PendingConnectionState(connection);
                _pendingConnection = pendingConnection;
            }

            foreach (var paneSpecification in paneSpecifications)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var channel = await connection
                    .OpenTerminalAsync(paneSpecification.Size, cancellationToken)
                    .ConfigureAwait(false);
                panes.Add(new PreparedPane(
                    paneSpecification.Id,
                    paneSpecification.Size,
                    channel));
                cancellationToken.ThrowIfCancellationRequested();
            }

            return new PreparedConnection(pendingConnection, panes);
        }
        catch (Exception exception)
        {
            var errors = new List<Exception>();
            foreach (var pane in panes)
            {
                try
                {
                    await pane.Channel.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception cleanupException)
                {
                    errors.Add(cleanupException);
                }
            }

            if (connection is not null)
            {
                if (pendingConnection is null)
                {
                    try
                    {
                        await connection.DisposeAsync().ConfigureAwait(false);
                    }
                    catch (Exception cleanupException)
                    {
                        errors.Add(cleanupException);
                    }
                }
                else
                {
                    lock (_gate)
                    {
                        if (ReferenceEquals(_pendingConnection, pendingConnection))
                        {
                            _pendingConnection = null;
                        }
                    }

                    try
                    {
                        await pendingConnection.DisposeConnectionAsync().ConfigureAwait(false);
                    }
                    catch (Exception cleanupException)
                    {
                        errors.Add(cleanupException);
                    }
                }
            }

            throw CombineFailure(exception, errors);
        }
    }

    private IReadOnlyList<SshPaneHandle> CommitInitial(
        long generation,
        PreparedConnection prepared)
    {
        lock (_gate)
        {
            if (_disposed != 0 ||
                _generation != generation ||
                _state == SshSessionState.Closed)
            {
                throw new ObjectDisposedException(nameof(SshSessionRuntime));
            }

            var record = new PaneRecord(prepared.Panes[0].Size);
            var lease = new PaneLease(
                this,
                prepared.Panes[0].Id,
                generation,
                prepared.Panes[0].Size,
                prepared.Panes[0].Channel);
            record.Lease = lease;
            TakePendingConnectionForCommitLocked(prepared.Pending);
            _panes.Add(prepared.Panes[0].Id, record);
            _connection = prepared.Connection;
            BeginCommandGenerationLocked();
            SetStateLocked(generation, SshSessionState.Connected);
            return [lease.Handle];
        }
    }

    private IReadOnlyList<SshPaneHandle> CommitReconnect(
        long generation,
        PreparedConnection prepared)
    {
        lock (_gate)
        {
            if (_disposed != 0 ||
                _generation != generation ||
                _state == SshSessionState.Closed)
            {
                throw new ObjectDisposedException(nameof(SshSessionRuntime));
            }

            var staged = new List<(PaneRecord Record, PaneLease Lease)>(prepared.Panes.Count);
            foreach (var pane in prepared.Panes)
            {
                if (!_panes.TryGetValue(pane.Id, out var record) ||
                    record.Lease is not null)
                {
                    throw new InvalidOperationException("The SSH pane layout changed during reconnect.");
                }

                var lease = new PaneLease(
                    this,
                    pane.Id,
                    generation,
                    pane.Size,
                    pane.Channel);
                staged.Add((record, lease));
            }

            TakePendingConnectionForCommitLocked(prepared.Pending);
            foreach (var item in staged)
            {
                item.Record.Size = item.Lease.Size;
                item.Record.Lease = item.Lease;
            }

            _connection = prepared.Connection;
            BeginCommandGenerationLocked();
            SetStateLocked(generation, SshSessionState.Connected);
            return staged.Select(static item => item.Lease.Handle).ToArray();
        }
    }

    private async Task<List<Exception>> DisposePreparedAsync(PreparedConnection prepared)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_pendingConnection, prepared.Pending))
            {
                _pendingConnection = null;
            }
        }

        List<Exception> errors;
        try
        {
            await prepared.Pending.DisposeConnectionAsync().ConfigureAwait(false);
            errors = [];
        }
        catch (Exception exception)
        {
            errors = [exception];
        }

        errors.AddRange(await DisposeResourcesAsync(
            connection: null,
            prepared.Panes.Select(static pane => pane.Channel).ToArray()).ConfigureAwait(false));

        return errors;
    }

    private static async Task<List<Exception>> DisposeResourcesAsync(
        ISshSessionConnection? connection,
        IReadOnlyList<ISshTerminalChannel> channels)
    {
        var errors = new List<Exception>();
        if (connection is not null)
        {
            try
            {
                await connection.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                errors.Add(exception);
            }
        }

        foreach (var channel in channels)
        {
            try
            {
                await channel.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                errors.Add(exception);
            }
        }

        return errors;
    }

    private PendingConnectionState? DetachPendingConnectionLocked()
    {
        var connection = _pendingConnection;
        _pendingConnection = null;
        return connection;
    }

    private bool TryTakePendingConnectionLocked(PendingConnectionState connection)
    {
        if (!ReferenceEquals(_pendingConnection, connection))
        {
            return false;
        }

        _pendingConnection = null;
        return true;
    }

    private void TakePendingConnectionForCommitLocked(PendingConnectionState connection)
    {
        if (!TryTakePendingConnectionLocked(connection))
        {
            throw new ObjectDisposedException(nameof(SshSessionRuntime));
        }
    }

    private ISshTerminalChannel[] DetachLeasesLocked()
    {
        var channels = new List<ISshTerminalChannel>(_panes.Count);
        foreach (var record in _panes.Values)
        {
            if (record.Lease is not { } lease)
            {
                continue;
            }

            lease.MarkEnded();
            channels.Add(lease.Channel);
            record.Lease = null;
        }

        return channels.ToArray();
    }

    private void BeginCommandGenerationLocked()
    {
        if (_commandGeneration is not null)
        {
            throw new InvalidOperationException(
                "The previous SSH command generation was not released.");
        }

        _commandGeneration = new CommandGeneration(_lifetime.Token);
    }

    private CommandGeneration? DetachCommandGenerationLocked()
    {
        var generation = _commandGeneration;
        _commandGeneration = null;
        return generation;
    }

    private static Exception? CancelAndDisposeCommandGeneration(
        CommandGeneration? generation)
    {
        return generation?.CancelAndDispose();
    }

    private void ReportConnectionPhase(long generation, SshConnectionPhase phase)
    {
        lock (_gate)
        {
            if (_disposed != 0 ||
                generation != _generation ||
                _state is SshSessionState.Connected or
                    SshSessionState.Disconnected or
                    SshSessionState.Failed or
                    SshSessionState.Canceled or
                    SshSessionState.Closed)
            {
                return;
            }

            var state = phase switch
            {
                SshConnectionPhase.AwaitingCredentials => SshSessionState.AwaitingCredentials,
                SshConnectionPhase.EstablishingTransport => SshSessionState.Connecting,
                SshConnectionPhase.VerifyingHostKey => SshSessionState.VerifyingHostKey,
                SshConnectionPhase.AwaitingHostKeyDecision => SshSessionState.AwaitingHostKey,
                SshConnectionPhase.Authenticating => SshSessionState.Authenticating,
                _ => throw new ArgumentOutOfRangeException(nameof(phase)),
            };
            SetStateLocked(generation, state);
        }
    }

    private void TransitionAttemptFailure(long generation, Exception exception)
    {
        lock (_gate)
        {
            if (_disposed != 0 ||
                generation != _generation ||
                _state is SshSessionState.Connected or
                    SshSessionState.Disconnected or
                    SshSessionState.Closed)
            {
                return;
            }

            var hostFailure = FindException<HostConnectionException>(exception);
            var canceled = exception is OperationCanceledException;
            SetStateLocked(
                generation,
                canceled ? SshSessionState.Canceled : SshSessionState.Failed,
                canceled ? null : hostFailure?.Error ?? HostConnectionError.Network,
                canceled ? null : hostFailure?.Message);
        }
    }

    private void MarkDisconnected(long generation, Exception? exception)
    {
        CommandGeneration? commandGeneration;
        lock (_gate)
        {
            if (_disposed != 0 ||
                generation != _generation ||
                _state != SshSessionState.Connected)
            {
                return;
            }

            foreach (var record in _panes.Values)
            {
                record.Lease?.MarkEnded();
            }

            commandGeneration = DetachCommandGenerationLocked();
            var hostFailure = FindException<HostConnectionException>(exception);
            SetStateLocked(
                generation,
                SshSessionState.Disconnected,
                hostFailure?.Error ??
                    (exception is null ? HostConnectionError.Disconnected : HostConnectionError.Network),
                hostFailure?.Message);
        }

        var commandFailure = CancelAndDisposeCommandGeneration(commandGeneration);
        if (commandFailure is not null)
        {
            System.Diagnostics.Trace.TraceError(
                "Canceling SSH command generation {0} failed: {1}",
                generation,
                commandFailure);
        }
    }

    private void SetStateLocked(
        long generation,
        SshSessionState state,
        HostConnectionError? error = null,
        string? detail = null)
    {
        if (generation != _generation || _state == state)
        {
            return;
        }

        _state = state;
        _changes.Writer.TryWrite(new SshSessionChange(Id, generation, state, error, detail));
    }

    private void ClearAttempt(ConnectionAttempt attempt)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_attemptCancellation, attempt))
            {
                _attemptCancellation = null;
            }
        }

        attempt.Complete();
    }

    private async Task CancelCurrentAttemptAsync()
    {
        ConnectionAttempt? attempt;
        lock (_gate)
        {
            attempt = _attemptCancellation;
            if (attempt is null)
            {
                return;
            }

            if (!attempt.TryBeginCancel())
            {
                throw new InvalidOperationException("The SSH connection attempt has already completed.");
            }
        }

        await attempt.CancelAsync().ConfigureAwait(false);
    }

    private async ValueTask EnterLifecycleAsync(CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            ThrowIfDisposedLocked();
            _lifecycleUsers++;
        }

        try
        {
            await _lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            CompleteLifecycleUser();
            throw;
        }
    }

    private void ExitLifecycle()
    {
        try
        {
            _lifecycle.Release();
        }
        finally
        {
            CompleteLifecycleUser();
        }
    }

    private void CompleteLifecycleUser()
    {
        lock (_gate)
        {
            if (--_lifecycleUsers == 0)
            {
                _lifecycleDrained?.TrySetResult();
                _lifecycleDrained = null;
            }
        }
    }

    private Task WaitForLifecycleUsersAsync()
    {
        lock (_gate)
        {
            if (_lifecycleUsers == 0)
            {
                return Task.CompletedTask;
            }

            return (_lifecycleDrained ??= new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        }
    }

    private void ThrowIfDisposedLocked()
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
    }

    private enum SshDockerExecutionStatus
    {
        Completed,
        SessionUnavailable,
        Unsupported,
        TimedOut,
        Failed,
    }

    private async Task<(SshCommandResult? Result, SshDockerReadStatus Status)>
        ExecuteDockerReadAsync(
            long generation,
            SshDockerCommand? dockerCommand,
            string? containerId,
            CancellationToken cancellationToken)
    {
        var execution = await ExecuteDockerCommandAsync(
                generation,
                dockerCommand,
                containerId,
                _dockerListTimeout,
                cancellationToken)
            .ConfigureAwait(false);
        return (execution.Result, ToDockerReadStatus(execution.Status));
    }

    private async Task<(SshCommandResult? Result, SshDockerExecutionStatus Status)>
        ExecuteDockerCommandAsync(
            long generation,
            SshDockerCommand? dockerCommand,
            string? containerId,
            TimeSpan commandTimeout,
            CancellationToken cancellationToken,
            SshFixedAction listAction = SshFixedAction.ListContainers)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ISshFixedCommandSession connection;
        CommandGeneration commandGeneration;
        CancellationToken generationToken;
        lock (_gate)
        {
            if (_disposed != 0 ||
                generation != _generation ||
                _state != SshSessionState.Connected ||
                _connection is null ||
                _commandGeneration is null)
            {
                return (null, SshDockerExecutionStatus.SessionUnavailable);
            }

            var candidate = _connection as ISshFixedCommandSession;
            if (candidate is null ||
                !candidate.CanRunFixedCommands ||
                dockerCommand is not null &&
                candidate is not ISshDockerCommandSession)
            {
                return (null, SshDockerExecutionStatus.Unsupported);
            }

            connection = candidate;
            commandGeneration = _commandGeneration;
            generationToken = commandGeneration.Token;
        }

        using var operation = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            generationToken);
        using var timeout =
            CancellationTokenSource.CreateLinkedTokenSource(operation.Token);
        timeout.CancelAfter(commandTimeout);

        SshCommandResult? result = null;
        var status = SshDockerExecutionStatus.Failed;
        HostConnectionException? disconnectedFailure = null;
        try
        {
            result = dockerCommand is { } command
                ? await ((ISshDockerCommandSession)connection)
                    .RunDockerAsync(command, containerId!, timeout.Token)
                    .ConfigureAwait(false)
                : await connection
                    .RunFixedAsync(
                        listAction,
                        timeout.Token)
                    .ConfigureAwait(false);
            status = SshDockerExecutionStatus.Completed;
        }
        catch (OperationCanceledException exception)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException(
                    "The Docker request was canceled.",
                    exception,
                    cancellationToken);
            }

            if (generationToken.IsCancellationRequested)
            {
                status = SshDockerExecutionStatus.SessionUnavailable;
            }
            else if (timeout.IsCancellationRequested)
            {
                status = SshDockerExecutionStatus.TimedOut;
            }
            else
            {
                throw;
            }
        }
        catch (HostConnectionException exception)
        {
            status = exception.Error switch
            {
                HostConnectionError.Timeout =>
                    SshDockerExecutionStatus.TimedOut,
                HostConnectionError.Disconnected or
                    HostConnectionError.Network =>
                    SshDockerExecutionStatus.SessionUnavailable,
                _ => SshDockerExecutionStatus.Failed,
            };
            if (exception.Error is HostConnectionError.Disconnected or
                HostConnectionError.Network)
            {
                disconnectedFailure = exception;
            }
        }
        catch (NotSupportedException)
        {
            status = SshDockerExecutionStatus.Unsupported;
        }
        catch (ObjectDisposedException)
        {
            status = SshDockerExecutionStatus.SessionUnavailable;
        }

        var connectionLost = false;
        var sessionUnavailable = false;
        lock (_gate)
        {
            if (_disposed != 0 ||
                generation != _generation ||
                _state != SshSessionState.Connected ||
                generationToken.IsCancellationRequested ||
                !ReferenceEquals(_commandGeneration, commandGeneration) ||
                !ReferenceEquals(_connection, connection))
            {
                sessionUnavailable = true;
            }
            else if (disconnectedFailure is not null ||
                !connection.IsConnected)
            {
                connectionLost = true;
            }
            else if (status == SshDockerExecutionStatus.Completed &&
                timeout.IsCancellationRequested)
            {
                status = SshDockerExecutionStatus.TimedOut;
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (sessionUnavailable)
        {
            return (null, SshDockerExecutionStatus.SessionUnavailable);
        }

        if (connectionLost)
        {
            MarkDisconnected(generation, disconnectedFailure);
            return (null, SshDockerExecutionStatus.SessionUnavailable);
        }

        return status == SshDockerExecutionStatus.Completed
            ? (result, status)
            : (null, status);
    }

    private static SshDockerReadStatus ToDockerReadStatus(
        SshDockerExecutionStatus status) =>
        status switch
        {
            SshDockerExecutionStatus.Completed =>
                SshDockerReadStatus.Available,
            SshDockerExecutionStatus.SessionUnavailable =>
                SshDockerReadStatus.SessionUnavailable,
            SshDockerExecutionStatus.Unsupported =>
                SshDockerReadStatus.Unsupported,
            SshDockerExecutionStatus.TimedOut =>
                SshDockerReadStatus.TimedOut,
            _ => SshDockerReadStatus.Failed,
        };

    private static SshDockerCommand ToDockerCommand(
        SshDockerContainerAction action) =>
        action switch
        {
            SshDockerContainerAction.Start => SshDockerCommand.Start,
            SshDockerContainerAction.Stop => SshDockerCommand.Stop,
            SshDockerContainerAction.Restart => SshDockerCommand.Restart,
            SshDockerContainerAction.Delete => SshDockerCommand.Remove,
            _ => throw new ArgumentOutOfRangeException(nameof(action)),
        };

    private static SshDockerListStatus ToDockerListStatus(
        SshDockerReadStatus status) =>
        status switch
        {
            SshDockerReadStatus.Available =>
                SshDockerListStatus.Available,
            SshDockerReadStatus.SessionUnavailable =>
                SshDockerListStatus.SessionUnavailable,
            SshDockerReadStatus.Unsupported =>
                SshDockerListStatus.Unsupported,
            SshDockerReadStatus.DockerUnavailable =>
                SshDockerListStatus.DockerUnavailable,
            SshDockerReadStatus.PermissionDenied =>
                SshDockerListStatus.PermissionDenied,
            SshDockerReadStatus.TimedOut =>
                SshDockerListStatus.TimedOut,
            SshDockerReadStatus.MalformedOutput =>
                SshDockerListStatus.MalformedOutput,
            _ => SshDockerListStatus.Failed,
        };

    internal void ThrowIfPaneInactive(PaneLease lease)
    {
        lock (_gate)
        {
            if (_disposed != 0 ||
                _state != SshSessionState.Connected ||
                lease.Generation != _generation ||
                !_panes.TryGetValue(lease.Id, out var record) ||
                !ReferenceEquals(record.Lease, lease) ||
                lease.IsEnded)
            {
                throw new ObjectDisposedException(nameof(SshPaneHandle));
            }
        }
    }

    internal void UpdatePaneSize(PaneLease lease, PtySize size)
    {
        lock (_gate)
        {
            if (_disposed == 0 &&
                _state == SshSessionState.Connected &&
                lease.Generation == _generation &&
                _panes.TryGetValue(lease.Id, out var record) &&
                ReferenceEquals(record.Lease, lease))
            {
                record.Size = size;
            }
        }
    }

    internal void ObservePaneEnd(PaneLease lease, Exception? exception)
    {
        ISshSessionConnection? connection;
        lock (_gate)
        {
            if (_disposed != 0 ||
                lease.Generation != _generation ||
                _state != SshSessionState.Connected ||
                !_panes.TryGetValue(lease.Id, out var record) ||
                !ReferenceEquals(record.Lease, lease))
            {
                return;
            }

            connection = _connection;
        }

        bool connected;
        try
        {
            connected = connection?.IsConnected == true;
        }
        catch (Exception connectionException)
        {
            var failure = exception is null
                ? connectionException
                : new AggregateException(exception, connectionException);
            MarkDisconnected(lease.Generation, failure);
            return;
        }

        if (!connected)
        {
            MarkDisconnected(lease.Generation, exception);
        }
    }

    private static Exception CombineFailure(
        Exception exception,
        IReadOnlyList<Exception> cleanupErrors)
    {
        if (cleanupErrors.Count == 0)
        {
            return exception;
        }

        var errors = new List<Exception>(cleanupErrors.Count + 1) { exception };
        errors.AddRange(cleanupErrors);
        var aggregate = new AggregateException(errors);
        if (exception is OperationCanceledException canceled)
        {
            return new OperationCanceledException(
                canceled.Message,
                aggregate,
                canceled.CancellationToken);
        }

        return aggregate;
    }

    private static TException? FindException<TException>(Exception? exception)
        where TException : Exception
    {
        while (exception is not null)
        {
            if (exception is TException match)
            {
                return match;
            }

            if (exception is AggregateException aggregate)
            {
                var flattened = aggregate.Flatten();
                foreach (var inner in flattened.InnerExceptions)
                {
                    var found = FindException<TException>(inner);
                    if (found is not null)
                    {
                        return found;
                    }
                }

                return null;
            }

            exception = exception.InnerException;
        }

        return null;
    }

    private sealed record PaneSpecification(Guid Id, PtySize Size);

    private sealed record PreparedPane(Guid Id, PtySize Size, ISshTerminalChannel Channel);

    private sealed record PreparedConnection(
        PendingConnectionState Pending,
        IReadOnlyList<PreparedPane> Panes)
    {
        public ISshSessionConnection Connection => Pending.Connection;
    }

    private sealed class ConnectionAttempt
    {
        private readonly Lock _gate = new();
        private readonly CancellationTokenSource _source;
        private int _cancelers;
        private bool _completed;
        private bool _disposed;

        public ConnectionAttempt(
            CancellationToken cancellationToken,
            CancellationToken lifetimeToken)
        {
            _source = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                lifetimeToken);
            Token = _source.Token;
        }

        public CancellationToken Token { get; }

        public bool TryBeginCancel()
        {
            lock (_gate)
            {
                if (_disposed)
                {
                    return false;
                }

                _cancelers++;
                return true;
            }
        }

        public async Task CancelAsync()
        {
            try
            {
                await _source.CancelAsync().ConfigureAwait(false);
            }
            finally
            {
                EndCancel();
            }
        }

        public void Complete()
        {
            var dispose = false;
            lock (_gate)
            {
                _completed = true;
                dispose = TryMarkDisposedLocked();
            }

            if (dispose)
            {
                _source.Dispose();
            }
        }

        private void EndCancel()
        {
            var dispose = false;
            lock (_gate)
            {
                _cancelers--;
                dispose = TryMarkDisposedLocked();
            }

            if (dispose)
            {
                _source.Dispose();
            }
        }

        private bool TryMarkDisposedLocked()
        {
            if (_disposed || !_completed || _cancelers != 0)
            {
                return false;
            }

            _disposed = true;
            return true;
        }
    }

    private sealed class CommandGeneration
    {
        private readonly CancellationTokenSource _cancellation;

        public CommandGeneration(CancellationToken lifetimeToken)
        {
            _cancellation =
                CancellationTokenSource.CreateLinkedTokenSource(lifetimeToken);
        }

        public CancellationToken Token => _cancellation.Token;

        public SshMonitorSampler Sampler { get; } = new();

        public Exception? CancelAndDispose()
        {
            var failures = new List<Exception>(capacity: 2);
            try
            {
                _cancellation.Cancel();
            }
            catch (Exception exception)
            {
                failures.Add(exception);
            }

            try
            {
                _cancellation.Dispose();
            }
            catch (Exception exception)
            {
                failures.Add(exception);
            }

            return failures.Count switch
            {
                0 => null,
                1 => failures[0],
                _ => new AggregateException(failures)
            };
        }
    }

    private sealed class PendingConnectionState(ISshSessionConnection connection)
    {
        private readonly Lock _gate = new();
        private Task? _disposalTask;

        public ISshSessionConnection Connection { get; } = connection;

        public Task DisposeConnectionAsync()
        {
            lock (_gate)
            {
                return _disposalTask ??= DisposeConnectionCoreAsync();
            }
        }

        private async Task DisposeConnectionCoreAsync()
        {
            await Connection.DisposeAsync().ConfigureAwait(false);
        }
    }

    private sealed class PaneRecord(PtySize size)
    {
        public PtySize Size { get; set; } = size;

        public PaneLease? Lease { get; set; }
    }

    internal sealed class PaneLease
    {
        private readonly SshSessionRuntime _runtime;
        private int _ended;

        internal PaneLease(
            SshSessionRuntime runtime,
            Guid id,
            long generation,
            PtySize size,
            ISshTerminalChannel channel)
        {
            _runtime = runtime;
            Id = id;
            Generation = generation;
            Channel = channel;
            Size = size;
            Handle = new SshPaneHandle(this);
        }

        public Guid Id { get; }

        public long Generation { get; }

        public ISshTerminalChannel Channel { get; }

        public PtySize Size { get; }

        public SshPaneHandle Handle { get; }

        public ISshFileSessionConnection? FileConnection
        {
            get
            {
                lock (_runtime._gate)
                {
                    return !IsEnded && Generation == _runtime._generation
                        ? _runtime._connection as ISshFileSessionConnection
                        : null;
                }
            }
        }

        public bool IsEnded => Volatile.Read(ref _ended) != 0;

        public void MarkEnded() => Interlocked.Exchange(ref _ended, 1);

        public async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken)
        {
            _runtime.ThrowIfPaneInactive(this);
            try
            {
                var read = await Channel.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    MarkEnded();
                    _runtime.ObservePaneEnd(this, exception: null);
                    return 0;
                }

                _runtime.ThrowIfPaneInactive(this);
                return read;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                MarkEnded();
                _runtime.ObservePaneEnd(this, exception);
                throw;
            }
        }

        public async ValueTask WriteAsync(
            ReadOnlyMemory<byte> buffer,
            CancellationToken cancellationToken)
        {
            _runtime.ThrowIfPaneInactive(this);
            try
            {
                await Channel.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
                _runtime.ThrowIfPaneInactive(this);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                MarkEnded();
                _runtime.ObservePaneEnd(this, exception);
                throw;
            }
        }

        public void Resize(PtySize size)
        {
            _runtime.ThrowIfPaneInactive(this);
            try
            {
                Channel.Resize(size);
                _runtime.UpdatePaneSize(this, size);
            }
            catch (Exception exception)
            {
                MarkEnded();
                _runtime.ObservePaneEnd(this, exception);
                throw;
            }
        }
    }

    private sealed class ConnectionProgress(
        SshSessionRuntime runtime,
        long generation) : IProgress<SshConnectionPhase>, IEventConnectionContext
    {
        public Guid SessionId => runtime.Id;

        public void Report(SshConnectionPhase value) =>
            runtime.ReportConnectionPhase(generation, value);
    }
}

public sealed class SshPaneHandle
{
    private readonly SshSessionRuntime.PaneLease _lease;

    internal SshPaneHandle(SshSessionRuntime.PaneLease lease)
    {
        _lease = lease;
    }

    public Guid Id => _lease.Id;

    public long Generation => _lease.Generation;

    public ISshFileSessionConnection? FileConnection => _lease.FileConnection;

    public ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken) =>
        _lease.ReadAsync(buffer, cancellationToken);

    public ValueTask WriteAsync(
        ReadOnlyMemory<byte> buffer,
        CancellationToken cancellationToken) =>
        _lease.WriteAsync(buffer, cancellationToken);

    public void Resize(PtySize size)
    {
        ArgumentNullException.ThrowIfNull(size);
        _lease.Resize(size);
    }
}
