using TayOs.Services.Agents;
using Xunit;

namespace TayOs.Testing.Fakes.Tests;

[Trait("Category", "Unit")]
public sealed class InMemoryPrivateAgentStoreTests
{
    [Fact]
    public async Task AnOwnerReadsOnlyTheirOwnAgentsAndAnArchiveKeepsItsRevisions()
    {
        // Arrange
        var store = new InMemoryPrivateAgentStore();
        await using var host = new TayOsTestHost().Configure(_ => { });
        await using var alice = await host.OpenUserAsync();
        await using var bob = await host.OpenUserAsync();
        var id = Guid.NewGuid();
        await store.WriteAsync(alice, (_, _) => Task.FromResult<PrivateAgentChange?>(new SavePrivateAgentRevision(id, 1, "one")), default);
        await store.WriteAsync(alice, (_, _) => Task.FromResult<PrivateAgentChange?>(new SavePrivateAgentRevision(id, 2, "two")), default);

        // Act
        await store.WriteAsync(alice, (_, _) => Task.FromResult<PrivateAgentChange?>(new ArchivePrivateAgent(id)), default);

        // Assert
        Assert.Empty(await store.ReadAsync(bob, (reader, ct) => reader.ListCurrentAsync(false, ct), default));
        Assert.Null(await store.ReadAsync(alice, (reader, ct) => reader.FindActiveAsync(id, ct), default));
        Assert.Equal([new PrivateAgentRevisionRow(id, 2, 2, true, "two")],
            await store.ReadAsync(alice, (reader, ct) => reader.ListCurrentAsync(false, ct), default));
        Assert.Equal([new PrivateAgentRevisionRow(id, 1, 2, true, "one")],
            await store.ReadAsync(alice, (reader, ct) => reader.ReadRevisionsAsync([new(id, 1), new(id, 3)], ct), default));
    }

    [Fact]
    public async Task HidingABuiltInAgentReportsWhetherItChangedForThatOwnerOnly()
    {
        // Arrange
        var store = new InMemoryHiddenBuiltInAgentStore();
        await using var host = new TayOsTestHost().Configure(_ => { });
        await using var alice = await host.OpenUserAsync();
        await using var bob = await host.OpenUserAsync();

        // Act
        bool[] changed = [await store.SetHiddenAsync(alice, "triage", true, default),
            await store.SetHiddenAsync(alice, "triage", true, default)];

        // Assert
        Assert.Equal([true, false], changed);
        Assert.Equal(["triage"], await store.ListAsync(alice, default));
        Assert.Empty(await store.ListAsync(bob, default));
    }
}
