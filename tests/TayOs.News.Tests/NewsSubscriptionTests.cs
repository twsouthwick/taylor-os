using System.Net;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests;

[Collection(AppHostCollection.Name)]
public sealed class NewsSubscriptionTests(PostgresFixture postgres)
{
    private const string Feed = "https://feeds.example/feed.xml";

    private const string RssFixture = """
        <rss version="2.0"><channel><title>Synthetic feed</title><link>https://publisher.example/</link><description>Fixture</description></channel></rss>
        """;

    [PostgresFact]
    public async Task ConcurrentAddsOfOneCanonicalAddressFollowItOnceForThatOwnerOnly()
    {
        // Arrange
        await using var host = await NewsPostgresHost.CreateAsync(postgres);
        host.Respond = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(RssFixture) };
        var alice = await host.OpenAsync("alice");
        var bob = await host.OpenAsync("bob");

        // Act
        var concurrent = await Task.WhenAll(alice.News.Subscriptions.AddAsync(Feed),
            alice.News.Subscriptions.AddAsync("HTTPS://feeds.example:443/feed.xml#fragment"));

        // Assert
        var savedId = Assert.Single(concurrent, result => result is not null);
        Assert.Equal(savedId, Assert.Single(await alice.News.Subscriptions.ListAsync()).Id);
        Assert.Empty(await bob.News.Subscriptions.ListAsync());
    }
}
