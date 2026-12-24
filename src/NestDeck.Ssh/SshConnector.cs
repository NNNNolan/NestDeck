using System.Net.Sockets;
using System.Security.Cryptography;
using NestDeck.Core.Connections;
using NestDeck.Core.Hosts;
using NestDeck.Core.Security;
using NestDeck.Security;
using NestDeck.Protocols.Ssh.Auth;
using NestDeck.Protocols.Ssh.Crypto;
using NestDeck.Protocols.Ssh.Diagnostics;
using NestDeck.Protocols.Ssh.Keys;
using NestDeck.Protocols.Ssh.Session;
using NestDeck.Protocols.Ssh.Transport;

namespace NestDeck.Ssh;

public sealed class SshConnector
{
    private readonly ISecretProvider _secretProvider;
    private readonly HostKeyTrustService _trust;
    private readonly IHostKeyApprover? _hostKeyApprover;
    private readonly SensitiveTextRedactor _redactor;

    public SshConnector(
        ISecretProvider secretProvider,
        HostKeyTrustService trust,
        IHostKeyApprover? hostKeyApprover = null,
        SensitiveTextRedactor? redactor = null)
    {
        _secretProvider = secretProvider ?? throw new ArgumentNullException(nameof(secretProvider));
        _trust = trust ?? throw new ArgumentNullException(nameof(trust));
        _hostKeyApprover = hostKeyApprover;
        _redactor = redactor ?? new SensitiveTextRedactor();
    }

    public ValueTask<SshSession> ConnectAsync(
        SshConnectionSpec spec,
        CancellationToken cancellationToken) =>
        ConnectAsync(spec, progress: null, cancellationToken);

    public async ValueTask<SshSession> ConnectAsync(
        SshConnectionSpec spec,
        IProgress<SshConnectionPhase>? progress,
        CancellationToken cancellationToken) =>
        new(await ConnectTransportAsync(spec, progress, cancellationToken).ConfigureAwait(false), spec.ConnectTimeout);

    public async ValueTask<SshConnectionLease> ConnectTransportAsync(
        SshConnectionSpec spec,
        IProgress<SshConnectionPhase>? progress,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(spec);
        cancellationToken.ThrowIfCancellationRequested();
        var ownedResources = new List<IDisposable>();
        var policies = new List<SshHostKeyPolicy>();
        var algorithms = SshAlgorithmSet.Default;
        algorithms = algorithms with { KeyExchange = ApplyKeyExchangePolicy(algorithms.KeyExchange) };

        async ValueTask<SshConnectionOptions> CreateOptionsAsync(SshConnectionSpec hop, ISshTransportDialer dialer)
        {
            await PrepareTrustAsync(hop.Endpoint, cancellationToken).ConfigureAwait(false);
            var credential = await CreateCredentialAsync(hop, cancellationToken).ConfigureAwait(false);
            if (credential.OwnedResource is { } resource)
            {
                ownedResources.Add(resource);
            }

            var policy = new SshHostKeyPolicy(_trust, hop.Endpoint, _hostKeyApprover, progress);
            policies.Add(policy);
            return new SshConnectionOptions(hop.Username, hop.Endpoint.Host, hop.Endpoint.Port)
            {
                Credentials = [credential.Credential],
                HostKeyPolicy = policy,
                Algorithms = algorithms,
                Dialer = dialer,
                ConnectTimeout = hop.ConnectTimeout,
                AuthenticationTimeout = hop.ConnectTimeout,
                KeepAlive = new SshKeepAlivePolicy(hop.KeepAliveInterval),
            };
        }

        SshConnection? connection = null;
        var connecting = false;
        try
        {
            var dialer = await CreateProxyDialerAsync(spec, cancellationToken).ConfigureAwait(false);
            foreach (var jump in spec.JumpHosts)
            {
                if (jump.JumpHosts.Count != 0 || jump.Proxy is not null)
                {
                    throw new HostConnectionException(HostConnectionError.Configuration, "Expected a resolved SSH route.");
                }

                dialer = DialerChain.Jump(await CreateOptionsAsync(jump, dialer).ConfigureAwait(false));
            }

            var options = await CreateOptionsAsync(spec, dialer).ConfigureAwait(false);
            progress?.Report(SshConnectionPhase.EstablishingTransport);
            connecting = true;
            connection = await SshConnection.ConnectAsync(options, cancellationToken).ConfigureAwait(false);
            var fingerprint = connection.HostKey.Sha256Fingerprint;
            if (string.IsNullOrWhiteSpace(fingerprint))
            {
                throw new HostConnectionException(
                    HostConnectionError.HostKeyVerificationUnavailable,
                    "The server host key fingerprint is unavailable.");
            }

            return new SshConnectionLease(connection, fingerprint, ownedResources);
        }
        catch (Exception exception)
        {
            var cleanupFailures = new List<Exception>();
            if (connection is not null)
            {
                try
                {
                    await connection.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception cleanupFailure)
                {
                    cleanupFailures.Add(cleanupFailure);
                }
            }

            foreach (var ownedResource in ownedResources)
            {
                try
                {
                    ownedResource.Dispose();
                }
                catch (Exception cleanupFailure)
                {
                    cleanupFailures.Add(cleanupFailure);
                }
            }

            var failure = connecting ? MapConnectFailure(exception, policies, cancellationToken) : exception;
            if (cleanupFailures.Count == 0)
            {
                if (ReferenceEquals(failure, exception))
                {
                    throw;
                }

                throw failure;
            }

            throw new AggregateException([failure, .. cleanupFailures]);
        }
    }

    private async ValueTask<ISshTransportDialer> CreateProxyDialerAsync(
        SshConnectionSpec spec, CancellationToken cancellationToken)
    {
        if (spec.Proxy is not { } proxy)
        {
            return DialerChain.Tcp;
        }

        SshProxyCredentials? credentials = null;
        if (proxy.Username.Length > 0)
        {
            var reference = spec.ProxyPassword ?? throw new HostConnectionException(
                HostConnectionError.Configuration, "The SSH proxy password is missing.");
            using var secret = await ResolveSecretAsync(reference, cancellationToken).ConfigureAwait(false);
            credentials = new SshProxyCredentials(proxy.Username, secret.CopyAsString());
        }

        return proxy.Kind switch
        {
            SshProxyKind.Socks5 => DialerChain.Socks5(proxy.Host, proxy.Port, credentials),
            SshProxyKind.HttpConnect => DialerChain.HttpConnect(proxy.Host, proxy.Port, credentials),
            _ => throw new HostConnectionException(HostConnectionError.Configuration, "Unsupported SSH proxy type.")
        };
    }

    private static IReadOnlyList<string> ApplyKeyExchangePolicy(
        IReadOnlyList<string> algorithms)
    {
        var ordered = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var algorithm in algorithms)
        {
            ordered.Add(algorithm, false);
        }

        SshKeyExchangePolicy.Apply(ordered);
        return [.. ordered.Keys];
    }

    private async ValueTask PrepareTrustAsync(
        NetworkEndpoint endpoint,
        CancellationToken cancellationToken)
    {
        try
        {
            await _trust.PrepareAsync(endpoint, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            throw new HostConnectionException(
                HostConnectionError.HostKeyVerificationUnavailable,
                "The host key store could not be read.",
                exception);
        }
    }

    private async ValueTask<CredentialSetup> CreateCredentialAsync(
        SshConnectionSpec spec,
        CancellationToken cancellationToken)
    {
        switch (spec.Authentication)
        {
            case SshAuthentication.Password password:
            {
                using var secret = await ResolveSecretAsync(password.Secret, cancellationToken).ConfigureAwait(false);
                return new CredentialSetup(
                    new PasswordCredential(secret.CopyAsString()),
                    ownedResource: null);
            }

            case SshAuthentication.PrivateKey privateKey:
                return await CreatePrivateKeyCredentialAsync(privateKey, cancellationToken).ConfigureAwait(false);

            default:
                throw new HostConnectionException(
                    HostConnectionError.Configuration,
                    "Unsupported SSH authentication method.");
        }
    }

    private async ValueTask<CredentialSetup> CreatePrivateKeyCredentialAsync(
        SshAuthentication.PrivateKey privateKey,
        CancellationToken cancellationToken)
    {
        SecretMaterial? passphrase = null;
        InMemorySshSigner? signer = null;
        try
        {
            string? passphraseText = null;
            if (privateKey.Passphrase is { } passphraseReference)
            {
                passphrase = await ResolveSecretAsync(passphraseReference, cancellationToken).ConfigureAwait(false);
                passphraseText = passphrase.CopyAsString();
            }

            try
            {
                signer = await SshPrivateKeyFile
                    .LoadAsync(privateKey.KeyFilePath, passphraseText, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (SshPrivateKeyException error) when (
                error.Reason == SshFailureReason.KeyPassphraseRequired &&
                passphrase is null && privateKey.RequestPassphrase is not null)
            {
                passphrase = await privateKey.RequestPassphrase(cancellationToken).ConfigureAwait(false);
                signer = await SshPrivateKeyFile
                    .LoadAsync(privateKey.KeyFilePath, passphrase.CopyAsString(), cancellationToken)
                    .ConfigureAwait(false);
            }
            var credential = new PublicKeyCredential(signer, privateKey.KeyFilePath);
            var setup = new CredentialSetup(credential, signer);
            signer = null;
            return setup;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (IsPrivateKeyLoadFailure(exception))
        {
            throw new HostConnectionException(
                HostConnectionError.PrivateKey,
                "The private key could not be loaded.",
                exception);
        }
        finally
        {
            passphrase?.Dispose();
            signer?.Dispose();
        }
    }

    private static bool IsPrivateKeyLoadFailure(Exception exception) =>
        exception is SshPrivateKeyException or IOException or UnauthorizedAccessException or
            ArgumentException or NotSupportedException or CryptographicException;

    private async ValueTask<SecretMaterial> ResolveSecretAsync(
        SecretReference reference,
        CancellationToken cancellationToken)
    {
        var secret = await _secretProvider.ResolveAsync(reference, cancellationToken).ConfigureAwait(false);
        return secret ?? throw new HostConnectionException(
            HostConnectionError.Configuration,
            "The referenced SSH credential is unavailable.");
    }

    private Exception MapConnectFailure(
        Exception exception,
        IReadOnlyList<SshHostKeyPolicy> policies,
        CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return new OperationCanceledException(
                exception.Message,
                exception,
                cancellationToken);
        }

        if (exception is HostConnectionException or HostKeyRejectedException)
        {
            return exception;
        }

        if (FindHostConnectionException(exception) is { } hostConnectionException)
        {
            return hostConnectionException;
        }

        if (exception is SshConnectException
            {
                Reason: SshFailureReason.HostKeyRejected or SshFailureReason.HostKeyChanged,
            } && policies.FirstOrDefault(p => p.RejectedChallenge is not null) is { } policy &&
            policy.RejectedChallenge is { } challenge)
        {
            return new HostKeyRejectedException(challenge, policy.RejectionMessage);
        }

        if (exception is OperationCanceledException)
        {
            return new HostConnectionException(
                HostConnectionError.Timeout,
                "SSH connection timed out.",
                exception);
        }

        return MapException(exception);
    }

    private static HostConnectionException? FindHostConnectionException(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is HostConnectionException hostConnectionException)
            {
                return hostConnectionException;
            }
        }

        return null;
    }

    private HostConnectionException MapException(Exception exception)
    {
        var detail = _redactor.RedactForLog(exception);
        return exception switch
        {
            SshAuthenticationException => new HostConnectionException(
                HostConnectionError.Authentication,
                "SSH authentication failed.",
                exception),
            SshPrivateKeyException => new HostConnectionException(
                HostConnectionError.PrivateKey,
                "The private key could not be loaded.",
                exception),
            SshConnectException connect => MapConnectException(connect, detail),
            SshConnectionClosedException => new HostConnectionException(
                HostConnectionError.Network,
                "The SSH connection closed during negotiation.",
                exception),
            SshNegotiationException or SshProtocolException => new HostConnectionException(
                HostConnectionError.Protocol,
                detail,
                exception),
            SshException { Reason: SshFailureReason.Timeout or SshFailureReason.TcpTimeout } =>
                new HostConnectionException(
                    HostConnectionError.Timeout,
                    "SSH connection timed out.",
                    exception),
            SshException => new HostConnectionException(
                HostConnectionError.Protocol,
                detail,
                exception),
            SocketException => new HostConnectionException(
                HostConnectionError.Network,
                "The SSH endpoint could not be reached.",
                exception),
            IOException or UnauthorizedAccessException => new HostConnectionException(
                HostConnectionError.PrivateKey,
                "The private key could not be read.",
                exception),
            PlatformNotSupportedException => new HostConnectionException(
                HostConnectionError.Protocol,
                "The SSH key exchange is unavailable on this platform.",
                exception),
            ArgumentException or NotSupportedException => new HostConnectionException(
                HostConnectionError.Configuration,
                "The SSH connection settings are invalid.",
                exception),
            CryptographicException => new HostConnectionException(
                HostConnectionError.Protocol,
                "The SSH key exchange is unavailable on this platform.",
                exception),
            _ => new HostConnectionException(
                HostConnectionError.Network,
                "SSH connection failed.",
                exception),
        };
    }

    private static HostConnectionException MapConnectException(
        SshConnectException exception,
        string detail) =>
        exception.Reason switch
        {
            SshFailureReason.Timeout or SshFailureReason.TcpTimeout =>
                new HostConnectionException(
                    HostConnectionError.Timeout,
                    "SSH connection timed out.",
                    exception),
            SshFailureReason.DnsFailure or
                SshFailureReason.TcpRefused or
                SshFailureReason.TcpUnreachable or
                SshFailureReason.ProxyUnreachable or
                SshFailureReason.ProxyRefused or
                SshFailureReason.TlsFailed or
                SshFailureReason.ClosedByPeer or
                SshFailureReason.Disconnected or
                SshFailureReason.KeepAliveTimeout =>
                new HostConnectionException(
                    HostConnectionError.Network,
                    detail,
                    exception),
            SshFailureReason.ProxyAuthRequired or SshFailureReason.ProxyAuthFailed =>
                new HostConnectionException(HostConnectionError.ProxyCredentials, "Proxy authentication failed.", exception),
            SshFailureReason.AuthenticationMethodExhausted or
                SshFailureReason.TwoFactorRequired or
                SshFailureReason.PasswordExpired =>
                new HostConnectionException(
                    HostConnectionError.Authentication,
                    "SSH authentication failed.",
                    exception),
            SshFailureReason.KeyFileUnreadable or
                SshFailureReason.KeyFormatInvalid or
                SshFailureReason.KeyPassphraseRequired or
                SshFailureReason.KeyPassphraseIncorrect or
                SshFailureReason.KeyMismatch =>
                new HostConnectionException(
                    HostConnectionError.PrivateKey,
                    "The private key could not be loaded.",
                    exception),
            SshFailureReason.HostKeyRejected or SshFailureReason.HostKeyChanged =>
                new HostConnectionException(
                    HostConnectionError.HostKeyRejected,
                    "The SSH server host key was rejected.",
                    exception),
            SshFailureReason.HostKeyStoreFailed =>
                new HostConnectionException(
                    HostConnectionError.HostKeyVerificationUnavailable,
                    "The host key decision could not be stored.",
                    exception),
            SshFailureReason.InvalidConfiguration =>
                new HostConnectionException(
                    HostConnectionError.Configuration,
                    "The SSH connection settings are invalid.",
                    exception),
            SshFailureReason.NegotiationFailed or
                SshFailureReason.NotAnSshServer or
                SshFailureReason.VersionMismatch or
                SshFailureReason.ProtocolError =>
                new HostConnectionException(
                    HostConnectionError.Protocol,
                    detail,
                    exception),
            _ => new HostConnectionException(
                HostConnectionError.Network,
                detail,
                exception),
        };

    private sealed class CredentialSetup(SshCredential credential, IDisposable? ownedResource)
    {
        public SshCredential Credential { get; } = credential;

        public IDisposable? OwnedResource { get; } = ownedResource;
    }
}
