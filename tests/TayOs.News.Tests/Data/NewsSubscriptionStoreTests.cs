using Microsoft.Extensions.Time.Testing;
using Npgsql;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using TayOs.Services.News;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Data.IntegrationTests;

[Collection(AppHostCollection.Name)]
public sealed class NewsSubscriptionStoreTests(PostgresFixture postgres)
{
    private static readonly ValidatedFeed Feed = new("https://feeds.example/feed.xml",
        new("Synthetic feed", "https://publisher.example/"));

    [PostgresFact]
    public async Task ConcurrentInsertsAndWritesAreOwnerScoped()
    {
        await using var database = await postgres.CreateNewsMigratedAsync();
        var factory = database.CreateNewsContextFactory();
        var time = new FakeTimeProvider();
        var users = new AppUserStore(factory, time);
        var alice = await users.ResolveAsync("https://login.example.test", "alice", null, default);
        var bob = await users.ResolveAsync("https://login.example.test", "bob", null, default);
        NewsSubscriptionStore store(Guid owner) => new(new OwnerContexts(factory).User(owner).Data);

        var inserted = await Task.WhenAll(store(alice).InsertAsync([new(Feed, null)], default),
            store(alice).InsertAsync([new(Feed, null)], default));
        Assert.Equal([0, 1], inserted.Select(ids => ids.Count).Order());
        var feed = Assert.Single(await store(alice).ListAsync([], default));
        Assert.Equal([Feed.Url], await store(alice).ExistingAsync([Feed.Url], default));
        Assert.Empty(await store(bob).ExistingAsync([Feed.Url], default));
        Assert.Empty(await store(bob).ListAsync([], default));
        Assert.Equal(NewsEditResult.Missing, await store(bob).EditAsync(feed.Id, feed.Version, "Wrong owner", null, true));
        Assert.False(await store(bob).RemoveAsync(feed.Id));

        Assert.Single(await store(bob).InsertAsync([new(Feed, "Reading")], default));
        Assert.True(await store(alice).RemoveAsync(feed.Id));
        Assert.Empty(await store(alice).ListAsync([], default));
        Assert.Equal("Reading", Assert.Single(await store(bob).ListAsync([], default)).Group);
    }

    [PostgresFact]
    public async Task StaleEditIsRejectedWithoutOverwritingTheNewerChange()
    {
        await using var database = await postgres.CreateNewsMigratedAsync();
        var factory = database.CreateNewsContextFactory();
        var time = new FakeTimeProvider();
        var owner = await new AppUserStore(factory, time).ResolveAsync("https://login.example.test", "alice", null, default);
        NewsSubscriptionStore store(Guid owner) => new(new OwnerContexts(factory).User(owner).Data);
        Assert.Single(await store(owner).InsertAsync([new(Feed, null)], default));

        var opened = Assert.Single(await store(owner).ListAsync([], default));
        Assert.Equal(NewsEditResult.Updated,
            await store(owner).EditAsync(opened.Id, opened.Version, "Renamed", null, false));
        Assert.Equal(NewsEditResult.Conflict,
            await store(owner).EditAsync(opened.Id, opened.Version, opened.Title, null, true));

        var current = Assert.Single(await store(owner).ListAsync([], default));
        Assert.Equal(("Renamed", false), (current.Title, current.IsPaused));
        Assert.NotEqual(opened.Version, current.Version);
        Assert.Equal(NewsEditResult.Updated,
            await store(owner).EditAsync(current.Id, current.Version, current.Title, null, true));
        Assert.True(Assert.Single(await store(owner).ListAsync([], default)).IsPaused);
    }

    [PostgresFact]
    public async Task RowLockIsOwnerScopedAndReturnsTheTrackedVersion()
    {
        var ct = CancellationToken.None;
        await using var database = await postgres.CreateNewsMigratedAsync();
        var factory = database.CreateNewsContextFactory();
        var users = new AppUserStore(factory, new FakeTimeProvider());
        var alice = await users.ResolveAsync("https://login.example.test", "alice", null, ct);
        var bob = await users.ResolveAsync("https://login.example.test", "bob", null, ct);
        var contexts = new OwnerContexts(factory);
        var store = new NewsSubscriptionStore(contexts.User(alice).Data);
        Assert.Single(await store.InsertAsync([new(Feed, null)], ct));
        var opened = Assert.Single(await store.ListAsync([], ct));

        await using var db = await contexts.User(alice).Data.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var locked = Assert.IsType<NewsSubscription>(
            await db.RowLocks.FindForUpdateAsync<NewsSubscription, Guid>(db, opened.Id, ct));
        Assert.Equal(opened.Version, locked.Version);

        await using (var other = await contexts.User(bob).Data.CreateDbContextAsync(ct))
        await using (var otherTx = await other.Database.BeginTransactionAsync(ct))
        {
            Assert.Null(await other.RowLocks.FindForUpdateAsync<NewsSubscription, Guid>(other, opened.Id, ct));
            var error = await Assert.ThrowsAsync<PostgresException>(() => other.Database.ExecuteSqlAsync($"""
                SELECT "Id" FROM news.subscriptions WHERE "OwnerId" = {alice} AND "Id" = {opened.Id}
                FOR UPDATE NOWAIT
                """, ct));
            Assert.Equal(PostgresErrorCodes.LockNotAvailable, error.SqlState);
        }

        locked.Title = "Changed under lock";
        Assert.Equal(1, await db.SaveChangesAsync(ct));
        await tx.CommitAsync(ct);
        var saved = Assert.Single(await store.ListAsync([], ct));
        Assert.Equal(locked.Title, saved.Title);
        Assert.NotEqual(opened.Version, saved.Version);
    }
}
