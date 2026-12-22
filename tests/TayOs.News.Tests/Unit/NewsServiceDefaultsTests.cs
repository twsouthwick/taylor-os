using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Time.Testing;
using TayOs.ServiceDefaults;
using Xunit;

namespace TayOs.Tests;

/// <summary>The News fetcher under the host's service defaults, which must not add their own retries to its client.</summary>
[Trait("Category", "Unit")]
public sealed class NewsServiceDefaultsTests
{
    [Fact]
    public async Task PublicNewsUsesItsFactoryClientAndLeavesRetryAfterToTheFetcher()
    {
        var builder = CreateBuilder();
        builder.AddServiceDefaults();
        var time = new FakeTimeProvider();
        builder.Services.AddSingleton<TimeProvider>(time);
        builder.Services.AddNewsFetching();
        var requests = 0;
        builder.Services.AddHttpClient(PublicHttpFetcher.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => new StubTransport(request =>
            {
                requests++;
                Assert.Equal("https://publisher.example.test/robots.txt", request.RequestUri!.AbsoluteUri);
                return new(HttpStatusCode.ServiceUnavailable)
                {
                    Headers = { RetryAfter = new(TimeSpan.FromMinutes(2)) }
                };
            }));
        await using var app = builder.Build();
        var fetcher = app.Services.GetRequiredService<PublicHttpFetcher>();
        var feed = new Uri("https://publisher.example.test/feed");

        var failure = await Assert.ThrowsAsync<FeedInputException>(() => fetcher.FetchAsync(feed, default));
        Assert.Contains("crawl policy could not be checked (HTTP 503)", failure.Message);
        time.Advance(TimeSpan.FromSeconds(1));
        var backedOff = await Assert.ThrowsAsync<FeedInputException>(() => fetcher.FetchAsync(feed, default));

        Assert.Contains("requested a pause", backedOff.Message);
        Assert.Equal(1, requests);
    }

    private static WebApplicationBuilder CreateBuilder()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.WebHost.UseTestServer();
        builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"] = null;
        return builder;
    }

    private sealed class StubTransport(Func<HttpRequestMessage, HttpResponseMessage> response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(response(request));
    }
}
