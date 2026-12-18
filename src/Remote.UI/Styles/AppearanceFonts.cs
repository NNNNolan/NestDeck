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
        ["Cascadia Code", "Cascadia Mono", "Consolas", "DejaVu Sans Mono", "Liberation Mono", "Courier New"];
    private static readonly Lazy<AppearanceFonts> Catalog = new(() => new(FontManager.Current));

    private readonly FontManager _manager;
    private readonly Lazy<(FontFamily[] Ui, FontFamily[] Terminal)> _choices;

    private AppearanceFonts(FontManager manager)
    {
        _manager = manager;
        _choices = new(LoadChoices);
        DefaultUi = FindAvailable("Segoe UI Variable Text", terminal: false)
            ?? FindAvailable("Segoe UI", terminal: false)
            ?? manager.DefaultFontFamily;
        DefaultTerminal = PreferredTerminalFonts
            .Select(name => FindAvailable(name, terminal: true))
            .FirstOrDefault(font => font is not null)
            ?? _choices.Value.Terminal.FirstOrDefault()
            ?? DefaultUi;
    }

    private (FontFamily[] Ui, FontFamily[] Terminal) LoadChoices()
    {
        var installed = _manager.SystemFonts
            .Where(font => AppearancePreferences.IsValidFontFamilyName(font.Name))
            .DistinctBy(font => font.Name, StringComparer.OrdinalIgnoreCase)
            .OrderBy(font => font.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(font => (Font: font, IsFixedPitch: IsFixedPitch(font.Name)))
            .Where(font => font.IsFixedPitch.HasValue)
            .ToArray();
        return (installed.Select(font => font.Font).ToArray(),
            installed.Where(font => font.IsFixedPitch is true).Select(font => font.Font).ToArray());
    }

    private FontFamily? FindAvailable(string name, bool terminal)
    {
        if (_choices.IsValueCreated)
        {
            return Find(terminal ? _choices.Value.Terminal : _choices.Value.Ui, name);
        }

        var font = Find(_manager.SystemFonts, name);
        if (font is null || !AppearancePreferences.IsValidFontFamilyName(font.Name))
        {
            return null;
        }

        var fixedPitch = IsFixedPitch(font.Name);
        return fixedPitch.HasValue && (!terminal || fixedPitch.Value) ? font : null;
    }

    private static unsafe bool? IsFixedPitch(string familyName)
    {
        using var typeface = SkiaSharp.SKFontManager.Default.MatchFamily(familyName);
        if (typeface is null)
        {
            return null;
        }

        const uint postTable = 0x706F7374;
        uint pitch;
        return typeface.TryGetTableData(postTable, 12, sizeof(uint), (IntPtr)(&pitch)) &&
               pitch != 0;
    }

    public FontFamily DefaultUi { get; }
    public FontFamily DefaultTerminal { get; }

    public static AppearanceFonts Current => Catalog.Value;

    public FontFamily Resolve(string? name, bool terminal)
    {
        return (name is null ? null : FindAvailable(name, terminal))
            ?? (terminal ? DefaultTerminal : DefaultUi);
    }

    public IReadOnlyList<AppearanceFont> Choices(string? saved, bool terminal)
    {
        var installed = terminal ? _choices.Value.Terminal : _choices.Value.Ui;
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
