// Adapted from VelaShell.Plugin.Rdp/RdpClipboardCodec.cs and RdpClipboardFiles.cs.

using System.Buffers.Binary;
using System.Text;

namespace Remote.Rdp;

internal static class RdpClipboardLimits
{
    internal const int MaxTextBytes = 16 * 1024 * 1024;
    internal const int MaxFileCount = 1024;
    internal const int MaxNameChars = 260;
    internal const int MaxRangeBytes = 4 * 1024 * 1024;
    internal const ulong MaxFileBytes = 0x7FFFFFFFUL;
    internal const ulong MaxTotalBytes = MaxFileBytes;
}

internal sealed record RdpWireClipboardFile(
    string Name,
    bool IsDirectory,
    ulong Length,
    bool IsSizeKnown = true);

internal static class RdpClipboardCodec
{
    internal const uint UnicodeText = 13;
    internal const uint FileGroupDescriptorW = 0xC002;
    internal const uint FileContents = 0xC003;
    internal const int DescriptorSize = 592;
    internal const int MaxPayload = 16 * 1024 * 1024;
    internal const int MaxFiles = 1024;

    private const uint FdAttributes = 0x00000004;
    private const uint FdFileSize = 0x00000040;
    private const uint FdShowProgressUi = 0x00004000;
    private const uint FileAttributeDirectory = 0x00000010;
    private static readonly UnicodeEncoding StrictUnicode = new(false, false, true);
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal static byte[] EncodeText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        text = text.ReplaceLineEndings("\r\n");
        if (text.Contains('\0') ||
            StrictUnicode.GetByteCount(text) > RdpClipboardLimits.MaxTextBytes - 2)
        {
            throw new InvalidDataException(
                "Clipboard text is invalid or exceeds the supported size.");
        }

        return StrictUnicode.GetBytes(text + "\0");
    }

    internal static string DecodeText(byte[] data)
    {
        if (data.Length is 0 or > RdpClipboardLimits.MaxTextBytes)
        {
            throw new InvalidDataException("Invalid Unicode clipboard payload.");
        }

        // CF_UNICODETEXT ends at the first aligned NUL. Allocation padding may contain arbitrary bytes.
        var length = 0;
        while (length + 1 < data.Length && (data[length] != 0 || data[length + 1] != 0))
        {
            length += 2;
        }

        if (length == data.Length - 1)
        {
            throw new InvalidDataException("Invalid Unicode clipboard payload.");
        }

        try
        {
            return StrictUnicode.GetString(data, 0, length);
        }
        catch (DecoderFallbackException exception)
        {
            throw new InvalidDataException("Invalid Unicode clipboard payload.", exception);
        }
    }

    internal static byte[] EncodeFiles(IReadOnlyList<RdpWireClipboardFile> files)
    {
        ArgumentNullException.ThrowIfNull(files);
        if (files.Count is 0 or > RdpClipboardLimits.MaxFileCount)
        {
            throw new InvalidDataException("Invalid clipboard file count.");
        }

        byte[] data = new byte[checked(4 + files.Count * DescriptorSize)];
        BinaryPrimitives.WriteUInt32LittleEndian(data, (uint)files.Count);
        var total = 0UL;
        for (var index = 0; index < files.Count; index++)
        {
            var file = files[index];
            ValidateFileName(file.Name);
            if (file.IsDirectory
                    ? file.Length != 0 || !file.IsSizeKnown
                    : file.IsSizeKnown
                        ? file.Length > RdpClipboardLimits.MaxFileBytes
                        : file.Length != 0)
            {
                throw new InvalidDataException("Invalid clipboard file size.");
            }

            if (!file.IsDirectory && file.IsSizeKnown)
            {
                total = checked(total + file.Length);
                if (total > RdpClipboardLimits.MaxTotalBytes)
                {
                    throw new InvalidDataException("Clipboard files exceed the supported total size.");
                }
            }

            Span<byte> entry = data.AsSpan(4 + index * DescriptorSize, DescriptorSize);
            var flags = FdAttributes | FdShowProgressUi;
            if (!file.IsDirectory && file.IsSizeKnown)
            {
                flags |= FdFileSize;
            }

            BinaryPrimitives.WriteUInt32LittleEndian(
                entry,
                flags);
            BinaryPrimitives.WriteUInt32LittleEndian(
                entry[36..],
                file.IsDirectory ? FileAttributeDirectory : 0x80);
            BinaryPrimitives.WriteUInt32LittleEndian(entry[64..], (uint)(file.Length >> 32));
            BinaryPrimitives.WriteUInt32LittleEndian(entry[68..], (uint)file.Length);
            _ = StrictUnicode.GetBytes(file.Name, entry[72..]);
        }

        return data;
    }

    internal static IReadOnlyList<RdpWireClipboardFile> DecodeFiles(byte[] data)
    {
        if (data.Length is < 4 or > RdpClipboardLimits.MaxTextBytes)
        {
            throw new InvalidDataException("Invalid file descriptor payload.");
        }

        var count = BinaryPrimitives.ReadUInt32LittleEndian(data);
        if (count is 0 or > RdpClipboardLimits.MaxFileCount ||
            data.Length != 4L + count * DescriptorSize)
        {
            throw new InvalidDataException("Invalid file descriptor count.");
        }

        var files = new List<RdpWireClipboardFile>((int)count);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var total = 0UL;
        for (var index = 0; index < count; index++)
        {
            ReadOnlySpan<byte> entry =
                data.AsSpan(4 + index * DescriptorSize, DescriptorSize);
            var flags = BinaryPrimitives.ReadUInt32LittleEndian(entry);
            if ((flags & FdAttributes) == 0)
            {
                throw new InvalidDataException("Clipboard file attributes are missing.");
            }

            string name;
            try
            {
                name = StrictUnicode.GetString(entry[72..]);
            }
            catch (DecoderFallbackException exception)
            {
                throw new InvalidDataException("Invalid clipboard file name.", exception);
            }

            var terminator = name.IndexOf('\0');
            if (terminator < 0)
            {
                throw new InvalidDataException("Unterminated clipboard file name.");
            }

            name = name[..terminator];
            ValidateFileName(name);
            if (!names.Add(name))
            {
                throw new InvalidDataException("Duplicate clipboard file name.");
            }

            var directory =
                (BinaryPrimitives.ReadUInt32LittleEndian(entry[36..]) &
                 FileAttributeDirectory) != 0;
            var length =
                ((ulong)BinaryPrimitives.ReadUInt32LittleEndian(entry[64..]) << 32) |
                BinaryPrimitives.ReadUInt32LittleEndian(entry[68..]);
            var sizeKnown = (flags & FdFileSize) != 0;
            if (!directory &&
                (sizeKnown
                    ? length > RdpClipboardLimits.MaxFileBytes
                    : length != 0))
            {
                throw new InvalidDataException("Clipboard file size is missing or invalid.");
            }

            if (directory)
            {
                length = 0;
                sizeKnown = true;
            }
            else if (sizeKnown)
            {
                total = checked(total + length);
                if (total > RdpClipboardLimits.MaxTotalBytes)
                {
                    throw new InvalidDataException("Clipboard files exceed the supported total size.");
                }
            }

            files.Add(new RdpWireClipboardFile(
                name,
                directory,
                length,
                sizeKnown));
        }

        var fileNames = new HashSet<string>(
            files.Where(static file => !file.IsDirectory).Select(static file => file.Name),
            StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
        {
            for (var separator = file.Name.IndexOf('\\');
                 separator > 0;
                 separator = file.Name.IndexOf('\\', separator + 1))
            {
                if (fileNames.Contains(file.Name[..separator]))
                {
                    throw new InvalidDataException(
                        "Clipboard file and directory names conflict.");
                }
            }
        }

        return files;
    }

    internal static void ValidateFileName(string name)
    {
        if (string.IsNullOrEmpty(name) ||
            name.Length >= RdpClipboardLimits.MaxNameChars ||
            name.Contains('/'))
        {
            throw new InvalidDataException("Invalid clipboard file name.");
        }

        foreach (var part in name.Split('\\'))
        {
            var stem = part.Split('.')[0].TrimEnd(' ');
            if (part.Length == 0 ||
                part is "." or ".." ||
                part.EndsWith(' ') ||
                part.EndsWith('.') ||
                part.Any(static character =>
                    char.IsControl(character) ||
                    char.GetUnicodeCategory(character) ==
                        System.Globalization.UnicodeCategory.Format ||
                    "<>:\"/|?*".Contains(character)) ||
                IsReservedName(stem))
            {
                throw new InvalidDataException("Unsafe clipboard file name.");
            }
        }
    }

    private static bool IsReservedName(string stem) =>
        stem.Equals("CON", StringComparison.OrdinalIgnoreCase) ||
        stem.Equals("PRN", StringComparison.OrdinalIgnoreCase) ||
        stem.Equals("AUX", StringComparison.OrdinalIgnoreCase) ||
        stem.Equals("NUL", StringComparison.OrdinalIgnoreCase) ||
        stem.Equals("CONIN$", StringComparison.OrdinalIgnoreCase) ||
        stem.Equals("CONOUT$", StringComparison.OrdinalIgnoreCase) ||
        (stem.Length == 4 &&
         (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase) ||
          stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)) &&
         stem[3] is >= '0' and <= '9' or '¹' or '²' or '³');
}
