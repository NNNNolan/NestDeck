using NestDeck.Core.Connections;
using NestDeck.Core.Hosts;
using NestDeck.Core.Security;
using NestDeck.Ssh;

namespace NestDeck.Services.Tests.Fakes;

internal sealed class FakeSshConnectionFactory : ISshConnectionFactory
{
    public Func<
        HostProfile,
        ISshConnectionInteraction,
        IProgress<SshConnectionPhase>?,
        CancellationToken,
        ValueTask<ISshSessionConnection>> Connect { get; set; } =
        static (_, _, _, _) => throw new InvalidOperationException("No SSH connection was configured.");

    public HostProfile? LastHost { get; private set; }

    public ISshConnectionInteraction? LastInteraction { get; private set; }

    public IProgress<SshConnectionPhase>? LastProgress { get; private set; }

    public ValueTask<ISshSessionConnection> ConnectAsync(
        HostProfile host,
        ISshConnectionInteraction interaction,
        IProgress<SshConnectionPhase>? progress,
        CancellationToken cancellationToken)
    {
        LastHost = host;
        LastInteraction = interaction;
        LastProgress = progress;
        return Connect(host, interaction, progress, cancellationToken);
    }
}

internal sealed class FakeSshConnectionInteraction : ISshConnectionInteraction
{
    private int _credentialRequestCount;
    private int _approvalCount;
    private SshCredentialRequest? _lastRequest;
    private HostKeyChallenge? _lastChallenge;

    public HostKeyDecision Decision { get; set; } = HostKeyDecision.Reject;

    public Func<SshCredentialRequest, CancellationToken, ValueTask<SecretMaterial?>> RequestCredential { get; set; } =
        static (_, _) => ValueTask.FromResult<SecretMaterial?>(null);

    public int CredentialRequestCount => Volatile.Read(ref _credentialRequestCount);

    public int ApprovalCount => Volatile.Read(ref _approvalCount);

    public SshCredentialRequest? LastRequest => Volatile.Read(ref _lastRequest);

    public HostKeyChallenge? LastChallenge => Volatile.Read(ref _lastChallenge);

    public ValueTask<HostKeyDecision> ApproveAsync(
        HostKeyChallenge challenge,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Interlocked.Increment(ref _approvalCount);
        Volatile.Write(ref _lastChallenge, challenge);
        return ValueTask.FromResult(Decision);
    }

    public ValueTask<SecretMaterial?> RequestCredentialAsync(
        SshCredentialRequest request,
        CancellationToken token)
    {
        Interlocked.Increment(ref _credentialRequestCount);
        Volatile.Write(ref _lastRequest, request);
        return RequestCredential(request, token);
    }
}

internal sealed class FakeSshSessionConnection : ISshShellCommandSession
{
    private bool _connected = true;
    private int _disposed;

    public Func<PtySize, CancellationToken, ValueTask<ISshTerminalChannel>> OpenTerminal { get; set; } =
        static (_, _) => throw new InvalidOperationException("No terminal was configured.");

    public bool CanRunShellCommands { get; set; }

    public Func<
        string,
        string,
        TimeSpan,
        CancellationToken,
        ValueTask<SshCommandResult>> RunShellCommand { get; set; } =
        static (_, _, _, _) =>
            throw new InvalidOperationException("No Shell command was configured.");

    public Func<ValueTask>? Dispose { get; set; }

    public bool IsConnected => Volatile.Read(ref _disposed) == 0 && _connected;

    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public List<PtySize> OpenSizes { get; } = [];

    public ValueTask<ISshTerminalChannel> OpenTerminalAsync(
        PtySize size,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();
        OpenSizes.Add(size);
        return OpenTerminal(size, cancellationToken);
    }

    public ValueTask<SshCommandResult> RunShellCommandAsync(
        string command,
        string workingDirectory,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();
        return RunShellCommand(command, workingDirectory, timeout, cancellationToken);
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return ValueTask.CompletedTask;
        }

        _connected = false;
        return Dispose?.Invoke() ?? ValueTask.CompletedTask;
    }
}

internal sealed class FakeSshTerminalChannel : ISshTerminalChannel
{
    private int _disposed;

    public Func<ValueTask>? Dispose { get; set; }

    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public List<byte[]> Writes { get; } = [];

    public List<PtySize> Resizes { get; } = [];

    public ValueTask<int> ReadAsync(
        Memory<byte> buffer,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(0);
    }

    public ValueTask WriteAsync(
        ReadOnlyMemory<byte> buffer,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Writes.Add(buffer.ToArray());
        return ValueTask.CompletedTask;
    }

    public void Resize(PtySize size)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        Resizes.Add(size);
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return ValueTask.CompletedTask;
        }

        return Dispose?.Invoke() ?? ValueTask.CompletedTask;
    }
}
