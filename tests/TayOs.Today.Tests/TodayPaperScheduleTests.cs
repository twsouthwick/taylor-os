using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using TayOs.Testing.Fakes;
using TayOs.Tests.Infrastructure;
using Xunit;
using static TayOs.Tests.Infrastructure.TodayTestServices;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class TodayPaperDailyScheduleTests
{
    private static readonly TimeZoneInfo Pacific = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");
    private static readonly TimeOnly Six = new(6, 0);

    [Theory]
    [InlineData(3, 7, 6, 0, 14, 0)]
    [InlineData(3, 8, 6, 0, 13, 0)]
    [InlineData(3, 8, 2, 30, 10, 0)] // Skipped times run at the first valid time.
    [InlineData(3, 8, 2, 5, 10, 0)]
    [InlineData(11, 1, 1, 30, 8, 30)] // Repeated times run at the first occurrence.
    public void DaylightSavingChangesKeepTheLocalRunTime(
        int month, int day, int localHour, int localMinute, int utcHour, int utcMinute)
    {
        // Arrange
        var date = new DateOnly(2026, month, day);
        var localTime = new TimeOnly(localHour, localMinute);
        var expected = new DateTimeOffset(2026, month, day, utcHour, utcMinute, 0, TimeSpan.Zero);

        // Act
        var runTime = TodayPaperDailySchedule.RunTimeUtc(date, localTime, Pacific);

        // Assert
        Assert.Equal(expected, runTime);
    }

    [Theory]
    [InlineData(11, 12, 0, 7, null, 11)] // Before the local run time.
    [InlineData(11, 15, 0, 7, 11, 12)] // After downtime, without backfilling.
    [InlineData(11, 15, 0, 11, null, 12)] // Today's edition was already handled.
    [InlineData(12, 6, 30, null, 11, 12)] // Still the previous local day.
    public void ATickCuratesOnlyTodaysEditionOnceAndNeverBackfills(
        int utcDay, int utcHour, int utcMinute, int? lastDay, int? editionDay, int nextDay)
    {
        // Arrange
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 3, utcDay, utcHour, utcMinute, 0, TimeSpan.Zero));
        DateOnly? lastEdition = lastDay is { } last ? new(2026, 3, last) : null;
        DateOnly? expectedEdition = editionDay is { } edition ? new(2026, 3, edition) : null;
        var nextDue = new DateTimeOffset(2026, 3, nextDay, 13, 0, 0, TimeSpan.Zero);

        // Act
        var tick = TodayPaperDailySchedule.Tick(clock.GetUtcNow(), Six, Pacific, lastEdition);

        // Assert
        Assert.Equal(new(expectedEdition, nextDue), tick);
    }
}

[Trait("Category", "Unit")]
public sealed class TodayPaperDailyAdmissionTests
{
    [Fact]
    public async Task ManualCurationIsAdmittedWithoutReadingASchedule()
    {
        // Arrange
        await using var host = new TayOsTestHost()
            .With(Substitute.For<IJobStateStore>())
            .Configure(tayOs => tayOs.AddToday());
        using var scope = host.Services.CreateScope();
        var admission = scope.ServiceProvider.GetServices<IJobAdmissionPolicy>()
            .Single(policy => policy.Kind == TodayPaperJobKinds.CurateTodayPaper);
        await using var db = new TayOsDbContext(new DbContextOptionsBuilder<TayOsDbContext>().Options);
        var user = Substitute.For<ITayOsUser>();
        var request = new TabWorkRequest("manual", "today", "Curate", Detail: "America/Los_Angeles",
            Kind: TodayPaperJobKinds.CurateTodayPaper);

        // Act
        var decision = await admission.AdmitAsync(user, request, db, default);

        // Assert
        Assert.Equal(new JobAdmissionDecision(null), decision);
    }
}

[Collection(AppHostCollection.Name)]
public sealed class TodayPaperSchedulerTests(PostgresFixture postgres)
{
    private static readonly TimeZoneInfo Pacific = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");
    private static readonly DateTimeOffset BeforeDue = new(2026, 3, 7, 13, 0, 0, TimeSpan.Zero);
    private static readonly DateOnly EditionDate = new(2026, 3, 7);
    private static readonly TimeOnly Six = new(6, 0);

    [PostgresFact]
    public async Task ConcurrentTicksQueueOneEditionForEachDueOwnerAndNoJobsForOtherOwners()
    {
        // Arrange
        await using var database = await postgres.CreateEmptyAsync();
        var clock = new FakeTimeProvider(BeforeDue);
        await using var services = await CreateServicesAsync(database, clock);
        var factory = services.GetRequiredService<IDbContextFactory<TayOsDbContext>>();
        var users = services.GetRequiredService<IOwnerScopeFactory>();
        var schedule = services.GetRequiredService<ITodayPaperSchedule>();
        await using var reader = await users.OpenUserAsync(await CreateOwnerAsync(factory, "reader"));
        await using var otherReader = await users.OpenUserAsync(await CreateOwnerAsync(factory, "other-reader"));
        await using var paused = await users.OpenUserAsync(await CreateOwnerAsync(factory, "paused"));
        await using var later = await users.OpenUserAsync(await CreateOwnerAsync(factory, "later"));
        await CreateOwnerAsync(factory, "unscheduled");
        await schedule.SaveAsync(otherReader, true, Six, Pacific.Id, default);
        await schedule.SaveAsync(paused, true, Six, Pacific.Id, default);
        await schedule.SaveAsync(paused, false, Six, Pacific.Id, default);
        await schedule.SaveAsync(later, true, new(7, 0), Pacific.Id, default);

        // Act
        var (firstDue, jobsBeforeDue) = await RunBeforeAndAfterDueAsync();

        // Assert
        Assert.Equal(new DateTimeOffset(2026, 3, 7, 14, 0, 0, TimeSpan.Zero), firstDue);
        Assert.Equal(0, jobsBeforeDue);
        await using var db = await factory.CreateDbContextAsync();
        var jobs = await db.Jobs.IgnoreQueryFilters().ToListAsync();
        Assert.Equal(new[] { reader.Id, otherReader.Id }.Order(), jobs.Select(job => job.OwnerId).Order());
        Assert.All(jobs, job =>
        {
            Assert.Equal(TodayPaperJobKinds.CurateTodayPaper, job.Kind);
            Assert.Equal("request:today-paper-daily:2026-03-07", job.IdempotencyKey);
            using var payload = JsonDocument.Parse(job.Payload);
            Assert.Equal(Pacific.Id, payload.RootElement.GetProperty("ZoneId").GetString());
        });
        var advanced = await schedule.ReadAsync(reader, default);
        Assert.Equal(EditionDate, advanced?.LastEditionDate);
        Assert.Equal(new DateTimeOffset(2026, 3, 8, 13, 0, 0, TimeSpan.Zero), advanced?.NextDueUtc);

        async Task<(DateTimeOffset? FirstDue, int JobsBeforeDue)> RunBeforeAndAfterDueAsync()
        {
            var saved = await schedule.SaveAsync(reader, true, Six, Pacific.Id, default);
            await Scheduler(services).RunOnceAsync(default);
            await using var before = await factory.CreateDbContextAsync();
            var jobsBeforeDue = await before.Jobs.IgnoreQueryFilters().CountAsync();
            clock.Advance(TimeSpan.FromMinutes(90));
            await Task.WhenAll(Scheduler(services).RunOnceAsync(default), Scheduler(services).RunOnceAsync(default));
            return (saved.NextDueUtc, jobsBeforeDue);
        }
    }

    [PostgresFact]
    public async Task ARunningManualCurationSatisfiesTheDueSchedule()
    {
        // Arrange
        await using var database = await postgres.CreateEmptyAsync();
        var clock = new FakeTimeProvider(BeforeDue);
        await using var services = await CreateServicesAsync(database, clock);
        var factory = services.GetRequiredService<IDbContextFactory<TayOsDbContext>>();
        var owner = await CreateOwnerAsync(factory, "reader");
        await using var user = await services.GetRequiredService<IOwnerScopeFactory>().OpenUserAsync(owner);
        var schedule = services.GetRequiredService<ITodayPaperSchedule>();
        await schedule.SaveAsync(user, true, Six, Pacific.Id, default);
        var manual = await QueueManualAsync(user);
        await using var db = new OwnerContexts(factory).CreateDbContext(owner);
        await db.Jobs.Where(job => job.Id == manual).ExecuteUpdateAsync(setters => setters
            .SetProperty(job => job.Status, WorkItemStatus.Running));
        clock.Advance(TimeSpan.FromMinutes(90));

        // Act
        await Scheduler(services).RunOnceAsync(default);

        // Assert
        Assert.Equal(manual, (await db.Jobs.SingleAsync()).Id);
        var alias = await db.JobRequestAliases.SingleAsync(entry => entry.IdempotencyKey == "request:today-paper-daily:2026-03-07");
        Assert.Equal(manual, alias.JobId);
        Assert.Equal(EditionDate, (await schedule.ReadAsync(user, default))?.LastEditionDate);
    }

    [PostgresTheory]
    [InlineData("Asia/Tokyo", true)]
    [InlineData("America/Los_Angeles", false)]
    public async Task ACompletedManualEditionSatisfiesOnlyTheScheduleForItsOwnLocalDate(string manualZone, bool satisfiesSchedule)
    {
        // Arrange
        await using var database = await postgres.CreateEmptyAsync();
        var tokyo = TimeZoneInfo.FindSystemTimeZoneById("Asia/Tokyo");
        // Dec 22 in Los Angeles is already Dec 23 in Tokyo; the Tokyo run is at 16:00.
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 23, 6, 30, 0, TimeSpan.Zero));
        await using var services = await CreateServicesAsync(database, clock);
        var factory = services.GetRequiredService<IDbContextFactory<TayOsDbContext>>();
        var owner = await CreateOwnerAsync(factory, "reader");
        await using var user = await services.GetRequiredService<IOwnerScopeFactory>().OpenUserAsync(owner);
        var schedule = services.GetRequiredService<ITodayPaperSchedule>();
        await schedule.SaveAsync(user, true, new(16, 0), tokyo.Id, default);
        var manual = await QueueManualAsync(user, manualZone);
        var preparedAt = clock.GetUtcNow();
        var snapshot = new TodayPaperSnapshot(preparedAt, manualZone, null, [],
            null, new(preparedAt, "Proofs are due.", PaperLayout.FrontPage), []);
        var result = JsonSerializer.Serialize(new JobResult([], [], 1, 0).WithSection(TodayPaperSnapshot.SectionName, snapshot));
        await using var db = new OwnerContexts(factory).CreateDbContext(owner);
        var execution = await db.Jobs.Where(job => job.Id == manual).Select(job => job.ExecutionId).SingleAsync();
        var sealedResult = services.GetRequiredService<ProtectedJobData>().SealResult(owner, execution, result);
        await db.Jobs.Where(job => job.Id == manual).ExecuteUpdateAsync(setters => setters
            .SetProperty(job => job.Status, WorkItemStatus.Completed)
            .SetProperty(job => job.CompletedAt, preparedAt)
            .SetProperty(job => job.Result, sealedResult));
        clock.Advance(TimeSpan.FromMinutes(35));

        // Act
        await Scheduler(services).RunOnceAsync(default);

        // Assert
        var jobs = await db.Jobs.OrderBy(job => job.Sequence).Select(job => job.IdempotencyKey).ToListAsync();
        Assert.Equal(satisfiesSchedule ? ["request:manual"] : ["request:manual", "request:today-paper-daily:2026-12-23"], jobs);
        Assert.Equal(new DateOnly(2026, 12, 23), (await schedule.ReadAsync(user, default))?.LastEditionDate);
    }

    [PostgresFact]
    public async Task PausingTheScheduleRejectsDailyCurationButStillAllowsManualCuration()
    {
        // Arrange
        await using var database = await postgres.CreateEmptyAsync();
        var clock = new FakeTimeProvider(BeforeDue);
        await using var services = await CreateServicesAsync(database, clock);
        var factory = services.GetRequiredService<IDbContextFactory<TayOsDbContext>>();
        var owner = await CreateOwnerAsync(factory, "reader");
        await using var user = await services.GetRequiredService<IOwnerScopeFactory>().OpenUserAsync(owner);
        var schedule = services.GetRequiredService<ITodayPaperSchedule>();
        await schedule.SaveAsync(user, true, Six, Pacific.Id, default);
        clock.Advance(TimeSpan.FromMinutes(90));
        await schedule.SaveAsync(user, false, Six, Pacific.Id, default);
        var curations = services.GetRequiredService<ITodayPaperCurations>();

        // Act
        var (failure, jobsBeforeManual) = await TryDailyThenQueueManualAsync();

        // Assert
        Assert.Contains("paused or changed", Assert.IsType<InvalidOperationException>(failure).Message);
        Assert.Equal(0, jobsBeforeManual);
        await using var db = await factory.CreateDbContextAsync();
        var manual = await db.Jobs.IgnoreQueryFilters().SingleAsync();
        Assert.Equal((owner, TodayPaperJobKinds.CurateTodayPaper), (manual.OwnerId, manual.Kind));

        async Task<(Exception? Failure, int JobsBeforeManual)> TryDailyThenQueueManualAsync()
        {
            await Scheduler(services).RunOnceAsync(default);
            var failure = await Record.ExceptionAsync(() => curations.QueueDailyAsync(user, Pacific, EditionDate, default));
            await using var before = await factory.CreateDbContextAsync();
            var jobsBeforeManual = await before.Jobs.IgnoreQueryFilters().CountAsync();
            await curations.QueueAsync(user, Pacific, default);
            return (failure, jobsBeforeManual);
        }
    }

    private static async Task<ServiceProvider> CreateServicesAsync(PostgresTestDatabase database, FakeTimeProvider clock)
    {
        var registrations = new ServiceCollection();
        AddQueueServices(registrations, database.CreateContextFactory());
        registrations.AddSingleton<TimeProvider>(clock);
        AddToday(registrations);
        await using var model = registrations.BuildServiceProvider();
        var factory = database.CreateContextFactory(model.GetServices<IDbModelBuilderPlugin>());
        registrations.RemoveAll<IDbContextFactory<TayOsDbContext>>();
        registrations.AddSingleton(factory);
        await PostgresTestDatabase.ApplyMigrationsAsync(factory, registrations);
        return registrations.BuildServiceProvider();
    }

    private static TodayPaperScheduler Scheduler(IServiceProvider services) => new(
        services.GetRequiredService<IOwnerScopeFactory>(), services.GetRequiredService<ITodayPaperDueOwners>(),
        services.GetRequiredService<TodayPaperDailyCuration>(), services.GetRequiredService<TodayPaperFailures>(),
        services.GetRequiredService<TimeProvider>(), NullLogger<TodayPaperScheduler>.Instance);

    private static async Task<Guid> QueueManualAsync(ITayOsUser user, string? zone = null) =>
        Guid.Parse((await user.Jobs.QueueAsync(new("manual", "today", "Curate", Detail: zone ?? Pacific.Id,
            Kind: TodayPaperJobKinds.CurateTodayPaper))).Id);
}
