using System.Text.Json;
using TayOs.Plugins;
using TayOs.Services.News;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests;

[Collection(AppHostCollection.Name)]
public sealed class NewsAgentFeedsTests(PostgresFixture postgres)
{
    private static readonly DateTimeOffset Timestamp = new(2026, 1, 2, 0, 0, 0, TimeSpan.Zero);

    [PostgresFact]
    public async Task TheNewsToolReadsOnlyTheOwnersSelectedActiveFeedsPublicExcerptsNewestFirst()
    {
        // Arrange
        await using var host = await NewsPostgresHost.CreateAsync(postgres);
        var (owner, selected) = await SeedAsync(host);
        var other = await host.OpenAsync("other");
        var store = host.Store<INewsFeedStore>(owner);

        // Act
        var newest = await ReadAsync(host, owner, selected, 1);
        var all = await ReadAsync(host, owner, selected, 10);
        var otherGrant = await Scope(other).ResolveAsync(other.Id, selected.ToString(), default);
        var otherRead = await ReadAsync(host, other, selected, 10);
        var before = (await Scope(owner).ResolveAsync(owner.Id, selected.ToString(), default))?.Revision;
        await SetPausedAsync(true);
        var paused = await Scope(owner).ResolveAsync(owner.Id, selected.ToString(), default);
        await SetPausedAsync(false);
        var resumed = (await Scope(owner).ResolveAsync(owner.Id, selected.ToString(), default))?.Revision;
        var removed = await store.RemoveAsync(selected, default);

        // Assert
        var item = Assert.Single(newest);
        Assert.Equal(("public", "public excerpt", Timestamp),
            (item.GetProperty("reference").GetString(), item.GetProperty("excerpt").GetString(), item.GetProperty("timestamp").GetDateTimeOffset()));
        Assert.Equal(["older", "public"], all.Select(entry => entry.GetProperty("reference").GetString()).Order());
        Assert.DoesNotContain("Do not send the full article.", JsonSerializer.Serialize(all));
        Assert.Null(otherGrant);
        Assert.Empty(otherRead);
        Assert.NotNull(before);
        Assert.Null(paused);
        Assert.NotNull(resumed);
        Assert.NotEqual(before, resumed);
        Assert.True(removed);
        Assert.Null(await Scope(owner).ResolveAsync(owner.Id, selected.ToString(), default));
        Assert.Empty(await ReadAsync(host, owner, selected, 10));

        async Task SetPausedAsync(bool pause)
        {
            var view = Assert.Single(await store.ListAsync([], default), feed => feed.Id == selected);
            Assert.Equal(NewsEditResult.Updated, await store.EditAsync(selected, view.Version, view.Title, null, pause, default));
        }
    }

    private static async Task<(ITayOsUser Owner, Guid Selected)> SeedAsync(NewsPostgresHost host)
    {
        var owner = await host.OpenAsync("owner");
        var selected = await host.FollowAsync(owner, "https://news.example.test/selected", "Selected");
        var unselected = await host.FollowAsync(owner, "https://news.example.test/unselected", "Unselected");
        await host.InsertEntryAsync(owner, selected, Entry("public", Timestamp));
        await host.InsertEntryAsync(owner, selected, Entry("older", Timestamp.AddDays(-1)));
        await host.InsertEntryAsync(owner, selected, Entry("private", Timestamp.AddDays(1)) with { FromPrivateFeed = true });
        await host.InsertEntryAsync(owner, unselected, Entry("other", Timestamp.AddDays(2)));
        return (owner, selected);
    }

    private static SavedEntry Entry(string key, DateTimeOffset at) => new(key, Excerpt: $"{key} excerpt", FirstSeenAtUtc: at,
        ArticleText: "Do not send the full article.");

    private static AgentToolScopeProvider<AgentFeedResource> Scope(ITayOsUser user) =>
        Assert.IsAssignableFrom<AgentToolScopeProvider<AgentFeedResource>>(user.GetAgentToolScope(typeof(AgentFeedResource)));

    private static async Task<JsonElement[]> ReadAsync(NewsPostgresHost host, ITayOsUser user, Guid feed, int limit)
    {
        var tool = host.Services.GetRequiredKeyedService<AgentToolRegistration>("tayos.news");
        var result = await tool.ReadAsync(host.Services.GetRequiredService<IAgentToolHandlerResolver>(), user, new AgentFeedResource(feed),
            JsonSerializer.SerializeToElement(new { limit }), default);
        return [.. result.GetProperty("untrustedSourceItems").EnumerateArray()];
    }
}
