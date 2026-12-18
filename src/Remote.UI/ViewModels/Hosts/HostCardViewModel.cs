using Avalonia.Media;
using CommunityToolkit.Mvvm.Input;
using Remote.Core.Hosts;
using Remote.Services.Hosts;
using Remote.UI.Resources;
using TKCode.Arc;

namespace Remote.UI.ViewModels.Hosts;

public sealed class HostCardViewModel : LocalizedObservableObject
{
    private static readonly IBrush Terminal = Gradient("#565963", "#222328");
    private static readonly IBrush Desktop = Gradient("#4DB6FF", "#0B66E9");
    private static readonly IBrush Database = Gradient("#968BFF", "#6050D6");
    private static readonly IBrush Cloud = Gradient("#29CBCF", "#008AAB");
    private static readonly IBrush Container = Gradient("#FAAC50", "#EF7028");
    private static readonly IBrush Telnet = Gradient("#3FB8AF", "#117C78");
    private static readonly IBrush Serial = Gradient("#E8A84C", "#9D6216");
    private static readonly IBrush RemoteDesktop = Gradient("#948BFF", "#5D4DD7");
    private readonly HostLibraryViewModel _owner;

    public HostCardViewModel(HostProfile profile, HostLibraryViewModel owner)
    {
        Profile = profile;
        Endpoint = HostProfileRules.FormatEndpoint(profile);
        SearchFields = HostLibraryQuery.SearchFields(profile, Endpoint);
        (ProtocolIcon, IconBackground) = GetSymbol(profile);
        _owner = owner;
        EditCommand = new RelayCommand(() => owner.Edit(this));
        ConnectCommand = new AsyncRelayCommand(ConnectAsync, () => CanConnect);
        DuplicateCommand = new AsyncRelayCommand(() => owner.DuplicateAsync(this));
        TogglePinCommand = new AsyncRelayCommand(() => owner.TogglePinAsync(this));
        ShowInGroupCommand = new RelayCommand(() => owner.ShowInGroup(profile), () => profile.GroupPath.Length > 0);
        DeleteCommand = new RelayCommand(() => owner.RequestDelete(this));
    }

    public HostProfile Profile { get; }

    public Guid HostId => Profile.Id;

    public string Name => Profile.Name;

    public string AccessibleName => Strings.Format("HostCardAccessible", Name, ProtocolLabel, Endpoint);

    public string Endpoint { get; }

    internal string SearchFields { get; }

    public string GroupLabel => Profile.GroupPath.Replace("/", " / ", StringComparison.Ordinal);

    public bool IsSsh => Profile.Protocol == ConnectionProtocol.Ssh;

    public bool IsRdp => Profile.Protocol == ConnectionProtocol.Rdp;

    public bool IsTelnet => Profile.Protocol == ConnectionProtocol.Telnet;

    public bool IsSerial => Profile.Protocol == ConnectionProtocol.Serial;

    public bool IsVnc => Profile.Protocol == ConnectionProtocol.Vnc;

    public Geometry ProtocolIcon { get; }

    public IBrush IconBackground { get; }

    public string ProtocolLabel => Profile.Protocol switch
    {
        ConnectionProtocol.Rdp => "RDP",
        ConnectionProtocol.Telnet => "Telnet",
        ConnectionProtocol.Serial => "Serial",
        ConnectionProtocol.Vnc => "VNC",
        _ => "SSH",
    };

    public bool IsPinned => Profile.IsPinned;

    public string PinnedLabel => Strings.Get("Pinned");

    public bool IsConnected => _owner.IsConnected(Profile);

    private bool CanSwitchToSession => IsConnected && !IsSsh;

    public string ConnectLabel => Strings.Get(CanSwitchToSession ? "SwitchToSession" : "Connect");

    public string ConnectAccessibleName => Strings.Format(CanSwitchToSession ? "SwitchToHost" : "ConnectHost", Name);

    public bool CanConnect => _owner.CanConnect;

    public bool IsSelected
    {
        get => _owner.IsHostSelected(Profile.Id);
        set
        {
            if (value != IsSelected)
            {
                _owner.SetCardSelection(this, value);
            }
        }
    }

    public bool IsSelectionMode => _owner.IsSelectionMode;

    public bool CanChangeSelection => _owner.CanChangeSelection;

    public string SelectAccessibleName => Strings.Format("SelectHost", Name);

    public string MoreAccessibleName => Strings.Format("MoreActions", Name);

    public string EditAccessibleName => Strings.Format("EditHost", Name);

    public string DuplicateAccessibleName => Strings.Format("DuplicateHost", Name);

    public string PinActionLabel => Strings.Get(IsPinned ? "Unpin" : "Pin");

    public string PinAccessibleName => Strings.Format(IsPinned ? "UnpinHost" : "PinHost", Name);

    public string DeleteAccessibleName => Strings.Format("DeleteHost", Name);

    public IRelayCommand EditCommand { get; }

    public IAsyncRelayCommand ConnectCommand { get; }

    public IAsyncRelayCommand DuplicateCommand { get; }

    public IAsyncRelayCommand TogglePinCommand { get; }

    public IRelayCommand ShowInGroupCommand { get; }

    public IRelayCommand DeleteCommand { get; }

    protected override void RefreshLocalizedProperties()
    {
        OnPropertyChanged(nameof(AccessibleName));
        OnPropertyChanged(nameof(PinnedLabel));
        NotifySessionChanged();
        OnPropertyChanged(nameof(IsSelectionMode));
        OnPropertyChanged(nameof(CanChangeSelection));
        OnPropertyChanged(nameof(SelectAccessibleName));
        OnPropertyChanged(nameof(MoreAccessibleName));
        OnPropertyChanged(nameof(EditAccessibleName));
        OnPropertyChanged(nameof(DuplicateAccessibleName));
        OnPropertyChanged(nameof(PinActionLabel));
        OnPropertyChanged(nameof(PinAccessibleName));
        OnPropertyChanged(nameof(DeleteAccessibleName));
    }

    private Task ConnectAsync()
    {
        return _owner.ConnectAsync(this);
    }

    internal void NotifySelectionModeChanged()
    {
        OnPropertyChanged(nameof(IsSelectionMode));
        OnPropertyChanged(nameof(CanChangeSelection));
    }

    internal void NotifyIsSelectedChanged()
    {
        OnPropertyChanged(nameof(IsSelected));
    }

    internal void NotifySessionChanged()
    {
        OnPropertyChanged(nameof(IsConnected));
        OnPropertyChanged(nameof(ConnectLabel));
        OnPropertyChanged(nameof(ConnectAccessibleName));
    }

    private static (Geometry Icon, IBrush Background) GetSymbol(HostProfile host)
    {
        switch (host.Protocol)
        {
            case ConnectionProtocol.Rdp:
                return (ArcIcons.Monitor, Desktop);
            case ConnectionProtocol.Telnet:
                return (ArcIcons.Wifi, Telnet);
            case ConnectionProtocol.Serial:
                return (ArcIcons.Cpu, Serial);
            case ConnectionProtocol.Vnc:
                return (ArcIcons.Image, RemoteDesktop);
        }

        bool HasTag(string tag) => host.Tags.Contains(tag, StringComparer.OrdinalIgnoreCase);
        if (host.GroupPath.EndsWith("数据存储", StringComparison.Ordinal) || HasTag("NAS") || HasTag("PostgreSQL"))
        {
            return (ArcIcons.Database, Database);
        }

        if (host.GroupPath == "边缘节点" || HasTag("CDN"))
        {
            return (ArcIcons.Cloud, Cloud);
        }

        return HasTag("K8s") ? (ArcIcons.Package, Container) : (ArcIcons.Terminal, Terminal);
    }

    private static LinearGradientBrush Gradient(string top, string bottom) => new()
    {
        EndPoint = new Avalonia.RelativePoint(0, 1, Avalonia.RelativeUnit.Relative),
        GradientStops = [new GradientStop(Color.Parse(top), 0), new GradientStop(Color.Parse(bottom), 1)]
    };
}
