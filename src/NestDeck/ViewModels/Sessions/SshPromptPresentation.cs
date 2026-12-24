using System.Text;
using NestDeck.Ssh.OhMyPosh;
using TKCode.Terminal.Core;

namespace NestDeck.ViewModels.Sessions;

// Readline addresses cells using the remote PS1. Keep that grid intact and substitute
// only confirmed prompt spans in the immutable frame passed to the terminal view.
internal sealed class SshPromptPresentation
{
    private sealed record Prompt(ulong RowId, int Start, int End, OhMyPoshPromptContext Context);
    private readonly Dictionary<ulong, LinkedListNode<Prompt>> _prompts = [];
    private readonly LinkedList<Prompt> _order = new();
    private Dictionary<ulong, Painted> _visible = [];
    public OhMyPoshTheme? Theme { get; set; }
    private (ulong Row, int Column) _firstSelectionCell, _lastSelectionCell;
    public string? SelectedText { get; private set; }

    public void Remember(ulong id, int start, int end, long retainedRows, OhMyPoshPromptContext context)
    {
        Forget(id);
        _prompts.Add(id, _order.AddLast(new Prompt(id, start, end, context)));
        while (_order.Count > retainedRows)
        {
            Forget(_order.First!.Value.RowId);
        }
    }

    public void Forget(ulong id)
    {
        if (_prompts.Remove(id, out var node))
        {
            _order.Remove(node);
        }
    }

    public void Move(ulong from, ulong to)
    {
        if (from != to && _prompts.Remove(from, out var node))
        {
            Forget(to);
            node.Value = node.Value with { RowId = to };
            _prompts.Add(to, node);
        }
    }

    public int? Reflow(FrameSnapshot before, FrameSnapshot after, ulong? activeId)
    {
        // Reflow can replace every row ID. The native cursor stays on the same logical
        // line, so walk back from it by hard lines and verify the original prompt text.
        var oldRow = before.Cursor.Row;
        var newRow = after.Cursor.Row;
        int? activeRow = null;
        while ((uint)oldRow < (uint)before.Rows.Length && (uint)newRow < (uint)after.Rows.Length)
        {
            while (oldRow > 0 && before.Rows[oldRow].Flags.HasFlag(RowFlags.WrapContinuation))
            {
                oldRow--;
            }
            while (newRow > 0 && after.Rows[newRow].Flags.HasFlag(RowFlags.WrapContinuation))
            {
                newRow--;
            }
            var original = before.Rows[oldRow--];
            var resized = after.Rows[newRow];
            if (_prompts.TryGetValue(original.RowId, out var node) && MatchesAfterReflow(original, resized, node.Value))
            {
                Move(original.RowId, resized.RowId);
                if (original.RowId == activeId)
                {
                    activeRow = newRow;
                }
            }
            newRow--;
        }
        return activeRow;
    }

    private static bool MatchesAfterReflow(RowSnapshot before, RowSnapshot after, Prompt prompt)
    {
        var end = Math.Min(prompt.End, Math.Min(before.Cells.Length, after.Cells.Length));
        if (prompt.Start >= end || TCell.Semantic(after.Cells[prompt.Start]) != SemanticContent.Prompt)
        {
            return false;
        }
        for (var x = prompt.Start; x < end; x++)
        {
            if (before.TextAt(x) != after.TextAt(x))
            {
                return false;
            }
        }
        return true;
    }

    private sealed record Painted(Prompt Prompt, OhMyPoshTheme Theme, bool Grapheme, RowSnapshot Source,
        RowSnapshot Label, int Width, RowSnapshot Row)
    {
        public int DisplayColumn(int column) => Map(column, Prompt.End - Prompt.Start, Width);
        public int ShellColumn(int column) => Map(column, Width, Prompt.End - Prompt.Start);

        private int Map(int column, int from, int to)
        {
            var offset = column - Prompt.Start;
            if (offset < 0)
            {
                return column;
            }

            return offset >= from ? column + to - from : Prompt.Start + offset * to / from;
        }
    }

    public FrameSnapshot Present(FrameSnapshot frame, InputModes modes)
    {
        if (Theme is not { } theme || modes.AlternateScreen || modes.MouseTracking != MouseTracking.None ||
            frame.Cursor.PasswordInput || _prompts.Count == 0)
        {
            _visible.Clear();
            return frame;
        }

        var previous = _visible;
        _visible = [];
        RowSnapshot[]? rows = null;
        var cursor = frame.Cursor;
        for (var y = 0; y < frame.Rows.Length; y++)
        {
            var row = frame.Rows[y];
            if (!_prompts.TryGetValue(row.RowId, out var node))
            {
                continue;
            }

            var prompt = node.Value;
            if (!HasPromptSpan(row, prompt))
            {
                continue;
            }

            var reusable = previous.TryGetValue(row.RowId, out var cached) &&
                cached.Prompt == prompt && cached.Theme == theme && cached.Grapheme == modes.GraphemeCluster;
            var label = reusable ? cached!.Label : Layout(theme, prompt.Context, modes.GraphemeCluster);
            if (label is null)
            {
                continue;
            }

            // Preserve every echoed cell and the insertion caret, even on a wrapped command.
            // If a longer theme cannot fit, shorten the label before moving the input.
            var used = Array.FindLastIndex(row.Cells, static cell =>
                TCell.Codepoint(cell) != 0 || TCell.Width(cell) != CellWidth.Narrow || TCell.StyleIndex(cell) != 0) + 1;
            if (cursor.Row == y)
            {
                used = Math.Max(used, cursor.Column + 1);
            }

            var available = frame.Columns - prompt.Start - Math.Max(0, used - prompt.End);
            var width = Math.Min(label.Cells.Length, available);
            if (width > 0 && TCell.Width(label.Cells[^width]) == CellWidth.SpacerTail)
            {
                width--;
            }

            if (width == 0)
            {
                continue;
            }

            var painted = reusable && cached!.Source == row && cached.Width == width ? cached :
                new Painted(prompt, theme, modes.GraphemeCluster, row, label, width, Replace(row, prompt, label, width));
            _visible.Add(row.RowId, painted);
            rows ??= (RowSnapshot[])frame.Rows.Clone();
            rows[y] = painted.Row;
            if (cursor.Row == y)
            {
                cursor = cursor with { Column = painted.DisplayColumn(cursor.Column) };
            }
        }

        return rows is null ? frame : new FrameSnapshot
        {
            Rows = rows,
            Cursor = cursor,
            Generation = frame.Generation,
            Columns = frame.Columns,
            Palette = frame.Palette,
            Scrollbar = frame.Scrollbar,
            Selection = MapSpans(frame, frame.Selection, selection: true),
            Search = frame.Search is { } search ? search with
            {
                Matches = MapSpans(frame, search.Matches),
                Selected = MapSpans(frame, search.Selected)
            } : null,
            Links = frame.Links,
            RenderHeld = frame.RenderHeld,
        };
    }

    public ViewportPoint ShellPoint(FrameSnapshot frame, ViewportPoint point) =>
        (uint)point.Row < (uint)frame.Rows.Length && _visible.TryGetValue(frame.Rows[point.Row].RowId, out var painted)
            ? point with { Column = Math.Clamp(painted.ShellColumn(point.Column), 0, frame.Columns - 1) }
            : point;

    private static bool HasPromptSpan(RowSnapshot row, Prompt prompt)
    {
        if (prompt.End > row.Cells.Length || prompt.End == row.Cells.Length - 1 &&
            TCell.Semantic(row.Cells[prompt.End]) == SemanticContent.Prompt)
        {
            // A prompt occupying the rightmost cell can have delayed wrap; its input starts on the next row.
            return false;
        }

        for (var x = prompt.Start; x < prompt.End; x++)
        {
            if (TCell.Semantic(row.Cells[x]) != SemanticContent.Prompt &&
                !(x > prompt.Start && TCell.Width(row.Cells[x]) == CellWidth.SpacerTail &&
                  TCell.Width(row.Cells[x - 1]) == CellWidth.Wide))
            {
                return false;
            }
        }
        return true;
    }

    public void ClearSelection() => SelectedText = null;

    public void RememberSelection(FrameSnapshot frame, ViewportPoint first, ViewportPoint last)
    {
        ClearSelection();
        if (_visible.Count == 0 || (uint)first.Row >= (uint)frame.Rows.Length || (uint)last.Row >= (uint)frame.Rows.Length)
        {
            return;
        }

        if (first.Row > last.Row || first.Row == last.Row && first.Column > last.Column)
        {
            (first, last) = (last, first);
        }

        var includesLabel = false;
        for (var y = first.Row; y <= last.Row && !includesLabel; y++)
        {
            includesLabel = _visible.TryGetValue(frame.Rows[y].RowId, out var painted) &&
                (y != first.Row || first.Column < painted.Prompt.Start + painted.Width) &&
                (y != last.Row || last.Column >= painted.Prompt.Start);
        }
        if (!includesLabel)
        {
            return;
        }

        // A two-cell native "$ " can represent a much wider local label. Preserve the exact
        // dragged cells for highlighting and copying, including a selection inside that label.
        _firstSelectionCell = (frame.Rows[first.Row].RowId, first.Column);
        _lastSelectionCell = (frame.Rows[last.Row].RowId, last.Column);
        var text = new StringBuilder();
        for (var y = first.Row; y <= last.Row; y++)
        {
            var row = frame.Rows[y];
            var start = y == first.Row ? Math.Clamp(first.Column, 0, frame.Columns - 1) : 0;
            var end = y == last.Row ? Math.Clamp(last.Column, 0, frame.Columns - 1) : frame.Columns - 1;
            if (start > 0 && TCell.Width(row.Cells[start]) == CellWidth.SpacerTail)
            {
                start--;
            }
            var lastWritten = text.Length;
            for (var x = start; x <= end; x++)
            {
                if (TCell.Width(row.Cells[x]) is CellWidth.SpacerHead or CellWidth.SpacerTail)
                {
                    continue;
                }
                var glyph = row.TextAt(x);
                text.Append(glyph ?? " ");
                if (glyph is not null)
                {
                    lastWritten = text.Length;
                }
            }

            text.Length = lastWritten;
            if (y != last.Row && !row.Flags.HasFlag(RowFlags.SoftWrapped))
            {
                text.Append('\n');
            }
        }
        SelectedText = text.ToString();
    }

    private CellSpan[] MapSpans(FrameSnapshot frame, CellSpan[] spans, bool selection = false)
    {
        if (spans.Length == 0)
        {
            return spans;
        }

        return spans.Select(span =>
        {
            if (!_visible.TryGetValue(frame.Rows[span.Row].RowId, out var painted))
            {
                return span;
            }

            var first = Math.Clamp(painted.DisplayColumn(span.StartColumn), 0, frame.Columns - 1);
            var last = Math.Clamp(painted.DisplayColumn(span.EndColumn + 1) - 1, first, frame.Columns - 1);
            if (selection && SelectedText is not null)
            {
                if (painted.Prompt.RowId == _firstSelectionCell.Row)
                {
                    first = Math.Clamp(_firstSelectionCell.Column, 0, frame.Columns - 1);
                }
                if (painted.Prompt.RowId == _lastSelectionCell.Row)
                {
                    last = Math.Clamp(_lastSelectionCell.Column, first, frame.Columns - 1);
                }
            }
            return new CellSpan(span.Row, first, last);
        }).ToArray();
    }

    private static RowSnapshot? Layout(OhMyPoshTheme theme, OhMyPoshPromptContext context, bool grapheme)
    {
        byte[] ansi;
        try
        {
            ansi = theme.Render(context);
        }
        catch (InvalidDataException)
        {
            // A theme can exceed the render limit after expanding its context. Show the original PS1.
            return null;
        }

        // UTF-8 byte length bounds the cell width of the sanitized, single-line theme.
        // One additional column also preserves the insertion position at a wide glyph or final space.
        using var layout = TerminalCore.Create(new TerminalCoreOptions(new TerminalSize(ansi.Length + 1, 1, 1, 1))
        {
            Width = grapheme ? WidthPolicy.Grapheme : WidthPolicy.Compat,
        });
        layout.Write(ansi);
        var row = layout.CaptureFrame(force: true)!.Rows[0];
        var (length, _) = layout.Cursor;
        return new RowSnapshot
        {
            Cells = row.Cells[..length], Styles = row.Styles, Graphemes = row.Graphemes,
            ContentHash = row.ContentHash, RowId = row.RowId, Version = row.Version, Flags = row.Flags,
        };
    }

    private static RowSnapshot Replace(RowSnapshot row, Prompt prompt, RowSnapshot label, int width)
    {
        var cells = new ulong[row.Cells.Length];
        var labelStart = label.Cells.Length - width;
        Array.Copy(row.Cells, cells, prompt.Start);
        for (var x = 0; x < width; x++)
        {
            var cell = label.Cells[labelStart + x];
            cells[prompt.Start + x] = TCell.Pack(TCell.Codepoint(cell), TCell.Width(cell), TCell.HasGrapheme(cell),
                row.Styles.Length + TCell.StyleIndex(cell), SemanticContent.Prompt, false, false);
        }

        var destination = prompt.Start + width;
        var count = Math.Min(row.Cells.Length - prompt.End, cells.Length - destination);
        Array.Copy(row.Cells, prompt.End, cells, destination, count);
        Dictionary<int, int[]>? graphemes = null;
        if (row.Graphemes is { } sourceGraphemes)
        {
            foreach (var (x, cluster) in sourceGraphemes)
            {
                if (x < prompt.Start)
                {
                    (graphemes ??= []).Add(x, cluster);
                }
                else if (x >= prompt.End && x < prompt.End + count)
                {
                    (graphemes ??= []).Add(destination + x - prompt.End, cluster);
                }
            }
        }

        if (label.Graphemes is { } labelGraphemes)
        {
            foreach (var (x, cluster) in labelGraphemes)
            {
                if (x >= labelStart)
                {
                    (graphemes ??= []).Add(prompt.Start + x - labelStart, cluster);
                }
            }
        }

        return new RowSnapshot
        {
            RowId = row.RowId, Version = row.Version,
            ContentHash = row.ContentHash ^ label.ContentHash ^ (ulong)width,
            Cells = cells, Styles = [.. row.Styles, .. label.Styles], Graphemes = graphemes, Flags = row.Flags,
        };
    }
}
