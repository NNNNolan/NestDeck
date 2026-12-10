using System.Text;
using Remote.Core.AI;
using Remote.Core.Security;
using Remote.Security;

namespace Remote.Services.Ai;

/// <summary>
/// Provides privacy-safe conversation history to the application.
/// </summary>
public interface IAiConversationHistoryService
{
    Task<IReadOnlyList<AiHistorySummary>> ListAsync(
        CancellationToken cancellationToken = default);

    Task<AiHistoryTranscript?> GetAsync(
        Guid conversationId,
        CancellationToken cancellationToken = default);

    Task<AiHistoryWriteStatus> SaveAsync(
        AiHistoryTranscript transcript,
        CancellationToken cancellationToken = default);

    Task DeleteAsync(
        Guid conversationId,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Validates completed safe chat text before persisting it as history.
/// </summary>
public sealed class AiConversationHistoryService : IAiConversationHistoryService
{
    internal const int MaximumMessages = 4096;
    internal const int MaximumMessageCharacters = 1024 * 1024;
    internal const int MaximumTranscriptCharacters = 8 * 1024 * 1024;
    internal const int MaximumTitleCharacters = 80;

    private readonly IAiHistoryStore _store;
    private readonly SensitiveTextRedactor _redactor;
    private readonly IConversationAliasRegistry _aliases;
    private readonly TimeProvider _timeProvider;

    public AiConversationHistoryService(
        IAiHistoryStore store,
        SensitiveTextRedactor redactor,
        IConversationAliasRegistry aliases,
        TimeProvider timeProvider)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _redactor = redactor ?? throw new ArgumentNullException(nameof(redactor));
        _aliases = aliases ?? throw new ArgumentNullException(nameof(aliases));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<AiHistorySummary>> ListAsync(
        CancellationToken cancellationToken = default)
    {
        try
        {
            return await _store.ListAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (AiHistoryException)
        {
            throw;
        }
        catch (Exception)
        {
            throw StorageFailure();
        }
    }

    /// <inheritdoc />
    public async Task<AiHistoryTranscript?> GetAsync(
        Guid conversationId,
        CancellationToken cancellationToken = default)
    {
        ValidateConversationId(conversationId);
        try
        {
            var transcript = await _store
                .GetAsync(conversationId, cancellationToken)
                .ConfigureAwait(false);
            if (transcript is null)
            {
                return null;
            }

            ValidateSafeText(
                transcript.Summary.ConversationId.ToString("D"),
                transcript.Summary.Title);
            ValidateMessages(
                transcript.Summary.ConversationId,
                transcript.Messages);
            ValidateSshActions(
                transcript.Messages.Count,
                transcript.SshActions);
            ValidateSshPermissionHashes(transcript.SshPermissionHashes);
            return transcript;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (AiHistoryException)
        {
            throw;
        }
        catch (Exception)
        {
            throw StorageFailure();
        }
    }

    /// <inheritdoc />
    public async Task<AiHistoryWriteStatus> SaveAsync(
        AiHistoryTranscript transcript,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transcript);
        var summary = transcript.Summary;
        ValidateConversationId(summary.ConversationId);
        ValidateAssociation(summary.SessionId, nameof(summary.SessionId));
        ValidateAssociation(summary.HostId, nameof(summary.HostId));
        if (summary.Protocol is { } protocol && !Enum.IsDefined(protocol))
        {
            throw InvalidRecord();
        }

        ValidateMessages(summary.ConversationId, transcript.Messages);
        ValidateSshActions(
            transcript.Messages.Count,
            transcript.SshActions);
        ValidateSshPermissionHashes(transcript.SshPermissionHashes);
        var safeSummary = summary with
        {
            Title = CreateTitle(transcript.Messages),
            LastActivityUtc = _timeProvider.GetUtcNow().ToUniversalTime(),
        };
        var safeTranscript = new AiHistoryTranscript(
            safeSummary,
            transcript.Messages,
            transcript.SshActions,
            transcript.SshPermissionHashes);
        try
        {
            return await _store
                .UpsertAsync(safeTranscript, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (AiHistoryException)
        {
            throw;
        }
        catch (Exception)
        {
            throw StorageFailure();
        }
    }

    /// <inheritdoc />
    public async Task DeleteAsync(
        Guid conversationId,
        CancellationToken cancellationToken = default)
    {
        ValidateConversationId(conversationId);
        try
        {
            await _store
                .DeleteAsync(conversationId, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (AiHistoryException)
        {
            throw;
        }
        catch (Exception)
        {
            throw StorageFailure();
        }
    }

    private void ValidateMessages(
        Guid conversationId,
        IReadOnlyList<AiMessage> messages)
    {
        ArgumentNullException.ThrowIfNull(messages);
        if (messages.Count is 0 or > MaximumMessages)
        {
            throw InvalidRecord();
        }

        var conversationKey = conversationId.ToString("D");
        var totalCharacters = 0;
        foreach (var message in messages)
        {
            if (message is null ||
                !Enum.IsDefined(message.Role) ||
                string.IsNullOrWhiteSpace(message.Content) ||
                message.Content.Length > MaximumMessageCharacters ||
                message.Content.Length > MaximumTranscriptCharacters - totalCharacters)
            {
                throw InvalidRecord();
            }

            totalCharacters += message.Content.Length;
            ValidateSafeText(conversationKey, message.Content);
        }
    }

    private void ValidateSafeText(string conversationId, string text)
    {
        if (text is null || ContainsUnsupportedControl(text))
        {
            throw InvalidRecord();
        }

        var redacted = _redactor.Redact(text);
        var validated = _redactor.Validate(text);
        var stableRedaction = redacted.CanSend
            ? _redactor.Redact(redacted.Text)
            : null;
        if (!redacted.CanSend ||
            !validated.CanSend ||
            stableRedaction is not { CanSend: true } ||
            !string.Equals(redacted.Text, text, StringComparison.Ordinal) ||
            !string.Equals(stableRedaction.Text, text, StringComparison.Ordinal) ||
            !string.Equals(
                _aliases.ApplyAliases(conversationId, text),
                text,
                StringComparison.Ordinal))
        {
            throw InvalidRecord();
        }
    }

    private static void ValidateSshActions(
        int messageCount,
        IReadOnlyList<AiSshActionHistoryRecord> actions)
    {
        ArgumentNullException.ThrowIfNull(actions);
        var ids = new HashSet<Guid>();
        foreach (var action in actions)
        {
            if (action is null ||
                action.Id == Guid.Empty ||
                !ids.Add(action.Id) ||
                action.Tool is null ||
                !Guid.TryParseExact(action.Tool.Target, "N", out var toolTarget) ||
                toolTarget == Guid.Empty ||
                !Enum.IsDefined(action.Tool.Kind) ||
                !Enum.IsDefined(action.Status) ||
                action.MessageSequence < 0 ||
                action.MessageSequence >= messageCount ||
                action.SessionId == Guid.Empty ||
                action.HostId == Guid.Empty ||
                action.PaneId == Guid.Empty ||
                !IsSafeStoredText(action.TargetIdentity, 4096) ||
                !IsSafeStoredText(action.Label, 512) ||
                !IsSafeStoredText(action.Input, 4096) ||
                !IsSafeStoredText(action.Host, 512) ||
                !IsSafeStoredText(action.Account, 512) ||
                !IsSafeStoredText(action.WorkingDirectory, 4096) ||
                action.Name is { Length: > 255 } ||
                !IsSafeStoredText(action.Impact, 4096) ||
                !IsSafeStoredText(action.Summary, 16 * 1024) ||
                action.Output is { } output && !IsSafeStoredText(output, 32 * 1024) ||
                action.Command is { } command &&
                !ShellCommandPolicy.TryValidateCommand(command, out _) ||
                action.Purpose is { } purpose &&
                !ShellCommandPolicy.TryValidatePurpose(purpose, out _) ||
                action.TimeoutSeconds is { } timeout &&
                !ShellCommandPolicy.TryValidateTimeout(timeout, out _))
            {
                throw InvalidRecord();
            }

            var isShellCommand =
                action.Tool.Kind == AiSshActionKind.RunShellCommand;
            var isCreateDirectory =
                action.Tool.Kind == AiSshActionKind.CreateDirectory;
            if (isShellCommand !=
                    (action.Command is not null &&
                     action.Purpose is not null &&
                     action.TimeoutSeconds is not null) ||
                isCreateDirectory != !string.IsNullOrWhiteSpace(action.Name) ||
                !isShellCommand &&
                (action.Command is not null ||
                 action.Purpose is not null ||
                 action.TimeoutSeconds is not null))
            {
                throw InvalidRecord();
            }
        }
    }

    private static void ValidateSshPermissionHashes(
        IReadOnlyList<string> permissionHashes)
    {
        ArgumentNullException.ThrowIfNull(permissionHashes);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var hash in permissionHashes)
        {
            if (hash is null ||
                hash.Length != 64 ||
                hash.Any(static character => !char.IsAsciiHexDigit(character)) ||
                !seen.Add(hash))
            {
                throw InvalidRecord();
            }
        }
    }

    private static bool IsSafeStoredText(string? text, int maximumCharacters)
    {
        return text is { Length: > 0 } &&
               text.Length <= maximumCharacters &&
               !ContainsUnsupportedControl(text);
    }

    private static bool ContainsUnsupportedControl(string text)
    {
        foreach (var character in text)
        {
            if (char.IsControl(character) &&
                character is not ('\r' or '\n' or '\t'))
            {
                return true;
            }
        }

        return false;
    }

    private static string CreateTitle(IReadOnlyList<AiMessage> messages)
    {
        var source = messages
            .FirstOrDefault(static message => message.Role == AiRole.User)
            ?.Content ?? messages[0].Content;
        var builder = new StringBuilder(MaximumTitleCharacters);
        var length = 0;
        var pendingSpace = false;
        foreach (var rune in source.EnumerateRunes())
        {
            if (Rune.IsWhiteSpace(rune))
            {
                pendingSpace = builder.Length > 0;
                continue;
            }

            if (pendingSpace)
            {
                if (length == MaximumTitleCharacters)
                {
                    break;
                }

                builder.Append(' ');
                length++;
                pendingSpace = false;
            }

            if (length == MaximumTitleCharacters)
            {
                break;
            }

            builder.Append(rune.ToString());
            length++;
        }

        return builder.ToString().TrimEnd();
    }

    private static void ValidateAssociation(Guid? id, string name)
    {
        if (id == Guid.Empty)
        {
            throw new AiHistoryException(
                AiHistoryError.InvalidRecord,
                $"The AI history {name} is invalid.");
        }
    }

    private static void ValidateConversationId(Guid conversationId)
    {
        if (conversationId == Guid.Empty)
        {
            throw InvalidRecord();
        }
    }

    private static AiHistoryException InvalidRecord()
    {
        return new AiHistoryException(
            AiHistoryError.InvalidRecord,
            "The AI history record is not safe to store.");
    }

    private static AiHistoryException StorageFailure()
    {
        return new AiHistoryException(
            AiHistoryError.StorageUnavailable,
            "AI history storage is unavailable.");
    }
}
