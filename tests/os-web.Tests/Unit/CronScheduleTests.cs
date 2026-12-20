using TayOs.Services.AgentRuns;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class CronScheduleTests
{
    private const string Pacific = "America/Los_Angeles";

    [Theory]
    [InlineData("* * * *", Pacific)]
    [InlineData("60 * * * *", Pacific)]
    [InlineData("*/0 * * * *", Pacific)]
    [InlineData("5-1 * * * *", Pacific)]
    [InlineData("0 0 30 2 *", Pacific)]
    [InlineData("0 9 * * *", "Not/AZone")]
    [InlineData("0 9 * * *", "")]
    public void RejectsInvalidExpressionsZonesAndSchedulesThatNeverOccur(string expression, string zone)
    {
        Assert.False(CronSchedule.TryParse(expression, zone, out var schedule, out var error));
        Assert.Null(schedule);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void SupportsListsRangesStepsNamesAndEitherRestrictedDayField()
    {
        var weekdays = CronSchedule.Parse("15,45 9-10/1 * * MON-FRI", "UTC");
        var friday = new DateTimeOffset(2026, 12, 18, 10, 45, 0, TimeSpan.Zero);
        Assert.Equal(new DateTimeOffset(2026, 12, 21, 9, 15, 0, TimeSpan.Zero), weekdays.Next(friday));
        Assert.Equal(friday, weekdays.Previous(friday));
        Assert.Equal(new DateTimeOffset(2026, 12, 18, 10, 15, 0, TimeSpan.Zero), weekdays.Previous(friday.AddTicks(-1)));

        // Day 1 of the month or any Sunday, as in Vixie cron; 7 is also Sunday.
        var either = CronSchedule.Parse("0 0 1 * 7", "UTC");
        Assert.Equal(new DateTimeOffset(2026, 12, 20, 0, 0, 0, TimeSpan.Zero),
            either.Next(new DateTimeOffset(2026, 12, 14, 0, 0, 0, TimeSpan.Zero)));
        Assert.Equal(new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero),
            either.Next(new DateTimeOffset(2026, 12, 27, 0, 0, 0, TimeSpan.Zero)));

        var leapDay = CronSchedule.Parse("0 12 29 feb *", "UTC");
        Assert.Equal(new DateTimeOffset(2028, 2, 29, 12, 0, 0, TimeSpan.Zero),
            leapDay.Next(new DateTimeOffset(2026, 3, 1, 0, 0, 0, TimeSpan.Zero)));
    }

    [Fact]
    public void SkipsLocalTimesThatDoNotExistWhenClocksMoveForward()
    {
        var schedule = CronSchedule.Parse("30 2 * * *", Pacific);
        var times = schedule.Upcoming(new DateTimeOffset(2026, 3, 7, 0, 0, 0, TimeSpan.FromHours(-8)), 2);

        Assert.Equal([new DateTimeOffset(2026, 3, 7, 2, 30, 0, TimeSpan.FromHours(-8)),
            new DateTimeOffset(2026, 3, 9, 2, 30, 0, TimeSpan.FromHours(-7))], times);
        Assert.Equal("Mon 2026-03-09 02:30 (UTC-07:00)", CronSchedule.Format(times[1]));
        Assert.Equal(times[0], schedule.Previous(times[1].AddTicks(-1)));
    }

    [Fact]
    public void RunsARepeatedLocalTimeOnceAtItsFirstInstantWhenClocksMoveBack()
    {
        var schedule = CronSchedule.Parse("30 1 * * *", Pacific);
        var first = new DateTimeOffset(2026, 11, 1, 1, 30, 0, TimeSpan.FromHours(-7));
        var repeated = new DateTimeOffset(2026, 11, 1, 1, 30, 0, TimeSpan.FromHours(-8));

        Assert.Equal(first, schedule.Next(first.AddMinutes(-1)));
        Assert.Equal(new DateTimeOffset(2026, 11, 2, 1, 30, 0, TimeSpan.FromHours(-8)), schedule.Next(first));
        Assert.Equal(first, schedule.Previous(repeated));
        Assert.Equal(first, schedule.Previous(repeated.AddMinutes(20)));

        var everyQuarter = CronSchedule.Parse("*/15 1 * * *", Pacific);
        var night = everyQuarter.Upcoming(new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.FromHours(-7)), 5);
        Assert.Equal(4, night.Count(time => time.Day == 1));
        Assert.All(night.Where(time => time.Day == 1), time => Assert.Equal(TimeSpan.FromHours(-7), time.Offset));
    }
}
