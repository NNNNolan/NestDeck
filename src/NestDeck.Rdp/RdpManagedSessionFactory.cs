using NestDeck.Protocols.Rdp;

namespace NestDeck.Rdp;

internal readonly record struct RdpManagedConnection(
    IRdpSession Session,
    Func<bool> SupportsFileClipboard,
    Action<string> Abort);

internal interface IRdpManagedSessionFactory
{
    Task<RdpManagedConnection> ConnectAsync(
        RdpClientOptions options,
        CancellationToken cancellationToken);
}

internal sealed class RdpManagedSessionFactory : IRdpManagedSessionFactory
{
    internal static RdpManagedSessionFactory Instance { get; } = new();

    public async Task<RdpManagedConnection> ConnectAsync(
        RdpClientOptions options,
        CancellationToken cancellationToken)
    {
        var session = await RdpManagedSession
            .ConnectAsync(options, cancellationToken)
            .ConfigureAwait(false);
        return new RdpManagedConnection(
            session,
            () => session.SupportsFileClipboard,
            session.AbortConnection);
    }
}
