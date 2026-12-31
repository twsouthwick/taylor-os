using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using TayOs.Testing.Fakes;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class TodayPaperScheduleTickTests
{
    private static readonly TimeZoneInfo Pacific = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");
    private static readonly TimeOnly Six = new(6, 0);
    // 06:30 PST on Saturday 2026-03-07; daylight saving starts the next day.
    private static readonly DateTimeOffset Saturday = new(2026, 3, 7, 14, 30, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset SaturdayAtSix = new(2026, 3, 7, 14, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset SundayAtSix = new(2026, 3, 8, 13, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task ATickQueuesTodaysEditionForEachDueOwnerAndAdvancesOnlyTheirSchedules()
    {
        // Arrange
        var test = new Harness(Saturday);
        var (due, later, paused) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        test.Schedules.Set(due, new(true, Six, Pacific.Id, SaturdayAtSix, new(2026, 3, 6)));
        var laterSchedule = new TodayPaperScheduleSettings(true, new(7, 0), Pacific.Id, SaturdayAtSix.AddHours(1), null);
        test.Schedules.Set(later, laterSchedule);
        var pausedSchedule = new TodayPaperScheduleSettings(false, Six, Pacific.Id, SaturdayAtSix, null);
        test.Schedules.Set(paused, pausedSchedule);
        var queues = new[] { due, later, paused }.ToDictionary(owner => owner, test.Scopes.Add);
        await using var host = test.CreateHost();

        // Act
        await host.Services.GetRequiredService<IScheduledWork>().RunOnceAsync(default);

        // Assert
        var request = Assert.Single(queues[due].Jobs).Request;
        Assert.Equal((TodayPaperDailySchedule.RequestId(new(2026, 3, 7)), TodayPaperJobKinds.CurateTodayPaper, Pacific.Id),
            (request.Id, request.Kind, request.Detail));
        Assert.Equal(new TodayPaperScheduleSettings(true, Six, Pacific.Id, SundayAtSix, new(2026, 3, 7)), test.Schedules.Read(due));
        Assert.Empty(queues[later].Jobs);
        Assert.Empty(queues[paused].Jobs);
        Assert.Equal((laterSchedule, pausedSchedule), (test.Schedules.Read(later), test.Schedules.Read(paused)));
    }

    [Fact]
    public async Task ASecondTickFromANewSchedulerDoesNotQueueTheEditionAgain()
    {
        // Arrange
        var test = new Harness(Saturday);
        var owner = Guid.NewGuid();
        test.Schedules.Set(owner, new(true, Six, Pacific.Id, SaturdayAtSix, null));
        var queue = test.Scopes.Add(owner);
        await using (var first = test.CreateHost())
            await first.Services.GetRequiredService<IScheduledWork>().RunOnceAsync(default);
        test.Time.Advance(TimeSpan.FromHours(1));
        await using var restarted = test.CreateHost();

        // Act
        await restarted.Services.GetRequiredService<IScheduledWork>().RunOnceAsync(default);

        // Assert
        Assert.Single(queue.Jobs);
    }

    [Fact]
    public async Task AfterDowntimeATickCuratesOnlyTodaysEdition()
    {
        // Arrange
        // 13:00 PDT on Thursday 2026-03-12, four days after the last run was due.
        var test = new Harness(new(2026, 3, 12, 20, 0, 0, TimeSpan.Zero));
        var owner = Guid.NewGuid();
        test.Schedules.Set(owner, new(true, Six, Pacific.Id, SundayAtSix, new(2026, 3, 7)));
        var queue = test.Scopes.Add(owner);
        await using var host = test.CreateHost();

        // Act
        await host.Services.GetRequiredService<IScheduledWork>().RunOnceAsync(default);

        // Assert
        Assert.Equal(TodayPaperDailySchedule.RequestId(new(2026, 3, 12)), Assert.Single(queue.Jobs).Request.Id);
        Assert.Equal(new TodayPaperScheduleSettings(true, Six, Pacific.Id, new(2026, 3, 13, 13, 0, 0, TimeSpan.Zero),
            new(2026, 3, 12)), test.Schedules.Read(owner));
    }

    [Fact]
    public async Task AnOwnerThatCannotBeOpenedKeepsItsScheduleAndOtherOwnersAreStillQueued()
    {
        // Arrange
        var test = new Harness(Saturday);
        var (removed, present) = (Guid.NewGuid(), Guid.NewGuid());
        var schedule = new TodayPaperScheduleSettings(true, Six, Pacific.Id, SaturdayAtSix, null);
        test.Schedules.Set(removed, schedule);
        test.Schedules.Set(present, schedule);
        var queue = test.Scopes.Add(present);
        await using var host = test.CreateHost();

        // Act
        await host.Services.GetRequiredService<IScheduledWork>().RunOnceAsync(default);

        // Assert
        Assert.Single(queue.Jobs);
        Assert.Equal(schedule, test.Schedules.Read(removed));
    }

    [Fact]
    public async Task AddingTodayTwiceKeepsASingleDailySchedule()
    {
        // Arrange
        var test = new Harness(Saturday);
        var owner = Guid.NewGuid();
        test.Schedules.Set(owner, new(true, Six, Pacific.Id, SaturdayAtSix, null));
        var queue = test.Scopes.Add(owner);
        await using var host = test.CreateHost(tayOs => tayOs.AddToday().AddToday());

        // Act
        foreach (var schedule in host.Services.GetServices<IScheduledWork>())
            await schedule.RunOnceAsync(default);

        // Assert
        Assert.Single(queue.Jobs);
    }

    private sealed class Harness
    {
        public FakeTimeProvider Time { get; }
        public InMemoryTodayPaperSchedules Schedules { get; } = new();
        public InMemoryOwnerScopes Scopes { get; }

        public Harness(DateTimeOffset now)
        {
            Time = new(now);
            Scopes = new(Time);
        }

        public TayOsTestHost CreateHost(Action<ITayOsBuilder>? configure = null) => new TayOsTestHost()
            .With<TimeProvider>(Time)
            .With<IOwnerScopeFactory>(Scopes)
            .With<ITodayPaperDueOwners>(Schedules)
            .With<ITodayPaperScheduleStore>(Schedules)
            .With(Substitute.For<ITransientFailureDetector>())
            .Configure(configure ?? (tayOs => tayOs.AddToday()));
    }
}
