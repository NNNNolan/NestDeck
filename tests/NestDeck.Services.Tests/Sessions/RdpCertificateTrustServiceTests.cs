using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using NestDeck.Core.Connections;
using NestDeck.Data.Connections;
using NestDeck.Rdp;
using NestDeck.Services.Sessions;

namespace NestDeck.Services.Tests.Sessions;

[TestClass]
public sealed class RdpCertificateTrustServiceTests
{
    [TestMethod]
    public async Task RememberedCertificateSurvivesRestartAndChangedCertificateRequiresApproval()
    {
        var path = Path.Combine(
            Path.GetTempPath(),
            "NestDeck.Services.Tests",
            Guid.NewGuid().ToString("N"),
            "trust.db");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var original = CreateCertificate();
        using var replacement = CreateCertificate();
        try
        {
            using (var store = new SqliteRdpCertificateTrustStore(path))
            {
                var trust = new RdpCertificateTrustService(store);
                Assert.AreEqual(
                    RdpCertificateDecision.AcceptOnce,
                    await Present(
                        trust,
                        original,
                        (_, _) => Task.FromResult(
                            RdpCertificateDecision.AcceptAndRemember)));
            }

            using (var store = new SqliteRdpCertificateTrustStore(path))
            {
                var trust = new RdpCertificateTrustService(store);
                Assert.AreEqual(
                    RdpCertificateDecision.AcceptOnce,
                    await Present(
                        trust,
                        original,
                        (_, _) => throw new AssertFailedException(
                            "A remembered certificate must not prompt again.")));

                Assert.AreEqual(
                    RdpCertificateDecision.Reject,
                    await Present(trust, replacement, (request, _) =>
                    {
                        Assert.AreEqual(
                            RdpCertificateKind.Changed,
                            request.SourceKind);
                        Assert.IsTrue(
                            request.Flags.HasFlag(RdpCertificateFlags.Changed));
                        Assert.AreEqual(
                            Fingerprint(original),
                            request.PreviousFingerprint);
                        Assert.AreEqual(
                            Fingerprint(replacement),
                            request.Evidence.Fingerprint);
                        return Task.FromResult(RdpCertificateDecision.Reject);
                    }));

                Assert.AreEqual(
                    RdpCertificateDecision.AcceptOnce,
                    await Present(
                        trust,
                        replacement,
                        (_, _) => Task.FromResult(
                            RdpCertificateDecision.AcceptAndRemember)));
                Assert.AreEqual(
                    RdpCertificateDecision.AcceptOnce,
                    await Present(
                        trust,
                        replacement,
                        (_, _) => throw new AssertFailedException(
                            "The replacement certificate must be remembered.")));
                Assert.AreEqual(
                    Fingerprint(replacement),
                    await store.FindFingerprintAsync(
                        NetworkEndpoint.Create(
                            "desktop.example.test",
                            3389),
                        RdpCertificateTarget.Desktop,
                        CancellationToken.None));
            }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
        }
    }

    [TestMethod]
    public async Task CancelledConnectionTokenCannotUseRememberedCertificate()
    {
        var store = new MemoryTrustStore();
        var trust = new RdpCertificateTrustService(store);
        using var certificate = CreateCertificate();
        var request = CreateRequest(certificate);
        Assert.AreEqual(
            RdpCertificateDecision.AcceptOnce,
            await trust.VerifyAsync(
                request,
                (_, _) => Task.FromResult(
                    RdpCertificateDecision.AcceptAndRemember),
                CancellationToken.None));
        using var cancellation = new CancellationTokenSource();
        var verify = trust.CreateVerifier(
            (_, _) => throw new AssertFailedException(
                "A remembered certificate must not prompt."),
            cancellation.Token);
        cancellation.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => verify(request, CancellationToken.None));
        Assert.AreEqual(1, store.Writes);
    }

    [TestMethod]
    public async Task AcceptOnceDoesNotCreatePersistentTrust()
    {
        var store = new MemoryTrustStore();
        var trust = new RdpCertificateTrustService(store);
        using var certificate = CreateCertificate();
        var prompts = 0;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            Assert.AreEqual(
                RdpCertificateDecision.AcceptOnce,
                await Present(trust, certificate, (_, _) =>
                {
                    prompts++;
                    return Task.FromResult(RdpCertificateDecision.AcceptOnce);
                }));
        }

        Assert.AreEqual(2, prompts);
        Assert.AreEqual(0, store.Writes);
        Assert.IsTrue(store.IsEmpty);
    }

    [TestMethod]
    [DataRow("read")]
    [DataRow("write")]
    [DataRow("conflict")]
    public async Task TrustStoreFailurePreventsCertificateAcceptance(string failure)
    {
        var store = new MemoryTrustStore { Failure = failure };
        var trust = new RdpCertificateTrustService(store);
        using var certificate = CreateCertificate();

        var error = await Assert.ThrowsAsync<HostConnectionException>(
            () => Present(
                trust,
                certificate,
                (_, _) => Task.FromResult(
                    RdpCertificateDecision.AcceptAndRemember)));

        Assert.AreEqual(
            HostConnectionError.HostKeyVerificationUnavailable,
            error.Error);
        Assert.IsTrue(store.IsEmpty);
    }

    [TestMethod]
    public async Task CancellationDuringApprovalDoesNotRememberLateDecision()
    {
        var store = new MemoryTrustStore();
        var trust = new RdpCertificateTrustService(store);
        using var certificate = CreateCertificate();
        using var cancellation = new CancellationTokenSource();
        var entered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<RdpCertificateDecision>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        var verification = trust.VerifyAsync(
            CreateRequest(certificate),
            (_, _) =>
            {
                entered.SetResult();
                return release.Task;
            },
            cancellation.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();
        release.SetResult(RdpCertificateDecision.AcceptAndRemember);

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => verification.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.AreEqual(0, store.Writes);
        Assert.IsTrue(store.IsEmpty);
    }

    [TestMethod]
    public async Task AcceptAndRememberPersistsBeforeReturningAcceptOnce()
    {
        var store = new MemoryTrustStore();
        var trust = new RdpCertificateTrustService(store);
        using var certificate = CreateCertificate();

        Assert.AreEqual(
            RdpCertificateDecision.AcceptOnce,
            await Present(
                trust,
                certificate,
                (_, _) => Task.FromResult(
                    RdpCertificateDecision.AcceptAndRemember)));

        Assert.AreEqual(1, store.Writes);
        Assert.AreEqual(
            Fingerprint(certificate),
            store.GetFingerprint(
                NetworkEndpoint.Create("desktop.example.test", 3389),
                RdpCertificateTarget.Desktop));
    }

    [TestMethod]
    public async Task DesktopAndGatewayTrustRecordsAreIndependent()
    {
        var store = new MemoryTrustStore();
        var trust = new RdpCertificateTrustService(store);
        using var certificate = CreateCertificate();
        await Present(
            trust,
            certificate,
            (_, _) => Task.FromResult(
                RdpCertificateDecision.AcceptAndRemember),
            RdpCertificatePurpose.Desktop,
            "desktop.example.test",
            3389);
        var prompted = 0;

        Assert.AreEqual(
            RdpCertificateDecision.Reject,
            await Present(
                trust,
                certificate,
                (request, _) =>
                {
                    prompted++;
                    Assert.AreEqual(
                        RdpCertificatePurpose.Gateway,
                        request.Purpose);
                    return Task.FromResult(RdpCertificateDecision.Reject);
                },
                RdpCertificatePurpose.Gateway,
                "gateway.example.test",
                443));

        Assert.AreEqual(1, prompted);
        Assert.AreEqual(
            Fingerprint(certificate),
            store.GetFingerprint(
                NetworkEndpoint.Create("desktop.example.test", 3389),
                RdpCertificateTarget.Desktop));
        Assert.IsNull(store.GetFingerprint(
            NetworkEndpoint.Create("gateway.example.test", 443),
            RdpCertificateTarget.Gateway));
    }

    private static async Task<RdpCertificateDecision> Present(
        RdpCertificateTrustService trust,
        X509Certificate2 certificate,
        RdpCertificateVerifier approve,
        RdpCertificatePurpose purpose = RdpCertificatePurpose.Desktop,
        string host = "desktop.example.test",
        int port = 3389)
    {
        return await trust.VerifyAsync(
            CreateRequest(certificate, purpose, host, port),
            approve,
            CancellationToken.None);
    }

    private static RdpCertificateRequest CreateRequest(
        X509Certificate2 certificate,
        RdpCertificatePurpose purpose = RdpCertificatePurpose.Desktop,
        string host = "desktop.example.test",
        int port = 3389)
    {
        var pem = Encoding.UTF8.GetBytes(certificate.ExportCertificatePem());
        return new RdpCertificateRequest(
            RdpCertificateKind.Unknown,
            RdpCertificateFlags.Pem,
            purpose,
            host,
            port,
            RdpCertificateInspection.Inspect(pem, host));
    }

    private static X509Certificate2 CreateCertificate()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest(
            "CN=desktop.example.test",
            key,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        var now = DateTimeOffset.UtcNow;
        return request.CreateSelfSigned(now.AddDays(-1), now.AddDays(1));
    }

    private static string Fingerprint(X509Certificate2 certificate) =>
        RdpCertificateTrustRules.NormalizeFingerprint(
            Convert.ToHexString(SHA256.HashData(certificate.RawData)));

    private sealed class MemoryTrustStore : IRdpCertificateTrustStore
    {
        private readonly Dictionary<
            (string Host, int Port, RdpCertificateTarget Target),
            string> _fingerprints = [];

        public string? Failure { get; init; }

        public int Writes { get; private set; }

        public bool IsEmpty => _fingerprints.Count == 0;

        public string? GetFingerprint(
            NetworkEndpoint endpoint,
            RdpCertificateTarget target) =>
            _fingerprints.GetValueOrDefault(Key(endpoint, target));

        public ValueTask<string?> FindFingerprintAsync(
            NetworkEndpoint endpoint,
            RdpCertificateTarget target,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Failure == "read")
            {
                throw new IOException("read failed");
            }

            return ValueTask.FromResult(
                _fingerprints.GetValueOrDefault(Key(endpoint, target)));
        }

        public ValueTask<bool> TryRememberAsync(
            NetworkEndpoint endpoint,
            RdpCertificateTarget target,
            string? expectedFingerprint,
            string fingerprint,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Writes++;
            if (Failure == "write")
            {
                throw new IOException("write failed");
            }

            var key = Key(endpoint, target);
            if (Failure == "conflict" ||
                _fingerprints.GetValueOrDefault(key) != expectedFingerprint)
            {
                return ValueTask.FromResult(false);
            }

            _fingerprints[key] = fingerprint;
            return ValueTask.FromResult(true);
        }

        private static (
            string Host,
            int Port,
            RdpCertificateTarget Target) Key(
                NetworkEndpoint endpoint,
                RdpCertificateTarget target) =>
            (endpoint.Host, endpoint.Port, target);
    }
}
