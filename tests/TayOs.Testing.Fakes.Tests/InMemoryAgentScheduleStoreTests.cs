using TayOs.Services.Agents;
using Xunit;

namespace TayOs.Testing.Fakes.Tests;

[Trait("Category", "Unit")]
public sealed class InMemoryAgentScheduleStoreTests
{
    [Fact]
    public async Task AnOwnerSeesAndChangesOnlyTheirOwnSchedules()
    {
        // Arrange
        var store = new InMemoryAgentScheduleStore();
        await using var host = new TayOsTestHost().Configure(_ => { });
        await using var alice = await host.OpenUserAsync();
        await using var bob = await host.OpenUserAsync();
        var row = Row("agent", enabled: false);
        await store.AddAsync(alice, row, default);

        // Act
        var updated = await store.UpdateAsync(bob, row.Id, saved => saved with { Enabled = true }, default);

        // Assert
        Assert.Null(updated);
        Assert.Empty(await store.ListAsync(bob, default));
        Assert.Null(await store.FindAsync(bob, row.Id, default));
        Assert.False(await store.DeleteAsync(bob, row.Id, row.Revision, default));
        Assert.Equal([row], await store.ListAsync(alice, default));
    }

    [Fact]
    public async Task DueSchedulesAreEnabledOnesAtOrBeforeNowEarliestFirst()
    {
        // Arrange
        var now = new DateTimeOffset(2026, 12, 21, 17, 0, 0, TimeSpan.Zero);
        var store = new InMemoryAgentScheduleStore();
        await using var host = new TayOsTestHost().Configure(_ => { });
        await using var user = await host.OpenUserAsync();
        var later = Row("later", enabled: true) with { NextDueUtc = now };
        var earlier = Row("earlier", enabled: true) with { NextDueUtc = now.AddMinutes(-5) };
        await store.AddAsync(user, later, default);
        await store.AddAsync(user, earlier, default);
        await store.AddAsync(user, Row("paused", enabled: false) with { NextDueUtc = now.AddMinutes(-10) }, default);
        await store.AddAsync(user, Row("future", enabled: true) with { NextDueUtc = now.AddMinutes(5) }, default);

        // Act
        var due = await store.ReadDueAsync(now, 10, default);

        // Assert
        Assert.Equal([new DueAgentSchedule(user.Id, earlier.Id), new DueAgentSchedule(user.Id, later.Id)], due);
    }

    private static AgentScheduleRow Row(string agentId, bool enabled) =>
        new(Guid.NewGuid(), 1, agentId, null, "*/5 * * * *", "UTC", enabled, "protected");
}
