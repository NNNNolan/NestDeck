using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using NestDeck.Core.Connections;
using NestDeck.Core.Hosts;
using NestDeck.Core.Security;
using NestDeck.Services.Hosts;
using NestDeck.Vnc;
using NestDeck.Protocols.Vnc;

namespace NestDeck.Services.Sessions;

public sealed class VncSessionFactory : IVncSessionFactory
{
    private const int MaximumCertificateAttempts = 2;

    private readonly HostLibraryService _hosts;
    private readonly IVncConnector _connector;

    public VncSessionFactory(HostLibraryService hosts)
        : this(hosts, VncConnector.Instance)
    {
    }

    internal VncSessionFactory(
        HostLibraryService hosts,
        IVncConnector connector)
    {
        _hosts = hosts ?? throw new ArgumentNullException(nameof(hosts));
        _connector = connector ?? throw new ArgumentNullException(nameof(connector));
    }

    public async ValueTask<IVncSession> ConnectAsync(
        HostProfile host,
        IVncConnectionInteraction interaction,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(interaction);
        cancellationToken.ThrowIfCancellationRequested();
        if (host.Protocol != ConnectionProtocol.Vnc)
        {
            throw new HostConnectionException(
                HostConnectionError.Configuration,
                "The host is not configured for VNC.");
        }

        var endpoint = NetworkEndpoint.Create(host.Address, host.Port);
        var options = host.VncOptions ?? new VncOptions();
        byte[]? certificatePin = ParseCertificatePin(options.CertificateSha256);
        var username = host.Username.Trim();
        var (password, request) = await ResolveCredentialAsync(host, cancellationToken)
            .ConfigureAwait(false);
        var requireUsername = options.Security == VncSecurityMode.AppleRemoteDesktop;
        var requirePassword = requireUsername || options.Security == VncSecurityMode.VncAuthentication;
        var certificateAttempts = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var missingUsername = requireUsername && username.Length == 0;
            var missingPassword = requirePassword && password.Length == 0;
            if (missingUsername || missingPassword)
            {
                using var supplied = await RequestCredentialAsync(
                        request with
                        {
                            UsernameRequired = missingUsername,
                            PasswordRequired = missingPassword
                        },
                        interaction,
                        cancellationToken)
                    .ConfigureAwait(false);
                if (missingUsername)
                {
                    username = supplied.Username!.Trim();
                }

                if (missingPassword)
                {
                    password = supplied.Password!.CopyAsString();
                }
            }

            var clientOptions = new VncClientOptions
            {
                Host = endpoint.Host,
                Port = endpoint.Port,
                Username = username,
                Password = password,
                Security = MapSecurity(options.Security, certificatePin),
                Shared = options.Shared,
                Encoding = MapEncoding(options.Encoding),
                CompressionLevel = options.CompressionLevel,
                CertificatePin = certificatePin,
                ContinuousUpdates = true,
                JpegQuality = null,
                JpegDecoder = null,
                AudioPlayback = false,
                FileTransfer = false,
                AllowUnadvertisedFileTransfer = false
            };

            try
            {
                return await _connector.ConnectAsync(clientOptions, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (VncAuthenticationException exception) when (
                exception.CredentialsMissing &&
                options.Security is VncSecurityMode.Auto or VncSecurityMode.VeNCrypt &&
                (password.Length == 0 || exception.UsernameRequired && username.Length == 0))
            {
                requireUsername = exception.UsernameRequired;
                requirePassword = true;
            }
            catch (VncCertificateRejectedException exception)
            {
                certificateAttempts++;
                if (certificateAttempts >= MaximumCertificateAttempts)
                {
                    throw new HostConnectionException(
                        HostConnectionError.Protocol,
                        "The VNC server certificate changed during the trust prompt.",
                        exception);
                }

                var certificate = InspectCertificate(
                    exception.Pem,
                    host);
                var decision = await interaction
                    .VerifyCertificateAsync(
                        new VncCertificateRequest(
                            host,
                            certificate,
                            exception.PinMismatch),
                        cancellationToken)
                    .ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                switch (decision)
                {
                    case VncCertificateDecision.Reject:
                        throw new HostConnectionException(
                            HostConnectionError.HostKeyRejected,
                            "The VNC server certificate was rejected.",
                            exception);
                    case VncCertificateDecision.AcceptOnce:
                        break;
                    case VncCertificateDecision.AcceptAndRemember:
                        await RememberCertificateAsync(
                                host,
                                certificate,
                                cancellationToken)
                            .ConfigureAwait(false);
                        break;
                    default:
                        throw new HostConnectionException(
                            HostConnectionError.Protocol,
                            "The VNC certificate decision is not supported.",
                            exception);
                }

                certificatePin = ParseCertificatePin(certificate.Sha256);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                throw MapConnectionFailure(exception);
            }
        }
    }

    private async ValueTask<(string Password, VncCredentialRequest Request)>
        ResolveCredentialAsync(
            HostProfile host,
            CancellationToken cancellationToken)
    {
        if (host.VncOptions?.Security != VncSecurityMode.None &&
            host.CredentialStrategy == CredentialStrategy.StoredReference)
        {
            if (!HostSecretReferences.TryGetVncLogin(
                    host.Id,
                    host.CredentialReference,
                    out _))
            {
                return (
                    string.Empty,
                    new VncCredentialRequest(host, ReferenceMissing: true));
            }

            try
            {
                using var stored = await _hosts
                    .ResolveStoredLoginPasswordAsync(host, cancellationToken)
                    .ConfigureAwait(false);
                if (stored is { IsEmpty: false })
                {
                    return (stored.CopyAsString(), new VncCredentialRequest(host));
                }
            }
            catch (SecretStoreException exception)
            {
                return (
                    string.Empty,
                    new VncCredentialRequest(host, StoreError: exception.Error));
            }

            return (
                string.Empty,
                new VncCredentialRequest(host, ReferenceMissing: true));
        }

        return (string.Empty, new VncCredentialRequest(host));
    }

    private static async ValueTask<VncCredentials> RequestCredentialAsync(
        VncCredentialRequest request,
        IVncConnectionInteraction interaction,
        CancellationToken cancellationToken)
    {
        var supplied = await interaction
            .RequestCredentialAsync(request, cancellationToken)
            .ConfigureAwait(false);
        if (supplied is null)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (request.StoreError is { } storeError)
            {
                throw new HostConnectionException(
                    HostConnectionError.Configuration,
                    "The stored VNC credential is unavailable.",
                    new SecretStoreException(
                        storeError,
                        "The system credential store could not provide the VNC credential."));
            }

            if (request.ReferenceMissing)
            {
                throw new HostConnectionException(
                    HostConnectionError.Configuration,
                    "The VNC credential reference is missing or invalid for this host.");
            }

            throw new OperationCanceledException("The VNC credential request was cancelled.");
        }

        try
        {
            if (request.UsernameRequired && string.IsNullOrWhiteSpace(supplied.Username) ||
                request.PasswordRequired && supplied.Password is not { IsEmpty: false })
            {
                throw new HostConnectionException(
                    HostConnectionError.Authentication,
                    "The required VNC credentials are missing.");
            }

            cancellationToken.ThrowIfCancellationRequested();
            return supplied;
        }
        catch
        {
            supplied.Dispose();
            throw;
        }
    }

    private async Task RememberCertificateAsync(
        HostProfile host,
        VncCertificateEvidence certificate,
        CancellationToken cancellationToken)
    {
        try
        {
            var latest = await _hosts.GetAsync(host.Id, cancellationToken).ConfigureAwait(false)
                ?? throw new HostConnectionException(
                    HostConnectionError.Configuration,
                    "The VNC host was deleted before its certificate could be saved.");
            if (latest.Protocol != ConnectionProtocol.Vnc ||
                !string.Equals(latest.Address, host.Address, StringComparison.OrdinalIgnoreCase) ||
                latest.Port != host.Port)
            {
                throw new HostConnectionException(
                    HostConnectionError.Configuration,
                    "The VNC host target changed before its certificate could be saved.");
            }

            await _hosts.UpdateAsync(
                    latest with
                    {
                        VncOptions = (latest.VncOptions ?? new VncOptions()) with
                        {
                            CertificateSha256 = certificate.Sha256
                        }
                    },
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (
            exception is not HostConnectionException &&
            exception is not OperationCanceledException)
        {
            throw new HostConnectionException(
                HostConnectionError.HostKeyVerificationUnavailable,
                "The VNC certificate trust record could not be saved.",
                exception);
        }
    }

    private static VncCertificateEvidence InspectCertificate(
        byte[] pem,
        HostProfile host)
    {
        try
        {
            using var certificate = X509Certificate2.CreateFromPem(
                Encoding.ASCII.GetString(pem));
            return new VncCertificateEvidence(
                host.Address,
                host.Port,
                certificate.Subject,
                certificate.Issuer,
                Convert.ToHexString(SHA256.HashData(certificate.RawData)),
                certificate.NotBefore.ToUniversalTime(),
                certificate.NotAfter.ToUniversalTime());
        }
        catch (Exception exception) when (
            exception is CryptographicException or ArgumentException)
        {
            throw new HostConnectionException(
                HostConnectionError.Protocol,
                "The VNC server certificate could not be inspected.",
                exception);
        }
    }

    private static byte[]? ParseCertificatePin(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        try
        {
            var pin = Convert.FromHexString(
                value.Replace(":", string.Empty, StringComparison.Ordinal));
            if (pin.Length != 32)
            {
                throw new HostConnectionException(
                    HostConnectionError.Configuration,
                    "The VNC certificate fingerprint is invalid.");
            }

            return pin;
        }
        catch (FormatException exception)
        {
            throw new HostConnectionException(
                HostConnectionError.Configuration,
                "The VNC certificate fingerprint is invalid.",
                exception);
        }
    }

    private static VncSecurity MapSecurity(VncSecurityMode security, byte[]? certificatePin) => security switch
    {
        // Auto may otherwise fall back to a handshake where the server never presents its certificate.
        VncSecurityMode.Auto when certificatePin is not null => VncSecurity.VeNCrypt,
        VncSecurityMode.None => VncSecurity.None,
        VncSecurityMode.VncAuthentication => VncSecurity.VncAuthentication,
        VncSecurityMode.VeNCrypt => VncSecurity.VeNCrypt,
        VncSecurityMode.AppleRemoteDesktop => VncSecurity.AppleRemoteDesktop,
        _ => VncSecurity.Auto
    };

    private static NestDeck.Protocols.Vnc.VncEncodingPreference MapEncoding(
        NestDeck.Core.Hosts.VncEncodingPreference encoding) =>
        encoding switch
        {
            NestDeck.Core.Hosts.VncEncodingPreference.Tight =>
                NestDeck.Protocols.Vnc.VncEncodingPreference.Tight,
            NestDeck.Core.Hosts.VncEncodingPreference.Zrle =>
                NestDeck.Protocols.Vnc.VncEncodingPreference.Zrle,
            NestDeck.Core.Hosts.VncEncodingPreference.Hextile =>
                NestDeck.Protocols.Vnc.VncEncodingPreference.Hextile,
            NestDeck.Core.Hosts.VncEncodingPreference.Raw =>
                NestDeck.Protocols.Vnc.VncEncodingPreference.Raw,
            _ => NestDeck.Protocols.Vnc.VncEncodingPreference.Auto
        };

    private static HostConnectionException MapConnectionFailure(Exception exception)
    {
        if (exception is HostConnectionException host)
        {
            return host;
        }

        if (exception is VncAuthenticationException authentication)
        {
            return new HostConnectionException(
                HostConnectionError.Authentication,
                authentication.Message,
                authentication);
        }

        if (exception is VncSecurityUnsupportedException security)
        {
            return new HostConnectionException(
                HostConnectionError.Authentication,
                security.Message,
                security);
        }

        if (exception is VncConnectionException connection)
        {
            var error = connection.Stage switch
            {
                VncConnectStage.Transport => HostConnectionError.Network,
                VncConnectStage.Authentication => HostConnectionError.Authentication,
                VncConnectStage.Tls => HostConnectionError.HostKeyVerificationUnavailable,
                _ => HostConnectionError.Protocol
            };
            return new HostConnectionException(error, connection.Message, connection);
        }

        if (exception is VncProtocolException or ArgumentException or InvalidOperationException)
        {
            return new HostConnectionException(
                HostConnectionError.Protocol,
                exception.Message,
                exception);
        }

        if (exception is TimeoutException)
        {
            return new HostConnectionException(
                HostConnectionError.Timeout,
                exception.Message,
                exception);
        }

        if (exception is IOException or System.Net.Sockets.SocketException)
        {
            return new HostConnectionException(
                HostConnectionError.Network,
                exception.Message,
                exception);
        }

        return new HostConnectionException(
            HostConnectionError.Protocol,
            exception.Message,
            exception);
    }
}
