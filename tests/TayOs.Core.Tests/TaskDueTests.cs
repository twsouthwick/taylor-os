using TayOs.Tasks;
using Xunit;

namespace TayOs.Core.Tests;

[Trait("Category", "Unit")]
public sealed class TaskDueTests
{
    [Fact]
    public void OnlyTimedDueDatesShiftIntoTheOwnersZone()
    {
        var zone = TimeZoneInfo.CreateCustomTimeZone("UTC-8", TimeSpan.FromHours(-8), "UTC-8", "UTC-8");
        TaskDue dateDue = new DateDue(new(2026, 8, 1));
        TaskDue timedDue = new TimedDue(new(2026, 8, 1, 2, 0, 0, TimeSpan.Zero));

        Assert.Equal(new DateOnly(2026, 8, 1), dateDue.InTimeZone(zone));
        Assert.Equal(new DateOnly(2026, 7, 31), timedDue.InTimeZone(zone));
        Assert.Throws<InvalidOperationException>(() => default(TaskDue).InTimeZone(zone));
    }
}
