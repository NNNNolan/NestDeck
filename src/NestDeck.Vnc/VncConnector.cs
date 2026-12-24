using NestDeck.Protocols.Vnc;

namespace NestDeck.Vnc;

public interface IVncConnector
{
    Task<IVncSession> ConnectAsync(
        VncClientOptions options,
        CancellationToken cancellationToken);
}

public sealed class VncConnector : IVncConnector
{
    private readonly TimeSpan _connectTimeout;

    public static VncConnector Instance { get; } = new();

    public VncConnector() : this(TimeSpan.FromSeconds(15))
    {
    }

    internal VncConnector(TimeSpan connectTimeout)
    {
        _connectTimeout = connectTimeout;
    }

    public async Task<IVncSession> ConnectAsync(
        VncClientOptions options,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        // Only time the network handshake. Credential and certificate prompts run between attempts.
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        attempt.CancelAfter(_connectTimeout);
        try
        {
            return await VncSession.ConnectAsync(options, attempt.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException exception) when (
            attempt.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("The VNC connection timed out.", exception);
        }
    }
}
