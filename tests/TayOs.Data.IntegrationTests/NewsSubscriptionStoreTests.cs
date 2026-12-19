using Microsoft.Extensions.Time.Testing;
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
        await using var database = await postgres.CreateAppMigratedAsync();
        var factory = database.CreateContextFactory();
        var time = new FakeTimeProvider();
        var users = new AppUserStore(factory, time);
        var alice = await users.ResolveAsync("https://login.example.test", "alice", null, default);
        var bob = await users.ResolveAsync("https://login.example.test", "bob", null, default);
        var store = new NewsSubscriptionStore(new OwnerScopedDbContextFactory(factory), time);

        var inserted = await Task.WhenAll(store.InsertAsync(alice, [(Feed, null)], default),
            store.InsertAsync(alice, [(Feed, null)], default));
        Assert.Equal([0, 1], inserted.Order());
        var feed = Assert.Single(await store.ListAsync(alice));
        Assert.Equal([Feed.Url], await store.ExistingAsync(alice, [Feed.Url], default));
        Assert.Empty(await store.ExistingAsync(bob, [Feed.Url], default));
        Assert.Empty(await store.ListAsync(bob));
        Assert.Equal(NewsEditResult.Missing, await store.EditAsync(bob, feed.Id, feed.Version, "Wrong owner", null, true));
        Assert.False(await store.RemoveAsync(bob, feed.Id));

        Assert.Equal(1, await store.InsertAsync(bob, [(Feed, "Reading")], default));
        Assert.True(await store.RemoveAsync(alice, feed.Id));
        Assert.Empty(await store.ListAsync(alice));
        Assert.Equal("Reading", Assert.Single(await store.ListAsync(bob)).Group);
    }

    [PostgresFact]
    public async Task StaleEditIsRejectedWithoutOverwritingTheNewerChange()
    {
        await using var database = await postgres.CreateAppMigratedAsync();
        var factory = database.CreateContextFactory();
        var time = new FakeTimeProvider();
        var owner = await new AppUserStore(factory, time).ResolveAsync("https://login.example.test", "alice", null, default);
        var store = new NewsSubscriptionStore(new OwnerScopedDbContextFactory(factory), time);
        Assert.Equal(1, await store.InsertAsync(owner, [(Feed, null)], default));

        var opened = Assert.Single(await store.ListAsync(owner));
        Assert.Equal(NewsEditResult.Updated,
            await store.EditAsync(owner, opened.Id, opened.Version, "Renamed", null, false));
        Assert.Equal(NewsEditResult.Conflict,
            await store.EditAsync(owner, opened.Id, opened.Version, opened.Title, null, true));

        var current = Assert.Single(await store.ListAsync(owner));
        Assert.Equal(("Renamed", false), (current.Title, current.IsPaused));
        Assert.NotEqual(opened.Version, current.Version);
        Assert.Equal(NewsEditResult.Updated,
            await store.EditAsync(owner, current.Id, current.Version, current.Title, null, true));
        Assert.True(Assert.Single(await store.ListAsync(owner)).IsPaused);
    }
}
