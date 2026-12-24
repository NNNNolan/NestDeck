using Avalonia.Media;
using CommunityToolkit.Mvvm.Input;
using NestDeck.Core.Hosts;
using NestDeck.Services.Hosts;
using NestDeck.Resources;
using TKCode.Arc;

namespace NestDeck.ViewModels.Hosts;

public sealed class HostCardViewModel : LocalizedObservableObject
{
    private readonly HostLibraryViewModel _owner;

    public HostCardViewModel(HostProfile profile, HostLibraryViewModel owner)
    {
        Profile = profile;
        Endpoint = HostProfileRules.FormatEndpoint(profile);
        SearchFields = HostLibraryQuery.SearchFields(profile, Endpoint);
        ProtocolIcon = GetSymbol(profile);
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

    public bool IsLocal => Profile.Protocol == ConnectionProtocol.Local;

    public bool HasNetworkEndpoint => HostProfileRules.UsesNetworkEndpoint(Profile.Protocol);

    public Geometry ProtocolIcon { get; }

    public bool IsInspected => ReferenceEquals(_owner.InspectedHost, this);

    public string ConnectionLabel => Strings.Get(IsConnected ? "SessionConnected" : "HostReady");

    public string AuthenticationLabel => Strings.Get(
        IsSsh && Profile.SshOptions.AuthenticationMethod == SshAuthenticationMethod.PrivateKey
            ? "AuthenticationPrivateKey"
            : Profile.CredentialStrategy == CredentialStrategy.StoredReference
                ? "CredentialStoredReference"
                : "CredentialAskEveryTime");

    public string LastConnection => Profile.LastConnectedUtc?.ToLocalTime().ToString("g", Strings.Culture)
        ?? Strings.Get("NoHostActivity");

    internal void NotifyInspectedChanged() => OnPropertyChanged(nameof(IsInspected));

    public string ProtocolLabel => FormatProtocol(Profile.Protocol);

    internal static string FormatProtocol(ConnectionProtocol protocol) => protocol switch
    {
        ConnectionProtocol.Rdp => "RDP",
        ConnectionProtocol.Telnet => "Telnet",
        ConnectionProtocol.Serial => "Serial",
        ConnectionProtocol.Vnc => "VNC",
        ConnectionProtocol.Local => "Local",
        _ => "SSH",
    };

    public bool IsPinned => Profile.IsPinned;

    public string PinnedLabel => Strings.Get("Pinned");

    public bool IsConnected => _owner.FindConnectedSession(Profile) is not null;

    private bool CanSwitchToSession => _owner.FindConnectedSession(Profile)?.CanReuse == true;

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
        OnPropertyChanged(nameof(AuthenticationLabel));
        OnPropertyChanged(nameof(LastConnection));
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
        OnPropertyChanged(nameof(ConnectionLabel));
        OnPropertyChanged(nameof(IsConnected));
        OnPropertyChanged(nameof(ConnectLabel));
        OnPropertyChanged(nameof(ConnectAccessibleName));
    }

    private static Geometry GetSymbol(HostProfile host)
    {
        switch (host.Protocol)
        {
            case ConnectionProtocol.Rdp:
                return ArcIcons.Monitor;
            case ConnectionProtocol.Telnet:
                return ArcIcons.Wifi;
            case ConnectionProtocol.Serial:
                return ArcIcons.Cpu;
            case ConnectionProtocol.Vnc:
                return ArcIcons.Image;
            case ConnectionProtocol.Local:
                return ArcIcons.Terminal;
        }

        bool HasTag(string tag) => host.Tags.Contains(tag, StringComparer.OrdinalIgnoreCase);
        if (host.GroupPath.EndsWith("数据存储", StringComparison.Ordinal) || HasTag("NAS") || HasTag("PostgreSQL"))
        {
            return ArcIcons.Database;
        }

        if (host.GroupPath == "边缘节点" || HasTag("CDN"))
        {
            return ArcIcons.Cloud;
        }

        return HasTag("K8s") ? ArcIcons.Package : ArcIcons.Terminal;
    }
}
