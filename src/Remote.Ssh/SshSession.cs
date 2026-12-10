using System.Buffers;
using System.Collections.Concurrent;
using System.Text;
using Remote.Core.AI;
using Remote.Core.Connections;
using Remote.Security;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace Remote.Ssh;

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
}

public sealed record SshCommandResult(int? ExitStatus, string StandardOutput, string StandardError, string? ExitSignal, bool Truncated);

public sealed partial class SshSession :
    ISshDockerCommandSession,
    ISshDockerTerminalSession,
    ISshShellCommandSession
{
    // Top-level `;` or `||` in the command must not run after a failed directory change.
    private const string ShellDirectoryGuard = " || exit 1; ";
    private const int MaximumCapturedBytes = 1024 * 1024;
    private readonly SshClient _client;
    private readonly IReadOnlyList<IDisposable> _ownedResources;
    private readonly string? _hostKeyFingerprint;
    private readonly ConcurrentDictionary<SshTerminal, byte> _terminals = new();
    private readonly SensitiveTextRedactor _redactor;
    private readonly Lock _lifecycleGate = new();
    private readonly TaskCompletionSource<Exception?> _disposeCompletion = new(
        TaskCreationOptions.RunContinuationsAsynchronously);
    private TaskCompletionSource<bool>? _pendingOperationsDrained;
    private int _pendingOperations;
    private int _disposed;

    internal SshSession(SshClient client, IReadOnlyList<IDisposable> ownedResources, string? hostKeyFingerprint = null)
    {
        _client = client;
        _ownedResources = ownedResources;
        _hostKeyFingerprint = hostKeyFingerprint;
        _redactor = new SensitiveTextRedactor();
    }

    public bool IsConnected => Volatile.Read(ref _disposed) == 0 && _client.IsConnected;

    public bool CanRunFixedCommands => IsConnected;

    bool ISshDockerTerminalSession.CanOpenDockerTerminal => IsConnected;

    ValueTask<ISshTerminalChannel> ISshDockerTerminalSession.OpenDockerTerminalAsync(
        string containerId, PtySize size, CancellationToken cancellationToken)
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
            if (!_client.IsConnected)
            {
                throw new HostConnectionException(
                    HostConnectionError.Disconnected,
                    "The SSH session is disconnected.");
            }

            ShellStream stream;
            try
            {
                stream = command is null
                    ? _client.CreateShellStream("xterm-256color", size.Columns, size.Rows, size.PixelWidth, size.PixelHeight, 64 * 1024)
                    : _client.CreateCommandShellStream(command, "xterm-256color", size.Columns, size.Rows, size.PixelWidth, size.PixelHeight, 64 * 1024);
            }
            catch (SshConnectionException)
            {
                throw;
            }
            catch (SshOperationTimeoutException)
            {
                throw;
            }
            catch (SshException exception) when (command is not null)
            {
                throw new HostConnectionException(
                    HostConnectionError.Configuration,
                    "The SSH server rejected the terminal command.",
                    exception);
            }

            try
            {
                terminal = new SshTerminal(
                    stream,
                    RemoveTerminal,
                    _client.ConnectionInfo.Timeout);
            }
            catch (Exception exception)
            {
                try
                {
                    stream.Dispose();
                }
                catch (Exception cleanupException)
                {
                    throw new AggregateException(exception, cleanupException);
                }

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
        catch (Exception exception)
        {
            if (terminal is null)
            {
                throw;
            }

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
        PtySize size, CancellationToken cancellationToken) =>
        OpenTerminalWithCompletionAsync(size, cancellationToken);

    private async ValueTask<ISshTerminalChannel> OpenTerminalAsync(
        PtySize size, string? command, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var openTask = Task.Run(() => OpenTerminal(size, command));

        SshTerminal terminal;
        try
        {
            terminal = await openTask.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            Exception? openFailure = null;
            SshTerminal? lateTerminal = null;
            try
            {
                lateTerminal = await openTask.ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                openFailure = exception;
            }

            Exception? cleanupFailure = null;
            if (lateTerminal is not null)
            {
                try
                {
                    await lateTerminal.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    cleanupFailure = exception;
                }
            }

            var errors = new List<Exception>(2);
            if (openFailure is not null)
            {
                errors.Add(openFailure);
            }

            if (cleanupFailure is not null)
            {
                errors.Add(cleanupFailure);
            }

            if (errors.Count > 0)
            {
                throw new OperationCanceledException(
                    "Opening the SSH terminal was canceled after a failure.",
                    new AggregateException(errors),
                    cancellationToken);
            }

            throw new OperationCanceledException(cancellationToken);
        }

        if (cancellationToken.IsCancellationRequested)
        {
            await terminal.DisposeAsync().ConfigureAwait(false);
            throw new OperationCanceledException(cancellationToken);
        }

        return terminal;
    }

    public ValueTask<SshCommandResult> RunFixedAsync(
        SshFixedAction action,
        CancellationToken cancellationToken) =>
        RunCommandAsync(
            SshFixedCommands.GetText(action),
            cancellationToken,
            TimeSpan.FromSeconds(30));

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
        return RunCommandAsync(executable, cancellationToken, timeout);
    }

    async ValueTask<SshCommandResult> ISshDockerCommandSession.RunDockerAsync(
        SshDockerCommand command,
        string containerId,
        CancellationToken cancellationToken)
    {
        return await RunCommandAsync(
                SshFixedCommands.GetDockerText(command, containerId),
                cancellationToken,
                TimeSpan.FromSeconds(30))
            .ConfigureAwait(false);
    }

    private async ValueTask<SshCommandResult> RunCommandAsync(
        string commandText,
        CancellationToken cancellationToken,
        TimeSpan timeout)
    {
        cancellationToken.ThrowIfCancellationRequested();
        BeginOperation();
        try
        {
            if (!_client.IsConnected)
            {
                throw new HostConnectionException(
                    HostConnectionError.Disconnected,
                    "The SSH session is disconnected.");
            }

            using var command = _client.CreateCommand(commandText);
            command.CommandTimeout = timeout;
            var encoding = _client.ConnectionInfo.Encoding;
            Task executeTask;
            try
            {
                executeTask = command.ExecuteAsync(cancellationToken);
            }
            catch (Exception exception)
            {
                throw MapFixedCommandFailure(exception, cancellationToken);
            }

            var outputTask = ReadBoundedAsync(
                command.OutputStream,
                encoding,
                cancellationToken);
            var errorTask = ReadBoundedAsync(
                command.ExtendedOutputStream,
                encoding,
                cancellationToken);
            try
            {
                await Task.WhenAll(executeTask, outputTask, errorTask)
                    .ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                throw MapFixedCommandFailure(exception, cancellationToken);
            }

            var output = await outputTask.ConfigureAwait(false);
            var error = await errorTask.ConfigureAwait(false);
            return new SshCommandResult(
                command.ExitStatus,
                output.Text,
                error.Text,
                command.ExitSignal,
                output.Truncated || error.Truncated);
        }
        finally
        {
            EndOperation();
        }
    }

    private static string QuotePosix(string value) =>
        "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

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
        var clientDisposal = Task.Run(_client.Dispose);
        await Task.Yield();
        await pendingOperations.ConfigureAwait(false);
        try
        {
            await clientDisposal.ConfigureAwait(false);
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
        foreach (var resource in _ownedResources)
        {
            try
            {
                resource.Dispose();
            }
            catch (Exception exception)
            {
                errors.Add(exception);
            }
        }

        if (errors.Count > 0)
        {
            throw new AggregateException("SSH session cleanup failed.", errors);
        }
    }

    private void RemoveTerminal(SshTerminal terminal) => _terminals.TryRemove(terminal, out _);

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

    private Exception MapFixedCommandFailure(
        Exception exception,
        CancellationToken cancellationToken)
    {
        return exception switch
        {
            OperationCanceledException when cancellationToken.IsCancellationRequested =>
                new OperationCanceledException(
                    exception.Message,
                    exception,
                    cancellationToken),
            SshOperationTimeoutException => new HostConnectionException(
                HostConnectionError.Timeout,
                "The SSH command timed out.",
                exception),
            SshConnectionException => new HostConnectionException(
                HostConnectionError.Network,
                _redactor.RedactForLog(exception),
                exception),
            SshException => new HostConnectionException(
                HostConnectionError.Protocol,
                _redactor.RedactForLog(exception),
                exception),
            _ => exception,
        };
    }

    private static async Task<BoundedText> ReadBoundedAsync(
        Stream stream,
        Encoding encoding,
        CancellationToken cancellationToken)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
        using var captured = new MemoryStream(16 * 1024);
        long totalBytes = 0;
        try
        {
            while (true)
            {
                var read = await stream
                    .ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken)
                    .ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                totalBytes += read;
                var remaining = MaximumCapturedBytes - (int)captured.Length;
                if (remaining > 0)
                {
                    captured.Write(buffer, 0, Math.Min(read, remaining));
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        return new BoundedText(
            encoding.GetString(
                captured.GetBuffer(),
                0,
                checked((int)captured.Length)),
            totalBytes > MaximumCapturedBytes);
    }

    private sealed record BoundedText(string Text, bool Truncated);
}
