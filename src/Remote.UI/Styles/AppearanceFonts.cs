using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Avalonia.Media;
using Remote.UI.Models.Settings;
using Remote.UI.Resources;

namespace Remote.UI.Styles;

public sealed record AppearanceFont(string? Name, FontFamily Family)
{
    public bool IsMissing => Name is not null &&
        !string.Equals(Name, Family.Name, StringComparison.OrdinalIgnoreCase);

    public string? MissingText => IsMissing
        ? Strings.Format("SettingsFontMissing", Name!, Family.Name)
        : null;

    public override string ToString() => Name ??
        Strings.Format("SettingsFontDefault", Family.Name);
}

internal sealed class AppearanceFonts
{
    private static readonly string[] PreferredTerminalFonts =
        ["Cascadia Mono", "Consolas", "DejaVu Sans Mono", "Liberation Mono", "Courier New"];
    private static readonly Lazy<AppearanceFonts> Catalog = new(() => new(FontManager.Current));
    private static readonly byte[] PostTablePitch = GC.AllocateArray<byte>(4, pinned: true);

    private readonly FontFamily[] _installed;
    private readonly FontFamily[] _monospace;

    private AppearanceFonts(FontManager manager)
    {
        var installed = manager.SystemFonts
            .Where(font => AppearancePreferences.IsValidFontFamilyName(font.Name))
            .DistinctBy(font => font.Name, StringComparer.OrdinalIgnoreCase)
            .OrderBy(font => font.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(font => (Font: font, IsFixedPitch: IsFixedPitch(font.Name)))
            .Where(font => font.IsFixedPitch.HasValue)
            .ToArray();
        _installed = installed.Select(font => font.Font).ToArray();
        _monospace = installed
            .Where(font => font.IsFixedPitch is true)
            .Select(font => font.Font)
            .ToArray();
        DefaultUi = manager.DefaultFontFamily;
        DefaultTerminal = PreferredTerminalFonts
            .Select(name => Find(_monospace, name))
            .FirstOrDefault(font => font is not null)
            ?? _monospace.FirstOrDefault()
            ?? DefaultUi;
    }

    private static bool? IsFixedPitch(string familyName)
    {
        var typeface = SkiaSharp.SKFontManager.Default.MatchFamily(familyName);
        if (typeface is null)
        {
            return null;
        }

        const uint postTable = 0x706F7374;
        return typeface.TryGetTableData(
                   postTable,
                   offset: 12,
                   length: PostTablePitch.Length,
                   Marshal.UnsafeAddrOfPinnedArrayElement(PostTablePitch, 0)) &&
               BinaryPrimitives.ReadUInt32BigEndian(PostTablePitch) != 0;
    }

    public FontFamily DefaultUi { get; }
    public FontFamily DefaultTerminal { get; }

    public static AppearanceFonts Current => Catalog.Value;

    public FontFamily Resolve(string? name, bool terminal)
    {
        var installed = terminal ? _monospace : _installed;
        return (name is null ? null : Find(installed, name))
            ?? (terminal ? DefaultTerminal : DefaultUi);
    }

    public IReadOnlyList<AppearanceFont> Choices(string? saved, bool terminal)
    {
        var installed = terminal ? _monospace : _installed;
        var fallback = terminal ? DefaultTerminal : DefaultUi;
        var choices = new List<AppearanceFont>(installed.Length + 2)
        {
            new(null, fallback)
        };
        choices.AddRange(installed.Select(font => new AppearanceFont(font.Name, font)));
        if (saved is not null && Find(installed, saved) is null)
        {
            choices.Insert(1, new AppearanceFont(saved, fallback));
        }

        return choices;
    }

    private static FontFamily? Find(IEnumerable<FontFamily> fonts, string name) =>
        fonts.FirstOrDefault(font =>
            string.Equals(name, font.Name, StringComparison.OrdinalIgnoreCase));
}
