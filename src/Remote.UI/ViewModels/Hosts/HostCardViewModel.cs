using Avalonia.Media;
using CommunityToolkit.Mvvm.Input;
using Remote.Core.Hosts;
using Remote.UI.Resources;
using TKCode.Arc;

namespace Remote.UI.ViewModels.Hosts;

public sealed class HostCardViewModel : LocalizedObservableObject
{
    private readonly HostLibraryViewModel _owner;

    public HostCardViewModel(HostProfile profile, HostLibraryViewModel owner)
    {
        Profile = profile;
        _owner = owner;
        EditCommand = new RelayCommand(() => owner.Edit(this));
        ConnectCommand = new AsyncRelayCommand(ConnectAsync, () => CanConnect);
        DuplicateCommand = new AsyncRelayCommand(() => owner.DuplicateAsync(this));
        TogglePinCommand = new AsyncRelayCommand(() => owner.TogglePinAsync(this));
        DeleteCommand = new RelayCommand(() => owner.RequestDelete(this));
    }

    public HostProfile Profile { get; }

    public Guid HostId => Profile.Id;

    public string Name => Profile.Name;

    public string AccessibleName => Strings.Format("HostCardAccessible", Name, ProtocolLabel, Endpoint);

    public string Endpoint => BuildEndpoint(Profile);

    public bool IsSsh => Profile.Protocol == ConnectionProtocol.Ssh;

    public bool IsRdp => Profile.Protocol == ConnectionProtocol.Rdp;

    public Geometry ProtocolIcon => IsRdp ? ArcIcons.Monitor : ArcIcons.Terminal;

    public string ProtocolLabel => IsRdp ? "RDP" : "SSH";

    public bool IsPinned => Profile.IsPinned;

    public string PinnedLabel => Strings.Get("Pinned");

    public string ConnectAccessibleName => Strings.Format("ConnectHost", Name);

    public string ConnectHelpText => string.Empty;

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

    public IRelayCommand DeleteCommand { get; }

    protected override void RefreshLocalizedProperties()
    {
        OnPropertyChanged(nameof(AccessibleName));
        OnPropertyChanged(nameof(PinnedLabel));
        OnPropertyChanged(nameof(ConnectAccessibleName));
        OnPropertyChanged(nameof(ConnectHelpText));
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

    private static string BuildEndpoint(HostProfile profile)
    {
        var address = profile.Address.Contains(':') &&
                      !profile.Address.StartsWith("[", StringComparison.Ordinal)
            ? $"[{profile.Address}]"
            : profile.Address;
        var defaultPort = HostProfileRules.GetDefaultPort(profile.Protocol);
        var endpoint = $"{profile.Username}@{address}";
        return profile.Port == defaultPort ? endpoint : $"{endpoint}:{profile.Port}";
    }
}
