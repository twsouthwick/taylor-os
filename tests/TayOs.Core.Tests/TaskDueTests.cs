using TayOs.Tasks;
using Xunit;

namespace TayOs.Core.Tests;

[Trait("Category", "Unit")]
public sealed class TaskDueTests
{
    [Theory]
    [InlineData(false, 8, 1)]
    [InlineData(true, 7, 31)]
    public void OnlyTimedDueDatesShiftIntoTheOwnersZone(bool timed, int month, int day)
    {
        // Arrange
        var zone = TimeZoneInfo.CreateCustomTimeZone("UTC-8", TimeSpan.FromHours(-8), "UTC-8", "UTC-8");
        TaskDue due = timed ? new TimedDue(new(2026, 8, 1, 2, 0, 0, TimeSpan.Zero)) : new DateDue(new(2026, 8, 1));

        // Act
        var date = due.InTimeZone(zone);

        // Assert
        Assert.Equal(new DateOnly(2026, month, day), date);
    }

    [Fact]
    public void ADefaultDueDateCannotBeConvertedToTheOwnersZone()
    {
        // Arrange

        // Act & Assert
        Assert.Throws<InvalidOperationException>(() => default(TaskDue).InTimeZone(TimeZoneInfo.Utc));
    }
}
