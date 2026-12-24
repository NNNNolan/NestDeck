namespace NestDeck.Core.Hosts;

public sealed record HostProfile
{
    public Guid Id { get; init; }
    public string Name { get; init; } = string.Empty;
    public string Address { get; init; } = string.Empty;
    public int Port { get; init; }
    public string Username { get; init; } = string.Empty;
    public ConnectionProtocol Protocol { get; init; }
    public string GroupPath { get; init; } = string.Empty;
    public IReadOnlyList<string> Tags { get; init; } = Array.Empty<string>();
    public string Notes { get; init; } = string.Empty;
    public bool IsPinned { get; init; }
    public DateTimeOffset? LastConnectedUtc { get; init; }
    public long Revision { get; init; }
    public CredentialStrategy CredentialStrategy { get; init; } = CredentialStrategy.AskEveryTime;
    public string? CredentialReference { get; init; }
    public string? PrivateKeyReference { get; init; }
    public SshOptions SshOptions { get; init; } = new();
    public RdpOptions RdpOptions { get; init; } = new();
    public TelnetOptions TelnetOptions { get; init; } = new();
    public SerialOptions SerialOptions { get; init; } = new();
    public VncOptions VncOptions { get; init; } = new();
}
