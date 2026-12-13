using CommunityToolkit.Mvvm.ComponentModel;
using Remote.Core.Hosts;
using Remote.Services.Hosts;
using Remote.UI.Resources;

namespace Remote.UI.ViewModels.Launcher;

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

    public string ProtocolLabel =>
        Profile.Protocol == ConnectionProtocol.Rdp ? "RDP" : "SSH";

    public bool IsSsh => Profile.Protocol == ConnectionProtocol.Ssh;

    public bool IsRdp => Profile.Protocol == ConnectionProtocol.Rdp;

    public bool CanOpen => IsSsh || IsRdp;

    public string AccessibleName =>
        Strings.Format("QuickLauncherResultAccessible", Name, ProtocolLabel, Endpoint);

    public string HelpText => AccessibleName;

    [ObservableProperty]
    private bool _isSelected;
}
