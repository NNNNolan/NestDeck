using System.Buffers.Binary;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.Protocols.Rdp;
using NestDeck.Protocols.Rdp.Channels;

namespace NestDeck.Rdp.Tests;

[TestClass]
public sealed class CliprdrChannelTests
{
    [TestMethod]
    public async Task LongFormatList_ParsesPredefinedUnicodeTextWithoutName()
    {
        var channel = CreateChannel(out var sent, out var events);
        await channel.ProcessAsync(CreatePdu(1, 0, []));
        await channel.ProcessAsync(CreateCapabilities(0x02));
        await channel.ProcessAsync(CreatePdu(2, 0, [13, 0, 0, 0, 0, 0]));

        var format = events.Single(value => value.Kind == 3);
        Assert.AreEqual("13\t\n", Encoding.UTF8.GetString(format.Data));
        Assert.AreEqual((ushort)3, BinaryPrimitives.ReadUInt16LittleEndian(sent[^1]));
    }

    [TestMethod]
    public async Task LongFormatList_ParsesPredefinedAndNamedFormats()
    {
        var channel = CreateChannel(out _, out var events);
        await channel.ProcessAsync(CreateCapabilities(0x02));
        var formats = new List<byte>();
        AddLongFormat(formats, 1, "");
        AddLongFormat(formats, 13, "");
        AddLongFormat(formats, 0xC002, "FileGroupDescriptorW");
        AddLongFormat(formats, 0xC003, "FileContents");

        await channel.ProcessAsync(CreatePdu(2, 0, [.. formats]));

        Assert.AreEqual(
            "1\t\n13\t\n49154\tFileGroupDescriptorW\n49155\tFileContents\n",
            Encoding.UTF8.GetString(events.Single(value => value.Kind == 3).Data));
    }

    [TestMethod]
    public async Task ShortFormatList_ParsesPredefinedUnicodeTextWithEmptyName()
    {
        var channel = CreateChannel(out _, out var events);
        await channel.ProcessAsync(CreateCapabilities(0));

        var unicode = new byte[36];
        BinaryPrimitives.WriteUInt32LittleEndian(unicode, 13);
        await channel.ProcessAsync(CreatePdu(2, 0, unicode));

        Assert.AreEqual(
            "13\t\n",
            Encoding.UTF8.GetString(events.Single(value => value.Kind == 3).Data));
    }

    [TestMethod]
    public async Task OfferFormats_SendsEmptyNameForPredefinedFormatAndWaitsForAck()
    {
        var channel = CreateChannel(out var sent, out _);
        await channel.ProcessAsync(CreateCapabilities(0x02));
        var offer = channel.OfferFormatsAsync("13\t\n");
        var pdu = sent.Single();

        Assert.AreEqual((ushort)2, BinaryPrimitives.ReadUInt16LittleEndian(pdu));
        Assert.AreEqual(6u, BinaryPrimitives.ReadUInt32LittleEndian(pdu.AsSpan(4)));
        Assert.AreEqual(13u, BinaryPrimitives.ReadUInt32LittleEndian(pdu.AsSpan(8)));
        Assert.AreEqual((ushort)0, BinaryPrimitives.ReadUInt16LittleEndian(pdu.AsSpan(12)));
        Assert.IsFalse(offer.IsCompleted);

        await channel.ProcessAsync(CreatePdu(3, 1, []));
        await offer.WaitAsync(TimeSpan.FromSeconds(1));
    }

    [TestMethod]
    public async Task UnicodeTextRequestAndResponse_UseFormatId13()
    {
        var channel = CreateChannel(out var sent, out var events);
        await channel.ProcessAsync(CreateCapabilities(0x02));

        await channel.RequestFormatAsync(13);
        var request = sent.Single();
        Assert.AreEqual((ushort)4, BinaryPrimitives.ReadUInt16LittleEndian(request));
        Assert.AreEqual(13u, BinaryPrimitives.ReadUInt32LittleEndian(request.AsSpan(8)));

        var text = Encoding.Unicode.GetBytes("remote text\0");
        await channel.ProcessAsync(CreatePdu(5, 1, text));
        var response = events.Single(value => value.Kind == 5);
        Assert.AreEqual(13u, response.B);
        CollectionAssert.AreEqual(text, response.Data);

        await channel.ProcessAsync(CreatePdu(4, 0, [13, 0, 0, 0]));
        Assert.AreEqual(13u, events.Single(value => value.Kind == 4).A);
        await channel.RespondFormatAsync(Encoding.Unicode.GetBytes("local text\0"), true);
        var localResponse = sent[^1];
        Assert.AreEqual((ushort)5, BinaryPrimitives.ReadUInt16LittleEndian(localResponse));
        Assert.AreEqual((ushort)1, BinaryPrimitives.ReadUInt16LittleEndian(localResponse.AsSpan(2)));
        CollectionAssert.AreEqual(
            Encoding.Unicode.GetBytes("local text\0"),
            localResponse.AsSpan(8).ToArray());
    }

    private static CliprdrChannel CreateChannel(
        out List<byte[]> sent,
        out List<RdpClipboardEvent> events)
    {
        var sentPackets = new List<byte[]>();
        var receivedEvents = new List<RdpClipboardEvent>();
        sent = sentPackets;
        events = receivedEvents;
        return new CliprdrChannel(
            (pdu, _) =>
            {
                sentPackets.Add(pdu);
                return Task.CompletedTask;
            },
            receivedEvents.Add);
    }

    private static byte[] CreateCapabilities(uint flags)
    {
        var body = new byte[20];
        BinaryPrimitives.WriteUInt16LittleEndian(body, 1);
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(4), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(6), 12);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(8), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(12), flags);
        return CreatePdu(7, 0, body);
    }

    private static byte[] CreatePdu(ushort type, ushort flags, byte[] data)
    {
        var pdu = new byte[8 + data.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(pdu, type);
        BinaryPrimitives.WriteUInt16LittleEndian(pdu.AsSpan(2), flags);
        BinaryPrimitives.WriteUInt32LittleEndian(pdu.AsSpan(4), (uint)data.Length);
        data.CopyTo(pdu, 8);
        return pdu;
    }

    private static void AddLongFormat(List<byte> data, uint id, string name)
    {
        Span<byte> idBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(idBytes, id);
        data.AddRange(idBytes.ToArray());
        data.AddRange(Encoding.Unicode.GetBytes(name));
        data.AddRange([0, 0]);
    }
}
