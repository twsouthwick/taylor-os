using TayOs.Services;

namespace TayOs.Components.Panes.Today;

internal static class TodaySchedule
{
    internal static bool IsAllDay(CalendarEvent entry) => entry.AllDayStart is not null || entry.HasUnknownAllDayDates;

    // An overlap group is one connected block of busy intervals. Events that touch but don't overlap stay separate.
    internal static IEnumerable<CalendarEvent[]> BusyGroups(IEnumerable<CalendarEvent> events)
    {
        var group = new List<CalendarEvent>();
        DateTimeOffset end = default;
        foreach (var entry in events.Where(e => e.BlocksTime).OrderBy(e => e.Start).ThenBy(e => e.End))
        {
            if (group.Count > 0 && entry.Start >= end)
            {
                yield return group.ToArray();
                group.Clear();
            }
            if (group.Count == 0 || entry.End > end) end = entry.End;
            group.Add(entry);
        }
        if (group.Count > 0) yield return group.ToArray();
    }

    internal static (int Busy, bool Conflict) Load(AgendaDay day)
    {
        var groups = BusyGroups(day.Events).ToArray();
        var minutes = groups.Sum(group => (Clamp(group.Max(entry => entry.End), day.Bounds) - Clamp(group[0].Start, day.Bounds)).TotalMinutes);
        return ((int)Math.Round(100 * minutes / (day.Bounds.End - day.Bounds.Start).TotalMinutes), groups.Any(group => group.Length > 1));
    }

    private static DateTimeOffset Clamp(DateTimeOffset time, CalendarSlot bounds) =>
        time < bounds.Start ? bounds.Start : time > bounds.End ? bounds.End : time;
}
