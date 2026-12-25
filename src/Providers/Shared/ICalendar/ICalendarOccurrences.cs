using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Ical.Net;
using Ical.Net.DataTypes;
using Ical.Net.Evaluation;
using TayOs.Services;
using IcalEvent = Ical.Net.CalendarComponents.CalendarEvent;
using VTimeZone = Ical.Net.CalendarComponents.VTimeZone;

namespace TayOs.Provider.ICalendar;

/// <summary>Work limits and time-zone expansions shared by every calendar object expanded for one read.</summary>
internal sealed class ICalendarBudget
{
    internal const int MaxOccurrences = 25_000;
    internal int Occurrences;
    internal double SkippedIntervals;

    /// <summary>Transitions by VTIMEZONE definition, so objects that repeat a zone expand it once.</summary>
    internal Dictionary<(string Definition, DateTime Upper), ICalendarTransition[]> Transitions { get; } = [];
}

internal readonly record struct ICalendarTransition(DateTime At, TimeSpan Before, TimeSpan After);

/// <summary>
/// Expands one parsed VCALENDAR's events into a window. Source files live in src/Providers/Shared and are compiled into each
/// iCalendar provider, since providers can't reference each other.
/// </summary>
internal sealed class ICalendarOccurrences(Ical.Net.Calendar calendar, DateTimeOffset from, DateTimeOffset until,
    ICalendarBudget budget, CancellationToken ct)
{
    private readonly ICalendarTime _time = new(calendar, budget, ct, from.Offset, until);
    internal const int MaxWindowEvents = 1000;

    public CalendarEvent[] Read()
    {
        var events = new List<CalendarEvent>();
        ReadInto(events);
        return Sort(events);
    }

    public static CalendarEvent[] Sort(IEnumerable<CalendarEvent> events) =>
        [.. events.OrderBy(item => item.Start).ThenBy(item => item.Id, StringComparer.Ordinal)];

    public void ReadInto(List<CalendarEvent> events)
    {
        foreach (var series in calendar.Events.GroupBy(item => item.Uid, StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(series.Key))
                throw ICalendarText.Unreadable("event identity");
            var master = Latest(series.Where(item => item.RecurrenceIdentifier is null));
            var overrides = series.Where(item => item.RecurrenceIdentifier is not null)
                .GroupBy(item => Slot(item.RecurrenceIdentifier!.StartTime))
                .ToDictionary(group => group.Key, group => Latest(group)!);
            var ranges = overrides.Where(pair => pair.Value.RecurrenceIdentifier!.Range == RecurrenceRange.ThisAndFuture)
                .OrderBy(pair => pair.Key).Select(pair => pair.Value).ToArray();
            var rangeSlots = ranges.Select(item => Slot(item.RecurrenceIdentifier!.StartTime)).ToArray();

            foreach (var (slot, item) in overrides)
            {
                if (item.IsActive)
                    Add(events, item, item.DtStart ?? throw ICalendarText.Unreadable("event start"), null, slot);
            }
            if (master is not { IsActive: true })
                continue;
            var first = master.DtStart ?? throw ICalendarText.Unreadable("event start");
            var dates = master.RecurrenceDates.GetAllPeriods()
                .Concat(master.RecurrenceDates.GetAllDates().Select(date => new Period(date))).ToArray();
            var recurring = master.RecurrenceRule is not null || dates.Length > 0 || overrides.Count > 0;
            var exclusions = master.ExceptionDates.GetAllDates().ToArray();
            var excludedSlots = exclusions.Where(date => date.HasTime).Select(Slot).ToHashSet();
            var excludedDays = exclusions.Where(date => !date.HasTime).Select(date => date.Date).ToHashSet();
            var addedSlots = new HashSet<long>();

            void AddInstance(CalDateTime start, Period? period)
            {
                _time.CountOccurrence();
                var slot = Slot(start);
                if (!overrides.ContainsKey(slot) && !excludedSlots.Contains(slot) && !excludedDays.Contains(start.Date)
                    && addedSlots.Add(slot))
                {
                    var rangeIndex = ~Array.BinarySearch(rangeSlots, slot) - 1;
                    if (rangeIndex < 0)
                        Add(events, master, start, period, recurring ? slot : null);
                    else if (ranges[rangeIndex] is { IsActive: true, DtStart: { } changed } range)
                        Add(events, range, new CalDateTime(start.Value + Shift(range), changed.TzId, start.HasTime), null, slot);
                }
            }

            // Explicit RDATE periods carry their own duration and win over the same RRULE slot.
            foreach (var date in dates)
                AddInstance(date.StartTime, date);
            AddInstance(first, null);
            if (master.RecurrenceRule is not { } rule)
                continue;

            var lookback = End(master, first, null) - Instant(first);
            var forward = TimeSpan.Zero;
            foreach (var range in ranges.Where(item => item is { IsActive: true, DtStart: not null }))
            {
                var shift = Shift(range);
                var active = range.DtStart!;
                var rangeLookback = shift + (End(range, active, null) - Instant(active));
                if (rangeLookback > lookback)
                    lookback = rangeLookback;
                if (-shift > forward)
                    forward = -shift;
            }
            var lower = from.UtcDateTime.AddDays(-2).Subtract(lookback > TimeSpan.Zero ? lookback : TimeSpan.Zero);
            var upper = until.UtcDateTime.AddDays(2).Add(forward);
            foreach (var date in _time.Expand(rule, first, lower, upper))
                AddInstance(date, null);
        }
    }

    private static IcalEvent? Latest(IEnumerable<IcalEvent> items) =>
        items.OrderBy(item => item.Sequence).ThenBy(item => item.LastModified?.Value).LastOrDefault();

    private static TimeSpan Shift(IcalEvent range) => range.DtStart!.Value - range.RecurrenceIdentifier!.StartTime.Value;

    private void Add(List<CalendarEvent> events, IcalEvent item, CalDateTime start, Period? period, long? slot)
    {
        var begins = Instant(start);
        var ends = End(item, start, period);
        if (ends < begins)
            throw ICalendarText.Unreadable("event duration");
        if (begins >= until || begins < from && ends <= from)
            return;
        if (events.Count >= MaxWindowEvents)
            throw ICalendarText.Unreadable("window limit");
        var identity = slot is { } value ? $"{value.ToString(CultureInfo.InvariantCulture)}:{item.Uid}" : $":{item.Uid}";
        var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
        var floating = start.HasTime && start.IsFloating && _time.FloatingZone is null;
        var duration = FindDuration(item, period);
        events.Add(new(id, item.Uid, string.IsNullOrWhiteSpace(item.Summary) ? "(Untitled event)" : item.Summary,
            begins, ends, start.HasTime ? null : start.Date, start.HasTime ? null : DateOnly.FromDateTime(ends.UtcDateTime),
            string.Equals(item.Transparency, "TRANSPARENT", StringComparison.OrdinalIgnoreCase) ? "free" : "busy", "", false)
        {
            Location = item.Location,
            IsFloating = floating,
            FloatingDurationDays = floating && duration is { } explicitDuration ? ICalendarTime.Days(explicitDuration) : null
        });
    }

    private static Duration? FindDuration(IcalEvent item, Period? period) =>
        period?.EndTime is not null ? null : period?.Duration ?? item.Duration;

    private DateTimeOffset End(IcalEvent item, CalDateTime start, Period? period)
    {
        if (period?.EndTime is { } periodEnd)
            return Instant(periodEnd);
        if (FindDuration(item, period) is { } duration)
        {
            return _time.AddDuration(start, duration);
        }
        if (item.DtEnd is { } end && item.DtStart is { } first)
            return Instant(start) + (Instant(end) - Instant(first));
        return Instant(start.HasTime ? start : start.AddDays(1));
    }

    private long Slot(CalDateTime date) => !date.HasTime || date.IsFloating && _time.FloatingZone is null
        ? date.Value.Ticks : Instant(date).UtcTicks;

    private DateTimeOffset Instant(CalDateTime date) => _time.Instant(date);
}

internal sealed class ICalendarTime(Ical.Net.Calendar calendar, ICalendarBudget budget, CancellationToken ct,
    TimeSpan floatingOffset = default, DateTimeOffset? windowEnd = null)
{
    private static readonly EvaluationOptions Rules = new() { MaxUnmatchedIncrementsLimit = 1000 };
    internal string? FloatingZone { get; } = calendar.Properties["X-WR-TIMEZONE"]?.Value as string;

    internal static int Days(Duration duration) => checked((duration.Weeks ?? 0) * 7 + (duration.Days ?? 0));

    internal DateTimeOffset AddDuration(CalDateTime start, Duration duration) =>
        Instant(start.AddDays(Days(duration))).AddHours(duration.Hours ?? 0)
            .AddMinutes(duration.Minutes ?? 0).AddSeconds(duration.Seconds ?? 0);

    internal DateTimeOffset Instant(CalDateTime date)
    {
        if (!date.HasTime || date.IsUtc)
            return new(date.Value, TimeSpan.Zero);
        var zone = date.TzId ?? FloatingZone;
        if (zone is null)
            return new(DateTime.SpecifyKind(date.Value, DateTimeKind.Unspecified), floatingOffset);
        if (calendar.TimeZones.FirstOrDefault(item => item.TzId == zone) is not { } definition)
            return new(new CalDateTime(date.Value, zone).AsUtc, TimeSpan.Zero);

        // Tasks have no read window, so cache the transitions through the year of the requested instant.
        var upper = windowEnd?.UtcDateTime.AddYears(1)
            ?? (date.Value.Year < 9999 ? new DateTime(date.Value.Year + 1, 1, 1) : DateTime.MaxValue);
        var key = (ZoneKey(definition), upper);
        if (!budget.Transitions.TryGetValue(key, out var transitions))
        {
            transitions = ReadTransitions(definition, upper);
            budget.Transitions.Add(key, transitions);
        }
        var index = Array.BinarySearch(transitions, new ICalendarTransition(date.Value, default, default),
            Comparer<ICalendarTransition>.Create((left, right) => left.At.CompareTo(right.At)));
        if (index < 0)
            index = ~index - 1;
        var offset = index < 0 ? transitions[0].Before : transitions[index].After;
        return new(date.Value.Subtract(offset), TimeSpan.Zero);
    }

    private static string ZoneKey(VTimeZone zone) => string.Join('\n', zone.TimeZoneInfos.Select(observance => string.Join('|',
        observance.Name, observance.Start?.ToString(), observance.OffsetFrom?.ToString(), observance.OffsetTo?.ToString(),
        observance.RecurrenceRule?.ToString(), string.Join(',', observance.RecurrenceDates.GetAllDates())))).Insert(0, zone.TzId + "\n");

    private ICalendarTransition[] ReadTransitions(VTimeZone zone, DateTime upper)
    {
        var transitions = new List<ICalendarTransition>();
        foreach (var observance in zone.TimeZoneInfos)
        {
            if (observance.Start is not { } start || observance.OffsetFrom is not { } before
                || observance.OffsetTo is not { } after)
                throw ICalendarText.Unreadable("timezone");

            void AddTransition(CalDateTime date)
            {
                CountOccurrence();
                // RFC 5545 picks the pre-transition offset in both gaps and ambiguous times.
                var change = after.Offset - before.Offset;
                transitions.Add(new(date.Value + (change > TimeSpan.Zero ? change : TimeSpan.Zero), before.Offset, after.Offset));
            }

            AddTransition(start);
            foreach (var date in observance.RecurrenceDates.GetAllDates())
                AddTransition(date);
            if (observance.RecurrenceRule is { } rule)
            {
                foreach (var date in Expand(rule, start, null, upper, before.Offset))
                    AddTransition(date);
            }
        }
        return transitions.Count == 0 ? throw ICalendarText.Unreadable("timezone")
            : [.. transitions.Distinct().OrderBy(transition => transition.At)];
    }

    internal IEnumerable<CalDateTime> Expand(RecurrenceRule rule, CalDateTime start, DateTime? lower, DateTime upper,
        TimeSpan? observanceOffset = null)
    {
        // Expand in wall time, then apply the calendar's zone, including non-system VTIMEZONEs.
        // UTC UNTIL still compares instants; use a padded library cutoff to stop lazy evaluation.
        var wallStart = new CalDateTime(start.Value, null, start.HasTime);
        var effective = new RecurrenceRule();
        effective.CopyFrom(rule);
        if (rule.Count is null)
        {
            var cutoff = rule.Until is { } limit ? limit.Value.AddDays(limit.IsUtc ? 2 : 0) : upper;
            effective.Until = new CalDateTime(cutoff < upper ? cutoff : upper, null, start.HasTime);
        }
        if (rule.Count is < 1 or > 50_000 || rule.Interval < 1
            || (long)Math.Max(1, rule.ByHour.Count) * Math.Max(1, rule.ByMinute.Count) * Math.Max(1, rule.BySecond.Count) > 10_000)
            throw ICalendarText.Unreadable("recurrence limit");

        // Ical.Net walks skipped intervals synchronously before yielding the first occurrence.
        if (rule.Count is null && lower is { } bound && bound > start.Value)
        {
            var interval = rule.Frequency switch
            {
                FrequencyType.Secondly => TimeSpan.FromSeconds(1),
                FrequencyType.Minutely => TimeSpan.FromMinutes(1),
                FrequencyType.Hourly => TimeSpan.FromHours(1),
                FrequencyType.Daily => TimeSpan.FromDays(1),
                FrequencyType.Weekly => TimeSpan.FromDays(7),
                FrequencyType.Monthly => TimeSpan.FromDays(28),
                FrequencyType.Yearly => TimeSpan.FromDays(365),
                _ => throw ICalendarText.Unreadable("recurrence frequency")
            };
            budget.SkippedIntervals += (bound - start.Value) / interval / rule.Interval;
            if (budget.SkippedIntervals > 100_000)
                throw ICalendarText.Unreadable("recurrence limit");
        }

        var after = lower is { } boundary ? new CalDateTime(boundary, null, start.HasTime) : null;
        foreach (var period in new RecurrencePatternEvaluator(effective).Evaluate(wallStart, after, Rules))
        {
            ct.ThrowIfCancellationRequested();
            if (period.StartTime.Value >= upper)
                yield break;
            var date = new CalDateTime(period.StartTime.Value, start.TzId, start.HasTime);
            if (rule.Until is { IsUtc: true } end && (observanceOffset is { } offset
                    ? date.Value.Subtract(offset) : Instant(date).UtcDateTime) > end.Value)
                yield break;
            yield return date;
        }
    }

    internal void CountOccurrence()
    {
        ct.ThrowIfCancellationRequested();
        if (++budget.Occurrences > ICalendarBudget.MaxOccurrences)
            throw ICalendarText.Unreadable("occurrence limit");
    }

}
