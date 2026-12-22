namespace TayOs.Models;

/// <summary>An owner's daily Today Paper curation settings, as saved.</summary>
public sealed record TodayPaperScheduleSettings(bool Enabled, TimeOnly LocalTime, string TimeZoneId, DateTimeOffset? NextDueUtc,
    DateOnly? LastEditionDate);

/// <summary>What a due scheduler tick does: curate <see cref="EditionDate"/>, if any, and look again at <see cref="NextDueUtc"/>.</summary>
public sealed record TodayPaperScheduleTick(DateOnly? EditionDate, DateTimeOffset NextDueUtc);

/// <summary>
/// Local-time rules for the daily Today Paper. A time skipped by a daylight saving change runs at the first valid time
/// after it, and a repeated time runs at its first occurrence.
/// </summary>
public static class TodayPaperDailySchedule
{
    private const string RequestPrefix = "today-paper-daily:";

    /// <summary>The scheduled run's request ID for a local edition date; it is the run's per-owner idempotency key.</summary>
    public static string RequestId(DateOnly editionDate) => $"{RequestPrefix}{editionDate:yyyy-MM-dd}";

    /// <summary>Reads the local edition date from a scheduled run's request ID; false for any other request.</summary>
    public static bool TryParseRequest(string requestId, out DateOnly editionDate)
    {
        editionDate = default;
        return requestId.StartsWith(RequestPrefix, StringComparison.Ordinal)
            && DateOnly.TryParseExact(requestId[RequestPrefix.Length..], "yyyy-MM-dd", out editionDate);
    }

    public static DateOnly LocalDate(DateTimeOffset instant, TimeZoneInfo zone) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(instant, zone).DateTime);

    /// <summary>The instant <paramref name="time"/> occurs on the local <paramref name="date"/>.</summary>
    public static DateTimeOffset RunTimeUtc(DateOnly date, TimeOnly time, TimeZoneInfo zone)
    {
        var local = date.ToDateTime(time, DateTimeKind.Unspecified);
        while (zone.IsInvalidTime(local))
            local = local.AddMinutes(1);
        var offset = zone.IsAmbiguousTime(local) ? zone.GetAmbiguousTimeOffsets(local).Max() : zone.GetUtcOffset(local);
        return new DateTimeOffset(local, offset).ToUniversalTime();
    }

    /// <summary>The first daily run strictly after <paramref name="after"/>.</summary>
    public static DateTimeOffset NextRunUtc(DateTimeOffset after, TimeOnly time, TimeZoneInfo zone)
    {
        var date = LocalDate(after, zone);
        for (var day = 0; ; day++)
        {
            var run = RunTimeUtc(date.AddDays(day), time, zone);
            if (run > after)
                return run;
        }
    }

    /// <summary>
    /// Decides a tick at <paramref name="now"/>. Only today's local edition is ever curated: missed days aren't backfilled,
    /// and a day already queued or curated (<paramref name="lastEditionDate"/>) isn't curated again.
    /// </summary>
    public static TodayPaperScheduleTick Tick(DateTimeOffset now, TimeOnly time, TimeZoneInfo zone, DateOnly? lastEditionDate)
    {
        var today = LocalDate(now, zone);
        var todaysRun = RunTimeUtc(today, time, zone);
        if (now < todaysRun)
            return new(null, todaysRun);
        return new(lastEditionDate == today ? null : today, NextRunUtc(todaysRun, time, zone));
    }
}
