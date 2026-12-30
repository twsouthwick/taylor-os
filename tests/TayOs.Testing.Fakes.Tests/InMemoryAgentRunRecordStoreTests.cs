using TayOs.Models;
using TayOs.Services.Agents;
using Xunit;

namespace TayOs.Testing.Fakes.Tests;

[Trait("Category", "Unit")]
public sealed class InMemoryAgentRunRecordStoreTests
{
    private static readonly JobKind Run = new("agent.run");
    private static readonly DateTimeOffset Now = new(2026, 5, 1, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task AnOwnerPagesOnlyTheirOwnJobsAndReadsOnlyTheirOwnResults()
    {
        // Arrange
        var store = new InMemoryAgentRunRecordStore();
        await using var host = new TayOsTestHost().Configure(_ => { });
        await using var alice = await host.OpenUserAsync();
        await using var bob = await host.OpenUserAsync();
        var first = Record(1, WorkItemStatus.Completed);
        var second = Record(2, WorkItemStatus.Running);
        store.Save(alice.Id, first, "{\"ok\":true}");
        store.Save(alice.Id, second);
        store.Save(bob.Id, Record(3, WorkItemStatus.Completed), "{\"bob\":true}");

        // Act
        var page = await store.ListAsync(alice, [Run], beforeSequence: 3, limit: 1, default);

        // Assert
        Assert.Equal([second], page);
        Assert.Equal([first.Id], await store.ListCompletedAsync(alice, Run, default));
        Assert.Equal("{\"ok\":true}", await store.ReadResultAsync(alice, first.Id, default));
        Assert.Null(await store.FindAsync(bob, first.Id, [Run], default));
        Assert.Null(await store.ReadResultAsync(bob, first.Id, default));
        Assert.Empty(await store.ReadAsync(bob, [first.Id, second.Id], default));
    }

    private static AgentRunRecord Record(long sequence, WorkItemStatus status) =>
        new(Guid.NewGuid(), Run, sequence, status, 1, "", Now, Now)
        {
            CompletedAt = status == WorkItemStatus.Completed ? Now.AddMinutes(sequence) : null
        };
}
