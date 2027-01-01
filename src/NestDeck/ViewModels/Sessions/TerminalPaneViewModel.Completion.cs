using NestDeck.Ssh.Completion;
using TKCode.Terminal.Core;

namespace NestDeck.ViewModels.Sessions;

public sealed partial class TerminalPaneViewModel
{
    private const int MaximumCompletionDraftLength = 512;
    private const int MaximumCompletionHistoryEntries = 32;

    private readonly List<string> _commandCompletionHistory = [];
    private bool _completionPrimaryPromptPending;
    private SemanticPromptKind? _completionPendingAnchor;
    private string? _completionDraft;
    private CompletionAnchor? _completionStart;
    private long _completionInputStartRevision;

    internal bool CommandCompletionEnabled { get; set; }

    internal long CompletionRevision { get; private set; }

    internal bool CanCompleteInput =>
        CommandCompletionEnabled &&
        IsConnected &&
        _completionDraft is not null &&
        _terminal.ReadInputModes() is { CursorAtPrompt: true, AlternateScreen: false };

    internal IReadOnlyList<PosixCompletionCandidate> GetCompletions()
    {
        if (!CanCompleteInput ||
            HasRedrawnCompletionInput() ||
            _completionDraft is not { } draft)
        {
            return [];
        }

        return PosixCommandCompletion.GetCandidates(draft, _commandCompletionHistory);
    }

    internal IReadOnlyList<PosixCompletionCandidate> GetCompletionChildren(
        PosixCompletionCandidate parent,
        out string completedText)
    {
        completedText = (_completionDraft ?? string.Empty) + parent.InsertText;
        return CanCompleteInput
            ? PosixCommandCompletion.GetChildren(_completionDraft ?? string.Empty, parent)
            : [];
    }

    internal void TrackCompletionText(string text)
    {
        if (!CanCompleteInput ||
            HasRedrawnCompletionInput() ||
            _completionDraft is not { } draft ||
            text.Length > MaximumCompletionDraftLength - draft.Length ||
            !text.All(PosixCommandCompletion.IsSimpleInputCharacter))
        {
            InvalidateCompletionDraft();
            return;
        }

        _completionDraft = draft + text;
        CompletionRevision++;
    }

    internal void TrackCompletionKey(in KeyInput key)
    {
        if (key.Action == KeyAction.Release ||
            !CanCompleteInput ||
            _completionDraft is not { } draft)
        {
            return;
        }

        if (key.Key is TerminalKey.ShiftLeft or TerminalKey.ShiftRight or
            TerminalKey.ControlLeft or TerminalKey.ControlRight or
            TerminalKey.AltLeft or TerminalKey.AltRight)
        {
            return;
        }

        var unmodified =
            (key.Mods & (KeyMods.Ctrl | KeyMods.Shift | KeyMods.Alt | KeyMods.Super)) == KeyMods.None;
        if (unmodified && key.Key == TerminalKey.Backspace)
        {
            if (draft.Length != 0)
            {
                _completionDraft = draft[..^1];
                CompletionRevision++;
            }

            return;
        }

        if (unmodified &&
            key.Key is TerminalKey.Enter or TerminalKey.NumpadEnter &&
            PosixCommandCompletion.IsHistoryDraft(draft))
        {
            var command = draft.Trim();
            _commandCompletionHistory.Remove(command);
            _commandCompletionHistory.Insert(0, command);
            if (_commandCompletionHistory.Count > MaximumCompletionHistoryEntries)
            {
                _commandCompletionHistory.RemoveAt(MaximumCompletionHistoryEntries);
            }
        }

        InvalidateCompletionDraft();
    }

    internal void InvalidateCompletionDraft()
    {
        _completionDraft = null;
        _completionStart = null;
        _completionPendingAnchor = null;
        CompletionRevision++;
    }

    internal void ResetCommandCompletion()
    {
        _completionPrimaryPromptPending = false;
        _completionPendingAnchor = null;
        _completionDraft = null;
        _completionStart = null;
        _commandCompletionHistory.Clear();
        CompletionRevision++;
    }

    private void ObserveCommandPrompt(in SemanticPromptEvent prompt)
    {
        if (!CommandCompletionEnabled)
        {
            return;
        }

        CompletionRevision++;
        switch (prompt.Kind)
        {
            case SemanticPromptKind.PromptStart:
                _completionPrimaryPromptPending = prompt.PrimaryPrompt;
                _completionDraft = null;
                _completionStart = null;
                _completionPendingAnchor = null;
                break;
            case SemanticPromptKind.InputStart:
                _completionDraft = _completionPrimaryPromptPending ? string.Empty : null;
                _completionInputStartRevision = CompletionRevision;
                _completionPendingAnchor = _completionPrimaryPromptPending
                    ? SemanticPromptKind.InputStart
                    : null;
                _completionPrimaryPromptPending = false;
                break;
            case SemanticPromptKind.CommandEnd:
                _completionPrimaryPromptPending = false;
                break;
            default:
                _completionPrimaryPromptPending = false;
                _completionPendingAnchor = null;
                _completionDraft = null;
                _completionStart = null;
                break;
        }
    }

    private void ObserveCommandWorkingDirectory()
    {
        if (CommandCompletionEnabled)
        {
            CompletionRevision++;
        }
    }

    private void WriteCommandCompletionOutput(ReadOnlySpan<byte> data)
    {
        var start = 0;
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
            if (_completionPendingAnchor is SemanticPromptKind.InputStart)
            {
                _completionPendingAnchor = null;
                _completionStart = CaptureCompletionAnchor();
            }
        }

        if (start < data.Length)
        {
            _terminal.Write(data[start..]);
        }

        if (_completionPendingAnchor is SemanticPromptKind.InputStart)
        {
            _completionPendingAnchor = null;
            _completionStart = CaptureCompletionAnchor();
        }
    }

    private CompletionAnchor? CaptureCompletionAnchor()
    {
        if (_terminal.CaptureFrame(force: true) is not { } frame)
        {
            return null;
        }

        var (column, row) = _terminal.Cursor;
        var anchor = CompletionAnchor.Capture(frame, column, row);
        if (anchor.RowId is null &&
            frame.Scrollbar.Offset + frame.Scrollbar.Length < frame.Scrollbar.Total)
        {
            var offset = frame.Scrollbar.Offset;
            _terminal.ScrollViewport(ViewportScroll.Bottom);
            try
            {
                frame = _terminal.CaptureFrame(force: true) ?? frame;
                anchor = CompletionAnchor.Capture(frame, column, row);
            }
            finally
            {
                _terminal.ScrollViewport(ViewportScroll.ToRow(offset));
            }
        }

        return anchor;
    }

    private bool HasRedrawnCompletionInput() =>
        CompletionRevision == _completionInputStartRevision &&
        _completionStart is { } start &&
        Snapshot is { } frame &&
        (frame.Cursor.Row != start.ViewportRow(frame) ||
         frame.Cursor.Column != start.Column);

    private readonly record struct CompletionAnchor(int Column, long Line, ulong? RowId)
    {
        public static CompletionAnchor Capture(FrameSnapshot frame, int column, int activeRow)
        {
            var line = frame.Scrollbar.Total - frame.Scrollbar.Length + activeRow;
            var index = line - frame.Scrollbar.Offset;
            return new(
                column,
                line,
                (ulong)index < (ulong)frame.Rows.Length ? frame.Rows[index].RowId : null);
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
}
