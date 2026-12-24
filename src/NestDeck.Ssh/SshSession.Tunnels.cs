using System.Net;
using NestDeck.Core.Hosts;
using NestDeck.Protocols.Ssh.Forwarding;

namespace NestDeck.Ssh;

public interface ISshTunnelSession
{
    ValueTask<IAsyncDisposable> OpenTunnelAsync(
        SshTunnel rule, Action? onForwardError, CancellationToken cancellationToken);
}

public sealed class SshTunnelListenException(string message, Exception innerException)
    : IOException(message, innerException);

public sealed partial class SshSession : ISshTunnelSession
{
    public async ValueTask<IAsyncDisposable> OpenTunnelAsync(
        SshTunnel rule, Action? onForwardError, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var tunnel = rule.Normalize();
        BeginOperation();
        try
        {
            PortForwarder forwarder;
            if (tunnel.Kind == SshTunnelKind.Remote)
            {
                var options = new RemotePortForwardOptions
                {
                    BindAddress = tunnel.BindAddress,
                    BindPort = tunnel.BindPort
                };
                forwarder = await RemotePortForwarder.StartAsync(
                    Connection, tunnel.TargetHost, tunnel.TargetPort, options, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                var options = new LocalPortForwardOptions
                {
                    BindAddress = IPAddress.Parse(tunnel.BindAddress),
                    BindPort = tunnel.BindPort
                };
                forwarder = tunnel.Kind == SshTunnelKind.Dynamic
                    ? LocalPortForwarder.StartDynamic(Connection, options)
                    : LocalPortForwarder.Start(Connection, tunnel.TargetHost, tunnel.TargetPort, options);
            }

            return new TunnelLease(forwarder, onForwardError);
        }
        catch (SshForwardException error) when (error.FailureKind is
            SshForwardFailureKind.ListenFailed or SshForwardFailureKind.RemoteListenRejected)
        {
            throw new SshTunnelListenException("The requested SSH listener could not be opened.", error);
        }
        finally
        {
            EndOperation();
        }
    }

    private sealed class TunnelLease : IAsyncDisposable
    {
        private readonly PortForwarder _forwarder;
        private readonly Action? _onError;

        public TunnelLease(PortForwarder forwarder, Action? onError)
        {
            _forwarder = forwarder;
            _onError = onError;
            _forwarder.Error += OnError;
        }

        private void OnError(object? sender, ForwardErrorEventArgs args) => _onError?.Invoke();

        public ValueTask DisposeAsync()
        {
            _forwarder.Error -= OnError;
            return _forwarder.DisposeAsync();
        }
    }
}
