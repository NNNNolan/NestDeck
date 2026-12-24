using NestDeck.Core.Security;
using NestDeck.Core.Hosts;

namespace NestDeck.Core.Connections;

public abstract record SshAuthentication
{
    private SshAuthentication()
    {
    }

    public sealed record Password(SecretReference Secret) : SshAuthentication;

    public sealed record PrivateKey(string KeyFilePath, SecretReference? Passphrase = null) : SshAuthentication
    {
        public string KeyFilePath { get; init; } = ValidatePath(KeyFilePath);

        public Func<CancellationToken, ValueTask<SecretMaterial>>? RequestPassphrase { get; init; }

        private static string ValidatePath(string value)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(value);
            if (value.Any(char.IsControl))
            {
                throw new ArgumentException("Private key path contains control characters.", nameof(value));
            }

            return value;
        }
    }
}

public sealed record SshConnectionSpec
{
    public SshConnectionSpec(
        NetworkEndpoint endpoint,
        string username,
        SshAuthentication authentication,
        TimeSpan? connectTimeout = null,
        TimeSpan? keepAliveInterval = null)
    {
        Endpoint = endpoint ?? throw new ArgumentNullException(nameof(endpoint));
        ArgumentException.ThrowIfNullOrWhiteSpace(username);
        if (username.Any(char.IsControl))
        {
            throw new ArgumentException("Username contains control characters.", nameof(username));
        }

        if (connectTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(connectTimeout));
        }

        if (keepAliveInterval <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(keepAliveInterval));
        }

        Username = username;
        Authentication = authentication ?? throw new ArgumentNullException(nameof(authentication));
        ConnectTimeout = connectTimeout ?? TimeSpan.FromSeconds(30);
        KeepAliveInterval = keepAliveInterval ?? TimeSpan.FromSeconds(30);
    }

    public NetworkEndpoint Endpoint { get; }

    public string Username { get; }

    public SshAuthentication Authentication { get; }

    public TimeSpan ConnectTimeout { get; }

    public TimeSpan KeepAliveInterval { get; }

    public IReadOnlyList<SshConnectionSpec> JumpHosts { get; init; } = [];

    public SshProxyOptions? Proxy { get; init; }

    public SecretReference? ProxyPassword { get; init; }
}
