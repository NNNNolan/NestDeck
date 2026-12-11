using Microsoft.VisualStudio.TestTools.UnitTesting;
using Remote.Rdp;
using Remote.Rdp.Tests.Fakes;

namespace Remote.Rdp.Tests;

[TestClass]
public sealed class RdpFrameAndInputTests
{
    [TestMethod]
    public async Task CopyFrame_CopiesFullBgra32FrameIntoCallerBuffer()
    {
        await using var fixture =
            await RdpTestFixtures.CreateConnectedSessionAsync();
        var frame = await RaiseFrameAsync(fixture, 4, 3, 0xA5);
        var destination = new byte[48];

        var result = fixture.Session.CopyFrame(destination, 16);

        Assert.AreEqual(RdpOperationStatus.Ok, result.Status);
        Assert.AreEqual(frame with { DirtyRegion = result.Frame!.Value.DirtyRegion }, result.Frame);
        Assert.AreEqual(4, result.Frame!.Value.Width);
        Assert.AreEqual(3, result.Frame.Value.Height);
        Assert.IsTrue(destination.All(value => value == 0xA5));
    }

    [TestMethod]
    public async Task CopyFrame_ChecksStrideAndLastRowRatherThanHeightTimesStride()
    {
        await using var fixture =
            await RdpTestFixtures.CreateConnectedSessionAsync();
        await RaiseFrameAsync(fixture, 4, 3, 0xA5);

        Assert.AreEqual(
            RdpOperationStatus.BufferTooSmall,
            fixture.Session.CopyFrame(
                new byte[19],
                12,
                new RdpPixelRect(0, 0, 2, 2)).Status);
        Assert.AreEqual(
            RdpOperationStatus.BufferTooSmall,
            fixture.Session.CopyFrame(
                new byte[20],
                7,
                new RdpPixelRect(0, 0, 2, 2)).Status);
        Assert.AreEqual(
            RdpOperationStatus.Ok,
            fixture.Session.CopyFrame(
                new byte[20],
                12,
                new RdpPixelRect(0, 0, 2, 2)).Status);
    }

    [TestMethod]
    public async Task CopyFrame_RejectsOutOfBoundsAndOverflowingRectangles()
    {
        await using var fixture =
            await RdpTestFixtures.CreateConnectedSessionAsync();
        await RaiseFrameAsync(fixture, 4, 3, 0xA5);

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
    }

    [TestMethod]
    public async Task CopyFrame_DropsStaleExpectedGenerationAndSerial()
    {
        await using var fixture =
            await RdpTestFixtures.CreateConnectedSessionAsync();
        await RaiseFrameAsync(fixture, 4, 3, 0xA5);
        var frame = fixture.Session.LatestFrame!.Value;
        var stale = frame with { Serial = frame.Serial - 1 };

        Assert.AreEqual(
            RdpOperationStatus.StaleFrame,
            fixture.Session.CopyFrame(
                new byte[48],
                16,
                expectedFrame: stale).Status);
        Assert.AreEqual(
            RdpOperationStatus.Ok,
            fixture.Session.CopyFrame(
                new byte[48],
                16,
                expectedFrame: frame).Status);
    }

    [TestMethod]
    public async Task FrameMetadata_IncrementsSerialAndReplacesTheBufferOnResize()
    {
        await using var fixture =
            await RdpTestFixtures.CreateConnectedSessionAsync();
        var first = await RaiseFrameAsync(fixture, 4, 3, 0x11);
        var second = await RaiseFrameAsync(fixture, 6, 5, 0x22);

        Assert.AreEqual(first.Generation + 1, second.Generation);
        Assert.AreEqual(first.Serial + 1, second.Serial);
        Assert.AreEqual(6, fixture.Session.LatestFrame!.Value.Width);
        Assert.AreEqual(5, fixture.Session.LatestFrame.Value.Height);
        Assert.AreEqual(24, fixture.Session.LatestFrame.Value.Stride);
        var destination = new byte[120];
        Assert.AreEqual(
            RdpOperationStatus.Ok,
            fixture.Session.CopyFrame(destination, 24).Status);
        Assert.IsTrue(destination.All(value => value == 0x22));
    }

    [TestMethod]
    public async Task CopyFrame_ConcurrentFrameUpdatesReturnOneConsistentSnapshot()
    {
        await using var fixture =
            await RdpTestFixtures.CreateConnectedSessionAsync();
        await RaiseFrameAsync(fixture, 8, 6, 0x11);
        var producer = Task.Run(() =>
        {
            for (var index = 0; index < 200; index++)
            {
                fixture.Managed.SetFrame(
                    8,
                    6,
                    index % 2 == 0 ? (byte)0x22 : (byte)0x33);
            }
        });

        for (var index = 0; index < 400; index++)
        {
            var destination = new byte[8 * 6 * 4];
            var result = fixture.Session.CopyFrame(destination, 8 * 4);

            Assert.AreEqual(RdpOperationStatus.Ok, result.Status);
            var pixel = destination[0];
            Assert.IsTrue(
                destination.All(value => value == pixel),
                "CopyFrame returned a partially updated buffer.");
        }

        await producer.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [TestMethod]
    public async Task InvalidFrameSize_BecomesObservableTerminalFailure()
    {
        await using var fixture =
            await RdpTestFixtures.CreateConnectedSessionAsync();
        RdpSessionFault? fault = null;
        var faulted = new TaskCompletionSource<RdpSessionFault>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Session.Faulted += value => faulted.TrySetResult(value);

        fixture.Managed.SetFrame(0, 0);

        var terminal = await fixture.Session.Completion
            .WaitAsync(TimeSpan.FromSeconds(5));
        fault = await faulted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(RdpSessionState.Failed, terminal.State);
        Assert.IsNotNull(terminal.Failure);
        Assert.IsNotNull(fault);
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
    public async Task QueueInput_MapsNotStartedNotConnectedCancelledAndDisposed()
    {
        var entered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = new FakeRdpManagedSessionFactory();
        factory.ConnectHandler = async (_, _, cancellationToken) =>
        {
            entered.TrySetResult();
            await release.Task
                .WaitAsync(cancellationToken)
                .ConfigureAwait(false);
            return factory.CreateConnection();
        };
        var fixture = RdpTestFixtures.CreateSession(factory: factory);
        var keyboard = RdpInputEvent.Keyboard(0x1E, RdpKeyboardFlags.None);
        try
        {
            Assert.AreEqual(
                RdpOperationStatus.NotStarted,
                fixture.Session.QueueInput(keyboard));
            fixture.Session.Start();
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.AreEqual(RdpSessionState.Connecting, fixture.Session.State);
            Assert.AreEqual(
                RdpOperationStatus.NotConnected,
                fixture.Session.QueueInput(keyboard));

            release.TrySetResult();
            await fixture.WaitForStateAsync(RdpSessionState.Connected);
            Assert.AreEqual(
                RdpOperationStatus.Ok,
                fixture.Session.QueueInput(keyboard));
            await fixture.Managed.WaitForInputEventsAsync(1);

            fixture.Session.Cancel(RdpCancelReason.User);
            Assert.AreEqual(
                RdpOperationStatus.Cancelled,
                fixture.Session.QueueInput(keyboard));
        }
        finally
        {
            release.TrySetResult();
            await fixture.Session.DisposeAsync();
        }

        Assert.AreEqual(
            RdpOperationStatus.Disposed,
            fixture.Session.QueueInput(keyboard));
    }

    [TestMethod]
    public async Task QueueInput_UsesLatestFrameForPointerBounds()
    {
        await using var fixture =
            await RdpTestFixtures.CreateConnectedSessionAsync();
        await WaitForInitialFrameAsync(fixture);
        Assert.AreEqual(
            RdpOperationStatus.InvalidArgument,
            fixture.Session.QueueInput(
                RdpInputEvent.Mouse(4, 2, RdpMouseFlags.Move)));

        await RaiseFrameAsync(fixture, 6, 5, 0xA5);
        Assert.AreEqual(
            RdpOperationStatus.Ok,
            fixture.Session.QueueInput(
                RdpInputEvent.Mouse(5, 4, RdpMouseFlags.Move)));
        Assert.AreEqual(
            RdpOperationStatus.InvalidArgument,
            fixture.Session.QueueInput(
                RdpInputEvent.Mouse(6, 4, RdpMouseFlags.Move)));
        Assert.AreEqual(
            RdpOperationStatus.InvalidArgument,
            fixture.Session.QueueInput(
                RdpInputEvent.Mouse(5, 5, RdpMouseFlags.Move)));
        await fixture.Managed.WaitForInputEventsAsync(1);
        Assert.AreEqual(
            ((uint)RdpMouseFlags.Move, 5u, 4u),
            fixture.Managed.MouseEvents[0]);
    }

    [TestMethod]
    public async Task QueueInput_MapsKeyboardUnicodeAndExtendedMouseEvents()
    {
        await using var fixture =
            await RdpTestFixtures.CreateConnectedSessionAsync();
        await RaiseFrameAsync(fixture, 4, 3, 0xA5);

        Assert.AreEqual(
            RdpOperationStatus.Ok,
            fixture.Session.QueueInput(
                RdpInputEvent.Keyboard(
                    0x53,
                    RdpKeyboardFlags.Extended | RdpKeyboardFlags.Release)));
        Assert.AreEqual(
            RdpOperationStatus.Ok,
            fixture.Session.QueueInput(
                RdpInputEvent.Unicode('中', RdpKeyboardFlags.None)));
        Assert.AreEqual(
            RdpOperationStatus.Ok,
            fixture.Session.QueueInput(
                RdpInputEvent.Unicode('中', RdpKeyboardFlags.Release)));
        Assert.AreEqual(
            RdpOperationStatus.Ok,
            fixture.Session.QueueInput(
                RdpInputEvent.ExtendedMouse(
                    2,
                    1,
                    RdpExtendedMouseFlags.Button1 |
                    RdpExtendedMouseFlags.Button2 |
                    RdpExtendedMouseFlags.Down)));

        await fixture.Managed.WaitForInputEventsAsync(4);
        Assert.AreEqual((0x153u, false), fixture.Managed.Keys.Single());
        Assert.AreEqual(2, fixture.Managed.UnicodeKeys.Count);
        Assert.AreEqual((0x4E2Du, true), fixture.Managed.UnicodeKeys[0]);
        Assert.AreEqual((0x4E2Du, false), fixture.Managed.UnicodeKeys[1]);
        Assert.AreEqual(
            ((uint)RdpExtendedMouseFlags.Button1 |
             (uint)RdpExtendedMouseFlags.Button2 |
             (uint)RdpExtendedMouseFlags.Down, 2u, 1u),
            fixture.Managed.ExtendedMouseEvents.Single());
        Assert.AreEqual(0, fixture.Managed.MouseEvents.Count);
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

    private static async Task<RdpFrameInfo> RaiseFrameAsync(
        RdpSessionFixture fixture,
        int width,
        int height,
        byte pixel)
    {
        var initial = await WaitForInitialFrameAsync(fixture);
        var completion = new TaskCompletionSource<RdpFrameInfo>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        void OnFrame(RdpFrameInfo frame)
        {
            if (frame.Serial > initial.Serial)
            {
                completion.TrySetResult(frame);
            }
        }

        fixture.Session.FrameUpdated += OnFrame;
        try
        {
            fixture.Managed.SetFrame(width, height, pixel);
            return await completion.Task
                .WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            fixture.Session.FrameUpdated -= OnFrame;
        }
    }

    private static async Task<RdpFrameInfo> WaitForInitialFrameAsync(
        RdpSessionFixture fixture)
    {
        using var cancellation = new CancellationTokenSource(
            TimeSpan.FromSeconds(5));
        while (true)
        {
            if (fixture.Session.LatestFrame is { } frame)
            {
                return frame;
            }

            await Task.Delay(10, cancellation.Token);
        }
    }
}
