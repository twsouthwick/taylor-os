using Microsoft.Extensions.DependencyInjection;
using TayOs.Tests.Infrastructure;
using TayOs.Plugins;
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

        var contexts = new OwnerContexts(factory);
        var user = contexts.User(owner);
        await using var services = new ServiceCollection().BuildServiceProvider();
        await new NewsUserLink().BindAsync(user, services);
        var ownerStore = UserNews.Of(user).SubscriptionStore;
        var otherStore = new NewsSubscriptionStore(contexts.User(other).Data);
        var tool = new ReadAgentNews();
        var context = new AgentToolContext<AgentFeedResource>(user, new(selected.Id));
        var item = Assert.Single((await tool.ReadAsync(context, new(1), default)).UntrustedSourceItems);
        Assert.Equal(("public", "public excerpt", timestamp), (item.Reference, item.Excerpt, item.Timestamp));
        Assert.Equal(["older", "public"], (await tool.ReadAsync(context, new(10), default)).UntrustedSourceItems.Select(entry => entry.Reference).Order());
        var scope = Assert.IsAssignableFrom<AgentToolScopeProvider<AgentFeedResource>>(user.GetAgentToolScope(typeof(AgentFeedResource)));
        Assert.Empty(await scope.ListAsync(default));
        Assert.Null(await otherStore.ReadModelFeedRevisionAsync(selected.Id, default));
        Assert.Empty(await otherStore.ReadModelFeedExcerptsAsync(selected.Id, 10, default));
        var beforePause = await ownerStore.ReadModelFeedRevisionAsync(selected.Id, default);
        var selectedView = Assert.Single(await ownerStore.ListAsync([], default), feed => feed.Id == selected.Id);
        Assert.Equal(NewsEditResult.Updated, await ownerStore.EditAsync(selected.Id, selectedView.Version, selected.Title, null, paused: true));
        Assert.Null(await ownerStore.ReadModelFeedRevisionAsync(selected.Id, default));
        var pausedView = Assert.Single(await ownerStore.ListAsync([], default), feed => feed.Id == selected.Id);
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
