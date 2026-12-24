using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.Core.Connections;
using NestDeck.Core.Hosts;
using NestDeck.Terminal;
using NestDeck.Terminal.Serial;

namespace NestDeck.Services.Tests.Connections;

[TestClass]
public sealed class SerialTerminalTests
{
    [TestMethod]
    public void LineDiscipline_ReceiveHandlesSplitCrLfBareLfAndBareCr()
    {
        var discipline = new SerialLineDiscipline(new SerialOptions
        {
            ImplicitCr = true,
            ImplicitLf = true
        });

        CollectionAssert.AreEqual(
            new byte[] { (byte)'a', 0x0D, 0x0A },
            discipline.Receive("a\r"u8.ToArray()).ToArray());
        CollectionAssert.AreEqual(
            new byte[] { (byte)'b' },
            discipline.Receive("\nb"u8.ToArray()).ToArray());
        CollectionAssert.AreEqual(
            new byte[] { (byte)'x', 0x0D, 0x0A, (byte)'y' },
            discipline.Receive("x\ny"u8.ToArray()).ToArray());
        CollectionAssert.AreEqual(
            new byte[] { (byte)'c', 0x0D, 0x0A, (byte)'d' },
            discipline.Receive("c\rd"u8.ToArray()).ToArray());
    }

    [TestMethod]
    public void LineDiscipline_TransmitAppliesConfiguredNewlineMode()
    {
        var lf = new SerialLineDiscipline(new SerialOptions
        {
            EnterMode = SerialEnterMode.Lf
        });
        CollectionAssert.AreEqual(
            new byte[] { (byte)'a', 0x0A, (byte)'b', 0x0A, (byte)'c' },
            lf.Transmit("a\r\nb\rc"u8.ToArray()).ToArray());

        var crLf = new SerialLineDiscipline(new SerialOptions
        {
            EnterMode = SerialEnterMode.CrLf
        });
        CollectionAssert.AreEqual(
            new byte[] { (byte)'a', 0x0D, 0x0A },
            crLf.Transmit("a\r"u8.ToArray()).ToArray());
        CollectionAssert.AreEqual(
            new byte[] { (byte)'b' },
            crLf.Transmit("\nb"u8.ToArray()).ToArray());

        var cr = new SerialLineDiscipline(new SerialOptions
        {
            EnterMode = SerialEnterMode.Cr
        });
        CollectionAssert.AreEqual(
            "a\rb"u8.ToArray(),
            cr.Transmit("a\rb"u8.ToArray()).ToArray());
    }

    [TestMethod]
    public void LineDiscipline_IsCompactAndRendersIntoCallerBuffers()
    {
        Assert.IsTrue(Unsafe.SizeOf<SerialLineDiscipline>() <= 16);

        var discipline = new SerialLineDiscipline(new SerialOptions
        {
            ImplicitCr = true,
            ImplicitLf = true,
            EnterMode = SerialEnterMode.CrLf
        });
        Span<byte> received = stackalloc byte[discipline.GetMaxReceiveLength(3)];
        int receiveLength = discipline.Receive("\r\r\r"u8, received);
        CollectionAssert.AreEqual(
            new byte[] { 0x0D, 0x0A, 0x0D, 0x0A, 0x0D, 0x0A },
            received[..receiveLength].ToArray());

        Span<byte> transmitted = stackalloc byte[discipline.GetMaxTransmitLength(1)];
        int transmitLength = discipline.Transmit("\r"u8, transmitted);
        CollectionAssert.AreEqual(
            new byte[] { 0x0D, 0x0A },
            transmitted[..transmitLength].ToArray());
    }

    [TestMethod]
    public void LocalEcho_RendersIntoCallerBuffer()
    {
        var echo = new LocalEchoRenderer();
        Span<byte> output = stackalloc byte[LocalEchoRenderer.GetMaxOutputLength(3)];

        int length = echo.Render("你"u8, output);
        CollectionAssert.AreEqual("你"u8.ToArray(), output[..length].ToArray());

        length = echo.Render(new byte[] { 0x7F }, output);
        CollectionAssert.AreEqual(
            new byte[] { 0x08, 0x08, (byte)' ', (byte)' ', 0x08, 0x08 },
            output[..length].ToArray());
    }

    [TestMethod]
    public async Task Session_ReadsNormalizedInputWritesEscapedPayloadAndEchoesLocally()
    {
        var port = new FakeSerialPortHandle("COM9")
        {
            DtrEnable = true,
            RtsEnable = true
        };
        port.Enqueue("hi\r"u8.ToArray());
        await using var session = SerialSession.ConnectWithHandle(
            port,
            new SerialOptions
            {
                LocalEcho = true,
                EnterMode = SerialEnterMode.CrLf,
                ImplicitLf = true,
                Dtr = true,
                Rts = true
            });

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var buffer = new byte[32];
        var read = await session.ReadAsync(buffer, timeout.Token);
        CollectionAssert.AreEqual(
            "hi\r\n"u8.ToArray(),
            buffer.AsSpan(0, read).ToArray());

        await session.WriteAsync("x\r"u8.ToArray(), timeout.Token);
        read = await session.ReadAsync(buffer, timeout.Token);
        CollectionAssert.AreEqual(
            "x\r\n"u8.ToArray(),
            buffer.AsSpan(0, read).ToArray());
        CollectionAssert.AreEqual(
            "x\r\n"u8.ToArray(),
            port.WrittenBytes());

        Assert.IsTrue(await session.ToggleAsync(SerialControlLine.Dtr, timeout.Token));
        Assert.IsFalse(port.DtrEnable);
        Assert.IsTrue(await session.ToggleAsync(SerialControlLine.Rts, timeout.Token));
        Assert.IsFalse(port.RtsEnable);
    }

    [TestMethod]
    public async Task Session_BreakPulsesLineAndRejectsUnavailableRtsControl()
    {
        var port = new FakeSerialPortHandle("COM10")
        {
            CanControlRts = false,
            RtsEnable = true
        };
        await using var session = SerialSession.ConnectWithHandle(
            port,
            new SerialOptions());

        Assert.IsTrue(await session.SendBreakAsync());
        Assert.AreEqual(1, port.BreakOnCount);
        Assert.AreEqual(1, port.BreakOffCount);
        Assert.IsFalse(await session.PulseAsync(SerialControlLine.Rts));
        Assert.IsFalse(await session.ToggleAsync(SerialControlLine.Rts));
        Assert.IsTrue(port.RtsEnable);
    }

    [TestMethod]
    [DataRow("eof")]
    [DataRow("unplugged")]
    [DataRow("closed")]
    [DataRow("access-lost")]
    public async Task Session_EndOfInputDrainsBufferedBytesAndReleasesPort(string reason)
    {
        var port = new FakeSerialPortHandle("COM11");
        port.Enqueue("ok"u8);
        await using var session = SerialSession.ConnectWithHandle(port, new SerialOptions());
        port.EndInput(reason switch
        {
            "unplugged" => new IOException("Device unplugged"),
            "closed" => new InvalidOperationException("The port is closed"),
            "access-lost" => new UnauthorizedAccessException(),
            _ => null
        });

        var buffer = new byte[1];
        var timeout = TimeSpan.FromSeconds(2);
        Assert.AreEqual(1, await session.ReadAsync(buffer).AsTask().WaitAsync(timeout));
        Assert.AreEqual((byte)'o', buffer[0]);
        Assert.AreEqual(1, await session.ReadAsync(buffer).AsTask().WaitAsync(timeout));
        Assert.AreEqual((byte)'k', buffer[0]);
        Assert.AreEqual(0, await session.ReadAsync(buffer).AsTask().WaitAsync(timeout));
        Assert.IsFalse(session.IsConnected);
        Assert.AreEqual(1, port.DisposeCount);
    }

    [TestMethod]
    public async Task Session_ReopenSamePortAfterDisconnectStartsWithFreshLineState()
    {
        const string name = "COM11";
        var options = new SerialOptions
        {
            ImplicitLf = true,
            EnterMode = SerialEnterMode.CrLf
        };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var first = new FakeSerialPortHandle(name);
        first.Enqueue("a\r"u8);
        var buffer = new byte[8];
        await using (var session = await SerialSession.ConnectAsync(
            name, options, (_, _) => first, timeout.Token))
        {
            var read = await session.ReadAsync(buffer, timeout.Token);
            CollectionAssert.AreEqual("a\r\n"u8.ToArray(), buffer[..read]);
            await session.WriteAsync("b\r"u8.ToArray(), timeout.Token);
            first.EndInput(new IOException("Device unplugged"));
            Assert.AreEqual(0, await session.ReadAsync(buffer, timeout.Token));
        }

        Assert.AreEqual(1, first.DisposeCount);
        var second = new FakeSerialPortHandle(name);
        second.Enqueue("\nc"u8);
        await using var reopened = await SerialSession.ConnectAsync(
            name, options, (_, _) => second, timeout.Token);
        var received = await reopened.ReadAsync(buffer, timeout.Token);
        CollectionAssert.AreEqual("\nc"u8.ToArray(), buffer[..received]);
        await reopened.WriteAsync("\nd"u8.ToArray(), timeout.Token);
        CollectionAssert.AreEqual("\nd"u8.ToArray(), second.WrittenBytes());
        CollectionAssert.AreEqual("b\r\n"u8.ToArray(), first.WrittenBytes());
    }

    [TestMethod]
    public async Task Session_DisposeRestoresBreakAndCancelsQueuedSignalBeforeReleasingPort()
    {
        var port = new FakeSerialPortHandle("COM11");
        var session = SerialSession.ConnectWithHandle(port, new SerialOptions());
        var sending = session.SendBreakAsync();
        var queued = session.ToggleAsync(SerialControlLine.Dtr);
        Assert.AreEqual(1, port.BreakOnCount);

        await session.DisposeAsync();

        Assert.IsFalse(await sending);
        Assert.IsFalse(await queued);
        Assert.AreEqual(1, port.BreakOffCount);
        Assert.IsFalse(port.DtrEnable);
        Assert.AreEqual(1, port.DisposeCount);
    }

    [TestMethod]
    [DataRow(SerialControlLine.Dtr, false)]
    [DataRow(SerialControlLine.Dtr, true)]
    [DataRow(SerialControlLine.Rts, false)]
    [DataRow(SerialControlLine.Rts, true)]
    public async Task Session_DisposeRestoresPulseBeforeReleasingPort(SerialControlLine line, bool initial)
    {
        var port = new FakeSerialPortHandle("COM11")
        {
            DtrEnable = initial,
            RtsEnable = initial
        };
        var session = SerialSession.ConnectWithHandle(port, new SerialOptions());
        var pulse = session.PulseAsync(line);
        var activeLevels = (port.DtrEnable, port.RtsEnable);

        await session.DisposeAsync();

        Assert.AreEqual(line == SerialControlLine.Dtr ? (!initial, initial) : (initial, !initial), activeLevels);
        Assert.IsFalse(await pulse);
        Assert.AreEqual((initial, initial), port.LevelsAtClose);
        Assert.AreEqual(1, port.DisposeCount);
    }

    [TestMethod]
    public async Task Session_DisposeDuringPacedWriteStopsBeforeNextByte()
    {
        var port = new FakeSerialPortHandle("COM11");
        await using var session = SerialSession.ConnectWithHandle(
            port, new SerialOptions { TxDelayPerByteMs = 1000 });
        var writing = session.WriteAsync("abc"u8.ToArray()).AsTask();
        await port.WriteStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        await session.DisposeAsync();
        await writing;

        CollectionAssert.AreEqual("a"u8.ToArray(), port.WrittenBytes());
        Assert.AreEqual(1, port.DisposeCount);
    }

    [TestMethod]
    public async Task Session_DisposeReportsDriverFailureAndRetriesOnlyTheFailedClose()
    {
        var failure = new IOException("Serial close failed");
        var port = new FakeSerialPortHandle("COM11") { CloseFailure = failure };
        var session = SerialSession.ConnectWithHandle(port, new SerialOptions());

        var error = await Assert.ThrowsExactlyAsync<IOException>(async () => await session.DisposeAsync());
        Assert.AreSame(failure, error);
        Assert.IsFalse(session.IsConnected);
        Assert.IsFalse(port.IsDisposed);

        port.CloseFailure = null;
        await session.DisposeAsync();
        await session.DisposeAsync();
        Assert.IsTrue(port.IsDisposed);
        Assert.AreEqual(2, port.DisposeCount);
    }

    [TestMethod]
    public async Task Session_ConcurrentDisposalsWaitForSameDriverClose()
    {
        var closing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var port = new FakeSerialPortHandle("COM11")
        {
            BeforeClose = () =>
            {
                closing.SetResult();
                release.Task.GetAwaiter().GetResult();
            }
        };
        var session = SerialSession.ConnectWithHandle(port, new SerialOptions());
        var first = session.DisposeAsync().AsTask();
        Task second;
        try
        {
            await closing.Task.WaitAsync(TimeSpan.FromSeconds(2));
            second = session.DisposeAsync().AsTask();
            Assert.IsFalse(session.IsConnected);
            Assert.IsFalse(first.IsCompleted);
            Assert.IsFalse(second.IsCompleted);
        }
        finally
        {
            release.SetResult();
        }

        await Task.WhenAll(first, second);
        await session.DisposeAsync();
        Assert.IsTrue(port.IsDisposed);
        Assert.AreEqual(1, port.DisposeCount);
    }

    [TestMethod]
    public async Task ConnectAsync_CanceledWhileOpening_DisposesPortOpenedLater()
    {
        var openStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var completeOpen = new TaskCompletionSource<ISerialPortHandle>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var port = new FakeSerialPortHandle("COM12");
        var openedName = string.Empty;
        using var cancellation = new CancellationTokenSource();
        var connecting = SerialSession.ConnectAsync(
            " COM12 ",
            new SerialOptions(),
            (name, _) =>
            {
                openedName = name;
                openStarted.TrySetResult();
                return completeOpen.Task.GetAwaiter().GetResult();
            },
            cancellation.Token);

        await openStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await cancellation.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(
            async () => await connecting);

        completeOpen.SetResult(port);
        await port.Closed.Task.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.AreEqual("COM12", openedName);
        Assert.IsTrue(port.IsDisposed);
        Assert.AreEqual(1, port.DisposeCount);
    }

    [TestMethod]
    [DataRow(new byte[] { 0x41, 0x0D, 0x0A }, 1, false)]
    [DataRow(new byte[] { 0x41, 0x0D, 0x0A }, 2, true)]
    [DataRow(new byte[] { 0x41, 0x0D, 0x42 }, 1, true)]
    public void EndsLine_DoesNotCountBothBytesOfCrLf(
        byte[] data,
        int index,
        bool expected)
    {
        Assert.AreEqual(expected, SerialSession.EndsLine(data, index));
    }

    private sealed class FakeSerialPortHandle : ISerialPortHandle
    {
        private readonly BlockingCollection<byte> _incoming = [];
        private readonly List<byte> _written = [];
        private readonly object _gate = new();
        private Exception? _readFailure;
        private int _disposeCount;
        private int _disposed;

        public FakeSerialPortHandle(string portName)
        {
            PortName = portName;
        }

        public string PortName { get; }

        public bool DtrEnable { get; set; }

        public bool RtsEnable { get; set; }

        public bool CanControlRts { get; set; } = true;

        public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

        public int DisposeCount => Volatile.Read(ref _disposeCount);

        public Exception? CloseFailure { get; set; }

        public Action? BeforeClose { get; init; }

        public (bool Dtr, bool Rts) LevelsAtClose { get; private set; }

        public TaskCompletionSource WriteStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Closed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int BreakOnCount { get; private set; }

        public int BreakOffCount { get; private set; }

        public void Enqueue(ReadOnlySpan<byte> data)
        {
            foreach (var value in data)
            {
                _incoming.Add(value);
            }
        }

        public void EndInput(Exception? failure)
        {
            _readFailure = failure;
            _incoming.CompleteAdding();
        }

        public int Read(byte[] buffer, int offset, int count)
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            if (!_incoming.TryTake(out var first, millisecondsTimeout: 20))
            {
                if (!_incoming.IsCompleted)
                {
                    throw new TimeoutException();
                }

                if (_readFailure is not null)
                {
                    throw _readFailure;
                }

                return 0;
            }

            var length = 1;
            buffer[offset] = first;
            while (length < count && _incoming.TryTake(out var next))
            {
                buffer[offset + length++] = next;
            }

            return length;
        }

        public void Write(byte[] buffer, int offset, int count)
        {
            ObjectDisposedException.ThrowIf(
                Volatile.Read(ref _disposed) != 0,
                this);
            lock (_gate)
            {
                for (var index = 0; index < count; index++)
                {
                    _written.Add(buffer[offset + index]);
                }
            }

            WriteStarted.TrySetResult();
        }

        public byte[] WrittenBytes()
        {
            lock (_gate)
            {
                return [.. _written];
            }
        }

        public void SetBreak(bool on)
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            if (on)
            {
                BreakOnCount++;
            }
            else
            {
                BreakOffCount++;
            }
        }

        public void Dispose()
        {
            Interlocked.Increment(ref _disposeCount);
            LevelsAtClose = (DtrEnable, RtsEnable);
            BeforeClose?.Invoke();
            if (CloseFailure is not null)
            {
                throw CloseFailure;
            }

            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            _incoming.CompleteAdding();
            Closed.TrySetResult();
        }
    }
}
