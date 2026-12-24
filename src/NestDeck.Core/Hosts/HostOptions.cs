namespace NestDeck.Core.Hosts;

public enum SshAuthenticationMethod
{
    Password = 1,
    PrivateKey = 2
}

public enum CredentialStrategy
{
    AskEveryTime = 1,
    StoredReference = 2
}

public enum SshDefaultEntry
{
    Terminal = 1,
    Sftp = 2
}

public enum RdpGatewayMode
{
    Direct = 1,
    Required = 2
}

public enum TelnetEnterMode
{
    CrLf = 1,
    CrNul = 2,
    Cr = 3
}

public enum TelnetLocalEcho
{
    Auto = 1,
    On = 2,
    Off = 3
}

public enum SerialStopBits
{
    One = 1,
    OnePointFive = 2,
    Two = 3
}

public enum SerialParity
{
    None = 1,
    Even = 2,
    Odd = 3,
    Mark = 4,
    Space = 5
}

public enum SerialFlowControl
{
    None = 1,
    RtsCts = 2,
    XOnXOff = 3,
    Both = 4
}

public enum SerialEnterMode
{
    Cr = 1,
    Lf = 2,
    CrLf = 3
}

public enum VncSecurityMode
{
    Auto = 1,
    None = 2,
    VncAuthentication = 3,
    VeNCrypt = 4,
    AppleRemoteDesktop = 5
}

public enum VncEncodingPreference
{
    Auto = 1,
    Tight = 2,
    Zrle = 3,
    Hextile = 4,
    Raw = 5
}

public sealed record SshOptions
{
    public SshAuthenticationMethod AuthenticationMethod { get; init; } = SshAuthenticationMethod.Password;
    public string? PrivateKeyPassphraseReference { get; init; }
    public bool OpenSftpOnConnected { get; init; }
    public string SftpStartupPath { get; init; } = string.Empty;
    public SshDefaultEntry DefaultEntry { get; init; } = SshDefaultEntry.Terminal;
    public Guid? JumpHostId { get; init; }
    public SshProxyOptions? Proxy { get; init; }
    public string? ProxyCredentialReference { get; init; }
    public IReadOnlyList<SshTunnel> Tunnels { get; init => field = value is { Count: > 0 } ? value : []; } = [];
}

public sealed record RdpOptions
{
    public string Domain { get; init; } = string.Empty;
    public RdpGatewayMode GatewayMode { get; init; } = RdpGatewayMode.Direct;
    public string GatewayHost { get; init; } = string.Empty;
    public int? GatewayPort { get; init; }
    public string GatewayUsername { get; init; } = string.Empty;
    public string? GatewayCredentialReference { get; init; }
    public int? DesktopWidth { get; init; }
    public int? DesktopHeight { get; init; }
    public bool TextClipboardEnabled { get; init; } = true;
}

public sealed record TelnetOptions
{
    public string TerminalType { get; init; } = "xterm-256color";
    public TelnetEnterMode EnterMode { get; init; } = TelnetEnterMode.CrLf;
    public bool RequestBinary { get; init; } = true;
    public TelnetLocalEcho LocalEcho { get; init; } = TelnetLocalEcho.Auto;
}

public sealed record SerialOptions
{
    public int BaudRate { get; init; } = 115200;
    public int DataBits { get; init; } = 8;
    public SerialStopBits StopBits { get; init; } = SerialStopBits.One;
    public SerialParity Parity { get; init; } = SerialParity.None;
    public SerialFlowControl FlowControl { get; init; } = SerialFlowControl.None;
    public bool Dtr { get; init; } = true;
    public bool Rts { get; init; } = true;
    public SerialEnterMode EnterMode { get; init; } = SerialEnterMode.Cr;
    public bool ImplicitLf { get; init; }
    public bool ImplicitCr { get; init; }
    public bool LocalEcho { get; init; }
    public int TxDelayPerByteMs { get; init; }
    public int TxDelayPerLineMs { get; init; }
}

public sealed record VncOptions
{
    public VncSecurityMode Security { get; init; } = VncSecurityMode.Auto;
    public bool Shared { get; init; } = true;
    public VncEncodingPreference Encoding { get; init; } = VncEncodingPreference.Auto;
    public int CompressionLevel { get; init; } = 2;
    public bool TextClipboardEnabled { get; init; } = true;
    public string? CertificateSha256 { get; init; }
}
