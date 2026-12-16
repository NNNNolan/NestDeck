using System.Text;

namespace Remote.UI.Models.Sftp;

internal sealed record DecodedSftpText(string Text, Encoding Encoding);

internal static class SftpTextEncoding
{
    private static readonly byte[] Utf8Preamble = [0xEF, 0xBB, 0xBF];
    private static readonly byte[] Utf16LittleEndianPreamble = [0xFF, 0xFE];
    private static readonly byte[] Utf16BigEndianPreamble = [0xFE, 0xFF];
    private static readonly byte[] Utf32LittleEndianPreamble = [0xFF, 0xFE, 0x00, 0x00];
    private static readonly byte[] Utf32BigEndianPreamble = [0x00, 0x00, 0xFE, 0xFF];
    private static readonly int[] LegacyCodePages = [54936, 950, 932, 949, 1252, 28591];

    static SftpTextEncoding()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    internal static bool LooksLikeText(ReadOnlySpan<byte> bytes)
    {
        if (!bytes.Contains((byte)0))
        {
            return true;
        }

        if (bytes.StartsWith(Utf32LittleEndianPreamble))
        {
            return TryDecodeRemaining(
                bytes,
                Utf32LittleEndianPreamble.Length,
                new UTF32Encoding(false, true, true));
        }

        if (bytes.StartsWith(Utf32BigEndianPreamble))
        {
            return TryDecodeRemaining(
                bytes,
                Utf32BigEndianPreamble.Length,
                new UTF32Encoding(true, true, true));
        }

        if (bytes.StartsWith(Utf16LittleEndianPreamble))
        {
            return TryDecodeRemaining(
                bytes,
                Utf16LittleEndianPreamble.Length,
                new UnicodeEncoding(false, true, true));
        }

        if (bytes.StartsWith(Utf16BigEndianPreamble))
        {
            return TryDecodeRemaining(
                bytes,
                Utf16BigEndianPreamble.Length,
                new UnicodeEncoding(true, true, true));
        }

        return TryDecodeUtf16WithoutPreamble(bytes, out _);
    }

    internal static DecodedSftpText Decode(ReadOnlySpan<byte> bytes)
    {
        if (bytes.StartsWith(Utf32LittleEndianPreamble))
        {
            return DecodeUnicode(
                bytes,
                Utf32LittleEndianPreamble.Length,
                new UTF32Encoding(false, true, true));
        }

        if (bytes.StartsWith(Utf32BigEndianPreamble))
        {
            return DecodeUnicode(
                bytes,
                Utf32BigEndianPreamble.Length,
                new UTF32Encoding(true, true, true));
        }

        if (bytes.StartsWith(Utf16LittleEndianPreamble))
        {
            return DecodeUnicode(
                bytes,
                Utf16LittleEndianPreamble.Length,
                new UnicodeEncoding(false, true, true));
        }

        if (bytes.StartsWith(Utf16BigEndianPreamble))
        {
            return DecodeUnicode(
                bytes,
                Utf16BigEndianPreamble.Length,
                new UnicodeEncoding(true, true, true));
        }

        if (bytes.StartsWith(Utf8Preamble))
        {
            return DecodeUnicode(
                bytes,
                Utf8Preamble.Length,
                new UTF8Encoding(true, true));
        }

        if (TryDecodeUtf16WithoutPreamble(bytes, out var decodedUtf16))
        {
            return decodedUtf16;
        }

        if (!bytes.Contains((byte)0) &&
            System.Text.Unicode.Utf8.IsValid(bytes))
        {
            return new DecodedSftpText(
                Encoding.UTF8.GetString(bytes),
                new UTF8Encoding(false, true));
        }

        foreach (var codePage in LegacyCodePages)
        {
            if (TryDecodeLegacy(bytes, codePage, out var legacy))
            {
                return legacy;
            }
        }

        throw new InvalidDataException("Unsupported text encoding.");
    }

    private static DecodedSftpText DecodeUnicode(
        ReadOnlySpan<byte> bytes,
        int preambleLength,
        Encoding encoding)
    {
        var text = encoding.GetString(bytes[preambleLength..]);
        if (HasDisallowedControlCharacters(text))
        {
            throw new InvalidDataException(
                "The file contains binary control characters.");
        }

        return new DecodedSftpText(text, encoding);
    }

    private static bool TryDecodeRemaining(
        ReadOnlySpan<byte> bytes,
        int preambleLength,
        Encoding encoding)
    {
        try
        {
            return !HasDisallowedControlCharacters(
                encoding.GetString(bytes[preambleLength..]));
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }

    private static bool TryDecodeUtf16WithoutPreamble(
        ReadOnlySpan<byte> bytes,
        out DecodedSftpText decoded)
    {
        var detection = DetectUtf16ByteOrder(bytes);
        if (detection is null)
        {
            decoded = null!;
            return false;
        }

        var encoding = detection.Value
            ? new UnicodeEncoding(true, false, true)
            : new UnicodeEncoding(false, false, true);
        try
        {
            var text = encoding.GetString(bytes);
            if (HasDisallowedControlCharacters(text))
            {
                decoded = null!;
                return false;
            }

            decoded = new DecodedSftpText(text, encoding);
            return true;
        }
        catch (DecoderFallbackException)
        {
            decoded = null!;
            return false;
        }
    }

    private static bool? DetectUtf16ByteOrder(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 4 || bytes.Length % 2 != 0)
        {
            return null;
        }

        var evenZeros = 0;
        var oddZeros = 0;
        var pairs = bytes.Length / 2;
        for (var index = 0; index < bytes.Length; index += 2)
        {
            if (bytes[index] == 0)
            {
                evenZeros++;
            }

            if (bytes[index + 1] == 0)
            {
                oddZeros++;
            }
        }

        var minimum = Math.Max(1, (pairs + 3) / 4);
        if (oddZeros >= minimum && oddZeros > evenZeros * 4)
        {
            return false;
        }

        if (evenZeros >= minimum && evenZeros > oddZeros * 4)
        {
            return true;
        }

        return null;
    }

    private static bool TryDecodeLegacy(
        ReadOnlySpan<byte> bytes,
        int codePage,
        out DecodedSftpText decoded)
    {
        try
        {
            var encoding = Encoding.GetEncoding(
                codePage,
                EncoderFallback.ExceptionFallback,
                DecoderFallback.ExceptionFallback);
            var text = encoding.GetString(bytes);
            if (HasDisallowedControlCharacters(text))
            {
                decoded = null!;
                return false;
            }

            decoded = new DecodedSftpText(text, encoding);
            return true;
        }
        catch (Exception exception) when (
            exception is DecoderFallbackException or
                NotSupportedException or
                ArgumentException)
        {
            decoded = null!;
            return false;
        }
    }

    private static bool HasDisallowedControlCharacters(string text)
    {
        foreach (var character in text)
        {
            if (char.IsControl(character) &&
                character is not '\t' and not '\r' and not '\n' and not '\f')
            {
                return true;
            }
        }

        return false;
    }
}
