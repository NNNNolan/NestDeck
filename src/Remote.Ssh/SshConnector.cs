using System.Net.Sockets;
using Remote.Core.Connections;
using Remote.Core.Security;
using Remote.Security;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace Remote.Ssh;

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
        CancellationToken cancellationToken)
    {
        return ConnectAsync(spec, progress: null, cancellationToken);
    }

    public async ValueTask<SshSession> ConnectAsync(
        SshConnectionSpec spec,
        IProgress<SshConnectionPhase>? progress,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(spec);
        await _trust.PrepareAsync(spec.Endpoint, cancellationToken).ConfigureAwait(false);

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var setup = await CreateClientAsync(spec, cancellationToken).ConfigureAwait(false);
            HostKeyChallenge? rejectedChallenge = null;
            Exception? hostKeyValidationFailure = null;
            string? acceptedFingerprint = null;
            setup.Client.HostKeyReceived += (_, args) =>
            {
                try
                {
                    progress?.Report(SshConnectionPhase.VerifyingHostKey);
                    var evaluation = _trust.Evaluate(spec.Endpoint, args.HostKeyName, args.FingerPrintSHA256);
                    args.CanTrust = evaluation.CanConnect;
                    if (!evaluation.CanConnect)
                    {
                        Interlocked.Exchange(ref rejectedChallenge, evaluation.Challenge);
                    }
                    else
                    {
                        Volatile.Write(ref acceptedFingerprint, args.FingerPrintSHA256);
                        progress?.Report(SshConnectionPhase.Authenticating);
                    }
                }
                catch (Exception exception)
                {
                    args.CanTrust = false;
                    Interlocked.Exchange(ref rejectedChallenge, null);
                    Interlocked.CompareExchange(ref hostKeyValidationFailure, exception, null);
                }
            };

            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(spec.ConnectTimeout);
                progress?.Report(SshConnectionPhase.EstablishingTransport);
                await setup.Client.ConnectAsync(timeout.Token).ConfigureAwait(false);
                return new SshSession(setup.Client, setup.Disposables, Volatile.Read(ref acceptedFingerprint));
            }
            catch (OperationCanceledException exception)
            {
                setup.Dispose();
                if (cancellationToken.IsCancellationRequested)
                {
                    throw new OperationCanceledException(exception.Message, exception, cancellationToken);
                }

                var validationFailure = Volatile.Read(ref hostKeyValidationFailure);
                if (validationFailure is not null)
                {
                    throw new HostConnectionException(
                        HostConnectionError.HostKeyVerificationUnavailable,
                        "The server host key could not be verified.",
                        validationFailure);
                }

                throw new HostConnectionException(
                    HostConnectionError.Timeout,
                    "SSH connection timed out.",
                    exception);
            }
            catch (Exception exception)
            {
                setup.Dispose();
                var validationFailure = Volatile.Read(ref hostKeyValidationFailure);
                if (validationFailure is not null)
                {
                    throw new HostConnectionException(
                        HostConnectionError.HostKeyVerificationUnavailable,
                        "The server host key could not be verified.",
                        validationFailure);
                }

                if (exception is SshOperationTimeoutException)
                {
                    throw new HostConnectionException(
                        HostConnectionError.Timeout,
                        "SSH connection timed out.",
                        exception);
                }

                var challenge = Volatile.Read(ref rejectedChallenge);
                if (challenge is null)
                {
                    throw MapException(exception);
                }

                if (attempt == 0 && _hostKeyApprover is not null)
                {
                    progress?.Report(SshConnectionPhase.AwaitingHostKeyDecision);
                    var decision = await _hostKeyApprover
                        .ApproveAsync(challenge, cancellationToken)
                        .ConfigureAwait(false);
                    if (decision == HostKeyDecision.Reject)
                    {
                        throw new HostKeyRejectedException(challenge, "The host key was rejected by the user.");
                    }

                    try
                    {
                        await _trust
                            .ApplyDecisionAsync(challenge, decision, cancellationToken)
                            .ConfigureAwait(false);
                    }
                    catch (Exception trustException) when (trustException is not OperationCanceledException)
                    {
                        throw new HostConnectionException(
                            HostConnectionError.HostKeyVerificationUnavailable,
                            "The host key decision could not be stored.",
                            trustException);
                    }

                    continue;
                }

                throw new HostKeyRejectedException(
                    challenge,
                    "The host key is not trusted for this endpoint.");
            }
        }

        throw new HostConnectionException(
            HostConnectionError.HostKeyRejected,
            "The host key could not be verified.");
    }

    private async ValueTask<ClientSetup> CreateClientAsync(
        SshConnectionSpec spec,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        switch (spec.Authentication)
        {
            case SshAuthentication.Password password:
            {
                using var secret = await ResolveSecretAsync(password.Secret, cancellationToken).ConfigureAwait(false);
                var method = new PasswordAuthenticationMethod(spec.Username, secret.CopyAsString());
                var connectionInfo = new ConnectionInfo(
                    spec.Endpoint.Host,
                    spec.Endpoint.Port,
                    spec.Username,
                    method)
                {
                    Timeout = spec.ConnectTimeout,
                };
                SshKeyExchangePolicy.Apply(connectionInfo.KeyExchangeAlgorithms);
                var client = new SshClient(connectionInfo)
                {
                    KeepAliveInterval = spec.KeepAliveInterval,
                };
                return new ClientSetup(client, []);
            }
            case SshAuthentication.PrivateKey privateKey:
                return await CreatePrivateKeyClientAsync(spec, privateKey, cancellationToken).ConfigureAwait(false);
            default:
                throw new HostConnectionException(
                    HostConnectionError.Configuration,
                    "Unsupported SSH authentication method.");
        }
    }

    private async ValueTask<ClientSetup> CreatePrivateKeyClientAsync(
        SshConnectionSpec spec,
        SshAuthentication.PrivateKey privateKey,
        CancellationToken cancellationToken)
    {
        SecretMaterial? passphrase = null;
        PrivateKeyFile? keyFile = null;
        try
        {
            if (privateKey.Passphrase is { } passphraseReference)
            {
                passphrase = await ResolveSecretAsync(passphraseReference, cancellationToken).ConfigureAwait(false);
                keyFile = new PrivateKeyFile(privateKey.KeyFilePath, passphrase.CopyAsString());
            }
            else
            {
                keyFile = new PrivateKeyFile(privateKey.KeyFilePath);
            }

            var method = new PrivateKeyAuthenticationMethod(spec.Username, keyFile);
            var connectionInfo = new ConnectionInfo(
                spec.Endpoint.Host,
                spec.Endpoint.Port,
                spec.Username,
                method)
            {
                Timeout = spec.ConnectTimeout,
            };
            SshKeyExchangePolicy.Apply(connectionInfo.KeyExchangeAlgorithms);
            var client = new SshClient(connectionInfo)
            {
                KeepAliveInterval = spec.KeepAliveInterval,
            };
            var setup = new ClientSetup(client, [keyFile]);
            keyFile = null;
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
            keyFile?.Dispose();
        }
    }

    private static bool IsPrivateKeyLoadFailure(Exception exception) =>
        exception is IOException or UnauthorizedAccessException or SshException or ArgumentException or
            NotSupportedException or System.Security.Cryptography.CryptographicException;

    private async ValueTask<SecretMaterial> ResolveSecretAsync(
        SecretReference reference,
        CancellationToken cancellationToken)
    {
        var secret = await _secretProvider.ResolveAsync(reference, cancellationToken).ConfigureAwait(false);
        return secret ?? throw new HostConnectionException(
            HostConnectionError.Configuration,
            "The referenced SSH credential is unavailable.");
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
            SshPassPhraseNullOrEmptyException => new HostConnectionException(
                HostConnectionError.PrivateKey,
                "The private key passphrase is missing or invalid.",
                exception),
            PlatformNotSupportedException or
                System.Security.Cryptography.CryptographicException => new HostConnectionException(
                    HostConnectionError.Protocol,
                    "The SSH key exchange is unavailable on this platform.",
                    exception),
            SocketException => new HostConnectionException(
                HostConnectionError.Network,
                "The SSH endpoint could not be reached.",
                exception),
            SshConnectionException => new HostConnectionException(
                HostConnectionError.Network,
                detail,
                exception),
            SshException => new HostConnectionException(
                HostConnectionError.Protocol,
                detail,
                exception),
            IOException => new HostConnectionException(
                HostConnectionError.PrivateKey,
                "The private key could not be read.",
                exception),
            UnauthorizedAccessException => new HostConnectionException(
                HostConnectionError.PrivateKey,
                "Access to the private key was denied.",
                exception),
            _ => new HostConnectionException(
                HostConnectionError.Network,
                "SSH connection failed.",
                exception),
        };
    }

    private sealed class ClientSetup(SshClient client, IReadOnlyList<IDisposable> disposables) : IDisposable
    {
        public SshClient Client { get; } = client;

        public IReadOnlyList<IDisposable> Disposables { get; } = disposables;

        public void Dispose()
        {
            Client.Dispose();
            foreach (var disposable in Disposables)
            {
                disposable.Dispose();
            }
        }
    }
}
