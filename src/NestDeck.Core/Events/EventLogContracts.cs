namespace NestDeck.Core.Events;

/// <summary>
/// Identifies the transport shown for an event.
/// </summary>
public enum EventProtocol
{
    Ssh = 1,
    Rdp = 2,
    Sftp = 3,
    Telnet = 4,
    Serial = 5,
    Vnc = 6,
    Local = 7,
}

/// <summary>
/// Identifies a closed event category.
/// </summary>
public enum EventCategory
{
    Connection = 1,
    HostTrust = 2,
    Authentication = 3,
    Sftp = 4,
    SftpTransfer = 5,
    AiOperation = 6,
}

/// <summary>
/// Identifies the final stage of an event.
/// </summary>
public enum EventStage
{
    Succeeded = 1,
    Failed = 2,
    Cancelled = 3,
    Denied = 4,
    Unknown = 5,
}

/// <summary>
/// Identifies a safe, closed failure reason.
/// </summary>
public enum EventFailureReason
{
    Network = 1,
    Timeout = 2,
    Authentication = 3,
    HostKeyRejected = 4,
    HostKeyUnavailable = 5,
    PrivateKey = 6,
    Protocol = 7,
    Configuration = 8,
    Disconnected = 9,
    Unknown = 10,
}

/// <summary>
/// Identifies an event query or storage error.
/// </summary>
public enum EventLogError
{
    InvalidQuery = 1,
    StorageUnavailable = 2,
    AlreadyRecorded = 3,
}

/// <summary>
/// Reports whether an event was persisted.
/// </summary>
public enum EventLogWriteResult
{
    Recorded = 1,
    Unavailable = 2,
    AlreadyRecorded = 3,
}

/// <summary>
/// Defines the supported event-log retention bounds.
/// </summary>
public static class EventLogRetention
{
    public const int DefaultDays = 7;
    public const int MinimumDays = 1;
    public const int MaximumDays = 3650;

    public static bool IsValid(int days) =>
        days is >= MinimumDays and <= MaximumDays;
}

/// <summary>
/// Contains only privacy-safe fields supplied by application services.
/// </summary>
public sealed record EventLogDraft
{
    /// <summary>
    /// Gets an optional observation time. A null value uses the service clock.
    /// </summary>
    public DateTimeOffset? OccurredUtc { get; init; }

    public EventProtocol Protocol { get; init; }
    public EventCategory Category { get; init; }
    public EventStage Stage { get; init; }
    public EventFailureReason? FailureReason { get; init; }
    public Guid? HostId { get; init; }
    public Guid? SessionId { get; init; }
    public Guid? TaskId { get; init; }
}

/// <summary>
/// Represents a privacy-safe persisted event.
/// </summary>
public sealed record EventLogEntry
{
    public long Id { get; init; }
    public DateTimeOffset OccurredUtc { get; init; }
    public EventProtocol Protocol { get; init; }
    public EventCategory Category { get; init; }
    public EventStage Stage { get; init; }
    public EventFailureReason? FailureReason { get; init; }
    public Guid? HostId { get; init; }
    public Guid? SessionId { get; init; }
    public Guid? TaskId { get; init; }
}

/// <summary>
/// Defines a UTC half-open event query and optional exact filters.
/// </summary>
public sealed record EventLogQuery
{
    /// <summary>
    /// Gets the inclusive UTC lower bound.
    /// </summary>
    public DateTimeOffset FromUtc { get; init; }

    /// <summary>
    /// Gets the exclusive UTC upper bound.
    /// </summary>
    public DateTimeOffset ToUtcExclusive { get; init; }

    /// <summary>
    /// Gets exact local host IDs. A null value means no host filter; an empty set matches no events.
    /// </summary>
    public IReadOnlyCollection<Guid>? HostIds { get; init; }

    /// <summary>
    /// Gets exact protocol filters.
    /// </summary>
    public IReadOnlyCollection<EventProtocol>? Protocols { get; init; }

    /// <summary>
    /// Gets exact category filters.
    /// </summary>
    public IReadOnlyCollection<EventCategory>? Categories { get; init; }

    /// <summary>
    /// Gets exact stage filters.
    /// </summary>
    public IReadOnlyCollection<EventStage>? Stages { get; init; }

    /// <summary>
    /// Creates an event query from inclusive local calendar days.
    /// </summary>
    /// <param name="firstDay">The first local calendar day.</param>
    /// <param name="lastDayInclusive">The last local calendar day.</param>
    /// <param name="timeZone">The local time zone used for boundary conversion.</param>
    /// <returns>A query whose bounds are UTC and half-open.</returns>
    public static EventLogQuery ForLocalDates(
        DateOnly firstDay,
        DateOnly lastDayInclusive,
        TimeZoneInfo timeZone)
    {
        ArgumentNullException.ThrowIfNull(timeZone);
        if (lastDayInclusive < firstDay)
        {
            throw new ArgumentException(
                "The last local day cannot precede the first local day.",
                nameof(lastDayInclusive));
        }

        var fromLocal = firstDay.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
        var toLocal = lastDayInclusive
            .AddDays(1)
            .ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
        return new EventLogQuery
        {
            FromUtc = new DateTimeOffset(
                TimeZoneInfo.ConvertTimeToUtc(fromLocal, timeZone),
                TimeSpan.Zero),
            ToUtcExclusive = new DateTimeOffset(
                TimeZoneInfo.ConvertTimeToUtc(toLocal, timeZone),
                TimeSpan.Zero),
        };
    }
}

/// <summary>
/// Raised when persisting an ordinary event is unavailable.
/// </summary>
public sealed class EventLogWriteFailedEventArgs : EventArgs
{
    public EventLogWriteFailedEventArgs(DateTimeOffset occurredUtc, EventLogError error)
    {
        OccurredUtc = occurredUtc.ToUniversalTime();
        Error = error;
    }

    public DateTimeOffset OccurredUtc { get; }
    public EventLogError Error { get; }
}

/// <summary>
/// Reports a safe event query failure.
/// </summary>
public sealed class EventLogException : Exception
{
    public EventLogException(
        EventLogError error,
        string message,
        Exception? innerException = null)
        : base(message, innerException)
    {
        Error = error;
    }

    public EventLogError Error { get; }
}

/// <summary>
/// Persists and queries privacy-safe events.
/// </summary>
public interface IEventLogStore
{
    /// <summary>
    /// Adds an event stamped with the supplied UTC time.
    /// </summary>
    Task<EventLogEntry> AddAsync(
        EventLogDraft draft,
        DateTimeOffset occurredUtc,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Queries events in stable descending order.
    /// </summary>
    Task<IReadOnlyList<EventLogEntry>> QueryAsync(
        EventLogQuery query,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Removes events strictly older than the supplied UTC cutoff.
    /// </summary>
    Task<int> DeleteBeforeAsync(
        DateTimeOffset cutoffUtc,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Provides safe event recording and querying to the application.
/// </summary>
public interface IEventLogService
{
    /// <summary>
    /// Raised after an ordinary event could not be persisted.
    /// </summary>
    event EventHandler<EventLogWriteFailedEventArgs>? WriteFailed;

    /// <summary>
    /// Queries events in stable descending order.
    /// </summary>
    Task<IReadOnlyList<EventLogEntry>> QueryAsync(
        EventLogQuery query,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Attempts to persist an environment event without changing the caller's protocol outcome.
    /// </summary>
    ValueTask<EventLogWriteResult> RecordAsync(
        EventLogDraft draft,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Removes events older than the configured number of retention days.
    /// </summary>
    Task<int> PurgeExpiredAsync(
        int retentionDays,
        CancellationToken cancellationToken = default);
}
