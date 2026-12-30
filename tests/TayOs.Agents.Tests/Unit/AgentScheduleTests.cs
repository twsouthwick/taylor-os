using System.Collections.Immutable;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Time.Testing;
using TayOs.Models;
using TayOs.Plugins;
using TayOs.Services;
using TayOs.Services.Agents;
using TayOs.Testing.Fakes;
using Xunit;

namespace TayOs.Tests.Unit;

[Trait("Category", "Unit")]
public sealed class AgentScheduleTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 21, 16, 55, 0, TimeSpan.Zero);
    private static readonly BuiltInAgentDefinition Agent = new("test.schedule", "1", "Scheduled agent",
        "A synthetic agent without sources.", "Summarize nothing.", ImmutableArray<BuiltInAgentTool>.Empty);

    // The key the schedules page lists for the built-in agent's version.
    private static readonly string AgentKey = $"builtin|{Agent.Id}|{Agent.Version}";

    [Fact]
    public async Task SavingABuiltInAgentScheduleKeepsItPausedAndPublishesTheChange()
    {
        // Arrange
        var store = new InMemoryAgentScheduleStore();
        await using var host = CreateHost(store);
        await using var user = await host.OpenUserAsync();

        // Act
        await user.Agents.Schedules.SaveAsync(Draft("*/5 * * * *"), default);

        // Assert
        var (owner, row) = Assert.Single(store.Rows);
        Assert.Equal(user.Id, owner);
        Assert.Equal((Agent.Id, Agent.Version, "*/5 * * * *", "UTC", false, 1),
            (row.AgentId, row.AgentVersion, row.CronExpression, row.TimeZoneId, row.Enabled, row.Revision));
        Assert.Null(row.NextDueUtc);
        Assert.NotEmpty(row.ProtectedConfiguration);
        Assert.Contains((user.Id, ChangeTopic.AgentSchedules), host.Changes.Published);
    }

    [Fact]
    public async Task SavingAnInvalidCronExpressionSavesNothing()
    {
        // Arrange
        var store = new InMemoryAgentScheduleStore();
        await using var host = CreateHost(store);
        await using var user = await host.OpenUserAsync();

        // Act
        var error = await Record.ExceptionAsync(() => user.Agents.Schedules.SaveAsync(Draft("not a cron"), default));

        // Assert
        Assert.IsType<AgentScheduleException>(error);
        Assert.Empty(store.Rows);
        Assert.Empty(host.Changes.Published);
    }

    [Fact]
    public async Task EnablingAnApprovedScheduleSetsItsNextDueTimeAndAdvancesItsRevision()
    {
        // Arrange
        var store = new InMemoryAgentScheduleStore();
        await using var host = CreateHost(store);
        await using var user = await host.OpenUserAsync();
        var saved = await SaveAsync(user, store);

        // Act
        await user.Agents.Schedules.EnableAsync(saved.Id, saved.Revision, approved: true, default);

        // Assert
        var row = Assert.Single(store.Rows).Row;
        Assert.True(row.Enabled);
        Assert.Equal(2, row.Revision);
        Assert.Equal(new DateTimeOffset(2026, 12, 21, 17, 0, 0, TimeSpan.Zero), row.NextDueUtc);
        Assert.Equal([new DueAgentSchedule(user.Id, saved.Id)], await store.ReadDueAsync(row.NextDueUtc!.Value, 10, default));
    }

    [Fact]
    public async Task EnablingWithoutApprovalLeavesTheSchedulePaused()
    {
        // Arrange
        var store = new InMemoryAgentScheduleStore();
        await using var host = CreateHost(store);
        await using var user = await host.OpenUserAsync();
        var saved = await SaveAsync(user, store);

        // Act
        var error = await Record.ExceptionAsync(() => user.Agents.Schedules.EnableAsync(saved.Id, saved.Revision, approved: false, default));

        // Assert
        Assert.IsType<AgentScheduleException>(error);
        Assert.Equal(saved, Assert.Single(store.Rows).Row);
    }

    [Fact]
    public async Task EnablingWhileHostedInferenceIsOffLeavesTheSchedulePaused()
    {
        // Arrange
        var store = new InMemoryAgentScheduleStore();
        await using var host = CreateHost(store, allowHostedInference: false);
        await using var user = await host.OpenUserAsync();
        var saved = await SaveAsync(user, store);

        // Act
        var error = await Record.ExceptionAsync(() => user.Agents.Schedules.EnableAsync(saved.Id, saved.Revision, approved: true, default));

        // Assert
        Assert.IsType<AgentScheduleException>(error);
        Assert.False(Assert.Single(store.Rows).Row.Enabled);
    }

    [Fact]
    public async Task EnablingAnOlderRevisionIsRejectedAsStale()
    {
        // Arrange
        var store = new InMemoryAgentScheduleStore();
        await using var host = CreateHost(store);
        await using var user = await host.OpenUserAsync();
        var first = await SaveAsync(user, store);
        await user.Agents.Schedules.SaveAsync(Draft("0 9 * * *") with { Id = first.Id, Revision = first.Revision }, default);

        // Act
        var error = await Record.ExceptionAsync(() => user.Agents.Schedules.EnableAsync(first.Id, first.Revision, approved: true, default));

        // Assert
        Assert.Contains("changed since you opened it", Assert.IsType<AgentScheduleException>(error).Message);
        var row = Assert.Single(store.Rows).Row;
        Assert.Equal(("0 9 * * *", 2, false), (row.CronExpression, row.Revision, row.Enabled));
    }

    [Fact]
    public async Task PausingAnEnabledScheduleClearsItsNextDueTime()
    {
        // Arrange
        var store = new InMemoryAgentScheduleStore();
        await using var host = CreateHost(store);
        await using var user = await host.OpenUserAsync();
        var saved = await SaveAsync(user, store);
        await user.Agents.Schedules.EnableAsync(saved.Id, saved.Revision, approved: true, default);

        // Act
        await user.Agents.Schedules.PauseAsync(saved.Id, saved.Revision + 1, default);

        // Assert
        var row = Assert.Single(store.Rows).Row;
        Assert.Equal((false, 3, (DateTimeOffset?)null), (row.Enabled, row.Revision, row.NextDueUtc));
        Assert.Empty(await store.ReadDueAsync(Now.AddDays(1), 10, default));
    }

    [Fact]
    public async Task RemovingAScheduleAtAnOlderRevisionKeepsIt()
    {
        // Arrange
        var store = new InMemoryAgentScheduleStore();
        await using var host = CreateHost(store);
        await using var user = await host.OpenUserAsync();
        var saved = await SaveAsync(user, store);
        await user.Agents.Schedules.EnableAsync(saved.Id, saved.Revision, approved: true, default);

        // Act
        var error = await Record.ExceptionAsync(() => user.Agents.Schedules.RemoveAsync(saved.Id, saved.Revision, default));

        // Assert
        Assert.IsType<AgentScheduleException>(error);
        Assert.True(Assert.Single(store.Rows).Row.Enabled);
    }

    [Fact]
    public async Task RemovingAScheduleAtItsCurrentRevisionDeletesIt()
    {
        // Arrange
        var store = new InMemoryAgentScheduleStore();
        await using var host = CreateHost(store);
        await using var user = await host.OpenUserAsync();
        var saved = await SaveAsync(user, store);

        // Act
        await user.Agents.Schedules.RemoveAsync(saved.Id, saved.Revision, default);

        // Assert
        Assert.Empty(store.Rows);
    }

    [Fact]
    public async Task AnotherOwnerCannotChangeOrRemoveASchedule()
    {
        // Arrange
        var store = new InMemoryAgentScheduleStore();
        await using var host = CreateHost(store);
        await using var alice = await host.OpenUserAsync();
        await using var bob = await host.OpenUserAsync();
        var saved = await SaveAsync(alice, store);

        // Act
        var errors = new[]
        {
            await Record.ExceptionAsync(() => bob.Agents.Schedules.EnableAsync(saved.Id, saved.Revision, approved: true, default)),
            await Record.ExceptionAsync(() => bob.Agents.Schedules.PauseAsync(saved.Id, saved.Revision, default)),
            await Record.ExceptionAsync(() => bob.Agents.Schedules.RemoveAsync(saved.Id, saved.Revision, default))
        };

        // Assert
        Assert.All(errors, error => Assert.Equal("This schedule was removed.", Assert.IsType<AgentScheduleException>(error).Message));
        Assert.Equal((alice.Id, saved), Assert.Single(store.Rows));
    }

    [Fact]
    public async Task PreviewListsTheNextFiveTimesInTheScheduleTimeZone()
    {
        // Arrange
        await using var host = CreateHost(new InMemoryAgentScheduleStore());
        await using var user = await host.OpenUserAsync();

        // Act
        var preview = await user.Agents.Schedules.PreviewAsync(" 0 9 * * 1 ", "UTC", default);

        // Assert
        Assert.Null(preview.Error);
        Assert.Equal(["Mon 2026-12-28 09:00 (UTC+00:00)", "Mon 2027-01-04 09:00 (UTC+00:00)",
            "Mon 2027-01-11 09:00 (UTC+00:00)", "Mon 2027-01-18 09:00 (UTC+00:00)", "Mon 2027-01-25 09:00 (UTC+00:00)"],
            preview.Upcoming);
    }

    [Fact]
    public async Task PreviewExplainsAnInvalidTimeZone()
    {
        // Arrange
        await using var host = CreateHost(new InMemoryAgentScheduleStore());
        await using var user = await host.OpenUserAsync();

        // Act
        var preview = await user.Agents.Schedules.PreviewAsync("0 9 * * *", "Not/AZone", default);

        // Assert
        Assert.Empty(preview.Upcoming);
        Assert.NotNull(preview.Error);
    }

    [Fact]
    public async Task AnArchiveThatRacesAnEnablePausesTheScheduleEvenIfTheRequestIsCancelled()
    {
        // Arrange
        // Private agents have no public store contract yet, so this drives the schedule rules directly.
        var store = new InMemoryAgentScheduleStore();
        await using var host = CreateHost(store);
        await using var user = await host.OpenUserAsync();
        var agentId = $"private:{Guid.NewGuid():N}";
        var schedules = new AgentScheduleService(user, store, new EphemeralDataProtectionProvider(), host.Changes,
            new FakeTimeProvider(Now), Microsoft.Extensions.Logging.Abstractions.NullLogger<AgentScheduleService>.Instance);
        var saved = await schedules.SaveAsync(null, null, agentId, null, [], "*/5 * * * *", "UTC", default);
        var definition = new AgentDefinitionSnapshot(agentId, "1", "Read nothing.", []) { PrivateTitle = "Mine" };
        var run = new AgentScheduleRun(definition, new(user.Id, [new(AgentSubagents.RootPath, [])]));
        using var request = new CancellationTokenSource();
        var checks = 0;
        Task RequireAvailableAsync(AgentDefinitionSnapshot _, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (++checks == 1)
                return Task.CompletedTask;
            // The archive commits after the first check, and the owner leaves before the second finishes.
            request.Cancel();
            throw new JobFailedException("agent_definition_unavailable", "This agent was archived.");
        }

        // Act
        var error = await Record.ExceptionAsync(() =>
            schedules.EnableAsync(saved.Id, saved.Revision, run, RequireAvailableAsync, request.Token));

        // Assert
        Assert.Equal("agent_definition_unavailable", Assert.IsType<JobFailedException>(error).ErrorCode);
        var row = Assert.Single(store.Rows).Row;
        Assert.Equal((false, 3, (DateTimeOffset?)null), (row.Enabled, row.Revision, row.NextDueUtc));
        Assert.Equal(("agent_definition_unavailable", "Paused: This agent was archived."), (row.LastErrorCode, row.LastError));
        Assert.Empty(await store.ReadDueAsync(Now.AddDays(1), 10, default));
    }

    private static async Task<AgentScheduleRow> SaveAsync(TayOsTestHost.OpenedUser user, InMemoryAgentScheduleStore store)
    {
        await user.Agents.Schedules.SaveAsync(Draft("*/5 * * * *"), default);
        return Assert.Single(store.Rows, entry => entry.OwnerId == user.Id).Row;
    }

    private static AgentScheduleDraft Draft(string cron) =>
        new(null, null, AgentKey, cron, "UTC", new Dictionary<string, string>());

    private static TayOsTestHost CreateHost(InMemoryAgentScheduleStore store, bool allowHostedInference = true) =>
        new TayOsTestHost()
            .With<IAgentScheduleStore>(store)
            .With<TimeProvider>(new FakeTimeProvider(Now))
            .With<IDataProtectionProvider>(new EphemeralDataProtectionProvider())
            .With<ITransientFailureDetector>(new NoTransientFailures())
            .Configure(tayOs =>
            {
                tayOs.Builder.Configuration["AgentRuns:AllowHostedInference"] = allowHostedInference ? "true" : "false";
                tayOs.AddBuiltInAgent(Agent);
                // This project also compiles the module's source, so name the entry point's type.
#pragma warning disable CS0436
                AgentsModule.AddAgents(tayOs);
#pragma warning restore CS0436
            });

    private sealed class NoTransientFailures : ITransientFailureDetector
    {
        public bool IsTransient(Exception? exception) => false;
    }
}
