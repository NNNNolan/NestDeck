using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using NestDeck.Protocols.Vnc.Wire;

namespace NestDeck.Protocols.Vnc;

/// <summary>
/// The extended clipboard (pseudo-encoding 0xC0A1E5CE, rfbproto "Extended Clipboard"): UTF-8 text instead of
/// ServerCutText's Latin-1, announced with Notify and pulled with Request/Provide so nothing large moves until it is
/// pasted. Only the text format is used. Text travels with CRLF line endings and a terminating NUL.
/// </summary>
internal sealed class ExtendedClipboard
{
    internal const uint Text = 1;
    internal const uint Caps = 1u << 24, Request = 1u << 25, Peek = 1u << 26, Notify = 1u << 27, Provide = 1u << 28;
    internal const int MaxText = 20 * 1024 * 1024;

    /// <summary>The server sent its capabilities, so the extended messages may be used.</summary>
    internal bool Enabled { get; private set; }
    internal uint ServerActions { get; private set; }
    /// <summary>Maximum unsolicited text size (including NUL); zero means the peer wants to request it.</summary>
    internal int ServerMaxText { get; private set; }

    /// <summary>What we last offered: sent when the server asks for it.</summary>
    internal string? LocalText { get; set; }

    /// <summary>Messages to send in reply and text received (null when none).</summary>
    internal (byte[]? First, byte[]? Second, string? Received) Handle(
        ReadOnlyMemory<byte> payload,
        bool receiveText)
    {
        if (payload.Length < 4)
        {
            throw new VncProtocolException("An extended clipboard message is too short.");
        }

        ReadOnlySpan<byte> span = payload.Span;
        uint flags = BinaryPrimitives.ReadUInt32BigEndian(span);
        ReadOnlySpan<byte> body = span[4..];
        if ((flags & Caps) != 0)
        {
            Enabled = (flags & Text) != 0;
            ServerActions = flags & 0xFF000000;
            ServerMaxText = 0;
            int offset = 0;
            for (int format = 0; format < 16; format++)
            {
                if ((flags & (1u << format)) == 0) { continue; }
                if (body.Length < offset + 4) { break; }   // sizes are optional in practice; be lenient
                int size = (int)Math.Min(int.MaxValue, BinaryPrimitives.ReadUInt32BigEndian(body[offset..]));
                if (format == 0) { ServerMaxText = size; }
                offset += 4;
            }

            byte[]? notify = Enabled && LocalText is not null && (ServerActions & Notify) != 0
                ? NotifyMessage(true)
                : null;
            return (CapabilitiesMessage(), notify, null);
        }

        if ((flags & Request) != 0)
        {
            return (flags & Text) != 0 && LocalText is { } text
                ? (ProvideMessage(text), null, null)
                : (null, null, null);
        }

        if ((flags & Peek) != 0)
        {
            return (NotifyMessage(LocalText is not null), null, null);
        }

        if ((flags & Notify) != 0)
        {
            return (flags & Text) != 0 && receiveText
                ? (RequestMessage(), null, null)
                : (null, null, null);
        }

        if ((flags & Provide) != 0 && receiveText)
        {
            return (null, null, ReadProvide(flags, payload[4..]));
        }

        return (null, null, null);
    }

    internal static byte[] NotifyMessage(bool hasText)
    {
        byte[] message = new byte[12];
        var writer = new RfbWriter(message);
        writer.U8(6);
        writer.Zeros(3);
        writer.S32(-4);
        writer.U32(Notify | (hasText ? Text : 0));
        return message;
    }

    /// <summary>Validate before announcing text, so a later Request cannot turn a local size error into a disconnect.</summary>
    internal static int TextSize(string text) => MeasureText(text, out _);

    internal static int LineEndingLength(string text, int index)
    {
        char value = text[index];
        if (value == '\r')
        {
            return index + 1 < text.Length && text[index + 1] == '\n' ? 2 : 1;
        }

        return value is '\n' or '\f' or '\u0085' or '\u2028' or '\u2029' ? 1 : 0;
    }

    internal byte[] ProvideMessage(string text)
    {
        int totalLength = MeasureText(text, out int utf8Length);
        int capacityHint = Math.Min(
            64 * 1024,
            Math.Max(64, utf8Length / 2 + 16));
        using var compressed = new MemoryStream(capacityHint);
        using (var z = new ZLibStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
        {
            Span<byte> lengthPrefix = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(lengthPrefix, (uint)totalLength);
            z.Write(lengthPrefix);
            if (utf8Length > 0)
            {
                byte[] utf8 = ArrayPool<byte>.Shared.Rent(utf8Length);
                try
                {
                    Span<byte> target = utf8.AsSpan(0, utf8Length);
                    WriteNormalizedUtf8(text, target);
                    z.Write(target);
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(utf8);
                }
            }
            z.WriteByte(0);
        }

        int compressedLength = (int)compressed.Length;
        int payloadLength = 4 + compressedLength;
        byte[] message = new byte[8 + payloadLength];
        var writer = new RfbWriter(message);
        writer.U8(6);
        writer.Zeros(3);
        writer.S32(-payloadLength);
        writer.U32(Provide | Text);
        Span<byte> payload = writer.Reserve(compressedLength);
        if (compressed.TryGetBuffer(out ArraySegment<byte> segment) &&
            segment.Array is { } array &&
            segment.Offset + compressedLength <= array.Length)
        {
            array.AsSpan(segment.Offset, compressedLength).CopyTo(payload);
        }
        else
        {
            compressed.Position = 0;
            compressed.ReadExactly(payload);
        }

        return message;
    }

    private static byte[] CapabilitiesMessage()
    {
        byte[] message = new byte[16];
        var writer = new RfbWriter(message);
        writer.U8(6);
        writer.Zeros(3);
        writer.S32(-8);
        writer.U32(Caps | Request | Peek | Notify | Provide | Text);
        writer.U32((uint)MaxText);
        return message;
    }

    private static byte[] RequestMessage()
    {
        byte[] message = new byte[12];
        var writer = new RfbWriter(message);
        writer.U8(6);
        writer.Zeros(3);
        writer.S32(-4);
        writer.U32(Request | Text);
        return message;
    }

    private static int MeasureText(string text, out int utf8Length)
    {
        if (text.Length >= MaxText)
        {
            throw new ArgumentException("Clipboard text exceeds the 20 MiB limit.", nameof(text));
        }

        utf8Length = 0;
        int start = 0;
        for (int index = 0; index < text.Length;)
        {
            int lineEnding = LineEndingLength(text, index);
            if (lineEnding == 0)
            {
                index++;
                continue;
            }

            if (index > start)
            {
                utf8Length += Encoding.UTF8.GetByteCount(text.AsSpan(start, index - start));
            }

            utf8Length += 2;
            if (utf8Length >= MaxText)
            {
                throw new ArgumentException("Clipboard text exceeds the 20 MiB limit.", nameof(text));
            }

            index += lineEnding;
            start = index;
        }

        if (start < text.Length)
        {
            utf8Length += Encoding.UTF8.GetByteCount(text.AsSpan(start));
        }

        int size = utf8Length + 1;
        if (size > MaxText)
        {
            throw new ArgumentException("Clipboard text exceeds the 20 MiB limit.", nameof(text));
        }

        return size;
    }

    private static void WriteNormalizedUtf8(string text, Span<byte> destination)
    {
        int offset = 0;
        int start = 0;
        for (int index = 0; index < text.Length;)
        {
            int lineEnding = LineEndingLength(text, index);
            if (lineEnding == 0)
            {
                index++;
                continue;
            }

            if (index > start)
            {
                offset += Encoding.UTF8.GetBytes(
                    text.AsSpan(start, index - start),
                    destination[offset..]);
            }

            destination[offset++] = (byte)'\r';
            destination[offset++] = (byte)'\n';
            index += lineEnding;
            start = index;
        }

        if (start < text.Length)
        {
            _ = Encoding.UTF8.GetBytes(text.AsSpan(start), destination[offset..]);
        }
    }

    private static string? ReadProvide(uint flags, ReadOnlyMemory<byte> compressed)
    {
        Stream input;
        if (MemoryMarshal.TryGetArray(compressed, out ArraySegment<byte> segment) && segment.Array is { } array)
        {
            input = new MemoryStream(array, segment.Offset, segment.Count, writable: false);
        }
        else
        {
            input = new MemoryStream(compressed.ToArray(), writable: false);
        }
        using Stream ownedInput = input;
        using var z = new ZLibStream(input, CompressionMode.Decompress, leaveOpen: true);
        Span<byte> size = stackalloc byte[4];
        Span<byte> scratch = stackalloc byte[4096];
        try
        {
            for (int format = 0; format < 16; format++)
            {
                if ((flags & (1u << format)) == 0) { continue; }
                z.ReadExactly(size);
                uint length = BinaryPrimitives.ReadUInt32BigEndian(size);
                if (length > MaxText)
                {
                    throw new VncProtocolException("The server's clipboard text is too large.");
                }

                int remaining = (int)length;
                if (format == 0)
                {
                    if (remaining <= scratch.Length)
                    {
                        Span<byte> small = scratch[..remaining];
                        z.ReadExactly(small);
                        return DecodeClipboardText(small);
                    }

                    byte[] data = ArrayPool<byte>.Shared.Rent(remaining);
                    try
                    {
                        Span<byte> target = data.AsSpan(0, remaining);
                        z.ReadExactly(target);
                        return DecodeClipboardText(target);
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(data);
                    }
                }

                while (remaining > 0)
                {
                    int chunk = Math.Min(remaining, scratch.Length);
                    z.ReadExactly(scratch[..chunk]);
                    remaining -= chunk;
                }
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException)
        {
            throw new VncProtocolException("The server's clipboard data is corrupt.", ex);
        }

        return null;
    }

    private static string DecodeClipboardText(ReadOnlySpan<byte> data)
    {
        int end = data.IndexOf((byte)0);
        if (end >= 0)
        {
            data = data[..end];
        }

        return Encoding.UTF8.GetString(data).ReplaceLineEndings();
    }
}
