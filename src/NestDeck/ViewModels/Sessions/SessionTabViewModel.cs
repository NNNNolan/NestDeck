using NestDeck.Core.Connections;
using NestDeck.Core.Hosts;
using NestDeck.Resources;

namespace NestDeck.ViewModels.Sessions;

public abstract class SessionTabViewModel : LocalizedObservableObject, IAsyncDisposable
{
    private readonly Func<Guid, CancellationToken, Task<HostProfile?>>? _reloadHost;
    protected LocalizedMessage? ReloadError { get; private set; }

    protected SessionTabViewModel(
        HostProfile host,
        Func<Guid, CancellationToken, Task<HostProfile?>>? reloadHost = null)
    {
        ArgumentNullException.ThrowIfNull(host);
        Host = host;
        _reloadHost = reloadHost;
    }

    public event Action<SessionTabViewModel>? CloseRequested;

    public HostProfile Host { get; private set; }

    public abstract Guid SessionId { get; }

    public abstract string TabTitle { get; }

    public abstract string TabAccessibleName { get; }

    public ConnectionProtocol Protocol => Host.Protocol;

    public bool IsSsh => Protocol == ConnectionProtocol.Ssh;

    public bool IsRdp => Protocol == ConnectionProtocol.Rdp;

    public bool IsTelnet => Protocol == ConnectionProtocol.Telnet;

    public bool IsSerial => Protocol == ConnectionProtocol.Serial;

    public bool IsLocal => Protocol == ConnectionProtocol.Local;

    public bool IsVnc => Protocol == ConnectionProtocol.Vnc;

    public bool ShowsTerminalIcon =>
        Protocol is ConnectionProtocol.Ssh or
            ConnectionProtocol.Telnet or
            ConnectionProtocol.Serial or
            ConnectionProtocol.Local;

    public bool ShowsGraphicIcon =>
        Protocol is ConnectionProtocol.Rdp or ConnectionProtocol.Vnc;

    public abstract bool IsConnected { get; }

    internal abstract bool CanReuse { get; }

    internal abstract void SetSelected(bool selected);

    internal virtual ValueTask CloseByUserAsync() => DisposeAsync();

    public abstract ValueTask DisposeAsync();

    protected async ValueTask<bool> RefreshHostForReconnectAsync(CancellationToken cancellationToken)
    {
        if (_reloadHost is null)
        {
            return true;
        }

        HostProfile? latest;
        try
        {
            latest = await _reloadHost(Host.Id, cancellationToken).ConfigureAwait(true);
            cancellationToken.ThrowIfCancellationRequested();
            if (latest is null)
            {
                ReloadError = new LocalizedMessage("HostDeleted");
                return false;
            }

            if (latest.Id != Host.Id || !HostIdentityComparer.AreSameEndpoint(Host, latest))
            {
                ReloadError = new LocalizedMessage("ReconnectTargetChanged");
                return false;
            }
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            ReloadError = new LocalizedMessage("ReloadHostError", exception.Message);
            return false;
        }

        ReloadError = null;
        Host = latest;
        OnPropertyChanged(nameof(Host));
        OnPropertyChanged(nameof(TabTitle));
        OnPropertyChanged(nameof(TabAccessibleName));
        return true;
    }

    protected string DescribeConnectionFailure(HostConnectionError? error, string endpoint)
    {
        if (error == HostConnectionError.Configuration && ReloadError is not null)
        {
            return ReloadError.Text;
        }

        if (IsSerial)
        {
            return Strings.Format("SerialPortUnavailable", endpoint);
        }

        if (IsLocal)
        {
            return Strings.Format("LocalShellUnavailable", endpoint);
        }

        var protocol = IsVnc ? "VNC" : "Telnet";
        return error switch
        {
            HostConnectionError.Authentication => Strings.Get("ConnectionAuthenticationFailed"),
            HostConnectionError.HostKeyRejected => Strings.Get("VncCertificateRejected"),
            HostConnectionError.HostKeyVerificationUnavailable => Strings.Get("VncCertificateUnavailable"),
            HostConnectionError.Timeout => Strings.Format("RemoteConnectionTimeout", protocol, endpoint),
            HostConnectionError.Protocol => Strings.Format("RemoteProtocolError", protocol, endpoint),
            HostConnectionError.Configuration => Strings.Format("RemoteConfigurationError", protocol),
            _ => Strings.Format("RemoteConnectionFailed", protocol, endpoint)
        };
    }

    protected static HostConnectionException? FindHostError(Exception exception)
    {
        while (exception is not null)
        {
            if (exception is HostConnectionException hostError)
            {
                return hostError;
            }

            if (exception is AggregateException aggregate)
            {
                foreach (var inner in aggregate.Flatten().InnerExceptions)
                {
                    var found = FindHostError(inner);
                    if (found is not null)
                    {
                        return found;
                    }
                }

                return null;
            }

            exception = exception.InnerException!;
        }

        return null;
    }

    protected void NotifyCloseRequested()
    {
        CloseRequested?.Invoke(this);
    }
}
