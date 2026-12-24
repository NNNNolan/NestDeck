using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NestDeck.Core.AI;
using NestDeck.Services.Ai;
using NestDeck.ViewModels.Sessions;

namespace NestDeck.ViewModels.Ai;

public sealed partial class AiAssistantViewModel
{
    private TranslationReview? _translationReview;

    [ObservableProperty]
    private string? _translationText;

    public bool HasTranslationReview => _translationReview is not null;

    public bool IsTranslationSending => IsSending && _operation?.IsTranslation == true;

    internal async Task PreviewSelectionTranslationAsync(
        SshTerminalPaneViewModel pane, long revision, string selection)
    {
        if (_service is not AiChatService || !_isOpen || !_canUseChat || IsBusy || IsArchived ||
            _active.SessionId != pane.Session.SessionId || !IsCurrentSelection(pane, revision, selection))
        {
            return;
        }

        var conversation = _active.Current;
        var operation = StartOperation(_active, CancellationToken.None, isTranslation: true);
        SetStatus(AssistantStatusKind.Preparing);
        try
        {
            var prepared = await PrepareForDestinationAsync(
                _active, conversation, selection, operation, isTranslation: true).ConfigureAwait(true);
            if (prepared is not null && IsOperationCurrent(operation) && IsCurrentSelection(pane, revision, selection))
            {
                SetTranslationReview(new TranslationReview(pane, revision, selection, prepared.Preview));
            }
        }
        catch (Exception exception)
        {
            HandleFailure(exception, operation);
        }
        finally
        {
            EndOperation(operation);
        }
    }

    [RelayCommand]
    private async Task ConfirmSelectionTranslationAsync()
    {
        if (_service is not AiChatService service || _translationReview is not { } review || IsBusy)
        {
            return;
        }

        if (review.Preview.ConversationId != _active.Current.Id ||
            !IsCurrentSelection(review.Pane, review.SelectionRevision, review.SourceSelection))
        {
            SetTranslationReview(null);
            return;
        }

        var text = TranslationText;
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        var conversation = _active.Current;
        var operation = StartOperation(_active, CancellationToken.None,
            isTranslation: true, preserveTranslationReview: true);
        SetStatus(AssistantStatusKind.Preparing);
        try
        {
            var preview = await service.PrepareTranslationAsync(
                conversation.Id, review.Pane.Session.Host, text, operation.Token).ConfigureAwait(true);
            if (!IsOperationCurrent(operation) || !ReferenceEquals(_translationReview, review))
            {
                return;
            }

            if (!IsCurrentSelection(review.Pane, review.SelectionRevision, review.SourceSelection))
            {
                SetTranslationReview(null);
                return;
            }

            if (!preview.SharesConfiguration(review.Preview))
            {
                SetTranslationReview(null);
                throw new AiServiceException(AiErrorCategory.Cancelled, "The AI configuration changed during selection review.");
            }

            if (!string.Equals(preview.Text, text, StringComparison.Ordinal))
            {
                SetTranslationReview(review with { Preview = preview });
                return;
            }

            SetTranslationReview(null);
            await SendPreparedAsync(operation, new PreparedResult(conversation, preview), preview.Text, null)
                .ConfigureAwait(true);
        }
        catch (Exception exception)
        {
            HandleFailure(exception, operation);
        }
        finally
        {
            EndOperation(operation);
        }
    }

    [RelayCommand]
    private void CancelSelectionTranslation() => SetTranslationReview(null);

    private bool IsCurrentSelection(SshTerminalPaneViewModel pane, long revision, string selection) =>
        ReferenceEquals(_sshActionSession, pane.Session) &&
        ReferenceEquals(pane.Session.ActivePane, pane) &&
        pane.IsConnected && pane.SelectionRevision == revision &&
        string.Equals(pane.GetSelectedText(), selection, StringComparison.Ordinal);

    private void SetTranslationReview(TranslationReview? review)
    {
        if (_translationReview is null && review is null)
        {
            return;
        }

        _translationReview = review;
        TranslationText = review?.Preview.Text;
        OnPropertyChanged(nameof(HasTranslationReview));
    }

    private sealed record TranslationReview(
        SshTerminalPaneViewModel Pane, long SelectionRevision, string SourceSelection, AiChatPreview Preview);
}
