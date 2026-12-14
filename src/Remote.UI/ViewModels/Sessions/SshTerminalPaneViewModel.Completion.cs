using System.Text;
using System.Text.Json;
using Remote.Core.AI;
using Remote.Core.Files;
using Remote.Ssh.Completion;
using Remote.UI.Models.Sftp;
using TKCode.Terminal.Core;

namespace Remote.UI.ViewModels.Sessions;

public sealed partial class SshTerminalPaneViewModel
{
    private const int MaximumDraftLength = 512;
    private const int MaximumHistoryEntries = 32;
    private readonly List<string> _completionHistory = [];
    private bool _primaryPromptPending;
    private string? _completionDraft;
    private ShellAnchor? _completionStart;
    private bool _predictionPending;
    private string? _pendingSubmittedCommand;
    private string? _lastPublicCommandName;
    private int? _lastCommandExitCode;

    internal bool CanCompleteInput => IsActive && IsConnected && _completionDraft is not null &&
        _terminal.ReadInputModes() is { CursorAtPrompt: true, AlternateScreen: false };

    internal long CompletionRevision { get; private set; }

    internal string? GetInlineCompletionDraft()
    {
        if (!CanCompleteInput || _completionDraft is not { Length: > 0 } draft ||
            _completionStart is not { } start || _shellFrame is not { RenderHeld: false } frame ||
            !frame.Cursor.Visible || frame.Selection.Length != 0 || frame.Cursor.Row != start.ViewportRow(frame) ||
            (uint)frame.Cursor.Row >= (uint)frame.Rows.Length || frame.Cursor.Column != start.Column + draft.Length ||
            _completionHistory.Any(command =>
                command.Length > draft.Length && command.StartsWith(draft, StringComparison.Ordinal)))
        {
            return null;
        }

        var row = frame.Rows[frame.Cursor.Row];
        for (var index = 0; index < draft.Length; index++)
        {
            var expected = draft[index];
            var echoed = row.TextAt(start.Column + index);
            if (expected == ' ' ? echoed is not (null or " ") : echoed?.Length != 1 || echoed[0] != expected)
            {
                return null;
            }
        }

        return PosixCompletionCatalog.IsPublicInlineCompletionDraft(draft) ? draft : null;
    }

    internal InlineCompletionRequest? GetInlineCompletionRequest()
    {
        if (GetInlineCompletionDraft() is { } draft)
        {
            return new InlineCompletionRequest(draft, IsPrediction: false, PublicContext: null);
        }

        return GetPredictionContext() is { } context
            ? new InlineCompletionRequest(string.Empty, IsPrediction: true, context)
            : null;
    }

    private string? GetPredictionContext()
    {
        if (!_predictionPending || _completionDraft is not { Length: 0 } ||
            _lastPublicCommandName is not { } command || !CanCompleteInput)
        {
            return null;
        }

        using var payload = new MemoryStream();
        using var writer = new Utf8JsonWriter(payload);
        writer.WriteStartObject();
        writer.WriteString("shell", "posix");
        writer.WriteString("lastCommand", command);
        if (_lastCommandExitCode is { } exitCode)
        {
            writer.WriteNumber("exitCode", exitCode);
        }
        else
        {
            writer.WriteNull("exitCode");
        }

        writer.WriteEndObject();
        writer.Flush();
        return Encoding.UTF8.GetString(payload.ToArray());
    }

    internal IReadOnlyList<PosixCompletionCandidate> GetCompletions()
    {
        if (!CanCompleteInput || _completionDraft is not { } draft)
        {
            return [];
        }

        var candidates = new List<PosixCompletionCandidate>();
        foreach (var history in _completionHistory)
        {
            if (history.Length > draft.Length && history.StartsWith(draft, StringComparison.Ordinal))
            {
                candidates.Add(new(history[draft.Length..], history, string.Empty,
                    PosixCompletionKind.Command, string.Empty));
            }
        }

        var boundary = draft.LastIndexOf(' ') + 1;
        var prefix = draft[boundary..];
        foreach (var candidate in GetCatalogCandidates(draft[..boundary], prefix))
        {
            if (candidate.InsertText.Length > prefix.Length)
            {
                candidates.Add(candidate with { InsertText = candidate.InsertText[prefix.Length..] });
            }
        }

        return candidates.DistinctBy(candidate => candidate.InsertText).Take(8).ToArray();
    }

    internal void TrackCompletionText(string text)
    {
        if (!CanCompleteInput || _completionDraft is not { } draft ||
            text.Length > MaximumDraftLength - draft.Length || !text.All(IsSimpleInputCharacter))
        {
            _predictionPending = false;
            InvalidateCompletionDraft();
            return;
        }

        _predictionPending = false;
        _pendingSubmittedCommand = null;
        _completionDraft = draft + text;
        CompletionRevision++;
    }

    internal void TrackCompletionKey(in KeyInput key)
    {
        if (key.Action == KeyAction.Release || !CanCompleteInput || _completionDraft is not { } draft)
        {
            return;
        }

        if (key.Key is TerminalKey.ShiftLeft or TerminalKey.ShiftRight or
            TerminalKey.ControlLeft or TerminalKey.ControlRight or TerminalKey.AltLeft or TerminalKey.AltRight)
        {
            return;
        }

        _predictionPending = false;
        var unmodified = (key.Mods & (KeyMods.Ctrl | KeyMods.Shift | KeyMods.Alt | KeyMods.Super)) == KeyMods.None;
        if (unmodified && key.Key == TerminalKey.Backspace)
        {
            if (draft.Length != 0)
            {
                _completionDraft = draft[..^1];
                CompletionRevision++;
            }

            return;
        }

        if (unmodified && (key.Key is TerminalKey.Enter or TerminalKey.NumpadEnter) && IsPublicHistory(draft))
        {
            var command = draft.Trim();
            _pendingSubmittedCommand = command
                .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
                .FirstOrDefault();
            _completionHistory.Remove(command);
            _completionHistory.Insert(0, command);
            if (_completionHistory.Count > MaximumHistoryEntries)
            {
                _completionHistory.RemoveAt(MaximumHistoryEntries);
            }
        }

        InvalidateCompletionDraft();
    }

    internal void InvalidateCompletionDraft()
    {
        _completionDraft = null;
        _completionStart = null;
        CompletionRevision++;
    }

    internal void DismissPrediction()
    {
        if (_predictionPending)
        {
            _predictionPending = false;
            CompletionRevision++;
        }
    }

    internal void AcceptPrediction()
    {
        _predictionPending = false;
        InvalidateCompletionDraft();
    }

    internal async Task<IReadOnlyList<PosixCompletionCandidate>> GetPathCompletionsAsync(
        bool explicitlyRequested,
        CancellationToken cancellationToken)
    {
        if (!CanCompleteInput || _completionDraft is not { } draft ||
            _session.Files?.Pane is not { IsReady: true } files ||
            files.RemoteWorkingDirectory is not { } home ||
            !SftpPathRules.IsAbsolute(home, FilePathStyle.Posix))
        {
            return [];
        }

        var boundary = draft.LastIndexOf(' ');
        if (boundary < 0 || !AcceptsPath(draft[..boundary]))
        {
            return [];
        }

        var directoryChange = IsDirectoryChange(draft[..boundary]);
        var prefix = draft[(boundary + 1)..];
        if (prefix.StartsWith('-') ||
            (!explicitlyRequested && !directoryChange && !prefix.Contains('/')) ||
            (prefix.StartsWith('~') && !prefix.StartsWith("~/", StringComparison.Ordinal)))
        {
            return [];
        }

        var workingDirectory = GetShellWorkingDirectory();
        var slash = prefix.LastIndexOf('/');
        var folder = prefix[..(slash + 1)];
        var namePrefix = prefix[(slash + 1)..];
        if (folder.Split('/').Contains(".."))
        {
            return [];
        }

        string directory;
        if (folder.StartsWith('/') || folder.StartsWith("~/", StringComparison.Ordinal))
        {
            directory = SftpPathRules.ResolveTyped(folder, home, home, FilePathStyle.Posix);
        }
        else if (workingDirectory is not null)
        {
            directory = folder.Length == 0
                ? workingDirectory
                : SftpPathRules.ResolveTyped(folder, workingDirectory, home, FilePathStyle.Posix);
        }
        else
        {
            return [];
        }

        var revision = CompletionRevision;
        var entries = await files.ListDirectoryAsync(directory, cancellationToken).ConfigureAwait(true);
        if (!CanCompleteInput || CompletionRevision != revision)
        {
            return [];
        }

        return entries.Where(entry =>
                entry.Name.Length > 0 && entry.Name is not ("." or "..") &&
                !entry.Name.Contains('/') && !entry.Name.Any(char.IsControl) &&
                (!directoryChange || entry.Kind == FileEntryKind.Directory) &&
                entry.Name.StartsWith(namePrefix, StringComparison.Ordinal) &&
                (namePrefix.StartsWith('.') || !entry.Name.StartsWith('.')))
            .OrderBy(entry => entry.Name, StringComparer.Ordinal)
            .Select(entry =>
            {
                var trailer = entry.Kind == FileEntryKind.Directory ? "/" : string.Empty;
                var suffix = entry.Name[namePrefix.Length..];
                if (namePrefix.Length == 0 && folder.Length == 0 && suffix.StartsWith('-'))
                {
                    suffix = "./" + suffix;
                }

                return new PosixCompletionCandidate(
                    EscapePathSuffix(suffix) + trailer, entry.Name + trailer, string.Empty,
                    PosixCompletionKind.Path, string.Empty);
            })
            .Where(candidate => candidate.InsertText.Length > 0)
            .Take(8)
            .ToArray();
    }

    private void ResetCompletion()
    {
        _inlinePromptStart = null;
        _pendingAnchor = null;
        _primaryPromptPending = false;
        _predictionPending = false;
        _pendingSubmittedCommand = null;
        _lastPublicCommandName = null;
        _lastCommandExitCode = null;
        InvalidateCompletionDraft();
        _completionHistory.Clear();
    }

    private void ObservePrompt(in SemanticPromptEvent prompt)
    {
        CompletionRevision++;
        switch (prompt.Kind)
        {
            case SemanticPromptKind.PromptStart:
                _pendingSubmittedCommand = null;
                _primaryPromptPending = prompt.PrimaryPrompt;
                _inlinePromptStart = null;
                _pendingAnchor = prompt.PrimaryPrompt ? SemanticPromptKind.PromptStart : null;
                _completionDraft = null;
                _completionStart = null;
                break;
            case SemanticPromptKind.InputStart:
                _pendingSubmittedCommand = null;
                if (!_primaryPromptPending)
                {
                    _predictionPending = false;
                }

                _completionDraft = _primaryPromptPending ? string.Empty : null;
                _pendingAnchor = _primaryPromptPending ? SemanticPromptKind.InputStart : null;
                _primaryPromptPending = false;
                break;
            case SemanticPromptKind.CommandEnd:
                _lastCommandExitCode = prompt.ExitCode ?? _terminal.Commands.Records.LastOrDefault()?.ExitCode;
                _primaryPromptPending = false;
                _predictionPending = prompt.PrimaryPrompt && RememberPublicCommand(prompt);
                break;
            default:
                _primaryPromptPending = false;
                _predictionPending = false;
                _completionDraft = null;
                _completionStart = null;
                break;
        }
    }

    private bool RememberPublicCommand(in SemanticPromptEvent prompt)
    {
        var pendingCommand = _pendingSubmittedCommand;
        _pendingSubmittedCommand = null;
        var command = pendingCommand;
        if (command is null)
        {
            var commandLine = prompt.CommandLine ??
                _terminal.Commands.Records.LastOrDefault()?.CommandLine;
            command = commandLine?
                .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
                .FirstOrDefault();
        }

        if (command is null || !PosixCompletionCatalog.IsPublicInlineCompletionDraft(command))
        {
            _lastPublicCommandName = null;
            return false;
        }

        _lastPublicCommandName = command;
        return true;
    }

    private void ObserveWorkingDirectory()
    {
        CompletionRevision++;
        OnPropertyChanged(nameof(HeaderLocation));
    }

    private static IReadOnlyList<PosixCompletionCandidate> GetCatalogCandidates(string preceding, string prefix)
    {
        var words = preceding.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0)
        {
            return PosixCompletionCatalog.GetCommands(prefix);
        }

        var (command, subcommand) = GetCatalogContext(words);
        var equals = prefix.IndexOf('=');
        if (equals >= 0 && prefix.StartsWith('-'))
        {
            var name = prefix[..equals];
            return PosixCompletionCatalog.GetOptionValues(command, name, prefix[(equals + 1)..], subcommand)
                .Select(candidate => candidate with { InsertText = name + "=" + candidate.InsertText })
                .ToArray();
        }

        if (prefix.StartsWith('-'))
        {
            return PosixCompletionCatalog.GetOptions(command, prefix, subcommand);
        }

        return subcommand is null ? PosixCompletionCatalog.GetSubcommands(command, prefix) : [];
    }

    internal IReadOnlyList<PosixCompletionCandidate> GetCompletionChildren(
        PosixCompletionCandidate parent, out string completedText)
    {
        completedText = _completionDraft + parent.InsertText;
        if (!CanCompleteInput || parent.Kind is PosixCompletionKind.Path or PosixCompletionKind.OptionValue)
        {
            return [];
        }

        var words = completedText.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0 || (parent.Kind == PosixCompletionKind.Command && words.Length != 1))
        {
            return [];
        }

        var (command, subcommand) = GetCatalogContext(words);
        IEnumerable<PosixCompletionCandidate> children;
        var separator = " ";
        if (parent.Kind == PosixCompletionKind.Option)
        {
            var option = words[^1];
            children = PosixCompletionCatalog.GetOptionValues(command, option, "", subcommand);
            if (option.StartsWith("--", StringComparison.Ordinal))
            {
                separator = "=";
            }
        }
        else
        {
            children = PosixCompletionCatalog.GetOptions(command, "", subcommand);
            if (subcommand is null)
            {
                children = PosixCompletionCatalog.GetSubcommands(command, "").Concat(children);
            }
        }

        // Even on a nested page Tab appends to the real prompt, which still contains the original draft.
        var suffix = parent.InsertText + separator;
        return children.Select(child => child with { InsertText = suffix + child.InsertText }).ToArray();
    }

    private static (string Command, string? Subcommand) GetCatalogContext(string[] words)
    {
        var isCompose = words is ["docker", "compose", ..];
        var command = isCompose ? "docker-compose" : words[0];
        var index = isCompose ? 2 : 1;
        var token = words.Length > index ? words[index] : null;
        var subcommand = token is not null && !token.StartsWith('-') &&
            PosixCompletionCatalog.GetSubcommands(command, token).Any(candidate => candidate.InsertText == token)
                ? token
                : null;
        return (command, subcommand);
    }

    private static bool IsPublicHistory(string draft)
    {
        var words = draft.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var preceding = string.Empty;
        foreach (var word in words)
        {
            if (!GetCatalogCandidates(preceding, word).Any(candidate => candidate.InsertText == word))
            {
                return false;
            }

            preceding += word + " ";
        }

        return words.Length != 0;
    }

    internal string? GetShellWorkingDirectory()
    {
        var raw = _terminal.WorkingDirectoryRaw;
        if (Uri.TryCreate(raw, UriKind.Absolute, out var uri) && uri.IsFile &&
            uri.Query.Length == 0 && uri.Fragment.Length == 0 &&
            Uri.UnescapeDataString(uri.AbsolutePath) is { } path && path.StartsWith('/') &&
            !path.Any(char.IsControl))
        {
            return path;
        }

        return raw.StartsWith('/') && !raw.Any(char.IsControl) ? raw : null;
    }

    internal string GetInlineTaskDraft() => _completionDraft ?? string.Empty;

    internal bool IsAlternateScreenActive =>
        _terminal.ReadInputModes().AlternateScreen;

    internal long? GetInlineTaskCommandRecordId() =>
        _terminal.Commands.Current is { State: CommandState.Input or CommandState.Prompt } record
            ? record.Id
            : null;

    internal bool HasInlineTaskCommandRecord(long recordId) =>
        _terminal.Commands.Records.Any(record => record.Id == recordId);

    internal InlineTaskCommandResult? ReadCompletedInlineTaskCommand(
        long recordId,
        int maximumOutputCharacters)
    {
        var record = _terminal.Commands.Records.LastOrDefault(item => item.Id == recordId);
        if (record is null ||
            record.State is not (CommandState.Finished or CommandState.Abandoned))
        {
            return null;
        }

        return new InlineTaskCommandResult(
            record.Id,
            record.CommandLine ?? string.Empty,
            record.ExitCode,
            ShellCommandPolicy.CleanOutput(
                _terminal.Commands.ReadOutput(record, maximumOutputCharacters),
                maximumOutputCharacters),
            record.State == CommandState.Abandoned);
    }

    internal bool HasSensitivePrompt() => _shellFrame is { } frame && HasSensitivePrompt(frame);

    private static bool HasSensitivePrompt(FrameSnapshot frame, int? promptRow = null)
    {
        if (frame.Cursor.PasswordInput)
        {
            return true;
        }

        for (var rowIndex = promptRow ?? frame.Rows.Length - 1; rowIndex >= (promptRow ?? 0); rowIndex--)
        {
            var row = frame.Rows[rowIndex];
            var text = new System.Text.StringBuilder(row.Cells.Length);
            for (var column = 0; column < row.Cells.Length; column++)
            {
                if (TCell.Width(row.Cells[column]) is
                    CellWidth.SpacerHead or CellWidth.SpacerTail)
                {
                    continue;
                }

                text.Append(row.TextAt(column) ?? " ");
            }

            var line = text.ToString().Trim();
            if (line.Length == 0)
            {
                continue;
            }

            return line.Contains("password for", StringComparison.OrdinalIgnoreCase) ||
                   line.Contains("passphrase for", StringComparison.OrdinalIgnoreCase) ||
                   line.StartsWith("password:", StringComparison.OrdinalIgnoreCase) ||
                   line.StartsWith("passphrase:", StringComparison.OrdinalIgnoreCase) ||
                   (line.Contains("密码", StringComparison.Ordinal) &&
                    (line.EndsWith(':') || line.EndsWith('：')));
        }

        return false;
    }

    private static bool AcceptsPath(string preceding)
    {
        var words = preceding.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return words.Length > 0 && (words[0] is "cd" or "cat" or "ls") &&
            words.Skip(1).All(word => word.StartsWith('-'));
    }

    private static bool IsDirectoryChange(string preceding) =>
        preceding.Split(' ', StringSplitOptions.RemoveEmptyEntries) is ["cd", ..];

    private static string EscapePathSuffix(string suffix) =>
        suffix.All(character => IsSimpleInputCharacter(character) && character is not (' ' or '~'))
            ? suffix
            : "'" + suffix.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    private static bool IsSimpleInputCharacter(char character) =>
        char.IsAsciiLetterOrDigit(character) || character is ' ' or '-' or '_' or '=' or '.' or '/' or '~';
}

internal sealed record InlineCompletionRequest(
    string Draft,
    bool IsPrediction,
    string? PublicContext);

internal sealed record InlineTaskCommandResult(
    long RecordId,
    string CommandLine,
    int? ExitCode,
    string Output,
    bool Abandoned);
