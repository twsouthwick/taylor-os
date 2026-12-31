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
    private static readonly DateTimeOffset Now = AgentUnitHost.Now;
    private static readonly BuiltInAgentDefinition Agent = AgentUnitHost.Agent;
    private static readonly string AgentKey = AgentUnitHost.AgentKey;

    [Fact]
    public async Task SavingABuiltInAgentScheduleKeepsItPausedAndPublishesTheChange()
    {
        // Arrange
        var store = new InMemoryAgentScheduleStore();
        await using var host = CreateHost(store);
        await using var user = await host.OpenUserAsync();
        var draft = Draft("*/5 * * * *");
        var preview = await user.Agents.Schedules.PreviewAsync(draft.Cron, draft.TimeZone, default);

        // Act
        await user.Agents.Schedules.SaveAsync(draft, default);

        // Assert
        var (owner, row) = Assert.Single(store.Rows);
        Assert.Equal(user.Id, owner);
        Assert.Equal((Agent.Id, Agent.Version, "*/5 * * * *", "UTC", false, 1),
            (row.AgentId, row.AgentVersion, row.CronExpression, row.TimeZoneId, row.Enabled, row.Revision));
        Assert.Null(row.NextDueUtc);
        Assert.NotEmpty(row.ProtectedConfiguration);
        var saved = Assert.Single((await user.Agents.Schedules.LoadAsync(default)).Schedules);
        Assert.Equal(preview.Upcoming, saved.Upcoming);
        Assert.Contains((user.Id, ChangeTopic.AgentSchedules), host.Changes.Published);
    }

    [Theory]
    [InlineData("not a cron")]
    [InlineData("0 9 * *")]
    public async Task SavingAnInvalidCronExpressionSavesNothing(string cron)
    {
        // Arrange
        var store = new InMemoryAgentScheduleStore();
        await using var host = CreateHost(store);
        await using var user = await host.OpenUserAsync();

        // Act
        var error = await Record.ExceptionAsync(() => user.Agents.Schedules.SaveAsync(Draft(cron), default));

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
        var store = new InMemoryAgentScheduleStore();
        var agents = new ArchiveDuringRead(new InMemoryPrivateAgentStore());
        await using var host = new AgentUnitHost { Schedules = store, PrivateAgents = agents }.Build();
        await using var user = await host.OpenUserAsync();
        await user.Agents.PrivateAgents.SaveAsync(new(null, null, "Mine", "Read nothing.", []), default);
        var agent = Assert.Single((await user.Agents.PrivateAgents.LoadAsync(default)).Agents).Draft;
        await user.Agents.Schedules.SaveAsync(new(null, null, $"private:{agent.Id:N}", "*/5 * * * *", "UTC",
            new Dictionary<string, string>()), default);
        var saved = Assert.Single(store.Rows).Row;
        using var request = new CancellationTokenSource();
        // Enabling reads the agent to start it, then checks it's available before and after the enable. The archive
        // commits after the first check, and the owner leaves before the second.
        agents.ArchiveAfterRead(2, user, agent.Id!.Value, request);

        // Act
        var error = await Record.ExceptionAsync(() =>
            user.Agents.Schedules.EnableAsync(saved.Id, saved.Revision, approved: true, request.Token));

        // Assert
        Assert.IsType<AgentScheduleException>(error);
        var row = Assert.Single(store.Rows).Row;
        Assert.Equal((false, 3, (DateTimeOffset?)null), (row.Enabled, row.Revision, row.NextDueUtc));
        Assert.Equal("agent_definition_unavailable", row.LastErrorCode);
        Assert.StartsWith("Paused: ", row.LastError, StringComparison.Ordinal);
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
        new AgentUnitHost { Schedules = store, AllowHostedInference = allowHostedInference }.Build();

    /// <summary>Archives an agent once the given read has finished, and cancels the request as the next read starts.</summary>
    private sealed class ArchiveDuringRead(IPrivateAgentStore inner) : IPrivateAgentStore
    {
        private int _reads;
        private int _archiveAfter;
        private Func<Task>? _archive;
        private CancellationTokenSource? _request;

        public void ArchiveAfterRead(int read, ITayOsUser user, Guid agentId, CancellationTokenSource request)
        {
            (_reads, _archiveAfter, _request) = (0, read, request);
            _archive = () => inner.WriteAsync(user,
                (_, _) => Task.FromResult<PrivateAgentChange?>(new ArchivePrivateAgent(agentId)), default);
        }

        public async Task<T> ReadAsync<T>(ITayOsUser user, Func<IPrivateAgentReader, CancellationToken, Task<T>> read,
            CancellationToken ct)
        {
            var current = ++_reads;
            if (_archive is not null && current == _archiveAfter + 1)
            {
                await _request!.CancelAsync();
            }
            var result = await inner.ReadAsync(user, read, ct);
            if (_archive is { } archive && current == _archiveAfter)
            {
                await archive();
            }
            return result;
        }

        public Task WriteAsync(ITayOsUser user, Func<IPrivateAgentReader, CancellationToken, Task<PrivateAgentChange?>> change,
            CancellationToken ct) => inner.WriteAsync(user, change, ct);
    }
}
