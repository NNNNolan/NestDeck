using CommunityToolkit.Mvvm.ComponentModel;
using NestDeck.Core.Hosts;
using NestDeck.Services.Hosts;
using NestDeck.Resources;

namespace NestDeck.ViewModels.Launcher;

public sealed partial class LauncherHostItemViewModel : LocalizedObservableObject
{
    public LauncherHostItemViewModel(HostProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        Profile = profile;
        Endpoint = HostProfileRules.FormatEndpoint(profile);
        SearchFields = HostLibraryQuery.SearchFields(profile, Endpoint);
    }

    public HostProfile Profile { get; }

    public Guid HostId => Profile.Id;

    public string Name => Profile.Name;

    public string Endpoint { get; }

    internal string SearchFields { get; }

    public string GroupPath => Profile.GroupPath;

    public string ProtocolLabel => Profile.Protocol switch
    {
        ConnectionProtocol.Rdp => "RDP",
        ConnectionProtocol.Telnet => "Telnet",
        ConnectionProtocol.Serial => "Serial",
        ConnectionProtocol.Vnc => "VNC",
        ConnectionProtocol.Local => "Local",
        _ => "SSH",
    };

    public bool IsSsh => Profile.Protocol == ConnectionProtocol.Ssh;

    public bool IsRdp => Profile.Protocol == ConnectionProtocol.Rdp;

    public bool IsTelnet => Profile.Protocol == ConnectionProtocol.Telnet;

    public bool IsSerial => Profile.Protocol == ConnectionProtocol.Serial;

    public bool IsVnc => Profile.Protocol == ConnectionProtocol.Vnc;

    public bool IsLocal => Profile.Protocol == ConnectionProtocol.Local;

    public bool ShowsTerminalIcon => IsSsh || IsLocal;

    public bool CanOpen => IsSsh || IsRdp || IsTelnet || IsSerial || IsVnc || IsLocal;

    public string AccessibleName =>
        Strings.Format("QuickLauncherResultAccessible", Name, ProtocolLabel, Endpoint);

    public string HelpText => AccessibleName;

    [ObservableProperty]
    private bool _isSelected;
}
