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
internal sealed record AgendaDay(DateOnly Date, CalendarEvent[] Events, CalendarSlot[] FreeTime);
internal sealed record CalendarSlot(DateTimeOffset Start, DateTimeOffset End);
internal sealed record CalendarConflict(CalendarEvent First, CalendarEvent Second);
internal sealed record CalendarAgenda(AgendaDay[] Days, CalendarConflict[] Conflicts, bool HasCoverage)
{
    public static CalendarAgenda Create(IEnumerable<CalendarSnapshot?> snapshots, DateTimeOffset now, TimeZoneInfo zone)
    {
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
        var from = Boundary(today, TimeOnly.MinValue, zone);
        var until = Boundary(today.AddDays(7), TimeOnly.MinValue, zone);
        var supplied = snapshots.ToArray();
        var sources = supplied.OfType<CalendarSnapshot>().Where(s => s.Calendars.Length > 0).ToArray();
        var covered = sources.Length > 0 && !supplied.Contains(null) && sources.All(s => s.From <= from && s.Until >= until);
        var events = sources.SelectMany(s => s.Calendars).SelectMany(c => c.Events)
            .Where(e => !e.IsCancelled && (e.AllDayStart is { } day
                ? day < today.AddDays(7) && e.AllDayEnd > today
                : e.Start < until && e.End > from))
            // Calendar copies share an iCal UID, not necessarily the provider event ID.
            .GroupBy(e => (e.MeetingId, e.Start, e.End, e.AllDayStart, e.AllDayEnd,
                Unidentified: e.MeetingId is null ? e : null))
            .Select(g => g.OrderByDescending(e => e.BlocksTime).First())
            .OrderBy(e => e.Start).ThenBy(e => e.End).ToArray();
        var busy = events.Where(e => e.BlocksTime).ToArray();
        var conflicts = new List<CalendarConflict>();
        for (var i = 0; i < busy.Length; i++)
        {
            for (var j = i + 1; j < busy.Length && busy[j].Start < busy[i].End; j++)
            {
                conflicts.Add(new(busy[i], busy[j]));
            }
        }

        var days = Enumerable.Range(0, 7).Select(offset =>
        {
            var date = today.AddDays(offset);
            var start = Boundary(date, TimeOnly.MinValue, zone);
            var end = Boundary(date.AddDays(1), TimeOnly.MinValue, zone);
            var dayEvents = events.Where(e => e.AllDayStart is { } day
                ? day <= date && e.AllDayEnd > date
                : e.Start < end && e.End > start).ToArray();
            return new AgendaDay(date, dayEvents, covered ? FreeTime(date, zone, now, busy) : []);
        }).ToArray();
        return new(days, conflicts.ToArray(), covered);
    }

    private static CalendarSlot[] FreeTime(DateOnly date, TimeZoneInfo zone, DateTimeOffset now, CalendarEvent[] busy)
    {
        if (date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
        {
            return [];
        }
        var cursor = Boundary(date, new TimeOnly(9, 0), zone);
        cursor = now > cursor ? now : cursor;
        var end = Boundary(date, new TimeOnly(17, 0), zone);
        var slots = new List<CalendarSlot>();
        foreach (var e in busy)
        {
            if (e.End <= cursor) continue;
            if (e.Start >= end) break;
            if (e.Start > cursor) slots.Add(new(cursor, e.Start));
            cursor = e.End;
        }
        if (cursor < end) slots.Add(new(cursor, end));
        return slots.ToArray();
    }

    internal static TimeZoneInfo? FindZone(string id) =>
        TimeZoneInfo.TryFindSystemTimeZoneById(id, out var zone) ? zone : null;

    private static DateTimeOffset Boundary(DateOnly date, TimeOnly time, TimeZoneInfo zone)
    {
        var local = date.ToDateTime(time);
        // Some zones change offsets at midnight; use the first valid instant at a boundary.
        while (zone.IsInvalidTime(local)) local = local.AddMinutes(1);
        var offset = zone.IsAmbiguousTime(local) ? zone.GetAmbiguousTimeOffsets(local).Max() : zone.GetUtcOffset(local);
        return new DateTimeOffset(local, offset).ToUniversalTime();
    }
}
