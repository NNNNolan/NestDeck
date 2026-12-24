using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using NestDeck.Core.AI;
using NestDeck.Ssh.OhMyPosh;
using TKCode.Terminal.Core;

namespace NestDeck.ViewModels.Sessions;

public sealed partial class SshTerminalPaneViewModel
{
    private ShellAnchor? _inlinePromptStart;
    private SemanticPromptKind? _pendingAnchor;
    private ArrayBufferWriter<byte>? _localRenditionReply;

    private readonly record struct ShellAnchor(int Column, long Line, ulong? RowId)
    {
        public static ShellAnchor Capture(FrameSnapshot frame, int column, int activeRow)
        {
            var line = frame.Scrollbar.Total - frame.Scrollbar.Length + activeRow;
            var index = line - frame.Scrollbar.Offset;
            return new(column, line, (ulong)index < (ulong)frame.Rows.Length ? frame.Rows[index].RowId : null);
        }

        public int ViewportRow(FrameSnapshot frame)
        {
            var row = Line - frame.Scrollbar.Offset;
            if (RowId is { } id)
            {
                if ((ulong)row < (ulong)frame.Rows.Length && frame.Rows[row].RowId == id)
                {
                    return (int)row;
                }

                var tracked = Array.FindIndex(frame.Rows, item => item.RowId == id);
                if (tracked >= 0)
                {
                    return tracked;
                }
            }

            return (ulong)row < (ulong)frame.Rows.Length ? (int)row : -1;
        }
    }

    private bool WriteShellOutput(ReadOnlySpan<byte> data)
    {
        // Capture the native row at OSC A/B, before the rest of the packet can scroll a multiline prompt.
        var start = 0;
        var captured = false;
        for (var scan = 0; scan < data.Length;)
        {
            var next = data[scan..].IndexOfAny((byte)7, (byte)'\\', (byte)0x9c);
            if (next < 0)
            {
                break;
            }

            var end = scan + next;
            scan = end + 1;
            if (data[end] == (byte)'\\' && end > 0 && data[end - 1] != 0x1b)
            {
                continue;
            }

            _terminal.Write(data[start..scan]);
            start = scan;
            if (_pendingAnchor is { } kind)
            {
                captured = true;
                _pendingAnchor = null;
                var (column, row) = _terminal.Cursor;
                var frame = _terminal.CaptureFrame(force: true)!;
                var anchor = ShellAnchor.Capture(frame, column, row);
                if (anchor.RowId is null)
                {
                    // A prompt can arrive while the user is reading scrollback.
                    frame = CaptureLiveFrame(frame);
                    anchor = ShellAnchor.Capture(frame, column, row);
                }
                if (kind == SemanticPromptKind.PromptStart)
                {
                    _inlinePromptStart = anchor;
                    if (anchor.RowId is { } id)
                    {
                        _prompts.Forget(id);
                    }
                }
                else
                {
                    _completionStart = anchor;
                    if (_inlinePromptStart is { RowId: { } id } begin && id == anchor.RowId &&
                        begin.Column < column && !_terminal.ReadInputModes().AlternateScreen &&
                        GetShellWorkingDirectory() is { Length: <= 4096 } directory && !HasSensitivePrompt(frame, anchor.ViewportRow(frame)))
                    {
                        _prompts.Remember(id, begin.Column, column, frame.Scrollbar.Total,
                            new OhMyPoshPromptContext(Name, _session.Host.Username, directory, _lastCommandExitCode ?? 0));
                    }
                }
            }
        }

        if (start < data.Length)
        {
            _terminal.Write(data[start..]);
        }
        return captured;
    }

    private FrameSnapshot CaptureLiveFrame(FrameSnapshot frame)
    {
        if (frame.Scrollbar.Offset + frame.Scrollbar.Length == frame.Scrollbar.Total)
        {
            return frame;
        }
        _terminal.ScrollViewport(ViewportScroll.Bottom);
        try
        {
            return _terminal.CaptureFrame(force: true)!;
        }
        finally
        {
            _terminal.ScrollViewport(ViewportScroll.ToRow(frame.Scrollbar.Offset));
        }
    }

    private void ReflowPromptAnchors(FrameSnapshot before, FrameSnapshot after)
    {
        if (_prompts.Reflow(before, after, _inlinePromptStart?.RowId) is { } y && _inlinePromptStart is { } prompt)
        {
            _inlinePromptStart = ShellAnchor.Capture(after, prompt.Column, y);
            if (_completionStart is { } input && input.Column < after.Columns)
            {
                _completionStart = ShellAnchor.Capture(after, input.Column, y);
            }
        }
    }

    internal bool TryWriteInlineTaskNote(string text)
    {
        if (!CanCompleteInput || !_terminal.IsParserGround ||
            _inlinePromptStart is not { } prompt || _completionStart is not { } input)
        {
            return false;
        }

        var clean = ShellCommandPolicy.CleanOutput(text, text.Length);
        if (clean.Length == 0)
        {
            return false;
        }

        var history = IsViewingHistory ? Snapshot!.Scrollbar.Offset : (long?)null;
        if (history.HasValue)
        {
            _terminal.ScrollViewport(ViewportScroll.Bottom);
        }

        try
        {
            var frame = _terminal.CaptureFrame(force: true)!;
            var (column, row) = _terminal.Cursor;
            var top = prompt.ViewportRow(frame);
            var inputRow = input.ViewportRow(frame);
            if (HasSensitivePrompt(frame) || top < 0 || input.Column >= frame.Columns || inputRow < top || row < inputRow)
            {
                return false;
            }

            var bottom = frame.Rows.Length - 1;
            var lastUsed = bottom;
            while (lastUsed > row && !frame.Rows[lastUsed].Cells.Any(static cell =>
                       TCell.Codepoint(cell) != 0 || TCell.StyleIndex(cell) != 0))
            {
                lastUsed--;
            }

            // Move whole native rows so the prompt retains its colors, wide cells and editable draft.
            var capacity = top + bottom - lastUsed;
            if (capacity == 0 || prompt.Column != 0 || CaptureInlineCursor(frame, row, column) is not { } cursor)
            {
                return false;
            }

            var body = "✦ " + clean.Replace("\n", "\r\n  ", StringComparison.Ordinal);
            var vt = new StringBuilder();
            var first = true;
            foreach (var (lines, page) in LayoutNote(body, frame.Columns, capacity))
            {
                var scroll = Math.Max(0, lastUsed + lines - bottom);
                if (scroll > 0)
                {
                    // A line feed at the bottom preserves the oldest lines in native scrollback.
                    vt.Append(CursorPosition(bottom, 0));
                    vt.Append('\n', scroll);
                }

                vt.Append(CursorPosition(top - scroll, 0));
                vt.Append(CultureInfo.InvariantCulture, $"\u001b[{lines}L\u001b[0;3m");
                if (first)
                {
                    vt.Append("\u001b[35m✦\u001b[39m").Append(page.AsSpan(1));
                    first = false;
                }
                else
                {
                    vt.Append(page);
                }

                var shift = lines - scroll;
                top += shift;
                row += shift;
                inputRow += shift;
                lastUsed += shift;
            }

            vt.Append("\u001b[0m");
            vt.Append(CursorPosition(row, cursor.Column));
            vt.Append(cursor.Paint);
            _terminal.Write(Encoding.UTF8.GetBytes(vt.ToString()));
            frame = _terminal.CaptureFrame(force: true)!;
            _completionStart = ShellAnchor.Capture(frame, input.Column, inputRow);
            _inlinePromptStart = ShellAnchor.Capture(frame, 0, top);
            if (prompt.RowId is { } oldId && _inlinePromptStart.Value.RowId is { } newId)
            {
                _prompts.Move(oldId, newId);
            }
            return true;
        }
        finally
        {
            if (history is { } offset)
            {
                _terminal.ScrollViewport(ViewportScroll.ToRow(offset));
            }

            PublishFrame(force: true);
        }
    }

    private (int Column, string Paint)? CaptureInlineCursor(FrameSnapshot frame, int row, int column)
    {
        if (column != frame.Columns - 1)
        {
            return ReadLocalRendition() is { } rendition ? (column, rendition) : null;
        }

        // At the right margin CUP alone loses delayed wrap. The native VT export restores it
        // by repainting the final styled grapheme, starting one cell earlier for a wide glyph.
        var vt = _terminal.FormatVt();
        var position = CursorPosition(row, column);
        var index = vt.LastIndexOf(position, StringComparison.Ordinal);
        if (column > 0 && TCell.Width(frame.Rows[row].Cells[column]) == CellWidth.SpacerTail)
        {
            var lead = CursorPosition(row, column - 1);
            var leadIndex = vt.LastIndexOf(lead, StringComparison.Ordinal);
            if (leadIndex > index)
            {
                (position, index, column) = (lead, leadIndex, column - 1);
            }
        }

        if (index < 0)
        {
            return null;
        }

        // Only the original cell, SGR and OSC 8 are valid in the cursor's paint sequence.
        var paint = vt[(index + position.Length)..];
        var glyph = CursorPaintAttributes().Replace(paint, string.Empty);
        return glyph.Length == 0 || (!glyph.Any(char.IsControl) && glyph == frame.Rows[row].TextAt(column))
            ? (column, paint)
            : null;
    }

    [GeneratedRegex(@"\x1b\[[0-9;:]*m|\x1b\]8;[^\p{Cc}]*\x1b\\", RegexOptions.CultureInvariant)]
    private static partial Regex CursorPaintAttributes();

    private string? ReadLocalRendition()
    {
        // Query the native pen locally. DECSC would overwrite the shell's saved cursor.
        var reply = new ArrayBufferWriter<byte>();
        _localRenditionReply = reply;
        try
        {
            _terminal.Write("\u001bP$qm\u001b\\"u8);
        }
        finally
        {
            _localRenditionReply = null;
        }

        const string prefix = "\u001bP1$r";
        const string suffix = "m\u001b\\";
        var response = Encoding.ASCII.GetString(reply.WrittenSpan);
        if (!response.StartsWith(prefix, StringComparison.Ordinal) || !response.EndsWith(suffix, StringComparison.Ordinal))
        {
            return null;
        }

        var parameters = response[prefix.Length..^suffix.Length];
        return parameters.All(static ch => char.IsAsciiDigit(ch) || ch is ';' or ':')
            ? $"\u001b[{parameters}m"
            : null;
    }

    private IEnumerable<(int Lines, string Text)> LayoutNote(string body, int columns, int capacity)
    {
        // Use the same terminal width rules for CJK, graphemes and wrapping as the visible pane.
        using var layout = TerminalCore.Create(new TerminalCoreOptions(new TerminalSize(columns, capacity, 1, 1))
        {
            Width = _terminal.ReadInputModes().GraphemeCluster ? WidthPolicy.Grapheme : WidthPolicy.Compat,
        });
        layout.Write(Encoding.UTF8.GetBytes(body));
        var frame = layout.CaptureFrame(force: true)!;
        var lines = checked((int)frame.Scrollbar.Offset + frame.Cursor.Row + 1);
        if (lines <= capacity)
        {
            yield return (lines, body);
            yield break;
        }

        for (var start = 0; start < lines; start += capacity)
        {
            layout.ScrollViewport(ViewportScroll.ToRow(start));
            frame = layout.CaptureFrame(force: true)!;
            var y = checked(start - (int)frame.Scrollbar.Offset);
            var count = Math.Min(capacity, lines - start);
            layout.Select(SelectionRequest.Range(new(0, y), new(columns - 1, y + count - 1)));
            yield return (count, (layout.GetSelectionText() ?? string.Empty).ReplaceLineEndings("\r\n"));
        }
    }

    private static string CursorPosition(int row, int column) =>
        string.Create(CultureInfo.InvariantCulture, $"\u001b[{row + 1};{column + 1}H");

    internal int? GetInlineTaskPromptRow(FrameSnapshot frame) => _inlinePromptStart?.ViewportRow(frame);

    internal bool IsViewingHistory => Snapshot is { Scrollbar: var bar } && bar.Offset + bar.Length < bar.Total;

    internal void ScrollViewport(ViewportScroll scroll)
    {
        _terminal.ScrollViewport(scroll);
        PublishFrame(force: true);
    }
}
