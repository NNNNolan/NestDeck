namespace Remote.UI.Models.EventLogs;

public readonly record struct EventLogDateRange(
    DateOnly FirstDay,
    DateOnly LastDayInclusive)
{
    public static EventLogDateRange ForDay(DateOnly day) => new(day, day);
}
