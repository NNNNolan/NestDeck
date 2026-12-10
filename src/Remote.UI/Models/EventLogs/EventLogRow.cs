using Remote.Core.Events;
using Remote.UI.Resources;

namespace Remote.UI.Models.EventLogs;

public enum EventLogHostState
{
    None,
    Known,
    Unknown,
}

public sealed record EventLogRow(
    EventLogEntry Entry,
    string Timestamp,
    string? ResolvedHostName)
{
    public long Id => Entry.Id;

    public DateTimeOffset OccurredUtc => Entry.OccurredUtc;

    public EventLogHostState HostState => Entry.HostId switch
    {
        null => EventLogHostState.None,
        _ when ResolvedHostName is not null => EventLogHostState.Known,
        _ => EventLogHostState.Unknown,
    };

    public string EventText => EventLogText.Event(Entry, Strings.Culture);

    public string HostName => HostState switch
    {
        EventLogHostState.None => EventLogText.NoHost(Strings.Culture),
        EventLogHostState.Known when ResolvedHostName is not null =>
            ResolvedHostName,
        _ => EventLogText.UnknownHost(Strings.Culture),
    };

    public string ProtocolText => EventLogText.Protocol(Entry.Protocol);

    public string SearchText => EventLogText.BuildSearchText(
        Entry,
        ResolvedHostName ?? string.Empty,
        Entry.HostId is not null,
        ResolvedHostName is not null);
}
