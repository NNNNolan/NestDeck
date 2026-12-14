using Remote.Core.Hosts;

namespace Remote.UI.ViewModels.Sessions;

public abstract class SessionTabViewModel : LocalizedObservableObject, IAsyncDisposable
{
    protected SessionTabViewModel(HostProfile host)
    {
        ArgumentNullException.ThrowIfNull(host);
        Host = host;
    }

    public event Action<SessionTabViewModel>? CloseRequested;

    public HostProfile Host { get; }

    public abstract Guid SessionId { get; }

    public abstract string TabTitle { get; }

    public abstract string TabAccessibleName { get; }

    public virtual bool IsRdp => false;

    public bool IsSsh => !IsRdp;

    public abstract bool IsConnected { get; }

    internal abstract bool CanReuse { get; }

    internal abstract void SetSelected(bool selected);

    internal virtual ValueTask CloseByUserAsync() => DisposeAsync();

    public abstract ValueTask DisposeAsync();

    protected void NotifyCloseRequested()
    {
        CloseRequested?.Invoke(this);
    }
}
