namespace NestDeck.Core.Hosts;

public sealed record HostValidationError(string Field, string Code);

public sealed class HostValidationException : Exception
{
    public HostValidationException(IReadOnlyList<HostValidationError> errors)
        : base("Host profile is invalid.")
    {
        Errors = errors;
    }

    public IReadOnlyList<HostValidationError> Errors { get; }
}

public sealed class HostRevisionConflictException : Exception
{
    public HostRevisionConflictException(Guid hostId, long expectedRevision, long currentRevision)
        : base($"Host {hostId} revision conflict. Expected {expectedRevision}, current {currentRevision}.")
    {
        HostId = hostId;
        ExpectedRevision = expectedRevision;
        CurrentRevision = currentRevision;
    }

    public Guid HostId { get; }
    public long ExpectedRevision { get; }
    public long CurrentRevision { get; }
}

public sealed class HostNotFoundException : Exception
{
    public HostNotFoundException(Guid hostId)
        : base($"Host {hostId} was not found.")
    {
        HostId = hostId;
    }

    public Guid HostId { get; }
}

public sealed class HostSecretReservationLostException : Exception
{
    public HostSecretReservationLostException(Guid hostId)
        : base("The login secret reservation was reclaimed before commit.")
    {
        if (hostId == Guid.Empty)
        {
            throw new ArgumentException("Host id is required.", nameof(hostId));
        }

        HostId = hostId;
    }

    public Guid HostId { get; }
}
