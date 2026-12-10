using System.Security.Cryptography;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Remote.Core.Security;
using Remote.Rdp;
using Remote.Rdp.Native;
using Remote.Rdp.Tests.Fakes;

namespace Remote.Rdp.Tests;

[TestClass]
public sealed class RdpCallbackAndSecretTests
{
    [TestMethod]
    public async Task Status_PropagatesConnectedAndTerminalFields()
    {
        var fixture = RdpTestFixtures.CreateSession();
        var events = new List<RdpSessionStatus>();
        fixture.Session.StatusChanged += events.Add;
        try
        {
            fixture.Session.Start();
            fixture.Native.EmitStatus(
                (uint)RdpNativeConnectionState.Connected,
                (uint)RdpCancelReason.None,
                0,
                null);
            fixture.Native.EmitStatus(
                (uint)RdpNativeConnectionState.Failed,
                (uint)RdpCancelReason.Timeout,
                12,
                "authentication timed out",
                freeRdpError: 0x00000123,
                errorName: "FREERDP_ERROR_AUTHENTICATION_FAILED",
                errorCategory: "AUTHENTICATION",
                logonErrorInfo: 0x11223344,
                logonErrorType: 0x55667788);

            var terminal = await fixture.Session.Completion.WaitAsync(TimeSpan.FromSeconds(1));

            Assert.AreEqual(2, events.Count);
            Assert.AreEqual(RdpSessionState.Connected, events[0].State);
            Assert.AreEqual(RdpSessionState.Failed, events[1].State);
            Assert.AreEqual(RdpSessionState.Failed, fixture.Session.State);
            Assert.AreEqual(RdpCancelReason.Timeout, terminal.CancelReason);
            Assert.AreEqual(12, terminal.NativeStatus);
            Assert.AreEqual(0x00000123u, terminal.FreeRdpError);
            Assert.AreEqual(0x11223344u, terminal.LogonErrorInfo);
            Assert.AreEqual(0x55667788u, terminal.LogonErrorType);
            Assert.AreEqual("FREERDP_ERROR_AUTHENTICATION_FAILED", terminal.ErrorName);
            Assert.AreEqual("AUTHENTICATION", terminal.ErrorCategory);
            Assert.AreEqual("authentication timed out", terminal.Detail);
            Assert.IsNull(terminal.Failure);
        }
        finally
        {
            await fixture.Session.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task Status_UnknownNativeValueBecomesObservableTerminalFailure()
    {
        var fixture = RdpTestFixtures.CreateSession();
        RdpSessionFault? fault = null;
        fixture.Session.Faulted += value => fault = value;
        try
        {
            fixture.Session.Start();
            fixture.Native.EmitStatus(99, 0, 0, null);

            var terminal = await fixture.Session.Completion.WaitAsync(TimeSpan.FromSeconds(1));

            Assert.AreEqual(RdpSessionState.Failed, terminal.State);
            Assert.IsInstanceOfType<RdpBridgeException>(terminal.Failure);
            Assert.AreEqual(RdpBridgeFailureKind.Callback, ((RdpBridgeException)terminal.Failure!).Kind);
            Assert.IsNotNull(fault);
            Assert.AreSame(terminal.Failure, fault.Exception);
            Assert.AreEqual("status callback", fault.Context);
            Assert.AreEqual(1, fixture.Native.CancelCalls);
            Assert.AreEqual(RdpCancelReason.Shutdown, fixture.Native.LastCancelReason);
        }
        finally
        {
            await fixture.Session.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task StatusHandlerException_BecomesFaultAndTerminalFailure()
    {
        var fixture = RdpTestFixtures.CreateSession();
        var expected = new InvalidOperationException("status handler failed");
        RdpSessionFault? fault = null;
        fixture.Session.StatusChanged += _ => throw expected;
        fixture.Session.Faulted += value => fault = value;
        try
        {
            fixture.Session.Start();
            fixture.Native.EmitConnected();

            var terminal = await fixture.Session.Completion.WaitAsync(TimeSpan.FromSeconds(1));

            Assert.AreEqual(RdpSessionState.Failed, terminal.State);
            Assert.AreSame(expected, terminal.Failure);
            Assert.AreEqual("status callback", terminal.Detail);
            Assert.IsNotNull(fault);
            Assert.AreSame(expected, fault.Exception);
            Assert.AreEqual(1, fixture.Native.CancelCalls);
            Assert.AreEqual(RdpCancelReason.Shutdown, fixture.Native.LastCancelReason);
        }
        finally
        {
            await fixture.Session.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task FaultedSubscriberException_IsAggregatedWithoutRedelivery()
    {
        var fixture = RdpTestFixtures.CreateSession();
        var firstObserverFailure = new InvalidOperationException("first fault observer failed");
        var secondObserverFailure = new InvalidOperationException("second fault observer failed");
        var firstObserverCalls = 0;
        var secondObserverCalls = 0;
        RdpSessionState? observedState = null;
        var observedCompletion = false;
        fixture.Session.Faulted += _ =>
        {
            firstObserverCalls++;
            observedState = fixture.Session.State;
            observedCompletion = fixture.Session.Completion.IsCompleted;
            throw firstObserverFailure;
        };
        fixture.Session.Faulted += _ =>
        {
            secondObserverCalls++;
            throw secondObserverFailure;
        };
        try
        {
            fixture.Session.Start();
            fixture.Native.EmitConnected();

            fixture.Native.EmitStatus(99, 0, 0, null);
            var terminal = await fixture.Session.Completion.WaitAsync(TimeSpan.FromSeconds(1));

            Assert.AreEqual(RdpSessionState.Failed, terminal.State);
            Assert.AreEqual(1, firstObserverCalls);
            Assert.AreEqual(1, secondObserverCalls);
            Assert.AreEqual(RdpSessionState.Failed, observedState);
            Assert.IsTrue(observedCompletion);
            Assert.IsNotNull(fixture.Session.FaultNotificationFailures);
            var failures = fixture.Session.FaultNotificationFailures.InnerExceptions;
            CollectionAssert.Contains(failures.ToArray(), firstObserverFailure);
            CollectionAssert.Contains(failures.ToArray(), secondObserverFailure);
        }
        finally
        {
            await fixture.Session.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task SessionCreation_ZeroesBothSecretCopiesAfterCreateReturns()
    {
        var plan = new RdpConnectionPlan(
            "desktop.example.com",
            3389,
            "operator",
            "EXAMPLE",
            gateway: new RdpGateway("gateway.example.com", 443, "gateway-user", "GW"));
        var bridge = new FakeRdpNativeBridge();
        using var login = SecretMaterial.FromString("desktop-secret");
        using var gatewaySecret = SecretMaterial.FromString("gateway-secret");

        await using var session = new RdpSession(
            plan,
            login,
            gatewaySecret,
            nativeLibraryPath: null,
            bridgeFactory: _ => bridge);

        Assert.IsNotNull(bridge.LastRequest);
        Assert.IsTrue(IsZero(bridge.LastRequest.Credential.Span));
        Assert.IsNotNull(bridge.LastRequest.Gateway);
        Assert.IsTrue(IsZero(bridge.LastRequest.Gateway.Credential.Span));

        var loginCopy = login.CopyBytes();
        var gatewayCopy = gatewaySecret.CopyBytes();
        try
        {
            CollectionAssert.AreEqual("desktop-secret"u8.ToArray(), loginCopy);
            CollectionAssert.AreEqual("gateway-secret"u8.ToArray(), gatewayCopy);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(loginCopy);
            CryptographicOperations.ZeroMemory(gatewayCopy);
        }
    }

    [TestMethod]
    public async Task FrameMetadata_PreservesInBoundsDirtyRectangle()
    {
        var fixture = RdpTestFixtures.CreateConnectedSession();
        RdpFrameInfo? published = null;
        fixture.Session.FrameUpdated += value => published = value;
        try
        {
            fixture.Native.EmitFrame(
                generation: 3,
                serial: 4,
                dirtyX: 1,
                dirtyY: 1,
                dirtyWidth: 2,
                dirtyHeight: 1);

            var expected = new RdpPixelRect(1, 1, 2, 1);
            Assert.AreEqual(expected, fixture.Session.LatestFrame!.Value.DirtyRegion);
            Assert.AreEqual(expected, published!.Value.DirtyRegion);
        }
        finally
        {
            await fixture.Session.DisposeAsync();
        }
    }

    [TestMethod]
    [DataRow(0u, 0u, 0u, 1u)]
    [DataRow(3u, 0u, 2u, 1u)]
    [DataRow(0u, 2u, 1u, 2u)]
    public async Task FrameMetadata_RejectsInvalidDirtyRectangle(
        uint dirtyX,
        uint dirtyY,
        uint dirtyWidth,
        uint dirtyHeight)
    {
        var fixture = RdpTestFixtures.CreateConnectedSession();
        RdpSessionFault? fault = null;
        fixture.Session.Faulted += value => fault = value;
        try
        {
            fixture.Native.EmitFrame(
                dirtyX: dirtyX,
                dirtyY: dirtyY,
                dirtyWidth: dirtyWidth,
                dirtyHeight: dirtyHeight);
            fixture.Native.EmitFrame(
                dirtyX: dirtyX,
                dirtyY: dirtyY,
                dirtyWidth: dirtyWidth,
                dirtyHeight: dirtyHeight);

            var terminal = await fixture.Session.Completion.WaitAsync(TimeSpan.FromSeconds(1));

            Assert.AreEqual(RdpSessionState.Failed, terminal.State);
            Assert.IsInstanceOfType<RdpBridgeException>(terminal.Failure);
            Assert.AreEqual(RdpBridgeFailureKind.Callback, ((RdpBridgeException)terminal.Failure!).Kind);
            Assert.IsNotNull(fault);
            Assert.AreEqual("frame callback", fault.Context);
            Assert.AreEqual(1, fixture.Native.CancelCalls);
        }
        finally
        {
            await fixture.Session.DisposeAsync();
        }
    }

    [TestMethod]
    public void CallbackBoundary_PreservesFirstFaultAndNotificationFailure()
    {
        var notificationFailure = new InvalidOperationException("fault notification failed");
        var registration = new NativeRdpBridge.CallbackRegistration(
            new RdpNativeCallbacks(
                _ => { },
                _ => { },
                _ => RdpNativeCertificateDecision.Deny,
                _ => throw notificationFailure));
        try
        {
            registration.OnStatus(IntPtr.Zero, IntPtr.Zero);

            Assert.IsInstanceOfType<RdpBridgeException>(registration.FirstFault);
            Assert.AreEqual(
                RdpBridgeFailureKind.Callback,
                ((RdpBridgeException)registration.FirstFault!).Kind);
            Assert.AreSame(notificationFailure, registration.FaultNotificationFailure);
        }
        finally
        {
            registration.Dispose();
        }
    }

    [TestMethod]
    public void CertificateBoundary_DeniesByDefaultAndReportsResolverFailure()
    {
        var expected = new InvalidOperationException("certificate resolution failed");
        RdpSessionFault? notified = null;
        var registration = new NativeRdpBridge.CallbackRegistration(
            new RdpNativeCallbacks(
                _ => { },
                _ => { },
                _ => RdpNativeCertificateDecision.Deny,
                exception => notified = new RdpSessionFault(exception, "callback")));
        ulong observedRequestId = 0;
        uint observedDecision = uint.MaxValue;
        registration.AttachCertificateResolver((requestId, decision) =>
        {
            observedRequestId = requestId;
            observedDecision = decision;
            throw expected;
        });

        var host = Marshal.StringToCoTaskMemUTF8("desktop.example.com");
        var pemBytes = Encoding.UTF8.GetBytes("certificate-pem");
        var pem = Marshal.AllocHGlobal(pemBytes.Length);
        var request = Marshal.AllocHGlobal(
            Marshal.SizeOf<RemoteRdpCertificateRequestV1>());
        try
        {
            Marshal.Copy(pemBytes, 0, pem, pemBytes.Length);
            Marshal.StructureToPtr(
                new RemoteRdpCertificateRequestV1
                {
                    Size = RemoteRdpCertificateRequestV1.FixedSize,
                    Kind = (uint)RdpCertificateKind.Unknown,
                    Flags = (uint)RdpCertificateFlags.Pem,
                    Port = 3389,
                    RequestId = 42,
                    Host = host,
                    CertificateData = pem,
                    CertificateLength = (nuint)pemBytes.Length
                },
                request,
                false);

            registration.OnCertificate(registration.ToNative().User, request);

            Assert.AreEqual(42UL, observedRequestId);
            Assert.AreEqual(0u, observedDecision);
            Assert.AreSame(expected, registration.FirstFault);
            Assert.IsNotNull(notified);
            Assert.AreSame(expected, notified.Exception);
        }
        finally
        {
            Marshal.FreeHGlobal(request);
            Marshal.FreeHGlobal(pem);
            Marshal.FreeCoTaskMem(host);
            registration.Dispose();
        }
    }

    [TestMethod]
    public void CertificateBoundary_TreatsCancelledRequestAsBenign()
    {
        var registration = new NativeRdpBridge.CallbackRegistration(
            new RdpNativeCallbacks(
                _ => { },
                _ => { },
                _ => RdpNativeCertificateDecision.Deny,
                _ => { }));
        registration.AttachCertificateResolver(
            (_, _) => RdpNativeStatus.CertificateNotPending);

        var host = Marshal.StringToCoTaskMemUTF8("desktop.example.com");
        var request = Marshal.AllocHGlobal(
            Marshal.SizeOf<RemoteRdpCertificateRequestV1>());
        try
        {
            Marshal.StructureToPtr(
                new RemoteRdpCertificateRequestV1
                {
                    Size = RemoteRdpCertificateRequestV1.FixedSize,
                    Kind = (uint)RdpCertificateKind.Unknown,
                    Port = 3389,
                    RequestId = 42,
                    Host = host
                },
                request,
                false);

            registration.OnCertificate(registration.ToNative().User, request);

            Assert.IsNull(registration.FirstFault);
        }
        finally
        {
            Marshal.FreeHGlobal(request);
            Marshal.FreeCoTaskMem(host);
            registration.Dispose();
        }
    }

    [TestMethod]
    public void CertificateBoundary_RequestIdZeroFaultsWithoutInvokingManagedCallback()
    {
        var managedCalls = 0;
        RdpSessionFault? notified = null;
        var resolverCalls = 0;
        var registration = new NativeRdpBridge.CallbackRegistration(
            new RdpNativeCallbacks(
                _ => { },
                _ => { },
                _ =>
                {
                    managedCalls++;
                    return RdpNativeCertificateDecision.AcceptOnce;
                },
                exception => notified = new RdpSessionFault(exception, "callback")));
        registration.AttachCertificateResolver((_, _) =>
        {
            resolverCalls++;
            return RdpNativeStatus.Ok;
        });

        var host = Marshal.StringToCoTaskMemUTF8("desktop.example.com");
        var request = Marshal.AllocHGlobal(
            Marshal.SizeOf<RemoteRdpCertificateRequestV1>());
        try
        {
            Marshal.StructureToPtr(
                new RemoteRdpCertificateRequestV1
                {
                    Size = RemoteRdpCertificateRequestV1.FixedSize,
                    Kind = (uint)RdpCertificateKind.Unknown,
                    Flags = (uint)RdpCertificateFlags.Pem,
                    Port = 3389,
                    RequestId = 0,
                    Host = host
                },
                request,
                false);

            registration.OnCertificate(registration.ToNative().User, request);

            Assert.AreEqual(0, managedCalls);
            Assert.AreEqual(0, resolverCalls);
            Assert.IsInstanceOfType<RdpBridgeException>(registration.FirstFault);
            Assert.IsNotNull(notified);
            Assert.AreSame(registration.FirstFault, notified.Exception);
        }
        finally
        {
            Marshal.FreeHGlobal(request);
            Marshal.FreeCoTaskMem(host);
            registration.Dispose();
        }
    }

    [TestMethod]
    public void CertificateBoundary_UnknownManagedDecisionBecomesDenyAndFault()
    {
        RdpSessionFault? notified = null;
        var resolverCalls = 0;
        uint resolvedDecision = uint.MaxValue;
        var registration = new NativeRdpBridge.CallbackRegistration(
            new RdpNativeCallbacks(
                _ => { },
                _ => { },
                _ => (RdpNativeCertificateDecision)99,
                exception => notified = new RdpSessionFault(exception, "callback")));
        registration.AttachCertificateResolver((_, decision) =>
        {
            resolverCalls++;
            resolvedDecision = decision;
            return RdpNativeStatus.Ok;
        });

        var host = Marshal.StringToCoTaskMemUTF8("desktop.example.com");
        var request = Marshal.AllocHGlobal(
            Marshal.SizeOf<RemoteRdpCertificateRequestV1>());
        try
        {
            Marshal.StructureToPtr(
                new RemoteRdpCertificateRequestV1
                {
                    Size = RemoteRdpCertificateRequestV1.FixedSize,
                    Kind = (uint)RdpCertificateKind.Unknown,
                    Flags = (uint)RdpCertificateFlags.Pem,
                    Port = 3389,
                    RequestId = 42,
                    Host = host
                },
                request,
                false);

            registration.OnCertificate(registration.ToNative().User, request);

            Assert.AreEqual(1, resolverCalls);
            Assert.AreEqual(0u, resolvedDecision);
            Assert.IsInstanceOfType<RdpBridgeException>(registration.FirstFault);
            Assert.IsNotNull(notified);
            Assert.AreSame(registration.FirstFault, notified.Exception);
        }
        finally
        {
            Marshal.FreeHGlobal(request);
            Marshal.FreeCoTaskMem(host);
            registration.Dispose();
        }
    }

    [TestMethod]
    public void CertificateBoundary_OversizedPayloadStillResolvesDeny()
    {
        var managedCalls = 0;
        var resolverCalls = 0;
        ulong resolvedRequestId = 0;
        uint resolvedDecision = uint.MaxValue;
        var registration = new NativeRdpBridge.CallbackRegistration(
            new RdpNativeCallbacks(
                _ => { },
                _ => { },
                _ =>
                {
                    managedCalls++;
                    return RdpNativeCertificateDecision.AcceptOnce;
                },
                _ => { }));
        registration.AttachCertificateResolver((requestId, decision) =>
        {
            resolverCalls++;
            resolvedRequestId = requestId;
            resolvedDecision = decision;
            return RdpNativeStatus.Ok;
        });

        var host = Marshal.StringToCoTaskMemUTF8("desktop.example.com");
        var request = Marshal.AllocHGlobal(
            Marshal.SizeOf<RemoteRdpCertificateRequestV1>());
        try
        {
            Marshal.StructureToPtr(
                new RemoteRdpCertificateRequestV1
                {
                    Size = RemoteRdpCertificateRequestV1.FixedSize,
                    Kind = (uint)RdpCertificateKind.Unknown,
                    Flags = (uint)RdpCertificateFlags.Pem,
                    Port = 3389,
                    RequestId = 42,
                    Host = host,
                    CertificateLength =
                        (nuint)(RdpNativeConstants.MaxCertificateBytes + 1)
                },
                request,
                false);

            registration.OnCertificate(registration.ToNative().User, request);

            Assert.AreEqual(0, managedCalls);
            Assert.AreEqual(1, resolverCalls);
            Assert.AreEqual(42UL, resolvedRequestId);
            Assert.AreEqual(0u, resolvedDecision);
            Assert.IsInstanceOfType<RdpBridgeException>(registration.FirstFault);
        }
        finally
        {
            Marshal.FreeHGlobal(request);
            Marshal.FreeCoTaskMem(host);
            registration.Dispose();
        }
    }

    [TestMethod]
    public void CertificateBoundary_MissingPayloadStillResolvesDeny()
    {
        var managedCalls = 0;
        var resolverCalls = 0;
        uint resolvedDecision = uint.MaxValue;
        var registration = new NativeRdpBridge.CallbackRegistration(
            new RdpNativeCallbacks(
                _ => { },
                _ => { },
                _ =>
                {
                    managedCalls++;
                    return RdpNativeCertificateDecision.AcceptOnce;
                },
                _ => { }));
        registration.AttachCertificateResolver((_, decision) =>
        {
            resolverCalls++;
            resolvedDecision = decision;
            return RdpNativeStatus.Ok;
        });

        var host = Marshal.StringToCoTaskMemUTF8("desktop.example.com");
        var request = Marshal.AllocHGlobal(
            Marshal.SizeOf<RemoteRdpCertificateRequestV1>());
        try
        {
            Marshal.StructureToPtr(
                new RemoteRdpCertificateRequestV1
                {
                    Size = RemoteRdpCertificateRequestV1.FixedSize,
                    Kind = (uint)RdpCertificateKind.Unknown,
                    Flags = (uint)RdpCertificateFlags.Pem,
                    Port = 3389,
                    RequestId = 42,
                    Host = host,
                    CertificateData = IntPtr.Zero,
                    CertificateLength = 1
                },
                request,
                false);

            registration.OnCertificate(registration.ToNative().User, request);

            Assert.AreEqual(0, managedCalls);
            Assert.AreEqual(1, resolverCalls);
            Assert.AreEqual(0u, resolvedDecision);
            Assert.IsInstanceOfType<RdpBridgeException>(registration.FirstFault);
        }
        finally
        {
            Marshal.FreeHGlobal(request);
            Marshal.FreeCoTaskMem(host);
            registration.Dispose();
        }
    }

    private static bool IsZero(ReadOnlySpan<byte> value)
    {
        foreach (var item in value)
        {
            if (item != 0)
            {
                return false;
            }
        }

        return true;
    }
}
