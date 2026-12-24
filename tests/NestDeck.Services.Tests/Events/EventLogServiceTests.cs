using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.Core.Events;
using NestDeck.Services.Events;

namespace NestDeck.Services.Tests.Events;

[TestClass]
public sealed class EventLogServiceTests
{
    [TestMethod]
    public async Task RecordAsync_StampsUtcAndPersistsOnlySafeFields()
    {
        var occurred = new DateTimeOffset(2026, 4, 5, 6, 7, 8, TimeSpan.FromHours(8));
        var store = new StubEventLogStore
        {
            Add = (draft, time, _) =>
            {
                Assert.AreEqual(occurred.ToUniversalTime(), time);
                Assert.AreEqual(EventProtocol.Ssh, draft.Protocol);
                Assert.AreEqual(EventCategory.Authentication, draft.Category);
                Assert.AreEqual(EventStage.Failed, draft.Stage);
                Assert.AreEqual(EventFailureReason.Authentication, draft.FailureReason);
                return Task.FromResult(new EventLogEntry
                {
                    Id = 7,
                    OccurredUtc = time,
                    Protocol = draft.Protocol,
                    Category = draft.Category,
                    Stage = draft.Stage,
                    FailureReason = draft.FailureReason,
                });
            },
        };
        var service = new EventLogService(store, new FixedTimeProvider(occurred));

        var result = await service.RecordAsync(new EventLogDraft
        {
            Protocol = EventProtocol.Ssh,
            Category = EventCategory.Authentication,
            Stage = EventStage.Failed,
            FailureReason = EventFailureReason.Authentication,
        });

        Assert.AreEqual(EventLogWriteResult.Recorded, result);
        Assert.AreEqual(1, store.AddCount);
    }

    [TestMethod]
    public async Task RecordAsync_StorageFailureIsUnavailableAndRaisesOnlySafeSignal()
    {
        var occurred = new DateTimeOffset(2026, 5, 6, 7, 8, 9, TimeSpan.Zero);
        var store = new StubEventLogStore
        {
            Add = (_, _, _) => throw new EventLogException(
                EventLogError.StorageUnavailable,
                "The database contained password and a secret."),
        };
        var service = new EventLogService(store, new FixedTimeProvider(occurred));
        EventLogWriteFailedEventArgs? received = null;
        service.WriteFailed += (_, args) => received = args;

        var result = await service.RecordAsync(new EventLogDraft
        {
            Protocol = EventProtocol.Ssh,
            Category = EventCategory.Connection,
            Stage = EventStage.Failed,
            FailureReason = EventFailureReason.Network,
        });

        Assert.AreEqual(EventLogWriteResult.Unavailable, result);
        Assert.IsNotNull(received);
        Assert.AreEqual(occurred, received.OccurredUtc);
        Assert.AreEqual(EventLogError.StorageUnavailable, received.Error);
        Assert.IsFalse(received.ToString().Contains("secret", StringComparison.OrdinalIgnoreCase));
    }

    [TestMethod]
    public async Task RecordAsync_SubscriberFailureDoesNotReplaceStorageFailure()
    {
        var store = new StubEventLogStore
        {
            Add = (_, _, _) => throw new EventLogException(
                EventLogError.StorageUnavailable,
                "Storage is unavailable."),
        };
        var service = new EventLogService(store);
        service.WriteFailed += (_, _) => throw new InvalidOperationException(
            "The UI handler contained a secret.");

        var result = await service.RecordAsync(new EventLogDraft
        {
            Protocol = EventProtocol.Ssh,
            Category = EventCategory.Connection,
            Stage = EventStage.Failed,
            FailureReason = EventFailureReason.Network,
        });

        Assert.AreEqual(EventLogWriteResult.Unavailable, result);
    }

    [TestMethod]
    public async Task QueryAsync_EmptyRangeFailsAsInvalidQuery()
    {
        var service = new EventLogService(new StubEventLogStore());
        var boundary = DateTimeOffset.UtcNow;

        var exception = await Assert.ThrowsExactlyAsync<EventLogException>(
            () => service.QueryAsync(new EventLogQuery
            {
                FromUtc = boundary,
                ToUtcExclusive = boundary,
            }));

        Assert.AreEqual(EventLogError.InvalidQuery, exception.Error);
    }

    [TestMethod]
    public async Task QueryAsync_StorageFailureIsReportedAsStorageUnavailable()
    {
        var store = new StubEventLogStore
        {
            Query = (_, _) => throw new EventLogException(
                EventLogError.StorageUnavailable,
                "The raw database failure is not UI text."),
        };
        var service = new EventLogService(store);

        var exception = await Assert.ThrowsExactlyAsync<EventLogException>(
            () => service.QueryAsync(new EventLogQuery
            {
                FromUtc = DateTimeOffset.UtcNow.AddMinutes(-1),
                ToUtcExclusive = DateTimeOffset.UtcNow.AddMinutes(1),
            }));

        Assert.AreEqual(EventLogError.StorageUnavailable, exception.Error);
        Assert.IsFalse(exception.Message.Contains("raw database", StringComparison.OrdinalIgnoreCase));
    }

    [TestMethod]
    public async Task PurgeExpiredAsync_DeletesOnlyEventsBeforeRetentionCutoff()
    {
        var now = new DateTimeOffset(2026, 6, 10, 12, 0, 0, TimeSpan.Zero);
        var store = new StubEventLogStore
        {
            DeleteBefore = (cutoff, _) =>
            {
                Assert.AreEqual(now.AddDays(-7), cutoff);
                return Task.FromResult(3);
            },
        };
        var service = new EventLogService(store, new FixedTimeProvider(now));

        var deleted = await service.PurgeExpiredAsync(7);

        Assert.AreEqual(3, deleted);
        Assert.AreEqual(1, store.DeleteCount);
    }

    [DataTestMethod]
    [DataRow(0)]
    [DataRow(3651)]
    public async Task PurgeExpiredAsync_RejectsOutOfRangeRetention(int retentionDays)
    {
        var store = new StubEventLogStore();
        var service = new EventLogService(store);

        await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(
            () => service.PurgeExpiredAsync(retentionDays));

        Assert.AreEqual(0, store.DeleteCount);
    }

    [TestMethod]
    public async Task PurgeExpiredAsync_StorageFailureIsReportedAsStorageUnavailable()
    {
        var store = new StubEventLogStore
        {
            DeleteBefore = (_, _) => throw new EventLogException(
                EventLogError.StorageUnavailable,
                "The raw database failure is not UI text."),
        };
        var service = new EventLogService(store);

        var exception = await Assert.ThrowsExactlyAsync<EventLogException>(
            () => service.PurgeExpiredAsync(7));

        Assert.AreEqual(EventLogError.StorageUnavailable, exception.Error);
        Assert.IsFalse(exception.Message.Contains("raw database", StringComparison.OrdinalIgnoreCase));
    }

    [TestMethod]
    public void ForLocalDates_ConvertsInclusiveLocalDaysToUtcHalfOpenRange()
    {
        var timeZone = TimeZoneInfo.CreateCustomTimeZone(
            "UTC+08",
            TimeSpan.FromHours(8),
            "UTC+08",
            "UTC+08");
        var query = EventLogQuery.ForLocalDates(
            new DateOnly(2026, 6, 7),
            new DateOnly(2026, 6, 7),
            timeZone);

        Assert.AreEqual(
            new DateTimeOffset(2026, 6, 6, 16, 0, 0, TimeSpan.Zero),
            query.FromUtc);
        Assert.AreEqual(
            new DateTimeOffset(2026, 6, 7, 16, 0, 0, TimeSpan.Zero),
            query.ToUtcExclusive);
    }

    private sealed class StubEventLogStore : IEventLogStore
    {
        public Func<EventLogDraft, DateTimeOffset, CancellationToken, Task<EventLogEntry>> Add
        {
            get;
            set;
        } = static (_, _, _) => throw new InvalidOperationException("No add was configured.");

        public Func<EventLogQuery, CancellationToken, Task<IReadOnlyList<EventLogEntry>>> Query
        {
            get;
            set;
        } = static (_, _) => Task.FromResult<IReadOnlyList<EventLogEntry>>([]);

        public Func<DateTimeOffset, CancellationToken, Task<int>> DeleteBefore
        {
            get;
            set;
        } = static (_, _) => Task.FromResult(0);

        public int AddCount { get; private set; }
        public int DeleteCount { get; private set; }

        public Task<EventLogEntry> AddAsync(
            EventLogDraft draft,
            DateTimeOffset occurredUtc,
            CancellationToken cancellationToken = default)
        {
            AddCount++;
            return Add(draft, occurredUtc, cancellationToken);
        }

        public Task<IReadOnlyList<EventLogEntry>> QueryAsync(
            EventLogQuery query,
            CancellationToken cancellationToken = default)
        {
            return Query(query, cancellationToken);
        }

        public Task<int> DeleteBeforeAsync(
            DateTimeOffset cutoffUtc,
            CancellationToken cancellationToken = default)
        {
            DeleteCount++;
            return DeleteBefore(cutoffUtc, cancellationToken);
        }
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }
}
