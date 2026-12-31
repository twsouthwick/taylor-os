using Xunit;

namespace TayOs.Tests.Unit;

[Trait("Category", "Unit")]
public sealed class CronScheduleTests
{
    private const string Pacific = "America/Los_Angeles";

    [Theory]
    [InlineData("* * * *", Pacific)]
    [InlineData("60 * * * *", Pacific)]
    [InlineData("*/0 * * * *", Pacific)]
    [InlineData("0 25 * * *", Pacific)]
    [InlineData("5-1 * * * *", Pacific)]
    [InlineData("0 0 30 2 *", Pacific)]
    [InlineData("0 9 * * *", "Not/AZone")]
    [InlineData("0 9 * * *", "")]
    public async Task InvalidExpressionsZonesAndSchedulesThatNeverOccurPreviewOnlyAnError(string expression, string zone)
    {
        // Arrange
        await using var host = new AgentUnitHost().Build();
        await using var user = await host.OpenUserAsync();

        // Act
        var preview = await user.Agents.Schedules.PreviewAsync(expression, zone, default);

        // Assert
        Assert.Empty(preview.Upcoming);
        Assert.False(string.IsNullOrWhiteSpace(preview.Error));
    }

    [Theory]
    [InlineData("2026-12-25T10:45:00Z", "15,45 9-10/1 * * MON-FRI", "UTC", "Mon 2026-12-28 09:15 (UTC+00:00)", "Mon 2026-12-28 09:45 (UTC+00:00)")]
    [InlineData("2026-12-21T16:55:00Z", "0 0 1 * 7", "UTC", "Sun 2026-12-27 00:00 (UTC+00:00)", "Fri 2027-01-01 00:00 (UTC+00:00)")]
    [InlineData("2026-12-21T16:55:00Z", "0 12 29 feb *", "UTC", "Tue 2028-02-29 12:00 (UTC+00:00)", "Sun 2032-02-29 12:00 (UTC+00:00)")]
    [InlineData("2026-12-21T16:55:00Z", "0 9 * * *", Pacific, "Mon 2026-12-21 09:00 (UTC-08:00)", "Tue 2026-12-22 09:00 (UTC-08:00)")]
    public async Task ListsRangesStepsNamesLeapDaysAndEitherRestrictedDayFieldPreviewTheirNextRuns(string now, string expression,
        string zone, string first, string second)
    {
        // Arrange
        var test = new AgentUnitHost();
        test.Time.SetUtcNow(DateTimeOffset.Parse(now, System.Globalization.CultureInfo.InvariantCulture));
        await using var host = test.Build();
        await using var user = await host.OpenUserAsync();

        // Act
        var preview = await user.Agents.Schedules.PreviewAsync(expression, zone, default);

        // Assert
        Assert.Null(preview.Error);
        Assert.Equal([first, second], preview.Upcoming.Take(2));
    }

    [Fact]
    public async Task ALocalTimeThatDoesNotExistWhenClocksMoveForwardIsSkipped()
    {
        // Arrange
        var test = new AgentUnitHost();
        test.Time.SetUtcNow(new DateTimeOffset(2027, 3, 13, 0, 0, 0, TimeSpan.FromHours(-8)));
        await using var host = test.Build();
        await using var user = await host.OpenUserAsync();

        // Act
        var preview = await user.Agents.Schedules.PreviewAsync("30 2 * * *", Pacific, default);

        // Assert
        Assert.Equal(["Sat 2027-03-13 02:30 (UTC-08:00)", "Mon 2027-03-15 02:30 (UTC-07:00)"], preview.Upcoming.Take(2));
    }

    [Fact]
    public async Task ARepeatedLocalTimeWhenClocksMoveBackIsPreviewedAtItsFirstInstantOnly()
    {
        // Arrange
        var test = new AgentUnitHost();
        test.Time.SetUtcNow(new DateTimeOffset(2027, 11, 7, 0, 0, 0, TimeSpan.FromHours(-7)));
        await using var host = test.Build();
        await using var user = await host.OpenUserAsync();

        // Act
        var preview = await user.Agents.Schedules.PreviewAsync("*/15 1 * * *", Pacific, default);

        // Assert
        Assert.Equal(["Sun 2027-11-07 01:00 (UTC-07:00)", "Sun 2027-11-07 01:15 (UTC-07:00)", "Sun 2027-11-07 01:30 (UTC-07:00)",
            "Sun 2027-11-07 01:45 (UTC-07:00)", "Mon 2027-11-08 01:00 (UTC-08:00)"], preview.Upcoming);
    }

    [Fact]
    public async Task ARepeatedLocalTimeWhenClocksMoveBackDispatchesOnce()
    {
        // Arrange
        var test = new AgentUnitHost();
        test.Time.SetUtcNow(new DateTimeOffset(2027, 11, 7, 0, 0, 0, TimeSpan.FromHours(-7)));
        await using var host = test.Build();
        var (user, jobs) = await test.OpenAsync(host);
        // A cron run's admission checks its schedule slot in the owner transaction, which PostgreSQL tests cover.
        jobs.Admit = false;
        var schedules = user.Agents.Schedules;
        await schedules.SaveAsync(new(null, null, AgentUnitHost.AgentKey, "30 1 * * *", Pacific, new Dictionary<string, string>()), default);
        var draft = Assert.Single((await schedules.LoadAsync(default)).Schedules).Draft;
        await schedules.EnableAsync(draft.Id!.Value, draft.Revision!.Value, true, default);
        var work = host.Services.GetRequiredService<IScheduledWork>();

        // Act
        for (var tick = 0; tick < 24; tick++)
        {
            test.Time.Advance(TimeSpan.FromMinutes(10));
            await work.RunOnceAsync(default);
        }

        // Assert
        // The ticks run from 00:10 PDT through 03:00 PST, crossing 01:30 PDT and the repeated 01:30 PST. Unit admission
        // doesn't mark a slot handled, so a slot is resubmitted under its idempotent ID until the queue admits it.
        var slot = Assert.Single(jobs.Requests.Select(request => request.Id).Distinct());
        var first = new DateTimeOffset(2027, 11, 7, 1, 30, 0, TimeSpan.FromHours(-7));
        Assert.EndsWith($":{first.UtcTicks}", slot, StringComparison.Ordinal);
    }
}
