using Avalonia.Input;

namespace Remote.UI.Models.Settings;

[Flags]
public enum LauncherShortcutModifiers
{
    None = 0,
    Alt = 1,
    Control = 2,
    Shift = 4,
    Windows = 8
}

public enum LauncherShortcutKey
{
    A,
    B,
    C,
    D,
    E,
    F,
    G,
    H,
    I,
    J,
    K,
    L,
    M,
    N,
    O,
    P,
    Q,
    R,
    S,
    T,
    U,
    V,
    W,
    X,
    Y,
    Z,
    D0,
    D1,
    D2,
    D3,
    D4,
    D5,
    D6,
    D7,
    D8,
    D9,
    F1,
    F2,
    F3,
    F4,
    F5,
    F6,
    F7,
    F8,
    F9,
    F10,
    F11,
    F12,
    F13,
    F14,
    F15,
    F16,
    F17,
    F18,
    F19,
    F20,
    F21,
    F22,
    F23,
    F24,
    Space,
    Tab,
    Enter,
    Home,
    End,
    PageUp,
    PageDown,
    Insert,
    Delete,
    Left,
    Up,
    Right,
    Down,
    NumPad0,
    NumPad1,
    NumPad2,
    NumPad3,
    NumPad4,
    NumPad5,
    NumPad6,
    NumPad7,
    NumPad8,
    NumPad9
}

public readonly record struct LauncherShortcut(
    LauncherShortcutModifiers Modifiers,
    LauncherShortcutKey PrimaryKey)
{
    public static LauncherShortcut PlatformDefault { get; } =
        new(LauncherShortcutModifiers.Alt, LauncherShortcutKey.M);

    public uint VirtualKey => PrimaryKey switch
    {
        >= LauncherShortcutKey.A and <= LauncherShortcutKey.Z =>
            (uint)('A' + PrimaryKey - LauncherShortcutKey.A),
        >= LauncherShortcutKey.D0 and <= LauncherShortcutKey.D9 =>
            (uint)('0' + PrimaryKey - LauncherShortcutKey.D0),
        >= LauncherShortcutKey.F1 and <= LauncherShortcutKey.F24 =>
            (uint)(0x70 + PrimaryKey - LauncherShortcutKey.F1),
        LauncherShortcutKey.Space => 0x20,
        LauncherShortcutKey.Tab => 0x09,
        LauncherShortcutKey.Enter => 0x0D,
        LauncherShortcutKey.Home => 0x24,
        LauncherShortcutKey.End => 0x23,
        LauncherShortcutKey.PageUp => 0x21,
        LauncherShortcutKey.PageDown => 0x22,
        LauncherShortcutKey.Insert => 0x2D,
        LauncherShortcutKey.Delete => 0x2E,
        LauncherShortcutKey.Left => 0x25,
        LauncherShortcutKey.Up => 0x26,
        LauncherShortcutKey.Right => 0x27,
        LauncherShortcutKey.Down => 0x28,
        >= LauncherShortcutKey.NumPad0 and <= LauncherShortcutKey.NumPad9 =>
            (uint)(0x60 + PrimaryKey - LauncherShortcutKey.NumPad0),
        _ => throw new InvalidOperationException(
            $"Unsupported shortcut key {PrimaryKey}.")
    };

    public uint WindowsModifiers => (uint)Modifiers;

    public string Text => string.Join(
        '+',
        FormatModifiers(Modifiers).Append(GetKeyName(PrimaryKey)));

    public bool HasModifier => Modifiers != LauncherShortcutModifiers.None;

    public static LauncherShortcut Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new InvalidDataException(
                "A launcher shortcut is required.");
        }

        var parts = text.Split(
            '+',
            StringSplitOptions.TrimEntries |
            StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2)
        {
            throw new InvalidDataException(
                "A launcher shortcut requires modifiers and a main key.");
        }

        if (!TryParseKey(parts[^1], out var key))
        {
            throw new InvalidDataException(
                $"Unsupported launcher shortcut key '{parts[^1]}'.");
        }

        var modifiers = LauncherShortcutModifiers.None;
        for (var index = 0; index < parts.Length - 1; index++)
        {
            var modifier = parts[index].ToLowerInvariant() switch
            {
                "ctrl" or "control" => LauncherShortcutModifiers.Control,
                "alt" => LauncherShortcutModifiers.Alt,
                "shift" => LauncherShortcutModifiers.Shift,
                "win" or "windows" or "meta" =>
                    LauncherShortcutModifiers.Windows,
                _ => throw new InvalidDataException(
                    $"Unsupported launcher shortcut modifier '{parts[index]}'.")
            };
            if ((modifiers & modifier) != 0)
            {
                throw new InvalidDataException(
                    $"Launcher shortcut modifier '{parts[index]}' is repeated.");
            }

            modifiers |= modifier;
        }

        if (modifiers == LauncherShortcutModifiers.None)
        {
            throw new InvalidDataException(
                "A launcher shortcut requires at least one modifier.");
        }

        return new LauncherShortcut(modifiers, key);
    }

    public static bool TryCreate(
        Key key,
        KeyModifiers keyModifiers,
        out LauncherShortcut shortcut)
    {
        var modifiers = LauncherShortcutModifiers.None;
        if (keyModifiers.HasFlag(KeyModifiers.Control))
        {
            modifiers |= LauncherShortcutModifiers.Control;
        }

        if (keyModifiers.HasFlag(KeyModifiers.Alt))
        {
            modifiers |= LauncherShortcutModifiers.Alt;
        }

        if (keyModifiers.HasFlag(KeyModifiers.Shift))
        {
            modifiers |= LauncherShortcutModifiers.Shift;
        }

        if (keyModifiers.HasFlag(KeyModifiers.Meta))
        {
            modifiers |= LauncherShortcutModifiers.Windows;
        }

        if (modifiers == LauncherShortcutModifiers.None ||
            !Enum.TryParse<LauncherShortcutKey>(
                key.ToString(),
                ignoreCase: false,
                out var primaryKey) ||
            !Enum.IsDefined(typeof(LauncherShortcutKey), primaryKey))
        {
            shortcut = default;
            return false;
        }

        shortcut = new LauncherShortcut(modifiers, primaryKey);
        return true;
    }

    public bool Matches(
        Key key,
        KeyModifiers keyModifiers,
        bool isComposing = false)
    {
        return !isComposing &&
            TryCreate(key, keyModifiers, out var shortcut) &&
            shortcut == this;
    }

    public bool MatchesVirtualKey(
        uint virtualKey,
        LauncherShortcutModifiers heldModifiers)
    {
        return virtualKey == VirtualKey && heldModifiers == Modifiers;
    }

    public static bool IsModifierKey(Key key)
    {
        return key is
            Key.LeftCtrl or Key.RightCtrl or
            Key.LeftAlt or Key.RightAlt or
            Key.LeftShift or Key.RightShift or
            Key.LWin or Key.RWin;
    }

    private static IEnumerable<string> FormatModifiers(
        LauncherShortcutModifiers modifiers)
    {
        if (modifiers.HasFlag(LauncherShortcutModifiers.Control))
        {
            yield return "Ctrl";
        }

        if (modifiers.HasFlag(LauncherShortcutModifiers.Alt))
        {
            yield return "Alt";
        }

        if (modifiers.HasFlag(LauncherShortcutModifiers.Shift))
        {
            yield return "Shift";
        }

        if (modifiers.HasFlag(LauncherShortcutModifiers.Windows))
        {
            yield return "Win";
        }
    }

    private static string GetKeyName(LauncherShortcutKey key)
    {
        return key switch
        {
            >= LauncherShortcutKey.D0 and <= LauncherShortcutKey.D9 =>
                ((char)('0' + key - LauncherShortcutKey.D0)).ToString(),
            >= LauncherShortcutKey.NumPad0 and <= LauncherShortcutKey.NumPad9 =>
                $"Num{(int)(key - LauncherShortcutKey.NumPad0)}",
            _ => key.ToString()
        };
    }

    private static bool TryParseKey(
        string text,
        out LauncherShortcutKey key)
    {
        if (text.Length == 1 && char.IsAsciiDigit(text[0]))
        {
            return Enum.TryParse(
                $"D{text}",
                ignoreCase: false,
                out key) &&
                Enum.IsDefined(typeof(LauncherShortcutKey), key);
        }

        if (text.Length == 4 &&
            text.StartsWith("Num", StringComparison.OrdinalIgnoreCase) &&
            char.IsAsciiDigit(text[3]))
        {
            return Enum.TryParse(
                $"NumPad{text[3]}",
                ignoreCase: false,
                out key) &&
                Enum.IsDefined(typeof(LauncherShortcutKey), key);
        }

        return Enum.TryParse(
            text,
            ignoreCase: true,
            out key) &&
            Enum.IsDefined(typeof(LauncherShortcutKey), key);
    }
}
