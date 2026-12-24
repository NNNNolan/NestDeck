using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using NestDeck.Core.Hosts;
using NestDeck.Resources;

namespace NestDeck.ViewModels.Hosts;

public sealed partial class SshTunnelEditorViewModel : LocalizedObservableObject
{
    public SshTunnelEditorViewModel(SshTunnel? rule = null)
    {
        if (rule is null)
        {
            return;
        }

        Name = rule.Name;
        Kind = rule.Kind;
        BindAddress = rule.BindAddress;
        BindPort = rule.BindPort.ToString(CultureInfo.InvariantCulture);
        if (HasTarget)
        {
            TargetHost = rule.TargetHost;
            TargetPort = rule.TargetPort.ToString(CultureInfo.InvariantCulture);
        }

        AutoStart = rule.AutoStart;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTarget))]
    [NotifyPropertyChangedFor(nameof(BindLabel))]
    [NotifyPropertyChangedFor(nameof(TargetLabel))]
    private SshTunnelKind _kind = SshTunnelKind.Local;

    [ObservableProperty] private string _name = string.Empty;
    [ObservableProperty] private string _bindAddress = "127.0.0.1";
    [ObservableProperty] private string _bindPort = string.Empty;
    [ObservableProperty] private string _targetHost = "127.0.0.1";
    [ObservableProperty] private string _targetPort = string.Empty;
    [ObservableProperty] private bool _autoStart;

    public bool HasTarget => Kind != SshTunnelKind.Dynamic;
    public string BindLabel => Strings.Get(Kind == SshTunnelKind.Remote ? "SshRemoteListener" : "SshLocalListener", Strings.Culture);
    public string TargetLabel => Strings.Get(Kind == SshTunnelKind.Remote ? "SshLocalTarget" : "SshRemoteTarget", Strings.Culture);

    internal static LocalizedMessage DescribeError(string code) => code switch
    {
        "duplicate" => new("SshTunnelDuplicate"),
        "host-changed" => new("ReconnectTargetChanged"),
        "invalid-name" => new("SshTunnelNameInvalid", SshTunnel.MaxNameLength),
        _ => new("SshTunnelInvalid")
    };

    internal SshTunnel Build()
    {
        int.TryParse(BindPort, NumberStyles.Integer, CultureInfo.InvariantCulture, out var bind);
        int.TryParse(TargetPort, NumberStyles.Integer, CultureInfo.InvariantCulture, out var target);
        try
        {
            return new SshTunnel(Kind, BindAddress, bind, TargetHost, target, AutoStart, Name).Normalize();
        }
        catch (ArgumentException error)
        {
            var code = error.ParamName == nameof(SshTunnel.Name) ? "invalid-name" : "invalid";
            throw new HostValidationException([new("sshTunnel", code)]);
        }
    }
}
