using System.Net.Sockets;
using NestDeck.Core.Connections;
using NestDeck.Core.Hosts;
using NestDeck.Terminal.Serial;
using NestDeck.Terminal.Telnet;

namespace NestDeck.Services.Sessions;

public delegate ValueTask<ITerminalSession> OpenLocalTerminal(string shell, CancellationToken cancellationToken);

public sealed class TerminalConnectionFactory(OpenLocalTerminal? openLocal = null) : ITerminalConnectionFactory
{
    public async ValueTask<ITerminalSession> ConnectAsync(
        HostProfile host,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(host);
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            return host.Protocol switch
            {
                ConnectionProtocol.Telnet => await ConnectTelnetAsync(host, cancellationToken)
                    .ConfigureAwait(false),
                ConnectionProtocol.Serial => await ConnectSerialAsync(host, cancellationToken)
                    .ConfigureAwait(false),
                ConnectionProtocol.Local when openLocal is not null => await openLocal(host.Address, cancellationToken)
                    .ConfigureAwait(false),
                _ => throw new HostConnectionException(
                    HostConnectionError.Configuration,
                    "Unsupported terminal protocol.")
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (HostConnectionException)
        {
            throw;
        }
        catch (Exception exception) when (
            exception is SocketException or IOException or TimeoutException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new HostConnectionException(
                ClassifyTransportError(exception),
                exception.Message,
                exception);
        }
        catch (Exception exception) when (
            exception is UnauthorizedAccessException or ArgumentException or
                InvalidOperationException)
        {
            throw new HostConnectionException(
                HostConnectionError.Configuration,
                exception.Message,
                exception);
        }
    }

    internal static HostConnectionError ClassifyTransportError(Exception exception) =>
        exception.GetBaseException() is SocketException { SocketErrorCode: SocketError.TimedOut } ||
        exception is TimeoutException
            ? HostConnectionError.Timeout
            : HostConnectionError.Network;

    private static async Task<ITerminalSession> ConnectTelnetAsync(
        HostProfile host,
        CancellationToken cancellationToken)
    {
        var endpoint = NetworkEndpoint.Create(host.Address, host.Port);
        var session = await TelnetSession.ConnectAsync(
                endpoint.Host,
                endpoint.Port,
                host.TelnetOptions ?? new TelnetOptions(),
                columns: 80,
                rows: 24,
                cancellationToken)
            .ConfigureAwait(false);
        return session;
    }

    private static async Task<ITerminalSession> ConnectSerialAsync(
        HostProfile host,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(host.Address))
        {
            throw new ArgumentException("A serial device path is required.");
        }

        return await SerialSession.ConnectAsync(
                host.Address,
                host.SerialOptions ?? new SerialOptions(),
                cancellationToken)
            .ConfigureAwait(false);
    }
}
