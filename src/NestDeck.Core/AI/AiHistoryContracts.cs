using NestDeck.Core.Hosts;

namespace NestDeck.Core.AI;

/// <summary>
/// Describes one privacy-safe conversation record without message bodies.
/// </summary>
public sealed record AiHistorySummary(
    Guid ConversationId,
    Guid? SessionId,
    Guid? HostId,
    ConnectionProtocol? Protocol,
    string Title,
    DateTimeOffset LastActivityUtc);

/// <summary>
/// Contains a complete privacy-safe conversation transcript.
/// </summary>
public sealed record AiHistoryTranscript
{
    public AiHistoryTranscript(
        AiHistorySummary summary,
        IReadOnlyList<AiMessage> messages,
        IReadOnlyList<AiSshActionHistoryRecord>? sshActions = null,
        IReadOnlyList<string>? sshPermissionHashes = null)
    {
        ArgumentNullException.ThrowIfNull(summary);
        ArgumentNullException.ThrowIfNull(messages);
        Summary = summary;
        Messages = Array.AsReadOnly(messages.ToArray());
        SshActions = Array.AsReadOnly((sshActions ?? []).ToArray());
        SshPermissionHashes = Array.AsReadOnly(sshPermissionHashes?.ToArray() ?? []);
    }

    public AiHistorySummary Summary { get; }

    public IReadOnlyList<AiMessage> Messages { get; }

    public IReadOnlyList<AiSshActionHistoryRecord> SshActions { get; }

    public IReadOnlyList<string> SshPermissionHashes { get; }
}

public enum AiSshActionHistoryStatus
{
    Pending,
    Running,
    Succeeded,
    Failed,
    Rejected,
    Expired,
    TimedOut,
    Unknown,
}

/// <summary>
/// Stores one SSH action proposal without retaining provider credentials.
/// </summary>
public sealed record AiSshActionHistoryRecord(
    Guid Id,
    int MessageSequence,
    AiSshActionTool Tool,
    string TargetIdentity,
    string Label,
    string Input,
    Guid SessionId,
    Guid HostId,
    long Generation,
    Guid PaneId,
    string Host,
    string Account,
    string WorkingDirectory,
    string? Name,
    string? Command,
    int? TimeoutSeconds,
    string? Purpose,
    string Impact,
    DateTimeOffset CreatedAt,
    AiSshActionHistoryStatus Status,
    string Summary,
    string? Output,
    bool CanUseResult);

/// <summary>
/// Reports whether an upsert was stored or rejected by a deletion tombstone.
/// </summary>
public enum AiHistoryWriteStatus
{
    Saved,
    Deleted,
}

/// <summary>
/// Identifies a safe history storage failure.
/// </summary>
public enum AiHistoryError
{
    InvalidRecord,
    StorageUnavailable,
}

/// <summary>
/// Reports an invalid or unavailable history record without exposing provider content.
/// </summary>
public sealed class AiHistoryException : Exception
{
    public AiHistoryException(AiHistoryError error, string message)
        : base(message)
    {
        Error = error;
    }

    public AiHistoryError Error { get; }
}

/// <summary>
/// Persists privacy-safe conversation summaries and messages.
/// </summary>
public interface IAiHistoryStore
{
    /// <summary>
    /// Lists every stored conversation in descending last-activity order.
    /// </summary>
    Task<IReadOnlyList<AiHistorySummary>> ListAsync(
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads one complete conversation transcript.
    /// </summary>
    Task<AiHistoryTranscript?> GetAsync(
        Guid conversationId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Atomically replaces a conversation unless its deletion tombstone exists.
    /// </summary>
    Task<AiHistoryWriteStatus> UpsertAsync(
        AiHistoryTranscript transcript,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Atomically tombstones and deletes a conversation.
    /// </summary>
    Task DeleteAsync(
        Guid conversationId,
        CancellationToken cancellationToken = default);
}
