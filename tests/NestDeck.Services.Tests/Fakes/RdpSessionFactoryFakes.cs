using NestDeck.Core.Security;
using NestDeck.Rdp;
using NestDeck.Protocols.Rdp;

namespace NestDeck.Services.Tests.Fakes;

internal sealed class FakeRdpManagedSessionFactory : IRdpManagedSessionFactory
{
    private readonly object _gate = new();
    private readonly List<RdpClientOptions> _attempts = [];
    private readonly List<FakeRdpManagedSession> _sessions = [];

    public Func<RdpClientOptions, int, CancellationToken, Task<RdpManagedConnection>>?
        ConnectHandler { get; set; }

    public IReadOnlyList<RdpClientOptions> Attempts
    {
        get
        {
            lock (_gate)
            {
                return _attempts.ToArray();
            }
        }
    }

    public IReadOnlyList<FakeRdpManagedSession> Sessions
    {
        get
        {
            lock (_gate)
            {
                return _sessions.ToArray();
            }
        }
    }

    public async Task<RdpManagedConnection> ConnectAsync(
        RdpClientOptions options,
        CancellationToken cancellationToken)
    {
        int attempt;
        lock (_gate)
        {
            attempt = _attempts.Count + 1;
            _attempts.Add(options);
        }

        if (ConnectHandler is not null)
        {
            return await ConnectHandler(options, attempt, cancellationToken)
                .ConfigureAwait(false);
        }

        return CreateConnection();
    }

    public RdpManagedConnection CreateConnection()
    {
        var session = new FakeRdpManagedSession();
        lock (_gate)
        {
            _sessions.Add(session);
        }

        return new RdpManagedConnection(
            session,
            () => session.SupportsFileClipboard,
            session.AbortConnection);
    }
}

internal sealed class FakeRdpManagedSession : IRdpSession
{
    private int _disposeCalls;

    public event Action? FrameAvailable
    {
        add { }
        remove { }
    }

    public event Action<Exception?>? Disconnected;

    public event Action<RdpClipboardEvent>? ClipboardEvent
    {
        add { }
        remove { }
    }

    public bool IsConnected { get; set; } = true;

    public bool SupportsFileClipboard { get; set; }

    public int DisposeCalls => Volatile.Read(ref _disposeCalls);

    public string? AbortReason { get; private set; }

    public RdpFrame? TakeFrame() => null;

    public RdpFrameCopy CopyFrame(
        Span<byte> destination,
        int stride,
        int width,
        int height,
        bool full = false) => default;

    public Task KeyAsync(
        uint code,
        bool down,
        CancellationToken ct = default) => Task.CompletedTask;

    public Task UnicodeAsync(
        string text,
        CancellationToken ct = default) => Task.CompletedTask;

    public Task UnicodeKeyAsync(
        ushort code,
        bool down,
        CancellationToken ct = default) => Task.CompletedTask;

    public Task MouseAsync(
        uint flags,
        uint x,
        uint y,
        CancellationToken ct = default) => Task.CompletedTask;

    public Task ExtendedMouseAsync(
        uint flags,
        uint x,
        uint y,
        CancellationToken ct = default) => Task.CompletedTask;

    public Task SynchronizeAsync(
        uint toggles,
        CancellationToken ct = default) => Task.CompletedTask;

    public Task RequestResizeAsync(
        int width,
        int height,
        CancellationToken ct = default) => Task.CompletedTask;

    public Task OfferFormatsAsync(
        string formats,
        CancellationToken cancellationToken) => Task.CompletedTask;

    public Task RequestFormatAsync(
        uint format,
        CancellationToken cancellationToken) => Task.CompletedTask;

    public Task RespondFormatAsync(
        byte[] data,
        bool success,
        CancellationToken cancellationToken) => Task.CompletedTask;

    public Task RequestFileAsync(
        uint stream,
        uint index,
        uint flags,
        ulong offset,
        uint length,
        CancellationToken cancellationToken) => Task.CompletedTask;

    public Task RespondFileAsync(
        uint stream,
        byte[] data,
        bool success,
        CancellationToken cancellationToken) => Task.CompletedTask;

    public void RaiseDisconnected(Exception? cause) =>
        Disconnected?.Invoke(cause);

    public void AbortConnection(string reason)
    {
        AbortReason = reason;
        IsConnected = false;
    }

    public ValueTask DisposeAsync()
    {
        Interlocked.Increment(ref _disposeCalls);
        IsConnected = false;
        return ValueTask.CompletedTask;
    }
}

internal sealed class RecordingSecretStore : ISecretStore
{
    public Func<SecretReference, CancellationToken, ValueTask<SecretMaterial?>> Handler
    {
        get;
        set;
    } = static (_, _) => ValueTask.FromResult<SecretMaterial?>(null);

    public int ResolveCalls { get; private set; }

    public List<SecretReference> ResolveReferences { get; } = [];

    public ValueTask<SecretMaterial?> ResolveAsync(
        SecretReference reference,
        CancellationToken cancellationToken)
    {
        ResolveCalls++;
        ResolveReferences.Add(reference);
        return Handler(reference, cancellationToken);
    }

    public ValueTask<bool> ExistsAsync(
        SecretReference reference,
        CancellationToken cancellationToken) =>
        ValueTask.FromResult(false);

    public ValueTask SaveAsync(
        SecretReference reference,
        SecretMaterial value,
        CancellationToken cancellationToken) =>
        ValueTask.CompletedTask;

    public ValueTask DeleteAsync(
        SecretReference reference,
        CancellationToken cancellationToken) =>
        ValueTask.CompletedTask;
}
