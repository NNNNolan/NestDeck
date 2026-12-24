using Avalonia;
using Avalonia.Input;
using NestDeck.Rdp;

namespace NestDeck.Models.Sessions;

internal enum RdpShortcut
{
    ControlAltDelete,
    ControlEscape,
    AltTab,
    WindowsLock
}

internal static class RdpInputMapping
{
    private const ushort ExtendedScanCodeBit = 0x100;
    private const int WheelDelta = 120;
    private const uint LowLevelKeyExtended = 0x01;
    private const uint LowLevelKeyUp = 0x80;
    private const uint VirtualKeyPause = 0x13;
    private const uint VirtualKeyPrintScreen = 0x2C;
    private const uint VirtualKeyNumLock = 0x90;

    private static readonly Dictionary<PhysicalKey, ushort> ScanCodes = new()
    {
        [PhysicalKey.Escape] = 0x01,
        [PhysicalKey.Digit1] = 0x02,
        [PhysicalKey.Digit2] = 0x03,
        [PhysicalKey.Digit3] = 0x04,
        [PhysicalKey.Digit4] = 0x05,
        [PhysicalKey.Digit5] = 0x06,
        [PhysicalKey.Digit6] = 0x07,
        [PhysicalKey.Digit7] = 0x08,
        [PhysicalKey.Digit8] = 0x09,
        [PhysicalKey.Digit9] = 0x0A,
        [PhysicalKey.Digit0] = 0x0B,
        [PhysicalKey.Minus] = 0x0C,
        [PhysicalKey.Equal] = 0x0D,
        [PhysicalKey.Backspace] = 0x0E,
        [PhysicalKey.Tab] = 0x0F,
        [PhysicalKey.Q] = 0x10,
        [PhysicalKey.W] = 0x11,
        [PhysicalKey.E] = 0x12,
        [PhysicalKey.R] = 0x13,
        [PhysicalKey.T] = 0x14,
        [PhysicalKey.Y] = 0x15,
        [PhysicalKey.U] = 0x16,
        [PhysicalKey.I] = 0x17,
        [PhysicalKey.O] = 0x18,
        [PhysicalKey.P] = 0x19,
        [PhysicalKey.BracketLeft] = 0x1A,
        [PhysicalKey.BracketRight] = 0x1B,
        [PhysicalKey.Enter] = 0x1C,
        [PhysicalKey.ControlLeft] = 0x1D,
        [PhysicalKey.A] = 0x1E,
        [PhysicalKey.S] = 0x1F,
        [PhysicalKey.D] = 0x20,
        [PhysicalKey.F] = 0x21,
        [PhysicalKey.G] = 0x22,
        [PhysicalKey.H] = 0x23,
        [PhysicalKey.J] = 0x24,
        [PhysicalKey.K] = 0x25,
        [PhysicalKey.L] = 0x26,
        [PhysicalKey.Semicolon] = 0x27,
        [PhysicalKey.Quote] = 0x28,
        [PhysicalKey.Backquote] = 0x29,
        [PhysicalKey.ShiftLeft] = 0x2A,
        [PhysicalKey.Backslash] = 0x2B,
        [PhysicalKey.IntlBackslash] = 0x56,
        [PhysicalKey.Z] = 0x2C,
        [PhysicalKey.X] = 0x2D,
        [PhysicalKey.C] = 0x2E,
        [PhysicalKey.V] = 0x2F,
        [PhysicalKey.B] = 0x30,
        [PhysicalKey.N] = 0x31,
        [PhysicalKey.M] = 0x32,
        [PhysicalKey.Comma] = 0x33,
        [PhysicalKey.Period] = 0x34,
        [PhysicalKey.Slash] = 0x35,
        [PhysicalKey.ShiftRight] = 0x36,
        [PhysicalKey.NumPadMultiply] = 0x37,
        [PhysicalKey.AltLeft] = 0x38,
        [PhysicalKey.Space] = 0x39,
        [PhysicalKey.CapsLock] = 0x3A,
        [PhysicalKey.F1] = 0x3B,
        [PhysicalKey.F2] = 0x3C,
        [PhysicalKey.F3] = 0x3D,
        [PhysicalKey.F4] = 0x3E,
        [PhysicalKey.F5] = 0x3F,
        [PhysicalKey.F6] = 0x40,
        [PhysicalKey.F7] = 0x41,
        [PhysicalKey.F8] = 0x42,
        [PhysicalKey.F9] = 0x43,
        [PhysicalKey.F10] = 0x44,
        [PhysicalKey.NumLock] = 0x45,
        [PhysicalKey.ScrollLock] = 0x46,
        [PhysicalKey.NumPad7] = 0x47,
        [PhysicalKey.NumPad8] = 0x48,
        [PhysicalKey.NumPad9] = 0x49,
        [PhysicalKey.NumPadSubtract] = 0x4A,
        [PhysicalKey.NumPad4] = 0x4B,
        [PhysicalKey.NumPad5] = 0x4C,
        [PhysicalKey.NumPad6] = 0x4D,
        [PhysicalKey.NumPadAdd] = 0x4E,
        [PhysicalKey.NumPad1] = 0x4F,
        [PhysicalKey.NumPad2] = 0x50,
        [PhysicalKey.NumPad3] = 0x51,
        [PhysicalKey.NumPad0] = 0x52,
        [PhysicalKey.NumPadDecimal] = 0x53,
        [PhysicalKey.IntlRo] = 0x73,
        [PhysicalKey.F11] = 0x57,
        [PhysicalKey.F12] = 0x58,
        [PhysicalKey.NumPadEqual] = 0x59,
        [PhysicalKey.IntlYen] = 0x7D,
        [PhysicalKey.Home] = 0x147,
        [PhysicalKey.ArrowUp] = 0x148,
        [PhysicalKey.PageUp] = 0x149,
        [PhysicalKey.NumPadDivide] = 0x135,
        [PhysicalKey.ArrowLeft] = 0x14B,
        [PhysicalKey.ArrowRight] = 0x14D,
        [PhysicalKey.End] = 0x14F,
        [PhysicalKey.ArrowDown] = 0x150,
        [PhysicalKey.PageDown] = 0x151,
        [PhysicalKey.Insert] = 0x152,
        [PhysicalKey.Delete] = 0x153,
        [PhysicalKey.NumPadEnter] = 0x11C,
        [PhysicalKey.ControlRight] = 0x11D,
        [PhysicalKey.AltRight] = 0x138,
        [PhysicalKey.MetaLeft] = 0x15B,
        [PhysicalKey.MetaRight] = 0x15C,
        [PhysicalKey.ContextMenu] = 0x15D,
        [PhysicalKey.PrintScreen] = 0x137,
    };

    private static readonly Dictionary<ushort, PhysicalKey>
        PhysicalKeysByScanCode = ScanCodes.ToDictionary(
            pair => pair.Value,
            pair => pair.Key);

    public static bool TryMapKeyboard(
        PhysicalKey key,
        bool release,
        out RdpInputEvent input)
    {
        input = default;
        if (!ScanCodes.TryGetValue(key, out var scanCode))
        {
            return false;
        }

        var flags = release
            ? RdpKeyboardFlags.Release
            : RdpKeyboardFlags.None;
        if ((scanCode & ExtendedScanCodeBit) != 0)
        {
            flags |= RdpKeyboardFlags.Extended;
            scanCode &= byte.MaxValue;
        }

        input = RdpInputEvent.Keyboard(scanCode, flags);
        return true;
    }

    public static bool TryMapHookKeyboard(
        uint virtualKeyCode,
        uint scanCode,
        uint hookFlags,
        out PhysicalKey key,
        out RdpInputEvent input)
    {
        key = default;
        input = default;

        if (scanCode is 0 or > byte.MaxValue)
        {
            return false;
        }

        var code = (ushort)scanCode;
        var isUp = (hookFlags & LowLevelKeyUp) != 0;
        var extended = (hookFlags & LowLevelKeyExtended) != 0;
        switch (virtualKeyCode)
        {
            case VirtualKeyPause:
                return false;
            case VirtualKeyPrintScreen:
                key = PhysicalKey.PrintScreen;
                code = 0x37;
                extended = true;
                break;
            case VirtualKeyNumLock:
                key = PhysicalKey.NumLock;
                code = 0x45;
                extended = false;
                break;
            default:
                var trackedScanCode = (ushort)(
                    code |
                    (extended ? ExtendedScanCodeBit : 0));
                if (!PhysicalKeysByScanCode.TryGetValue(
                        trackedScanCode,
                        out key))
                {
                    return false;
                }

                break;
        }

        var flags = isUp
            ? RdpKeyboardFlags.Release
            : RdpKeyboardFlags.None;
        if (extended)
        {
            flags |= RdpKeyboardFlags.Extended;
        }

        input = RdpInputEvent.Keyboard(code, flags);
        return true;
    }

    public static RdpInputEvent[] CreateSecureAttentionSequence() => CreateShortcut(RdpShortcut.ControlAltDelete);

    public static RdpInputEvent[] CreateShortcut(RdpShortcut shortcut)
    {
        ReadOnlySpan<PhysicalKey> keys = shortcut switch
        {
            RdpShortcut.ControlAltDelete => [PhysicalKey.ControlLeft, PhysicalKey.AltLeft, PhysicalKey.Delete],
            RdpShortcut.ControlEscape => [PhysicalKey.ControlLeft, PhysicalKey.Escape],
            RdpShortcut.AltTab => [PhysicalKey.AltLeft, PhysicalKey.Tab],
            RdpShortcut.WindowsLock => [PhysicalKey.MetaLeft, PhysicalKey.L],
            _ => throw new ArgumentOutOfRangeException(nameof(shortcut))
        };
        var sequence = new RdpInputEvent[keys.Length * 2];
        for (var index = 0; index < keys.Length; index++)
        {
            if (!TryMapKeyboard(keys[index], false, out sequence[index]) ||
                !TryMapKeyboard(keys[index], true, out sequence[^(index + 1)]))
            {
                throw new InvalidOperationException($"Unmapped shortcut key {keys[index]}");
            }
        }
        return sequence;
    }

    public static bool TryMapPointer(
        Point point,
        Size viewport,
        int frameWidth,
        int frameHeight,
        out int x,
        out int y)
    {
        x = 0;
        y = 0;
        if (!double.IsFinite(viewport.Width) || !double.IsFinite(viewport.Height) ||
            !double.IsFinite(point.X) || !double.IsFinite(point.Y) ||
            point.X < 0 || point.X >= viewport.Width || point.Y < 0 || point.Y >= viewport.Height ||
            frameWidth <= 0 || frameHeight <= 0)
        {
            return false;
        }

        x = Math.Min((int)(point.X / viewport.Width * frameWidth), frameWidth - 1);
        y = Math.Min((int)(point.Y / viewport.Height * frameHeight), frameHeight - 1);
        return true;
    }

    public static RdpMouseFlags BuildWheelFlags(
        bool horizontal,
        double delta)
    {
        if (delta == 0)
        {
            return RdpMouseFlags.None;
        }

        var amount = Math.Clamp(
            (int)Math.Round(Math.Abs(delta) * WheelDelta),
            1,
            byte.MaxValue);
        var flags = horizontal
            ? RdpMouseFlags.HorizontalWheel
            : RdpMouseFlags.Wheel;
        flags |= (RdpMouseFlags)amount;
        if (delta < 0)
        {
            flags |= RdpMouseFlags.WheelNegative;
        }

        return flags;
    }
}
