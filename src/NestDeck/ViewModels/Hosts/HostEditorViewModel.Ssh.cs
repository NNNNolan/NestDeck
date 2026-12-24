using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NestDeck.Core.Hosts;
using NestDeck.Core.Security;
using NestDeck.Resources;

namespace NestDeck.ViewModels.Hosts;

public sealed record SshJumpChoice(Guid? Id, string Label)
{
    public override string ToString() => Label;
}

public sealed partial class HostEditorViewModel
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ActiveSshNetwork))]
    [NotifyPropertyChangedFor(nameof(SshNetworkAction))]
    private bool _isSshNetworkOpen;

    public HostEditorViewModel? ActiveSshNetwork => IsSshNetworkOpen ? this : null;
    public string SshNetworkAction => Strings.Get(IsSshNetworkOpen ? "SshBackToHost" : "SshNetworkSettings", Strings.Culture);

    [ObservableProperty] private IReadOnlyList<SshJumpChoice> _jumpHostChoices = [];
    [ObservableProperty] private SshJumpChoice? _selectedJumpHost;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasProxy))]
    [NotifyPropertyChangedFor(nameof(ProxyPasswordPlaceholder))]
    private SshProxyKind _proxyKind;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ProxyPasswordPlaceholder))]
    private string _proxyHost = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ProxyPasswordPlaceholder))]
    private string _proxyPort = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ProxyPasswordPlaceholder))]
    private string _proxyUsername = string.Empty;

    [ObservableProperty] private string _proxyPassword = string.Empty;

    public bool HasProxy => ProxyKind != SshProxyKind.None;
    public ObservableCollection<SshTunnelEditorViewModel> TunnelRules { get; } = [];
    public string ProxyPasswordPlaceholder => CanKeepProxyPassword ? Strings.Get("LoginPasswordKeep", Strings.Culture) : string.Empty;

    private bool CanKeepProxyPassword => _original?.SshOptions.Proxy is { } saved &&
        HostSecretReferences.TryGetSshProxy(_original.Id, _original.SshOptions.ProxyCredentialReference, out _) &&
        saved.Kind == ProxyKind && string.Equals(saved.Host, ProxyHost.Trim(), StringComparison.OrdinalIgnoreCase) &&
        saved.Port.ToString(CultureInfo.InvariantCulture) == ProxyPort.Trim() && saved.Username == ProxyUsername.Trim();

    private void LoadSshNetwork(HostProfile? host)
    {
        var options = host?.SshOptions ?? new SshOptions();
        var choices = new List<SshJumpChoice> { new(null, Strings.Get("SshNoJump", Strings.Culture)) };
        foreach (var candidate in _availableHosts)
        {
            if (candidate.Protocol == ConnectionProtocol.Ssh && candidate.Id != host?.Id)
            {
                choices.Add(new(candidate.Id, $"{candidate.Name}  ({HostProfileRules.FormatEndpoint(candidate)})"));
            }
        }

        if (options.JumpHostId is { } id && choices.All(choice => choice.Id != id))
        {
            choices.Add(new(id, Strings.Get("SshJumpMissing", Strings.Culture)));
        }

        JumpHostChoices = choices;
        SelectedJumpHost = choices.First(choice => choice.Id == options.JumpHostId);
        ProxyKind = options.Proxy?.Kind ?? SshProxyKind.None;
        ProxyHost = options.Proxy?.Host ?? string.Empty;
        ProxyPort = options.Proxy?.Port.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
        ProxyUsername = options.Proxy?.Username ?? string.Empty;
        ProxyPassword = string.Empty;
        TunnelRules.Clear();
        foreach (var tunnel in options.Tunnels)
        {
            TunnelRules.Add(new SshTunnelEditorViewModel(tunnel));
        }
    }

    partial void OnProxyKindChanged(SshProxyKind oldValue, SshProxyKind newValue)
    {
        if (!HasProxy)
        {
            ProxyPassword = string.Empty;
            return;
        }

        var oldPort = oldValue == SshProxyKind.HttpConnect ? "8080" : "1080";
        if (ProxyPort.Length == 0 || ProxyPort == oldPort)
        {
            ProxyPort = newValue == SshProxyKind.HttpConnect ? "8080" : "1080";
        }
    }

    [RelayCommand]
    private void ToggleSshNetwork() => IsSshNetworkOpen = !IsSshNetworkOpen;

    [RelayCommand]
    private void AddTunnel() => TunnelRules.Add(new SshTunnelEditorViewModel());

    [RelayCommand]
    private void RemoveTunnel(SshTunnelEditorViewModel tunnel) => TunnelRules.Remove(tunnel);

    private SshOptions BuildSshNetwork(SshOptions options)
    {
        SshProxyOptions? proxy = null;
        if (HasProxy)
        {
            int.TryParse(ProxyPort, NumberStyles.Integer, CultureInfo.InvariantCulture, out var port);
            proxy = new SshProxyOptions(ProxyKind, ProxyHost, port, ProxyUsername);
            try
            {
                proxy = proxy.Normalize();
            }
            catch (ArgumentException)
            {
                throw new HostValidationException([new("sshProxy", "invalid")]);
            }

            if (proxy.Username.Length == 0 && ProxyPassword.Length > 0 ||
                proxy.Username.Length > 0 && ProxyPassword.Length == 0 && !CanKeepProxyPassword)
            {
                throw new HostValidationException([new("sshProxyPassword", "invalid")]);
            }
        }

        return options with
        {
            JumpHostId = SelectedJumpHost?.Id,
            Proxy = proxy,
            ProxyCredentialReference = CanKeepProxyPassword ? options.ProxyCredentialReference : null,
            Tunnels = TunnelRules.Select(rule => rule.Build()).ToArray()
        };
    }
}
