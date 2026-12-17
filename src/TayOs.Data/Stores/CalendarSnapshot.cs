namespace TayOs.Services;

internal sealed record CalendarEvent(string Id, string? MeetingId, string Title,
    DateTimeOffset Start, DateTimeOffset End, DateOnly? AllDayStart, DateOnly? AllDayEnd,
    string Availability, string Response, bool IsCancelled)
{
    public bool BlocksTime => !IsCancelled && AllDayStart is null && End > Start
        && !string.Equals(Availability, "free", StringComparison.OrdinalIgnoreCase)
        && !string.Equals(Response, "declined", StringComparison.OrdinalIgnoreCase);
}

internal sealed record OutlookCalendar(string Id, string Name, CalendarEvent[] Events);
internal sealed record CalendarSnapshot(DateTimeOffset From, DateTimeOffset Until, OutlookCalendar[] Calendars);
