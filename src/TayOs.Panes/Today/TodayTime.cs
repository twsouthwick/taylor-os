using TayOs.Services;

namespace TayOs.Components.Panes.Today;

/// <summary>Formats instants in the device's time zone, or in UTC until it's known.</summary>
public sealed record TodayTime(TimeZoneInfo? Zone)
{
    public string Format(DateTimeOffset instant, string format) =>
        Zone is null ? $"{instant.UtcDateTime.ToString(format)} UTC" : TimeZoneInfo.ConvertTime(instant, Zone).ToString(format);

    public static string Age(TimeSpan age) => age.TotalMinutes < 1 ? "just now"
        : age.TotalDays >= 1 ? $"{(int)age.TotalDays} d ago"
        : age.TotalHours >= 1 ? $"{(int)age.TotalHours} h ago"
        : $"{(int)age.TotalMinutes} min ago";

    public static string Duration(TimeSpan duration) => duration.TotalDays >= 1 ? $"{(int)duration.TotalDays} d"
        : duration.TotalHours >= 1 ? $"{(int)duration.TotalHours} h{(duration.Minutes > 0 ? $" {duration.Minutes} min" : "")}"
        : $"{Math.Max(1, (int)Math.Ceiling(duration.TotalMinutes))} min";

    /// <summary>The event's time on <paramref name="date"/>, with dates for the ends that fall on other days.</summary>
    public string EventTime(CalendarEvent entry, DateOnly date)
    {
        if (entry.AllDayStart is not null || entry.HasUnknownAllDayDates) return "All day";
        var zone = Zone ?? TimeZoneInfo.Utc;
        var start = TimeZoneInfo.ConvertTime(entry.Start, zone);
        var end = TimeZoneInfo.ConvertTime(entry.End, zone);
        return $"{(DateOnly.FromDateTime(start.DateTime) == date ? start.ToString("t") : start.ToString("g"))}–"
            + (DateOnly.FromDateTime(end.DateTime) == date ? end.ToString("t") : end.ToString("g"));
    }
}