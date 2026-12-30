using System.Net;
using TayOs.News.Tests;
using TayOs.ServiceDefaults;
using TayOs.Services.News;
using Xunit;

namespace TayOs.Tests;

/// <summary>News's fetching under the host's service defaults, which must not add their own retries to its client.</summary>
[Trait("Category", "Unit")]
public sealed class NewsServiceDefaultsTests
{
    [Fact]
    public async Task PublicNewsLeavesRetryAfterToItsFetcherUnderTheServiceDefaults()
    {
        // Arrange
        var requests = 0;
        await using var test = new NewsSourceTestHost(request =>
        {
            requests++;
            Assert.Equal("https://publisher.example.test/robots.txt", request.RequestUri!.AbsoluteUri);
            return new(HttpStatusCode.ServiceUnavailable) { Headers = { RetryAfter = new(TimeSpan.FromMinutes(2)) } };
        }, configure: tayOs =>
        {
            tayOs.Builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"] = null;
            tayOs.Builder.AddServiceDefaults();
        }, robots: true);
        var (user, _) = await test.OpenAsync();
        const string feed = "https://publisher.example.test/feed";
        var failure = await Assert.ThrowsAsync<FeedInputException>(() => user.News.FeedValidator.ValidateFeedAsync(feed, default));
        test.Clock.Advance(TimeSpan.FromSeconds(1));

        // Act
        var backedOff = await Assert.ThrowsAsync<FeedInputException>(() => user.News.FeedValidator.ValidateFeedAsync(feed, default));

        // Assert
        Assert.Contains("crawl policy could not be checked (HTTP 503)", failure.Message);
        Assert.Contains("requested a pause", backedOff.Message);
        Assert.Equal(1, requests);
    }
}
