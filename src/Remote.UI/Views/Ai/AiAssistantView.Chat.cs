using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Remote.Core.AI;
using Remote.UI.Resources;
using Remote.UI.ViewModels.Ai;
using StreamMark.Avalonia.Extensions;
using TKCode.Arc.DesignTokens;
using Arc = TKCode.Arc;

namespace Remote.UI.Views.Ai;

public partial class AiAssistantView
{
    private static readonly AttachedProperty<string?> MessageTimeProperty =
        AvaloniaProperty.RegisterAttached<AiAssistantView, AvaloniaObject, string?>("MessageTime");

    private Arc.AiComposer? _composer;
    private AiAssistantViewModel? _chatAssistant;
    private Guid _conversationId;
    private AiChatMessageViewModel[] _displayedMessages = [];
    private readonly HashSet<Arc.AiChatTurn> _displayedTurns = [];
    private readonly Dictionary<Guid, AiSshActionToolItem> _sshActionTools = [];
    private readonly HashSet<Guid> _expandedSshApprovalIds = [];
    private NativeSubmission? _submission;
    private bool _deferredTranscriptRebuild;
    private bool _refreshingComposer;
    private bool _resettingSentDraft;
    private bool _watchingSshApprovalExpansion;

    private void ConfigureChat()
    {
        // AiChat creates its own MarkdownServices, using the shared image pipeline.
        var images = MarkdownServices.Default.Images;
        images.Policy = images.Policy with
        {
            AutoLoad = false,
            AllowHttp = false,
            AllowedHosts = [],
            AllowedFileRoots = [],
        };
        Chat.CitationInvoked += (_, e) => e.Handled = true;
        Chat.Responder = new ChatResponder(this);
        Chat.TemplateApplied += OnChatTemplateApplied;
        Chat.MessageSent += OnNativeMessageSent;
        Chat.ReplyCompleted += OnNativeReplyCompleted;
        Chat.NewChatRequested += OnNativeNewChatRequested;
        RefreshChatLabels();
    }

    private void OnChatTemplateApplied(object? sender, TemplateAppliedEventArgs e)
    {
        if (e.NameScope.Find<Control>(Arc.AiChat.HeaderPart) is { } header)
        {
            header.IsVisible = false;
        }

        if (e.NameScope.Find<TemplatedControl>(Arc.AiChat.EmptyPart) is { } emptyState)
        {
            emptyState.TemplateApplied += OnEmptyStateTemplateApplied;
        }

        if (_composer is not null)
        {
            _composer.TemplateApplied -= OnComposerTemplateApplied;
            _composer.PropertyChanged -= OnComposerPropertyChanged;
            _composer.SizeChanged -= OnComposerSizeChanged;
        }

        _composer = e.NameScope.Find<Arc.AiComposer>(Arc.AiChat.ComposerPart);
        if (_composer is not null)
        {
            _composer.MinLines = 2;
            _composer.MaxLines = 4;
            _composer.MaxFileSize = AiImageAttachment.MaximumBytes;
            _composer.LongPasteCharacters = 0;
            _composer.LongPasteLines = 0;
            _composer.TemplateApplied += OnComposerTemplateApplied;
            _composer.PropertyChanged += OnComposerPropertyChanged;
            _composer.SizeChanged += OnComposerSizeChanged;
            RefreshComposer();
        }
    }

    private void OnMessageTimeLoaded(object? sender, RoutedEventArgs args)
    {
        if (sender is not TextBlock { Parent: StackPanel header } label ||
            AdornerLayer.GetAdornedElement(header) is not Control part)
        {
            return;
        }

        var property = AvaloniaPropertyRegistry.Instance.FindRegistered(
            part, part.Name == "PART_User" ? "Message" : "Reply");
        if (property is not null && part.GetValue(property) is AvaloniaObject message)
        {
            label[!TextBlock.TextProperty] = message[!MessageTimeProperty];
        }
    }

    private static void OnComposerTemplateApplied(object? sender, TemplateAppliedEventArgs args)
    {
        if (args.NameScope.Find<Control>(Arc.AiComposer.SendPart) is { } send)
        {
            send.Margin = new Thickness(8, 0, -38, 0);
        }

        if (args.NameScope.Find<TemplatedControl>(Arc.AiComposer.EditorPart) is { } editor)
        {
            editor.Padding = new Thickness(9, 8);
        }
    }

    private static void OnEmptyStateTemplateApplied(object? sender, TemplateAppliedEventArgs args)
    {
        if (args.NameScope.Find<Control>("PART_Greeting") is TextBlock greeting)
        {
            greeting.LineHeight = double.NaN;
        }
    }

    private void OnComposerSizeChanged(object? sender, SizeChangedEventArgs args) =>
        SuggestionBar.Margin = new Thickness(12, 0, 12, args.NewSize.Height + 20);

    private void OnComposerPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == Arc.AiComposer.TextProperty &&
            !_refreshingComposer && !_resettingSentDraft &&
            _assistant is { CanEditDraft: true } assistant &&
            _composer is { } composer)
        {
            assistant.Draft = composer.Text;
        }
    }

    private void RefreshComposer(bool clearAttachments = false)
    {
        if (_composer is not { } composer)
        {
            return;
        }

        _refreshingComposer = true;
        try
        {
            if (clearAttachments && composer.Attachments.Count != 0)
            {
                composer.Clear();
            }

            composer.IsEnabled = _assistant?.CanEditDraft == true;
            if (_submission is null)
            {
                composer.Text = _assistant?.Draft ?? string.Empty;
            }
        }
        finally
        {
            _refreshingComposer = false;
        }
    }

    private void RefreshChat(bool rebuildTranscript = false)
    {
        var assistant = _assistant;
        var id = assistant?.ActiveConversationId ?? Guid.Empty;
        var clearAttachments = false;
        if (!ReferenceEquals(_chatAssistant, assistant) || id != _conversationId)
        {
            if (assistant?.IsMovingNativePrompt == true &&
                _submission is { } moving &&
                ReferenceEquals(moving.Assistant, assistant))
            {
                _submission = moving with { MessageCount = 0 };
                moving.Conversation.Turns.Clear();
                moving.Conversation.Turns.Add(moving.Turn);
                moving.Conversation.Id = id.ToString("N");
                _displayedTurns.Clear();
                _displayedTurns.Add(moving.Turn);
            }
            else
            {
                clearAttachments = true;
                _submission = null;
                _deferredTranscriptRebuild = false;
                Chat.StopReply();
                _displayedTurns.Clear();
                Chat.CurrentConversation = null;
                Chat.Conversations.Clear();
            }

            _chatAssistant = assistant;
            _conversationId = id;
            _displayedMessages = [];
        }

        RefreshComposer(clearAttachments);
        var showSuggestions = assistant is { CanEditDraft: true } && (assistant.IsEmpty || assistant.IsStandalone);
        if (SuggestionBar.IsVisible != showSuggestions)
        {
            SuggestionBar.IsVisible = showSuggestions;
            Chat.Resources[AiChatTokens.Key(AiChatTokenKind.DockTopPadding)] = showSuggestions ? 38d : 10d;
        }
        SessionIcon.Data = assistant?.ProtocolLabel == "RDP" ? Arc.ArcIcons.Monitor : Arc.ArcIcons.Terminal;
        var model = assistant?.ModelName ?? string.Empty;
        ModelPill.IsVisible = !string.IsNullOrWhiteSpace(model);
        if (!string.Equals(Chat.SelectedModel?.Id ?? string.Empty, model, StringComparison.Ordinal))
        {
            Chat.Models.Clear();
            if (model.Length != 0)
            {
                Chat.Models.Add(new Arc.AiModel { Id = model, Name = model });
            }
        }

        if (assistant is null)
        {
            return;
        }

        if (_submission is { } pending)
        {
            _deferredTranscriptRebuild |= rebuildTranscript;
            if (assistant.Messages.Count > pending.MessageCount &&
                assistant.Messages[pending.MessageCount] is { IsUser: true } user)
            {
                pending.VisiblePrompt.Text = user.Text;
                pending.VisiblePrompt.SetValue(MessageTimeProperty, user.LocalTime);
                if (pending.MessageCount == 0)
                {
                    pending.Conversation.Title = Strings.Get("AssistantTitle");
                }
            }

            return;
        }

        var rebuild = rebuildTranscript || _deferredTranscriptRebuild;
        _deferredTranscriptRebuild = false;
        if (!rebuild && _displayedMessages.SequenceEqual(assistant.Messages))
        {
            return;
        }

        _displayedMessages = assistant.Messages.ToArray();
        _displayedTurns.Clear();
        _sshActionTools.Clear();
        Chat.Conversations.Clear();
        if (_displayedMessages.Length == 0)
        {
            Chat.CurrentConversation = null;
            return;
        }

        var conversation = new Arc.AiChatConversation
        {
            Id = id.ToString("N"),
            Title = assistant.Conversations.FirstOrDefault(item => item.ConversationId == id)?.Title
                ?? Strings.Get("AssistantTitle"),
        };
        Arc.AiChatReply? reply = null;
        foreach (var message in _displayedMessages)
        {
            if (message.IsUser)
            {
                reply = new Arc.AiChatReply { Status = Arc.AiChatReplyStatus.Stopped };
                var prompt = new Arc.AiChatUserMessage { Text = message.Text };
                prompt.SetValue(MessageTimeProperty, message.LocalTime);
                var turn = new Arc.AiChatTurn(prompt, reply);
                conversation.Turns.Add(turn);
                _displayedTurns.Add(turn);
            }
            else if (reply is not null)
            {
                reply.Status = Arc.AiChatReplyStatus.Done;
                BindAnswer(reply, message, assistant);

                reply = null;
            }
        }

        Chat.CurrentConversation = conversation;
    }

    private void RefreshChatLabels()
    {
        Chat.Labels = new Arc.AiChatLabels
        {
            Chat = Strings.Get("AssistantTitle"),
            Chats = _ => Strings.Get("AssistantHistory"),
            NewChat = Strings.Get("AssistantNewConversation"),
            UntitledChat = Strings.Get("AssistantTitle"),
            Model = model => $"{Strings.Get("SettingsAiModel")} {model}",
            Thinking = Strings.Get("AssistantStatusSending"),
            ThoughtFor = seconds => Strings.Format("AssistantThoughtFor", seconds),
            Copy = Strings.Get("RdpCopy"),
            Edit = Strings.Get("Edit"),
            Cancel = Strings.Get("Cancel"),
            Send = Strings.Get("AssistantSend"),
            SendMessage = Strings.Get("AssistantSend"),
            AttachFiles = Strings.Get("AssistantAttachImage"),
            StopReply = Strings.Get("AssistantStop"),
            Retry = Strings.Get("Retry"),
            Stopped = Strings.Get("AssistantStatusCancelled"),
            StoppedBeforeAnswering = Strings.Get("AssistantStatusCancelled"),
            ReplyFailed = Strings.Get("AssistantStatusFailed"),
            Message = _assistant?.MessagePlaceholder ?? Strings.Get("AssistantMessagePlaceholder"),
        };
    }

    private void OnNativeNewChatRequested(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (_assistant?.NewConversationCommand.CanExecute(null) == true)
        {
            _assistant.NewConversationCommand.Execute(null);
            FocusComposer();
        }
    }

    private void OnNativeMessageSent(object? sender, Arc.AiChatMessageSentEventArgs e)
    {
        var text = e.Prompt.Text;
        // The native view inserts a turn before dispatch. Display only the prepared prompt.
        e.Prompt.Text = string.Empty;
        if (e.Conversation.Turns.Count == 1)
        {
            e.Conversation.Title = Strings.Get("AssistantTitle");
        }

        if (_assistant is not { CanEditDraft: true, IsBusy: false } assistant ||
            _displayedTurns.Contains(e.Turn) ||
            _submission is not null)
        {
            Dispatcher.UIThread.Post(
                () => RefreshChat(rebuildTranscript: true),
                DispatcherPriority.Input);
            return;
        }

        _resettingSentDraft = true;
        Dispatcher.UIThread.Post(() => _resettingSentDraft = false, DispatcherPriority.Input);
        _displayedTurns.Add(e.Turn);
        _submission = new NativeSubmission(
            assistant, e.Conversation, e.Turn, e.Prompt, text, assistant.Messages.Count);
    }

    private void OnNativeReplyCompleted(object? sender, Arc.AiChatReplyEventArgs e)
    {
        var submission = _submission;
        if (submission is null || !ReferenceEquals(submission.Conversation, Chat.CurrentConversation) ||
            !ReferenceEquals(submission.Turn.SelectedVersion?.Reply, e.Reply))
        {
            return;
        }

        _submission = null;
        if (submission.VisiblePrompt.Text.Length != 0)
        {
            _displayedMessages = submission.Assistant.Messages.ToArray();
            var answer = submission.Assistant.Messages
                .Skip(submission.MessageCount)
                .LastOrDefault(static message => message.IsAssistant);
            if (answer is not null)
            {
                BindAnswer(e.Reply, answer, submission.Assistant);
            }
        }
        else
        {
            Chat.CurrentConversation = null;
            Chat.Conversations.Clear();
            _displayedMessages = [];
        }

        // Drop provisional output on stop or failure. The VM retains confirmed messages only.
        var rebuild = submission.Preview.Published &&
            (e.Reply.Status != Arc.AiChatReplyStatus.Done || submission.Preview.ReplaceWithFinal);
        Dispatcher.UIThread.Post(
            () => RefreshChat(rebuildTranscript: rebuild),
            DispatcherPriority.Input);
    }

    private void BindAnswer(
        Arc.AiChatReply reply,
        AiChatMessageViewModel message,
        AiAssistantViewModel assistant)
    {
        reply.SetValue(MessageTimeProperty, message.LocalTime);
        reply.Bind(Arc.AiChatReply.TextProperty, new Binding(nameof(AiChatMessageViewModel.Text))
        {
            Source = message,
            Mode = BindingMode.OneWay,
        });
        foreach (var activity in assistant.GetSshActions(message.Id))
        {
            AddSshActionTool(reply, activity);
        }
    }

    private void AddSshActionTool(Arc.AiChatReply reply, AiSshActionActivity activity)
    {
        var tool = reply.Tools
            .OfType<AiSshActionToolItem>()
            .FirstOrDefault(item =>
                string.Equals(
                    item.Id,
                    activity.Id.ToString("N"),
                    StringComparison.Ordinal));
        if (tool is null)
        {
            tool = new AiSshActionToolItem(
                activity,
                remember => _assistant?.ApproveSshActionByIdAsync(
                        activity.Id,
                        remember)
                    ?? Task.CompletedTask,
                () => _assistant?.RejectSshActionByIdAsync(activity.Id)
                    ?? Task.CompletedTask,
                () => _assistant?.UseSshActionResult(activity.Id));
            reply.Tools.Add(tool);
        }

        tool.Update(activity);
        _sshActionTools[activity.Id] = tool;
        if (tool.IsPending)
        {
            WatchPendingSshApprovalExpansion();
        }
    }

    private void WatchPendingSshApprovalExpansion()
    {
        if (!_sshActionTools.Values.Any(static tool => tool.IsPending) ||
            _watchingSshApprovalExpansion)
        {
            TryExpandPendingSshApprovals();
            return;
        }

        _watchingSshApprovalExpansion = true;
        Chat.LayoutUpdated += OnChatLayoutUpdatedForSshApprovalExpansion;
        Dispatcher.UIThread.Post(
            TryExpandPendingSshApprovals,
            DispatcherPriority.Loaded);
    }

    private void OnChatLayoutUpdatedForSshApprovalExpansion(
        object? sender,
        EventArgs e) =>
        TryExpandPendingSshApprovals();

    private void TryExpandPendingSshApprovals()
    {
        if (!_watchingSshApprovalExpansion)
        {
            return;
        }

        foreach (var tool in _sshActionTools.Values)
        {
            if (!tool.IsPending ||
                _expandedSshApprovalIds.Contains(tool.Activity.Id))
            {
                continue;
            }

            if (TryExpandSshApproval(tool))
            {
                _expandedSshApprovalIds.Add(tool.Activity.Id);
            }
        }

        if (_sshActionTools.Values.Any(tool =>
                tool.IsPending &&
                !_expandedSshApprovalIds.Contains(tool.Activity.Id)))
        {
            return;
        }

        _watchingSshApprovalExpansion = false;
        Chat.LayoutUpdated -= OnChatLayoutUpdatedForSshApprovalExpansion;
    }

    private bool TryExpandSshApproval(AiSshActionToolItem tool)
    {
        // Arc keeps AiToolChip internal; its public automation peer is the supported control surface.
        var root = ControlAutomationPeer.CreatePeerForElement(Chat);
        if (root is null)
        {
            return false;
        }

        var pending = new Queue<AutomationPeer>();
        var visited = new HashSet<AutomationPeer>();
        pending.Enqueue(root);
        while (pending.TryDequeue(out var peer))
        {
            if (!visited.Add(peer))
            {
                continue;
            }

            if (peer is IExpandCollapseProvider provider &&
                string.Equals(peer.GetName(), tool.DoneLabel, StringComparison.Ordinal) &&
                string.Equals(peer.GetHelpText(), tool.Summary, StringComparison.Ordinal))
            {
                if (provider.ExpandCollapseState is
                    ExpandCollapseState.Expanded or
                    ExpandCollapseState.PartiallyExpanded)
                {
                    return true;
                }

                if (provider.ExpandCollapseState == ExpandCollapseState.Collapsed)
                {
                    provider.Expand();
                    return true;
                }
            }

            foreach (var child in peer.GetChildren() ?? [])
            {
                pending.Enqueue(child);
            }
        }

        return false;
    }

    private sealed record NativeSubmission(
        AiAssistantViewModel Assistant,
        Arc.AiChatConversation Conversation,
        Arc.AiChatTurn Turn,
        Arc.AiChatUserMessage VisiblePrompt,
        string Text,
        int MessageCount)
    {
        public ReplyPreview Preview { get; } = new();
    }

    private sealed class ReplyPreview
    {
        public bool Published { get; set; }

        public bool ReplaceWithFinal { get; set; }
    }

    private sealed class ChatResponder(AiAssistantView view) : Arc.IAiChatResponder
    {
        public async IAsyncEnumerable<Arc.AiChatStreamEvent> RespondAsync(
            Arc.AiChatRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            if (view._submission is not { } submission ||
                !ReferenceEquals(submission.Conversation, request.Conversation))
            {
                yield return new Arc.AiChatErrorEvent(Strings.Get("AssistantStatusUnavailable"));
                yield break;
            }

            var previews = Channel.CreateBounded<string>(
                new BoundedChannelOptions(1)
                {
                    FullMode = BoundedChannelFullMode.DropOldest,
                    SingleReader = true,
                    SingleWriter = true,
                });
            var pendingReply = SubmitAsync();
            var visible = string.Empty;
            await foreach (var snapshot in previews.Reader.ReadAllAsync(cancellationToken))
            {
                if (!snapshot.StartsWith(visible, StringComparison.Ordinal) ||
                    snapshot.Length == visible.Length)
                {
                    continue;
                }

                var delta = snapshot[visible.Length..];
                visible = snapshot;
                submission.Preview.Published = true;
                yield return new Arc.AiChatTextDelta(delta);
            }

            var answer = await pendingReply;
            cancellationToken.ThrowIfCancellationRequested();
            if (answer is not null)
            {
                if (!answer.StartsWith(visible, StringComparison.Ordinal))
                {
                    submission.Preview.ReplaceWithFinal = true;
                }
                else if (answer.Length > visible.Length)
                {
                    yield return new Arc.AiChatTextDelta(answer[visible.Length..]);
                }
            }
            else
            {
                var (status, _) = DescribeStatus(
                    submission.Assistant.StatusKind, submission.Assistant.ErrorCategory);
                yield return new Arc.AiChatErrorEvent(status.Length == 0
                    ? Strings.Get("AssistantStatusFailed")
                    : status);
            }

            async Task<string?> SubmitAsync()
            {
                try
                {
                    var attachments = submission.VisiblePrompt.Attachments;
                    AiImageAttachment? image = null;
                    if (attachments.Count != 0)
                    {
                        if (!submission.Assistant.CanAttachImage || attachments.Count != 1 ||
                            attachments[0].File is not { } file ||
                            attachments[0].Status is Arc.AiAttachmentStatus.Error or Arc.AiAttachmentStatus.Uploading)
                        {
                            submission.Assistant.ReportImageUnavailable();
                            return null;
                        }

                        try
                        {
                            await using var stream = await file.OpenReadAsync();
                            // Read one byte beyond the limit even if the picker reported a smaller file.
                            var buffer = new byte[AiImageAttachment.MaximumBytes + 1];
                            var count = await stream.ReadAtLeastAsync(
                                buffer, buffer.Length, throwOnEndOfStream: false, cancellationToken);
                            image = AiImageAttachment.FromBytes(buffer.AsSpan(0, count));
                        }
                        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
                        {
                            if (ReferenceEquals(view._submission, submission))
                            {
                                submission.Assistant.ReportImageUnavailable();
                            }

                            return null;
                        }

                        if (!ReferenceEquals(view._submission, submission) || !submission.Assistant.CanAttachImage)
                        {
                            return null;
                        }
                    }

                    return await submission.Assistant.SubmitChatPromptAsync(
                        submission.Text, snapshot => previews.Writer.TryWrite(snapshot), cancellationToken, image);
                }
                finally
                {
                    previews.Writer.TryComplete();
                }
            }
        }
    }
}
