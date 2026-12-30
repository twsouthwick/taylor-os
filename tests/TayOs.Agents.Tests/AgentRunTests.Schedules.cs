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
    public async Task ASchedulesApprovalMustCoverTheReviewedImageAccessOfItsPrivateAgent()
    {
        await using var database = await postgres.CreateAgentsMigratedAsync();
        var factory = database.CreateAgentsContextFactory();
        var users = new AppUserStore(factory, TimeProvider.System);
        var alice = await users.ResolveAsync("https://login.example.test", "alice", null, default);
        var access = new ToolAccess(alice, new AgentFeedTarget(Guid.NewGuid()));
        await using var services = BuildServices(factory, new FakeAgent(), access,
            configure: builder => builder.TayOs.AddTestAgentImageTool());
        await using var aliceUser = await services.OpenUserAsync(alice);
        var agents = aliceUser.Agents.PrivateAgents;
        var schedules = aliceUser.Agents.Schedules;

        var tool = (await agents.LoadAsync(default)).Tools.Single(choice => choice.Id == TestAgentTools.FeedImage);
        Assert.Equal("Let this agent view synthetic images", tool.ImageOptIn);
        var source = Assert.Single(tool.Options).Value;
        await agents.SaveAsync(new(null, null, "Camera check", "Describe the camera.",
            [new(TestAgentTools.FeedImage, true, source)]), default);
        var saved = Assert.Single((await agents.LoadAsync(default)).Agents).Draft;
        var choice = Assert.Single((await schedules.LoadAsync(default)).Agents);
        Assert.Equal((false, "1"), (choice.ViewsImages, choice.Revision));
        await schedules.SaveAsync(new(null, null, choice.Key, "0 9 * * *", "UTC", new Dictionary<string, string>()), default);
        var schedule = Assert.Single((await schedules.LoadAsync(default)).Schedules).Draft;

        // The owner reviewed revision 1, which can't view images; turning images on afterwards needs a fresh review.
        await agents.SaveAsync(saved with { Tools = [saved.Tools[0] with { AllowImages = true }] }, default);
        choice = Assert.Single((await schedules.LoadAsync(default)).Agents);
        Assert.Equal((true, "2"), (choice.ViewsImages, choice.Revision));
        await Assert.ThrowsAsync<AgentScheduleException>(() =>
            schedules.EnableAsync(schedule.Id!.Value, schedule.Revision!.Value, true, default, "1"));
        await Assert.ThrowsAsync<AgentScheduleException>(() =>
            schedules.EnableAsync(schedule.Id!.Value, schedule.Revision!.Value, true, default));
        await schedules.EnableAsync(schedule.Id!.Value, schedule.Revision!.Value, true, default, "2");
        Assert.True(Assert.Single((await schedules.LoadAsync(default)).Schedules).Enabled);
    }

    [PostgresFact]
    public async Task APinnedSubagentsImageAccessCountsForItsParentsReviewAndSchedule()
    {
        await using var database = await postgres.CreateAgentsMigratedAsync();
        var factory = database.CreateAgentsContextFactory();
        var users = new AppUserStore(factory, TimeProvider.System);
        var alice = await users.ResolveAsync("https://login.example.test", "alice", null, default);
        var access = new ToolAccess(alice, new AgentFeedTarget(Guid.NewGuid()));
        await using var services = BuildServices(factory, new FakeAgent(), access,
            configure: builder => builder.TayOs.AddTestAgentImageTool());
        await using var aliceUser = await services.OpenUserAsync(alice);
        var agents = aliceUser.Agents.PrivateAgents;
        var schedules = aliceUser.Agents.Schedules;

        var source = Assert.Single((await agents.LoadAsync(default)).Tools.Single(choice => choice.Id == TestAgentTools.FeedImage).Options).Value;
        await agents.SaveAsync(new(null, null, "Camera check", "Describe the camera.",
            [new(TestAgentTools.FeedImage, true, source) { AllowImages = true }]), default);
        var child = Assert.Single((await agents.LoadAsync(default)).Agents).Draft;
        await agents.SaveAsync(new(null, null, "Commute", "Ask the camera agent.", [])
        {
            Subagents = [new("camera_check", "Describes the camera.", SavedPrivateAgent.IdPrefix + child.Id!.Value.ToString("N"), "1")]
        }, default);

        var parent = (await agents.LoadAsync(default)).Agents.Single(card => card.Draft.Title == "Commute");
        Assert.Empty(parent.Draft.Tools);
        Assert.True(parent.ViewsImages);
        var choice = (await schedules.LoadAsync(default)).Agents.Single(agent => agent.Title == "Commute");
        Assert.True(choice.ViewsImages);
        await schedules.SaveAsync(new(null, null, choice.Key, "0 9 * * *", "UTC", new Dictionary<string, string>()), default);
        var schedule = Assert.Single((await schedules.LoadAsync(default)).Schedules).Draft;
        await Assert.ThrowsAsync<AgentScheduleException>(() =>
            schedules.EnableAsync(schedule.Id!.Value, schedule.Revision!.Value, true, default));
        await schedules.EnableAsync(schedule.Id!.Value, schedule.Revision!.Value, true, default, choice.Revision);
        Assert.True(Assert.Single((await schedules.LoadAsync(default)).Schedules).Enabled);
    }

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
        await using var aliceScope = await services.OpenUserAsync(alice);
        await using var bobScope = await services.OpenUserAsync(bob);
        var aliceUser = aliceScope;
        var bobUser = bobScope;
        var aliceAgents = UserAgents.Of(aliceUser);
        var schedules = aliceUser.Agents.Schedules;
        var history = aliceUser.Agents.History;

        var page = await schedules.LoadAsync(default);
        var choice = Assert.Single(page.Agents);
        var source = Assert.Single(Assert.Single(choice.Sources).Options).Value;
        var preview = await schedules.PreviewAsync("0 9 * * *", Pacific, default);
        Assert.Equal("Mon 2026-12-21 09:00 (UTC-08:00)", preview.Upcoming[0]);
        Assert.NotNull((await schedules.PreviewAsync("0 25 * * *", Pacific, default)).Error);
        var draft = new AgentScheduleDraft(null, null, choice.Key, "0 9 * * *", Pacific,
            new Dictionary<string, string> { [TestAgentTools.Feed] = source });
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
        var bobSchedules = bobUser.Agents.Schedules;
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
        // Hiding a built-in is a persistent preference, not a schedule or run change.
        Assert.Null(await aliceUser.Agents.BuiltIn.SetHiddenAsync(builtIn.Id, builtIn.Version, true, default));
        await using (var reopened = await services.OpenUserAsync(alice))
        {
            Assert.True(Assert.Single((await reopened.Agents.BuiltIn.LoadAsync(default)).Agents).Hidden);
            Assert.False(Assert.Single((await bobUser.Agents.BuiltIn.LoadAsync(default)).Agents).Hidden);
            Assert.True(Assert.Single((await reopened.Agents.Schedules.LoadAsync(default)).Schedules).Enabled);
            Assert.Equal(run.Id, Assert.Single((await reopened.Agents.History.ListAsync(null, default)).Runs).Id);
        }
        Assert.Equal(("Scheduled read", "1", "Scheduled"), (run.Definition, run.Revision, run.Trigger));
        var enabled = Assert.Single((await schedules.LoadAsync(default)).Schedules);
        Assert.Equal(("Tue 2026-12-22 09:00 (UTC-08:00)", run.Id), (enabled.LastDispatch, enabled.LastRunId));
        Assert.Equal("Wed 2026-12-23 09:00 (UTC-08:00)", enabled.Upcoming[0]);
        var store = aliceAgents.ScheduleService;
        var current = (await store.FindAsync(id, default))!;
        var replay = await Assert.ThrowsAsync<JobFailedException>(() => aliceAgents.Runs.QueueAsync(
            "replayed-slot", current.Run!.Definition, AgentRunTrigger.Cron, true, default, current.Run.Authorization,
            new(id, current.Revision, new DateTimeOffset(2026, 12, 22, 17, 0, 0, TimeSpan.Zero))));
        Assert.Equal(AgentScheduleService.HandledCode, replay.ErrorCode);

        // The previous run is still queued, so Wednesday's tick is skipped rather than overlapping it.
        clock.Advance(TimeSpan.FromDays(1));
        Assert.Equal(0, await first.DispatchDueAsync(default));
        var skipped = Assert.Single((await schedules.LoadAsync(default)).Schedules);
        Assert.True(skipped.Enabled);
        Assert.Contains("previous scheduled run was still active", skipped.Error);
        Assert.Equal("Thu 2026-12-24 09:00 (UTC-08:00)", skipped.Upcoming[0]);
        using var worker = ActivatorUtilities.CreateInstance<JobWorker>(services);
        Assert.True(await worker.ClaimAndRunAsync(default));

        // Only the latest missed tick runs; hiding its built-in didn't stop dispatch.
        clock.Advance(TimeSpan.FromDays(3));
        Assert.Equal(1, await first.DispatchDueAsync(default));
        Assert.Equal(0, await second.DispatchDueAsync(default));
        var caughtUp = Assert.Single((await schedules.LoadAsync(default)).Schedules);
        Assert.Equal("Sat 2026-12-26 09:00 (UTC-08:00)", caughtUp.LastDispatch);
        Assert.Null(caughtUp.Error);
        Assert.Equal(2, (await history.ListAsync(null, default)).Runs.Count);
        Assert.True(await worker.ClaimAndRunAsync(default));
        Assert.Null(await aliceUser.Agents.BuiltIn.SetHiddenAsync(builtIn.Id, builtIn.Version, false, default));
        Assert.False(Assert.Single((await aliceUser.Agents.BuiltIn.LoadAsync(default)).Agents).Hidden);

        // A dispatch prepared before a concurrent edit is rejected; the edit also pauses the schedule.
        var beforeEdit = (await store.FindAsync(id, default))!;
        await schedules.SaveAsync(caughtUp.Draft with { Cron = "30 9 * * *" }, default);
        clock.Advance(TimeSpan.FromDays(1));
        var stale = await Assert.ThrowsAsync<JobFailedException>(() => aliceAgents.Runs.QueueAsync(
            "stale-slot", beforeEdit.Run!.Definition, AgentRunTrigger.Cron, true, default, beforeEdit.Run.Authorization,
            new(id, beforeEdit.Revision, new DateTimeOffset(2026, 12, 27, 17, 0, 0, TimeSpan.Zero))));
        Assert.Equal(AgentScheduleService.ChangedCode, stale.ErrorCode);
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
        await using var scope = await services.OpenUserAsync(alice);
        var schedules = scope.Agents.Schedules;
        var choice = Assert.Single((await schedules.LoadAsync(default)).Agents);
        await schedules.SaveAsync(new(null, null, choice.Key, "0 9 * * *", Pacific,
            new Dictionary<string, string> { [TestAgentTools.Feed] = Assert.Single(choice.Sources[0].Options).Value }), default);
        var id = Assert.Single((await schedules.LoadAsync(default)).Schedules).Draft.Id!.Value;
        await schedules.EnableAsync(id, 1, true, default);
        var scheduler = ActivatorUtilities.CreateInstance<AgentScheduleScheduler>(services);
        var jobs = scope.Jobs;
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
    public async Task ArchivingAPrivateAgentPausesItsSchedulesAndAdmissionRefusesAnyLeftEnabled()
    {
        await using var database = await postgres.CreateAgentsMigratedAsync();
        var factory = database.CreateAgentsContextFactory();
        var alice = await new AppUserStore(factory, TimeProvider.System).ResolveAsync("https://login.example.test", "alice", null, default);
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 21, 16, 55, 0, TimeSpan.Zero));
        var feed = Guid.NewGuid();
        await using var services = BuildServices(factory, new FakeAgent(), new ToolAccess(alice, new AgentFeedTarget(feed)),
            configure: builder => builder.Services.AddSingleton<TimeProvider>(clock));
        await using var scope = await services.OpenUserAsync(alice);
        var user = scope;
        var stores = UserAgents.Of(user);
        var agents = user.Agents.PrivateAgents;
        await agents.SaveAsync(new(null, null, "Mine", "Read my feed.", [new(TestAgentTools.Feed, true, feed.ToString())]), default);
        var agent = Assert.Single((await agents.LoadAsync(default)).Agents).Draft;
        var schedules = user.Agents.Schedules;
        var key = Assert.Single((await schedules.LoadAsync(default)).Agents).Key;
        await schedules.SaveAsync(new(null, null, key, "*/5 * * * *", "UTC", new Dictionary<string, string>()), default);
        var schedule = Assert.Single((await schedules.LoadAsync(default)).Schedules);
        Assert.Equal("Mine", schedule.AgentTitle);
        await schedules.EnableAsync(schedule.Draft.Id!.Value, 1, true, default);
        await schedules.SaveAsync(new(null, null, key, "0 9 * * *", "UTC", new Dictionary<string, string>()), default);
        var paused = (await schedules.LoadAsync(default)).Schedules.Single(card => !card.Enabled).Draft;
        var store = stores.ScheduleService;
        var snapshot = await stores.PrivateStore.ReadForStartAsync(agent.Id!.Value, default);
        var prepared = new AgentScheduleRun(snapshot, await stores.Runs.AuthorizeAsync(snapshot, default));
        // Another agent is archived without the archive's schedule pause, as if the archive raced its enable.
        await agents.SaveAsync(new(null, null, "Other", "Read my feed.", [new(TestAgentTools.Feed, true, feed.ToString())]), default);
        var other = (await agents.LoadAsync(default)).Agents.Single(card => card.Draft.Title == "Other").Draft;
        var otherKey = (await schedules.LoadAsync(default)).Agents.Single(choice => choice.Title == "Other").Key;
        await schedules.SaveAsync(new(null, null, otherKey, "*/5 * * * *", "UTC", new Dictionary<string, string>()), default);
        var otherSchedule = (await schedules.LoadAsync(default)).Schedules.Single(card => card.AgentTitle == "Other").Draft;
        await schedules.EnableAsync(otherSchedule.Id!.Value, otherSchedule.Revision!.Value, true, default);
        await using (var db = new OwnerContexts(factory).CreateDbContext(alice))
        {
            await db.Database.ExecuteSqlAsync($"""UPDATE agents.private_agent_definitions SET "Archived" = true WHERE "Id" = {other.Id!.Value}""");
        }

        await agents.ArchiveAsync(agent.Id!.Value, agent.Revision!.Value, default);
        clock.Advance(TimeSpan.FromMinutes(10));
        Assert.Equal(0, await ActivatorUtilities.CreateInstance<AgentScheduleScheduler>(services).DispatchDueAsync(default));
        // An enable prepared before the archive can't commit after it.
        var late = await Assert.ThrowsAsync<JobFailedException>(() => store.EnableAsync(paused.Id!.Value, paused.Revision!.Value, prepared,
            stores.PrivateStore.RequireAvailableAsync, default));
        Assert.Equal("agent_definition_unavailable", late.ErrorCode);
        var archived = (await schedules.LoadAsync(default)).Schedules.Single(card => card.Draft.Id == schedule.Draft.Id);
        Assert.False(archived.Enabled);
        Assert.Equal("Paused because the agent was archived.", archived.Error);
        Assert.Equal("Mine (archived)", archived.AgentTitle);
        var refused = (await schedules.LoadAsync(default)).Schedules.Single(card => card.Draft.Id == otherSchedule.Id);
        Assert.False(refused.Enabled);
        Assert.Equal("Paused because the agent is archived or no longer available.", refused.Error);
        await Assert.ThrowsAsync<AgentScheduleException>(() =>
            schedules.EnableAsync(archived.Draft.Id!.Value, archived.Draft.Revision!.Value, true, default));
        Assert.Empty((await user.Agents.History.ListAsync(null, default)).Runs);
    }
}
