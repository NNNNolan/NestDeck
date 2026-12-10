using Microsoft.VisualStudio.TestTools.UnitTesting;
using Remote.Core.Security;
using Remote.Rdp;
using Remote.Rdp.Native;
using Remote.Rdp.Tests.Fakes;

namespace Remote.Rdp.Tests;

[TestClass]
public sealed class RdpSessionLifecycleTests
{
    [TestMethod]
    public void Start_IsInvokedExactlyOnce()
    {
        var fixture = RdpTestFixtures.CreateSession();
        try
        {
            fixture.Session.Start();
            Assert.AreEqual(1, fixture.Native.StartCalls);
            Assert.Throws<InvalidOperationException>(fixture.Session.Start);
            Assert.AreEqual(1, fixture.Native.StartCalls);
        }
        finally
        {
            fixture.Session.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    [TestMethod]
    public async Task DisposeBeforeStart_FreesOnceAndProducesOneShutdownTerminal()
    {
        var fixture = RdpTestFixtures.CreateSession();

        await fixture.Session.DisposeAsync();

        Assert.AreEqual(1, fixture.Native.FreeCalls);
        Assert.AreEqual(1, fixture.Bridge.DisposeCalls);
        Assert.IsTrue(fixture.Session.IsDisposed);
        var terminal = await fixture.Session.Completion;
        Assert.AreEqual(RdpSessionState.Cancelled, terminal.State);
        Assert.AreEqual(RdpCancelReason.Shutdown, terminal.CancelReason);
    }

    [TestMethod]
    public async Task Terminal_IsCommittedOnceAndLateConnectedIsDropped()
    {
        var fixture = RdpTestFixtures.CreateSession();
        var statuses = new List<RdpSessionStatus>();
        fixture.Session.StatusChanged += statuses.Add;
        try
        {
            fixture.Session.Start();
            fixture.Native.EmitConnected();
            fixture.Native.EmitStatus(
                (uint)RdpNativeConnectionState.Failed,
                (uint)RdpCancelReason.None,
                12,
                "authentication failed",
                freeRdpError: 0x100,
                errorName: "FREERDP_ERROR_AUTHENTICATION_FAILED",
                errorCategory: "AUTHENTICATION");
            fixture.Native.EmitConnected();
            fixture.Native.EmitStatus(
                (uint)RdpNativeConnectionState.Cancelled,
                (uint)RdpCancelReason.Shutdown,
                16,
                "late");

            var terminal = await fixture.Session.Completion.WaitAsync(TimeSpan.FromSeconds(1));
            Assert.AreEqual(RdpSessionState.Failed, terminal.State);
            Assert.AreEqual("FREERDP_ERROR_AUTHENTICATION_FAILED", terminal.ErrorName);
            Assert.AreEqual("AUTHENTICATION", terminal.ErrorCategory);
            Assert.AreEqual(2, statuses.Count);
            Assert.AreEqual(RdpSessionState.Connected, statuses[0].State);
            Assert.AreEqual(RdpSessionState.Failed, statuses[1].State);
            Assert.IsTrue(fixture.Session.Completion.IsCompletedSuccessfully);
        }
        finally
        {
            await fixture.Session.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task Cancel_PreventsLateConnectedFromRevivingTheSession()
    {
        var fixture = RdpTestFixtures.CreateSession();
        var states = new List<RdpSessionState>();
        fixture.Session.StatusChanged += status => states.Add(status.State);
        try
        {
            fixture.Session.Start();
            fixture.Session.Cancel(RdpCancelReason.User);
            fixture.Native.EmitConnected();
            fixture.Native.EmitStatus(
                (uint)RdpNativeConnectionState.Cancelled,
                (uint)RdpCancelReason.User,
                16,
                "cancelled by user");

            var terminal = await fixture.Session.Completion.WaitAsync(TimeSpan.FromSeconds(1));
            CollectionAssert.AreEqual(
                new[] { RdpSessionState.Cancelled },
                states);
            Assert.AreEqual(RdpCancelReason.User, terminal.CancelReason);
            Assert.AreEqual(1, fixture.Native.CancelCalls);
            Assert.AreEqual(RdpCancelReason.User, fixture.Native.LastCancelReason);
        }
        finally
        {
            await fixture.Session.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task Cancel_CanRunWhileACopyCallIsInFlight()
    {
        var fixture = RdpTestFixtures.CreateSession();
        fixture.Native.CopyEntered = new ManualResetEventSlim();
        fixture.Native.CopyGate = new ManualResetEventSlim();
        var destination = new byte[48];
        try
        {
            fixture.Session.Start();
            fixture.Native.EmitConnected();
            fixture.Native.EmitFrame();
            var copy = Task.Run(() => fixture.Session.CopyFrame(destination, 16));
            Assert.IsTrue(fixture.Native.CopyEntered.Wait(TimeSpan.FromSeconds(1)));

            var cancel = Task.Run(() => fixture.Session.Cancel(RdpCancelReason.Timeout));
            await cancel.WaitAsync(TimeSpan.FromSeconds(1));

            Assert.AreEqual(1, fixture.Native.CancelCalls);
            Assert.IsFalse(copy.IsCompleted);
            fixture.Native.CopyGate.Set();
            await copy.WaitAsync(TimeSpan.FromSeconds(1));
        }
        finally
        {
            fixture.Native.CopyGate.Set();
            await fixture.Session.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task CallbackCancellation_IsDrainedBeforeDisposeFrees()
    {
        var fixture = RdpTestFixtures.CreateSession();
        fixture.Native.CancelEntered = new ManualResetEventSlim();
        fixture.Native.CancelGate = new ManualResetEventSlim();
        try
        {
            fixture.Session.Start();
            fixture.Native.EmitConnected();

            var callback = Task.Run(() => fixture.Native.EmitFrame(format: 0));
            Assert.IsTrue(fixture.Native.CancelEntered.Wait(TimeSpan.FromSeconds(1)));

            var dispose = fixture.Session.DisposeAsync().AsTask();
            Assert.AreEqual(
                RdpOperationStatus.Disposed,
                fixture.Session.QueueInput(
                    RdpInputEvent.Keyboard(0x1E, RdpKeyboardFlags.None)));
            Assert.IsFalse(dispose.IsCompleted);
            Assert.AreEqual(1, fixture.Native.CancelCalls);
            Assert.AreEqual(0, fixture.Native.FreeCalls);

            fixture.Native.CancelGate.Set();
            await callback.WaitAsync(TimeSpan.FromSeconds(1));
            Assert.AreEqual(0, fixture.Native.FreeCallsAtCancelExit);
            await dispose.WaitAsync(TimeSpan.FromSeconds(1));

            Assert.AreEqual(1, fixture.Native.FreeCalls);
            Assert.AreEqual(1, fixture.Bridge.DisposeCalls);
            Assert.IsTrue(fixture.Native.CallbacksReleased);
            Assert.IsFalse(fixture.Native.FreeWasInsideCallback);
        }
        finally
        {
            fixture.Native.CancelGate.Set();
            await fixture.Session.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task CancelPlatformFailure_IsExplicitAndObservable()
    {
        var fixture = RdpTestFixtures.CreateSession();
        var faults = new List<RdpSessionFault>();
        fixture.Session.Faulted += faults.Add;
        try
        {
            fixture.Session.Start();
            fixture.Native.CancelStatus = RdpNativeStatus.PlatformFailed;

            var exception = Assert.Throws<RdpBridgeException>(
                () => fixture.Session.Cancel(RdpCancelReason.User));

            Assert.AreEqual(RdpBridgeFailureKind.Cancel, exception.Kind);
            Assert.AreEqual((int)RdpNativeStatus.PlatformFailed, exception.NativeStatus);
            Assert.AreEqual(1, faults.Count);
            Assert.AreSame(exception, faults[0].Exception);
            Assert.AreEqual("cancel", faults[0].Context);
        }
        finally
        {
            await fixture.Session.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task CallbackCancelPlatformFailure_IsPublishedAsFault()
    {
        var fixture = RdpTestFixtures.CreateSession();
        var faults = new List<RdpSessionFault>();
        fixture.Session.Faulted += faults.Add;
        try
        {
            fixture.Session.Start();
            fixture.Native.EmitConnected();
            fixture.Native.CancelStatus = RdpNativeStatus.PlatformFailed;

            fixture.Native.EmitFrame(format: 0);
            var terminal = await fixture.Session.Completion.WaitAsync(TimeSpan.FromSeconds(1));

            Assert.AreEqual(RdpSessionState.Failed, terminal.State);
            Assert.AreEqual(1, fixture.Native.CancelCalls);
            var cancelFault = faults.Single(value =>
                value.Exception is RdpBridgeException
                {
                    Kind: RdpBridgeFailureKind.Cancel
                });
            var cancelFailure = (RdpBridgeException)cancelFault.Exception;
            Assert.AreEqual((int)RdpNativeStatus.PlatformFailed, cancelFailure.NativeStatus);
            Assert.AreEqual("callback cancellation", cancelFault.Context);
        }
        finally
        {
            await fixture.Session.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task Dispose_ClosesNewWorkWaitsForInFlightCallsAndFreesOffTheCallbackThread()
    {
        var fixture = RdpTestFixtures.CreateSession();
        fixture.Native.CopyEntered = new ManualResetEventSlim();
        fixture.Native.CopyGate = new ManualResetEventSlim();
        var destination = new byte[48];
        try
        {
            fixture.Session.Start();
            fixture.Native.EmitConnected();
            fixture.Native.EmitFrame();
            var copy = Task.Run(() => fixture.Session.CopyFrame(destination, 16));
            Assert.IsTrue(fixture.Native.CopyEntered.Wait(TimeSpan.FromSeconds(1)));

            var dispose = fixture.Session.DisposeAsync().AsTask();
            Assert.AreEqual(
                RdpOperationStatus.Disposed,
                fixture.Session.QueueInput(
                    RdpInputEvent.Keyboard(0x1E, RdpKeyboardFlags.None)));
            Assert.AreEqual(
                RdpOperationStatus.Disposed,
                fixture.Session.CopyFrame(destination, 16).Status);
            Assert.IsFalse(dispose.IsCompleted);
            Assert.AreEqual(0, fixture.Native.FreeCalls);

            fixture.Native.CopyGate.Set();
            await copy.WaitAsync(TimeSpan.FromSeconds(1));
            Assert.AreEqual(0, fixture.Native.FreeCallsAtCopyExit);
            await dispose.WaitAsync(TimeSpan.FromSeconds(1));

            Assert.AreEqual(1, fixture.Native.FreeCalls);
            Assert.AreEqual(1, fixture.Bridge.DisposeCalls);
            Assert.IsTrue(fixture.Native.CallbacksReleased);
            Assert.IsFalse(fixture.Native.FreeWasInsideCallback);
        }
        finally
        {
            fixture.Native.CopyGate.Set();
            await fixture.Session.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task DisposeFromCallback_IsRejectedWithoutStartingFree()
    {
        var fixture = RdpTestFixtures.CreateSession();
        var rejected = false;
        fixture.Session.FrameUpdated += frame =>
        {
            try
            {
                _ = fixture.Session.DisposeAsync();
            }
            catch (InvalidOperationException)
            {
                rejected = true;
            }
        };
        try
        {
            fixture.Session.Start();
            fixture.Native.EmitConnected();
            fixture.Native.EmitFrame();

            Assert.IsTrue(rejected);
            Assert.AreEqual(0, fixture.Native.FreeCalls);
        }
        finally
        {
            await fixture.Session.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task FreeFailure_IsExplicitRetainsNativeOwnershipAndCanRetry()
    {
        var fixture = RdpTestFixtures.CreateSession();
        fixture.Native.FreeStatus = RdpNativeStatus.PlatformFailed;

        var first = await Assert.ThrowsAsync<RdpBridgeException>(
            () => fixture.Session.DisposeAsync().AsTask());

        Assert.AreEqual(RdpBridgeFailureKind.Free, first.Kind);
        Assert.AreEqual((int)RdpNativeStatus.PlatformFailed, first.NativeStatus);
        Assert.AreEqual(1, fixture.Native.FreeCalls);
        Assert.AreEqual(0, fixture.Bridge.DisposeCalls);
        Assert.IsFalse(fixture.Native.CallbacksReleased);
        Assert.IsFalse(fixture.Session.IsDisposed);

        fixture.Native.FreeStatus = RdpNativeStatus.Ok;
        await fixture.Session.DisposeAsync();

        Assert.AreEqual(2, fixture.Native.FreeCalls);
        Assert.AreEqual(1, fixture.Bridge.DisposeCalls);
        Assert.IsTrue(fixture.Native.CallbacksReleased);
        Assert.IsTrue(fixture.Session.IsDisposed);

        var terminal = await fixture.Session.Completion.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.AreEqual(RdpSessionState.Cancelled, terminal.State);
        Assert.AreEqual(RdpCancelReason.Shutdown, terminal.CancelReason);
    }

    [TestMethod]
    public async Task FreeException_IsExplicitRetainsModuleOwnershipAndRetryReleases()
    {
        var bridge = new FakeRdpNativeBridge();
        using var login = SecretMaterial.FromString("test-secret");
        var module = RdpNativeModule.Prepare(nativeLibraryPath: null, _ => bridge);
        var session = module.CreateSession(RdpTestFixtures.CreatePlan(), login);
        var expected = new InvalidOperationException("free failed");
        bridge.Session!.FreeException = expected;
        module.Dispose();

        try
        {
            var first = await Assert.ThrowsAsync<RdpBridgeException>(
                () => session.DisposeAsync().AsTask());

            Assert.AreEqual(RdpBridgeFailureKind.Free, first.Kind);
            Assert.AreSame(expected, first.InnerException);
            Assert.AreEqual(1, bridge.Session.FreeCalls);
            Assert.IsFalse(bridge.Session.CallbacksReleased);
            Assert.IsFalse(session.IsDisposed);
            Assert.IsFalse(session.Completion.IsCompleted);

            bridge.Session.FreeException = null;
            await session.DisposeAsync();

            Assert.AreEqual(2, bridge.Session.FreeCalls);
            Assert.IsTrue(bridge.Session.CallbacksReleased);
            Assert.IsTrue(session.IsDisposed);
            Assert.AreEqual(1, bridge.DisposeCalls);
        }
        finally
        {
            bridge.Session.FreeException = null;
            await session.DisposeAsync();
            module.Dispose();
        }
    }

    [TestMethod]
    public async Task StartFailure_IsTerminalAndObservable()
    {
        var fixture = RdpTestFixtures.CreateSession();
        fixture.Native.StartStatus = RdpNativeStatus.ThreadFailed;
        RdpSessionFault? fault = null;
        fixture.Session.Faulted += value => fault = value;

        var exception = Assert.Throws<RdpBridgeException>(fixture.Session.Start);

        Assert.AreEqual(RdpBridgeFailureKind.Start, exception.Kind);
        Assert.IsNotNull(fault);
        var terminal = await fixture.Session.Completion.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.AreEqual(RdpSessionState.Failed, terminal.State);
        await fixture.Session.DisposeAsync();
        Assert.AreEqual(1, fixture.Native.FreeCalls);
    }
}
