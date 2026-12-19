using System.Globalization;
using System.Text.RegularExpressions;

namespace TayOs.Application;

/// <summary>
/// Resolves the dates a quoted phrase states, relative to the day its message was sent (UTC), so a generated due date
/// can be checked against the words it cites. Only explicit forms are understood: ISO and numeric dates, month names
/// with a day, weekday names, today, tonight, tomorrow, and the end of the day, week or month. Bare numbers and anything
/// else resolve to no date. Where a phrase has more than one reading (a numeric day and month, a weekday named on that
/// weekday, "next Friday"), every reading is returned.
/// </summary>
internal static class StatedDates
{
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private const string MonthNames =
        "january|february|march|april|may|june|july|august|september|sept|october|november|december|jan|feb|mar|apr|jun|jul|aug|sep|oct|nov|dec";

    private static readonly Regex Iso = new(@"\b(\d{4})-(\d{1,2})-(\d{1,2})\b", Options);
    private static readonly Regex Numeric = new(@"(?<![\d/.-])(\d{1,2})/(\d{1,2})(?:/(\d{4}|\d{2}))?(?![\d/])", Options);
    private static readonly Regex MonthDay = new($@"\b({MonthNames})\.?\s+(\d{{1,2}})(?:st|nd|rd|th)?\b(?:,?\s+(\d{{4}})\b)?", Options);
    private static readonly Regex DayMonth = new($@"\b(\d{{1,2}})(?:st|nd|rd|th)?\s+(?:of\s+)?({MonthNames})\b\.?(?:,?\s+(\d{{4}})\b)?", Options);
    // Short forms that are also common words (mon, wed, sat, sun) aren't read as weekdays.
    private static readonly Regex Weekday = new(
        @"\b(next\s+)?(monday|tuesday|wednesday|thursday|friday|saturday|sunday|tues|tue|thurs|thur|thu|fri)\b", Options);
    private static readonly Regex Today = new(@"\b(today|tonight|eod|end\s+of\s+(the\s+)?day)\b", Options);
    private static readonly Regex Tomorrow = new(@"\btomorrow\b", Options);
    private static readonly Regex EndOfWeek = new(@"\b(eow|end\s+of\s+(the\s+)?week)\b", Options);
    private static readonly Regex EndOfMonth = new(@"\b(eom|end\s+of\s+(the\s+)?month)\b", Options);

    public static IReadOnlySet<DateOnly> Resolve(string phrase, DateOnly sentOn)
    {
        var dates = new HashSet<DateOnly>();
        foreach (Match match in Iso.Matches(phrase))
        {
            Add(dates, Number(match.Groups[1]), Number(match.Groups[2]), Number(match.Groups[3]));
        }

        foreach (Match match in Numeric.Matches(phrase))
        {
            var (first, second) = (Number(match.Groups[1]), Number(match.Groups[2]));
            var year = match.Groups[3].Success ? Year(match.Groups[3].Value) : (int?)null;
            AddNearest(dates, sentOn, first, second, year);
            AddNearest(dates, sentOn, second, first, year);
        }

        foreach (Match match in MonthDay.Matches(phrase))
        {
            AddNearest(dates, sentOn, Month(match.Groups[1].Value), Number(match.Groups[2]),
                match.Groups[3].Success ? Number(match.Groups[3]) : null);
        }

        foreach (Match match in DayMonth.Matches(phrase))
        {
            AddNearest(dates, sentOn, Month(match.Groups[2].Value), Number(match.Groups[1]),
                match.Groups[3].Success ? Number(match.Groups[3]) : null);
        }

        foreach (Match match in Weekday.Matches(phrase))
        {
            var next = OnOrAfter(sentOn, Day(match.Groups[2].Value));
            dates.Add(next);
            // Named on that weekday, or as "next", it may mean the following week.
            if (next == sentOn || match.Groups[1].Success)
            {
                dates.Add(next.AddDays(7));
            }
        }

        if (Today.IsMatch(phrase))
        {
            dates.Add(sentOn);
        }

        if (Tomorrow.IsMatch(phrase))
        {
            dates.Add(sentOn.AddDays(1));
        }

        if (EndOfWeek.IsMatch(phrase))
        {
            dates.Add(OnOrAfter(sentOn, DayOfWeek.Friday));
            dates.Add(OnOrAfter(sentOn, DayOfWeek.Sunday));
        }

        if (EndOfMonth.IsMatch(phrase))
        {
            dates.Add(new DateOnly(sentOn.Year, sentOn.Month, DateTime.DaysInMonth(sentOn.Year, sentOn.Month)));
        }

        return dates;
    }

    /// <summary>A date without a year is read as its occurrence nearest the day the message was sent.</summary>
    private static void AddNearest(HashSet<DateOnly> dates, DateOnly sentOn, int month, int day, int? year)
    {
        if (year is { } stated)
        {
            Add(dates, stated, month, day);
            return;
        }

        DateOnly? nearest = null;
        foreach (var candidate in new[] { sentOn.Year - 1, sentOn.Year, sentOn.Year + 1 })
        {
            if (TryCreate(candidate, month, day) is { } date
                && (nearest is null || Math.Abs(date.DayNumber - sentOn.DayNumber) < Math.Abs(nearest.Value.DayNumber - sentOn.DayNumber)))
            {
                nearest = date;
            }
        }

        if (nearest is { } found)
        {
            dates.Add(found);
        }
    }

    private static void Add(HashSet<DateOnly> dates, int year, int month, int day)
    {
        if (TryCreate(year, month, day) is { } date)
        {
            dates.Add(date);
        }
    }

    private static DateOnly? TryCreate(int year, int month, int day) =>
        year is >= 1 and <= 9999 && month is >= 1 and <= 12 && day >= 1 && day <= DateTime.DaysInMonth(year, month)
            ? new DateOnly(year, month, day) : null;

    private static DateOnly OnOrAfter(DateOnly from, DayOfWeek day) => from.AddDays(((int)day - (int)from.DayOfWeek + 7) % 7);

    private static int Number(Group group) => int.Parse(group.Value, CultureInfo.InvariantCulture);

    private static int Year(string value) => value.Length == 2 ? 2000 + int.Parse(value, CultureInfo.InvariantCulture)
        : int.Parse(value, CultureInfo.InvariantCulture);

    private static int Month(string name) => name[..3].ToLowerInvariant() switch
    {
        "jan" => 1, "feb" => 2, "mar" => 3, "apr" => 4, "may" => 5, "jun" => 6,
        "jul" => 7, "aug" => 8, "sep" => 9, "oct" => 10, "nov" => 11, _ => 12
    };

    private static DayOfWeek Day(string name) => name[..3].ToLowerInvariant() switch
    {
        "mon" => DayOfWeek.Monday, "tue" => DayOfWeek.Tuesday, "wed" => DayOfWeek.Wednesday, "thu" => DayOfWeek.Thursday,
        "fri" => DayOfWeek.Friday, "sat" => DayOfWeek.Saturday, _ => DayOfWeek.Sunday
    };
}
