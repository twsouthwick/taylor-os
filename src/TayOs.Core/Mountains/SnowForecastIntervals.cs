namespace TayOs.Mountains;

/// <summary>An accumulation in centimetres over a half-open forecast interval. Null denotes missing data.</summary>
public readonly record struct SnowfallInterval(DateTimeOffset Start, DateTimeOffset End, double? Centimetres);

/// <summary>Summarizes provider accumulation intervals using the resort's local calendar.</summary>
public static class SnowForecastIntervals
{
    public static SnowForecast Summarize(IEnumerable<SnowfallInterval> intervals, TimeZoneInfo zone,
        DateTimeOffset now, DateTimeOffset asOf, DateTimeOffset validUntil, double? snowLevel)
    {
        var sorted = intervals.OrderBy(interval => interval.Start).ToArray();
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).Date);
        var days = new SnowForecastDay[5];
        for (var index = 0; index < days.Length; index++)
        {
            var date = today.AddDays(index);
            days[index] = new(date, Total(index == 0 ? now : Midnight(date), Midnight(date.AddDays(1))));
        }

        return new(asOf, now, validUntil, Total(now, now.AddHours(24)), Total(now, now.AddHours(72)), days, snowLevel);

        DateTimeOffset Midnight(DateOnly date)
        {
            var local = date.ToDateTime(TimeOnly.MinValue);
            while (zone.IsInvalidTime(local))
                local = local.AddMinutes(1);
            return new(local, zone.GetUtcOffset(local));
        }

        double? Total(DateTimeOffset start, DateTimeOffset end)
        {
            if (start >= end || end > validUntil)
                return null;

            var covered = start;
            var sum = 0d;
            foreach (var interval in sorted)
            {
                if (interval.End <= start)
                    continue;
                if (interval.Start >= end)
                    break;
                var overlapStart = interval.Start > start ? interval.Start : start;
                if (overlapStart != covered || interval.End <= interval.Start
                    || interval.Centimetres is not { } amount || !double.IsFinite(amount) || amount < 0)
                    return null;
                var overlapEnd = interval.End < end ? interval.End : end;
                // Accumulation is only known for the whole interval; prorate at window and day boundaries.
                sum += amount * ((overlapEnd - overlapStart) / (interval.End - interval.Start));
                covered = overlapEnd;
            }
            return covered == end && double.IsFinite(sum) ? sum : null;
        }
    }
}
