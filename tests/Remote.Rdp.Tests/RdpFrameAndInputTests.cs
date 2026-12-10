using Microsoft.VisualStudio.TestTools.UnitTesting;
using Remote.Rdp;
using Remote.Rdp.Native;

namespace Remote.Rdp.Tests;

[TestClass]
public sealed class RdpFrameAndInputTests
{
    [TestMethod]
    public async Task CopyFrame_CopiesFullBgra32FrameIntoCallerBuffer()
    {
        var fixture = RdpTestFixtures.CreateConnectedSession();
        fixture.Native.EmitFrame();
        try
        {
            var destination = new byte[48];

            var result = fixture.Session.CopyFrame(destination, 16);

            Assert.AreEqual(RdpOperationStatus.Ok, result.Status);
            Assert.AreEqual(4, result.Frame!.Value.Width);
            Assert.AreEqual(3, result.Frame.Value.Height);
            Assert.IsTrue(destination.All(value => value == 0xA5));
            Assert.AreEqual(new RdpNativeRect(0, 0, 4, 3), fixture.Native.LastCopyRegion);
            Assert.AreEqual(16, fixture.Native.LastCopyStride);
        }
        finally
        {
            await fixture.Session.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task CopyFrame_ChecksStrideAndLastRowRatherThanHeightTimesStride()
    {
        var fixture = RdpTestFixtures.CreateConnectedSession();
        fixture.Native.EmitFrame();
        try
        {
            Assert.AreEqual(
                RdpOperationStatus.BufferTooSmall,
                fixture.Session.CopyFrame(new byte[19], 12, new RdpPixelRect(0, 0, 2, 2)).Status);
            Assert.AreEqual(0, fixture.Native.CopyFrameCalls);

            Assert.AreEqual(
                RdpOperationStatus.BufferTooSmall,
                fixture.Session.CopyFrame(new byte[20], 7, new RdpPixelRect(0, 0, 2, 2)).Status);
            Assert.AreEqual(0, fixture.Native.CopyFrameCalls);

            var result = fixture.Session.CopyFrame(
                new byte[20],
                12,
                new RdpPixelRect(0, 0, 2, 2));
            Assert.AreEqual(RdpOperationStatus.Ok, result.Status);
            Assert.AreEqual(1, fixture.Native.CopyFrameCalls);
        }
        finally
        {
            await fixture.Session.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task CopyFrame_RejectsOutOfBoundsAndOverflowingRectangles()
    {
        var fixture = RdpTestFixtures.CreateConnectedSession();
        fixture.Native.EmitFrame();
        try
        {
            Assert.AreEqual(
                RdpOperationStatus.InvalidArgument,
                fixture.Session.CopyFrame(
                    new byte[64],
                    16,
                    new RdpPixelRect(3, 0, 2, 1)).Status);
            var overflow = Assert.Throws<ArgumentOutOfRangeException>(
                () => new RdpPixelRect(int.MaxValue, 0, 2, 1));
            Assert.AreEqual("width", overflow.ParamName);
            var negativeY = Assert.Throws<ArgumentOutOfRangeException>(
                () => new RdpPixelRect(0, -1, 1, 1));
            Assert.AreEqual("y", negativeY.ParamName);
            Assert.AreEqual(0, fixture.Native.CopyFrameCalls);
        }
        finally
        {
            await fixture.Session.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task CopyFrame_DropsStaleExpectedGenerationAndSerial()
    {
        var fixture = RdpTestFixtures.CreateConnectedSession();
        fixture.Native.EmitFrame(generation: 2, serial: 3);
        try
        {
            var frame = fixture.Session.LatestFrame!.Value;
            var stale = frame with { Generation = 1 };

            var result = fixture.Session.CopyFrame(
                new byte[48],
                16,
                expectedFrame: stale);

            Assert.AreEqual(RdpOperationStatus.StaleFrame, result.Status);
            Assert.AreEqual(0, fixture.Native.CopyFrameCalls);

            var current = fixture.Session.CopyFrame(
                new byte[48],
                16,
                expectedFrame: frame);
            Assert.AreEqual(RdpOperationStatus.Ok, current.Status);
        }
        finally
        {
            await fixture.Session.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task CopyFrame_ReturnsStaleWhenANewerNativeFrameArrivesDuringCopy()
    {
        var fixture = RdpTestFixtures.CreateConnectedSession();
        fixture.Native.EmitFrame(generation: 1, serial: 1);
        fixture.Native.DuringCopy = () => fixture.Native.EmitFrame(generation: 1, serial: 2);
        try
        {
            var result = fixture.Session.CopyFrame(new byte[48], 16);

            Assert.AreEqual(RdpOperationStatus.StaleFrame, result.Status);
            Assert.AreEqual(2UL, fixture.Session.LatestFrame!.Value.Serial);
        }
        finally
        {
            await fixture.Session.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task FrameMetadata_DropsLateGenerationsAndDuplicates()
    {
        var fixture = RdpTestFixtures.CreateConnectedSession();
        var frames = new List<RdpFrameInfo>();
        fixture.Session.FrameUpdated += frames.Add;
        try
        {
            fixture.Native.EmitFrame(generation: 2, serial: 1);
            fixture.Native.EmitFrame(generation: 1, serial: 9);
            fixture.Native.EmitFrame(generation: 2, serial: 1);
            fixture.Native.EmitFrame(generation: 2, serial: 2);

            Assert.AreEqual(2, frames.Count);
            Assert.AreEqual(1UL, frames[0].Serial);
            Assert.AreEqual(2UL, frames[1].Serial);
            Assert.AreEqual(2UL, fixture.Session.LatestFrame!.Value.Serial);
        }
        finally
        {
            await fixture.Session.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task InvalidFrameFormat_BecomesObservableTerminalFailure()
    {
        var fixture = RdpTestFixtures.CreateConnectedSession();
        RdpSessionFault? fault = null;
        fixture.Session.Faulted += value => fault = value;
        try
        {
            fixture.Native.EmitFrame(format: 99);

            var terminal = await fixture.Session.Completion.WaitAsync(TimeSpan.FromSeconds(1));
            Assert.AreEqual(RdpSessionState.Failed, terminal.State);
            Assert.IsNotNull(terminal.Failure);
            Assert.IsNotNull(fault);
        }
        finally
        {
            await fixture.Session.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task CopyBeforeStartAndAfterClose_ReturnExplicitStatuses()
    {
        var fixture = RdpTestFixtures.CreateSession();

        Assert.AreEqual(
            RdpOperationStatus.NotStarted,
            fixture.Session.CopyFrame(new byte[48], 16).Status);

        await fixture.Session.DisposeAsync();
        Assert.AreEqual(
            RdpOperationStatus.Disposed,
            fixture.Session.CopyFrame(new byte[48], 16).Status);
    }

    [TestMethod]
    public async Task QueueInput_MapsNotStartedNotConnectedQueueFullCancelledAndDisposed()
    {
        var fixture = RdpTestFixtures.CreateSession();
        var keyboard = RdpInputEvent.Keyboard(0x1E, RdpKeyboardFlags.None);
        try
        {
            Assert.AreEqual(RdpOperationStatus.NotStarted, fixture.Session.QueueInput(keyboard));
            fixture.Session.Start();
            Assert.AreEqual(RdpOperationStatus.NotConnected, fixture.Session.QueueInput(keyboard));

            fixture.Native.EmitConnected();
            fixture.Native.QueueInputStatus = RdpNativeStatus.QueueFull;
            Assert.AreEqual(RdpOperationStatus.QueueFull, fixture.Session.QueueInput(keyboard));

            fixture.Session.Cancel(RdpCancelReason.User);
            Assert.AreEqual(RdpOperationStatus.Cancelled, fixture.Session.QueueInput(keyboard));

            fixture.Native.EmitStatus(
                (uint)RdpNativeConnectionState.Cancelled,
                (uint)RdpCancelReason.User,
                16,
                null);
            Assert.AreEqual(RdpOperationStatus.Cancelled, fixture.Session.QueueInput(keyboard));
        }
        finally
        {
            await fixture.Session.DisposeAsync();
        }

        Assert.AreEqual(RdpOperationStatus.Disposed, fixture.Session.QueueInput(keyboard));
    }

    [TestMethod]
    public async Task QueueInput_UsesLatestFrameForPointerBounds()
    {
        var fixture = RdpTestFixtures.CreateConnectedSession();
        try
        {
            Assert.AreEqual(
                RdpOperationStatus.NotConnected,
                fixture.Session.QueueInput(
                    RdpInputEvent.Mouse(1, 1, RdpMouseFlags.Move)));

            fixture.Native.EmitFrame(width: 4, height: 3);
            Assert.AreEqual(
                RdpOperationStatus.Ok,
                fixture.Session.QueueInput(
                    RdpInputEvent.Mouse(3, 2, RdpMouseFlags.Move)));
            Assert.AreEqual(
                RdpOperationStatus.InvalidArgument,
                fixture.Session.QueueInput(
                    RdpInputEvent.Mouse(4, 2, RdpMouseFlags.Move)));
            Assert.AreEqual(
                RdpOperationStatus.InvalidArgument,
                fixture.Session.QueueInput(
                    RdpInputEvent.Mouse(1, 3, RdpMouseFlags.Move)));
            Assert.AreEqual(new RdpNativeInputEvent(RdpInputType.Mouse, 0x0800, 0, 3, 2), fixture.Native.LastInput);
        }
        finally
        {
            await fixture.Session.DisposeAsync();
        }
    }

    [TestMethod]
    public void InputFactories_EnforceFlagsCodesAndPositions()
    {
        var keyboard = RdpInputEvent.Keyboard(
            0x53,
            RdpKeyboardFlags.Extended | RdpKeyboardFlags.Release);
        Assert.AreEqual(0x8100, keyboard.Flags);

        Assert.Throws<ArgumentException>(
            () => RdpInputEvent.Keyboard(1, (RdpKeyboardFlags)0x0001));
        Assert.Throws<ArgumentOutOfRangeException>(
            () => RdpInputEvent.Keyboard(256, RdpKeyboardFlags.None));
        Assert.Throws<ArgumentOutOfRangeException>(
            () => RdpInputEvent.Unicode(65536, RdpKeyboardFlags.None));
        Assert.Throws<ArgumentException>(
            () => RdpInputEvent.ExtendedMouse(1, 1, (RdpExtendedMouseFlags)0x0004));
        Assert.Throws<ArgumentException>(
            () => RdpInputEvent.FocusIn((RdpToggleFlags)0x0010));
        Assert.Throws<ArgumentOutOfRangeException>(
            () => RdpInputEvent.Mouse(-1, 0, RdpMouseFlags.Move));
        Assert.Throws<ArgumentOutOfRangeException>(
            () => RdpInputEvent.Mouse(65536, 0, RdpMouseFlags.Move));
    }
}
