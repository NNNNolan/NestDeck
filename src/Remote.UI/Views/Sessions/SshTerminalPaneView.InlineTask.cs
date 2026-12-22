using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Threading;
using Remote.Core.AI;
using Remote.Services.Ai;
using Remote.UI.Resources;
using Remote.UI.ViewModels.Sessions;
using Remote.UI.ViewModels.Workspace;
using TKCode.Terminal.Core;

namespace Remote.UI.Views.Sessions;

public partial class SshTerminalPaneView
{
    private const int MaximumInlineTaskRequestLength = 2048;
    private const int MaximumInlineTaskOutputLength = 6000;
    private const int MaximumInlineTaskResponseLength = 16 * 1024;

    private AiChatService? _inlineTaskService;
    private CancellationTokenSource? _inlineTaskRequest;
    private InlineTaskUiState _inlineTaskState;
    private string _inlineTaskRequestText = string.Empty;
    private string _inlineTaskLastCommand = string.Empty;
    private int _inlineTaskCompletedSteps;
    private int _inlineTaskBatchSteps;
    private int _inlineTaskPausedAtStep = -1;
    private InlineTaskCommandResult? _inlineTaskPausedObservation;
    private long? _inlineTaskCommandRecordId;
    private long _inlineTaskEpoch;
    private long? _inlineTaskGeneration;

    internal string InlineTaskStateName => _inlineTaskState.ToString();

    internal string InlineTaskStatusText => InlineTaskStatus.Text ?? string.Empty;

    internal bool IsInlineTaskInputOpen => InlineTaskPopover.IsOpen;

    internal bool IsInlineTaskInputFocused => InlineTaskInput.IsFocused;

    private void SubscribeInlineTaskSettings()
    {
        if (TopLevel.GetTopLevel(this)?.DataContext is not WorkspaceViewModel workspace)
        {
            return;
        }

        _inlineTaskService = workspace.InlineCompletionService;
    }

    private void UnsubscribeInlineTaskSettings()
    {
        _inlineTaskService = null;
    }

    private bool CanStartInlineTask(SshTerminalPaneViewModel pane) =>
        _attached &&
        ReferenceEquals(pane, _pane) &&
        pane.IsActive &&
        pane.IsConnected &&
        pane.Session.IsSelected &&
        pane.CanCompleteInput && !pane.IsViewingHistory &&
        !pane.IsAlternateScreenActive &&
        !pane.HasSensitivePrompt() &&
        _inlineTaskService is not null &&
        IsInlineTaskAvailableFor(pane);

    private bool IsInlineTaskAvailableFor(SshTerminalPaneViewModel pane) =>
        _inlineRuntimeSettings is
        {
            Enabled: true,
            EnableInlineTask: true,
        } settings &&
        !settings.InlineExcludedHosts.Contains(pane.Session.Host.Id);

    private int InlineTaskMaxTools =>
        Math.Clamp(_inlineRuntimeSettings?.MaxToolsPerReply ?? 25, 1, 100);

    private int InlineTaskPauseEverySteps =>
        Math.Clamp(_inlineRuntimeSettings?.PauseEverySteps ?? 0, 0, 1000);

    private void OnInlineTaskButtonClick(object? sender, RoutedEventArgs args)
    {
        if (_pane is not { } pane ||
            !CanStartInlineTask(pane) ||
            IsInlineTaskInProgress(_inlineTaskState))
        {
            if (!IsInlineTaskInProgress(_inlineTaskState))
            {
                ShowInlineTaskStatus("AiSshInlineTaskUnavailable");
            }

            return;
        }

        OpenInlineTaskInput(pane);
    }

    private void OnInlineTaskInputKeyDown(object? sender, KeyEventArgs args)
    {
        if (args.Key == Avalonia.Input.Key.Enter &&
            (args.KeyModifiers & KeyModifiers.Shift) == 0)
        {
            args.Handled = true;
            _ = StartInlineTaskFromInputAsync();
        }
    }

    private void OnInlineTaskCancelClick(object? sender, RoutedEventArgs args) =>
        InlineTaskPopover.IsOpen = false;

    private async void OnInlineTaskSubmitClick(object? sender, RoutedEventArgs args) =>
        await StartInlineTaskFromInputAsync();

    private async void OnInlineTaskContinueClick(object? sender, RoutedEventArgs args)
    {
        if (_inlineTaskState != InlineTaskUiState.Paused || _pane is not { } pane)
        {
            return;
        }

        _inlineTaskPausedAtStep = _inlineTaskCompletedSteps;
        var observation = _inlineTaskPausedObservation;
        _inlineTaskPausedObservation = null;
        QueueFocus();
        await RequestInlineTaskStepAsync(pane, observation);
    }

    private void OnInlineTaskStopClick(object? sender, RoutedEventArgs args)
    {
        if (_inlineTaskState is InlineTaskUiState.Idle or InlineTaskUiState.Stopped or
            InlineTaskUiState.Completed or InlineTaskUiState.Failed)
        {
            InvalidateInlineTask();
            return;
        }

        StopInlineTask();
    }

    private void OnInlineShortcutClick(object? sender, RoutedEventArgs args)
    {
        if (sender is TKCode.Arc.Button { Content: string prompt })
        {
            InlineTaskInput.Text = prompt;
            InlineTaskInput.CaretIndex = prompt.Length;
            InlineTaskInput.Focus();
        }
    }

    private void OpenInlineTaskInput(SshTerminalPaneViewModel pane, string? reply = null)
    {
        HideCompletions();
        if (reply is null)
        {
            var selection = pane.GetSelectedText()?.Trim();
            InlineQuoteText.Text = selection is { Length: > MaximumInlineTaskOutputLength }
                ? selection[..MaximumInlineTaskOutputLength]
                : selection;
        }
        var quote = InlineQuoteText.Text ?? string.Empty;
        InlineQuote.IsVisible = InlineQuoteBadge.IsVisible = quote.Length > 0;
        InlineQuoteCount.Text = InlineQuote.IsVisible
            ? Strings.Format("AiInlineQuote", quote.ReplaceLineEndings("\n").Count(ch => ch == '\n') + 1)
            : null;
        InlineReplyText.Text = reply;
        InlineReply.IsVisible = reply is not null;
        InlineReply.Offset = default;
        InlineShortcuts.IsVisible = reply is not null || InlineQuote.IsVisible;
        InlineTaskCancelButton.IsVisible = !InlineShortcuts.IsVisible;
        InlineTaskInput.Placeholder = Strings.Get(reply is null ? "AiSshInlineTaskPlaceholder" : "AiInlineFollow");
        _inlineTaskGeneration = pane.CurrentHandleGeneration;
        var draft = reply is null && !InlineQuote.IsVisible ? pane.GetInlineTaskDraft() : string.Empty;
        if (string.IsNullOrWhiteSpace(InlineTaskInput.Text) && draft.Length != 0)
        {
            InlineTaskInput.Text = draft;
        }

        InlineTaskInput.CaretIndex = InlineTaskInput.Text?.Length ?? 0;
        var initializeSurface = InlineTaskPopover.Surface is null;
        InlineTaskPopover.IsOpen = true;
        if (initializeSurface && InlineTaskPopover.Surface is { } surface)
        {
            surface.Padding = new Thickness(10);
            surface.CornerRadius = new CornerRadius(8);
            surface.BorderThickness = new Thickness(2, 1, 1, 1);
            surface.Bind(TKCode.Arc.PopoverSurface.BorderBrushProperty, new DynamicResourceExtension("AccentBorder"));
            surface.Bind(TKCode.Arc.PopoverSurface.BackgroundProperty, new DynamicResourceExtension("Surface"));
        }
        PositionInlineTaskButton();
        Dispatcher.UIThread.Post(
            () =>
            {
                if (InlineTaskPopover.IsOpen)
                {
                    InlineTaskInput.Focus();
                }
            },
            DispatcherPriority.Input);
    }

    private async Task StartInlineTaskFromInputAsync()
    {
        if (!InlineTaskPopover.IsOpen || IsInlineTaskInProgress(_inlineTaskState))
        {
            return;
        }

        if (_pane is not { } pane ||
            pane.CurrentHandleGeneration != _inlineTaskGeneration || !CanStartInlineTask(pane))
        {
            ShowInlineTaskStatus("AiSshInlineTaskUnavailable");
            return;
        }

        var request = InlineTaskInput.Text?.Trim() ?? string.Empty;
        if (request.Length == 0 ||
            request.Length > MaximumInlineTaskRequestLength ||
            request.Any(static character =>
                char.IsControl(character) &&
                character is not ('\r' or '\n' or '\t')))
        {
            return;
        }

        request = request.ReplaceLineEndings(" ");

        InlineTaskPopover.IsOpen = false;
        InlineTaskInput.Text = string.Empty;
        QueueFocus();
        _inlineTaskGeneration = pane.CurrentHandleGeneration;
        _inlineTaskRequestText = request;
        _inlineTaskLastCommand = string.Empty;
        _inlineTaskCompletedSteps = 0;
        _inlineTaskBatchSteps = 0;
        _inlineTaskPausedAtStep = -1;
        _inlineTaskPausedObservation = null;
        _inlineTaskCommandRecordId = null;
        _inlineTaskState = InlineTaskUiState.Planning;
        // A local transcript entry is optional when the shell is mid-escape or has no spare rows.
        pane.TryWriteInlineTaskNote(request);

        await RequestInlineTaskStepAsync(pane, observation: null);
    }

    private async Task RequestInlineTaskStepAsync(
        SshTerminalPaneViewModel pane,
        InlineTaskCommandResult? observation)
    {
        if (_inlineTaskService is not { } service ||
            !IsInlineTaskAvailableFor(pane) ||
            _inlineTaskBatchSteps >= InlineTaskMaxTools)
        {
            PauseInlineTask(observation);
            return;
        }

        var cancellation = new CancellationTokenSource();
        var previous = _inlineTaskRequest;
        _inlineTaskRequest = cancellation;
        previous?.Cancel();
        var epoch = ++_inlineTaskEpoch;
        var generation = pane.CurrentHandleGeneration;
        var promptRecordId = pane.GetInlineTaskCommandRecordId();
        _inlineTaskState = InlineTaskUiState.Planning;
        InlineTaskStatus.Text = Strings.Get(observation is null
            ? "AiSshInlineTaskPlanning"
            : "AiSshInlineTaskAnalyzing");
        RefreshInlineTaskSurface();

        try
        {
            var payload = BuildInlineTaskPayload(pane, observation);
            var preview = await pane.Session.PrepareInlineAsync(service, payload, cancellation.Token);
            var response = await service.SendAsync(
                preview,
                pane.Session.InlineHistory,
                cancellation.Token);
            var validPlan = TryParseInlineTaskPlan(response, out var plan);
            if (validPlan && plan.Command is not null)
            {
                cancellation.Token.ThrowIfCancellationRequested();
                await pane.WaitForParserReadyAsync(cancellation.Token);
            }

            if (!IsInlineTaskRequestCurrent(pane, epoch, generation, cancellation))
            {
                return;
            }

            if (promptRecordId is null || pane.GetInlineTaskCommandRecordId() != promptRecordId ||
                !pane.CanCompleteInput || pane.HasSensitivePrompt())
            {
                FailInlineTask("AiSshInlineTaskUnavailable");
                return;
            }

            if (!validPlan)
            {
                FailInlineTask("AiSshInlineTaskInvalidResponse");
                var text = ShellCommandPolicy.CleanOutput(response, MaximumInlineTaskResponseLength);
                if (text.Length > 0 && !pane.TryWriteInlineTaskNote(text))
                {
                    OpenInlineTaskInput(pane, text);
                }
                return;
            }

            if (!pane.TryWriteInlineTaskNote(plan.Explanation) && plan.Command is not null)
            {
                FailInlineTask("AiSshInlineTaskUnavailable");
                OpenInlineTaskInput(pane, plan.Explanation + "\n" + plan.Command);
                return;
            }

            pane.Session.RememberInlineTurn(preview, response);
            if (plan.Command is null)
            {
                _inlineTaskState = InlineTaskUiState.Completed;
                InlineTaskStatus.Text = Strings.Get("AiSshInlineTaskCompleted");
                RefreshInlineTaskSurface();
                OpenInlineTaskInput(pane, plan.Explanation);
                return;
            }

            _inlineTaskLastCommand = plan.Command;
            _inlineTaskCommandRecordId = promptRecordId;
            _inlineTaskState = InlineTaskUiState.WaitingForExecution;
            InlineTaskStatus.Text = Strings.Get("AiSshInlineTaskWaiting");
            await FillInlineTaskCommandAsync(pane, plan.Command, cancellation.Token);
            if (!IsInlineTaskRequestCurrent(pane, epoch, generation, cancellation))
            {
                return;
            }

            RefreshInlineTaskSurface();
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
        catch (TimeoutException)
        {
            if (IsInlineTaskRequestCurrent(pane, epoch, generation, cancellation))
            {
                FailInlineTask("AiSshInlineTaskUnavailable");
            }
        }
        catch (AiServiceException exception)
        {
            if (IsInlineTaskRequestCurrent(pane, epoch, generation, cancellation))
            {
                FailInlineTask(exception.Category == AiErrorCategory.Cancelled
                    ? "AiSshInlineTaskUnavailable"
                    : observation is null ? "AiSshInlineTaskUnknownResult" : "AiSshInlineTaskAnalysisFailed");
            }
        }
        catch (Exception)
        {
            if (IsInlineTaskRequestCurrent(pane, epoch, generation, cancellation))
            {
                FailInlineTask(observation is null ? "AiSshInlineTaskUnknownResult" : "AiSshInlineTaskAnalysisFailed");
            }
        }
        finally
        {
            if (ReferenceEquals(_inlineTaskRequest, cancellation))
            {
                _inlineTaskRequest = null;
            }

            cancellation.Dispose();
        }
    }

    private string BuildInlineTaskPayload(
        SshTerminalPaneViewModel pane,
        InlineTaskCommandResult? observation)
    {
        using var payload = new MemoryStream();
        using var writer = new Utf8JsonWriter(payload);
        writer.WriteStartObject();
        writer.WriteString("request", _inlineTaskRequestText);
        if (InlineQuoteText.Text is { Length: > 0 } quote)
        {
            writer.WriteString("quotedOutput", quote);
        }
        writer.WriteNumber("completedSteps", _inlineTaskCompletedSteps);
        writer.WriteString("shell", "posix");
        writer.WriteString("workingDirectory", pane.GetShellWorkingDirectory());
        writer.WriteString("lastCommand", observation?.CommandLine is { Length: > 0 } commandLine
            ? commandLine
            : _inlineTaskLastCommand);
        if (observation?.ExitCode is { } exitCode)
        {
            writer.WriteNumber("exitCode", exitCode);
        }
        else
        {
            writer.WriteNull("exitCode");
        }

        writer.WriteString("lastOutput", observation?.Output ?? string.Empty);
        writer.WriteBoolean("resultUnknown", observation?.Abandoned == true);
        writer.WriteEndObject();
        writer.Flush();
        return Encoding.UTF8.GetString(payload.ToArray());
    }

    private async Task FillInlineTaskCommandAsync(
        SshTerminalPaneViewModel pane,
        string command,
        CancellationToken cancellationToken)
    {
        var draftLength = pane.GetInlineTaskDraft().Length;
        cancellationToken.ThrowIfCancellationRequested();
        pane.InvalidateCompletionDraft();
        // Replace the known ASCII draft in a single write, ahead of the user's Enter.
        await pane.Session.SendTextInputAsync(pane, new string('\u007f', draftLength) + command);
        cancellationToken.ThrowIfCancellationRequested();
    }

    private bool IsInlineTaskRequestCurrent(
        SshTerminalPaneViewModel pane,
        long epoch,
        long? generation,
        CancellationTokenSource cancellation) =>
        _attached &&
        ReferenceEquals(pane, _pane) &&
        _inlineTaskEpoch == epoch &&
        ReferenceEquals(_inlineTaskRequest, cancellation) &&
        !cancellation.IsCancellationRequested &&
        pane.IsActive &&
        pane.IsConnected &&
        pane.Session.IsSelected &&
        pane.CurrentHandleGeneration == generation &&
        IsInlineTaskAvailableFor(pane);

    private static bool TryParseInlineTaskPlan(string response, out InlineTaskPlan plan)
    {
        plan = default;
        if (string.IsNullOrWhiteSpace(response) ||
            response.Length > MaximumInlineTaskResponseLength)
        {
            return false;
        }

        response = response.Trim();
        var newline = response.IndexOf('\n');
        if (newline >= 3 && response.StartsWith("```", StringComparison.Ordinal) &&
            response.EndsWith("```", StringComparison.Ordinal))
        {
            var language = response[3..newline].Trim();
            if (language.Length == 0 || language.Equals("json", StringComparison.OrdinalIgnoreCase))
            {
                response = response[(newline + 1)..^3];
            }
        }

        try
        {
            using var document = JsonDocument.Parse(response);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("explanation", out var explanationElement) ||
                explanationElement.ValueKind != JsonValueKind.String ||
                explanationElement.GetString() is not { } explanation ||
                explanation.Length == 0 ||
                explanation.Any(static character =>
                    char.IsControl(character) && character is not ('\r' or '\n' or '\t')))
            {
                return false;
            }

            string? command = null;
            if (root.TryGetProperty("command", out var commandElement) &&
                commandElement.ValueKind != JsonValueKind.Null)
            {
                if (commandElement.ValueKind != JsonValueKind.String ||
                    !ShellCommandPolicy.TryValidateCommand(
                        commandElement.GetString(),
                        out _))
                {
                    return false;
                }

                command = commandElement.GetString()!.Trim();
            }

            plan = new(explanation.Trim(), command);
            return plan.Explanation.Length != 0;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private void TryObserveInlineTask()
    {
        if (_inlineTaskState != InlineTaskUiState.Observing ||
            _pane is not { } pane ||
            _inlineTaskCommandRecordId is not { } recordId)
        {
            return;
        }

        if (pane.HasSensitivePrompt())
        {
            InvalidateInlineTask();
            return;
        }

        var result = pane.ReadCompletedInlineTaskCommand(
            recordId,
            MaximumInlineTaskOutputLength);
        if (result is null)
        {
            // Filling the command invalidated the draft. A fresh input boundary without a
            // completed record means the shell redrew the prompt without tracking execution.
            if (pane.CanCompleteInput || !pane.HasInlineTaskCommandRecord(recordId))
            {
                FailInlineTask("AiSshInlineTaskUnknownResult");
            }

            return;
        }

        // Some shells start a fresh primary prompt without reporting the previous exit status.
        if (!pane.CanCompleteInput || pane.GetInlineTaskCommandRecordId() is not { } nextId || nextId == recordId)
        {
            return;
        }

        if (result.Abandoned && !result.Started && result.Output.Length == 0)
        {
            FailInlineTask("AiSshInlineTaskUnknownResult");
            return;
        }

        _inlineTaskCommandRecordId = null;
        _inlineTaskCompletedSteps++;
        _inlineTaskBatchSteps++;
        if (result.ExitCode is { } exitCode)
        {
            InlineTaskStatus.Text = Strings.Format(
                "AiSshInlineTaskExitCode",
                exitCode);
        }

        if (_inlineTaskBatchSteps >= InlineTaskMaxTools)
        {
            PauseInlineTask(result);
            return;
        }

        var pauseEvery = InlineTaskPauseEverySteps;
        if (pauseEvery > 0 &&
            _inlineTaskCompletedSteps % pauseEvery == 0 &&
            _inlineTaskPausedAtStep != _inlineTaskCompletedSteps)
        {
            PauseInlineTask(result);
            return;
        }

        _inlineTaskState = InlineTaskUiState.Planning;
        _ = RequestInlineTaskStepAsync(pane, result);
    }

    private void PauseInlineTask(InlineTaskCommandResult? observation = null)
    {
        _inlineTaskBatchSteps = 0;
        _inlineTaskPausedObservation = observation;
        _inlineTaskState = InlineTaskUiState.Paused;
        InlineTaskStatus.Text = Strings.Get("AiSshInlineTaskPaused");
        RefreshInlineTaskSurface();
    }

    private void StopInlineTask()
    {
        _inlineTaskEpoch++;
        var cancellation = _inlineTaskRequest;
        _inlineTaskRequest = null;
        cancellation?.Cancel();
        _inlineTaskCommandRecordId = null;
        _inlineTaskPausedObservation = null;
        _inlineTaskState = InlineTaskUiState.Stopped;
        InlineTaskStatus.Text = Strings.Get("AiSshInlineTaskStopped");
        RefreshInlineTaskSurface();
    }

    private void FailInlineTask(string statusKey)
    {
        _inlineTaskEpoch++;
        var cancellation = _inlineTaskRequest;
        _inlineTaskRequest = null;
        cancellation?.Cancel();
        _inlineTaskCommandRecordId = null;
        _inlineTaskPausedObservation = null;
        _inlineTaskState = InlineTaskUiState.Failed;
        InlineTaskStatus.Text = Strings.Get(statusKey);
        RefreshInlineTaskSurface();
    }

    private void InvalidateInlineTask()
    {
        _inlineTaskEpoch++;
        var cancellation = _inlineTaskRequest;
        _inlineTaskRequest = null;
        cancellation?.Cancel();
        _inlineTaskCommandRecordId = null;
        _inlineTaskPausedObservation = null;
        _inlineTaskState = InlineTaskUiState.Idle;
        _inlineTaskGeneration = null;
        InlineTaskPopover.IsOpen = false;
        InlineQuoteText.Text = null;
        InlineReplyText.Text = null;
        InlineTaskStatus.Text = string.Empty;
        RefreshInlineTaskSurface();
    }

    private void ShowInlineTaskStatus(string key)
    {
        _inlineTaskState = InlineTaskUiState.Failed;
        InlineTaskStatus.Text = Strings.Get(key);
        RefreshInlineTaskSurface();
    }

    private void RefreshInlineTaskSurface()
    {
        var running = IsInlineTaskInProgress(_inlineTaskState);
        var thinking = _inlineTaskState == InlineTaskUiState.Planning;
        var awaitingEnter = _inlineTaskState == InlineTaskUiState.WaitingForExecution;
        InlineTaskProgress.IsVisible = thinking;
        InlineTaskProgress.IsIndeterminate = thinking;
        InlineTaskReturnGlyph.IsVisible = awaitingEnter;
        InlineTaskStatusGlyph.IsVisible = !thinking && !awaitingEnter;
        InlineTaskActions.IsVisible = running || _inlineTaskState is InlineTaskUiState.Failed or InlineTaskUiState.Stopped;
        InlineTaskContinueButton.IsVisible = _inlineTaskState == InlineTaskUiState.Paused;
        InlineTaskStopButton.Content = Strings.Get(running ? "AiSshInlineTaskStop" : "Close");

        PositionInlineTaskButton();
    }

    private void PositionInlineTaskActions()
    {
        if (!InlineTaskActions.IsVisible)
        {
            return;
        }

        var viewport = Terminal.Bounds.Size;
        var padding = Terminal.Padding;
        InlineTaskActions.MaxWidth = Math.Max(0, viewport.Width - 2 * padding);
        InlineTaskActions.Measure(new Size(InlineTaskActions.MaxWidth, double.PositiveInfinity));
        var size = InlineTaskActions.DesiredSize;
        var position = new Point(padding, 0);
        var inTerminal = false;
        if (_inlineTaskState is InlineTaskUiState.Planning or InlineTaskUiState.WaitingForExecution &&
            _pane is { IsViewingHistory: false } pane && Terminal.Snapshot is { } frame &&
            frame.Cursor is { Visible: true, PasswordInput: false } cursor &&
            (uint)cursor.Row < (uint)frame.Rows.Length && (uint)cursor.Column < (uint)frame.Columns &&
            size.Width > 0 && size.Height > 0 && size.Height <= viewport.Height)
        {
            var anchorRow = cursor.Row;
            // The question or last command output sits immediately above the shell's primary prompt.
            if (_inlineTaskState == InlineTaskUiState.Planning && pane.GetInlineTaskPromptRow(frame) is > 0 and var top &&
                top <= frame.Rows.Length && LastOccupiedColumn(frame.Rows[top - 1]) >= 0)
            {
                anchorRow = top - 1;
            }

            var cursorEnd = Terminal.CellBounds(cursor.Column, cursor.Row, 1).Right;
            double FreeSpaceStart(int row)
            {
                var last = LastOccupiedColumn(frame.Rows[row]);
                var end = last < 0 ? padding - 6 : Terminal.CellBounds(last, row, 1).Right;
                return 6 + (row == cursor.Row ? Math.Max(end, cursorEnd) : end);
            }

            var anchorX = FreeSpaceStart(anchorRow);
            var maxX = viewport.Width - padding - size.Width;
            // At the right margin use free space on a neighboring row, leaving the command legible.
            foreach (var row in (ReadOnlySpan<int>)[anchorRow, anchorRow - 1, anchorRow + 1])
            {
                if ((uint)row >= (uint)frame.Rows.Length)
                {
                    continue;
                }

                var cell = Terminal.CellBounds(0, row, 1);
                var hintTop = cell.Center.Y - size.Height / 2;
                if (size.Height > cell.Height && row != anchorRow)
                {
                    hintTop = row < anchorRow ? cell.Bottom - size.Height : cell.Top;
                }

                var hintBottom = hintTop + size.Height;
                if (size.Height > cell.Height * 2 || hintTop < 0 || hintBottom > viewport.Height)
                {
                    continue;
                }

                var left = FreeSpaceStart(row);
                if (hintTop < cell.Top && row > 0)
                {
                    left = Math.Max(left, FreeSpaceStart(row - 1));
                }
                if (hintBottom > cell.Bottom && row + 1 < frame.Rows.Length)
                {
                    left = Math.Max(left, FreeSpaceStart(row + 1));
                }
                if (left > maxX)
                {
                    continue;
                }

                position = new Point(Math.Clamp(anchorX, left, maxX), hintTop);
                inTerminal = true;
                break;
            }
        }

        Grid.SetRow(InlineTaskActions, inTerminal ? 1 : 2);
        var offset = (TranslateTransform)InlineTaskActions.RenderTransform!;
        offset.X = position.X;
        offset.Y = position.Y;
    }

    private static int LastOccupiedColumn(RowSnapshot row) =>
        Array.FindLastIndex(row.Cells, static cell => TCell.Codepoint(cell) != 0 || TCell.Width(cell) == CellWidth.SpacerTail);

    private void PositionInlineTaskButton()
    {
        if (InlineTaskPopover.Surface is { } surface)
        {
            surface.MaxWidth = 580;
            surface.Width = Math.Clamp(Terminal.Bounds.Width - 2 * Terminal.Padding, 0, 580);
        }
        PositionInlineTaskActions();
        if (_attached &&
            _pane is { } pane &&
            !IsInlineTaskInProgress(_inlineTaskState) &&
            CanStartInlineTask(pane))
        {
            var cursor = Terminal.CursorRectangle;
            var buttonWidth = InlineTaskButton.Width;
            var buttonHeight = InlineTaskButton.Height;
            if (cursor.Width > 0 &&
                cursor.Height > 0 &&
                double.IsFinite(buttonWidth) &&
                double.IsFinite(buttonHeight) &&
                buttonWidth > 0 &&
                buttonHeight > 0 &&
                Terminal.Bounds.Width > buttonWidth &&
                Terminal.Bounds.Height > buttonHeight)
            {
                var x = Math.Clamp(
                    cursor.Right + 5 + (_inlineSuffix?.Length ?? 0) * cursor.Width,
                    0,
                    Terminal.Bounds.Width - buttonWidth);
                var y = Math.Clamp(
                    cursor.Top + (cursor.Height - buttonHeight) / 2,
                    0,
                    Terminal.Bounds.Height - buttonHeight);
                InlineTaskAnchor.Margin = new Thickness(Terminal.Padding, y, 0, 0);
                InlineTaskButton.Margin = new Thickness(x, y, 0, 0);
                InlineTaskButton.IsVisible = true;
                return;
            }
        }

        InlineTaskButton.IsVisible = false;
    }

    private bool TryHandleInlineTaskKey(
        SshTerminalPaneViewModel pane,
        KeyInput input)
    {
        if (input.Action == KeyAction.Release)
        {
            return false;
        }

        var modifiers = GetShortcutModifiers(input);
        if (input.Key == TerminalKey.Escape && IsInlineTaskInProgress(_inlineTaskState))
        {
            return true;
        }

        if (modifiers == KeyMods.Alt &&
            (input.Key is TerminalKey.Enter or TerminalKey.NumpadEnter) &&
            !IsInlineTaskInProgress(_inlineTaskState) &&
            CanStartInlineTask(pane))
        {
            OpenInlineTaskInput(pane);
            return true;
        }

        if (_inlineTaskState == InlineTaskUiState.WaitingForExecution)
        {
            if (modifiers == KeyMods.None &&
                (input.Key is TerminalKey.Enter or TerminalKey.NumpadEnter))
            {
                if (_inlineTaskCommandRecordId is null || pane.GetInlineTaskCommandRecordId() != _inlineTaskCommandRecordId)
                {
                    FailInlineTask("AiSshInlineTaskUnknownResult");
                    return true;
                }

                _inlineTaskState = InlineTaskUiState.Observing;
                InlineTaskStatus.Text = Strings.Get("AiSshInlineTaskObserving");
                RefreshInlineTaskSurface();
                return false;
            }

            if (!IsModifierOnly(input.Key))
            {
                InvalidateInlineTask();
            }

            return false;
        }

        if ((_inlineTaskState is InlineTaskUiState.Planning or InlineTaskUiState.Paused) &&
            !IsModifierOnly(input.Key))
        {
            InvalidateInlineTask();
        }

        return false;
    }

    private static bool IsModifierOnly(TerminalKey key) =>
        key is TerminalKey.ShiftLeft or TerminalKey.ShiftRight or
            TerminalKey.ControlLeft or TerminalKey.ControlRight or
            TerminalKey.AltLeft or TerminalKey.AltRight or
            TerminalKey.MetaLeft or TerminalKey.MetaRight;

    private static bool IsInlineTaskInProgress(InlineTaskUiState state) =>
        state is InlineTaskUiState.Planning or
            InlineTaskUiState.WaitingForExecution or
            InlineTaskUiState.Observing or
            InlineTaskUiState.Paused;

    private void ObserveInlineTaskTerminalState(SshTerminalPaneViewModel pane)
    {
        if (InlineTaskPopover.IsOpen &&
            (!CanStartInlineTask(pane) || pane.CurrentHandleGeneration != _inlineTaskGeneration))
        {
            InvalidateInlineTask();
            return;
        }

        if (_inlineTaskState == InlineTaskUiState.Idle)
        {
            PositionInlineTaskButton();
            return;
        }

        if (!_attached ||
            !ReferenceEquals(pane, _pane) ||
            !pane.IsActive ||
            !pane.IsConnected ||
            !pane.Session.IsSelected ||
            pane.CurrentHandleGeneration != _inlineTaskGeneration ||
            pane.IsAlternateScreenActive)
        {
            InvalidateInlineTask();
            return;
        }

        if (_inlineTaskState == InlineTaskUiState.Observing)
        {
            TryObserveInlineTask();
        }
        else if (_inlineTaskState == InlineTaskUiState.WaitingForExecution &&
                 (pane.GetInlineTaskCommandRecordId() != _inlineTaskCommandRecordId || pane.HasSensitivePrompt()))
        {
            InvalidateInlineTask();
            return;
        }
        else if ((_inlineTaskState is InlineTaskUiState.Planning or
                  InlineTaskUiState.Paused) &&
                 !pane.CanCompleteInput)
        {
            InvalidateInlineTask();
            return;
        }

        RefreshInlineTaskSurface();
    }

    private enum InlineTaskUiState
    {
        Idle,
        Planning,
        WaitingForExecution,
        Observing,
        Paused,
        Completed,
        Stopped,
        Failed,
    }

    private readonly record struct InlineTaskPlan(
        string Explanation,
        string? Command);
}
