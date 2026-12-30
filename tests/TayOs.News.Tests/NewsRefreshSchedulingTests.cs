using System.Text.Json;
using TayOs.Plugins;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests;

[Collection(AppHostCollection.Name)]
public sealed class NewsRefreshSchedulingTests(PostgresFixture postgres)
{
    [PostgresFact]
    public async Task ConcurrentTicksQueueOneRefreshForAnOwnerWithActiveFeedsAndItCarriesOnlyThoseFeeds()
    {
        // Arrange
        await using var host = await NewsPostgresHost.CreateAsync(postgres);
        var owner = await host.OpenAsync("reader");
        var other = await host.OpenAsync("other");
        var alpha = await host.FollowAsync(owner, "https://alpha.example/feed");
        var beta = await host.FollowAsync(owner, "https://beta.example/feed");
        await host.FollowAsync(owner, "https://paused.example/feed", paused: true);
        await host.FollowAsync(other, "https://other.example/feed", paused: true);
        // The platform's account sync is also scheduled work; News's scheduler comes from AddNews.
        var schedule = Assert.Single(host.Services.GetServices<IScheduledWork>(),
            work => work.GetType().Assembly == typeof(TayOs.News.NewsModule).Assembly);

        // Act
        await Task.WhenAll(schedule.RunOnceAsync(default), schedule.RunOnceAsync(default));

        // Assert
        await using var db = new OwnerContexts(host.Factory).CreateDbContext(owner.Id);
        var job = await db.Jobs.AsNoTracking().SingleAsync();
        Assert.True(job.ReplaySafe);
        using var payload = JsonDocument.Parse(job.Payload);
        Assert.Empty(payload.RootElement.GetProperty("OpmlListIds").EnumerateArray());
        Assert.Equal(new[] { alpha, beta }.Order(), payload.RootElement.GetProperty("SubscriptionIds")
            .EnumerateArray().Select(id => id.GetGuid()).Order());
        await using var otherDb = new OwnerContexts(host.Factory).CreateDbContext(other.Id);
        Assert.Empty(await otherDb.Jobs.ToListAsync());
    }
}
