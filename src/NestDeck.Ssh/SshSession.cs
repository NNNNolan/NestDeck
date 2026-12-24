using System.Buffers;
using System.Collections.Concurrent;
using System.IO.Pipelines;
using System.Text;
using NestDeck.Core.AI;
using NestDeck.Core.Connections;
using NestDeck.Security;
using NestDeck.Protocols.Ssh.Channels;
using NestDeck.Protocols.Ssh.Diagnostics;
using NestDeck.Protocols.Ssh.Session;

namespace NestDeck.Ssh;

public sealed record PtyOptions(uint Columns = 120, uint Rows = 32, uint PixelWidth = 0, uint PixelHeight = 0)
{
    public uint Columns { get; } = Columns is >= 1 and <= 1000
        ? Columns
        : throw new ArgumentOutOfRangeException(nameof(Columns));

    public uint Rows { get; } = Rows is >= 1 and <= 1000
        ? Rows
        : throw new ArgumentOutOfRangeException(nameof(Rows));
}

public enum SshFixedAction
{
    SystemIdentity,
    Uptime,
    LoadAverage,
    CpuStatistics,
    MemoryInfo,
    ProcessList,
    NetworkCounters,
    DiskUsage,
    ListContainers,
    ContainerUsage,
    ListDockerImages,
    ListDockerVolumes,
    ListDockerNetworks,
}

public sealed record SshCommandResult(int? ExitStatus, string StandardOutput, string StandardError, string? ExitSignal, bool Truncated);

public sealed partial class SshSession :
    ISshDockerCommandSession,
    ISshDockerTerminalSession,
    ISshShellCommandSession,
    ISshSharedTransport
{
    // Top-level `;` or `||` in the command must not run after a failed directory change.
    private const string ShellDirectoryGuard = " || exit 1; ";
    private const int MaximumCapturedBytes = 1024 * 1024;
    private readonly SshConnectionLease _lease;
    private readonly TimeSpan _operationTimeout;
    private readonly ConcurrentDictionary<SshTerminal, byte> _terminals = new();
    private readonly SensitiveTextRedactor _redactor;
    private readonly Lock _lifecycleGate = new();
    private readonly TaskCompletionSource<Exception?> _disposeCompletion = new(
        TaskCreationOptions.RunContinuationsAsynchronously);
    private TaskCompletionSource<bool>? _pendingOperationsDrained;
    private int _pendingOperations;
    private int _disposed;

    internal SshSession(SshConnectionLease lease, TimeSpan operationTimeout)
    {
        _lease = lease ?? throw new ArgumentNullException(nameof(lease));
        _operationTimeout = operationTimeout > TimeSpan.Zero
            ? operationTimeout
            : throw new ArgumentOutOfRangeException(nameof(operationTimeout));
        _redactor = new SensitiveTextRedactor();
    }

    private SshConnection Connection => _lease.Connection;

    SshConnection ISshSharedTransport.Connection => Connection;

    string ISshSharedTransport.HostKeyFingerprint => _lease.Fingerprint;

    public bool IsConnected => Volatile.Read(ref _disposed) == 0 && Connection.CloseReason is null;

    public bool CanRunFixedCommands => IsConnected;

    bool ISshDockerTerminalSession.CanOpenDockerTerminal => IsConnected;

    ValueTask<ISshTerminalChannel> ISshDockerTerminalSession.OpenDockerTerminalAsync(
        string containerId,
        PtySize size,
        CancellationToken cancellationToken)
    {
        SshDockerContainerId.Validate(containerId);
        return OpenTerminalAsync(
            size, $"LC_ALL=C docker exec -i -t {containerId} /bin/sh", cancellationToken);
    }

    public SshTerminal OpenTerminal(PtyOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return OpenTerminal(new PtySize(
            options.Columns,
            options.Rows,
            options.PixelWidth,
            options.PixelHeight));
    }

    public SshTerminal OpenTerminal(PtySize size) => OpenTerminal(size, command: null);

    private SshTerminal OpenTerminal(PtySize size, string? command)
    {
        ArgumentNullException.ThrowIfNull(size);
        BeginOperation();
        SshTerminal? terminal = null;
        try
        {
            EnsureConnected();
            var shell = OpenShellBlocking(size, command);
            try
            {
                terminal = CreateTerminal(shell);
            }
            catch
            {
                shell.DisposeAsync().AsTask().GetAwaiter().GetResult();
                throw;
            }

            lock (_lifecycleGate)
            {
                ObjectDisposedException.ThrowIf(_disposed != 0, this);
                _terminals.TryAdd(terminal, 0);
            }

            var opened = terminal;
            terminal = null;
            return opened;
        }
        catch (Exception exception) when (terminal is not null)
        {
            try
            {
                terminal.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
            catch (Exception cleanupException)
            {
                throw new AggregateException(exception, cleanupException);
            }

            throw;
        }
        finally
        {
            EndOperation();
        }
    }

    ValueTask<ISshTerminalChannel> ISshSessionConnection.OpenTerminalAsync(
        PtySize size,
        CancellationToken cancellationToken) =>
        OpenTerminalWithCompletionAsync(size, cancellationToken);

    private async ValueTask<ISshTerminalChannel> OpenTerminalAsync(
        PtySize size,
        string? command,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(size);
        BeginOperation();
        var shellOwnedByTerminal = false;
        SshTerminal? terminal = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureConnected();
            var shell = await OpenShellAsyncCore(size, command, cancellationToken).ConfigureAwait(false);
            try
            {
                terminal = CreateTerminal(shell);
                shellOwnedByTerminal = true;
                lock (_lifecycleGate)
                {
                    ObjectDisposedException.ThrowIf(_disposed != 0, this);
                    _terminals.TryAdd(terminal, 0);
                }

                var opened = terminal;
                terminal = null;
                if (cancellationToken.IsCancellationRequested)
                {
                    await opened.DisposeAsync().ConfigureAwait(false);
                    throw new OperationCanceledException(cancellationToken);
                }

                return opened;
            }
            catch
            {
                if (terminal is not null)
                {
                    await terminal.DisposeAsync().ConfigureAwait(false);
                }
                else if (!shellOwnedByTerminal)
                {
                    await shell.DisposeAsync().ConfigureAwait(false);
                }

                throw;
            }
        }
        finally
        {
            EndOperation();
        }
    }

    private SshShell OpenShellBlocking(PtySize size, string? command)
    {
        using var timeout = new CancellationTokenSource(_operationTimeout);
        try
        {
            return Connection
                .OpenShellAsync(CreateShellOptions(size, command), timeout.Token)
                .AsTask()
                .GetAwaiter()
                .GetResult();
        }
        catch (OperationCanceledException)
        {
            throw new HostConnectionException(
                HostConnectionError.Timeout,
                "Opening the SSH terminal timed out.");
        }
        catch (Exception exception)
        {
            throw MapTerminalOpenFailure(exception);
        }
    }

    private async ValueTask<SshShell> OpenShellAsyncCore(
        PtySize size,
        string? command,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_operationTimeout);
        try
        {
            return await Connection
                .OpenShellAsync(CreateShellOptions(size, command), timeout.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new HostConnectionException(
                HostConnectionError.Timeout,
                "Opening the SSH terminal timed out.");
        }
        catch (Exception exception)
        {
            throw MapTerminalOpenFailure(exception);
        }
    }

    private static SshShellOptions CreateShellOptions(PtySize size, string? command) =>
        new()
        {
            Size = new SshTerminalSize(
                checked((int)size.Columns),
                checked((int)size.Rows),
                checked((int)size.PixelWidth),
                checked((int)size.PixelHeight)),
            Command = command,
        };

    private Exception MapTerminalOpenFailure(Exception exception)
    {
        if (exception is OperationCanceledException or HostConnectionException)
        {
            return exception;
        }

        return exception switch
        {
            SshChannelException { FailureKind: SshChannelFailureKind.PtyRejected
                or SshChannelFailureKind.ExecRejected
                or SshChannelFailureKind.ShellRejected } =>
                new HostConnectionException(
                    HostConnectionError.Configuration,
                    "The SSH server rejected the terminal request.",
                    exception),
            SshChannelException => new HostConnectionException(
                HostConnectionError.Protocol,
                "The SSH terminal channel could not be opened.",
                exception),
            SshConnectionClosedException => new HostConnectionException(
                HostConnectionError.Network,
                "The SSH connection closed while opening the terminal.",
                exception),
            SshException => new HostConnectionException(
                HostConnectionError.Protocol,
                _redactor.RedactForLog(exception),
                exception),
            _ => exception,
        };
    }

    public ValueTask<SshCommandResult> RunFixedAsync(
        SshFixedAction action,
        CancellationToken cancellationToken) =>
        RunCommandAsync(
            SshFixedCommands.GetText(action),
            TimeSpan.FromSeconds(30),
            cancellationToken);

    public bool CanRunShellCommands => IsConnected;

    public ValueTask<SshCommandResult> RunShellCommandAsync(
        string command,
        string workingDirectory,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        if (!ShellCommandPolicy.TryValidateCommand(command, out _) ||
            !ShellCommandPolicy.IsSafeWorkingDirectory(workingDirectory) ||
            timeout <= TimeSpan.Zero ||
            timeout > TimeSpan.FromSeconds(
                ShellCommandPolicy.MaximumTimeoutSeconds))
        {
            throw new ArgumentException("The Shell command request is invalid.");
        }

        var executable =
            "cd -- " + QuotePosix(workingDirectory) + ShellDirectoryGuard + command;
        return RunCommandAsync(executable, timeout, cancellationToken);
    }

    async ValueTask<SshCommandResult> ISshDockerCommandSession.RunDockerAsync(
        SshDockerCommand command,
        string containerId,
        CancellationToken cancellationToken)
    {
        return await RunCommandAsync(
                SshFixedCommands.GetDockerText(command, containerId),
                TimeSpan.FromSeconds(30),
                cancellationToken)
            .ConfigureAwait(false);
    }

    private async ValueTask<SshCommandResult> RunCommandAsync(
        string commandText,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        BeginOperation();
        try
        {
            EnsureConnected();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(timeout);
            try
            {
                await using var command = await Connection
                    .ExecuteAsync(commandText, SshCommandOptions.Default, deadline.Token)
                    .ConfigureAwait(false);
                await command.CompleteStandardInputAsync(deadline.Token).ConfigureAwait(false);

                var outputTask = ReadBoundedAsync(command.StandardOutput, deadline.Token);
                var errorTask = ReadBoundedAsync(command.StandardError, deadline.Token);
                await Task.WhenAll(outputTask, errorTask).ConfigureAwait(false);
                var status = await command.WaitAsync(deadline.Token).ConfigureAwait(false);

                var output = await outputTask.ConfigureAwait(false);
                var error = await errorTask.ConfigureAwait(false);
                return new SshCommandResult(
                    status.ExitCode,
                    output.Text,
                    error.Text,
                    status.ExitSignalName,
                    output.Truncated || error.Truncated);
            }
            catch (Exception exception)
            {
                throw MapCommandFailure(exception, deadline, cancellationToken);
            }
        }
        finally
        {
            EndOperation();
        }
    }

    private static string QuotePosix(string value) =>
        "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    private Exception MapCommandFailure(
        Exception exception,
        CancellationTokenSource deadline,
        CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return new OperationCanceledException(
                exception.Message,
                exception,
                cancellationToken);
        }

        if (exception is HostConnectionException or ObjectDisposedException)
        {
            return exception;
        }

        if (deadline.IsCancellationRequested)
        {
            return new HostConnectionException(
                HostConnectionError.Timeout,
                "The SSH command timed out.",
                exception);
        }

        return exception switch
        {
            OperationCanceledException => new HostConnectionException(
                HostConnectionError.Timeout,
                "The SSH command timed out.",
                exception),
            SshChannelException => new HostConnectionException(
                HostConnectionError.Protocol,
                "The SSH server rejected the command.",
                exception),
            SshConnectionClosedException => new HostConnectionException(
                HostConnectionError.Network,
                "The SSH connection closed while running the command.",
                exception),
            SshException { Reason: SshFailureReason.Timeout } => new HostConnectionException(
                HostConnectionError.Timeout,
                "The SSH command timed out.",
                exception),
            SshException => new HostConnectionException(
                HostConnectionError.Protocol,
                _redactor.RedactForLog(exception),
                exception),
            _ => exception,
        };
    }

    public async ValueTask DisposeAsync()
    {
        bool ownedDisposal;
        var pendingOperations = Task.CompletedTask;
        lock (_lifecycleGate)
        {
            ownedDisposal = _disposed == 0;
            if (ownedDisposal)
            {
                _disposed = 1;
                pendingOperations = _pendingOperations == 0
                    ? Task.CompletedTask
                    : _pendingOperationsDrained!.Task;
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
            await DisposeCoreAsync(pendingOperations).ConfigureAwait(false);
            _disposeCompletion.TrySetResult(null);
        }
        catch (Exception exception)
        {
            _disposeCompletion.TrySetResult(exception);
            throw;
        }
    }

    private async Task DisposeCoreAsync(Task pendingOperations)
    {
        var errors = new List<Exception>();
        var leaseDisposal = _lease.DisposeAsync().AsTask();
        await Task.Yield();
        await pendingOperations.ConfigureAwait(false);
        try
        {
            await leaseDisposal.ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            errors.Add(exception);
        }

        SshTerminal[] terminals;
        lock (_lifecycleGate)
        {
            terminals = _terminals.Keys.ToArray();
        }

        foreach (var terminal in terminals)
        {
            try
            {
                await terminal.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                errors.Add(exception);
            }
        }

        _terminals.Clear();
        if (errors.Count > 0)
        {
            throw new AggregateException("SSH session cleanup failed.", errors);
        }
    }

    private SshTerminal CreateTerminal(SshShell shell) =>
        new(shell, RemoveTerminal, _operationTimeout);

    private void RemoveTerminal(SshTerminal terminal) => _terminals.TryRemove(terminal, out _);

    private void EnsureConnected()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (Connection.CloseReason is { } reason)
        {
            throw new HostConnectionException(
                HostConnectionError.Disconnected,
                "The SSH session is disconnected.",
                reason);
        }
    }

    private void BeginOperation()
    {
        lock (_lifecycleGate)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            if (_pendingOperations++ == 0)
            {
                _pendingOperationsDrained = new TaskCompletionSource<bool>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }
    }

    private void EndOperation()
    {
        TaskCompletionSource<bool>? drained = null;
        lock (_lifecycleGate)
        {
            if (--_pendingOperations == 0)
            {
                drained = _pendingOperationsDrained;
                _pendingOperationsDrained = null;
            }
        }

        drained?.TrySetResult(true);
    }

    private static async Task<BoundedText> ReadBoundedAsync(
        PipeReader reader,
        CancellationToken cancellationToken)
    {
        using var captured = new MemoryStream(16 * 1024);
        long totalBytes = 0;
        while (true)
        {
            var result = await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            foreach (var segment in result.Buffer)
            {
                totalBytes += segment.Length;
                var remaining = MaximumCapturedBytes - (int)captured.Length;
                if (remaining > 0)
                {
                    captured.Write(segment.Span[..Math.Min(segment.Length, remaining)]);
                }
            }

            reader.AdvanceTo(result.Buffer.End);
            if (result.IsCompleted)
            {
                break;
            }
        }

        await reader.CompleteAsync().ConfigureAwait(false);
        return new BoundedText(
            Encoding.UTF8.GetString(
                captured.GetBuffer(),
                0,
                checked((int)captured.Length)),
            totalBytes > MaximumCapturedBytes);
    }

    private sealed record BoundedText(string Text, bool Truncated);
}
