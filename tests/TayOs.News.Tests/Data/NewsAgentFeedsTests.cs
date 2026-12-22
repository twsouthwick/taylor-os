using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests;

[Collection(AppHostCollection.Name)]
public sealed class NewsAgentFeedsTests(PostgresFixture postgres)
{
    [PostgresFact]
    public async Task AgentsReadOnlyActivePublicFeedExcerptsInTheOwnersScope()
    {
        await using var database = await postgres.CreateNewsMigratedAsync();
        var factory = database.CreateNewsContextFactory();
        var users = new AppUserStore(factory, TimeProvider.System);
        var owner = await users.ResolveAsync("https://login.example.test", "owner", null, default);
        var other = await users.ResolveAsync("https://login.example.test", "other", null, default);
        var selected = new NewsSubscription { FeedUrl = "https://news.example.test/selected", Title = "Selected" };
        var unselected = new NewsSubscription { FeedUrl = "https://news.example.test/unselected", Title = "Unselected" };
        var timestamp = new DateTimeOffset(2026, 1, 2, 0, 0, 0, TimeSpan.Zero);
        await using (var db = new OwnerContexts(factory).CreateDbContext(owner))
        {
            db.NewsSubscriptions.AddRange(selected, unselected);
            db.NewsEntries.AddRange(Entry(selected, "public", timestamp), Entry(selected, "older", timestamp.AddDays(-1)),
                Entry(selected, "private", timestamp.AddDays(1), privateFeed: true), Entry(unselected, "other", timestamp.AddDays(2)));
            await db.SaveChangesAsync();
        }

        var ownerStore = new NewsSubscriptionStore(new UserDbContextFactory(TestUsers.User(owner), factory));
        var otherStore = new NewsSubscriptionStore(new UserDbContextFactory(TestUsers.User(other), factory));
        INewsAgentFeeds agents = ownerStore;
        var item = Assert.Single(await agents.ReadExcerptsAsync(selected.Id, 1, default));
        Assert.Equal(("public", "public excerpt", timestamp), (item.Key, item.Excerpt, item.Timestamp));
        Assert.Equal(["older", "public"], (await agents.ReadExcerptsAsync(selected.Id, 10, default)).Select(entry => entry.Key).Order());
        Assert.Empty(await agents.ListAsync(default));
        Assert.Null(await otherStore.ReadModelFeedRevisionAsync(selected.Id, default));
        Assert.Empty(await otherStore.ReadModelFeedExcerptsAsync(selected.Id, 10, default));
        var beforePause = await ownerStore.ReadModelFeedRevisionAsync(selected.Id, default);
        var selectedView = Assert.Single(await ownerStore.ListAsync(), feed => feed.Id == selected.Id);
        Assert.Equal(NewsEditResult.Updated, await ownerStore.EditAsync(selected.Id, selectedView.Version, selected.Title, null, paused: true));
        Assert.Null(await ownerStore.ReadModelFeedRevisionAsync(selected.Id, default));
        var pausedView = Assert.Single(await ownerStore.ListAsync(), feed => feed.Id == selected.Id);
        Assert.Equal(NewsEditResult.Updated, await ownerStore.EditAsync(selected.Id, pausedView.Version, selected.Title, null, paused: false));
        var resumedRevision = await ownerStore.ReadModelFeedRevisionAsync(selected.Id, default);
        Assert.NotNull(resumedRevision);
        Assert.NotEqual(beforePause, resumedRevision);
        Assert.True(await ownerStore.RemoveAsync(selected.Id));
        Assert.Null(await ownerStore.ReadModelFeedRevisionAsync(selected.Id, default));
        Assert.Empty(await ownerStore.ReadModelFeedExcerptsAsync(selected.Id, 10, default));

        static NewsEntry Entry(NewsSubscription subscription, string key, DateTimeOffset at, bool privateFeed = false) =>
            new()
            {
                SubscriptionId = subscription.Id, Key = key, ContentHash = key, FeedTitle = subscription.Title,
                Title = key, Excerpt = $"{key} excerpt", ArticleText = "Do not send the full article.",
                FirstSeenAtUtc = at, FromPrivateFeed = privateFeed
            };
    }
}
