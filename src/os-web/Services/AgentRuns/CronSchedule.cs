using System.Globalization;

namespace TayOs.Services.AgentRuns;

/// <summary>
/// A standard five-field cron expression (minute, hour, day of month, month, day of week) evaluated in an explicit time
/// zone. Local times that don't exist (a clock skipped forward) are skipped. A repeated local time (a clock set back)
/// occurs once, at its first instant. As in Vixie cron, when both day fields are restricted a day matches either.
/// </summary>
internal sealed class CronSchedule
{
    internal const int MaxExpressionLength = 120;
    private const int SearchDays = 366 * 5;
    private static readonly string[] MonthNames = ["JAN", "FEB", "MAR", "APR", "MAY", "JUN", "JUL", "AUG", "SEP", "OCT", "NOV", "DEC"];
    private static readonly string[] DayNames = ["SUN", "MON", "TUE", "WED", "THU", "FRI", "SAT"];

    private readonly int[] _minutes;
    private readonly int[] _hours;
    private readonly bool[] _days;
    private readonly bool[] _months;
    private readonly bool[] _weekdays;
    private readonly bool _dayRestricted;
    private readonly bool _weekdayRestricted;

    private CronSchedule(TimeZoneInfo zone, int[] minutes, int[] hours, bool[] days, bool[] months, bool[] weekdays,
        bool dayRestricted, bool weekdayRestricted)
    {
        TimeZone = zone;
        _minutes = minutes;
        _hours = hours;
        _days = days;
        _months = months;
        _weekdays = weekdays;
        _dayRestricted = dayRestricted;
        _weekdayRestricted = weekdayRestricted;
    }

    public TimeZoneInfo TimeZone { get; }

    public static CronSchedule Parse(string expression, string timeZoneId) =>
        TryParse(expression, timeZoneId, out var schedule, out var error) ? schedule! : throw new FormatException(error);

    public static bool TryParse(string? expression, string? timeZoneId, out CronSchedule? schedule, out string? error)
    {
        schedule = null;
        if (string.IsNullOrWhiteSpace(timeZoneId) || timeZoneId.Length > 64
            || !TimeZoneInfo.TryFindSystemTimeZoneById(timeZoneId.Trim(), out var zone))
        {
            error = "Enter a known time zone, such as America/Los_Angeles or UTC.";
            return false;
        }
        if (string.IsNullOrWhiteSpace(expression) || expression.Length > MaxExpressionLength
            || expression.Any(c => c != '\t' && char.IsControl(c)))
        {
            error = "Enter a cron expression with five fields: minute, hour, day of month, month and day of week.";
            return false;
        }
        var fields = expression.Split((char[])[' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length != 5)
        {
            error = "Enter a cron expression with five fields: minute, hour, day of month, month and day of week.";
            return false;
        }
        var minutes = new bool[60];
        var hours = new bool[24];
        var days = new bool[32];
        var months = new bool[13];
        var weekdays = new bool[8];
        if (!TryField(fields[0], 0, 59, null, minutes, "minute", out error)
            || !TryField(fields[1], 0, 23, null, hours, "hour", out error)
            || !TryField(fields[2], 1, 31, null, days, "day of month", out error)
            || !TryField(fields[3], 1, 12, MonthNames, months, "month", out error)
            || !TryField(fields[4], 0, 7, DayNames, weekdays, "day of week", out error))
        {
            return false;
        }
        weekdays[0] |= weekdays[7];
        schedule = new(zone, Indexes(minutes), Indexes(hours), days, months, weekdays[..7],
            !fields[2].StartsWith('*'), !fields[4].StartsWith('*'));
        // The search window spans more than four years, so it includes a leap day.
        if (schedule.Next(new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero)) is null)
        {
            schedule = null;
            error = "This schedule never occurs. Check the day of month and month.";
            return false;
        }
        error = null;
        return true;
    }

    /// <summary>The first occurrence strictly after <paramref name="after"/>, with its local offset, or null if none is near.</summary>
    public DateTimeOffset? Next(DateTimeOffset after)
    {
        var start = TimeZoneInfo.ConvertTime(after, TimeZone).DateTime.Date;
        for (var day = 0; day <= SearchDays; day++)
        {
            var date = start.AddDays(day);
            if (!Matches(date))
            {
                continue;
            }
            foreach (var hour in _hours)
            {
                foreach (var minute in _minutes)
                {
                    if (Occurrence(date.AddHours(hour).AddMinutes(minute)) is { } occurrence && occurrence > after)
                    {
                        return occurrence;
                    }
                }
            }
        }
        return null;
    }

    /// <summary>The latest occurrence at or before <paramref name="atOrBefore"/>, with its local offset, or null if none is near.</summary>
    public DateTimeOffset? Previous(DateTimeOffset atOrBefore)
    {
        var start = TimeZoneInfo.ConvertTime(atOrBefore, TimeZone).DateTime.Date;
        for (var day = 0; day <= SearchDays; day++)
        {
            var date = start.AddDays(-day);
            if (!Matches(date))
            {
                continue;
            }
            for (var h = _hours.Length - 1; h >= 0; h--)
            {
                for (var m = _minutes.Length - 1; m >= 0; m--)
                {
                    if (Occurrence(date.AddHours(_hours[h]).AddMinutes(_minutes[m])) is { } occurrence && occurrence <= atOrBefore)
                    {
                        return occurrence;
                    }
                }
            }
        }
        return null;
    }

    public IReadOnlyList<DateTimeOffset> Upcoming(DateTimeOffset after, int count)
    {
        var items = new List<DateTimeOffset>(count);
        var cursor = after;
        while (items.Count < count && Next(cursor) is { } next)
        {
            items.Add(next);
            cursor = next;
        }
        return items;
    }

    public DateTimeOffset ToLocal(DateTimeOffset instant) => TimeZoneInfo.ConvertTime(instant, TimeZone);

    public static string Format(DateTimeOffset local)
    {
        var offset = local.Offset;
        var sign = offset < TimeSpan.Zero ? "-" : "+";
        return local.ToString("ddd yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)
            + $" (UTC{sign}{offset.Duration():hh\\:mm})";
    }

    private bool Matches(DateTime date)
    {
        if (!_months[date.Month])
        {
            return false;
        }
        var day = _days[date.Day];
        var weekday = _weekdays[(int)date.DayOfWeek];
        return _dayRestricted && _weekdayRestricted ? day || weekday : day && weekday;
    }

    private DateTimeOffset? Occurrence(DateTime local)
    {
        if (TimeZone.IsInvalidTime(local))
        {
            return null;
        }
        // The first instant of a repeated local time has the larger offset.
        var offset = TimeZone.IsAmbiguousTime(local) ? TimeZone.GetAmbiguousTimeOffsets(local).Max() : TimeZone.GetUtcOffset(local);
        return new DateTimeOffset(local, offset);
    }

    private static bool TryField(string field, int min, int max, string[]? names, bool[] values, string label, out string? error)
    {
        error = $"The {label} field '{(field.Length > 20 ? field[..20] : field)}' isn't valid. Use numbers from {min} to {max}"
            + (names is null ? ", *, ranges (a-b), lists (a,b) or steps (*/n)." : ", names, *, ranges, lists or steps.");
        foreach (var item in field.Split(','))
        {
            var range = item;
            var step = 1;
            var slash = item.IndexOf('/');
            if (slash >= 0)
            {
                if (!int.TryParse(item.AsSpan(slash + 1), NumberStyles.None, CultureInfo.InvariantCulture, out step)
                    || step < 1 || step > max)
                {
                    return false;
                }
                range = item[..slash];
            }
            int low, high;
            if (range == "*")
            {
                (low, high) = (min, max);
            }
            else
            {
                var dash = range.IndexOf('-');
                if (dash < 0)
                {
                    if (!TryValue(range, min, max, names, out low))
                    {
                        return false;
                    }
                    high = slash >= 0 ? max : low;
                }
                else if (!TryValue(range[..dash], min, max, names, out low) || !TryValue(range[(dash + 1)..], min, max, names, out high)
                    || high < low)
                {
                    return false;
                }
            }
            for (var value = low; value <= high; value += step)
            {
                values[value] = true;
            }
        }
        error = null;
        return true;
    }

    private static bool TryValue(string text, int min, int max, string[]? names, out int value)
    {
        if (names is not null && Array.FindIndex(names, name => string.Equals(name, text, StringComparison.OrdinalIgnoreCase)) is >= 0 and var index)
        {
            value = index + (min == 1 ? 1 : 0);
            return true;
        }
        return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value) && value >= min && value <= max;
    }

    private static int[] Indexes(bool[] values) => [.. Enumerable.Range(0, values.Length).Where(index => values[index])];
}
