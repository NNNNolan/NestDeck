using VelaShell.Vnc;

namespace Remote.Vnc;

public interface IVncConnector
{
    Task<IVncSession> ConnectAsync(
        VncClientOptions options,
        CancellationToken cancellationToken);
}

public sealed class VelaVncConnector : IVncConnector
{
    private readonly TimeSpan _connectTimeout;

    public static VelaVncConnector Instance { get; } = new();

    public VelaVncConnector() : this(TimeSpan.FromSeconds(15))
    {
    }

    internal VelaVncConnector(TimeSpan connectTimeout)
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
