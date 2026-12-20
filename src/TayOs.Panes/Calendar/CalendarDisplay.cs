using Microsoft.AspNetCore.Components;
using TayOs.Services;

namespace TayOs.Components.Panes.Calendar;

public sealed record CalendarKey(string Account, string Id);
public sealed record CalendarDevice(string TimeZone, bool Narrow);
public sealed record CalendarGroup(string Name, CalendarSnapshot Snapshot, CalendarSource[] Calendars);
public sealed record CalendarSource(CalendarKey Key, ProviderCalendar Calendar, int Color, bool Visible);
public sealed record CalendarEntry(CalendarEvent Event, CalendarSource Source, string AccountName,
    DateTimeOffset Start, DateTimeOffset End, DateOnly FirstDay, DateOnly LastDay, bool AllDay)
{
    public string TimeLabel => Event.AllDayStart is not null
        ? FirstDay == LastDay ? $"All day · {FirstDay:MMM d}" : $"All day · {FirstDay:MMM d} – {LastDay:MMM d}"
        : Event.HasUnknownAllDayDates || FirstDay != LastDay
            ? $"{Start:MMM d}, {Start:t} – {End:MMM d}, {End:t}"
            : $"{Start:t} – {End:t}";

    public string AccessibleName => $"{Event.Title}, {TimeLabel}, {Source.Calendar.Name}, {AccountName}";
}

public sealed record CalendarDay(DateOnly Date, CalendarEntry[] AllDay, CalendarEntry[] Timed);
public sealed record CalendarDrawerData(CalendarGroup[] Groups, string? Synced, string? Refreshing,
    bool RefreshDisabled, bool SelectionDisabled, EventCallback Refresh, EventCallback<CalendarKey> Toggle,
    IReadOnlyList<PaneAccessGap> MissingAccess);
public sealed record CalendarEmptyData(bool HasAccounts, CalendarDrawerData Drawer, EventCallback OpenAccounts);
public sealed record CalendarScheduleData(CalendarDrawerData Drawer, CalendarDay[] Days, DateTimeOffset Now,
    TimeZoneInfo Zone, bool Week, bool HasCoverage, CalendarEntry? Selected, EventCallback Previous, EventCallback Next,
    EventCallback Today, EventCallback ShowDay, EventCallback ShowWeek, EventCallback<DateOnly> OpenDay,
    EventCallback<CalendarEntry> Select);

internal static class CalendarDisplay
{
    internal static CalendarGroup[] Group(CalendarAccount[] accounts, HashSet<CalendarKey> hidden) =>
        [.. accounts.Where(account => account.Snapshot is { Calendars.Length: > 0 }).Select(account =>
            new CalendarGroup(account.Name, account.Snapshot!, [.. account.Snapshot!.Calendars.Select(calendar =>
            {
                var key = new CalendarKey(account.Id, calendar.Id);
                return new CalendarSource(key, calendar, ColorOf(key), !hidden.Contains(key));
            })]))];

    internal static CalendarDay[] Days(CalendarGroup[] groups, DateOnly start, int count, TimeZoneInfo zone)
    {
        var entries = groups.SelectMany(group => group.Calendars.Where(calendar => calendar.Visible)
            .SelectMany(calendar => calendar.Calendar.Events.Where(entry => !entry.IsCancelled)
                .Select(entry => Project(entry, calendar, group.Name, zone))))
            .OrderBy(entry => entry.Start).ThenBy(entry => entry.Event.Title, StringComparer.CurrentCultureIgnoreCase).ToArray();

        return [.. Enumerable.Range(0, count).Select(offset =>
        {
            var date = start.AddDays(offset);
            var onDay = entries.Where(entry => entry.FirstDay <= date && entry.LastDay >= date).ToArray();
            return new CalendarDay(date, [.. onDay.Where(entry => entry.AllDay)], [.. onDay.Where(entry => !entry.AllDay)]);
        })];
    }

    internal static bool HasCoverage(CalendarGroup[] groups, DateOnly start, int count, TimeZoneInfo zone)
    {
        var from = StartOfDay(start, zone);
        var until = StartOfDay(start.AddDays(count), zone);
        return groups.Where(group => group.Calendars.Any(calendar => calendar.Visible))
            .All(group => group.Snapshot.From <= from && group.Snapshot.Until >= until);
    }

    private static DateTime StartOfDay(DateOnly date, TimeZoneInfo zone)
    {
        var midnight = date.ToDateTime(TimeOnly.MinValue);
        // Some zones advance at midnight (and have even skipped a whole date).
        while (zone.IsInvalidTime(midnight)) midnight = midnight.AddMinutes(1);
        return TimeZoneInfo.ConvertTimeToUtc(midnight, zone);
    }

    private static CalendarEntry Project(CalendarEvent entry, CalendarSource source, string accountName, TimeZoneInfo zone)
    {
        var start = TimeZoneInfo.ConvertTime(entry.Start, zone);
        var end = TimeZoneInfo.ConvertTime(entry.End, zone);
        var first = entry.AllDayStart ?? DateOnly.FromDateTime(start.DateTime);
        var last = entry.AllDayEnd is { } exclusive && exclusive > first
            ? exclusive.AddDays(-1)
            : entry.AllDayStart is not null || entry.End <= entry.Start
                ? first
                : DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(entry.End.AddTicks(-1), zone).DateTime);
        return new(entry, source, accountName, start, end, first, last,
            entry.AllDayStart is not null || entry.HasUnknownAllDayDates || first != last);
    }

    private static int ColorOf(CalendarKey key)
    {
        // Unlike string.GetHashCode(), this remains stable across sessions and processes.
        uint hash = 2166136261;
        foreach (var part in new[] { key.Account, key.Id })
        {
            foreach (var character in part)
                hash = unchecked((hash ^ character) * 16777619);
            hash = unchecked(hash * 16777619);
        }
        return (int)(hash % 8);
    }
}
