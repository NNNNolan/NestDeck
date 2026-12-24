using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace NestDeck.Ssh.OhMyPosh;

public sealed record OhMyPoshPromptContext(
    string HostName,
    string UserName,
    string WorkingDirectory,
    int ExitCode);

public sealed class OhMyPoshTheme
{
    private const int MaximumSegments = 64;
    private const int MaximumTemplateCharacters = 512;
    private const int MaximumRenderedCharacters = 2048;
    private const int MaximumPaletteEntries = 64;
    private const int MaximumPaletteDepth = 8;
    private const int MaximumColorCharacters = 32;
    private static readonly Regex Placeholder = new(
        @"\{\{\s*\.([A-Za-z]+)\s*\}\}",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex TemplateToken = new(
        @"\{\{.*?\}\}",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.Singleline);
    private readonly Segment[] _segments;
    private readonly IReadOnlyDictionary<string, string> _palette;
    private readonly bool _finalSpace;

    private OhMyPoshTheme(
        string name,
        Segment[] segments,
        bool usesPowerlineGlyphs,
        IReadOnlyDictionary<string, string> palette,
        bool finalSpace)
    {
        Name = name;
        _segments = segments;
        UsesPowerlineGlyphs = usesPowerlineGlyphs;
        _palette = palette;
        _finalSpace = finalSpace;
    }

    public string Name { get; }

    public bool UsesPowerlineGlyphs { get; }

    public static OhMyPoshTheme Parse(string name, ReadOnlySpan<byte> utf8Json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (utf8Json.IsEmpty)
        {
            throw new InvalidDataException("The Oh My Posh theme is empty.");
        }

        try
        {
            using var document = JsonDocument.Parse(utf8Json.ToArray());
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("blocks", out var blocks) ||
                blocks.ValueKind != JsonValueKind.Array ||
                blocks.GetArrayLength() == 0)
            {
                throw new InvalidDataException("The Oh My Posh theme has no blocks.");
            }

            var palette = ReadPalette(root);
            var segments = new List<Segment>();
            foreach (var block in blocks.EnumerateArray())
            {
                if (block.ValueKind != JsonValueKind.Object ||
                    !block.TryGetProperty("segments", out var items) ||
                    items.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                foreach (var item in items.EnumerateArray())
                {
                    if (segments.Count >= MaximumSegments)
                    {
                        break;
                    }

                    if (item.ValueKind != JsonValueKind.Object ||
                        !TryReadString(item, "type", 64, out var type) ||
                        string.IsNullOrWhiteSpace(type))
                    {
                        continue;
                    }

                    _ = TryReadString(item, "style", 32, out var style);
                    _ = TryReadString(item, "foreground", 32, out var foreground);
                    _ = TryReadString(item, "background", 32, out var background);
                    _ = TryReadString(item, "powerline_symbol", 8, out var powerline);
                    _ = TryReadString(item, "template", MaximumTemplateCharacters, out var template);
                    segments.Add(new Segment(
                        type,
                        style,
                        foreground,
                        background,
                        Sanitize(powerline),
                        template));
                }
            }

            if (segments.Count == 0)
            {
                throw new InvalidDataException("The Oh My Posh theme has no renderable segments.");
            }

            var usesPowerlineGlyphs = segments.Any(segment =>
                string.Equals(segment.Style, "powerline", StringComparison.OrdinalIgnoreCase) &&
                ParseColor(segment.Background, palette) is not null &&
                !string.IsNullOrEmpty(segment.PowerlineSymbol));
            return new OhMyPoshTheme(
                name,
                segments.ToArray(),
                usesPowerlineGlyphs,
                palette,
                root.TryGetProperty("final_space", out var space) && space.ValueKind == JsonValueKind.True);
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("The Oh My Posh theme is not valid JSON.", exception);
        }
    }

    public byte[] Render(OhMyPoshPromptContext context, int maximumWidth = 0)
    {
        ArgumentNullException.ThrowIfNull(context);
        var runs = new List<StyledRun>();
        var totalCharacters = 0;
        int? previousSeparator = null;
        for (var index = 0; index < _segments.Length; index++)
        {
            var segment = _segments[index];
            if (string.Equals(segment.Type, "status", StringComparison.OrdinalIgnoreCase) &&
                context.ExitCode == 0)
            {
                continue;
            }

            var text = FormatTemplate(segment.Template, segment.Type, context);
            if (text.Length == 0)
            {
                continue;
            }

            totalCharacters += text.Length;
            if (totalCharacters > MaximumRenderedCharacters)
            {
                throw new InvalidDataException("The rendered Oh My Posh prompt is too long.");
            }

            var foreground = ParseColor(segment.Foreground, _palette);
            var background = ParseColor(segment.Background, _palette);
            if (previousSeparator is { } separator)
            {
                runs[separator] = runs[separator] with { Background = background };
                previousSeparator = null;
            }

            runs.Add(new StyledRun(text, foreground, background));
            if (string.Equals(segment.Style, "powerline", StringComparison.OrdinalIgnoreCase) &&
                background is not null &&
                !string.IsNullOrEmpty(segment.PowerlineSymbol))
            {
                previousSeparator = runs.Count;
                runs.Add(new StyledRun(segment.PowerlineSymbol, background, null));
            }
        }

        if (runs.Count == 0)
        {
            runs.Add(new StyledRun("$ ", null, null));
        }
        else if (_finalSpace)
        {
            runs.Add(new StyledRun(" ", null, null));
        }

        return Encoding.UTF8.GetBytes(BuildAnsi(runs, maximumWidth));
    }

    private static string FormatTemplate(
        string template,
        string segmentType,
        OhMyPoshPromptContext context)
    {
        if (string.IsNullOrWhiteSpace(template))
        {
            template = segmentType.ToLowerInvariant() switch
            {
                "session" => "{{ .HostName }} ",
                "path" => "{{ .Path }} ",
                "status" => " [{{ .Code }}]",
                "text" => "$ ",
                _ => string.Empty,
            };
        }

        var folder = LastPathPart(context.WorkingDirectory);
        var value = Placeholder.Replace(template, match =>
            match.Groups[1].Value switch
            {
                "HostName" => context.HostName,
                "UserName" => context.UserName,
                "Path" or "PWD" => context.WorkingDirectory,
                "Folder" => folder,
                "Code" or "ExitCode" => context.ExitCode.ToString(CultureInfo.InvariantCulture),
                _ => string.Empty,
            });
        value = TemplateToken.Replace(value, string.Empty);
        value = Sanitize(value);
        return value.Length > MaximumTemplateCharacters
            ? value[..MaximumTemplateCharacters]
            : value;
    }

    private static string LastPathPart(string path)
    {
        var trimmed = path.TrimEnd('/');
        var slash = trimmed.LastIndexOf('/');
        return slash < 0 || slash == trimmed.Length - 1
            ? trimmed
            : trimmed[(slash + 1)..];
    }

    private static string Sanitize(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var character in value)
        {
            if (character is '\r' or '\n' or '\t')
            {
                builder.Append(' ');
            }
            else if (!char.IsControl(character))
            {
                builder.Append(character);
            }
        }

        return builder.ToString();
    }

    private static string BuildAnsi(List<StyledRun> runs, int maximumWidth)
    {
        var builder = new StringBuilder();
        var cells = 0;
        var truncated = false;
        foreach (var run in runs)
        {
            if (truncated || run.Text.Length == 0)
            {
                continue;
            }

            builder.Append("\u001b[0m");
            AppendColors(builder, run.Foreground, run.Background);
            foreach (var rune in run.Text.EnumerateRunes())
            {
                var runeWidth = DisplayWidth(rune);
                if (maximumWidth > 0 && cells + runeWidth > maximumWidth)
                {
                    truncated = true;
                    break;
                }

                builder.Append(rune.ToString());
                cells += runeWidth;
            }
        }

        builder.Append("\u001b[0m");
        return builder.ToString();
    }

    private static void AppendColors(StringBuilder builder, Rgb? foreground, Rgb? background)
    {
        if (foreground is { } fg)
        {
            builder.Append("\u001b[38;2;")
                .Append(fg.Red).Append(';')
                .Append(fg.Green).Append(';')
                .Append(fg.Blue).Append('m');
        }

        if (background is { } bg)
        {
            builder.Append("\u001b[48;2;")
                .Append(bg.Red).Append(';')
                .Append(bg.Green).Append(';')
                .Append(bg.Blue).Append('m');
        }
    }

    private static int DisplayWidth(Rune rune)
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

    private static IReadOnlyDictionary<string, string> ReadPalette(
        JsonElement root)
    {
        var palette = new Dictionary<string, string>(
            StringComparer.OrdinalIgnoreCase);
        if (!root.TryGetProperty("palette", out var values) ||
            values.ValueKind != JsonValueKind.Object)
        {
            return palette;
        }

        foreach (var property in values.EnumerateObject())
        {
            if (palette.Count >= MaximumPaletteEntries)
            {
                break;
            }

            if (string.IsNullOrWhiteSpace(property.Name) ||
                property.Name.Length > MaximumColorCharacters ||
                property.Value.ValueKind != JsonValueKind.String)
            {
                continue;
            }

            var value = property.Value.GetString();
            if (value is not null &&
                value.Length <= MaximumColorCharacters)
            {
                palette[property.Name] = value;
            }
        }

        return palette;
    }

    private static Rgb? ParseColor(
        string? value,
        IReadOnlyDictionary<string, string> palette) =>
        ParseColor(value, palette, depth: 0);

    private static Rgb? ParseColor(
        string? value,
        IReadOnlyDictionary<string, string> palette,
        int depth)
    {
        if (string.IsNullOrWhiteSpace(value) ||
            value.Length > MaximumColorCharacters ||
            depth > MaximumPaletteDepth)
        {
            return null;
        }

        var text = value.Trim();
        if (text.StartsWith("p:", StringComparison.OrdinalIgnoreCase))
        {
            var name = text[2..];
            return name.Length != 0 &&
                   palette.TryGetValue(name, out var resolved)
                ? ParseColor(resolved, palette, depth + 1)
                : null;
        }

        if (text.StartsWith('#'))
        {
            var hex = text[1..];
            if (hex.Length == 3)
            {
                hex = string.Concat(hex.Select(static character => new string(character, 2)));
            }

            if (hex.Length == 6 &&
                byte.TryParse(hex[..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var red) &&
                byte.TryParse(hex[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var green) &&
                byte.TryParse(hex[4..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var blue))
            {
                return new Rgb(red, green, blue);
            }

            return null;
        }

        return text.ToLowerInvariant() switch
        {
            "black" => new Rgb(0, 0, 0),
            "white" => new Rgb(255, 255, 255),
            "red" => new Rgb(220, 50, 47),
            "green" => new Rgb(133, 153, 0),
            "yellow" => new Rgb(181, 137, 0),
            "blue" => new Rgb(38, 139, 210),
            "magenta" or "purple" => new Rgb(211, 54, 130),
            "cyan" => new Rgb(42, 161, 152),
            "gray" or "grey" => new Rgb(128, 128, 128),
            "lightblack" or "brightblack" or "darkgray" or "darkgrey" =>
                new Rgb(128, 128, 128),
            "lightred" or "brightred" => new Rgb(255, 0, 0),
            "lightgreen" or "brightgreen" => new Rgb(0, 255, 0),
            "lightyellow" or "brightyellow" => new Rgb(255, 255, 0),
            "lightblue" or "brightblue" => new Rgb(0, 0, 255),
            "lightmagenta" or "brightmagenta" or "lightpurple" or "brightpurple" =>
                new Rgb(255, 0, 255),
            "lightcyan" or "brightcyan" => new Rgb(0, 255, 255),
            "lightwhite" or "brightwhite" => new Rgb(255, 255, 255),
            "lightgray" or "lightgrey" => new Rgb(192, 192, 192),
            "transparent" => null,
            _ => null,
        };
    }

    private static bool TryReadString(
        JsonElement element,
        string property,
        int maximumLength,
        out string value)
    {
        value = string.Empty;
        if (!element.TryGetProperty(property, out var item) ||
            item.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        value = item.GetString() ?? string.Empty;
        return value.Length <= maximumLength;
    }

    private sealed record Segment(
        string Type,
        string Style,
        string Foreground,
        string Background,
        string PowerlineSymbol,
        string Template);

    private sealed record StyledRun(string Text, Rgb? Foreground, Rgb? Background);

    private readonly record struct Rgb(byte Red, byte Green, byte Blue);
}
