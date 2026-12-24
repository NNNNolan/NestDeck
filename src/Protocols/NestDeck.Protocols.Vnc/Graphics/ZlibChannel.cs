using System.Buffers;
using System.IO.Compression;

namespace NestDeck.Protocols.Vnc.Graphics;

/// <summary>
/// One persistent zlib stream (ZRLE uses one per connection, Tight four). The server compresses every rectangle with a
/// sync flush, so the compressed bytes of one rectangle always inflate completely on their own while the dictionary
/// carries over to the next. A <see cref="ZLibStream"/> over a feed that hands it one rectangle at a time does exactly
/// that: when the feed runs dry it returns what it has, and its inflater state survives for the next rectangle.
/// </summary>
internal sealed class ZlibChannel : IDisposable
{
    private readonly Feed _feed = new();
    private ZLibStream? _inflater;

    /// <summary>Starts a new stream (Tight's per-stream reset bits).</summary>
    internal void Reset()
    {
        _inflater?.Dispose();
        _inflater = null;
        _feed.Clear();
    }

    /// <summary>Inflates one rectangle's compressed bytes into <paramref name="destination"/>.</summary>
    internal void Inflate(byte[] compressed, int compressedLength, Span<byte> destination)
    {
        _feed.Set(compressed, compressedLength);
        _inflater ??= new ZLibStream(_feed, CompressionMode.Decompress, leaveOpen: true);
        int filled = 0;
        try
        {
            while (filled < destination.Length)
            {
                int read = _inflater.Read(destination[filled..]);
                if (read == 0)
                {
                    throw new VncProtocolException($"Compressed rectangle data inflated to {filled} bytes instead of {destination.Length}.");
                }
                filled += read;
            }
        }
        catch (InvalidDataException ex)
        {
            throw new VncProtocolException("The server sent corrupt compressed data.", ex);
        }
        finally
        {
            _feed.Clear();
        }
    }

    /// <summary>
    /// Inflates everything one rectangle's compressed bytes hold into a pooled buffer, refusing more than
    /// <paramref name="limit"/> bytes. The caller owns <paramref name="output"/> and must return it to the pool.
    /// </summary>
    internal int InflateAll(
        byte[] compressed,
        int compressedLength,
        int limit,
        ref byte[] output)
    {
        _feed.Set(compressed, compressedLength);
        _inflater ??= new ZLibStream(_feed, CompressionMode.Decompress, leaveOpen: true);
        if (output.Length == 0 && limit > 0)
        {
            output = ArrayPool<byte>.Shared.Rent(Math.Min(limit, 4096));
        }

        int filled = 0;
        try
        {
            if (limit <= 0)
            {
                if (_inflater.ReadByte() >= 0)
                {
                    throw new VncProtocolException("A compressed rectangle inflated to more data than its size allows.");
                }

                return 0;
            }

            while (true)
            {
                if (filled == limit)
                {
                    if (_inflater.ReadByte() >= 0)
                    {
                        throw new VncProtocolException("A compressed rectangle inflated to more data than its size allows.");
                    }

                    break;
                }

                if (filled == output.Length)
                {
                    int next = (int)Math.Min(limit, Math.Max((long)output.Length * 2, 4096));
                    byte[] grown = ArrayPool<byte>.Shared.Rent(next);
                    output.AsSpan(0, filled).CopyTo(grown);
                    ArrayPool<byte>.Shared.Return(output);
                    output = grown;
                }

                int capacity = Math.Min(output.Length, limit) - filled;
                int read = _inflater.Read(output.AsSpan(filled, capacity));
                if (read == 0)
                {
                    break;
                }

                filled += read;
            }

            return filled;
        }
        catch (InvalidDataException ex)
        {
            throw new VncProtocolException("The server sent corrupt compressed data.", ex);
        }
        finally
        {
            _feed.Clear();
        }
    }

    public void Dispose() => _inflater?.Dispose();

    private sealed class Feed : Stream
    {
        private byte[] _data = [];
        private int _length, _position;

        internal void Set(byte[] data, int length)
        {
            _data = data;
            _length = length;
            _position = 0;
        }

        internal void Clear()
        {
            _data = [];
            _length = 0;
            _position = 0;
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            int n = Math.Min(buffer.Length, _length - _position);
            if (n <= 0)
            {
                return 0;
            }

            _data.AsSpan(_position, n).CopyTo(buffer);
            _position += n;
            return n;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

/// <summary>Bounds-checked sequential reads over inflated rectangle data.</summary>
internal ref struct SpanReader(ReadOnlySpan<byte> data)
{
    private readonly ReadOnlySpan<byte> _data = data;
    private int _position;

    internal readonly int Remaining => _data.Length - _position;

    internal byte U8()
    {
        if (_position >= _data.Length) { throw Short(); }
        return _data[_position++];
    }

    internal ReadOnlySpan<byte> Take(int count)
    {
        if (count < 0 || count > _data.Length - _position) { throw Short(); }
        ReadOnlySpan<byte> span = _data.Slice(_position, count);
        _position += count;
        return span;
    }

    private static VncProtocolException Short() => new("A rectangle's encoded data ended early.");
}
