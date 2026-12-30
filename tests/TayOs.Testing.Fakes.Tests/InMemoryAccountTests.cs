using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Primitives;
using TayOs.Accounts;
using TayOs.Data;
using TayOs.Services;
using Xunit;

namespace TayOs.Testing.Fakes.Tests;

[Trait("Category", "Unit")]
public sealed class InMemoryAccountTests
{
    [Fact]
    public async Task AReconnectedAccountRejectsBindingsUsingItsOldRevision()
    {
        // Arrange
        var grants = new InMemoryAccountGrants();
        var account = new Account("work");
        account.Features.Set(new Capability());
        var old = Guid.NewGuid();
        var current = Guid.NewGuid();
        grants.Set(account.Alias, old, account);
        grants.Set(account.Alias, current, account);

        // Act
        var stale = await grants.BindAsync(account.Alias, old, default);

        // Assert
        Assert.Equal((null, AccountGrantBindingStatus.RevisionChanged), stale);
        Assert.Equal(current, await grants.ReadRevisionAsync<Capability>(account.Alias, default));
        Assert.Null(await grants.ReadRevisionAsync<IJobQueue>(account.Alias, default));
    }

    [Fact]
    public async Task InvalidatingAnAliasLeavesTheOtherOwnersCopyUnchanged()
    {
        // Arrange
        await using var alice = new Context(Guid.NewGuid());
        await using var bob = new Context(Guid.NewGuid());
        await using var accounts = new InMemoryConnectedAccountState();
        accounts.Set(new() { OwnerId = alice.CurrentOwnerId!.Value, Alias = "work", DisplayName = "Alice" });
        accounts.Set(new() { OwnerId = bob.CurrentOwnerId!.Value, Alias = "work", DisplayName = "Bob" });

        // Act
        await accounts.InvalidateCacheAsync(alice, "work", default);

        // Assert
        var aliceState = Assert.Single(accounts.Query(alice));
        var bobState = Assert.Single(accounts.Query(bob));
        Assert.Equal(("Alice", 1L), (aliceState.DisplayName, aliceState.CacheGeneration));
        Assert.Equal(("Bob", 0L), (bobState.DisplayName, bobState.CacheGeneration));
    }

    [Fact]
    public async Task AComposedAsyncQueryReadsOnlyTheCurrentOwnersStateInItsStore()
    {
        // Arrange
        var owner = Guid.NewGuid();
        await using var context = new Context(owner);
        await using var accounts = new InMemoryConnectedAccountState();
        await using var otherStore = new InMemoryConnectedAccountState();
        accounts.Set(new() { OwnerId = owner, Alias = "work", DisplayName = "Alice" });
        accounts.Set(new() { OwnerId = Guid.NewGuid(), Alias = "work", DisplayName = "Bob" });
        otherStore.Set(new() { OwnerId = owner, Alias = "work", DisplayName = "Elsewhere" });

        // Act
        var displayName = await accounts.Query(context).Where(account => account.Alias == "work")
            .Select(account => account.DisplayName).SingleOrDefaultAsync();

        // Assert
        Assert.Equal("Alice", displayName);
    }

    private sealed class Capability;

    private sealed record Account(string Alias) : IConnectedAccount
    {
        public AccountProviderKind Provider => new("fixture", "Fixture");
        public string DisplayName => Alias;
        public IFeatureCollection Features { get; } = new FeatureCollection();
        public IChangeToken ChangeToken => new CancellationChangeToken(CancellationToken.None);
    }

    private sealed class Context : TayOsDbContextBase
    {
        public Context(Guid owner) : base(new DbContextOptions<Context>()) => BindOwner(owner);

        protected override void ConfigurePlatform(ModelBuilder modelBuilder) { }
    }
}
