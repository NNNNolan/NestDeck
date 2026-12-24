using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.Rdp;
using NestDeck.Rdp.Tests.Fakes;
using NestDeck.Protocols.Rdp;

namespace NestDeck.Rdp.Tests;

[TestClass]
public sealed class RdpCertificateInspectionTests
{
    private const string DesktopHost = "desktop.example.com";
    private const string GatewayHost = "gateway.example.com";

    [TestMethod]
    public async Task UntrustedTarget_AcceptOnceRetriesWithTheLeafPin()
    {
        var material = CreateCertificate(DesktopHost);
        var factory = new FakeRdpManagedSessionFactory();
        factory.ConnectHandler = (options, attempt, _) =>
        {
            if (attempt == 1)
            {
                Assert.IsNull(options.CertificatePin);
                return Task.FromException<RdpManagedConnection>(
                    new RdpCertificateRejectedException(
                        material.Pem,
                        new AuthenticationException("untrusted")));
            }

            Assert.IsNotNull(options.CertificatePin);
            CollectionAssert.AreEqual(material.Pin, options.CertificatePin);
            return Task.FromResult(factory.CreateConnection());
        };
        await using var fixture = RdpTestFixtures.CreateSession(factory: factory);
        RdpCertificateRequest? captured = null;
        fixture.Session.CertificateVerifier = (request, _) =>
        {
            captured = request;
            return Task.FromResult(RdpCertificateDecision.AcceptOnce);
        };

        await fixture.StartAndWaitConnectedAsync();

        Assert.AreEqual(2, factory.Attempts.Count);
        Assert.IsNotNull(captured);
        Assert.AreEqual(RdpCertificateKind.Unknown, captured.SourceKind);
        Assert.AreEqual(RdpCertificateFlags.Pem, captured.Flags);
        Assert.AreEqual(RdpCertificatePurpose.Desktop, captured.Purpose);
        Assert.AreEqual(DesktopHost, captured.Host);
        Assert.AreEqual(3389, captured.Port);
        Assert.IsFalse(captured.Evidence.ChainTrusted);
        Assert.IsTrue(captured.Evidence.HostnameMatches);
        Assert.AreEqual(material.DisplayFingerprint, captured.Evidence.Fingerprint);
    }

    [TestMethod]
    public void ResolveSupportedProtocolsDropsTls13OnIosOnly()
    {
        var ios = NestDeck.Protocols.Rdp.Security.RdpTls.ResolveSupportedProtocols(
            SslProtocols.Tls12 | SslProtocols.Tls13,
            isIosOverride: true);
        var iosTls13Only = NestDeck.Protocols.Rdp.Security.RdpTls.ResolveSupportedProtocols(
            SslProtocols.Tls13,
            isIosOverride: true);
        var android = NestDeck.Protocols.Rdp.Security.RdpTls.ResolveSupportedProtocols(
            SslProtocols.Tls12 | SslProtocols.Tls13,
            isIosOverride: false);

        Assert.AreEqual(SslProtocols.Tls12, ios);
        Assert.AreEqual(SslProtocols.Tls12, iosTls13Only);
        Assert.AreEqual(SslProtocols.Tls12 | SslProtocols.Tls13, android);
    }

    [TestMethod]
    public async Task RejectedCertificate_CompletesFailedWithoutRetry()
    {
        var material = CreateCertificate(DesktopHost);
        var factory = new FakeRdpManagedSessionFactory
        {
            ConnectHandler = (_, _, _) =>
                Task.FromException<RdpManagedConnection>(
                    new RdpCertificateRejectedException(
                        material.Pem,
                        new AuthenticationException("untrusted")))
        };
        await using var fixture = RdpTestFixtures.CreateSession(factory: factory);
        var decisions = new List<RdpCertificateDecision>();
        fixture.Session.CertificateDecisionMade += decisions.Add;
        var verifierCalls = 0;
        fixture.Session.CertificateVerifier = (_, _) =>
        {
            verifierCalls++;
            return Task.FromResult(RdpCertificateDecision.Reject);
        };

        fixture.Session.Start();

        var terminal = await fixture.Session.Completion.WaitAsync(
            TimeSpan.FromSeconds(5));
        Assert.AreEqual(RdpSessionState.Failed, terminal.State);
        Assert.AreEqual(1, verifierCalls);
        Assert.AreEqual(1, factory.Attempts.Count);
        CollectionAssert.AreEqual(
            new[] { RdpCertificateDecision.Reject },
            decisions);
    }

    [TestMethod]
    public async Task GatewayAndTarget_AreApprovedIndependently()
    {
        var target = CreateCertificate(DesktopHost);
        var gateway = CreateCertificate(GatewayHost);
        var plan = new RdpConnectionPlan(
            DesktopHost,
            3389,
            "operator",
            gateway: new RdpGateway(GatewayHost, 443, "gateway-user"));
        var factory = new FakeRdpManagedSessionFactory();
        factory.ConnectHandler = (options, attempt, _) =>
        {
            switch (attempt)
            {
                case 1:
                    return Task.FromException<RdpManagedConnection>(
                        new RdpCertificateRejectedException(
                            target.Pem,
                            new AuthenticationException("target")));
                case 2:
                    CollectionAssert.AreEqual(
                        target.Pin,
                        options.CertificatePin);
                    Assert.IsNull(options.Gateway!.CertificatePin);
                    return Task.FromException<RdpManagedConnection>(
                        new RdpCertificateRejectedException(
                            gateway.Pem,
                            new AuthenticationException("gateway"))
                        {
                            IsGateway = true
                        });
                default:
                    CollectionAssert.AreEqual(
                        target.Pin,
                        options.CertificatePin);
                    CollectionAssert.AreEqual(
                        gateway.Pin,
                        options.Gateway!.CertificatePin);
                    return Task.FromResult(factory.CreateConnection());
            }
        };
        await using var fixture = RdpTestFixtures.CreateSession(
            plan,
            gatewaySecret: "gateway-secret",
            factory: factory);
        var requests = new List<RdpCertificateRequest>();
        fixture.Session.CertificateVerifier = (request, _) =>
        {
            requests.Add(request);
            return Task.FromResult(RdpCertificateDecision.AcceptOnce);
        };

        await fixture.StartAndWaitConnectedAsync();

        Assert.AreEqual(3, factory.Attempts.Count);
        Assert.AreEqual(2, requests.Count);
        Assert.AreEqual(RdpCertificatePurpose.Desktop, requests[0].Purpose);
        Assert.AreEqual(DesktopHost, requests[0].Host);
        Assert.IsFalse(requests[0].Flags.HasFlag(RdpCertificateFlags.Gateway));
        Assert.AreEqual(RdpCertificatePurpose.Gateway, requests[1].Purpose);
        Assert.AreEqual(GatewayHost, requests[1].Host);
        Assert.AreEqual(443, requests[1].Port);
        Assert.IsTrue(requests[1].Flags.HasFlag(RdpCertificateFlags.Gateway));
        Assert.IsTrue(requests[1].Flags.HasFlag(RdpCertificateFlags.Http));
    }

    [TestMethod]
    public async Task ChangedPin_IsExplicitAndCannotBeAcceptedImplicitly()
    {
        var material = CreateCertificate(DesktopHost);
        var factory = new FakeRdpManagedSessionFactory();
        factory.ConnectHandler = (options, attempt, _) =>
        {
            if (attempt == 1)
            {
                return Task.FromException<RdpManagedConnection>(
                    new RdpCertificateRejectedException(
                        material.Pem,
                        new AuthenticationException("changed"),
                        pinMismatch: true));
            }

            CollectionAssert.AreEqual(material.Pin, options.CertificatePin);
            return Task.FromException<RdpManagedConnection>(
                new RdpCertificateRejectedException(
                    material.Pem,
                    new AuthenticationException("changed"),
                    pinMismatch: true));
        };
        await using var fixture = RdpTestFixtures.CreateSession(factory: factory);
        var requests = new List<RdpCertificateRequest>();
        fixture.Session.CertificateVerifier = (request, _) =>
        {
            requests.Add(request);
            return Task.FromResult(RdpCertificateDecision.AcceptOnce);
        };

        fixture.Session.Start();

        var terminal = await fixture.Session.Completion.WaitAsync(
            TimeSpan.FromSeconds(5));
        Assert.AreEqual(RdpSessionState.Failed, terminal.State);
        Assert.AreEqual(2, factory.Attempts.Count);
        Assert.AreEqual(1, requests.Count);
        Assert.AreEqual(RdpCertificateKind.Changed, requests[0].SourceKind);
        Assert.IsTrue(requests[0].Flags.HasFlag(RdpCertificateFlags.Changed));
        Assert.IsTrue(requests[0].Flags.HasFlag(RdpCertificateFlags.Mismatch));
        Assert.AreEqual(
            material.DisplayFingerprint,
            requests[0].Evidence.Fingerprint);
        Assert.IsInstanceOfType<RdpBridgeException>(terminal.Failure);
        Assert.IsInstanceOfType<RdpCertificateRejectedException>(
            terminal.Failure!.InnerException);
    }

    [TestMethod]
    public async Task MissingVerifier_FailsInsteadOfAcceptingByDefault()
    {
        var material = CreateCertificate(DesktopHost);
        var factory = new FakeRdpManagedSessionFactory
        {
            ConnectHandler = (_, _, _) =>
                Task.FromException<RdpManagedConnection>(
                    new RdpCertificateRejectedException(
                        material.Pem,
                        new AuthenticationException("untrusted")))
        };
        await using var fixture = RdpTestFixtures.CreateSession(factory: factory);

        fixture.Session.Start();

        var terminal = await fixture.Session.Completion.WaitAsync(
            TimeSpan.FromSeconds(5));
        Assert.AreEqual(RdpSessionState.Failed, terminal.State);
        Assert.IsInstanceOfType<RdpBridgeException>(terminal.Failure);
        Assert.AreEqual(1, factory.Attempts.Count);
    }

    [TestMethod]
    public async Task InvalidPem_FailsBeforeInvokingTheVerifier()
    {
        var factory = new FakeRdpManagedSessionFactory
        {
            ConnectHandler = (_, _, _) =>
                Task.FromException<RdpManagedConnection>(
                    new RdpCertificateRejectedException(
                        "not a certificate"u8.ToArray(),
                        new AuthenticationException("untrusted")))
        };
        await using var fixture = RdpTestFixtures.CreateSession(factory: factory);
        var verifierCalls = 0;
        fixture.Session.CertificateVerifier = (_, _) =>
        {
            verifierCalls++;
            return Task.FromResult(RdpCertificateDecision.AcceptOnce);
        };

        fixture.Session.Start();

        var terminal = await fixture.Session.Completion.WaitAsync(
            TimeSpan.FromSeconds(5));
        Assert.AreEqual(RdpSessionState.Failed, terminal.State);
        Assert.AreEqual(0, verifierCalls);
        Assert.AreEqual(1, factory.Attempts.Count);
        Assert.IsInstanceOfType<RdpBridgeException>(terminal.Failure);
    }

    [TestMethod]
    public async Task CertificateVerificationTimeout_FailsWithoutRetry()
    {
        var material = CreateCertificate(DesktopHost);
        var factory = new FakeRdpManagedSessionFactory
        {
            ConnectHandler = (_, _, _) =>
                Task.FromException<RdpManagedConnection>(
                    new RdpCertificateRejectedException(
                        material.Pem,
                        new AuthenticationException("untrusted")))
        };
        await using var fixture = RdpTestFixtures.CreateSession(
            factory: factory,
            certificateVerificationTimeout: TimeSpan.FromMilliseconds(50));
        fixture.Session.CertificateVerifier = async (_, cancellationToken) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return RdpCertificateDecision.AcceptOnce;
        };

        fixture.Session.Start();

        var terminal = await fixture.Session.Completion.WaitAsync(
            TimeSpan.FromSeconds(5));
        Assert.AreEqual(RdpSessionState.Failed, terminal.State);
        Assert.AreEqual(1, factory.Attempts.Count);
        Assert.IsInstanceOfType<RdpBridgeException>(terminal.Failure);
    }

    [TestMethod]
    public async Task VerifierSetter_RejectsChangesAfterStartAndDispose()
    {
        var fixture = RdpTestFixtures.CreateSession();
        fixture.Session.Start();
        Assert.Throws<InvalidOperationException>(
            () => fixture.Session.CertificateVerifier = null);
        await fixture.Session.DisposeAsync();
        Assert.Throws<ObjectDisposedException>(
            () => fixture.Session.CertificateVerifier = null);
    }

    [TestMethod]
    public void CertificateContracts_DoNotExposePemOrRequestId()
    {
        var properties = typeof(RdpCertificateRequest)
            .GetProperties()
            .Select(property => property.Name)
            .ToArray();
        CollectionAssert.DoesNotContain(properties, "Pem");
        CollectionAssert.DoesNotContain(properties, "RequestId");
        CollectionAssert.DoesNotContain(properties, "RawPem");
        Assert.AreEqual(0, (int)RdpCertificateDecision.Reject);
        Assert.AreEqual(2, (int)RdpCertificateDecision.AcceptOnce);
        Assert.AreEqual(3, (int)RdpCertificateDecision.AcceptAndRemember);
    }

    [TestMethod]
    public void UntrustedEvidenceText_IsBoundedAndControlSafe()
    {
        var value = "A\r\nB\u202EC" + new string('x', 2000);

        var normalized = RdpCertificateInspection.NormalizeUntrustedText(value);

        Assert.IsTrue(normalized.Length <=
            RdpCertificateInspection.MaxDisplayCharacters);
        Assert.IsFalse(normalized.Any(char.IsControl));
        Assert.IsFalse(normalized.Contains('\u202E'));
        StringAssert.StartsWith(normalized, "A  B C");
    }

    private static CertificateMaterial CreateCertificate(string host)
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
        var certificate = request.CreateSelfSigned(
            now.AddDays(-1),
            now.AddDays(1));
        var hash = SHA256.HashData(certificate.RawData);
        var display = Convert.ToHexString(hash)
            .Chunk(2)
            .Select(pair => new string(pair))
            .Aggregate((left, right) => $"{left}:{right}");
        return new CertificateMaterial(
            certificate,
            Encoding.UTF8.GetBytes(certificate.ExportCertificatePem()),
            hash,
            display);
    }

    private sealed record CertificateMaterial(
        X509Certificate2 Certificate,
        byte[] Pem,
        byte[] Pin,
        string DisplayFingerprint) : IDisposable
    {
        public void Dispose() => Certificate.Dispose();
    }
}
