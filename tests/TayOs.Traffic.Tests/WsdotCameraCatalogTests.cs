using System.Net;
using System.Text;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Primitives;
using TayOs.Plugins;
using Microsoft.Extensions.Time.Testing;
using TayOs.Provider.Wsdot;
using TayOs.Services;
using Xunit;

namespace TayOs.Traffic.Tests;

[Trait("Category", "Unit")]
public sealed class WsdotCameraCatalogTests
{
    private static readonly string Fixture = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "cameras.xml"));

    [Fact]
    public async Task ListsOnlyValidCamerasWithAnHttpsWsdotSnapshot()
    {
        var feed = new FakeFeed(Fixture);
        var catalog = Catalog(feed);
        var user = new TestUser();

        var matches = await catalog.SearchAsync(user, "  i-90 ", default);

        Assert.Equal(
            [new("8205", "I-90 at MP 52: Snoqualmie Summit"), new("8206", "I-90 at MP 53.4: East Snoqualmie Summit")],
            matches);
        Assert.Equal(new("9000", "SR 520 @ MP 0.07: I-5 Interchange"), await catalog.FindAsync(user, "9000", default));
        foreach (var excluded in new[] { "9909", "9910", "9911", "9912", "9913", "9914", "9915", "9916", "bad id!" })
            Assert.Null(await catalog.FindAsync(user, excluded, default));
        Assert.Equal(["https://apps.wsdot.wa.gov/traffic/api/HighwayCameras/rss.aspx"], feed.Requests);
        Assert.Equal("wsdot-cameras", feed.Client);
    }

    [Theory]
    [InlineData("SR 520", "9000")]
    [InlineData("snoqualmie", "8205", "8206")]
    [InlineData("Pangborn")]
    [InlineData("track.jpg")]
    public async Task SearchMatchesNamesOnly(string query, params string[] expected)
    {
        var matches = await Catalog(new FakeFeed(Fixture)).SearchAsync(new TestUser(), query, default);

        Assert.Equal(expected, matches.Select(camera => camera.CameraId));
    }

    [Fact]
    public async Task SearchReturnsAtMostTwentyFiveMatches()
    {
        var items = string.Concat(Enumerable.Range(1, 30).Select(index =>
            $"<item><guid>{index}</guid><link>https://images.wsdot.wa.gov/cam/{index}.jpg</link><title>I-5 camera {index}</title></item>"));
        var catalog = Catalog(new FakeFeed($"<rss version=\"2.0\"><channel>{items}</channel></rss>"));

        var matches = await catalog.SearchAsync(new TestUser(), "I-5", default);

        Assert.Equal(Enumerable.Range(1, 25).Select(index => index.ToString()), matches.Select(camera => camera.CameraId));
    }

    [Fact]
    public async Task AnEmptyQueryOrADisabledProviderMakesNoRequest()
    {
        var feed = new FakeFeed(Fixture);
        var catalog = Catalog(feed);

        Assert.Empty(await catalog.SearchAsync(new TestUser(), "   ", default));
        await Assert.ThrowsAsync<ProviderDisabledException>(() => catalog.SearchAsync(new TestUser(enabled: false), "I-90", default));
        await Assert.ThrowsAsync<ProviderDisabledException>(() => catalog.FindAsync(new TestUser(enabled: false), "8205", default));
        Assert.Empty(feed.Requests);
        Assert.Equal("wsdot", catalog.Provider.Id);
    }

    [Fact]
    public async Task TheCatalogIsSharedAndRefreshedAtMostOnceADay()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-26T08:00:00Z"));
        var feed = new FakeFeed(Fixture);
        var catalog = Catalog(feed, clock);

        await catalog.SearchAsync(new TestUser(), "I-90", default);
        await catalog.FindAsync(new TestUser(), "8205", default);
        clock.Advance(TimeSpan.FromHours(23.9));
        await catalog.SearchAsync(new TestUser(), "I-90", default);
        Assert.Single(feed.Requests);

        clock.Advance(TimeSpan.FromHours(0.1));
        await catalog.SearchAsync(new TestUser(), "I-90", default);
        Assert.Equal(2, feed.Requests.Count);
    }

    [Fact]
    public async Task AFailedRefreshKeepsTheLastGoodCatalogAndWaitsBeforeRetrying()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-26T08:00:00Z"));
        var feed = new FakeFeed(Fixture);
        var catalog = Catalog(feed, clock);
        await catalog.SearchAsync(new TestUser(), "I-90", default);

        feed.Status = HttpStatusCode.InternalServerError;
        clock.Advance(TimeSpan.FromHours(25));
        Assert.Equal(2, (await catalog.SearchAsync(new TestUser(), "I-90", default)).Count);
        clock.Advance(TimeSpan.FromMinutes(14));
        Assert.NotNull(await catalog.FindAsync(new TestUser(), "8205", default));
        Assert.Equal(2, feed.Requests.Count);

        feed.Body = "<rss version=\"2.0\"><channel><item><guid>1</guid><link>https://images.wsdot.wa.gov/a.jpg</link><title>New camera</title></item></channel></rss>";
        feed.Status = HttpStatusCode.OK;
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Null(await catalog.FindAsync(new TestUser(), "8205", default));
        Assert.Equal(3, feed.Requests.Count);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, "<rss version=\"2.0\"><channel/></rss>")]
    [InlineData(HttpStatusCode.Found, "")]
    [InlineData(HttpStatusCode.OK, "not xml")]
    [InlineData(HttpStatusCode.OK, "<feed><item/></feed>")]
    [InlineData(HttpStatusCode.OK, "<rss version=\"2.0\"><channel><item><guid>1</guid><link>https://example.test/a.jpg</link><title>Elsewhere</title></item></channel></rss>")]
    [InlineData(HttpStatusCode.OK, "<!DOCTYPE rss [<!ENTITY x \"I-90\">]><rss version=\"2.0\"><channel><item><guid>1</guid><link>https://images.wsdot.wa.gov/a.jpg</link><title>&x;</title></item></channel></rss>")]
    public async Task WithoutAGoodCopyAFailedReadIsUnavailable(HttpStatusCode status, string body)
    {
        var catalog = Catalog(new FakeFeed(body) { Status = status });

        await Assert.ThrowsAsync<TrafficCatalogUnavailableException>(() => catalog.SearchAsync(new TestUser(), "I-90", default));
    }

    [Fact]
    public async Task AnOversizedFeedIsUnavailable()
    {
        var catalog = Catalog(new FakeFeed(Fixture) { Padding = 8 * 1024 * 1024 });

        await Assert.ThrowsAsync<TrafficCatalogUnavailableException>(() => catalog.SearchAsync(new TestUser(), "I-90", default));
    }

    private static ITrafficCameraCatalog Catalog(FakeFeed feed, TimeProvider? clock = null)
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.TayOs.AddTraffic().AddWsdot();
        builder.Services.AddLogging().AddSingleton<IHttpClientFactory>(feed).AddSingleton(clock ?? TimeProvider.System);
        return builder.Services.BuildServiceProvider().GetRequiredService<ITrafficCameraCatalog>();
    }

    private sealed class FakeFeed(string body) : IHttpClientFactory
    {
        public string Body { get; set; } = body;
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        public int Padding { get; init; }
        public string? Client { get; private set; }
        public List<string> Requests { get; } = [];

        public HttpClient CreateClient(string name)
        {
            Client = name;
            return new(new Handler(this));
        }

        private sealed class Handler(FakeFeed feed) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                feed.Requests.Add(request.RequestUri!.AbsoluteUri);
                var body = Encoding.ASCII.GetBytes(feed.Body + new string(' ', feed.Padding));
                return Task.FromResult(new HttpResponseMessage(feed.Status) { Content = new ByteArrayContent(body) });
            }
        }
    }

    private sealed class TestUser(bool enabled = true) : ITayOsUser
    {
        public Guid Id { get; } = Guid.NewGuid();
        public IFeatureCollection Features { get; } = new FeatureCollection { [typeof(IUserProviders)] = new Choices(enabled) };
        public IChangeToken ChangeToken => NullChangeToken.Singleton;
    }

    private sealed class Choices(bool enabled) : IUserProviders
    {
        public Task<bool> IsEnabledAsync(string providerId, CancellationToken ct) => Task.FromResult(enabled && providerId == "wsdot");
        public Task<IReadOnlyList<IntegrationProviderChoice>> ListAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task SetEnabledAsync(string providerId, bool enabled, CancellationToken ct) => throw new NotSupportedException();
    }
}
