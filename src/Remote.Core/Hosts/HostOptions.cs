namespace Remote.Core.Hosts;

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

public sealed record SshOptions
{
    public SshAuthenticationMethod AuthenticationMethod { get; init; } = SshAuthenticationMethod.Password;
    public string? PrivateKeyPassphraseReference { get; init; }
    public bool OpenSftpOnConnected { get; init; }
    public string SftpStartupPath { get; init; } = string.Empty;
    public SshDefaultEntry DefaultEntry { get; init; } = SshDefaultEntry.Terminal;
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
