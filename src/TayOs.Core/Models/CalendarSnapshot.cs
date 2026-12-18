namespace TayOs.Services;

public sealed record CalendarEvent(string Id, string? MeetingId, string Title,
    DateTimeOffset Start, DateTimeOffset End, DateOnly? AllDayStart, DateOnly? AllDayEnd,
    string Availability, string Response, bool IsCancelled)
{
    public bool BlocksTime => !IsCancelled && AllDayStart is null && End > Start
        && !string.Equals(Availability, "free", StringComparison.OrdinalIgnoreCase)
        && !string.Equals(Response, "declined", StringComparison.OrdinalIgnoreCase);
}

public sealed record OutlookCalendar(string Id, string Name, CalendarEvent[] Events);
public sealed record CalendarSnapshot(DateTimeOffset From, DateTimeOffset Until, OutlookCalendar[] Calendars);

public sealed record CalendarAccount(string Id, string Name, CalendarSnapshot? Snapshot,
    HashSet<string> Excluded, DateTimeOffset? SyncedAt)
{
    /// <summary>The cached agenda is older than the refresh interval, so a background refresh should be queued.</summary>
    public bool RefreshDue { get; init; }

    public CalendarSnapshot? Included => Snapshot is null ? null : Snapshot with
    {
        Calendars = Snapshot.Calendars.Where(c => !Excluded.Contains(c.Id)).ToArray()
    };
}
