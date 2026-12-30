using System.Net;
using Microsoft.Extensions.DependencyInjection;
using TayOs.Data;
using TayOs.Services;
using TayOs.Services.News;
using TayOs.Tests.Fakes;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests;

[Collection(AppHostCollection.Name)]
public sealed class NewsSubscriptionTests(PostgresFixture postgres)
{
    private const string Feed = "https://feeds.example/feed.xml";

    [PostgresFact]
    public async Task ConcurrentAddsOfOneCanonicalAddressFollowItOnceForThatOwnerOnly()
    {
        // Arrange
        await using var database = await postgres.CreateNewsMigratedAsync();
        using var fetcher = CreateFetcher();
        var factory = database.CreateNewsContextFactory();
        await using var services = NewsRefreshTests.JobServices(factory, fetcher).BuildServiceProvider();
        var owners = new AppUserStore(factory, TimeProvider.System);
        var alice = await owners.ResolveAsync("https://login.example.test", "alice", null, default);
        var bob = await owners.ResolveAsync("https://login.example.test", "bob", null, default);
        await using var aliceUser = await services.OpenNewsUserAsync(alice);
        await using var bobUser = await services.OpenNewsUserAsync(bob);

        // Act
        var concurrent = await Task.WhenAll(aliceUser.News.Subscriptions.AddAsync(Feed),
            aliceUser.News.Subscriptions.AddAsync("HTTPS://feeds.example:443/feed.xml#fragment"));

        // Assert
        var savedId = Assert.Single(concurrent, result => result is not null);
        Assert.Equal(savedId, Assert.Single(await aliceUser.News.Subscriptions.ListAsync()).Id);
        Assert.Empty(await bobUser.News.Subscriptions.ListAsync());
    }

    private const string RssFixture = """
        <rss version="2.0"><channel><title>Synthetic feed</title><link>https://publisher.example/</link><description>Fixture</description></channel></rss>
        """;

    private static PublicHttpFetcher CreateFetcher() => NewsFeedTests.FakeFetcher(_ => new HttpResponseMessage(HttpStatusCode.OK)
    {
        Content = new StringContent(RssFixture)
    });
}
