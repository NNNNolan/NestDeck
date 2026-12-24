using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using NestDeck.Protocols.Vnc.Wire;

namespace NestDeck.Protocols.Vnc.Graphics;

/// <summary>RFB encoding numbers (RFC 6143 §7.7–7.8 and the registered pseudo-encodings).</summary>
internal static class VncEncoding
{
    internal const int Raw = 0, CopyRect = 1, Rre = 2, Hextile = 5, Tight = 7, Zrle = 16;
    internal const int JpegQuality0 = -32, CompressLevel0 = -256;
    internal const int DesktopSize = -223, LastRect = -224, Cursor = -239, QemuExtendedKey = -258, QemuAudio = -259, Fence = -312, ContinuousUpdates = -313,
        DesktopName = -307, ExtendedDesktopSize = -308;
    internal const int ExtendedClipboard = unchecked((int)0xC0A1E5CE);

    internal static string Name(int encoding) => encoding switch
    {
        Raw => "Raw",
        CopyRect => "CopyRect",
        Rre => "RRE",
        Hextile => "Hextile",
        Tight => "Tight",
        Zrle => "ZRLE",
        _ => encoding.ToString(System.Globalization.CultureInfo.InvariantCulture)
    };
}

/// <summary>
/// Decodes the pixel-carrying encodings into the framebuffer. The client always sets its pixel format to 32 bpp, depth 24,
/// little-endian true colour with red at bit 16 (SetPixelFormat), so a PIXEL is B, G, R, X in memory — the framebuffer's
/// own layout — a ZRLE CPIXEL is B, G, R and a Tight TPIXEL is R, G, B.
/// </summary>
internal sealed class RectangleDecoder(VncFramebuffer framebuffer, VncJpegDecoder? jpeg) : IDisposable
{
    private const int MaxCompressed = 64 * 1024 * 1024;
    private readonly ZlibChannel _zrle = new();
    private readonly ZlibChannel[] _tight = [new(), new(), new(), new()];

    internal async ValueTask DecodeAsync(RfbReader reader, int encoding, int x, int y, int width, int height, CancellationToken ct)
    {
        framebuffer.Check(x, y, width, height);
        switch (encoding)
        {
            case VncEncoding.Raw: await RawAsync(reader, x, y, width, height, ct).ConfigureAwait(false); break;
            case VncEncoding.CopyRect:
                int sourceX = await reader.U16Async(ct).ConfigureAwait(false), sourceY = await reader.U16Async(ct).ConfigureAwait(false);
                framebuffer.CopyRect(sourceX, sourceY, x, y, width, height);
                break;
            case VncEncoding.Rre: await RreAsync(reader, x, y, width, height, ct).ConfigureAwait(false); break;
            case VncEncoding.Hextile: await HextileAsync(reader, x, y, width, height, ct).ConfigureAwait(false); break;
            case VncEncoding.Zrle: await ZrleAsync(reader, x, y, width, height, ct).ConfigureAwait(false); break;
            case VncEncoding.Tight: await TightAsync(reader, x, y, width, height, ct).ConfigureAwait(false); break;
            default: throw new VncProtocolException($"The server used encoding {encoding}, which this client did not ask for.");
        }
    }

    private static uint Pixel(uint bigEndianBgrx) =>
        BinaryPrimitives.ReverseEndianness(bigEndianBgrx) & 0xFFFFFF;

    // ---- Raw (§7.7.1) ----

    private async ValueTask RawAsync(RfbReader reader, int x, int y, int width, int height, CancellationToken ct)
    {
        if (width == 0 || height == 0) { return; }
        int rowBytes = width * 4, rowsPerChunk = Math.Max(1, (1 << 20) / rowBytes);
        int chunkBytes = Math.Min(height, rowsPerChunk) * rowBytes;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(chunkBytes);
        try
        {
            for (int row = 0; row < height; row += rowsPerChunk)
            {
                int rows = Math.Min(rowsPerChunk, height - row);
                int bytes = rows * rowBytes;
                await reader.ReadAsync(buffer.AsMemory(0, bytes), ct).ConfigureAwait(false);
                framebuffer.Blit(x, y + row, width, rows, buffer.AsSpan(0, bytes), rowBytes);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    // ---- RRE (§7.7.3) ----

    private async ValueTask RreAsync(RfbReader reader, int x, int y, int width, int height, CancellationToken ct)
    {
        uint count = await reader.U32Async(ct).ConfigureAwait(false);
        if (count > (uint)Math.Max(1, width * height))
        {
            throw new VncProtocolException("An RRE rectangle has more subrectangles than pixels.");
        }

        uint background = Pixel(await reader.U32Async(ct).ConfigureAwait(false));
        framebuffer.Fill(x, y, width, height, background);
        if (count == 0) { return; }

        int chunkSize = (int)Math.Min(4096, count) * 12;
        byte[] chunk = ArrayPool<byte>.Shared.Rent(chunkSize);
        try
        {
            for (uint done = 0; done < count;)
            {
                int batch = (int)Math.Min(4096, count - done);
                int bytes = batch * 12;
                await reader.ReadAsync(chunk.AsMemory(0, bytes), ct).ConfigureAwait(false);
                ReadOnlySpan<byte> span = chunk.AsSpan(0, bytes);
                for (int i = 0; i < batch; i++)
                {
                    ReadOnlySpan<byte> s = span.Slice(i * 12, 12);
                    int sx = BinaryPrimitives.ReadUInt16BigEndian(s[4..]), sy = BinaryPrimitives.ReadUInt16BigEndian(s[6..]);
                    int sw = BinaryPrimitives.ReadUInt16BigEndian(s[8..]), sh = BinaryPrimitives.ReadUInt16BigEndian(s[10..]);
                    if (sx + sw > width || sy + sh > height) { throw new VncProtocolException("An RRE subrectangle lies outside its rectangle."); }
                    framebuffer.Fill(x + sx, y + sy, sw, sh, Pixel(BinaryPrimitives.ReadUInt32BigEndian(s)));
                }
                done += (uint)batch;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
        }
    }

    // ---- Hextile (§7.7.4) ----

    private async ValueTask HextileAsync(RfbReader reader, int x, int y, int width, int height, CancellationToken ct)
    {
        const int rawTile = 1, backgroundSpecified = 2, foregroundSpecified = 4, anySubrects = 8, subrectsColoured = 16;
        if (width == 0 || height == 0) { return; }

        uint background = 0, foreground = 0;
        uint[] tile = ArrayPool<uint>.Shared.Rent(16 * 16);
        byte[] raw = ArrayPool<byte>.Shared.Rent(16 * 16 * 4);
        byte[] subrects = ArrayPool<byte>.Shared.Rent(255 * 6);
        try
        {
            for (int ty = 0; ty < height; ty += 16)
            {
                for (int tx = 0; tx < width; tx += 16)
                {
                    int tw = Math.Min(16, width - tx), th = Math.Min(16, height - ty);
                    byte mask = await reader.U8Async(ct).ConfigureAwait(false);
                    if ((mask & rawTile) != 0)
                    {
                        int bytes = tw * th * 4;
                        await reader.ReadAsync(raw.AsMemory(0, bytes), ct).ConfigureAwait(false);
                        framebuffer.Blit(x + tx, y + ty, tw, th, raw.AsSpan(0, bytes), tw * 4);
                        continue;
                    }

                    if ((mask & backgroundSpecified) != 0)
                    {
                        background = Pixel(await reader.U32Async(ct).ConfigureAwait(false));
                    }

                    if ((mask & foregroundSpecified) != 0)
                    {
                        foreground = Pixel(await reader.U32Async(ct).ConfigureAwait(false));
                    }

                    int count = (mask & anySubrects) != 0 ? await reader.U8Async(ct).ConfigureAwait(false) : 0;
                    if (count == 0)
                    {
                        framebuffer.Fill(x + tx, y + ty, tw, th, background);
                        continue;
                    }

                    bool coloured = (mask & subrectsColoured) != 0;
                    int size = coloured ? 6 : 2;
                    int subrectBytes = count * size;
                    await reader.ReadAsync(subrects.AsMemory(0, subrectBytes), ct).ConfigureAwait(false);
                    Array.Fill(tile, background | 0xFF000000, 0, tw * th);
                    ReadOnlySpan<byte> subrectData = subrects.AsSpan(0, subrectBytes);
                    for (int i = 0; i < count; i++)
                    {
                        ReadOnlySpan<byte> s = subrectData.Slice(i * size, size);
                        uint colour = coloured ? Pixel(BinaryPrimitives.ReadUInt32BigEndian(s)) : foreground;
                        int xy = s[size - 2], wh = s[size - 1];
                        int sx = xy >> 4, sy = xy & 15, sw = (wh >> 4) + 1, sh = (wh & 15) + 1;
                        if (sx + sw > tw || sy + sh > th) { throw new VncProtocolException("A Hextile subrectangle lies outside its tile."); }
                        for (int row = sy; row < sy + sh; row++) { tile.AsSpan(row * tw + sx, sw).Fill(colour | 0xFF000000); }
                    }
                    framebuffer.Blit(x + tx, y + ty, tw, th, MemoryMarshal.AsBytes(tile.AsSpan(0, tw * th)), tw * 4);
                }
            }
        }
        finally
        {
            ArrayPool<uint>.Shared.Return(tile);
            ArrayPool<byte>.Shared.Return(raw);
            ArrayPool<byte>.Shared.Return(subrects);
        }
    }

    // ---- ZRLE (§7.7.6) ----

    private static void ValidateCompressedLength(int length)
    {
        if (length is < 0 or > MaxCompressed)
        {
            throw new VncProtocolException($"A compressed rectangle claims {length} bytes.");
        }
    }

    private async ValueTask ZrleAsync(RfbReader reader, int x, int y, int width, int height, CancellationToken ct)
    {
        int length = (int)Math.Min(int.MaxValue, await reader.U32Async(ct).ConfigureAwait(false));
        ValidateCompressedLength(length);
        if (width == 0 || height == 0)
        {
            await reader.SkipAsync(length, ct).ConfigureAwait(false);
            return;
        }

        long tiles = (long)((width + 63) / 64) * ((height + 63) / 64);
        int limit = (int)Math.Min(int.MaxValue, (long)width * height * 4 + tiles * 512 + 1024);
        byte[] compressed = ArrayPool<byte>.Shared.Rent(Math.Max(1, length));
        try
        {
            await reader.ReadAsync(compressed.AsMemory(0, length), ct).ConfigureAwait(false);
            DecodeCompressedZrle(compressed, length, limit, x, y, width, height);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(compressed);
        }
    }

    private void DecodeCompressedZrle(
        byte[] compressed,
        int compressedLength,
        int limit,
        int x,
        int y,
        int width,
        int height)
    {
        int initial = (int)Math.Min(
            limit,
            Math.Max(4096L, (long)compressedLength * 4));
        byte[] inflated = ArrayPool<byte>.Shared.Rent(Math.Max(1, initial));
        try
        {
            int inflatedLength = _zrle.InflateAll(
                compressed,
                compressedLength,
                limit,
                ref inflated);
            DecodeZrle(inflated.AsSpan(0, inflatedLength), x, y, width, height);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(inflated);
        }
    }

    private void DecodeZrle(ReadOnlySpan<byte> data, int x, int y, int width, int height)
    {
        uint[] tileBuffer = ArrayPool<uint>.Shared.Rent(64 * 64);
        try
        {
            var r = new SpanReader(data);
            Span<uint> palette = stackalloc uint[128];
            Span<uint> tile = tileBuffer.AsSpan(0, 64 * 64);
            for (int ty = 0; ty < height; ty += 64)
            {
                for (int tx = 0; tx < width; tx += 64)
                {
                    int tw = Math.Min(64, width - tx), th = Math.Min(64, height - ty), pixels = tw * th;
                    int sub = r.U8();
                    switch (sub)
                    {
                        case 0:
                            for (int i = 0; i < pixels; i++) { tile[i] = Cpixel(ref r); }
                            break;
                        case 1:
                            framebuffer.Fill(x + tx, y + ty, tw, th, Cpixel(ref r));
                            continue;
                        case >= 2 and <= 16:
                            {
                                for (int i = 0; i < sub; i++) { palette[i] = Cpixel(ref r); }
                                int bits = sub == 2 ? 1 : sub <= 4 ? 2 : 4, mask = (1 << bits) - 1;
                                for (int row = 0; row < th; row++)
                                {
                                    int shift = 8, current = 0;
                                    for (int column = 0; column < tw; column++)
                                    {
                                        if (shift == 8) { current = r.U8(); shift = 0; }
                                        shift += bits;
                                        int index = (current >> (8 - shift)) & mask;
                                        if (index >= sub) { throw new VncProtocolException("A ZRLE palette index is out of range."); }
                                        tile[row * tw + column] = palette[index];
                                    }
                                }
                                break;
                            }
                        case 128:
                            for (int i = 0; i < pixels;)
                            {
                                uint colour = Cpixel(ref r);
                                int run = RunLength(ref r);
                                if (run > pixels - i) { throw new VncProtocolException("A ZRLE run overflows its tile."); }
                                tile.Slice(i, run).Fill(colour);
                                i += run;
                            }
                            break;
                        case >= 130:
                            {
                                int size = sub - 128;
                                for (int i = 0; i < size; i++) { palette[i] = Cpixel(ref r); }
                                for (int i = 0; i < pixels;)
                                {
                                    int index = r.U8(), run = 1;
                                    if ((index & 128) != 0) { index &= 127; run = RunLength(ref r); }
                                    if (index >= size) { throw new VncProtocolException("A ZRLE palette index is out of range."); }
                                    if (run > pixels - i) { throw new VncProtocolException("A ZRLE run overflows its tile."); }
                                    tile.Slice(i, run).Fill(palette[index]);
                                    i += run;
                                }
                                break;
                            }
                        default:
                            throw new VncProtocolException($"ZRLE subencoding {sub} is not defined.");
                    }

                    for (int i = 0; i < pixels; i++) { tile[i] |= 0xFF000000; }
                    framebuffer.Blit(x + tx, y + ty, tw, th, MemoryMarshal.AsBytes(tile[..pixels]), tw * 4);
                }
            }
        }
        finally
        {
            ArrayPool<uint>.Shared.Return(tileBuffer);
        }
    }

    private static uint Cpixel(ref SpanReader r)
    {
        ReadOnlySpan<byte> p = r.Take(3);
        return p[0] | ((uint)p[1] << 8) | ((uint)p[2] << 16);
    }

    private static int RunLength(ref SpanReader r)
    {
        int run = 1, b;
        do
        {
            b = r.U8();
            run += b;
            if (run > 64 * 64) { throw new VncProtocolException("A ZRLE run overflows its tile."); }
        }
        while (b == 255);
        return run;
    }

    // ---- Tight (TightVNC / rfbproto "Tight Encoding") ----

    private static async ValueTask<int> CompactLengthAsync(RfbReader reader, CancellationToken ct)
    {
        int b = await reader.U8Async(ct).ConfigureAwait(false), length = b & 0x7F;
        if ((b & 0x80) != 0)
        {
            b = await reader.U8Async(ct).ConfigureAwait(false);
            length |= (b & 0x7F) << 7;
            if ((b & 0x80) != 0)
            {
                length |= await reader.U8Async(ct).ConfigureAwait(false) << 14;
            }
        }
        return length;
    }

    private async ValueTask TightAsync(RfbReader reader, int x, int y, int width, int height, CancellationToken ct)
    {
        int control = await reader.U8Async(ct).ConfigureAwait(false);
        for (int stream = 0; stream < 4; stream++)
        {
            if ((control & (1 << stream)) != 0) { _tight[stream].Reset(); }
        }

        int kind = control >> 4;
        if (kind == 0x8)
        {
            uint colour = await reader.U24Async(ct).ConfigureAwait(false);
            framebuffer.Fill(x, y, width, height, colour);
            return;
        }

        if (kind == 0x9)
        {
            int length = await CompactLengthAsync(reader, ct).ConfigureAwait(false);
            ValidateCompressedLength(length);
            byte[] data = ArrayPool<byte>.Shared.Rent(Math.Max(1, length));
            try
            {
                await reader.ReadAsync(data.AsMemory(0, length), ct).ConfigureAwait(false);
                if (width == 0 || height == 0) { return; }
                VncDecodedImage image = (jpeg ?? throw new VncProtocolException("The server sent JPEG although this client did not ask for it."))(data.AsSpan(0, length))
                    ?? throw new VncProtocolException("A Tight JPEG rectangle could not be decoded.");
                if (image.Width != width || image.Height != height || image.Bgra.Length < width * height * 4)
                {
                    throw new VncProtocolException($"A Tight JPEG image is {image.Width}×{image.Height}, not {width}×{height}.");
                }
                framebuffer.Blit(x, y, width, height, image.Bgra, width * 4);
                return;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(data);
            }
        }

        if (kind > 0x9)
        {
            throw new VncProtocolException($"Tight compression type 0x{kind:X} is not supported.");
        }

        // Basic compression: bits 4–5 pick the zlib stream, bit 6 says a filter id follows.
        int streamId = kind & 3, filter = (kind & 4) != 0 ? await reader.U8Async(ct).ConfigureAwait(false) : 0;
        uint[] palette = [];
        int paletteCount = 0;
        try
        {
            int dataSize;
            switch (filter)
            {
                case 0:
                case 2:
                    dataSize = width * height * 3;
                    break;
                case 1:
                    {
                        int colours = await reader.U8Async(ct).ConfigureAwait(false) + 1;
                        if (colours < 2) { throw new VncProtocolException("A Tight palette has fewer than two colours."); }
                        palette = ArrayPool<uint>.Shared.Rent(colours);
                        paletteCount = colours;
                        for (int i = 0; i < colours; i++)
                        {
                            palette[i] = await reader.U24Async(ct).ConfigureAwait(false);
                        }
                        dataSize = colours == 2 ? (width + 7) / 8 * height : width * height;
                        break;
                    }
                default:
                    throw new VncProtocolException($"Tight filter {filter} is not defined.");
            }

            byte[] raw = ArrayPool<byte>.Shared.Rent(Math.Max(1, dataSize));
            try
            {
                if (dataSize < 12)
                {
                    await reader.ReadAsync(raw.AsMemory(0, dataSize), ct).ConfigureAwait(false);
                }
                else
                {
                    int compressedLength = await CompactLengthAsync(reader, ct).ConfigureAwait(false);
                    ValidateCompressedLength(compressedLength);
                    byte[] compressed = ArrayPool<byte>.Shared.Rent(Math.Max(1, compressedLength));
                    try
                    {
                        await reader.ReadAsync(compressed.AsMemory(0, compressedLength), ct).ConfigureAwait(false);
                        _tight[streamId].Inflate(
                            compressed,
                            compressedLength,
                            raw.AsSpan(0, dataSize));
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(compressed);
                    }
                }

                if (width == 0 || height == 0) { return; }

                int pixelCount = width * height;
                uint[] pixels = ArrayPool<uint>.Shared.Rent(pixelCount);
                try
                {
                    Span<uint> target = pixels.AsSpan(0, pixelCount);
                    ReadOnlySpan<byte> encoded = raw.AsSpan(0, dataSize);
                    switch (filter)
                    {
                        case 0:
                            for (int i = 0; i < target.Length; i++)
                            {
                                int offset = i * 3;
                                target[i] = ((uint)encoded[offset] << 16) |
                                            ((uint)encoded[offset + 1] << 8) |
                                            encoded[offset + 2];
                            }
                            break;
                        case 1 when paletteCount == 2:
                            {
                                int rowBytes = (width + 7) / 8;
                                for (int row = 0; row < height; row++)
                                {
                                    for (int column = 0; column < width; column++)
                                    {
                                        int bit = (encoded[row * rowBytes + column / 8] >> (7 - column % 8)) & 1;
                                        target[row * width + column] = palette[bit];
                                    }
                                }
                                break;
                            }
                        case 1:
                            for (int i = 0; i < target.Length; i++)
                            {
                                if (encoded[i] >= paletteCount) { throw new VncProtocolException("A Tight palette index is out of range."); }
                                target[i] = palette[encoded[i]];
                            }
                            break;
                        case 2:
                            Gradient(encoded, target, width, height);
                            break;
                    }

                    for (int i = 0; i < target.Length; i++) { target[i] |= 0xFF000000; }
                    framebuffer.Blit(x, y, width, height, MemoryMarshal.AsBytes(target), width * 4);
                }
                finally
                {
                    ArrayPool<uint>.Shared.Return(pixels);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(raw);
            }
        }
        finally
        {
            if (paletteCount > 0)
            {
                ArrayPool<uint>.Shared.Return(palette);
            }
        }
    }

    /// <summary>
    /// The gradient filter: each channel is sent as the difference from left + above − above-left (clamped to 0–255),
    /// with pixels outside the rectangle taken as zero.
    /// </summary>
    private static void Gradient(ReadOnlySpan<byte> data, Span<uint> pixels, int width, int height)
    {
        int stride = width * 3;
        int[] above = ArrayPool<int>.Shared.Rent(stride);
        int[] current = ArrayPool<int>.Shared.Rent(stride);
        try
        {
            Array.Clear(above, 0, stride);
            Array.Clear(current, 0, stride);
            for (int row = 0; row < height; row++)
            {
                int rowOffset = row * width * 3;
                int pixelOffset = row * width;
                for (int column = 0; column < width; column++)
                {
                    int lane = column * 3;
                    int source = rowOffset + lane;
                    for (int c = 0; c < 3; c++)
                    {
                        int left = column > 0 ? current[lane - 3 + c] : 0;
                        int up = above[lane + c];
                        int upLeft = column > 0 ? above[lane - 3 + c] : 0;
                        int predicted = Math.Clamp(left + up - upLeft, 0, 255);
                        current[lane + c] = (predicted + data[source + c]) & 0xFF;
                    }
                    pixels[pixelOffset + column] = ((uint)current[lane] << 16) |
                                                   ((uint)current[lane + 1] << 8) |
                                                   (uint)current[lane + 2];
                }
                (above, current) = (current, above);
            }
        }
        finally
        {
            ArrayPool<int>.Shared.Return(above);
            ArrayPool<int>.Shared.Return(current);
        }
    }

    // ---- Cursor pseudo-encoding (§7.8.1) ----

    internal static async ValueTask<VncPointer> CursorAsync(RfbReader reader, int hotspotX, int hotspotY, int width, int height, CancellationToken ct)
    {
        if (width > 256 || height > 256)
        {
            throw new VncProtocolException($"The server's cursor is {width}×{height}; at most 256×256 is accepted.");
        }

        if (width == 0 || height == 0)
        {
            return new VncPointer(0, 0, 0, 0, []);
        }

        int maskStride = (width + 7) / 8;
        byte[] pixels = new byte[width * height * 4];
        await reader.ReadAsync(pixels, ct).ConfigureAwait(false);
        int maskLength = maskStride * height;
        byte[] mask = ArrayPool<byte>.Shared.Rent(maskLength);
        try
        {
            await reader.ReadAsync(mask.AsMemory(0, maskLength), ct).ConfigureAwait(false);

            for (int row = 0; row < height; row++)
            {
                for (int column = 0; column < width; column++)
                {
                    bool visible = ((mask[row * maskStride + column / 8] >> (7 - column % 8)) & 1) != 0;
                    pixels[(row * width + column) * 4 + 3] = visible ? (byte)255 : (byte)0;
                }
            }

            return new VncPointer(width, height, Math.Clamp(hotspotX, 0, width - 1), Math.Clamp(hotspotY, 0, height - 1), pixels);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(mask);
        }
    }

    public void Dispose()
    {
        _zrle.Dispose();
        foreach (ZlibChannel channel in _tight) { channel.Dispose(); }
    }
}
