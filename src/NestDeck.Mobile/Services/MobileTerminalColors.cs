using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Avalonia.Media;
using NestDeck.Mobile.Styles;
using TKCode.Terminal.Core;

namespace NestDeck.Mobile.Services;

internal static partial class MobileTerminalColors
{
    private static readonly ConditionalWeakTable<RowSnapshot, RowSnapshot> Rendered = new();
    private static readonly TerminalRgb[] Light = Parse(
        "#1D1D1F", "#C42920", "#167837", "#A45400", "#0056B8", "#5856D6", "#006D80", "#6E7581",
        "#545E70", "#D92D20", "#19833A", "#A95800", "#0066D6", "#6658D9", "#00788A", "#FAFBFF");
    private static readonly TerminalRgb[] Dark = Parse(
        "#171A23", "#FF6961", "#30D158", "#FFAD32", "#64B5FF", "#AC9AFF", "#67D8EA", "#CAD0DD",
        "#9099AC", "#FF827B", "#56E881", "#FFD166", "#94D4FF", "#C3B4FF", "#87EDFF", "#F5F5F7");
    private static readonly TerminalRgb LightForeground = Rgb("#24272C");
    private static readonly TerminalRgb LightBackground = Rgb("#FAFAFA");
    private static readonly TerminalRgb LightCursor = Rgb("#0562EF");
    private static readonly TerminalRgb DarkForeground = Rgb("#E7E8EA");
    private static readonly TerminalRgb DarkBackground = Rgb("#111213");
    private static readonly TerminalRgb DarkCursor = Rgb("#6BA3FF");

    private static TerminalRgb[] Parse(params string[] values) => values.Select(Rgb).ToArray();

    private static TerminalRgb Rgb(string value)
    {
        var color = Color.Parse(value);
        return new TerminalRgb(color.R, color.G, color.B);
    }

    public static TerminalPalette Apply(TerminalPalette palette)
    {
        var dark = ThemePalette.IsDark;
        var colors = (TerminalRgb[])palette.Colors.Clone();
        (dark ? Dark : Light).CopyTo(colors, 0);
        return palette with
        {
            Foreground = dark ? DarkForeground : LightForeground,
            Background = dark ? DarkBackground : LightBackground,
            Cursor = dark ? DarkCursor : LightCursor,
            Colors = colors,
        };
    }

    public static FrameSnapshot Highlight(FrameSnapshot frame)
    {
        RowSnapshot[]? rows = null;
        for (var index = 0; index < frame.Rows.Length; index++)
        {
            var row = frame.Rows[index];
            var colored = Rendered.GetValue(row, HighlightRow);
            if (!ReferenceEquals(row, colored))
            {
                rows ??= (RowSnapshot[])frame.Rows.Clone();
                rows[index] = colored;
            }
        }

        return rows is null ? frame : new FrameSnapshot
        {
            Rows = rows,
            Cursor = frame.Cursor,
            Generation = frame.Generation,
            Columns = frame.Columns,
            Palette = frame.Palette,
            Scrollbar = frame.Scrollbar,
            Selection = frame.Selection,
            Search = frame.Search,
            Links = frame.Links,
            RenderHeld = frame.RenderHeld,
        };
    }

    [GeneratedRegex(@"^\s*\[?(?<host>[\w.-]+@[\w.-]+)(?:[: ](?<path>[^\]$#]*))?\]?\s*[$#]|(?<ok>\b(?:healthy|status=ok)\b|\b2\d\d(?=\s+(?:GET|POST|PUT|DELETE|PATCH|HEAD)\b))|(?<warn>\b(?:[89]\d|100)%|\b[45]\d\d(?=\s+(?:GET|POST|PUT|DELETE|PATCH|HEAD)\b))", RegexOptions.CultureInvariant)]
    private static partial Regex Tokens();

    private static RowSnapshot HighlightRow(RowSnapshot row)
    {
        var end = Array.FindLastIndex(row.Cells, cell => TCell.Codepoint(cell) > 32) + 1;
        if (end == 0)
        {
            return row;
        }

        var text = string.Create(end, row.Cells, static (span, cells) =>
        {
            for (var index = 0; index < span.Length; index++)
            {
                var point = TCell.Codepoint(cells[index]);
                span[index] = point is > 0 and <= char.MaxValue ? (char)point : ' ';
            }
        });
        ulong[]? cells = null;
        List<ResolvedStyle>? styles = null;
        for (var match = Tokens().Match(text); match.Success; match = match.NextMatch())
        {
            Paint(match.Groups["host"], 12);
            Paint(match.Groups["path"], 5);
            Paint(match.Groups["ok"], 2);
            Paint(match.Groups["warn"], 3);
        }

        return cells is null ? row : new RowSnapshot
        {
            Cells = cells,
            Styles = styles!.ToArray(),
            Graphemes = row.Graphemes,
            Flags = row.Flags,
            RowId = row.RowId,
            Version = row.Version,
            ContentHash = ~row.ContentHash,
        };

        void Paint(Group group, byte color)
        {
            if (group.Length == 0)
            {
                return;
            }

            var style = ResolvedStyle.Default with { Foreground = TerminalColor.Palette(color) };
            var styleIndex = -1;
            for (var index = group.Index; index < group.Index + group.Length; index++)
            {
                var cell = row.Cells[index];
                if (row.Styles[TCell.StyleIndex(cell)] != ResolvedStyle.Default || TCell.Hyperlink(cell) ||
                    TCell.Codepoint(cell) is 0 or 0x10EEEE)
                {
                    continue;
                }

                cells ??= (ulong[])row.Cells.Clone();
                styles ??= [.. row.Styles];
                if (styleIndex < 0)
                {
                    styleIndex = styles.IndexOf(style);
                    if (styleIndex < 0)
                    {
                        styleIndex = styles.Count;
                        styles.Add(style);
                    }
                }

                cells[index] = TCell.Pack(TCell.Codepoint(cell), TCell.Width(cell), TCell.HasGrapheme(cell),
                    styleIndex, TCell.Semantic(cell), false, false);
            }
        }
    }
}
