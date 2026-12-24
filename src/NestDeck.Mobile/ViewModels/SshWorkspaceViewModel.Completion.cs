using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using NestDeck.Core.Files;
using NestDeck.Ssh.Completion;
using TKCode.Terminal.Core;

namespace NestDeck.Mobile.ViewModels;

public sealed partial class SshWorkspaceViewModel
{
    private CancellationTokenSource? _completionRequest;
    private string _promptInput = string.Empty;
    private string? _promptDirectory;
    private bool _directCompletion;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCompletion))]
    [NotifyPropertyChangedFor(nameof(InlineSuffix))]
    private IReadOnlyList<string> _completions = [];

    public bool HasCompletion => Completions.Count != 0;

    public string? InlineSuffix => _directCompletion && HasCompletion
        ? Completions[0][_promptInput.Length..]
        : null;

    public void DismissCompletion()
    {
        _completionRequest?.Cancel();
        _completionRequest = null;
        Completions = [];
    }

    public async Task ApplyCompletionAsync(string? candidate = null)
    {
        candidate ??= Completions.FirstOrDefault();
        if (candidate is null || !Completions.Contains(candidate))
        {
            return;
        }

        if (_directCompletion)
        {
            await SendTextAsync(candidate[_promptInput.Length..]);
        }
        else
        {
            CommandDraft = candidate;
        }
    }

    private void ObservePrompt(FrameSnapshot frame)
    {
        if (frame.Cursor.PasswordInput || !_session.TryReadInputModes(out var modes) || modes.AlternateScreen)
        {
            _promptInput = string.Empty;
            DismissCompletion();
            return;
        }

        var input = ReadPrompt(frame);
        if (_promptInput == input)
        {
            return;
        }

        _promptInput = input;
        if (string.IsNullOrEmpty(CommandDraft))
        {
            ScheduleCompletion(input, direct: true);
        }
    }

    // Use echoed text only. Keystrokes at a password prompt must never become candidates.
    private string ReadPrompt(FrameSnapshot frame)
    {
        var cursor = frame.Cursor;
        if ((uint)cursor.Row >= frame.Rows.Length || !cursor.Visible ||
            frame.Scrollbar.Offset + frame.Scrollbar.Length < frame.Scrollbar.Total)
        {
            return string.Empty;
        }

        var row = frame.Rows[cursor.Row];
        if (cursor.Column > row.Cells.Length ||
            Array.FindLastIndex(row.Cells, cell => TCell.Codepoint(cell) > 32) >= cursor.Column)
        {
            return string.Empty;
        }

        var line = new StringBuilder();
        for (var i = 0; i < cursor.Column; i++)
        {
            if (TCell.Width(row.Cells[i]) != CellWidth.SpacerTail)
            {
                line.Append(row.TextAt(i) ?? " ");
            }
        }

        var text = line.ToString();
        var marker = text.IndexOfAny(['$', '#', '❯', '➜']);
        if (marker < 0 || marker + 1 >= text.Length || text[marker + 1] != ' ')
        {
            return string.Empty;
        }

        var location = text[..marker];
        var path = location[(location.LastIndexOf(':') + 1)..];
        _promptDirectory = path.StartsWith('/') || path.StartsWith('~') ? path : null;
        return text[(marker + 2)..];
    }

    private void ScheduleCompletion(string? input, bool direct)
    {
        DismissCompletion();
        if (!IsTerminalSurface || !_session.IsConnected || string.IsNullOrWhiteSpace(input) ||
            input.Length > 512 || input.Any(char.IsControl) || TerminalSnapshot?.Cursor.PasswordInput == true)
        {
            return;
        }

        _directCompletion = direct;
        _completionRequest = new CancellationTokenSource();
        _ = LoadCompletionsAsync(input, _completionRequest);
    }

    private async Task LoadCompletionsAsync(string input, CancellationTokenSource request)
    {
        try
        {
            await Task.Delay(300, request.Token);
            var suggestions = _recentCommands.Where(command =>
                    command.Length > input.Length && command.StartsWith(input, StringComparison.Ordinal))
                .Concat(PosixCompletionCatalog.GetInlineSuffixes(input).Select(suffix => input + suffix))
                .ToList();
            if (input.EndsWith(' ') && input.Count(c => c == ' ') == 1)
            {
                suggestions.AddRange(PosixCompletionCatalog.GetSubcommands(input.TrimEnd(), "")
                    .Select(item => input + item.InsertText));
            }

            if (MobilePathCompletion.TryParse(input, out var path))
            {
                var files = await _session.OpenSftpAsync(request.Token);
                var directory = path.Resolve(files.WorkingDirectory, _session.WorkingDirectory, _promptDirectory);
                var entries = await files.ListAsync(directory, request.Token);
                suggestions.AddRange(path.Match(entries));
            }

            if (!request.IsCancellationRequested && _session.IsConnected)
            {
                Completions = suggestions.Distinct(StringComparer.Ordinal).Take(8).ToArray();
            }
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
        }
        catch (Exception error)
        {
            if (!request.IsCancellationRequested)
            {
                ErrorText = $"补全失败 {error.Message}";
            }
        }
        finally
        {
            if (ReferenceEquals(_completionRequest, request))
            {
                _completionRequest = null;
            }
            request.Dispose();
        }
    }
}

internal readonly record struct MobilePathCompletion(string Input, string Folder, string Prefix, bool DirectoriesOnly)
{
    public static bool TryParse(string input, out MobilePathCompletion path)
    {
        path = default;
        var words = input.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var boundary = input.LastIndexOf(' ');
        if (boundary < 1 || words.Length == 0 || words[0] is not ("cd" or "ls" or "cat") ||
            input[..boundary].Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1).Any(word => !word.StartsWith('-')))
        {
            return false;
        }

        var token = input[(boundary + 1)..];
        if (token.StartsWith('-') || token.Any(c => !char.IsLetterOrDigit(c) && c is not ('/' or '.' or '-' or '_' or '~')) ||
            (token.StartsWith('~') && !token.StartsWith("~/", StringComparison.Ordinal)))
        {
            return false;
        }

        var split = token.LastIndexOf('/') + 1;
        path = new(input, token[..split], token[split..], words[0] == "cd");
        return true;
    }

    public string Resolve(string home, string? workingDirectory, string? promptDirectory)
    {
        if (Folder.StartsWith('/'))
        {
            return Folder;
        }

        if (Uri.TryCreate(workingDirectory, UriKind.Absolute, out var uri) && uri.IsFile)
        {
            workingDirectory = Uri.UnescapeDataString(uri.AbsolutePath);
        }

        var current = workingDirectory?.StartsWith('/') == true ? workingDirectory : promptDirectory ?? home;
        var directory = Folder.StartsWith("~/", StringComparison.Ordinal) ? Folder : current.TrimEnd('/') + "/" + Folder;
        return directory.StartsWith('~') ? home.TrimEnd('/') + directory[1..] : directory;
    }

    public IEnumerable<string> Match(IReadOnlyList<FileEntry> entries)
    {
        foreach (var entry in entries.OrderBy(entry => entry.Name, StringComparer.Ordinal))
        {
            var name = entry.Name;
            var directory = entry.Kind == FileEntryKind.Directory;
            if ((DirectoriesOnly && !directory) || name is "" or "." or ".." ||
                name.Contains('/') || name.Any(char.IsControl) ||
                (name.StartsWith('.') && !Prefix.StartsWith('.')) ||
                !name.StartsWith(Prefix, StringComparison.Ordinal))
            {
                continue;
            }

            var suffix = name[Prefix.Length..];
            if (Folder.Length == 0 && name.StartsWith('-'))
            {
                suffix = "./" + suffix;
            }
            if (suffix.Any(c => !char.IsLetterOrDigit(c) && c is not ('-' or '.' or '_' or '/')))
            {
                suffix = "'" + suffix.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
            }
            if (directory || suffix.Length > 0)
            {
                yield return Input + suffix + (directory ? "/" : "");
            }
        }
    }
}
