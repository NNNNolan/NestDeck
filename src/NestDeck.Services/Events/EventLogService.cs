using System.Diagnostics;
using NestDeck.Core.Events;

namespace NestDeck.Services.Events;

/// <summary>
/// Validates event records and keeps ordinary recording failures out of protocol outcomes.
/// </summary>
public sealed class EventLogService : IEventLogService
{
    private readonly IEventLogStore _store;
    private readonly TimeProvider _timeProvider;

    /// <summary>
    /// Initializes an event log service.
    /// </summary>
    /// <param name="store">The privacy-safe event store.</param>
    /// <param name="timeProvider">The clock used to stamp events.</param>
    public EventLogService(IEventLogStore store, TimeProvider? timeProvider = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <inheritdoc />
    public event EventHandler<EventLogWriteFailedEventArgs>? WriteFailed;

    /// <inheritdoc />
    public async Task<IReadOnlyList<EventLogEntry>> QueryAsync(
        EventLogQuery query,
        CancellationToken cancellationToken = default)
    {
        ValidateQuery(query);
        try
        {
            return await _store
                .QueryAsync(query, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (EventLogException exception)
        {
            throw new EventLogException(
                exception.Error,
                "The event log could not be queried.",
                exception);
        }
    }

    /// <inheritdoc />
    public async ValueTask<EventLogWriteResult> RecordAsync(
        EventLogDraft draft,
        CancellationToken cancellationToken = default)
    {
        ValidateDraft(draft);
        var occurredUtc =
            (draft.OccurredUtc ?? _timeProvider.GetUtcNow()).ToUniversalTime();
        try
        {
            _ = await _store
                .AddAsync(draft, occurredUtc, cancellationToken)
                .ConfigureAwait(false);
            return EventLogWriteResult.Recorded;
        }
        catch (EventLogException exception) when (exception.Error == EventLogError.StorageUnavailable)
        {
            RaiseWriteFailed(occurredUtc, exception.Error);
            return EventLogWriteResult.Unavailable;
        }
        catch (EventLogException exception) when (exception.Error == EventLogError.AlreadyRecorded)
        {
            return EventLogWriteResult.AlreadyRecorded;
        }
    }

    /// <inheritdoc />
    public async Task<int> PurgeExpiredAsync(
        int retentionDays,
        CancellationToken cancellationToken = default)
    {
        if (!EventLogRetention.IsValid(retentionDays))
        {
            throw new ArgumentOutOfRangeException(
                nameof(retentionDays),
                retentionDays,
                $"Event log retention must be between {EventLogRetention.MinimumDays} and {EventLogRetention.MaximumDays} days.");
        }

        var cutoffUtc = _timeProvider
            .GetUtcNow()
            .ToUniversalTime()
            .AddDays(-retentionDays);
        try
        {
            return await _store
                .DeleteBeforeAsync(cutoffUtc, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (EventLogException exception)
        {
            throw new EventLogException(
                exception.Error,
                "The expired event log records could not be removed.",
                exception);
        }
    }

    private static void ValidateQuery(EventLogQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.FromUtc >= query.ToUtcExclusive)
        {
            throw new EventLogException(
                EventLogError.InvalidQuery,
                "The event query requires a non-empty UTC half-open interval.");
        }

        ValidateIds(query.HostIds, nameof(query.HostIds));
        ValidateEnums(query.Protocols, nameof(query.Protocols));
        ValidateEnums(query.Categories, nameof(query.Categories));
        ValidateEnums(query.Stages, nameof(query.Stages));
    }

    private static void ValidateDraft(EventLogDraft draft)
    {
        ArgumentNullException.ThrowIfNull(draft);
        ValidateEnum(draft.Protocol, nameof(draft.Protocol));
        ValidateEnum(draft.Category, nameof(draft.Category));
        ValidateEnum(draft.Stage, nameof(draft.Stage));
        if (draft.FailureReason is { } failureReason)
        {
            ValidateEnum(failureReason, nameof(draft.FailureReason));
        }

        if (draft.Stage == EventStage.Succeeded && draft.FailureReason is not null)
        {
            throw new ArgumentException(
                "A succeeded event cannot include a failure reason.",
                nameof(draft));
        }

        ValidateOptionalId(draft.HostId, nameof(draft.HostId));
        ValidateOptionalId(draft.SessionId, nameof(draft.SessionId));
        ValidateOptionalId(draft.TaskId, nameof(draft.TaskId));
    }

    private static void ValidateIds(
        IReadOnlyCollection<Guid>? values,
        string parameterName)
    {
        if (values is null)
        {
            return;
        }

        if (values.Any(value => value == Guid.Empty))
        {
            throw new EventLogException(
                EventLogError.InvalidQuery,
                $"The event query contains an empty id in '{parameterName}'.");
        }
    }

    private static void ValidateEnums<T>(
        IReadOnlyCollection<T>? values,
        string parameterName)
        where T : struct, Enum
    {
        if (values is null)
        {
            return;
        }

        if (values.Any(value => !Enum.IsDefined(value)))
        {
            throw new EventLogException(
                EventLogError.InvalidQuery,
                $"The event query contains an unsupported value in '{parameterName}'.");
        }
    }

    private static void ValidateEnum<T>(T value, string parameterName)
        where T : struct, Enum
    {
        if (!Enum.IsDefined(value))
        {
            throw new ArgumentOutOfRangeException(
                parameterName,
                value,
                "The event value is not supported.");
        }
    }

    private static void ValidateOptionalId(Guid? value, string parameterName)
    {
        if (value == Guid.Empty)
        {
            throw new ArgumentException("Local event ids cannot be empty.", parameterName);
        }
    }

    private void RaiseWriteFailed(DateTimeOffset occurredUtc, EventLogError error)
    {
        var handlers = WriteFailed?.GetInvocationList();
        if (handlers is null)
        {
            return;
        }

        var args = new EventLogWriteFailedEventArgs(occurredUtc, error);
        foreach (var handler in handlers)
        {
            try
            {
                ((EventHandler<EventLogWriteFailedEventArgs>)handler)(this, args);
            }
            catch (Exception)
            {
                Trace.TraceError("EventLog.WriteFailedHandlerFailure");
            }
        }
    }
}
