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
        var feed = new FakeFeed($"<rss version=\"2.0\"><channel>{items}</channel></rss>");
        var catalog = Catalog(feed);
        var user = new TestUser();

        var matches = await catalog.SearchAsync(user, "I-5", default);

        Assert.Equal(Enumerable.Range(1, 25).Select(index => index.ToString()), matches.Select(camera => camera.CameraId));
        var group = Assert.Single(await catalog.ListGroupsAsync(user, default));
        Assert.Equal(30, group.Count);
        var cameras = await catalog.ListGroupAsync(user, group.Id, default);
        Assert.Equal(Enumerable.Range(1, 30).Select(index => index.ToString()), cameras.Select(camera => camera.CameraId));
        Assert.Single(feed.Requests);
    }

    [Fact]
    public async Task BrowsingGroupsEveryCameraOnceInNumericRouteAndCatalogOrder()
    {
        string[] names = ["SR520 east", "US 97A at turn", "I-82 west", "I-5 Airport interchange", "SR 9 north",
            "WSF Airport terminal", "County AIRFIELD", "US 2 at junction", "Hyak Looking East", "sr 520 west",
            "US 97 at turn", "Regional Airport", "I-5 south", "US 97b ramp", "SR 520Connector"];
        var items = string.Concat(names.Select((name, index) =>
            $"<item><guid>{index}</guid><link>https://images.wsdot.wa.gov/{index}.jpg</link><title>{name}</title></item>"));
        var feed = new FakeFeed($"<rss version=\"2.0\"><channel>{items}</channel></rss>");
        var clock = new FakeTimeProvider();
        var catalog = Catalog(feed, clock);
        var user = new TestUser();

        var groups = await catalog.ListGroupsAsync(user, default);
        Assert.Equal(
            [("I-5", 2), ("I-82", 1), ("US 2", 1), ("US 97", 1), ("US 97A", 1), ("US 97B", 1),
                ("SR 9", 1), ("SR 520", 2), ("Washington State Ferries", 1), ("Airports", 2), ("Other", 2)],
            groups.Select(group => (group.Name, group.Count)));
        int[][] expected = [[3, 12], [2], [7], [10], [1], [13], [4], [0, 9], [5], [6, 11], [8, 14]];
        for (var index = 0; index < groups.Count; index++)
        {
            var group = groups[index];
            var cameras = await catalog.ListGroupAsync(user, group.Id, default);
            Assert.Equal(expected[index].Select(id => (id.ToString(), names[id])),
                cameras.Select(camera => (camera.CameraId, camera.Name)));
        }
        Assert.Empty(await catalog.ListGroupAsync(user, "not-a-group", default));
        Assert.Single(feed.Requests);

        feed.Body = Fixture;
        clock.Advance(TimeSpan.FromHours(24));
        var refreshed = await catalog.ListGroupsAsync(user, default);
        Assert.DoesNotContain(refreshed, group => group.Name == "I-5");
        Assert.Equal(2, feed.Requests.Count);
    }

    [Fact]
    public async Task AnEmptyQueryOrADisabledProviderMakesNoRequest()
    {
        var feed = new FakeFeed(Fixture);
        var catalog = Catalog(feed);

        Assert.Empty(await catalog.SearchAsync(new TestUser(), "   ", default));
        await Assert.ThrowsAsync<ProviderDisabledException>(() => catalog.SearchAsync(new TestUser(enabled: false), "I-90", default));
        await Assert.ThrowsAsync<ProviderDisabledException>(() => catalog.FindAsync(new TestUser(enabled: false), "8205", default));
        await Assert.ThrowsAsync<ProviderDisabledException>(() => catalog.ListGroupsAsync(new TestUser(enabled: false), default));
        await Assert.ThrowsAsync<ProviderDisabledException>(() => catalog.ListGroupAsync(new TestUser(enabled: false), "i-90", default));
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
    public async Task AStalledBodyTimesOutWithoutHoldingTheCatalog()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-26T08:00:00Z"));
        var feed = new FakeFeed(Fixture) { Stall = true };
        var catalog = Catalog(feed, clock);

        var search = catalog.SearchAsync(new TestUser(), "I-90", default);
        await feed.Stalled.Task.WaitAsync(TimeSpan.FromSeconds(10));
        clock.Advance(TimeSpan.FromSeconds(30));

        await Assert.ThrowsAsync<TrafficCatalogUnavailableException>(() => search.WaitAsync(TimeSpan.FromSeconds(10)));
        feed.Stall = false;
        clock.Advance(TimeSpan.FromMinutes(15));
        Assert.Equal(2, (await catalog.SearchAsync(new TestUser(), "I-90", default)).Count);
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
        public bool Stall { get; set; }
        public TaskCompletionSource Stalled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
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
                HttpContent content = feed.Stall ? new StreamContent(new StalledStream(feed.Stalled)) : new ByteArrayContent(body);
                return Task.FromResult(new HttpResponseMessage(feed.Status) { Content = content });
            }
        }
    }

    /// <summary>A body that never sends a byte until the read is cancelled.</summary>
    private sealed class StalledStream(TaskCompletionSource stalled) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            stalled.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return 0;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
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
