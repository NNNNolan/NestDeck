using System.Buffers;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace NestDeck.Ssh.OhMyPosh;

/// <summary>
/// Produces a themed UTF-8 transcript from the prompt spans emitted by the remote Bash integration.
/// It never writes to the SSH channel. Missing or malformed prompt boundaries pass through unchanged.
/// </summary>
public sealed class LocalPromptTransformer
{
    private const int MaximumPromptBytes = 64 * 1024;
    private readonly OhMyPoshTheme _theme;
    private readonly string _hostName;
    private readonly string _userName;
    private readonly List<byte> _promptBytes = [];
    private readonly List<byte> _oscRaw = [];
    private readonly List<byte> _oscPayload = [];
    private bool _insidePrompt;
    private bool _escapePending;
    private bool _oscActive;
    private bool _oscEscapePending;
    private int _exitCode;
    private string _workingDirectory = string.Empty;

    public LocalPromptTransformer(
        OhMyPoshTheme theme,
        string hostName,
        string userName)
    {
        _theme = theme ?? throw new ArgumentNullException(nameof(theme));
        _hostName = Sanitize(hostName);
        _userName = Sanitize(userName);
    }

    public byte[] Transform(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty)
        {
            return [];
        }

        var output = new ArrayBufferWriter<byte>(data.Length + 64);
        foreach (var value in data)
        {
            ProcessByte(value, output);
        }

        return output.WrittenSpan.ToArray();
    }

    public byte[] FlushPending()
    {
        var output = new ArrayBufferWriter<byte>();
        if (_insidePrompt)
        {
            output.Write(CollectionsMarshal.AsSpan(_promptBytes));
        }
        else if (_oscActive)
        {
            output.Write(CollectionsMarshal.AsSpan(_oscRaw));
        }
        else if (_escapePending)
        {
            output.Write(stackalloc byte[] { 0x1b });
        }

        _promptBytes.Clear();
        _insidePrompt = false;
        _escapePending = false;
        ResetOsc();
        return output.WrittenSpan.ToArray();
    }

    private void ProcessByte(byte value, ArrayBufferWriter<byte> output)
    {
        if (_insidePrompt)
        {
            _promptBytes.Add(value);
            if (_promptBytes.Count > MaximumPromptBytes)
            {
                FlushPrompt(output);
                return;
            }

            if (_oscActive)
            {
                AppendOscByte(value, output);
                return;
            }

            if (_escapePending)
            {
                _escapePending = false;
                if (value == (byte)']')
                {
                    BeginOsc();
                }

                return;
            }

            if (value is (byte)'\r' or (byte)'\n')
            {
                FlushPrompt(output);
                return;
            }

            if (value == 0x1b)
            {
                _escapePending = true;
            }

            return;
        }

        if (_oscActive)
        {
            AppendOscByte(value, output);
            return;
        }

        if (_escapePending)
        {
            _escapePending = false;
            if (value == (byte)']')
            {
                BeginOsc();
                return;
            }

            output.Write(stackalloc byte[] { 0x1b, value });
            return;
        }

        if (value == 0x1b)
        {
            _escapePending = true;
            return;
        }

        output.Write(stackalloc byte[] { value });
    }

    private void BeginOsc()
    {
        _oscActive = true;
        _oscEscapePending = false;
        _oscPayload.Clear();
        _oscRaw.Clear();
        _oscRaw.Add(0x1b);
        _oscRaw.Add((byte)']');
    }

    private void AppendOscByte(byte value, ArrayBufferWriter<byte> output)
    {
        _oscRaw.Add(value);
        if (_oscEscapePending)
        {
            _oscEscapePending = false;
            if (value == (byte)'\\')
            {
                if (_oscPayload.Count != 0)
                {
                    _oscPayload.RemoveAt(_oscPayload.Count - 1);
                }

                CompleteOsc(output);
                return;
            }

            _oscEscapePending = value == 0x1b;
            _oscPayload.Add(value);
            return;
        }

        if (value == 0x07)
        {
            CompleteOsc(output);
            return;
        }

        if (value == 0x1b)
        {
            _oscEscapePending = true;
            _oscPayload.Add(value);
            return;
        }

        _oscPayload.Add(value);
    }

    private void CompleteOsc(ArrayBufferWriter<byte> output)
    {
        var payload = Encoding.UTF8.GetString(CollectionsMarshal.AsSpan(_oscPayload)).TrimEnd('\0');
        HandleOsc(payload, CollectionsMarshal.AsSpan(_oscRaw), output);
        ResetOsc();
    }

    private void HandleOsc(
        string payload,
        ReadOnlySpan<byte> raw,
        ArrayBufferWriter<byte> output)
    {
        if (TryReadPromptMarker(payload, out var marker))
        {
            if (marker == 'A')
            {
                if (!_insidePrompt)
                {
                    _promptBytes.Clear();
                    output.Write(raw);
                    _insidePrompt = true;
                }

                return;
            }

            if (marker == 'B')
            {
                if (_insidePrompt)
                {
                    var rendered = RenderPrompt();
                    if (rendered.Length != 0)
                    {
                        output.Write(rendered);
                        output.Write(raw);
                    }
                    else
                    {
                        output.Write(CollectionsMarshal.AsSpan(_promptBytes));
                    }

                    _promptBytes.Clear();
                    _insidePrompt = false;
                }
                else
                {
                    output.Write(raw);
                }

                return;
            }

            if (_insidePrompt)
            {
                if (marker == 'D')
                {
                    ReadExitCode(payload);
                }

                FlushPrompt(output);
                return;
            }

            if (marker == 'D')
            {
                ReadExitCode(payload);
                output.Write(raw);
                return;
            }
        }

        if (TryReadWorkingDirectory(payload, out var directory))
        {
            _workingDirectory = directory;
        }

        WriteIfVisible(raw, output);
    }

    private byte[] RenderPrompt()
    {
        var width = MeasurePromptWidth(CollectionsMarshal.AsSpan(_promptBytes));
        if (width is < 1 or > 400)
        {
            return [];
        }

        try
        {
            return _theme.Render(
                new OhMyPoshPromptContext(
                    _hostName,
                    _userName,
                    _workingDirectory,
                    _exitCode));
        }
        catch (InvalidDataException)
        {
            return [];
        }
    }

    private void WriteIfVisible(ReadOnlySpan<byte> raw, ArrayBufferWriter<byte> output)
    {
        if (!_insidePrompt)
        {
            output.Write(raw);
        }
    }

    private void FlushPrompt(ArrayBufferWriter<byte> output)
    {
        if (_promptBytes.Count != 0)
        {
            output.Write(CollectionsMarshal.AsSpan(_promptBytes));
            _promptBytes.Clear();
        }

        _insidePrompt = false;
        _escapePending = false;
        ResetOsc();
    }

    private void ResetOsc()
    {
        _oscActive = false;
        _oscEscapePending = false;
        _oscRaw.Clear();
        _oscPayload.Clear();
    }

    private void ReadExitCode(string payload)
    {
        var parts = payload.Split(';');
        if (parts.Length >= 3 &&
            parts[0] == "133" &&
            parts[1] == "D" &&
            int.TryParse(
                parts[2],
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out var exitCode))
        {
            _exitCode = exitCode;
        }
    }

    private static bool TryReadPromptMarker(string payload, out char marker)
    {
        marker = default;
        var parts = payload.Split(';');
        if (parts.Length < 2 || parts[0] != "133" || parts[1].Length != 1)
        {
            return false;
        }

        marker = parts[1][0];
        return true;
    }

    private static bool TryReadWorkingDirectory(string payload, out string directory)
    {
        directory = string.Empty;
        if (!payload.StartsWith("7;", StringComparison.Ordinal))
        {
            return false;
        }

        var value = payload[2..];
        if (Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
            uri.IsFile &&
            uri.Query.Length == 0 &&
            uri.Fragment.Length == 0)
        {
            try
            {
                value = Uri.UnescapeDataString(uri.AbsolutePath);
            }
            catch (ArgumentException)
            {
                return false;
            }
        }

        if (!value.StartsWith('/') || value.Length > 4096 ||
            value.Any(char.IsControl))
        {
            return false;
        }

        directory = value;
        return true;
    }

    private static int MeasurePromptWidth(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty)
        {
            return 0;
        }

        var text = Encoding.UTF8.GetString(bytes);
        var cells = 0;
        var escape = false;
        var csi = false;
        var osc = false;
        var oscEscape = false;
        foreach (var rune in text.EnumerateRunes())
        {
            var value = rune.Value;
            if (osc)
            {
                if (value == 0x07)
                {
                    osc = false;
                }
                else if (oscEscape && value == '\\')
                {
                    osc = false;
                    oscEscape = false;
                }
                else
                {
                    oscEscape = value == 0x1b;
                }

                continue;
            }

            if (csi)
            {
                if (value is >= 0x40 and <= 0x7e)
                {
                    csi = false;
                }

                continue;
            }

            if (escape)
            {
                escape = false;
                if (value == '[')
                {
                    csi = true;
                }
                else if (value == ']')
                {
                    osc = true;
                    oscEscape = false;
                }

                continue;
            }

            if (value == 0x1b)
            {
                escape = true;
                continue;
            }

            if (value is '\r' or '\n')
            {
                return -1;
            }

            cells += RuneWidth(rune);
        }

        return cells;
    }

    private static int RuneWidth(Rune rune)
    {
        var category = Rune.GetUnicodeCategory(rune);
        if (category is UnicodeCategory.NonSpacingMark or
            UnicodeCategory.EnclosingMark or
            UnicodeCategory.Format or
            UnicodeCategory.Control)
        {
            return 0;
        }

        var value = rune.Value;
        return value is >= 0x1100 and <= 0x115F or
            >= 0x2E80 and <= 0xA4CF or
            >= 0xAC00 and <= 0xD7A3 or
            >= 0xF900 and <= 0xFAFF or
            >= 0xFE10 and <= 0xFE6F or
            >= 0xFF00 and <= 0xFF60 or
            >= 0xFFE0 and <= 0xFFE6 or
            >= 0x1F300 and <= 0x1FAFF
            ? 2
            : 1;
    }

    private static string Sanitize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(Math.Min(value.Length, 256));
        foreach (var character in value)
        {
            if (!char.IsControl(character) && builder.Length < 256)
            {
                builder.Append(character);
            }
        }

        return builder.ToString();
    }
}
