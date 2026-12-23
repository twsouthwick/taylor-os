using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using TayOs.Tests.Infrastructure;
using Xunit;
using static TayOs.Tests.Infrastructure.TodayTestServices;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class TodayPaperDailyScheduleTests
{
    private static readonly TimeZoneInfo Pacific = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");
    private static readonly TimeOnly Six = new(6, 0);

    [Fact]
    public void DaylightSavingChangesKeepTheLocalRunTime()
    {
        // 2026-03-08 springs forward and 2026-11-01 falls back in Pacific time.
        Assert.Equal(new DateTimeOffset(2026, 3, 7, 14, 0, 0, TimeSpan.Zero), TodayPaperDailySchedule.RunTimeUtc(new(2026, 3, 7), Six, Pacific));
        Assert.Equal(new DateTimeOffset(2026, 3, 8, 13, 0, 0, TimeSpan.Zero), TodayPaperDailySchedule.RunTimeUtc(new(2026, 3, 8), Six, Pacific));
        // A skipped time runs at the first valid time after it; a repeated time runs at its first occurrence.
        Assert.Equal(new DateTimeOffset(2026, 3, 8, 10, 0, 0, TimeSpan.Zero),
            TodayPaperDailySchedule.RunTimeUtc(new(2026, 3, 8), new(2, 30), Pacific));
        Assert.Equal(new DateTimeOffset(2026, 3, 8, 10, 0, 0, TimeSpan.Zero),
            TodayPaperDailySchedule.RunTimeUtc(new(2026, 3, 8), new(2, 5), Pacific));
        Assert.Equal(new DateTimeOffset(2026, 11, 1, 8, 30, 0, TimeSpan.Zero),
            TodayPaperDailySchedule.RunTimeUtc(new(2026, 11, 1), new(1, 30), Pacific));
    }

    [Fact]
    public void ATickCuratesOnlyTodaysEditionOnceAndNeverBackfills()
    {
        var beforeSix = new DateTimeOffset(2026, 3, 11, 12, 0, 0, TimeSpan.Zero); // 05:00 PDT
        Assert.Equal(new(null, new DateTimeOffset(2026, 3, 11, 13, 0, 0, TimeSpan.Zero)),
            TodayPaperDailySchedule.Tick(beforeSix, Six, Pacific, new(2026, 3, 7)));

        var afterSix = beforeSix.AddHours(3);
        var tomorrow = new DateTimeOffset(2026, 3, 12, 13, 0, 0, TimeSpan.Zero);
        Assert.Equal(new(new DateOnly(2026, 3, 11), tomorrow), TodayPaperDailySchedule.Tick(afterSix, Six, Pacific, new(2026, 3, 7)));
        Assert.Equal(new(null, tomorrow), TodayPaperDailySchedule.Tick(afterSix, Six, Pacific, new(2026, 3, 11)));

        // Late in the local evening it's still that local day, though UTC has moved on.
        var lateEvening = new DateTimeOffset(2026, 3, 12, 6, 30, 0, TimeSpan.Zero); // 23:30 PDT on 03-11
        Assert.Equal(new DateOnly(2026, 3, 11), TodayPaperDailySchedule.Tick(lateEvening, Six, Pacific, null).EditionDate);
    }
}

[Collection(AppHostCollection.Name)]
public sealed class TodayPaperSchedulerTests(PostgresFixture postgres)
{
    private static readonly TimeZoneInfo Pacific = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");

    [PostgresFact]
    public async Task DailyCurationQueuesOncePerOwnerAndLocalDayAcrossTicksRestartsManualRunsAndDaylightSaving()
    {
        await using var database = await postgres.CreateEmptyAsync();
        var factory = database.CreateContextFactory();
        // 05:00 PST on Saturday 2026-03-07; daylight saving starts the next day.
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 3, 7, 13, 0, 0, TimeSpan.Zero));
        var registrations = new ServiceCollection();
        AddQueueServices(registrations, factory);
        registrations.AddSingleton<TimeProvider>(clock);
        AddToday(registrations);
        await using var model = registrations.BuildServiceProvider();
        factory = database.CreateContextFactory(model.GetServices<IDbModelBuilderPlugin>());
        registrations.RemoveAll<IDbContextFactory<TayOsDbContext>>();
        registrations.AddSingleton(factory);
        await PostgresTestDatabase.ApplyMigrationsAsync(factory, registrations);
        var owner = await CreateOwnerAsync(factory, "reader");
        var paused = await CreateOwnerAsync(factory, "paused");
        await CreateOwnerAsync(factory, "unscheduled");
        await using var services = registrations.BuildServiceProvider();
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        await using var ownerScope = await scopes.CreateUserScopeAsync(new TestCurrentUser(owner).User);
        var schedule = ownerScope.ServiceProvider.GetRequiredService<ITodayPaperSchedule>();
        var orchestrator = ownerScope.ServiceProvider.GetRequiredService<IAgentOrchestratorService>();
        await using (var pausedScope = await scopes.CreateUserScopeAsync(new TestCurrentUser(paused).User))
        {
            var other = pausedScope.ServiceProvider.GetRequiredService<ITodayPaperSchedule>();
            await other.SaveAsync(true, new(5, 0), Pacific.Id, default);
            await other.SaveAsync(false, new(5, 0), Pacific.Id, default);
        }
        var saved = await schedule.SaveAsync(true, new(6, 0), Pacific.Id, default);
        Assert.Equal(new DateTimeOffset(2026, 3, 7, 14, 0, 0, TimeSpan.Zero), saved.NextDueUtc);

        TodayPaperScheduler Scheduler() => new(services.GetRequiredService<IOwnerScopeFactory>(),
            services.GetRequiredService<TodayPaperFailures>(), clock, NullLogger<TodayPaperScheduler>.Instance);
        await using var db = new OwnerContexts(factory).CreateDbContext(owner);
        Task<List<Job>> Jobs() => db.Jobs.AsNoTracking().OrderBy(job => job.Sequence).ToListAsync();
        Task Finish() => db.Jobs.ExecuteUpdateAsync(setters => setters.SetProperty(job => job.Status, WorkItemStatus.Completed));

        await Scheduler().RunDueAsync(default);
        Assert.Empty(await Jobs());

        // Repeated ticks, a second instance and a restart after the run time queue one job for the day.
        clock.Advance(TimeSpan.FromHours(1.5));
        await Task.WhenAll(Scheduler().RunDueAsync(default), Scheduler().RunDueAsync(default));
        await Scheduler().RunDueAsync(default);
        var first = Assert.Single(await Jobs());
        Assert.Equal(TodayPaperJobKinds.CurateTodayPaper, first.Kind);
        Assert.Equal("request:today-paper-daily:2026-03-07", first.IdempotencyKey);
        Assert.Equal(Pacific.Id, JsonDocument.Parse(first.Payload).RootElement.GetProperty("ZoneId").GetString());
        var advanced = await schedule.ReadAsync(default);
        Assert.Equal(new DateOnly(2026, 3, 7), advanced?.LastEditionDate);
        Assert.Equal(new DateTimeOffset(2026, 3, 8, 13, 0, 0, TimeSpan.Zero), advanced?.NextDueUtc);

        // A due run while a manual curation is active is acknowledged as that run.
        await Finish();
        var manual = await orchestrator.QueueAsync(new("manual", "today", "Curate", Detail: Pacific.Id,
            Kind: TodayPaperJobKinds.CurateTodayPaper));
        clock.SetUtcNow(new DateTimeOffset(2026, 3, 8, 13, 1, 0, TimeSpan.Zero));
        await Scheduler().RunDueAsync(default);
        Assert.Equal([first.Id, Guid.Parse(manual.Id)], (await Jobs()).Select(job => job.Id));

        // A manual edition already completed for the day satisfies the schedule.
        await Finish();
        var cache = services.GetRequiredService<ProtectedJobData>();
        var preparedAt = new DateTimeOffset(2026, 3, 9, 12, 30, 0, TimeSpan.Zero);
        var snapshot = new TodayPaperSnapshot(preparedAt, Pacific.Id, null, new([], []), new([], []), new([], []), null,
            new(preparedAt, "Proofs are due.", PaperLayout.FrontPage));
        var result = JsonSerializer.Serialize(new JobResult([], [], 1, 0).WithSection(TodayPaperSnapshot.SectionName, snapshot));
        var manualJob = Guid.Parse(manual.Id);
        var execution = await db.Jobs.Where(job => job.Id == manualJob).Select(job => job.ExecutionId).SingleAsync();
        await db.Jobs.Where(job => job.Id == manualJob).ExecuteUpdateAsync(setters => setters
            .SetProperty(job => job.CompletedAt, preparedAt)
            .SetProperty(job => job.Result, cache.SealResult(owner, execution, result)));
        clock.SetUtcNow(new DateTimeOffset(2026, 3, 9, 13, 5, 0, TimeSpan.Zero));
        await Scheduler().RunDueAsync(default);
        Assert.Equal(2, (await Jobs()).Count);
        Assert.Equal(new DateOnly(2026, 3, 9), (await schedule.ReadAsync(default))?.LastEditionDate);

        // After downtime, only today's edition is curated.
        clock.SetUtcNow(new DateTimeOffset(2026, 3, 12, 20, 0, 0, TimeSpan.Zero));
        await Scheduler().RunDueAsync(default);
        var jobs = await Jobs();
        Assert.Equal(3, jobs.Count);
        Assert.Equal("request:today-paper-daily:2026-03-12", jobs[^1].IdempotencyKey);

        // Pausing stops new runs, even one already being queued, and other owners never get one. Manual curation still works.
        await Finish();
        await schedule.SaveAsync(false, new(6, 0), Pacific.Id, default);
        clock.Advance(TimeSpan.FromDays(1));
        await Scheduler().RunDueAsync(default);
        Assert.Equal(3, (await Jobs()).Count);
        var curations = ownerScope.ServiceProvider.GetRequiredService<ITodayPaperCurations>();
        await Assert.ThrowsAsync<InvalidOperationException>(() => curations.QueueDailyAsync(Pacific, new(2026, 3, 13), default));
        await curations.QueueAsync(Pacific, default);
        Assert.Equal(4, (await Jobs()).Count);
        await using var everyone = await factory.CreateDbContextAsync();
        Assert.Equal(4, await everyone.Jobs.IgnoreQueryFilters().CountAsync());
    }

    [PostgresFact]
    public async Task AManualEditionForAnotherLocalDateDoesNotSatisfyTheSchedule()
    {
        await using var database = await postgres.CreateEmptyAsync();
        var factory = database.CreateContextFactory();
        var tokyo = TimeZoneInfo.FindSystemTimeZoneById("Asia/Tokyo");
        // 22:00 on Dec 22 in Los Angeles is 15:00 on Dec 23 in Tokyo; the Tokyo run is at 16:00.
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 23, 6, 0, 0, TimeSpan.Zero));
        var registrations = new ServiceCollection();
        AddQueueServices(registrations, factory);
        registrations.AddSingleton<TimeProvider>(clock);
        AddToday(registrations);
        await using var model = registrations.BuildServiceProvider();
        factory = database.CreateContextFactory(model.GetServices<IDbModelBuilderPlugin>());
        registrations.RemoveAll<IDbContextFactory<TayOsDbContext>>();
        registrations.AddSingleton(factory);
        await PostgresTestDatabase.ApplyMigrationsAsync(factory, registrations);
        var owner = await CreateOwnerAsync(factory, "reader");
        await using var services = registrations.BuildServiceProvider();
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        await using var ownerScope = await scopes.CreateUserScopeAsync(new TestCurrentUser(owner).User);
        await ownerScope.ServiceProvider.GetRequiredService<ITodayPaperSchedule>().SaveAsync(true, new(16, 0), tokyo.Id, default);

        // A manual Dec 22 edition prepared in Los Angeles, just before the Tokyo run.
        var orchestrator = ownerScope.ServiceProvider.GetRequiredService<IAgentOrchestratorService>();
        clock.Advance(TimeSpan.FromMinutes(30));
        var manual = Guid.Parse((await orchestrator.QueueAsync(new("manual", "today", "Curate", Detail: Pacific.Id,
            Kind: TodayPaperJobKinds.CurateTodayPaper))).Id);
        var snapshot = new TodayPaperSnapshot(clock.GetUtcNow(), Pacific.Id, null, new([], []), new([], []), new([], []), null,
            new(clock.GetUtcNow(), "Proofs are due.", PaperLayout.FrontPage));
        var result = JsonSerializer.Serialize(new JobResult([], [], 1, 0).WithSection(TodayPaperSnapshot.SectionName, snapshot));
        await using var db = new OwnerContexts(factory).CreateDbContext(owner);
        var execution = await db.Jobs.Where(job => job.Id == manual).Select(job => job.ExecutionId).SingleAsync();
        await db.Jobs.Where(job => job.Id == manual).ExecuteUpdateAsync(setters => setters
            .SetProperty(job => job.Status, WorkItemStatus.Completed).SetProperty(job => job.CompletedAt, clock.GetUtcNow())
            .SetProperty(job => job.Result, services.GetRequiredService<ProtectedJobData>().SealResult(owner, execution, result)));

        // Tokyo's Dec 23 run still happens; the Dec 22 edition doesn't satisfy it.
        clock.SetUtcNow(new DateTimeOffset(2026, 12, 23, 7, 5, 0, TimeSpan.Zero));
        await new TodayPaperScheduler(services.GetRequiredService<IOwnerScopeFactory>(), services.GetRequiredService<TodayPaperFailures>(),
            clock, NullLogger<TodayPaperScheduler>.Instance).RunDueAsync(default);
        var scheduled = await db.Jobs.AsNoTracking().OrderBy(job => job.Sequence).Select(job => job.IdempotencyKey).ToListAsync();
        Assert.Equal(["request:manual", "request:today-paper-daily:2026-12-23"], scheduled);
    }
}
