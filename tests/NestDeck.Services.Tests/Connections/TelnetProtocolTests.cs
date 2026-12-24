using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.Core.Connections;
using NestDeck.Core.Hosts;
using NestDeck.Services.Sessions;
using NestDeck.Terminal;
using NestDeck.Terminal.Telnet;

namespace NestDeck.Services.Tests.Connections;

[TestClass]
public sealed class TelnetProtocolTests
{
    [TestMethod]
    public void EncodeOutbound_EscapesLiteralIacAndProcessRestoresIt()
    {
        var negotiator = CreateNegotiator(enterMode: TelnetEnterMode.Cr);
        var input = new byte[] { 0x41, TelnetProtocol.Iac, 0x42 };

        var encoded = negotiator.EncodeOutbound(input);

        CollectionAssert.AreEqual(
            new byte[] { 0x41, TelnetProtocol.Iac, TelnetProtocol.Iac, 0x42 },
            encoded);

        var data = new List<byte>();
        var responses = new List<byte>();
        negotiator.Process(encoded, data, responses);
        CollectionAssert.AreEqual(input, data);
        Assert.AreEqual(0, responses.Count);
    }

    [TestMethod]
    public void EncodeOutbound_WritesIntoCallerBuffer()
    {
        var negotiator = CreateNegotiator(enterMode: TelnetEnterMode.Cr);
        var input = new byte[] { 0x41, TelnetProtocol.Iac, 0x42 };
        Span<byte> destination = stackalloc byte[8];

        int written = negotiator.EncodeOutbound(input, destination);

        CollectionAssert.AreEqual(
            new byte[] { 0x41, TelnetProtocol.Iac, TelnetProtocol.Iac, 0x42 },
            destination[..written].ToArray());
    }

    [TestMethod]
    public void Process_SpanBuffers_PreserveSubnegotiationAcrossChunks()
    {
        var negotiator = CreateNegotiator(
            terminalType: "vt100",
            enterMode: TelnetEnterMode.Cr);
        Span<byte> data = stackalloc byte[8];
        Span<byte> responses = stackalloc byte[TelnetNegotiator.GetResponseBufferSize(7)];

        negotiator.Process(
            [
                TelnetProtocol.Iac,
                TelnetProtocol.Sb,
                TelnetProtocol.OptionTerminalType,
                TelnetProtocol.TerminalTypeSend,
                TelnetProtocol.Iac
            ],
            data,
            responses,
            out int dataLength,
            out int responseLength);
        Assert.AreEqual(0, dataLength);
        Assert.AreEqual(0, responseLength);

        negotiator.Process(
            [TelnetProtocol.Se],
            data,
            responses,
            out dataLength,
            out responseLength);

        Assert.AreEqual(0, dataLength);
        CollectionAssert.AreEqual(
            new byte[]
            {
                TelnetProtocol.Iac,
                TelnetProtocol.Sb,
                TelnetProtocol.OptionTerminalType,
                TelnetProtocol.TerminalTypeIs,
                (byte)'v',
                (byte)'t',
                (byte)'1',
                (byte)'0',
                (byte)'0',
                TelnetProtocol.Iac,
                TelnetProtocol.Se
            },
            responses[..responseLength].ToArray());
    }

    [TestMethod]
    public void Process_SpanBuffers_CoverCarriedAndFullTerminalTypeResponses()
    {
        string terminalType = new('x', HostProfileRules.MaxTelnetTerminalTypeLength);
        var negotiator = CreateNegotiator(terminalType: terminalType);
        Span<byte> data = stackalloc byte[8];
        Span<byte> responses = stackalloc byte[TelnetNegotiator.GetResponseBufferSize(7)];

        negotiator.Process(
            [
                TelnetProtocol.Iac,
                TelnetProtocol.Sb,
                TelnetProtocol.OptionTerminalType,
                TelnetProtocol.TerminalTypeSend,
                TelnetProtocol.Iac
            ],
            data,
            responses,
            out _,
            out int firstResponseLength);
        Assert.AreEqual(0, firstResponseLength);

        negotiator.Process(
            [
                TelnetProtocol.Se,
                TelnetProtocol.Iac,
                TelnetProtocol.Sb,
                TelnetProtocol.OptionTerminalType,
                TelnetProtocol.TerminalTypeSend,
                TelnetProtocol.Iac,
                TelnetProtocol.Se
            ],
            data,
            responses,
            out int dataLength,
            out int responseLength);

        Assert.AreEqual(0, dataLength);
        Assert.AreEqual(2 * (6 + terminalType.Length), responseLength);
    }

    [TestMethod]
    public void GetResponseBufferSize_CoversCarriedAndFullTerminalTypeFrames()
    {
        const int sliceLength = 1024;
        const int frameLength = 6;
        const int trailingNegotiationResponseBytes = 3;
        int maximumResponseBytes =
            TelnetNegotiator.MaximumTerminalTypeResponseBytes *
                (1 + ((sliceLength - 1) / frameLength)) +
            trailingNegotiationResponseBytes;

        Assert.IsTrue(
            TelnetNegotiator.GetResponseBufferSize(sliceLength) >= maximumResponseBytes);
    }

    [TestMethod]
    public void Naws_EscapesIacInWindowDimensionsAndSkipsUnchangedResize()
    {
        var negotiator = CreateNegotiator();
        negotiator.BuildInitialRequests(80, 24);

        var data = new List<byte>();
        var responses = new List<byte>();
        negotiator.Process(
            new byte[] { TelnetProtocol.Iac, TelnetProtocol.Do, TelnetProtocol.OptionNaws },
            data,
            responses);

        Assert.IsTrue(negotiator.NawsEnabled);
        Assert.IsTrue(responses.EndsWithNawsFrame(80, 24));
        Assert.IsNull(negotiator.BuildWindowSize(80, 24));

        responses.Clear();
        negotiator.Process(
            [TelnetProtocol.Iac, TelnetProtocol.Do, TelnetProtocol.OptionNaws],
            data,
            responses);
        Assert.AreEqual(0, responses.Count, "Repeated DO NAWS should not resend an unchanged size.");

        var resized = negotiator.BuildWindowSize(255, 24);
        CollectionAssert.AreEqual(
            new byte[]
            {
                TelnetProtocol.Iac,
                TelnetProtocol.Sb,
                TelnetProtocol.OptionNaws,
                0x00,
                TelnetProtocol.Iac,
                TelnetProtocol.Iac,
                0x00,
                0x18,
                TelnetProtocol.Iac,
                TelnetProtocol.Se
            },
            resized);
    }

    [TestMethod]
    public void TerminalTypeSend_RepliesWithConfiguredTerminal()
    {
        var negotiator = CreateNegotiator(
            terminalType: "vt100",
            enterMode: TelnetEnterMode.Cr);
        negotiator.BuildInitialRequests(80, 24);
        var data = new List<byte>();
        var responses = new List<byte>();

        negotiator.Process(
            new byte[]
            {
                TelnetProtocol.Iac,
                TelnetProtocol.Sb,
                TelnetProtocol.OptionTerminalType,
                TelnetProtocol.TerminalTypeSend,
                TelnetProtocol.Iac,
                TelnetProtocol.Se
            },
            data,
            responses);

        CollectionAssert.AreEqual(
            new byte[]
            {
                TelnetProtocol.Iac,
                TelnetProtocol.Sb,
                TelnetProtocol.OptionTerminalType,
                TelnetProtocol.TerminalTypeIs,
                (byte)'v',
                (byte)'t',
                (byte)'1',
                (byte)'0',
                (byte)'0',
                TelnetProtocol.Iac,
                TelnetProtocol.Se
            },
            responses);
        Assert.AreEqual(0, data.Count);
    }

    [TestMethod]
    public void TerminalTypeSend_LegacyProfilesRetainTheirOriginalWireValue()
    {
        var name = new string('t', 39) + "界-long";
        var negotiator = CreateNegotiator(terminalType: name);
        var responses = new List<byte>();
        negotiator.Process(
            [TelnetProtocol.Iac, TelnetProtocol.Sb, TelnetProtocol.OptionTerminalType,
                TelnetProtocol.TerminalTypeSend, TelnetProtocol.Iac, TelnetProtocol.Se],
            [],
            responses);

        var payload = responses.ToArray()[4..^2];
        Assert.AreEqual(new string('t', 39) + "?", Encoding.ASCII.GetString(payload));
    }

    [TestMethod]
    public void EncodeOutbound_RewritesCarriageReturnAcrossSplitWrites()
    {
        var crLf = CreateNegotiator(enterMode: TelnetEnterMode.CrLf);
        CollectionAssert.AreEqual(
            new byte[] { (byte)'a', 0x0D, 0x0A },
            crLf.EncodeOutbound("a\r"u8.ToArray()));
        CollectionAssert.AreEqual(
            new byte[] { (byte)'b' },
            crLf.EncodeOutbound("\nb"u8.ToArray()));

        var crNul = CreateNegotiator(enterMode: TelnetEnterMode.CrNul);
        CollectionAssert.AreEqual(
            new byte[] { (byte)'a', 0x0D, 0x00 },
            crNul.EncodeOutbound("a\r"u8.ToArray()));
        CollectionAssert.AreEqual(
            new byte[] { 0x0A, (byte)'b' },
            crNul.EncodeOutbound("\nb"u8.ToArray()));

        var cr = CreateNegotiator(enterMode: TelnetEnterMode.Cr);
        CollectionAssert.AreEqual(
            new byte[] { (byte)'a', 0x0D, (byte)'b' },
            cr.EncodeOutbound("a\rb"u8.ToArray()));
    }

    [TestMethod]
    public void Process_NormalizesCrNulUntilInboundBinaryIsNegotiated()
    {
        var negotiator = CreateNegotiator();
        negotiator.BuildInitialRequests(80, 24);
        var data = new List<byte>();
        var responses = new List<byte>();

        negotiator.Process(new byte[] { 0x0D, 0x00, (byte)'x' }, data, responses);
        CollectionAssert.AreEqual(new byte[] { 0x0D, (byte)'x' }, data);

        negotiator.Process(
            new byte[] { TelnetProtocol.Iac, TelnetProtocol.Will, TelnetProtocol.OptionBinary },
            data,
            responses);
        Assert.IsTrue(negotiator.BinaryInbound);

        data.Clear();
        negotiator.Process(new byte[] { 0x0D, 0x00, (byte)'x' }, data, responses);
        CollectionAssert.AreEqual(new byte[] { 0x0D, 0x00, (byte)'x' }, data);
    }

    [TestMethod]
    public void Process_DoesNotEchoRepliesToRequestedOptions()
    {
        var negotiator = CreateNegotiator();
        negotiator.BuildInitialRequests(80, 24);
        var data = new List<byte>();
        var responses = new List<byte>();

        negotiator.Process(
            new byte[] { TelnetProtocol.Iac, TelnetProtocol.Do, TelnetProtocol.OptionTerminalType },
            data,
            responses);
        negotiator.Process(
            new byte[] { TelnetProtocol.Iac, TelnetProtocol.Will, TelnetProtocol.OptionEcho },
            data,
            responses);
        negotiator.Process(
            new byte[] { TelnetProtocol.Iac, TelnetProtocol.Do, TelnetProtocol.OptionTerminalType },
            data,
            responses);
        negotiator.Process(
            new byte[] { TelnetProtocol.Iac, TelnetProtocol.Will, TelnetProtocol.OptionEcho },
            data,
            responses);

        Assert.AreEqual(0, responses.Count);
        Assert.IsTrue(negotiator.RemoteEcho);
    }

    [TestMethod]
    public void LocalEcho_ErasesCharactersInsideTheInputLine()
    {
        var echo = new LocalEchoRenderer();

        CollectionAssert.AreEqual("你"u8.ToArray(), echo.Render("你"u8));
        CollectionAssert.AreEqual(
            new byte[] { 0x08, 0x08, (byte)' ', (byte)' ', 0x08, 0x08 },
            echo.Render(new byte[] { 0x7F }));
        Assert.AreEqual(0, echo.Render("\u001b[A"u8).Length);
    }

    [TestMethod]
    public void TerminalConnectionFactory_RecognizesDirectAndWrappedSocketTimeouts()
    {
        var timeout = new SocketException((int)SocketError.TimedOut);
        Assert.AreEqual(HostConnectionError.Timeout, TerminalConnectionFactory.ClassifyTransportError(timeout));
        Assert.AreEqual(HostConnectionError.Timeout, TerminalConnectionFactory.ClassifyTransportError(
            new IOException("Initial write failed.", timeout)));
        Assert.AreEqual(HostConnectionError.Network, TerminalConnectionFactory.ClassifyTransportError(
            new SocketException((int)SocketError.ConnectionRefused)));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task TelnetSession_TimeoutCoversDialAndInitialWrite(bool stallDial)
    {
        using var stream = new FaultingStream { StallHandshake = true };
        using var safety = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var connect = TelnetSession.ConnectAsync(
            async token =>
            {
                if (stallDial)
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                }
                return stream;
            },
            new TelnetOptions(), 80, 24, TimeSpan.FromMilliseconds(100), safety.Token);

        var timeout = await Assert.ThrowsExactlyAsync<TimeoutException>(() => connect);
        Assert.AreEqual(HostConnectionError.Timeout, TerminalConnectionFactory.ClassifyTransportError(timeout));
        Assert.AreEqual(stallDial, stream.CanRead, "A stream opened before timeout must be disposed.");
    }

    [TestMethod]
    public async Task TelnetSession_CancelDuringInitialWriteReleasesStream()
    {
        using var cancel = new CancellationTokenSource();
        using var stream = new FaultingStream { StallHandshake = true };
        var connect = ConnectOverStreamAsync(stream, cancel.Token);
        await cancel.CancelAsync();

        await Assert.ThrowsAsync<OperationCanceledException>(() => connect);
        Assert.IsFalse(stream.CanRead);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task TelnetSession_TransportFailureWakesReaderAndPreservesError(bool failWrite)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var stream = new FaultingStream();
        await using var session = await ConnectOverStreamAsync(stream, timeout.Token);
        var pendingRead = session.ReadAsync(new byte[8], timeout.Token).AsTask();
        if (failWrite)
        {
            var writeError = await Assert.ThrowsExactlyAsync<IOException>(
                () => session.WriteAsync("x"u8.ToArray(), timeout.Token).AsTask());
            Assert.AreSame(stream.Failure, writeError);
        }
        else
        {
            stream.ReadResult.SetException(stream.Failure);
        }

        var readError = await Assert.ThrowsExactlyAsync<IOException>(() => pendingRead);
        Assert.AreSame(stream.Failure, readError);
        Assert.IsFalse(session.IsConnected);
    }

    [TestMethod]
    public async Task TelnetSession_CloseAndCallerCancellationHaveDistinctResults()
    {
        using var stream = new FaultingStream();
        await using var session = await ConnectOverStreamAsync(stream, CancellationToken.None);
        using var cancel = new CancellationTokenSource();
        var readBuffer = new byte[8];
        var canceledRead = session.ReadAsync(readBuffer, cancel.Token).AsTask();
        await cancel.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() => canceledRead);
        Assert.IsTrue(session.IsConnected);

        var pendingRead = session.ReadAsync(readBuffer).AsTask();
        await session.DisposeAsync();
        Assert.AreEqual(0, await pendingRead.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.IsFalse(stream.CanRead);
        Assert.IsFalse(session.IsConnected);
    }

    [TestMethod]
    public async Task TelnetSession_LoopbackReadsWritesAndReleasesSocket()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var endpoint = (IPEndPoint)listener.LocalEndpoint;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        var acceptTask = listener.AcceptTcpClientAsync(timeout.Token).AsTask();
        await using var session = await TelnetSession.ConnectAsync(
            IPAddress.Loopback.ToString(),
            endpoint.Port,
            new TelnetOptions
            {
                EnterMode = TelnetEnterMode.Cr,
                RequestBinary = false,
                LocalEcho = TelnetLocalEcho.Auto
            },
            columns: 80,
            rows: 24,
            timeout.Token);
        using var server = await acceptTask;

        var stream = server.GetStream();
        var hello = new byte[15];
        await stream.ReadExactlyAsync(hello, timeout.Token);
        CollectionAssert.AreEqual(
            new byte[] { 255, 251, 24, 255, 251, 31, 255, 251, 3, 255, 253, 3, 255, 253, 1 },
            hello);

        await session.ResizeAsync(120, 32, timeout.Token);
        await stream.WriteAsync(
            new byte[]
            {
                TelnetProtocol.Iac, TelnetProtocol.Do, TelnetProtocol.OptionNaws,
                TelnetProtocol.Iac, TelnetProtocol.Will, TelnetProtocol.OptionEcho,
                TelnetProtocol.Iac, TelnetProtocol.Iac
            },
            timeout.Token);
        var resize = new byte[9];
        await stream.ReadExactlyAsync(resize, timeout.Token);
        CollectionAssert.AreEqual(new byte[] { 255, 250, 31, 0, 120, 0, 32, 255, 240 }, resize);
        var readBuffer = new byte[8];
        Assert.AreEqual(1, await session.ReadAsync(readBuffer, timeout.Token));
        Assert.AreEqual(TelnetProtocol.Iac, readBuffer[0]);

        await session.WriteAsync(new byte[] { 0x42, TelnetProtocol.Iac }, timeout.Token);
        var received = new byte[3];
        await stream.ReadExactlyAsync(received, timeout.Token);
        CollectionAssert.AreEqual(
            new byte[] { 0x42, TelnetProtocol.Iac, TelnetProtocol.Iac },
            received);

        server.Client.Shutdown(SocketShutdown.Send);
        Assert.AreEqual(0, await session.ReadAsync(readBuffer, timeout.Token),
            "Server-side echo should suppress local echo before the clean EOF.");
        Assert.IsFalse(session.IsConnected);
        await session.DisposeAsync();
        await session.DisposeAsync();
        Assert.AreEqual(0, await stream.ReadAsync(readBuffer, timeout.Token));
    }

    private static Task<TelnetSession> ConnectOverStreamAsync(Stream stream, CancellationToken token) =>
        TelnetSession.ConnectAsync(
            _ => Task.FromResult(stream),
            new TelnetOptions(), 80, 24, TimeSpan.FromSeconds(5), token);

    private sealed class FaultingStream : MemoryStream
    {
        public bool StallHandshake { get; init; }
        public IOException Failure { get; } = new("Failed transport.");
        public TaskCompletionSource<int> ReadResult { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default) =>
            new(ReadResult.Task.WaitAsync(cancellationToken));

        public override ValueTask WriteAsync(
            ReadOnlyMemory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            if (StallHandshake)
            {
                return new ValueTask(Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken));
            }

            return Length == 0
                ? base.WriteAsync(buffer, cancellationToken)
                : ValueTask.FromException(Failure);
        }
    }

    private static TelnetNegotiator CreateNegotiator(
        string terminalType = "xterm-256color",
        TelnetEnterMode enterMode = TelnetEnterMode.CrLf) =>
        new(new TelnetOptions
        {
            TerminalType = terminalType,
            EnterMode = enterMode
        });
}

internal static class TelnetAssertionExtensions
{
    public static bool EndsWithNawsFrame(
        this List<byte> bytes,
        int columns,
        int rows)
    {
        var frame = new byte[]
        {
            TelnetProtocol.Iac,
            TelnetProtocol.Sb,
            TelnetProtocol.OptionNaws,
            (byte)(columns >> 8),
            (byte)(columns & 0xFF),
            (byte)(rows >> 8),
            (byte)(rows & 0xFF),
            TelnetProtocol.Iac,
            TelnetProtocol.Se
        };
        return bytes.Count >= frame.Length &&
               bytes
                   .Skip(bytes.Count - frame.Length)
                   .SequenceEqual(frame);
    }
}
