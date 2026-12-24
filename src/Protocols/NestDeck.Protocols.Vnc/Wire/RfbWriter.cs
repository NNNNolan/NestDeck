using System.Buffers.Binary;

namespace NestDeck.Protocols.Vnc.Wire;

/// <summary>Writes one big-endian RFB client message into a caller-owned span.</summary>
internal ref struct RfbWriter(Span<byte> buffer)
{
    private readonly Span<byte> _buffer = buffer;
    private int _length;

    internal readonly int Length => _length;

    internal Span<byte> Reserve(int count)
    {
        if (count < 0 || count > _buffer.Length - _length)
        {
            throw new InvalidOperationException("The RFB client message exceeded its buffer.");
        }

        Span<byte> span = _buffer.Slice(_length, count);
        _length += count;
        return span;
    }

    internal void U8(int value) => Reserve(1)[0] = (byte)value;

    internal void U16(int value) =>
        BinaryPrimitives.WriteUInt16BigEndian(Reserve(2), (ushort)value);

    internal void U32(uint value) =>
        BinaryPrimitives.WriteUInt32BigEndian(Reserve(4), value);

    internal void S32(int value) => U32(unchecked((uint)value));

    internal void Zeros(int count) => Reserve(count).Clear();

    internal void Bytes(ReadOnlySpan<byte> bytes) =>
        bytes.CopyTo(Reserve(bytes.Length));
}
