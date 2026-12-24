using NestDeck.Core.AI;
using NestDeck.Ssh.Completion;

namespace NestDeck.Services.Ai;

public sealed partial class AiChatService
{
    private const int MaximumInlineSuffixLength = 32;
    private const string InlineCompletionSystemPrompt =
        "Return either the completed public shell input or only its short missing suffix. " +
        "A completed input must begin with the supplied input unchanged. " +
        "Append at most 32 ASCII letters, digits, hyphens, underscores, or periods. " +
        "Never include paths, credentials, line breaks, quotation marks, shell operators, prior text beyond the supplied prefix, or an explanation.";
    private const int MaximumPredictionLength = 512;
    private const int MaximumPredictionContextLength = 2048;

    public Task<string?> SuggestSshCompletionAsync(
        string draft,
        CancellationToken cancellationToken) =>
        SuggestSshCompletionAsync(draft, hostId: null, cancellationToken);

    public async Task<string?> SuggestSshCompletionAsync(
        string draft,
        Guid? hostId,
        CancellationToken cancellationToken)
    {
        if (!PosixCompletionCatalog.IsPublicInlineCompletionDraft(draft))
        {
            return null;
        }

        var requestId = Guid.NewGuid();
        try
        {
            var preview = await PrepareCoreAsync(
                    requestId,
                    null,
                    draft,
                    AiTextPurpose.SshInlineCompletion,
                    cancellationToken,
                    hostId)
                .ConfigureAwait(false);
            if (!string.Equals(preview.Text, draft, StringComparison.Ordinal))
            {
                return null;
            }

            var response = await SendAsync(preview, [], cancellationToken).ConfigureAwait(false);
            return NormalizeInlineSuffix(draft, response);
        }
        catch (AiServiceException exception) when (exception.Category == AiErrorCategory.Cancelled && !cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        finally
        {
            ForgetConversation(requestId);
        }
    }

    private static string? NormalizeInlineSuffix(string draft, string response)
    {
        var candidate = response.Trim();
        var completeCandidate = candidate.StartsWith(draft, StringComparison.Ordinal) &&
            candidate.Length > draft.Length;
        var suffix = completeCandidate ? candidate[draft.Length..] : candidate;
        if (suffix.Length is 0 or > MaximumInlineSuffixLength ||
            suffix.Any(static character =>
                !char.IsAsciiLetterOrDigit(character) && character is not ('-' or '_' or '.')) ||
            (!completeCandidate && suffix.Contains(draft, StringComparison.Ordinal)) ||
            draft.Split(' ').Any(word => string.Equals(word, suffix, StringComparison.Ordinal)))
        {
            return null;
        }

        return PosixCompletionCatalog.IsPublicInlineCompletionDraft(draft + suffix)
            ? suffix
            : null;
    }

    public async Task<string?> SuggestSshPredictionAsync(
        string publicContext,
        Guid? hostId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(publicContext) ||
            publicContext.Length > MaximumPredictionContextLength ||
            publicContext.Any(static character =>
                char.IsControl(character) && character is not ('\r' or '\n')))
        {
            return null;
        }

        var requestId = Guid.NewGuid();
        try
        {
            var preview = await PrepareCoreAsync(
                    requestId,
                    null,
                    publicContext,
                    AiTextPurpose.Prediction,
                    cancellationToken,
                    hostId)
                .ConfigureAwait(false);
            var response = await SendAsync(preview, [], cancellationToken).ConfigureAwait(false);
            var prediction = response.Trim();
            if (prediction.Length is 0 or > MaximumPredictionLength ||
                prediction.Any(static character =>
                    character is < ' ' or > '~') ||
                prediction.Contains('\r') ||
                prediction.Contains('\n') ||
                prediction.Contains('`') ||
                prediction.Contains("$(", StringComparison.Ordinal))
            {
                return null;
            }

            var safe = await SafeActionTextAsync(
                    preview,
                    prediction,
                    cancellationToken)
                .ConfigureAwait(false);
            return safe.Length is > 0 and <= MaximumPredictionLength
                ? safe
                : null;
        }
        catch (AiServiceException exception) when (
            exception.Category is AiErrorCategory.Cancelled or AiErrorCategory.InvalidResponse)
        {
            return null;
        }
        finally
        {
            ForgetConversation(requestId);
        }
    }
}
