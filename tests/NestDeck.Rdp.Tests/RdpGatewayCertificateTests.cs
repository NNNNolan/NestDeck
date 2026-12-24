using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.Rdp;
using NestDeck.Protocols.Rdp;
using NestDeck.Protocols.Rdp.Wire;

namespace NestDeck.Rdp.Tests;

[TestClass]
public sealed class RdpGatewayCertificateTests
{
    private const string GatewayHost = "localhost";

    [TestMethod]
    public async Task UntrustedGatewayTls_CapturesTheRealLeafCertificate()
    {
        using var certificate = CreateCertificate(GatewayHost);
        await using var server = new LoopbackTlsServer(certificate);
        var options = new RdpGatewayOptions
        {
            Host = GatewayHost,
            Port = server.Port
        };
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        Exception? actual = null;
        try
        {
            await RdpGatewayStream.ConnectAsync(
                options,
                "desktop.example.com",
                3389,
                "operator",
                "secret",
                "EXAMPLE",
                0,
                cancellation.Token);
        }
        catch (Exception exception)
        {
            actual = exception;
        }

        await server.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsInstanceOfType<RdpCertificateRejectedException>(
            actual,
            $"Server handshake={server.HandshakeCompleted}, " +
            $"read={server.ReadCount}, failure={server.Failure}");
        var error = (RdpCertificateRejectedException)actual;

        Assert.IsTrue(error.IsGateway);
        Assert.IsFalse(error.PinMismatch);
        StringAssert.Contains(
            Encoding.UTF8.GetString(error.Pem),
            "BEGIN CERTIFICATE");
        var evidence = RdpCertificateInspection.Inspect(
            error.Pem,
            GatewayHost);
        Assert.IsFalse(evidence.ChainTrusted);
        Assert.IsTrue(evidence.HostnameMatches);
        Assert.AreEqual(
            RdpCertificateInspection.FormatSha256Fingerprint(certificate),
            evidence.Fingerprint);
    }

    [TestMethod]
    public async Task DifferentGatewayPin_IsReportedAsAPinMismatch()
    {
        using var certificate = CreateCertificate(GatewayHost);
        await using var server = new LoopbackTlsServer(certificate);
        var options = new RdpGatewayOptions
        {
            Host = GatewayHost,
            Port = server.Port,
            CertificatePin = new byte[32]
        };
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var error = await Assert.ThrowsAsync<RdpCertificateRejectedException>(
            () => RdpGatewayStream.ConnectAsync(
                options,
                "desktop.example.com",
                3389,
                "operator",
                "secret",
                "EXAMPLE",
                0,
                cancellation.Token));

        Assert.IsTrue(error.IsGateway);
        Assert.IsTrue(error.PinMismatch);
        Assert.AreEqual(
            RdpCertificateInspection.FormatSha256Fingerprint(certificate),
            RdpCertificateInspection.Inspect(error.Pem, GatewayHost).Fingerprint);
        await server.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(0, server.ReadCount);
    }

    [TestMethod]
    public async Task MatchingGatewayPin_ReachesHttpUpgradeAndFailsForANonCertificateReason()
    {
        using var certificate = CreateCertificate(GatewayHost);
        await using var server = new LoopbackTlsServer(
            certificate,
            respondToHttpWithFailure: true);
        var options = new RdpGatewayOptions
        {
            Host = GatewayHost,
            Port = server.Port,
            CertificatePin = SHA256.HashData(certificate.RawData)
        };
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var error = await Assert.ThrowsAsync<IOException>(
            () => RdpGatewayStream.ConnectAsync(
                options,
                "desktop.example.com",
                3389,
                "operator",
                "secret",
                "EXAMPLE",
                0,
                cancellation.Token));

        Assert.IsNotInstanceOfType<RdpCertificateRejectedException>(error);
        StringAssert.Contains(error.Message, "RD Gateway connection failed");
        await server.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(server.HandshakeCompleted);
        Assert.IsTrue(server.ReadCount > 0);
    }

    private static X509Certificate2 CreateCertificate(string host)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest(
            $"CN={host}",
            key,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName(host);
        request.CertificateExtensions.Add(names.Build());
        var now = DateTimeOffset.UtcNow;
        using var ephemeral = request.CreateSelfSigned(
            now.AddDays(-1),
            now.AddDays(1));
        return X509CertificateLoader.LoadPkcs12(
            ephemeral.Export(X509ContentType.Pfx),
            password: null,
            X509KeyStorageFlags.UserKeySet |
            X509KeyStorageFlags.Exportable);
    }

    private sealed class LoopbackTlsServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly X509Certificate2 _certificate;
        private readonly bool _respondToHttpWithFailure;
        private readonly Task _completion;

        internal LoopbackTlsServer(
            X509Certificate2 certificate,
            bool respondToHttpWithFailure = false)
        {
            _certificate = certificate;
            _respondToHttpWithFailure = respondToHttpWithFailure;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _completion = AcceptAsync();
        }

        internal int Port { get; }

        internal Task Completion => _completion;

        internal bool HandshakeCompleted { get; private set; }

        internal int ReadCount { get; private set; }

        internal Exception? Failure { get; private set; }

        private async Task AcceptAsync()
        {
            try
            {
                using var client = await _listener.AcceptTcpClientAsync();
                await using var ssl = new SslStream(
                    client.GetStream(),
                    leaveInnerStreamOpen: false);
                try
                {
                    await ssl.AuthenticateAsServerAsync(
                        new SslServerAuthenticationOptions
                        {
                            ServerCertificate = _certificate,
                            ClientCertificateRequired = false,
                            EnabledSslProtocols =
                                SslProtocols.Tls12 | SslProtocols.Tls13,
                            CertificateRevocationCheckMode =
                                X509RevocationMode.NoCheck
                        });
                }
                catch (Exception exception) when (
                    exception is AuthenticationException or IOException)
                {
                    Failure = exception;
                    return;
                }

                HandshakeCompleted = true;
                var request = new byte[4096];
                ReadCount = await ssl.ReadAsync(request);
                if (!_respondToHttpWithFailure)
                {
                    return;
                }

                var response = Encoding.ASCII.GetBytes(
                    "HTTP/1.1 503 Service Unavailable\r\n" +
                    "Content-Length: 0\r\n" +
                    "Connection: close\r\n\r\n");
                await ssl.WriteAsync(response);
                await ssl.FlushAsync();
            }
            catch (ObjectDisposedException exception)
            {
                Failure = exception;
            }
            catch (SocketException exception)
            {
                Failure = exception;
            }
            catch (AuthenticationException exception)
            {
                Failure = exception;
            }
            catch (IOException exception)
            {
                Failure = exception;
            }
        }

        public async ValueTask DisposeAsync()
        {
            _listener.Stop();
            await _completion.ConfigureAwait(false);
        }
    }
}
