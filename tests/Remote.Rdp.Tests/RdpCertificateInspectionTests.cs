using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Remote.Rdp;
using Remote.Rdp.Native;
using Remote.Rdp.Tests.Fakes;

namespace Remote.Rdp.Tests;

[TestClass]
public sealed class RdpCertificateInspectionTests
{
    private const string DesktopHost = "desktop.example.com";
    private const string GatewayHost = "gateway.example.com";

    [TestMethod]
    public async Task DefaultVerifier_RejectsWithoutParsingPem()
    {
        var fixture = CreateSession();
        var faults = new List<RdpSessionFault>();
        fixture.Session.Faulted += faults.Add;
        try
        {
            fixture.Session.Start();

            var decision = fixture.Native.EmitCertificate("not a certificate"u8.ToArray());

            Assert.AreEqual(RdpNativeCertificateDecision.Deny, decision);
            Assert.IsFalse(fixture.Session.Completion.IsCompleted);
            Assert.AreEqual(0, faults.Count);
        }
        finally
        {
            await fixture.Session.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task CertificateFacts_AreLocalAndExplicitAcceptOnceIsPreserved()
    {
        var material = CreateCertificate(includeIssuerPem: true);
        var fixture = CreateSession();
        RdpCertificateRequest? captured = null;
        fixture.Session.CertificateVerifier = (request, _) =>
        {
            captured = request;
            return Task.FromResult(RdpCertificateDecision.AcceptOnce);
        };
        try
        {
            fixture.Session.Start();

            var decision = fixture.Native.EmitCertificate(material.Pem, flags: 0x80);

            Assert.AreEqual(RdpNativeCertificateDecision.AcceptOnce, decision);
            Assert.IsNotNull(captured);
            Assert.AreEqual(RdpCertificateKind.Unknown, captured.SourceKind);
            Assert.AreEqual(RdpCertificateFlags.Pem, captured.Flags);
            Assert.AreEqual(RdpCertificatePurpose.Desktop, captured.Purpose);
            Assert.AreEqual(DesktopHost, captured.Host);
            Assert.AreEqual(3389, captured.Port);
            Assert.IsFalse(captured.Evidence.ChainTrusted);
            Assert.IsTrue(captured.Evidence.HostnameMatches);
            Assert.AreEqual(material.Fingerprint, captured.Evidence.Fingerprint);
            Assert.IsTrue(captured.Evidence.NotAfter > DateTimeOffset.UtcNow);
            Assert.IsFalse(string.IsNullOrWhiteSpace(captured.Evidence.Subject));
            Assert.IsFalse(string.IsNullOrWhiteSpace(captured.Evidence.Issuer));
            Assert.IsFalse(string.IsNullOrWhiteSpace(captured.Evidence.Name));
        }
        finally
        {
            await fixture.Session.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task Verifier_CanCompleteAsynchronously()
    {
        var material = CreateCertificate();
        var fixture = CreateSession();
        var entered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var decision = new TaskCompletionSource<RdpCertificateDecision>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Session.CertificateVerifier = (_, _) =>
        {
            entered.TrySetResult();
            return decision.Task;
        };
        try
        {
            fixture.Session.Start();
            var callback = Task.Run(
                () => fixture.Native.EmitCertificate(material.Pem));
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(1));

            Assert.IsFalse(callback.IsCompleted);
            decision.SetResult(RdpCertificateDecision.AcceptOnce);

            Assert.AreEqual(
                RdpNativeCertificateDecision.AcceptOnce,
                await callback.WaitAsync(TimeSpan.FromSeconds(1)));
        }
        finally
        {
            await fixture.Session.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task Cancel_WakesVerifierBeforeNativeCancel()
    {
        var material = CreateCertificate();
        var fixture = CreateSession();
        var entered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Session.CertificateVerifier = async (_, cancellationToken) =>
        {
            entered.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            catch (OperationCanceledException)
            {
            }

            return RdpCertificateDecision.Reject;
        };
        fixture.Native.CancelEntered = new ManualResetEventSlim();
        fixture.Native.CancelGate = new ManualResetEventSlim();
        try
        {
            fixture.Session.Start();
            var callback = Task.Run(
                () => fixture.Native.EmitCertificate(material.Pem));
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(1));

            var cancel = Task.Run(() => fixture.Session.Cancel(RdpCancelReason.User));
            Assert.IsTrue(fixture.Native.CancelEntered.Wait(TimeSpan.FromSeconds(1)));
            Assert.AreEqual(
                RdpNativeCertificateDecision.Deny,
                await callback.WaitAsync(TimeSpan.FromSeconds(1)));
            fixture.Native.CancelGate.Set();
            await cancel.WaitAsync(TimeSpan.FromSeconds(1));
        }
        finally
        {
            fixture.Native.CancelGate.Set();
            await fixture.Session.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task Dispose_WakesVerifierBeforeNativeFree()
    {
        var material = CreateCertificate();
        var fixture = CreateSession();
        var entered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Session.CertificateVerifier = async (_, cancellationToken) =>
        {
            entered.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            catch (OperationCanceledException)
            {
            }

            return RdpCertificateDecision.Reject;
        };
        try
        {
            fixture.Session.Start();
            var callback = Task.Run(
                () => fixture.Native.EmitCertificate(material.Pem));
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(1));

            await fixture.Session.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(1));

            Assert.AreEqual(1, fixture.Native.FreeCalls);
            Assert.AreEqual(
                RdpNativeCertificateDecision.Deny,
                await callback.WaitAsync(TimeSpan.FromSeconds(1)));
        }
        finally
        {
            await fixture.Session.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task SynchronousVerifierBlock_DoesNotBlockCancelOrDispose()
    {
        var material = CreateCertificate();
        var fixture = CreateSession();
        var entered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Session.CertificateVerifier = (_, _) =>
        {
            entered.TrySetResult();
            release.Task.GetAwaiter().GetResult();
            return Task.FromResult(RdpCertificateDecision.AcceptOnce);
        };
        try
        {
            fixture.Session.Start();
            var callback = Task.Run(
                () => fixture.Native.EmitCertificate(material.Pem));
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(1));

            await Task.Run(() => fixture.Session.Cancel(RdpCancelReason.User))
                .WaitAsync(TimeSpan.FromSeconds(1));
            Assert.AreEqual(
                RdpNativeCertificateDecision.Deny,
                await callback.WaitAsync(TimeSpan.FromSeconds(1)));

            await fixture.Session.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(1));

            Assert.AreEqual(1, fixture.Native.FreeCalls);
            Assert.IsFalse(release.Task.IsCompleted);
        }
        finally
        {
            release.TrySetResult();
            await fixture.Session.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task BlockingCancellationCallback_DoesNotBlockCancelOrDispose()
    {
        var material = CreateCertificate();
        var fixture = CreateSession();
        var verifierEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var cancellationEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var cancellationRelease = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Session.CertificateVerifier = async (_, cancellationToken) =>
        {
            using var registration = cancellationToken.Register(() =>
            {
                cancellationEntered.TrySetResult();
                cancellationRelease.Task.GetAwaiter().GetResult();
            });
            verifierEntered.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            catch (OperationCanceledException)
            {
            }

            return RdpCertificateDecision.Reject;
        };
        try
        {
            fixture.Session.Start();
            var callback = Task.Run(
                () => fixture.Native.EmitCertificate(material.Pem));
            await verifierEntered.Task.WaitAsync(TimeSpan.FromSeconds(1));

            await Task.Run(() => fixture.Session.Cancel(RdpCancelReason.User))
                .WaitAsync(TimeSpan.FromSeconds(1));
            await cancellationEntered.Task.WaitAsync(TimeSpan.FromSeconds(1));
            Assert.AreEqual(
                RdpNativeCertificateDecision.Deny,
                await callback.WaitAsync(TimeSpan.FromSeconds(1)));

            await fixture.Session.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(1));

            Assert.AreEqual(1, fixture.Native.FreeCalls);
            Assert.IsFalse(cancellationRelease.Task.IsCompleted);
        }
        finally
        {
            cancellationRelease.TrySetResult();
            await fixture.Session.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task TerminalStatus_WakesPendingVerifier()
    {
        var material = CreateCertificate();
        var fixture = CreateSession();
        var entered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Session.CertificateVerifier = async (_, cancellationToken) =>
        {
            entered.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            catch (OperationCanceledException)
            {
            }

            return RdpCertificateDecision.Reject;
        };
        try
        {
            fixture.Session.Start();
            var callback = Task.Run(
                () => fixture.Native.EmitCertificate(material.Pem));
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(1));

            fixture.Native.EmitStatus(
                (uint)RdpNativeConnectionState.Failed,
                (uint)RdpCancelReason.None,
                12,
                "authentication failed");

            Assert.AreEqual(
                RdpNativeCertificateDecision.Deny,
                await callback.WaitAsync(TimeSpan.FromSeconds(1)));
            var terminal = await fixture.Session.Completion.WaitAsync(TimeSpan.FromSeconds(1));
            Assert.AreEqual(RdpSessionState.Failed, terminal.State);
            Assert.AreEqual(0, fixture.Native.CancelCalls);
        }
        finally
        {
            await fixture.Session.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task CallbackFault_WakesPendingVerifierBeforeCancel()
    {
        var material = CreateCertificate();
        var fixture = CreateSession();
        var entered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Session.CertificateVerifier = async (_, cancellationToken) =>
        {
            entered.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            catch (OperationCanceledException)
            {
            }

            return RdpCertificateDecision.Reject;
        };
        var expected = new InvalidOperationException("native callback failed");
        try
        {
            fixture.Session.Start();
            var callback = Task.Run(
                () => fixture.Native.EmitCertificate(material.Pem));
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(1));

            fixture.Native.Callbacks.CallbackFault(expected);

            Assert.AreEqual(
                RdpNativeCertificateDecision.Deny,
                await callback.WaitAsync(TimeSpan.FromSeconds(1)));
            var terminal = await fixture.Session.Completion.WaitAsync(TimeSpan.FromSeconds(1));
            Assert.AreEqual(RdpSessionState.Failed, terminal.State);
            Assert.AreSame(expected, terminal.Failure);
            Assert.AreEqual(1, fixture.Native.CancelCalls);
        }
        finally
        {
            await fixture.Session.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task Timeout_RejectsAndLateAcceptHasNoNativeDecision()
    {
        var material = CreateCertificate();
        var fixture = CreateSession(TimeSpan.FromMilliseconds(40));
        var entered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var decision = new TaskCompletionSource<RdpCertificateDecision>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Session.CertificateVerifier = (_, _) =>
        {
            entered.TrySetResult();
            return decision.Task;
        };
        try
        {
            fixture.Session.Start();
            var callback = Task.Run(
                () => fixture.Native.EmitCertificate(material.Pem));
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(1));

            var nativeDecision = await callback.WaitAsync(TimeSpan.FromSeconds(2));
            decision.SetResult(RdpCertificateDecision.AcceptOnce);

            Assert.AreEqual(RdpNativeCertificateDecision.Deny, nativeDecision);
            var terminal = await fixture.Session.Completion.WaitAsync(TimeSpan.FromSeconds(1));
            Assert.AreEqual(RdpSessionState.Failed, terminal.State);
            Assert.IsInstanceOfType<RdpBridgeException>(terminal.Failure);
            Assert.AreEqual(
                RdpBridgeFailureKind.Callback,
                ((RdpBridgeException)terminal.Failure!).Kind);
            Assert.AreEqual(1, fixture.Native.CancelCalls);
        }
        finally
        {
            decision.TrySetResult(RdpCertificateDecision.Reject);
            await fixture.Session.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task LateFault_IsObservedWithoutPollutingAnotherSession()
    {
        var material = CreateCertificate();
        var fixture = CreateSession(TimeSpan.FromMilliseconds(40));
        var decision = new TaskCompletionSource<RdpCertificateDecision>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var lateFault = new TaskCompletionSource<RdpSessionFault>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Session.CertificateVerifier = (_, _) => decision.Task;
        fixture.Session.Faulted += value =>
        {
            if (value.Context == "late certificate verification")
            {
                lateFault.TrySetResult(value);
            }
        };
        var expected = new InvalidOperationException("late verifier failure");
        var second = CreateSession();
        second.Session.CertificateVerifier = (_, _) =>
            Task.FromResult(RdpCertificateDecision.AcceptOnce);
        try
        {
            fixture.Session.Start();
            var callback = Task.Run(
                () => fixture.Native.EmitCertificate(material.Pem));
            Assert.AreEqual(
                RdpNativeCertificateDecision.Deny,
                await callback.WaitAsync(TimeSpan.FromSeconds(2)));

            decision.SetException(expected);
            var observed = await lateFault.Task.WaitAsync(TimeSpan.FromSeconds(2));

            Assert.AreSame(expected, observed.Exception);

            second.Session.Start();
            Assert.AreEqual(
                RdpNativeCertificateDecision.AcceptOnce,
                second.Native.EmitCertificate(material.Pem));
            Assert.AreEqual(RdpSessionState.Connecting, second.Session.State);
        }
        finally
        {
            decision.TrySetResult(RdpCertificateDecision.Reject);
            await fixture.Session.DisposeAsync();
            await second.Session.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task VerifierException_BecomesCallbackFailureAndDenies()
    {
        var material = CreateCertificate();
        var fixture = CreateSession();
        var expected = new InvalidOperationException("certificate verifier failed");
        fixture.Session.CertificateVerifier = (_, _) =>
            Task.FromException<RdpCertificateDecision>(expected);
        try
        {
            fixture.Session.Start();

            var nativeDecision = fixture.Native.EmitCertificate(material.Pem);
            var terminal = await fixture.Session.Completion.WaitAsync(TimeSpan.FromSeconds(1));

            Assert.AreEqual(RdpNativeCertificateDecision.Deny, nativeDecision);
            Assert.AreEqual(RdpSessionState.Failed, terminal.State);
            Assert.IsInstanceOfType<RdpBridgeException>(terminal.Failure);
            var failure = (RdpBridgeException)terminal.Failure!;
            Assert.AreEqual(RdpBridgeFailureKind.Callback, failure.Kind);
            Assert.AreSame(expected, failure.InnerException);
            Assert.AreEqual("certificate callback", terminal.Detail);
            Assert.AreEqual(1, fixture.Native.CancelCalls);
        }
        finally
        {
            await fixture.Session.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task GatewayCertificate_UsesGatewayPurposeAndAllowsHttp()
    {
        var material = CreateCertificate(GatewayHost);
        var fixture = CreateSession(gateway: true);
        RdpCertificateRequest? gatewayRequest = null;
        RdpCertificateRequest? desktopRequest = null;
        fixture.Session.CertificateVerifier = (request, _) =>
        {
            if (request.Purpose == RdpCertificatePurpose.Gateway)
            {
                gatewayRequest = request;
            }
            else
            {
                desktopRequest = request;
            }

            return Task.FromResult(RdpCertificateDecision.AcceptOnce);
        };
        try
        {
            fixture.Session.Start();

            Assert.AreEqual(
                RdpNativeCertificateDecision.AcceptOnce,
                fixture.Native.EmitCertificate(
                    material.Pem,
                    GatewayHost,
                    443,
                    flags: 0x92));
            Assert.IsNotNull(gatewayRequest);
            Assert.AreEqual(RdpCertificatePurpose.Gateway, gatewayRequest.Purpose);
            Assert.AreEqual(GatewayHost, gatewayRequest.Host);
            Assert.AreEqual(443, gatewayRequest.Port);
            Assert.IsTrue(gatewayRequest.Flags.HasFlag(RdpCertificateFlags.Http));

            Assert.AreEqual(
                RdpNativeCertificateDecision.AcceptOnce,
                fixture.Native.EmitCertificate(material.Pem, flags: 0x80));
            Assert.IsNotNull(desktopRequest);
            Assert.AreEqual(RdpCertificatePurpose.Desktop, desktopRequest.Purpose);
            Assert.AreEqual(DesktopHost, desktopRequest.Host);
            Assert.AreEqual(3389, desktopRequest.Port);
        }
        finally
        {
            await fixture.Session.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task UnknownVerifierDecision_BecomesCallbackFailureAndDenies()
    {
        var material = CreateCertificate();
        var fixture = CreateSession();
        fixture.Session.CertificateVerifier = (_, _) =>
            Task.FromResult((RdpCertificateDecision)99);
        try
        {
            fixture.Session.Start();

            var nativeDecision = fixture.Native.EmitCertificate(material.Pem);
            var terminal = await fixture.Session.Completion.WaitAsync(TimeSpan.FromSeconds(1));

            Assert.AreEqual(RdpNativeCertificateDecision.Deny, nativeDecision);
            Assert.AreEqual(RdpSessionState.Failed, terminal.State);
            Assert.IsInstanceOfType<RdpBridgeException>(terminal.Failure);
            Assert.AreEqual(
                RdpBridgeFailureKind.Callback,
                ((RdpBridgeException)terminal.Failure!).Kind);
            Assert.AreEqual(1, fixture.Native.CancelCalls);
        }
        finally
        {
            await fixture.Session.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task NestedPendingRequest_FailsWithoutCallingVerifierTwice()
    {
        var material = CreateCertificate();
        var fixture = CreateSession();
        var entered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var decision = new TaskCompletionSource<RdpCertificateDecision>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var verifierCalls = 0;
        fixture.Session.CertificateVerifier = (_, _) =>
        {
            Interlocked.Increment(ref verifierCalls);
            entered.TrySetResult();
            return decision.Task;
        };
        try
        {
            fixture.Session.Start();
            var first = Task.Run(
                () => fixture.Native.EmitCertificate(material.Pem, requestId: 42));
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(1));

            var second = fixture.Native.EmitCertificate(material.Pem, requestId: 43);

            Assert.AreEqual(RdpNativeCertificateDecision.Deny, second);
            Assert.AreEqual(1, verifierCalls);
            Assert.AreEqual(
                RdpNativeCertificateDecision.Deny,
                await first.WaitAsync(TimeSpan.FromSeconds(1)));
            var terminal = await fixture.Session.Completion.WaitAsync(TimeSpan.FromSeconds(1));
            Assert.AreEqual(RdpSessionState.Failed, terminal.State);
            Assert.AreEqual(1, fixture.Native.CancelCalls);
        }
        finally
        {
            decision.TrySetResult(RdpCertificateDecision.Reject);
            await fixture.Session.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task InvalidNativeHeaders_RejectBeforePemParsing()
    {
        var cases = new (uint Kind, uint Flags, string Host, ushort Port, bool Gateway)[]
        {
            (99, 0x80, DesktopHost, 3389, false),
            (1, 0x180, DesktopHost, 3389, false),
            (1, 0x00, DesktopHost, 3389, false),
            (1, 0x90, DesktopHost, 3389, false),
            (1, 0x82, DesktopHost, 3389, false),
            (2, 0x80, DesktopHost, 3389, false),
            (1, 0xA0, DesktopHost, 3389, false),
            (1, 0x80, "other.example.com", 3389, false),
            (1, 0x80, DesktopHost, 3390, false),
            (1, 0x82, "other.example.com", 443, true)
        };

        foreach (var value in cases)
        {
            await AssertNativeRequestRejectedAsync(
                value.Kind,
                value.Flags,
                value.Host,
                value.Port,
                value.Gateway);
        }
    }

    [TestMethod]
    public async Task RequestIdZero_RejectsBeforeVerifier()
    {
        await AssertNativeRequestRejectedAsync(
            kind: 1,
            flags: 0x80,
            host: DesktopHost,
            port: 3389,
            gateway: false,
            requestId: 0);
    }

    [TestMethod]
    public async Task Redirect_IsRejectedWithoutVerifierOrManagedFailure()
    {
        var fixture = CreateSession();
        var verifierCalls = 0;
        var faults = new List<RdpSessionFault>();
        fixture.Session.CertificateVerifier = (_, _) =>
        {
            verifierCalls++;
            return Task.FromResult(RdpCertificateDecision.AcceptOnce);
        };
        fixture.Session.Faulted += faults.Add;
        try
        {
            fixture.Session.Start();

            var decision = fixture.Native.EmitCertificate(
                [],
                flags: 0x04);

            Assert.AreEqual(RdpNativeCertificateDecision.Deny, decision);
            Assert.AreEqual(0, verifierCalls);
            Assert.AreEqual(0, faults.Count);
            Assert.IsFalse(fixture.Session.Completion.IsCompleted);
        }
        finally
        {
            await fixture.Session.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task InvalidPemPayloads_RejectBeforeVerifier()
    {
        await AssertPemRejectedAsync("not a certificate"u8.ToArray());
        await AssertPemRejectedAsync([]);
        await AssertPemRejectedAsync([0xFF, 0xFE, 0x00]);
        await AssertPemRejectedAsync(new byte[RdpNativeConstants.MaxCertificateBytes + 1]);

        var material = CreateCertificate();
        var repeated = string.Concat(Enumerable.Repeat(
            Encoding.UTF8.GetString(material.Pem),
            RdpCertificateInspection.MaxChainCertificates + 1));
        await AssertPemRejectedAsync(Encoding.UTF8.GetBytes(repeated));
    }

    [TestMethod]
    public async Task HostnameMismatch_RemainsAnExplicitOnceFact()
    {
        var material = CreateCertificate("other.example.com");
        var fixture = CreateSession();
        RdpCertificateEvidence? evidence = null;
        fixture.Session.CertificateVerifier = (request, _) =>
        {
            evidence = request.Evidence;
            return Task.FromResult(RdpCertificateDecision.AcceptOnce);
        };
        try
        {
            fixture.Session.Start();

            var decision = fixture.Native.EmitCertificate(material.Pem);

            Assert.AreEqual(RdpNativeCertificateDecision.AcceptOnce, decision);
            Assert.IsNotNull(evidence);
            Assert.IsFalse(evidence.ChainTrusted);
            Assert.IsFalse(evidence.HostnameMatches);
        }
        finally
        {
            await fixture.Session.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task ExpiredCertificate_RemainsAnExplicitOnceFact()
    {
        var material = CreateCertificate(expired: true);
        var fixture = CreateSession();
        RdpCertificateEvidence? evidence = null;
        fixture.Session.CertificateVerifier = (request, _) =>
        {
            evidence = request.Evidence;
            return Task.FromResult(RdpCertificateDecision.AcceptOnce);
        };
        try
        {
            fixture.Session.Start();

            var decision = fixture.Native.EmitCertificate(material.Pem);

            Assert.AreEqual(RdpNativeCertificateDecision.AcceptOnce, decision);
            Assert.IsNotNull(evidence);
            Assert.IsFalse(evidence.ChainTrusted);
            Assert.IsTrue(evidence.HostnameMatches);
            Assert.IsTrue(evidence.NotAfter < DateTimeOffset.UtcNow);
        }
        finally
        {
            await fixture.Session.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task MalformedSan_RemainsAnExplicitOnceFact()
    {
        var material = CreateCertificate(malformedSan: true);
        var fixture = CreateSession();
        RdpCertificateEvidence? evidence = null;
        fixture.Session.CertificateVerifier = (request, _) =>
        {
            evidence = request.Evidence;
            return Task.FromResult(RdpCertificateDecision.AcceptOnce);
        };
        try
        {
            fixture.Session.Start();

            var decision = fixture.Native.EmitCertificate(material.Pem);

            Assert.AreEqual(RdpNativeCertificateDecision.AcceptOnce, decision);
            Assert.IsNotNull(evidence);
            Assert.IsFalse(evidence.HostnameMatches);
        }
        finally
        {
            await fixture.Session.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task VerifierSetter_RejectsChangesAfterStart()
    {
        var fixture = CreateSession();
        try
        {
            fixture.Session.CertificateVerifier = null;
            fixture.Session.Start();

            Assert.Throws<InvalidOperationException>(
                () => fixture.Session.CertificateVerifier = (_, _) =>
                    Task.FromResult(RdpCertificateDecision.AcceptOnce));
            Assert.Throws<InvalidOperationException>(
                () => fixture.Session.CertificateVerifier = null);
        }
        finally
        {
            await fixture.Session.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task VerifierSetter_RejectsChangesAfterDispose()
    {
        var fixture = CreateSession();
        await fixture.Session.DisposeAsync();

        Assert.Throws<ObjectDisposedException>(
            () => fixture.Session.CertificateVerifier = null);
    }

    [TestMethod]
    public void CertificateContracts_DoNotExposePemOrRequestId()
    {
        var requestProperties = typeof(RdpCertificateRequest)
            .GetProperties()
            .Select(property => property.Name)
            .ToArray();
        CollectionAssert.DoesNotContain(requestProperties, "Pem");
        CollectionAssert.DoesNotContain(requestProperties, "RequestId");
        CollectionAssert.DoesNotContain(requestProperties, "RawPem");

        Assert.AreEqual(0, (int)RdpCertificateDecision.Reject);
        Assert.AreEqual(2, (int)RdpCertificateDecision.AcceptOnce);
        Assert.AreEqual(3, (int)RdpCertificateDecision.AcceptAndRemember);
        CollectionAssert.AreEqual(
            new[] { 0, 2, 3 },
            Enum.GetValues<RdpCertificateDecision>()
                .Select(decision => (int)decision)
                .ToArray());
    }

    [TestMethod]
    public void UntrustedEvidenceText_IsBoundedAndControlSafe()
    {
        var value = "A\r\nB\u202EC" + new string('x', 2000);

        var normalized = RdpCertificateInspection.NormalizeUntrustedText(value);

        Assert.IsTrue(normalized.Length <= RdpCertificateInspection.MaxDisplayCharacters);
        Assert.IsFalse(normalized.Any(char.IsControl));
        Assert.IsFalse(normalized.Contains('\u202E'));
        StringAssert.StartsWith(normalized, "A  B C");
    }

    private static async Task AssertNativeRequestRejectedAsync(
        uint kind,
        uint flags,
        string host,
        ushort port,
        bool gateway,
        ulong requestId = 42)
    {
        var fixture = CreateSession(gateway: gateway);
        var verifierCalls = 0;
        fixture.Session.CertificateVerifier = (_, _) =>
        {
            verifierCalls++;
            return Task.FromResult(RdpCertificateDecision.AcceptOnce);
        };
        try
        {
            fixture.Session.Start();

            var decision = fixture.Native.EmitCertificate(
                [],
                host,
                port,
                kind,
                flags,
                requestId);
            var terminal = await fixture.Session.Completion.WaitAsync(
                TimeSpan.FromSeconds(1));

            Assert.AreEqual(RdpNativeCertificateDecision.Deny, decision);
            Assert.AreEqual(0, verifierCalls);
            Assert.AreEqual(RdpSessionState.Failed, terminal.State);
            Assert.IsInstanceOfType<RdpBridgeException>(terminal.Failure);
            Assert.AreEqual(
                RdpBridgeFailureKind.Callback,
                ((RdpBridgeException)terminal.Failure!).Kind);
            Assert.AreEqual(1, fixture.Native.CancelCalls);
        }
        finally
        {
            await fixture.Session.DisposeAsync();
        }
    }

    private static async Task AssertPemRejectedAsync(byte[] pem)
    {
        var fixture = CreateSession();
        var verifierCalls = 0;
        fixture.Session.CertificateVerifier = (_, _) =>
        {
            verifierCalls++;
            return Task.FromResult(RdpCertificateDecision.AcceptOnce);
        };
        try
        {
            fixture.Session.Start();

            var decision = fixture.Native.EmitCertificate(pem);
            var terminal = await fixture.Session.Completion.WaitAsync(
                TimeSpan.FromSeconds(1));

            Assert.AreEqual(RdpNativeCertificateDecision.Deny, decision);
            Assert.AreEqual(0, verifierCalls);
            Assert.AreEqual(RdpSessionState.Failed, terminal.State);
            Assert.IsInstanceOfType<RdpBridgeException>(terminal.Failure);
            Assert.AreEqual(
                RdpBridgeFailureKind.Callback,
                ((RdpBridgeException)terminal.Failure!).Kind);
            Assert.AreEqual(1, fixture.Native.CancelCalls);
        }
        finally
        {
            await fixture.Session.DisposeAsync();
        }
    }

    private static (
        FakeRdpNativeBridge Bridge,
        FakeRdpNativeSession Native,
        RdpSession Session) CreateSession(
        TimeSpan? certificateTimeout = null,
        bool gateway = false)
    {
        var plan = new RdpConnectionPlan(
            DesktopHost,
            3389,
            "operator",
            gateway: gateway
                ? new RdpGateway(GatewayHost, 443, "gateway-user")
                : null);
        return RdpTestFixtures.CreateSession(
            plan,
            gatewaySecret: gateway ? "gateway-secret" : null,
            certificateVerificationTimeout: certificateTimeout);
    }

    private static CertificateMaterial CreateCertificate(
        string sanHost = DesktopHost,
        bool expired = false,
        bool malformedSan = false,
        bool includeIssuerPem = false)
    {
        var now = DateTimeOffset.UtcNow;
        using var issuerKey = RSA.Create(2048);
        var issuerRequest = new CertificateRequest(
            "CN=Remote RDP Test Issuer",
            issuerKey,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        issuerRequest.CertificateExtensions.Add(
            new X509BasicConstraintsExtension(
                certificateAuthority: true,
                hasPathLengthConstraint: false,
                pathLengthConstraint: 0,
                critical: true));
        issuerRequest.CertificateExtensions.Add(
            new X509SubjectKeyIdentifierExtension(issuerRequest.PublicKey, critical: false));
        using var issuer = issuerRequest.CreateSelfSigned(
            now.AddDays(-10),
            now.AddDays(10));

        using var leafKey = RSA.Create(2048);
        var leafRequest = new CertificateRequest(
            "CN=Remote RDP Test",
            leafKey,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        leafRequest.CertificateExtensions.Add(
            new X509BasicConstraintsExtension(
                certificateAuthority: false,
                hasPathLengthConstraint: false,
                pathLengthConstraint: 0,
                critical: true));
        leafRequest.CertificateExtensions.Add(
            new X509EnhancedKeyUsageExtension(
                new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") },
                critical: false));
        if (malformedSan)
        {
            leafRequest.CertificateExtensions.Add(
                new X509Extension(
                    "2.5.29.17",
                    [0x30, 0x03, 0x82, 0x02, 0x41],
                    critical: false));
        }
        else
        {
            var san = new SubjectAlternativeNameBuilder();
            san.AddDnsName(sanHost);
            leafRequest.CertificateExtensions.Add(san.Build());
        }

        var serial = new byte[16];
        RandomNumberGenerator.Fill(serial);
        serial[0] &= 0x7F;
        if (serial.All(value => value == 0))
        {
            serial[^1] = 1;
        }

        var notBefore = expired ? now.AddDays(-2) : now.AddMinutes(-5);
        var notAfter = expired ? now.AddDays(-1) : now.AddHours(1);
        using var leaf = leafRequest.Create(issuer, notBefore, notAfter, serial);

        var pem = leaf.ExportCertificatePem();
        if (includeIssuerPem)
        {
            pem += "\n" + issuer.ExportCertificatePem();
        }

        return new CertificateMaterial(
            Encoding.UTF8.GetBytes(pem),
            FormatFingerprint(leaf),
            new DateTimeOffset(leaf.NotAfter.ToUniversalTime()));
    }

    private static string FormatFingerprint(X509Certificate2 certificate)
    {
        var hex = Convert.ToHexString(SHA256.HashData(certificate.RawData));
        return string.Join(
            ':',
            Enumerable.Range(0, hex.Length / 2)
                .Select(index => hex.Substring(index * 2, 2)));
    }

    private sealed record CertificateMaterial(
        byte[] Pem,
        string Fingerprint,
        DateTimeOffset NotAfter);
}
