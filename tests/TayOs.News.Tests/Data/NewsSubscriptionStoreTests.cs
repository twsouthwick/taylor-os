using TayOs.Models;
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
    public async Task EachOwnerFollowsAFeedOnceEvenConcurrentlyAndOnlyTheyCanChangeOrRemoveIt()
    {
        // Arrange
        await using var host = await NewsPostgresHost.CreateAsync(postgres);
        var alice = host.Store<INewsFeedStore>(await host.OpenAsync("alice"));
        var bob = host.Store<INewsFeedStore>(await host.OpenAsync("bob"));

        // Act
        var inserted = await Task.WhenAll(alice.InsertAsync([new(Feed, null)], default),
            alice.InsertAsync([new(Feed, null)], default));
        var bobs = await bob.InsertAsync([new(Feed, "Reading")], default);
        var feed = Assert.Single(await alice.ListAsync([], default));
        var existing = await alice.ExistingAsync([Feed.Url], default);
        var editedByBob = await bob.EditAsync(feed.Id, feed.Version, "Wrong owner", null, true, default);
        var removedByBob = await bob.RemoveAsync(feed.Id, default);
        var afterBob = Assert.Single(await alice.ListAsync([], default));
        var removed = await alice.RemoveAsync(feed.Id, default);

        // Assert
        Assert.Equal([0, 1], inserted.Select(ids => ids.Count).Order());
        Assert.Single(bobs);
        Assert.Equal(Feed.Url, feed.FeedUrl);
        Assert.Equal([Feed.Url], existing);
        Assert.Equal((NewsEditResult.Missing, false), (editedByBob, removedByBob));
        Assert.Equal(("Synthetic feed", false), (afterBob.Title, afterBob.IsPaused));
        Assert.True(removed);
        Assert.Empty(await alice.ListAsync([], default));
        Assert.Equal("Reading", Assert.Single(await bob.ListAsync([], default)).Group);
    }

    [PostgresFact]
    public async Task AnEditOpenedBeforeANewerEditOrARefreshIsRejectedWithoutOverwritingIt()
    {
        // Arrange
        await using var host = await NewsPostgresHost.CreateAsync(postgres);
        var user = await host.OpenAsync("alice");
        var store = host.Store<INewsFeedStore>(user);
        Assert.Single(await store.InsertAsync([new(Feed, null)], default));
        var opened = Assert.Single(await store.ListAsync([], default));
        Assert.Equal(NewsEditResult.Updated, await store.EditAsync(opened.Id, opened.Version, "Renamed", null, false, default));
        var renamed = Assert.Single(await store.ListAsync([], default));
        // The refresh saves under the feed's row lock, which must move its version on.
        var fence = await host.ClaimRefreshAsync(user);
        Assert.NotNull(await host.Store<INewsRefreshStore>(user).SaveAsync(fence, opened.Id,
            new(null, null, null, "Synthetic refresh error.", false), default));

        // Act
        var staleAfterEdit = await store.EditAsync(opened.Id, opened.Version, opened.Title, null, true, default);
        var staleAfterRefresh = await store.EditAsync(renamed.Id, renamed.Version, "Edited before the refresh", null, true, default);

        // Assert
        Assert.Equal((NewsEditResult.Conflict, NewsEditResult.Conflict), (staleAfterEdit, staleAfterRefresh));
        var current = Assert.Single(await store.ListAsync([], default));
        Assert.Equal(("Renamed", false, "Synthetic refresh error."), (current.Title, current.IsPaused, current.RefreshError));
        Assert.NotEqual(opened.Version, renamed.Version);
        Assert.NotEqual(renamed.Version, current.Version);
        Assert.Equal(NewsEditResult.Updated, await store.EditAsync(current.Id, current.Version, current.Title, null, true, default));
        Assert.True(Assert.Single(await store.ListAsync([], default)).IsPaused);
    }
}
