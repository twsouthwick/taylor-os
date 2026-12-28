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
}
