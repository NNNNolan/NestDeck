using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Remote.Core.Connections;
using Remote.Core.Security;
using Remote.Data.Connections;
using Remote.Rdp;
using Remote.Rdp.Native;
using Remote.Services.Sessions;
using Remote.Services.Tests.Fakes;

namespace Remote.Services.Tests.Sessions;

[TestClass]
public sealed class RdpCertificateTrustServiceTests
{
    [TestMethod]
    public async Task RememberedCertificateSurvivesRestartAndChangedCertificateRequiresApproval()
    {
        var path = Path.Combine(Path.GetTempPath(), "Remote.Services.Tests", Guid.NewGuid().ToString("N"), "trust.db");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var original = CreateCertificate();
        using var replacement = CreateCertificate();
        try
        {
            using (var store = new SqliteRdpCertificateTrustStore(path))
            {
                var trust = new RdpCertificateTrustService(store);
                Assert.AreEqual(RdpNativeCertificateDecision.AcceptOnce, await Present(trust, original,
                    (_, _) => Task.FromResult(RdpCertificateDecision.AcceptAndRemember)));
            }

            using (var store = new SqliteRdpCertificateTrustStore(path))
            {
                var trust = new RdpCertificateTrustService(store);
                Assert.AreEqual(RdpNativeCertificateDecision.AcceptOnce, await Present(trust, original,
                    (_, _) => throw new AssertFailedException("A remembered certificate must not prompt again.")));

                Assert.AreEqual(RdpNativeCertificateDecision.Deny, await Present(trust, replacement, (request, _) =>
                {
                    Assert.AreEqual(RdpCertificateKind.Changed, request.SourceKind);
                    Assert.IsTrue(request.Flags.HasFlag(RdpCertificateFlags.Changed));
                    Assert.AreEqual(Fingerprint(original), request.PreviousFingerprint);
                    Assert.AreEqual(Fingerprint(replacement), request.Evidence.Fingerprint);
                    return Task.FromResult(RdpCertificateDecision.Reject);
                }));

                Assert.AreEqual(RdpNativeCertificateDecision.AcceptOnce, await Present(trust, replacement,
                    (_, _) => Task.FromResult(RdpCertificateDecision.AcceptAndRemember)));
                Assert.AreEqual(RdpNativeCertificateDecision.AcceptOnce, await Present(trust, replacement,
                    (_, _) => throw new AssertFailedException("The replacement certificate must be remembered.")));
                Assert.AreEqual(Fingerprint(replacement), await store.FindFingerprintAsync(
                    NetworkEndpoint.Create("desktop.example.test", 3389), RdpCertificateTarget.Desktop, CancellationToken.None));
            }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
        }
    }

    [TestMethod]
    public async Task CancelledConnectionCannotUseRememberedCertificateWithAnActiveNativeToken()
    {
        var store = new MemoryTrustStore();
        var trust = new RdpCertificateTrustService(store);
        using var certificate = CreateCertificate();
        var request = new RdpCertificateRequest(RdpCertificateKind.Unknown, RdpCertificateFlags.Pem,
            RdpCertificatePurpose.Desktop, "desktop.example.test", 3389,
            RdpCertificateInspection.Inspect(Encoding.UTF8.GetBytes(certificate.ExportCertificatePem()), "desktop.example.test"));
        Assert.AreEqual(RdpCertificateDecision.AcceptOnce, await trust.VerifyAsync(request,
            (_, _) => Task.FromResult(RdpCertificateDecision.AcceptAndRemember), CancellationToken.None));
        using var cancellation = new CancellationTokenSource();
        var verify = trust.CreateVerifier((_, _) => throw new AssertFailedException("A remembered certificate must not prompt."),
            cancellation.Token);
        cancellation.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(() => verify(request, CancellationToken.None));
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
            Assert.AreEqual(RdpNativeCertificateDecision.AcceptOnce, await Present(trust, certificate, (_, _) =>
            {
                prompts++;
                return Task.FromResult(RdpCertificateDecision.AcceptOnce);
            }));
        }

        Assert.AreEqual(2, prompts);
        Assert.AreEqual(0, store.Writes);
        Assert.IsNull(store.Fingerprint);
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
        var faults = new List<RdpSessionFault>();

        Assert.AreEqual(RdpNativeCertificateDecision.Deny, await Present(trust, certificate,
            (_, _) => Task.FromResult(RdpCertificateDecision.AcceptAndRemember), faults));

        Assert.IsNull(store.Fingerprint);
        var error = faults.Single().Exception;
        Assert.IsInstanceOfType<RdpBridgeException>(error);
        Assert.IsInstanceOfType<HostConnectionException>(error.InnerException);
        Assert.AreEqual(HostConnectionError.HostKeyVerificationUnavailable,
            ((HostConnectionException)error.InnerException!).Error);
    }

    [TestMethod]
    public async Task CancellationDuringApprovalDoesNotRememberLateDecision()
    {
        var store = new MemoryTrustStore();
        var trust = new RdpCertificateTrustService(store);
        using var certificate = CreateCertificate();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<RdpCertificateDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
        var verificationCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bridge = new FakeRdpNativeBridge();
        using var module = RdpNativeModule.Prepare(null, _ => bridge);
        using var credential = SecretMaterial.FromString("fixture-password");
        await using var session = module.CreateSession(new RdpConnectionPlan("desktop.example.test", 3389, "alice"), credential);
        session.CertificateVerifier = async (request, token) =>
        {
            try
            {
                return await trust.VerifyAsync(request, (_, _) =>
                {
                    entered.SetResult();
                    return release.Task;
                }, token);
            }
            finally
            {
                verificationCompleted.SetResult();
            }
        };
        session.Start();
        var callback = Task.Run(() => bridge.Session!.Callbacks.Certificate(NativeRequest(certificate)));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        session.Cancel(RdpCancelReason.User);
        release.SetResult(RdpCertificateDecision.AcceptAndRemember);

        Assert.AreEqual(RdpNativeCertificateDecision.Deny, await callback.WaitAsync(TimeSpan.FromSeconds(5)));
        await verificationCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(0, store.Writes);
        Assert.IsNull(store.Fingerprint);
    }

    [TestMethod]
    public async Task RawRememberDecisionCannotBypassApplicationPersistence()
    {
        using var certificate = CreateCertificate();
        var bridge = new FakeRdpNativeBridge();
        using var module = RdpNativeModule.Prepare(null, _ => bridge);
        using var credential = SecretMaterial.FromString("fixture-password");
        await using var session = module.CreateSession(new RdpConnectionPlan("desktop.example.test", 3389, "alice"), credential);
        session.CertificateVerifier = (_, _) => Task.FromResult(RdpCertificateDecision.AcceptAndRemember);
        session.Start();

        Assert.AreEqual(RdpNativeCertificateDecision.Deny, bridge.Session!.Callbacks.Certificate(NativeRequest(certificate)));
    }

    private static async Task<RdpNativeCertificateDecision> Present(
        RdpCertificateTrustService trust,
        X509Certificate2 certificate,
        RdpCertificateVerifier approve,
        List<RdpSessionFault>? faults = null)
    {
        var bridge = new FakeRdpNativeBridge();
        using var module = RdpNativeModule.Prepare(null, _ => bridge);
        using var credential = SecretMaterial.FromString("fixture-password");
        await using var session = module.CreateSession(new RdpConnectionPlan("desktop.example.test", 3389, "alice"), credential);
        session.CertificateVerifier = (request, token) => trust.VerifyAsync(request, approve, token);
        session.Faulted += fault => faults?.Add(fault);
        session.Start();
        return await Task.Run(() => bridge.Session!.Callbacks.Certificate(NativeRequest(certificate)));
    }

    private static X509Certificate2 CreateCertificate()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=desktop.example.test", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var now = DateTimeOffset.UtcNow;
        return request.CreateSelfSigned(now.AddDays(-1), now.AddDays(1));
    }

    private static string Fingerprint(X509Certificate2 certificate) =>
        RdpCertificateTrustRules.NormalizeFingerprint(Convert.ToHexString(SHA256.HashData(certificate.RawData)));

    private static RdpNativeCertificateRequest NativeRequest(X509Certificate2 certificate) =>
        new(1, 0x80, 3389, 42, "desktop.example.test", Encoding.UTF8.GetBytes(certificate.ExportCertificatePem()));

    private sealed class MemoryTrustStore : IRdpCertificateTrustStore
    {
        public string? Fingerprint { get; private set; }
        public string? Failure { get; init; }
        public int Writes { get; private set; }

        public ValueTask<string?> FindFingerprintAsync(NetworkEndpoint endpoint, RdpCertificateTarget target, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Failure == "read") throw new IOException("read failed");
            return ValueTask.FromResult(Fingerprint);
        }

        public ValueTask<bool> TryRememberAsync(NetworkEndpoint endpoint, RdpCertificateTarget target, string? expectedFingerprint,
            string fingerprint, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Writes++;
            if (Failure == "write") throw new IOException("write failed");
            if (Failure == "conflict" || Fingerprint != expectedFingerprint) return ValueTask.FromResult(false);
            Fingerprint = fingerprint;
            return ValueTask.FromResult(true);
        }
    }
}
