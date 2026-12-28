using System.Buffers.Binary;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.Rdp;
using NestDeck.Rdp.Tests.Fakes;
using NestDeck.Protocols.Rdp.Graphics;
using NestDeck.Protocols.Rdp;
using NestDeck.Protocols.Rdp.Channels;

namespace NestDeck.Rdp.Tests;

[TestClass]
public sealed class RdpFrameAndInputTests
{
    [TestMethod]
    public async Task DriveRedirection_AnnouncesNestDeckAsClientName()
    {
        var sent = new List<byte[]>();
        var channel = new RdpdrChannel(packet =>
        {
            sent.Add(packet);
            return Task.CompletedTask;
        }, []);

        // Server announce, protocol version 1.12, client ID 1.
        await channel.ProcessAsync([0x72, 0x44, 0x6E, 0x49, 1, 0, 12, 0, 1, 0, 0, 0]);

        var namePacket = sent[1];
        Assert.AreEqual((ushort)0x434E, BinaryPrimitives.ReadUInt16LittleEndian(namePacket.AsSpan(2)));
        Assert.AreEqual("NestDeck\0", System.Text.Encoding.Unicode.GetString(namePacket.AsSpan(16)));
    }

    [TestMethod]
    public async Task Dispose_DetachesBorrowedDesktopPixelsFromConnection()
    {
        var connection = new RdpConnection(new RdpConnectOptions(
            "127.0.0.1", 3389, "simulation", "", "", 1920, 1080, 32, null, "127.0.0.1", []));
        var initial = connection.Framebuffer;
        var pixels = new byte[1920 * 1080 * 4];
        connection.ApplyGraphicsFrame(new RdpGfxFrame
        {
            Pixels = pixels, Width = 1920, Height = 1080, Stride = 1920 * 4, W = 1920, H = 1080
        });
        Assert.AreSame(pixels, connection.Framebuffer.Bgra);

        await connection.DisposeAsync();

        Assert.AreSame(initial, connection.Framebuffer);
    }

    [TestMethod]
    public async Task GraphicsFrames_ShareOutputAndProtectConcurrentCopies()
    {
        using var graphics = new SimulationGraphics(2, 1);
        await using var connection = new RdpConnection(new RdpConnectOptions(
            "127.0.0.1", 3389, "simulation", "", "", 2, 1, 32, null, "127.0.0.1", []));
        var published = 0;
        connection.FrameUpdated += () => published++;
        Exception? failure = null;
        await using var channel = new RdpGfxChannel(graphics, connection.ApplyGraphicsFrame, connection.PublishGraphicsFrame,
            exception => failure = exception, CancellationToken.None, connection.GraphicsSurfaceGate);
        await channel.OnOpenAsync();
        await channel.OnMessageAsync([0xe0, 4, 19, 0, 0, 0, 20, 0, 0, 0, 4, 0, 8, 0, 4, 0, 0, 0, 2, 0, 0, 0]);

        var reset = new byte[2 + 8 + 332];
        reset[0] = 0xe0;
        reset[1] = 4;
        reset[2] = 14;
        BinaryPrimitives.WriteInt32LittleEndian(reset.AsSpan(6), 340);
        BinaryPrimitives.WriteInt32LittleEndian(reset.AsSpan(10), 2);
        BinaryPrimitives.WriteInt32LittleEndian(reset.AsSpan(14), 1);
        await channel.OnMessageAsync(reset);
        Assert.AreSame(graphics.Output, connection.Framebuffer.Bgra);
        Assert.AreEqual(1, published);

        var destination = new byte[8];
        Assert.IsFalse(connection.CopyFrame(destination, 8, 2, 1, full: true).SizeChanged);
        CollectionAssert.AreEqual(new byte[] { 0, 0, 0, 255, 0, 0, 0, 255 }, destination);

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writer = Task.Run(async () =>
        {
            lock (connection.GraphicsSurfaceGate)
            {
                graphics.Output[0] = 42;
                entered.SetResult();
                release.Task.GetAwaiter().GetResult();
                graphics.Output[4] = 42;
                connection.Framebuffer.MarkGraphicsFrame(new RdpGfxFrame
                {
                    Pixels = graphics.Output, Width = 2, Height = 1, Stride = 8, W = 2, H = 1
                });
            }
            await Task.CompletedTask;
        });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var reader = Task.Run(() => connection.CopyFrame(destination, 8, 2, 1, full: true));
        try
        {
            await Task.Delay(30);
            Assert.IsFalse(reader.IsCompleted, "The reader escaped while a shared frame was only partially decoded.");
        }
        finally
        {
            release.SetResult();
        }
        await Task.WhenAll(writer, reader);
        Assert.AreEqual(42, destination[0]);
        Assert.AreEqual(42, destination[4]);

        BinaryPrimitives.WriteInt32LittleEndian(reset.AsSpan(10), 3);
        await channel.OnMessageAsync(reset);
        Assert.IsTrue(connection.CopyFrame(destination, 8, 2, 1, full: false).SizeChanged);
        Assert.AreSame(graphics.Output, connection.Framebuffer.Bgra);
        Assert.AreEqual(12, connection.Framebuffer.Bgra.Length);
        Assert.IsNull(failure);
    }

    [TestMethod]
    public void FrameDispatch_DoesNotAllocateForMulticastHandlers()
    {
        var invocations = 0;
        Action<RdpFrameInfo> handler = _ => invocations++;
        var handlers = handler + handler;
        var frame = new RdpFrameInfo(2, 1, 8, 1, 1, null);

        for (var index = 0; index < 1_000; index++)
        {
            RdpSession.DispatchFrame(handlers, frame);
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var index = 0; index < 10_000; index++)
        {
            RdpSession.DispatchFrame(handlers, frame);
        }

        Assert.AreEqual(0, GC.GetAllocatedBytesForCurrentThread() - before);
        Assert.AreEqual(22_000, invocations);
    }

    private sealed class SimulationGraphics(int width, int height) : IRdpGfxBackend
    {
        private readonly ManagedRdpGfx _graphics = new(width, height);
        public byte[] Output => _graphics.Output;
        public void Open() { _graphics.Open(); while (_graphics.ReadResponse() is not null) { } }
        public void Feed(byte[] message) => _graphics.Feed(message);
        public bool TryGetFrame(out RdpGfxFrame frame) => _graphics.TryGetFrame(out frame);
        public byte[]? ReadResponse() { while (_graphics.ReadResponse() is not null) { } return null; }
        public void Dispose() => _graphics.Dispose();
    }

    [TestMethod]
    public void GraphicsReset_ReusesMatchingBufferAndClearsPreviousDesktop()
    {
        using var graphics = new ManagedRdpGfx(2, 1);
        graphics.Open();
        // Single uncompressed ZGFX segment containing a capabilities confirmation.
        graphics.Feed([0xe0, 4, 19, 0, 0, 0, 20, 0, 0, 0, 4, 0, 8, 0, 4, 0, 0, 0, 2, 0, 0, 0]);
        var original = graphics.Output;
        Array.Fill(original, (byte)123);

        var reset = new byte[2 + 8 + 332];
        reset[0] = 0xe0;
        reset[1] = 4;
        reset[2] = 14; // RESETGRAPHICS
        BinaryPrimitives.WriteInt32LittleEndian(reset.AsSpan(6), 340);
        BinaryPrimitives.WriteInt32LittleEndian(reset.AsSpan(10), 2);
        BinaryPrimitives.WriteInt32LittleEndian(reset.AsSpan(14), 1);
        graphics.Feed(reset);

        Assert.IsTrue(graphics.TryGetFrame(out _));
        Assert.AreSame(original, graphics.Output);
        CollectionAssert.AreEqual(new byte[] { 0, 0, 0, 255, 0, 0, 0, 255 }, original);

        BinaryPrimitives.WriteInt32LittleEndian(reset.AsSpan(10), 3);
        graphics.Feed(reset);
        Assert.IsTrue(graphics.TryGetFrame(out var resized));
        Assert.AreEqual(3, resized.Width);
        Assert.AreEqual(12, graphics.Output.Length);
    }

    [TestMethod]
    public async Task Cancel_ReleasesLastFrameBeforeTabDisposal()
    {
        await using var fixture = await RdpTestFixtures.CreateConnectedSessionAsync();
        await RaiseFrameAsync(fixture, 4, 3, 0xA5);

        fixture.Session.Cancel(RdpCancelReason.User);

        Assert.IsNull(fixture.Session.LatestFrame);
    }

    [TestMethod]
    public async Task HiddenDisplay_ReleasesFrameCopyAndRestoresOnNextFullUpdate()
    {
        await using var fixture = await RdpTestFixtures.CreateConnectedSessionAsync();
        await RaiseFrameAsync(fixture, 4, 3, 0xA5);
        Assert.IsTrue(fixture.Session.HasFrameBuffer);

        await fixture.Session.SetDisplayUpdatesAsync(false);

        Assert.IsFalse(fixture.Session.HasFrameBuffer);
        Assert.IsNull(fixture.Session.LatestFrame);
        Assert.IsFalse(fixture.Managed.DisplayUpdatesVisible);

        var copyCalls = fixture.Managed.CopyCalls;
        fixture.Managed.SetFrame(4, 3, 0x5A);
        await Task.Delay(50);
        Assert.AreEqual(copyCalls, fixture.Managed.CopyCalls);

        await fixture.Session.SetDisplayUpdatesAsync(true);
        Assert.IsTrue(fixture.Managed.DisplayUpdatesVisible);
        await RaiseFrameAsync(fixture, 4, 3, 0x3C);

        Assert.IsTrue(fixture.Session.HasFrameBuffer);
        var destination = new byte[4 * 3 * 4];
        Assert.AreEqual(RdpOperationStatus.Ok, fixture.Session.CopyFrame(destination, 16).Status);
        Assert.IsTrue(destination.All(value => value == 0x3C));
    }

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
    public async Task ZeroFrameSize_BecomesObservableTerminalFailure()
    {
        await using var fixture =
            await RdpTestFixtures.CreateConnectedSessionAsync();
        var faulted = new TaskCompletionSource<RdpSessionFault>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Session.Faulted += value => faulted.TrySetResult(value);

        fixture.Managed.SetFrameDimensionsForValidation(0, 0);

        var terminal = await fixture.Session.Completion
            .WaitAsync(TimeSpan.FromSeconds(5));
        var fault = await faulted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(RdpSessionState.Failed, terminal.State);
        Assert.IsNotNull(terminal.Failure);
        Assert.IsNotNull(fault);
    }

    [TestMethod]
    public async Task InvalidFrameSize_BecomesObservableTerminalFailure()
    {
        await using var fixture =
            await RdpTestFixtures.CreateConnectedSessionAsync();
        var faulted = new TaskCompletionSource<RdpSessionFault>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Session.Faulted += value => faulted.TrySetResult(value);

        fixture.Managed.SetFrameDimensionsForValidation(0, 8192);

        var terminal = await fixture.Session.Completion
            .WaitAsync(TimeSpan.FromSeconds(5));
        var fault = await faulted.Task.WaitAsync(TimeSpan.FromSeconds(5));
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
