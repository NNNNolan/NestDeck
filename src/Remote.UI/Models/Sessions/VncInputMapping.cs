using System.Text;
using Avalonia;
using Avalonia.Input;

namespace Remote.UI.Models.Sessions;

internal static class VncInputMapping
{
    internal enum KeyboardPlatform
    {
        Windows,
        MacOS,
        Other
    }

    internal const uint ControlL = 0xFFE3;
    internal const uint ControlR = 0xFFE4;
    internal const uint ShiftL = 0xFFE1;
    internal const uint ShiftR = 0xFFE2;
    internal const uint AltL = 0xFFE9;
    internal const uint AltR = 0xFFEA;
    internal const uint SuperL = 0xFFEB;
    internal const uint SuperR = 0xFFEC;

    internal static KeyboardPlatform CurrentPlatform =>
        OperatingSystem.IsWindows()
            ? KeyboardPlatform.Windows
            : OperatingSystem.IsMacOS()
                ? KeyboardPlatform.MacOS
                : KeyboardPlatform.Other;

    internal static (uint Keysym, uint ScanCode) MapPhysicalKey(
        PhysicalKey key) =>
        Keys.TryGetValue(key, out var entry) ? entry : (0, 0);

    internal static bool IsTextKey(Key key, string? keySymbol)
    {
        if (!string.IsNullOrEmpty(keySymbol))
        {
            return !keySymbol.Any(char.IsControl);
        }

        return key is >= Key.A and <= Key.Z or
                   >= Key.D0 and <= Key.D9 or
                   Key.Space or
                   Key.OemSemicolon or Key.Oem1 or
                   Key.OemPlus or
                   Key.OemComma or
                   Key.OemMinus or
                   Key.OemPeriod or
                   Key.OemQuestion or Key.Oem2 or
                   Key.OemTilde or Key.Oem3 or
                   Key.OemOpenBrackets or Key.Oem4 or
                   Key.OemPipe or Key.Oem5 or
                   Key.OemCloseBrackets or Key.Oem6 or
                   Key.OemQuotes or Key.Oem7 or
                   Key.OemBackslash or Key.Oem102;
    }

    internal static bool IsShortcut(
        KeyModifiers modifiers,
        string? keySymbol,
        KeyboardPlatform platform)
    {
        var chord = modifiers &
                    (KeyModifiers.Control |
                     KeyModifiers.Alt |
                     KeyModifiers.Meta);
        if (chord == KeyModifiers.None)
        {
            return false;
        }

        var printable = !string.IsNullOrEmpty(keySymbol) &&
                        !keySymbol.Any(char.IsControl);
        return !printable || platform switch
        {
            KeyboardPlatform.MacOS => chord != KeyModifiers.Alt,
            KeyboardPlatform.Windows =>
                chord != (KeyModifiers.Control | KeyModifiers.Alt),
            _ => true
        };
    }

    internal static bool IsCharacterModifier(uint keysym) =>
        keysym is ControlL or ControlR or AltL or AltR;

    internal static bool IsModifier(uint keysym) =>
        keysym is >= ShiftL and <= 0xFFEE or 0xFF7F or 0xFF14;

    internal static uint ToTextKeysym(Rune rune) => rune.Value switch
    {
        '\n' => 0xFF0D,
        '\t' => 0xFF09,
        >= 0x20 and <= 0x7E or >= 0xA0 and <= 0xFF => (uint)rune.Value,
        _ => 0x01000000u | (uint)rune.Value
    };

    internal static bool TryMapPointer(
        Point point,
        Size viewport,
        int frameWidth,
        int frameHeight,
        bool clampOutside,
        out int x,
        out int y)
    {
        x = 0;
        y = 0;
        if (viewport.Width <= 0 ||
            viewport.Height <= 0 ||
            frameWidth <= 0 ||
            frameHeight <= 0)
        {
            return false;
        }

        var scale = Math.Min(
            viewport.Width / frameWidth,
            viewport.Height / frameHeight);
        if (scale <= 0)
        {
            return false;
        }

        var renderedWidth = frameWidth * scale;
        var renderedHeight = frameHeight * scale;
        var left = (viewport.Width - renderedWidth) / 2;
        var top = (viewport.Height - renderedHeight) / 2;
        if (!clampOutside &&
            (point.X < left ||
             point.X >= left + renderedWidth ||
             point.Y < top ||
             point.Y >= top + renderedHeight))
        {
            return false;
        }

        x = Math.Clamp(
            (int)Math.Floor((point.X - left) / scale),
            0,
            frameWidth - 1);
        y = Math.Clamp(
            (int)Math.Floor((point.Y - top) / scale),
            0,
            frameHeight - 1);
        return true;
    }

    private static readonly Dictionary<PhysicalKey, (uint Keysym, uint ScanCode)>
        Keys = new()
        {
            [PhysicalKey.Escape] = (0xFF1B, 0x01),
            [PhysicalKey.Digit1] = ('1', 0x02),
            [PhysicalKey.Digit2] = ('2', 0x03),
            [PhysicalKey.Digit3] = ('3', 0x04),
            [PhysicalKey.Digit4] = ('4', 0x05),
            [PhysicalKey.Digit5] = ('5', 0x06),
            [PhysicalKey.Digit6] = ('6', 0x07),
            [PhysicalKey.Digit7] = ('7', 0x08),
            [PhysicalKey.Digit8] = ('8', 0x09),
            [PhysicalKey.Digit9] = ('9', 0x0A),
            [PhysicalKey.Digit0] = ('0', 0x0B),
            [PhysicalKey.Minus] = ('-', 0x0C),
            [PhysicalKey.Equal] = ('=', 0x0D),
            [PhysicalKey.Backspace] = (0xFF08, 0x0E),
            [PhysicalKey.Tab] = (0xFF09, 0x0F),
            [PhysicalKey.Q] = ('q', 0x10),
            [PhysicalKey.W] = ('w', 0x11),
            [PhysicalKey.E] = ('e', 0x12),
            [PhysicalKey.R] = ('r', 0x13),
            [PhysicalKey.T] = ('t', 0x14),
            [PhysicalKey.Y] = ('y', 0x15),
            [PhysicalKey.U] = ('u', 0x16),
            [PhysicalKey.I] = ('i', 0x17),
            [PhysicalKey.O] = ('o', 0x18),
            [PhysicalKey.P] = ('p', 0x19),
            [PhysicalKey.BracketLeft] = ('[', 0x1A),
            [PhysicalKey.BracketRight] = (']', 0x1B),
            [PhysicalKey.Enter] = (0xFF0D, 0x1C),
            [PhysicalKey.ControlLeft] = (ControlL, 0x1D),
            [PhysicalKey.A] = ('a', 0x1E),
            [PhysicalKey.S] = ('s', 0x1F),
            [PhysicalKey.D] = ('d', 0x20),
            [PhysicalKey.F] = ('f', 0x21),
            [PhysicalKey.G] = ('g', 0x22),
            [PhysicalKey.H] = ('h', 0x23),
            [PhysicalKey.J] = ('j', 0x24),
            [PhysicalKey.K] = ('k', 0x25),
            [PhysicalKey.L] = ('l', 0x26),
            [PhysicalKey.Semicolon] = (';', 0x27),
            [PhysicalKey.Quote] = ('\'', 0x28),
            [PhysicalKey.Backquote] = ('`', 0x29),
            [PhysicalKey.ShiftLeft] = (ShiftL, 0x2A),
            [PhysicalKey.Backslash] = ('\\', 0x2B),
            [PhysicalKey.Z] = ('z', 0x2C),
            [PhysicalKey.X] = ('x', 0x2D),
            [PhysicalKey.C] = ('c', 0x2E),
            [PhysicalKey.V] = ('v', 0x2F),
            [PhysicalKey.B] = ('b', 0x30),
            [PhysicalKey.N] = ('n', 0x31),
            [PhysicalKey.M] = ('m', 0x32),
            [PhysicalKey.Comma] = (',', 0x33),
            [PhysicalKey.Period] = ('.', 0x34),
            [PhysicalKey.Slash] = ('/', 0x35),
            [PhysicalKey.ShiftRight] = (ShiftR, 0x36),
            [PhysicalKey.NumPadMultiply] = (0xFFAA, 0x37),
            [PhysicalKey.AltLeft] = (AltL, 0x38),
            [PhysicalKey.Space] = (' ', 0x39),
            [PhysicalKey.CapsLock] = (0xFFE5, 0x3A),
            [PhysicalKey.F1] = (0xFFBE, 0x3B),
            [PhysicalKey.F2] = (0xFFBF, 0x3C),
            [PhysicalKey.F3] = (0xFFC0, 0x3D),
            [PhysicalKey.F4] = (0xFFC1, 0x3E),
            [PhysicalKey.F5] = (0xFFC2, 0x3F),
            [PhysicalKey.F6] = (0xFFC3, 0x40),
            [PhysicalKey.F7] = (0xFFC4, 0x41),
            [PhysicalKey.F8] = (0xFFC5, 0x42),
            [PhysicalKey.F9] = (0xFFC6, 0x43),
            [PhysicalKey.F10] = (0xFFC7, 0x44),
            [PhysicalKey.NumLock] = (0xFF7F, 0x45),
            [PhysicalKey.ScrollLock] = (0xFF14, 0x46),
            [PhysicalKey.NumPad7] = (0xFF95, 0x47),
            [PhysicalKey.NumPad8] = (0xFF97, 0x48),
            [PhysicalKey.NumPad9] = (0xFF9A, 0x49),
            [PhysicalKey.NumPadSubtract] = (0xFFAD, 0x4A),
            [PhysicalKey.NumPad4] = (0xFF96, 0x4B),
            [PhysicalKey.NumPad5] = (0xFF9D, 0x4C),
            [PhysicalKey.NumPad6] = (0xFF98, 0x4D),
            [PhysicalKey.NumPadAdd] = (0xFFAB, 0x4E),
            [PhysicalKey.NumPad1] = (0xFF9C, 0x4F),
            [PhysicalKey.NumPad2] = (0xFF99, 0x50),
            [PhysicalKey.NumPad3] = (0xFF9B, 0x51),
            [PhysicalKey.NumPad0] = (0xFF9E, 0x52),
            [PhysicalKey.NumPadDecimal] = (0xFF9F, 0x53),
            [PhysicalKey.IntlBackslash] = ('<', 0x56),
            [PhysicalKey.F11] = (0xFFC8, 0x57),
            [PhysicalKey.F12] = (0xFFC9, 0x58),
            [PhysicalKey.NumPadEnter] = (0xFF8D, 0x11C),
            [PhysicalKey.ControlRight] = (ControlR, 0x11D),
            [PhysicalKey.NumPadDivide] = (0xFFAF, 0x135),
            [PhysicalKey.PrintScreen] = (0xFF61, 0x137),
            [PhysicalKey.AltRight] = (AltR, 0x138),
            [PhysicalKey.Pause] = (0xFF13, 0),
            [PhysicalKey.Home] = (0xFF50, 0x147),
            [PhysicalKey.ArrowUp] = (0xFF52, 0x148),
            [PhysicalKey.PageUp] = (0xFF55, 0x149),
            [PhysicalKey.ArrowLeft] = (0xFF51, 0x14B),
            [PhysicalKey.ArrowRight] = (0xFF53, 0x14D),
            [PhysicalKey.End] = (0xFF57, 0x14F),
            [PhysicalKey.ArrowDown] = (0xFF54, 0x150),
            [PhysicalKey.PageDown] = (0xFF56, 0x151),
            [PhysicalKey.Insert] = (0xFF63, 0x152),
            [PhysicalKey.Delete] = (0xFFFF, 0x153),
            [PhysicalKey.MetaLeft] = (SuperL, 0x15B),
            [PhysicalKey.MetaRight] = (SuperR, 0x15C),
            [PhysicalKey.ContextMenu] = (0xFF67, 0x15D),
            [PhysicalKey.NumPadEqual] = (0xFFBD, 0x59),
            [PhysicalKey.F13] = (0xFFCA, 0x64),
            [PhysicalKey.F14] = (0xFFCB, 0x65),
            [PhysicalKey.F15] = (0xFFCC, 0x66),
            [PhysicalKey.F16] = (0xFFCD, 0x67),
            [PhysicalKey.F17] = (0xFFCE, 0x68),
            [PhysicalKey.F18] = (0xFFCF, 0x69),
            [PhysicalKey.F19] = (0xFFD0, 0x6A),
            [PhysicalKey.F20] = (0xFFD1, 0x6B),
            [PhysicalKey.F21] = (0xFFD2, 0x6C),
            [PhysicalKey.F22] = (0xFFD3, 0x6D),
            [PhysicalKey.F23] = (0xFFD4, 0x6E),
            [PhysicalKey.F24] = (0xFFD5, 0x76)
        };
}
