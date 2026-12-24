using NestDeck.Core.Security;

namespace NestDeck.Core.Hosts;

public sealed record SecretCleanupResult(
    int? PendingCount,
    IReadOnlyList<SecretCleanupFailure> Failures)
{
    public static SecretCleanupResult Complete { get; } = new(0, []);

    public Exception? InternalException { get; init; }

    public bool IsIncomplete => PendingCount is null;

    public bool HasFailures =>
        IsIncomplete ||
        PendingCount is > 0 ||
        Failures.Count > 0;

    public static SecretCleanupResult InspectionFailed(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return new SecretCleanupResult(
            null,
            [new SecretCleanupFailure(SecretStoreError.Unavailable)])
        {
            InternalException = exception
        };
    }
}

public sealed record SecretCleanupFailure(SecretStoreError Error);

public sealed class HostSecretCleanupPendingException : Exception
{
    public HostSecretCleanupPendingException(
        HostProfile? committedHost,
        Guid hostId,
        SecretCleanupResult cleanup)
        : base("The host was committed, but secret cleanup remains pending.")
    {
        if (hostId == Guid.Empty)
        {
            throw new ArgumentException("Host id is required.", nameof(hostId));
        }

        CommittedHost = committedHost;
        HostId = hostId;
        Cleanup = cleanup ?? throw new ArgumentNullException(nameof(cleanup));
    }

    public HostProfile? CommittedHost { get; }

    public Guid HostId { get; }

    public SecretCleanupResult Cleanup { get; }

    public bool CommitSucceeded => true;
}
