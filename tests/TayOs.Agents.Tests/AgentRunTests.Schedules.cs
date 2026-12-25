using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using TayOs.Data;
using TayOs.Services;
using TayOs.Testing.Plugin;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests;

public sealed partial class AgentRunTests
{
    private const string Pacific = "America/Los_Angeles";

    [PostgresFact]
    public async Task SchedulesDispatchEachDueTickOnceAcrossSchedulersAndStopAfterEditsPausesAndRevokedAccess()
    {
        await using var database = await postgres.CreateAgentsMigratedAsync();
        var factory = database.CreateAgentsContextFactory();
        var users = new AppUserStore(factory, TimeProvider.System);
        var alice = await users.ResolveAsync("https://login.example.test", "alice", null, default);
        var bob = await users.ResolveAsync("https://login.example.test", "bob", null, default);
        // Monday 2026-12-21 08:55 in Los Angeles.
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 21, 16, 55, 0, TimeSpan.Zero));
        var feed = Guid.NewGuid();
        var access = new ToolAccess(alice, new AgentFeedTarget(feed));
        var agent = new FakeAgent();
        var builtIn = new BuiltInAgentDefinition("test.scheduled", "1", "Scheduled read", "Synthetic agent.", "Read the feed.",
            [new(TestAgentTools.Feed, true)]);
        await using var services = BuildServices(factory, agent, access, configure: builder =>
        {
            builder.TayOs.AddBuiltInAgent(builtIn);
            builder.Services.AddSingleton<TimeProvider>(clock);
        });
        await using var aliceScope = await services.CreateUserScopeAsync(alice);
        await using var bobScope = await services.CreateUserScopeAsync(bob);
        var owner = aliceScope.ServiceProvider;
        var schedules = owner.GetRequiredService<IAgentSchedules>();
        var history = owner.GetRequiredService<IAgentRunHistory>();

        var page = await schedules.LoadAsync(default);
        var choice = Assert.Single(page.Agents);
        var source = Assert.Single(Assert.Single(choice.Sources).Options).Value;
        var preview = await schedules.PreviewAsync("0 9 * * *", Pacific, default);
        Assert.Equal("Mon 2026-12-21 09:00 (UTC-08:00)", preview.Upcoming[0]);
        Assert.NotNull((await schedules.PreviewAsync("0 25 * * *", Pacific, default)).Error);
        var draft = new AgentScheduleDraft(null, null, choice.Key, "0 9 * * *", Pacific,
            new Dictionary<string, string> { [TestAgentTools.Feed] = source });
        var aliceUser = await BindAgentWorkAsync(owner);
        var bobUser = await BindAgentWorkAsync(bobScope.ServiceProvider);
        await aliceUser.ReadPresenceAsync<OwnerAgentWork>(default);
        Assert.Null(aliceUser.Features.Get<OwnerAgentWork>());
        await Assert.ThrowsAsync<AgentScheduleException>(() => schedules.SaveAsync(draft with { Cron = "0 9 * *" }, default));
        await schedules.SaveAsync(draft, default);
        await aliceUser.ReadPresenceAsync<OwnerAgentWork>(default);
        Assert.Same(OwnerAgentWork.Instance, aliceUser.Features.Get<OwnerAgentWork>());
        await bobUser.ReadPresenceAsync<OwnerAgentWork>(default);
        Assert.Null(bobUser.Features.Get<OwnerAgentWork>());
        var saved = Assert.Single((await schedules.LoadAsync(default)).Schedules);
        Assert.False(saved.Enabled);
        Assert.Equal(preview.Upcoming, saved.Upcoming);
        var id = saved.Draft.Id!.Value;
        var bobSchedules = bobScope.ServiceProvider.GetRequiredService<IAgentSchedules>();
        Assert.Empty((await bobSchedules.LoadAsync(default)).Schedules);
        await Assert.ThrowsAsync<AgentScheduleException>(() => bobSchedules.EnableAsync(id, 1, true, default));
        await Assert.ThrowsAsync<AgentScheduleException>(() => schedules.EnableAsync(id, 1, false, default));

        var first = ActivatorUtilities.CreateInstance<AgentScheduleScheduler>(services);
        var second = ActivatorUtilities.CreateInstance<AgentScheduleScheduler>(services);
        clock.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(0, await first.DispatchDueAsync(default));
        await schedules.EnableAsync(id, 1, true, default);
        Assert.Equal(0, await first.DispatchDueAsync(default));

        // Monday 09:00 is due on the next day only; enabling at 09:00 doesn't run the tick it was enabled at.
        clock.Advance(TimeSpan.FromDays(1));
        var dispatched = await Task.WhenAll(first.DispatchDueAsync(default), second.DispatchDueAsync(default));
        Assert.Equal(1, dispatched.Sum());
        var restarted = ActivatorUtilities.CreateInstance<AgentScheduleScheduler>(services);
        Assert.Equal(0, await restarted.DispatchDueAsync(default));
        var run = Assert.Single((await history.ListAsync(null, default)).Runs);
        Assert.Equal(("Scheduled read", "1", "Scheduled"), (run.Definition, run.Revision, run.Trigger));
        var enabled = Assert.Single((await schedules.LoadAsync(default)).Schedules);
        Assert.Equal(("Tue 2026-12-22 09:00 (UTC-08:00)", run.Id), (enabled.LastDispatch, enabled.LastRunId));
        Assert.Equal("Wed 2026-12-23 09:00 (UTC-08:00)", enabled.Upcoming[0]);
        var store = owner.GetRequiredService<AgentScheduleStore>();
        var current = (await store.FindAsync(id, default))!;
        var replay = await Assert.ThrowsAsync<JobFailedException>(() => owner.GetRequiredService<AgentRunService>().QueueAsync(
            "replayed-slot", current.Run!.Definition, AgentRunTrigger.Cron, true, default, current.Run.Authorization,
            new(id, current.Revision, new DateTimeOffset(2026, 12, 22, 17, 0, 0, TimeSpan.Zero))));
        Assert.Equal(AgentScheduleStore.HandledCode, replay.ErrorCode);

        // The previous run is still queued, so Wednesday's tick is skipped rather than overlapping it.
        clock.Advance(TimeSpan.FromDays(1));
        Assert.Equal(0, await first.DispatchDueAsync(default));
        var skipped = Assert.Single((await schedules.LoadAsync(default)).Schedules);
        Assert.True(skipped.Enabled);
        Assert.Contains("previous scheduled run was still active", skipped.Error);
        Assert.Equal("Thu 2026-12-24 09:00 (UTC-08:00)", skipped.Upcoming[0]);
        using var worker = ActivatorUtilities.CreateInstance<JobWorker>(services);
        Assert.True(await worker.ClaimAndRunAsync(default));

        // After three days of downtime only the latest missed tick runs.
        clock.Advance(TimeSpan.FromDays(3));
        Assert.Equal(1, await first.DispatchDueAsync(default));
        Assert.Equal(0, await second.DispatchDueAsync(default));
        var caughtUp = Assert.Single((await schedules.LoadAsync(default)).Schedules);
        Assert.Equal("Sat 2026-12-26 09:00 (UTC-08:00)", caughtUp.LastDispatch);
        Assert.Null(caughtUp.Error);
        Assert.Equal(2, (await history.ListAsync(null, default)).Runs.Count);
        Assert.True(await worker.ClaimAndRunAsync(default));

        // A dispatch prepared before a concurrent edit is rejected; the edit also pauses the schedule.
        var beforeEdit = (await store.FindAsync(id, default))!;
        await schedules.SaveAsync(caughtUp.Draft with { Cron = "30 9 * * *" }, default);
        clock.Advance(TimeSpan.FromDays(1));
        var stale = await Assert.ThrowsAsync<JobFailedException>(() => owner.GetRequiredService<AgentRunService>().QueueAsync(
            "stale-slot", beforeEdit.Run!.Definition, AgentRunTrigger.Cron, true, default, beforeEdit.Run.Authorization,
            new(id, beforeEdit.Revision, new DateTimeOffset(2026, 12, 27, 17, 0, 0, TimeSpan.Zero))));
        Assert.Equal(AgentScheduleStore.ChangedCode, stale.ErrorCode);
        Assert.Equal(0, await first.DispatchDueAsync(default));

        // Pausing stops later ticks but leaves the run it already started cancellable.
        var edited = Assert.Single((await schedules.LoadAsync(default)).Schedules);
        Assert.False(edited.Enabled);
        await schedules.EnableAsync(id, edited.Draft.Revision!.Value, true, default);
        clock.Advance(TimeSpan.FromDays(1));
        Assert.Equal(1, await first.DispatchDueAsync(default));
        var active = Assert.Single((await schedules.LoadAsync(default)).Schedules);
        await schedules.PauseAsync(id, active.Draft.Revision!.Value, default);
        clock.Advance(TimeSpan.FromDays(2));
        Assert.Equal(0, await first.DispatchDueAsync(default));
        Assert.True(await history.CancelAsync(active.LastRunId!.Value, default));

        // Replacing a source grant invalidates the saved approval and pauses with an actionable error.
        var paused = Assert.Single((await schedules.LoadAsync(default)).Schedules);
        await schedules.EnableAsync(id, paused.Draft.Revision!.Value, true, default);
        access.Revision = Guid.NewGuid();
        clock.Advance(TimeSpan.FromDays(1));
        Assert.Equal(0, await first.DispatchDueAsync(default));
        var revoked = Assert.Single((await schedules.LoadAsync(default)).Schedules);
        Assert.False(revoked.Enabled);
        Assert.Contains("no longer has access to a selected source", revoked.Error);
        Assert.Equal(3, (await history.ListAsync(null, default)).Runs.Count);

        await schedules.RemoveAsync(id, revoked.Draft.Revision!.Value, default);
        Assert.Empty((await schedules.LoadAsync(default)).Schedules);
        Assert.Equal(3, (await history.ListAsync(null, default)).Runs.Count);
    }

    [PostgresFact]
    public async Task ExplicitRetriesOfScheduledRunsShareTheScheduleOverlapFence()
    {
        await using var database = await postgres.CreateAgentsMigratedAsync();
        var factory = database.CreateAgentsContextFactory();
        var alice = await new AppUserStore(factory, TimeProvider.System).ResolveAsync("https://login.example.test", "alice", null, default);
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 21, 16, 55, 0, TimeSpan.Zero));
        var feed = Guid.NewGuid();
        var access = new ToolAccess(alice, new AgentFeedTarget(feed));
        var builtIn = new BuiltInAgentDefinition("test.scheduled", "1", "Scheduled read", "Synthetic agent.", "Read the feed.",
            [new(TestAgentTools.Feed, true)]);
        await using var services = BuildServices(factory, new FakeAgent(), access, configure: builder =>
        {
            builder.TayOs.AddBuiltInAgent(builtIn);
            builder.Services.AddSingleton<TimeProvider>(clock);
        });
        await using var scope = await services.CreateUserScopeAsync(alice);
        var owner = scope.ServiceProvider;
        var schedules = owner.GetRequiredService<IAgentSchedules>();
        var choice = Assert.Single((await schedules.LoadAsync(default)).Agents);
        await schedules.SaveAsync(new(null, null, choice.Key, "0 9 * * *", Pacific,
            new Dictionary<string, string> { [TestAgentTools.Feed] = Assert.Single(choice.Sources[0].Options).Value }), default);
        var id = Assert.Single((await schedules.LoadAsync(default)).Schedules).Draft.Id!.Value;
        await schedules.EnableAsync(id, 1, true, default);
        var scheduler = ActivatorUtilities.CreateInstance<AgentScheduleScheduler>(services);
        var jobs = owner.GetRequiredService<IAgentOrchestratorService>();
        using var worker = ActivatorUtilities.CreateInstance<JobWorker>(services);
        var grant = access.Revision;

        clock.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(1, await scheduler.DispatchDueAsync(default));
        var failed = Assert.Single((await schedules.LoadAsync(default)).Schedules).LastRunId!.Value;
        access.Revision = null;
        Assert.True(await worker.ClaimAndRunAsync(default));
        access.Revision = grant;

        // A retry is refused while a later scheduled run is active.
        clock.Advance(TimeSpan.FromDays(1));
        Assert.Equal(1, await scheduler.DispatchDueAsync(default));
        Assert.Null(await jobs.RetryAsync(failed.ToString(), default));
        Assert.True(await worker.ClaimAndRunAsync(default));

        // An admitted retry becomes the schedule's latest run, so the next tick doesn't overlap it.
        Assert.NotNull(await jobs.RetryAsync(failed.ToString(), default));
        clock.Advance(TimeSpan.FromDays(1));
        Assert.Equal(0, await scheduler.DispatchDueAsync(default));
        Assert.Contains("previous scheduled run was still active", Assert.Single((await schedules.LoadAsync(default)).Schedules).Error);
        Assert.True(await worker.ClaimAndRunAsync(default));
        clock.Advance(TimeSpan.FromDays(1));
        Assert.Equal(1, await scheduler.DispatchDueAsync(default));

        // An enabled schedule whose saved settings can't be read is paused instead of staying due.
        await using (var db = new OwnerContexts(factory).CreateDbContext(alice))
        {
            await db.Database.ExecuteSqlAsync($"""UPDATE agents.agent_schedules SET "ProtectedConfiguration" = 'unreadable' WHERE "Id" = {id}""");
        }
        Assert.Contains("couldn't be read", Assert.Single((await schedules.LoadAsync(default)).Schedules).Error);
        clock.Advance(TimeSpan.FromDays(1));
        Assert.Equal(0, await scheduler.DispatchDueAsync(default));
        var unreadable = Assert.Single((await schedules.LoadAsync(default)).Schedules);
        Assert.False(unreadable.Enabled);
        Assert.Contains("Paused because this schedule's saved settings couldn't be read", unreadable.Error);
    }

    [PostgresFact]
    public async Task ArchivingAPrivateAgentPausesItsSchedulesInTheArchiveTransaction()
    {
        await using var database = await postgres.CreateAgentsMigratedAsync();
        var factory = database.CreateAgentsContextFactory();
        var alice = await new AppUserStore(factory, TimeProvider.System).ResolveAsync("https://login.example.test", "alice", null, default);
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 21, 16, 55, 0, TimeSpan.Zero));
        var feed = Guid.NewGuid();
        await using var services = BuildServices(factory, new FakeAgent(), new ToolAccess(alice, new AgentFeedTarget(feed)),
            configure: builder => builder.Services.AddSingleton<TimeProvider>(clock));
        await using var scope = await services.CreateUserScopeAsync(alice);
        var owner = scope.ServiceProvider;
        var agents = owner.GetRequiredService<IPrivateAgents>();
        await agents.SaveAsync(new(null, null, "Mine", "Read my feed.", [new(TestAgentTools.Feed, true, feed.ToString())]), default);
        var agent = Assert.Single((await agents.LoadAsync(default)).Agents).Draft;
        var schedules = owner.GetRequiredService<IAgentSchedules>();
        var key = Assert.Single((await schedules.LoadAsync(default)).Agents).Key;
        await schedules.SaveAsync(new(null, null, key, "*/5 * * * *", "UTC", new Dictionary<string, string>()), default);
        var schedule = Assert.Single((await schedules.LoadAsync(default)).Schedules);
        Assert.Equal("Mine", schedule.AgentTitle);
        await schedules.EnableAsync(schedule.Draft.Id!.Value, 1, true, default);
        await schedules.SaveAsync(new(null, null, key, "0 9 * * *", "UTC", new Dictionary<string, string>()), default);
        var paused = (await schedules.LoadAsync(default)).Schedules.Single(card => !card.Enabled).Draft;
        var store = owner.GetRequiredService<AgentScheduleStore>();
        var snapshot = await owner.GetRequiredService<PrivateAgentStore>().ReadForStartAsync(agent.Id!.Value, default);
        var prepared = new AgentScheduleRun(snapshot, await owner.GetRequiredService<AgentRunService>().AuthorizeAsync(snapshot, default));

        await agents.ArchiveAsync(agent.Id!.Value, agent.Revision!.Value, default);
        clock.Advance(TimeSpan.FromMinutes(10));
        Assert.Equal(0, await ActivatorUtilities.CreateInstance<AgentScheduleScheduler>(services).DispatchDueAsync(default));
        // An enable prepared before the archive can't commit after it.
        var late = await Assert.ThrowsAsync<JobFailedException>(() => store.EnableAsync(paused.Id!.Value, paused.Revision!.Value, prepared, default));
        Assert.Equal("agent_definition_unavailable", late.ErrorCode);
        var archived = (await schedules.LoadAsync(default)).Schedules.Single(card => card.Draft.Id == schedule.Draft.Id);
        Assert.False(archived.Enabled);
        Assert.Equal("Paused because the agent was archived.", archived.Error);
        Assert.Equal("Mine (archived)", archived.AgentTitle);
        await Assert.ThrowsAsync<AgentScheduleException>(() =>
            schedules.EnableAsync(archived.Draft.Id!.Value, archived.Draft.Revision!.Value, true, default));
        Assert.Empty((await owner.GetRequiredService<IAgentRunHistory>().ListAsync(null, default)).Runs);
    }

    private static async Task<ITayOsUser> BindAgentWorkAsync(IServiceProvider scope)
    {
        var user = scope.GetRequiredService<ITayOsUser>();
        await ActivatorUtilities.CreateInstance<OwnerAgentWorkLink>(scope).AddFeaturesAsync(new UserContext(user, scope), default);
        return user;
    }

    private sealed record UserContext(ITayOsUser Host, IServiceProvider Services) : IUserFeatureContext
    {
        public void Watch(Models.ChangeTopic topic) { }
    }
}
