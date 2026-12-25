using Microsoft.AspNetCore.Components;
using TayOs.Services;

namespace TayOs.Components.Panes.Calendar;

public sealed record CalendarKey(string Account, string Id);
public sealed record CalendarDevice(string TimeZone, bool Narrow);
public sealed record CalendarGroup(string Name, CalendarSnapshot Snapshot, CalendarSource[] Calendars);
public sealed record CalendarSource(CalendarKey Key, ProviderCalendar Calendar, int Color);
public sealed record CalendarSelectionGroup(string Name, CalendarSource[] Calendars);
public sealed record CalendarSelection(CalendarKey Key, bool Included);
public sealed record CalendarEntry(CalendarEvent Event, CalendarSource Source, string AccountName,
    DateTimeOffset Start, DateTimeOffset End, DateOnly FirstDay, DateOnly LastDay, bool AllDay)
{
    public string Key => $"{Source.Key.Account}\0{Source.Key.Id}\0{Event.Id}";

    public string TimeLabel => Event.AllDayStart is not null
        ? FirstDay == LastDay ? $"All day · {FirstDay:MMM d}" : $"All day · {FirstDay:MMM d} – {LastDay:MMM d}"
        : Event.HasUnknownAllDayDates || FirstDay != LastDay
            ? $"{Start:MMM d}, {Start:t} – {End:MMM d}, {End:t}"
            : $"{Start:t} – {End:t}";

    public string AccessibleName => $"{Event.Title}, {TimeLabel}, {Source.Calendar.Name}, {AccountName}";
}

/// <summary>A timed event placed on a day's hour grid, in minutes after midnight, side by side with its overlaps.</summary>
public sealed record CalendarSlot(CalendarEntry Entry, int Start, int End, int Column, int Columns);
public sealed record CalendarDay(DateOnly Date, CalendarEntry[] AllDay, CalendarSlot[] Timed);
public sealed record CalendarDrawerData(CalendarGroup[] Groups, string? Synced, string? Refreshing,
    bool RefreshDisabled, EventCallback Refresh, EventCallback OpenAccounts, IReadOnlyList<PaneAccessGap> MissingAccess,
    CalendarSelectionGroup[] SelectionGroups, EventCallback<CalendarSelection> ToggleCalendar, bool SelectionDisabled,
    string? SelectionError);
public enum CalendarEmptyKind { NoAccounts, NotSynced, NoneSelected }
public sealed record CalendarEmptyData(CalendarEmptyKind Kind, CalendarDrawerData Drawer);

/// <summary>Day and Week show the hour grid; Agenda lists the week's events in full, for grids too dense to read.</summary>
public enum CalendarView { Day, Week, Agenda }

public sealed record CalendarScheduleData(CalendarDrawerData Drawer, CalendarDay[] Days, DateTimeOffset Now,
    TimeZoneInfo Zone, CalendarView View, bool HasCoverage, CalendarEntry? Selected, EventCallback Previous, EventCallback Next,
    EventCallback Today, EventCallback<CalendarView> Show, EventCallback<DateOnly> OpenDay, EventCallback<CalendarEntry> Select)
{
    public bool Week => View != CalendarView.Day;
}

internal static class CalendarDisplay
{
    internal const int MinutesPerDay = 24 * 60;

    /// <summary>The shortest visual height of an event, matching the chip's minimum height of half an hour.</summary>
    internal const int MinimumSlotMinutes = 30;

    internal const int WorkdayStart = 8 * 60;
    internal const int WorkdayEnd = 18 * 60;

    /// <summary>Groups the calendars selected in Accounts. Unselected calendars are left out entirely.</summary>
    internal static CalendarGroup[] Group(CalendarAccount[] accounts) =>
        [.. accounts.Select(account => (account, Included: account.Included))
            .Where(item => item.Included is { Calendars.Length: > 0 })
            .Select(item => new CalendarGroup(item.account.Name, item.Included!, [.. item.Included!.Calendars.Select(calendar =>
                new CalendarSource(new(item.account.Id, calendar.Id), calendar, CalendarColors.Of(item.account.Id, calendar.Id)))]))];

    internal static CalendarSelectionGroup[] SelectionGroups(CalendarAccount[] accounts) =>
        [.. accounts.Where(account => account.Snapshot is not null)
            .Select(account => new CalendarSelectionGroup(account.Name,
                [.. account.Snapshot!.Calendars.Select(calendar =>
                    new CalendarSource(new(account.Id, calendar.Id), calendar, CalendarColors.Of(account.Id, calendar.Id)))]))];

    internal static CalendarDay[] Days(CalendarGroup[] groups, DateOnly start, int count, TimeZoneInfo zone)
    {
        var entries = groups.SelectMany(group => group.Calendars
            .SelectMany(calendar => calendar.Calendar.Events.Where(entry => !entry.IsCancelled)
                .Select(entry => Project(entry, calendar, group.Name, zone))))
            .OrderBy(entry => entry.Start).ThenBy(entry => entry.Event.Title, StringComparer.CurrentCultureIgnoreCase).ToArray();

        return [.. Enumerable.Range(0, count).Select(offset =>
        {
            var date = start.AddDays(offset);
            var onDay = entries.Where(entry => entry.FirstDay <= date && entry.LastDay >= date).ToArray();
            return new CalendarDay(date, [.. onDay.Where(entry => entry.AllDay)], Layout(date, onDay.Where(entry => !entry.AllDay)));
        })];
    }

    /// <summary>
    /// Positions timed events by start and end time. Events that overlap, including through their minimum height,
    /// share a cluster and sit side by side in the first free column.
    /// </summary>
    internal static CalendarSlot[] Layout(DateOnly date, IEnumerable<CalendarEntry> timed)
    {
        var placed = timed.Select(entry =>
            {
                var start = MinutesInto(date, entry.Start);
                return (Entry: entry, Start: start, End: Math.Max(start, MinutesInto(date, entry.End)));
            })
            .OrderBy(item => item.Start).ThenByDescending(item => item.End).ToArray();
        var slots = new CalendarSlot[placed.Length];
        var columns = new List<int>();
        var cluster = 0;
        var clusterEnd = 0;
        for (var i = 0; i < placed.Length; i++)
        {
            var (entry, start, end) = placed[i];
            if (start >= clusterEnd)
            {
                Close(i);
                columns.Clear();
                cluster = i;
            }
            var visualEnd = Math.Max(end, start + MinimumSlotMinutes);
            var column = columns.FindIndex(columnEnd => columnEnd <= start);
            if (column < 0)
            {
                column = columns.Count;
                columns.Add(visualEnd);
            }
            else
            {
                columns[column] = visualEnd;
            }
            clusterEnd = Math.Max(i == cluster ? 0 : clusterEnd, visualEnd);
            slots[i] = new(entry, start, end, column, 0);
        }
        Close(placed.Length);
        return slots;

        void Close(int until)
        {
            for (var j = cluster; j < until; j++) slots[j] = slots[j] with { Columns = columns.Count };
        }
    }

    /// <summary>Where the grid opens: the start of working hours, or the current time when today is shown outside them.</summary>
    internal static int ScrollTarget(CalendarDay[] days, DateTimeOffset now)
    {
        if (!days.Any(day => day.Date == DateOnly.FromDateTime(now.DateTime))) return WorkdayStart;
        var minutes = MinutesInto(DateOnly.FromDateTime(now.DateTime), now);
        return minutes is >= WorkdayStart and < WorkdayEnd ? WorkdayStart : Math.Max(0, minutes - 60);
    }

    internal static int MinutesInto(DateOnly date, DateTimeOffset time) =>
        (int)Math.Clamp((time.DateTime - date.ToDateTime(TimeOnly.MinValue)).TotalMinutes, 0, MinutesPerDay);

    internal static bool HasCoverage(CalendarGroup[] groups, DateOnly start, int count, TimeZoneInfo zone)
    {
        var from = StartOfDay(start, zone);
        var until = StartOfDay(start.AddDays(count), zone);
        return groups.All(group => group.Snapshot.From <= from && group.Snapshot.Until >= until);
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
        entry = entry.ResolveFloating(zone);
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
}
