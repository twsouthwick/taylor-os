using System.Text.Json.Nodes;
using Microsoft.AspNetCore.DataProtection;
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

    [PostgresTheory]
    [InlineData("race", "Tue 2026-12-22 09:00 (UTC-08:00)", 1)]
    [InlineData("restart", "Tue 2026-12-22 09:00 (UTC-08:00)", 1)]
    [InlineData("overlap", "Tue 2026-12-22 09:00 (UTC-08:00)", 1)]
    [InlineData("catch-up", "Sat 2026-12-26 09:00 (UTC-08:00)", 2)]
    [InlineData("catch-up-restart", "Sat 2026-12-26 09:00 (UTC-08:00)", 2)]
    public async Task DispatchKeepsOneRunPerSlotAndOnlyCatchesUpTheLatestMissedSlot(
        string scenario, string lastDispatch, int runCount)
    {
        // Arrange
        await using var database = await postgres.CreateAgentsMigratedAsync();
        var fixture = await ScheduledAgentAsync(database.CreateAgentsContextFactory());
        await using var services = fixture.CreateHost();
        await using var second = fixture.CreateHost();
        await using var scope = await services.OpenUserAsync(fixture.Owner);
        var schedules = scope.Agents.Schedules;
        var id = await fixture.SaveAsync(scope, enable: false);
        fixture.Clock.Advance(TimeSpan.FromMinutes(5));
        await schedules.EnableAsync(id, 1, true, default);
        fixture.Clock.Advance(TimeSpan.FromDays(1));
        if (scenario != "race")
        {
            await Scheduler(services).RunOnceAsync(default);
        }
        if (scenario == "overlap")
        {
            fixture.Clock.Advance(TimeSpan.FromDays(1));
        }
        bool? firstRunProcessed = null;
        string? hideError = null;
        if (scenario is "catch-up" or "catch-up-restart")
        {
            using var worker = ActivatorUtilities.CreateInstance<JobWorker>(services);
            firstRunProcessed = await worker.ClaimAndRunAsync(default);
            hideError = await scope.Agents.BuiltIn.SetHiddenAsync(fixture.Definition.Id, fixture.Definition.Version, true, default);
            fixture.Clock.Advance(TimeSpan.FromDays(4));
            if (scenario == "catch-up-restart")
            {
                await Scheduler(services).RunOnceAsync(default);
            }
        }

        // Act
        await (scenario == "race"
            ? Task.WhenAll(Scheduler(services).RunOnceAsync(default), Scheduler(second).RunOnceAsync(default))
            : Scheduler(second).RunOnceAsync(default));

        // Assert
        var runs = (await scope.Agents.History.ListAsync(null, default)).Runs;
        Assert.Equal(runCount, runs.Count);
        Assert.All(runs, run => Assert.Equal(("Scheduled read", "1", "Scheduled"), (run.Definition, run.Revision, run.Trigger)));
        var schedule = Assert.Single((await schedules.LoadAsync(default)).Schedules);
        Assert.True(schedule.Enabled);
        Assert.Equal((lastDispatch, (Guid?)runs[0].Id), (schedule.LastDispatch, schedule.LastRunId));
        if (scenario == "overlap")
        {
            Assert.Contains("previous scheduled run was still active", schedule.Error);
            Assert.Equal("Thu 2026-12-24 09:00 (UTC-08:00)", schedule.Upcoming[0]);
        }
        else
        {
            Assert.Null(schedule.Error);
        }
        if (scenario is "catch-up" or "catch-up-restart")
        {
            Assert.True(firstRunProcessed);
            Assert.Null(hideError);
            await using var reopened = await second.OpenUserAsync(fixture.Owner);
            Assert.True(Assert.Single((await reopened.Agents.BuiltIn.LoadAsync(default)).Agents,
                card => card.Id == fixture.Definition.Id).Hidden);
            Assert.True(Assert.Single((await reopened.Agents.Schedules.LoadAsync(default)).Schedules).Enabled);
            Assert.Equal(runs.Select(run => run.Id), (await reopened.Agents.History.ListAsync(null, default)).Runs.Select(run => run.Id));
        }
        if (scenario is "race" or "restart")
        {
            Assert.Single(new[] { services, second }.SelectMany(host =>
                host.GetRequiredService<QueuedRequests>().Of(fixture.Owner)).Select(request => request.Id).Distinct());
            Assert.Equal("Wed 2026-12-23 09:00 (UTC-08:00)", schedule.Upcoming[0]);
        }
    }

    [PostgresTheory]
    [InlineData(false, "agent_schedule_handled")]
    [InlineData(true, "agent_schedule_changed")]
    public async Task AdmissionRejectsHandledSlotsAndSlotsPreparedBeforeAnEdit(bool edited, string errorCode)
    {
        // Arrange
        await using var database = await postgres.CreateAgentsMigratedAsync();
        var fixture = await ScheduledAgentAsync(database.CreateAgentsContextFactory());
        await using var services = fixture.CreateHost();
        await using var scope = await services.OpenUserAsync(fixture.Owner);
        await fixture.SaveAsync(scope);
        fixture.Clock.Advance(TimeSpan.FromMinutes(5));
        await Scheduler(services).RunOnceAsync(default);
        var request = services.GetRequiredService<QueuedRequests>().Last(fixture.Owner);
        Action<JsonObject>? prepareNextSlot = null;
        if (edited)
        {
            var schedules = scope.Agents.Schedules;
            var current = (await schedules.LoadAsync(default)).Schedules.Single();
            await schedules.SaveAsync(current.Draft with { Cron = "30 9 * * *" }, default);
            fixture.Clock.Advance(TimeSpan.FromDays(1));
            prepareNextSlot = input => input["Schedule"]!["DueUtc"] = fixture.Clock.GetUtcNow();
        }

        // Act
        var error = await Record.ExceptionAsync(() => RequeueAsync(scope, request, prepareNextSlot));

        // Assert
        Assert.Equal(errorCode, Assert.IsType<JobFailedException>(error).ErrorCode);
        Assert.Single((await scope.Agents.History.ListAsync(null, default)).Runs);
    }

    [PostgresFact]
    public async Task AnotherOwnerCannotSeeOrEnableASavedSchedule()
    {
        // Arrange
        await using var database = await postgres.CreateAgentsMigratedAsync();
        var factory = database.CreateAgentsContextFactory();
        var fixture = await ScheduledAgentAsync(factory);
        var bob = await ResolveOwnerAsync(factory, "bob");
        await using var services = fixture.CreateHost();
        await using var aliceScope = await services.OpenUserAsync(fixture.Owner);
        await using var bobScope = await services.OpenUserAsync(bob);
        await aliceScope.ReadPresenceAsync<OwnerAgentWork>(default);
        var presenceBeforeSave = aliceScope.Features.Get<OwnerAgentWork>();
        var choices = (await aliceScope.Agents.Schedules.LoadAsync(default)).Agents;
        var id = await fixture.SaveAsync(aliceScope, enable: false);
        var schedules = bobScope.Agents.Schedules;

        // Act
        var error = await Record.ExceptionAsync(() => schedules.EnableAsync(id, 1, true, default));

        // Assert
        Assert.IsType<AgentScheduleException>(error);
        Assert.Null(presenceBeforeSave);
        var choice = Assert.Single(choices, item => item.Key == $"builtin|{fixture.Definition.Id}|{fixture.Definition.Version}");
        Assert.Single(Assert.Single(choice.Sources).Options);
        Assert.Empty((await schedules.LoadAsync(default)).Schedules);
        Assert.False(Assert.Single((await aliceScope.Agents.Schedules.LoadAsync(default)).Schedules).Enabled);
        await aliceScope.ReadPresenceAsync<OwnerAgentWork>(default);
        await bobScope.ReadPresenceAsync<OwnerAgentWork>(default);
        Assert.Same(OwnerAgentWork.Instance, aliceScope.Features.Get<OwnerAgentWork>());
        Assert.Null(bobScope.Features.Get<OwnerAgentWork>());
    }

    [PostgresTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AFailedScheduledRunCanOnlyBeRetriedWithoutAnActiveLaterRun(bool laterRunActive)
    {
        // Arrange
        await using var database = await postgres.CreateAgentsMigratedAsync();
        var fixture = await ScheduledAgentAsync(database.CreateAgentsContextFactory());
        await using var services = fixture.CreateHost();
        await using var scope = await services.OpenUserAsync(fixture.Owner);
        await fixture.SaveAsync(scope);
        var scheduler = Scheduler(services);
        var schedules = scope.Agents.Schedules;
        using var worker = ActivatorUtilities.CreateInstance<JobWorker>(services);
        var failed = await DispatchFailedRunAsync(fixture, scope, scheduler, worker);
        fixture.Clock.Advance(TimeSpan.FromDays(1));
        await scheduler.RunOnceAsync(default);
        var laterRun = (await schedules.LoadAsync(default)).Schedules.Single().LastRunId;
        var runsBeforeRetry = (await scope.Agents.History.ListAsync(null, default)).Runs;
        bool? processedLaterRun = null;
        if (!laterRunActive)
        {
            processedLaterRun = await worker.ClaimAndRunAsync(default);
        }

        // Act
        var retry = await scope.Jobs.RetryAsync(failed.ToString(), default);

        // Assert
        Assert.Equal(!laterRunActive, retry is not null);
        Assert.NotNull(laterRun);
        Assert.NotEqual(failed, laterRun);
        Assert.Equal(new[] { laterRun.Value, failed }, runsBeforeRetry.Select(run => run.Id));
        if (!laterRunActive)
        {
            Assert.True(processedLaterRun);
        }
        var schedule = Assert.Single((await schedules.LoadAsync(default)).Schedules);
        Assert.Equal(laterRunActive ? laterRun : failed, schedule.LastRunId);
    }

    [PostgresFact]
    public async Task DispatchSkipsATickWhileAnExplicitRetryIsActive()
    {
        // Arrange
        await using var database = await postgres.CreateAgentsMigratedAsync();
        var fixture = await ScheduledAgentAsync(database.CreateAgentsContextFactory());
        await using var services = fixture.CreateHost();
        await using var scope = await services.OpenUserAsync(fixture.Owner);
        await fixture.SaveAsync(scope);
        var scheduler = Scheduler(services);
        var schedules = scope.Agents.Schedules;
        using var worker = ActivatorUtilities.CreateInstance<JobWorker>(services);
        var failed = await DispatchFailedRunAsync(fixture, scope, scheduler, worker);
        var retry = await scope.Jobs.RetryAsync(failed.ToString(), default)
            ?? throw new InvalidOperationException("The failed run could not be retried.");
        fixture.Clock.Advance(TimeSpan.FromDays(1));

        // Act
        await scheduler.RunOnceAsync(default);

        // Assert
        var schedule = Assert.Single((await schedules.LoadAsync(default)).Schedules);
        Assert.Equal(failed, schedule.LastRunId);
        Assert.Contains("previous scheduled run was still active", schedule.Error);
        Assert.Equal(new[] { Guid.Parse(retry.Id), failed }, (await scope.Agents.History.ListAsync(null, default)).Runs.Select(run => run.Id));
    }

    [PostgresTheory]
    [InlineData("dispatch")]
    [InlineData("enable-after-edit")]
    [InlineData("enable-after-archive")]
    public async Task ArchivedPrivateAgentsCannotHaveAnEnabledSchedule(string scenario)
    {
        // Arrange
        await using var database = await postgres.CreateAgentsMigratedAsync();
        var factory = database.CreateAgentsContextFactory();
        var fixture = await ScheduledAgentAsync(factory);
        await using var services = fixture.CreateHost();
        await using var scope = await services.OpenUserAsync(fixture.Owner);
        var agent = await SaveScheduledPrivateAgentAsync(scope);
        var schedules = scope.Agents.Schedules;
        var beforeArchive = await schedules.LoadAsync(default);
        if (scenario == "dispatch")
        {
            // Simulate an archive racing a schedule enable, leaving the schedule enabled.
            await using var db = new OwnerContexts(factory).CreateDbContext(fixture.Owner);
            await db.Database.ExecuteSqlAsync($"""UPDATE agents.private_agent_definitions SET "Archived" = true WHERE "Id" = {agent.Id!.Value}""");
            fixture.Clock.Advance(TimeSpan.FromMinutes(10));
        }
        else
        {
            if (scenario == "enable-after-edit")
            {
                var draft = beforeArchive.Schedules.Single().Draft;
                await schedules.SaveAsync(draft with { Cron = "0 9 * * *" }, default);
            }
            await scope.Agents.PrivateAgents.ArchiveAsync(agent.Id!.Value, agent.Revision!.Value, default);
        }
        var current = (await schedules.LoadAsync(default)).Schedules.Single().Draft;

        // Act
        var error = await Record.ExceptionAsync(() => scenario == "dispatch"
            ? Scheduler(services).RunOnceAsync(default)
            : schedules.EnableAsync(current.Id!.Value, current.Revision!.Value, true, default));

        // Assert
        Assert.Equal("Mine", Assert.Single(beforeArchive.Schedules).AgentTitle);
        Assert.Single(beforeArchive.Agents, choice => choice.Title == "Mine");
        var paused = Assert.Single((await schedules.LoadAsync(default)).Schedules);
        Assert.False(paused.Enabled);
        if (scenario == "dispatch")
        {
            Assert.Null(error);
            Assert.Equal("Paused because the agent is archived or no longer available.", paused.Error);
        }
        else
        {
            Assert.IsType<AgentScheduleException>(error);
            if (scenario == "enable-after-archive")
            {
                Assert.Equal("Paused because the agent was archived.", paused.Error);
            }
        }
        Assert.Equal("Mine (archived)", paused.AgentTitle);
        Assert.Empty((await scope.Agents.History.ListAsync(null, default)).Runs);
    }

    private static async Task<PrivateAgentDraft> SaveScheduledPrivateAgentAsync(ITayOsUser user)
    {
        var agent = await SavePrivateAsync(user.Agents.PrivateAgents, "Mine", "Read my feed.");
        var schedules = user.Agents.Schedules;
        await schedules.SaveAsync(new(null, null, $"private:{agent.Id:N}", "*/5 * * * *", "UTC",
            new Dictionary<string, string>()), default);
        var draft = (await schedules.LoadAsync(default)).Schedules.Single().Draft;
        await schedules.EnableAsync(draft.Id!.Value, draft.Revision!.Value, true, default);
        return agent;
    }

    private static async Task<Guid> DispatchFailedRunAsync(ScheduledAgentFixture fixture, ITayOsUser user,
        IScheduledWork scheduler, JobWorker worker)
    {
        fixture.Clock.Advance(TimeSpan.FromMinutes(5));
        await scheduler.RunOnceAsync(default);
        var run = (await user.Agents.Schedules.LoadAsync(default)).Schedules.Single().LastRunId!.Value;
        var grant = fixture.Access.Revision;
        fixture.Access.Revision = null;
        try
        {
            if (!await worker.ClaimAndRunAsync(default)
                || await ErrorAsync(user, run) != "agent_target_access")
            {
                throw new InvalidOperationException("The scheduled run did not fail after its grant was revoked.");
            }
        }
        finally
        {
            fixture.Access.Revision = grant;
        }
        return run;
    }

    private static async Task<ScheduledAgentFixture> ScheduledAgentAsync(IDbContextFactory<TayOsDbContext> factory)
    {
        var owner = await ResolveOwnerAsync(factory, "alice");
        return new(factory, owner, new(Guid.NewGuid()));
    }

    private sealed class ScheduledAgentFixture(IDbContextFactory<TayOsDbContext> factory, Guid owner, AgentFeedResource feed)
    {
        private readonly IDataProtectionProvider protection = new EphemeralDataProtectionProvider();

        public Guid Owner => owner;
        public FakeTimeProvider Clock { get; } = new(new DateTimeOffset(2026, 12, 21, 16, 55, 0, TimeSpan.Zero));
        public ToolAccess Access { get; } = new(owner, feed);
        public BuiltInAgentDefinition Definition { get; } = new("test.scheduled", "1", "Scheduled read", "Synthetic agent.", "Read the feed.",
            [new(TestAgentTools.Feed, true)]);

        public ServiceProvider CreateHost() => BuildServices(factory, new FakeAgent(), Access, protection: protection, configure: builder =>
        {
            builder.TayOs.AddBuiltInAgent(Definition);
            builder.Services.AddSingleton<TimeProvider>(Clock);
        });

        public async Task<Guid> SaveAsync(ITayOsUser user, bool enable = true)
        {
            var schedules = user.Agents.Schedules;
            await schedules.SaveAsync(new(null, null, $"builtin|{Definition.Id}|{Definition.Version}", "0 9 * * *", Pacific,
                new Dictionary<string, string> { [TestAgentTools.Feed] = feed.FeedId.ToString() }), default);
            var id = (await schedules.LoadAsync(default)).Schedules.Single().Draft.Id!.Value;
            if (enable)
            {
                await schedules.EnableAsync(id, 1, true, default);
            }
            return id;
        }
    }
}
