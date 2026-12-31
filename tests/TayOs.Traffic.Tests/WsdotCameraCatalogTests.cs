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
using TayOs.Traffic;
using Xunit;
using TayOs.Testing.Fakes;

namespace TayOs.Traffic.Tests;

[Trait("Category", "Unit")]
public sealed class WsdotCameraCatalogTests
{
    private static readonly string Fixture = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "cameras.xml"));
    private static readonly string LocationsFixture = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "camera-locations.kml"));
    private const string LocationsUrl = "https://wsdot.wa.gov/traffic/api/HighwayCameras/kml.aspx";

    [Fact]
    public async Task LocationsJoinByIdOnlyToCamerasListedByRss()
    {
        // Arrange
        var feed = new FakeFeed(Fixture);
        var catalog = Catalog(feed);
        var user = new TestUser();

        // Act
        var located = await catalog.ListLocatedAsync(user, default);

        // Assert
        Assert.Equal([
            new("8205", "I-90 at MP 52: Snoqualmie Summit") { Location = new(47.42234, -121.41025) },
            new("8206", "I-90 at MP 53.4: East Snoqualmie Summit") { Location = new(47.43, -121.40) },
        ], located);
        Assert.Collection(feed.Requests, rss => Assert.EndsWith("/rss.aspx", rss), kml => Assert.Equal(LocationsUrl, kml));
    }

    [Theory]
    [InlineData("not-a-number,47")]
    [InlineData("-121,91")]
    [InlineData("181,47")]
    [InlineData("-121,NaN")]
    [InlineData("-121,47 -120,48")]
    public async Task APlacemarkWithoutValidCoordinatesDoesNotAffectOtherLocations(string coordinates)
    {
        // Arrange
        var feed = new FakeFeed(Fixture)
        {
            LocationsBody = LocationsFixture.Replace("-121.40,47.43,0", coordinates, StringComparison.Ordinal),
        };
        var catalog = Catalog(feed);
        var user = new TestUser();

        // Act
        var located = await catalog.ListLocatedAsync(user, default);

        // Assert
        Assert.Equal("8205", Assert.Single(located).CameraId);
    }

    [Fact]
    public async Task ACameraWithoutAMatchingPlacemarkIsStillListedWithoutALocation()
    {
        // Arrange
        var catalog = Catalog(new FakeFeed(Fixture));

        // Act
        var camera = await catalog.FindAsync(new TestUser(), "9000", default);

        // Assert
        Assert.Equal(new("9000", "SR 520 @ MP 0.07: I-5 Interchange"), camera);
        Assert.Null(camera?.Location);
    }

    [Theory]
    [InlineData("not-a-number,47")]
    [InlineData("-121,91")]
    [InlineData("181,47")]
    [InlineData("-121,NaN")]
    [InlineData("-121,47 -120,48")]
    public async Task ACameraWithAnInvalidPlacemarkCanStillBeFound(string coordinates)
    {
        // Arrange
        var feed = new FakeFeed(Fixture)
        {
            LocationsBody = LocationsFixture.Replace("-121.40,47.43,0", coordinates, StringComparison.Ordinal),
        };
        var catalog = Catalog(feed);
        var user = new TestUser();
        await catalog.ListLocatedAsync(user, default);

        // Act
        var camera = await catalog.FindAsync(user, "8206", default);

        // Assert
        Assert.NotNull(camera);
    }

    public static TheoryData<HttpStatusCode, string> UnavailableKml => new()
    {
        { HttpStatusCode.ServiceUnavailable, "" },
        { HttpStatusCode.Found, "" },
        { HttpStatusCode.OK, "<html/>" },
        { HttpStatusCode.OK, "<kml/>" },
        { HttpStatusCode.OK, "<!DOCTYPE kml [<!ENTITY x '-121,47'>]><kml><Placemark id='ID 8205'><Point><coordinates>&x;</coordinates></Point></Placemark></kml>" },
    };

    [Theory]
    [MemberData(nameof(UnavailableKml))]
    public async Task AnUnavailableKmlPreventsListingLocatedCameras(HttpStatusCode status, string body)
    {
        // Arrange
        var catalog = Catalog(new FakeFeed(Fixture) { LocationsStatus = status, LocationsBody = body });
        var user = new TestUser();

        // Act & Assert
        await Assert.ThrowsAsync<TrafficCatalogUnavailableException>(() => catalog.ListLocatedAsync(user, default));
    }

    [Theory]
    [MemberData(nameof(UnavailableKml))]
    public async Task AnUnavailableKmlDoesNotBreakSearch(HttpStatusCode status, string body)
    {
        // Arrange
        var catalog = Catalog(new FakeFeed(Fixture) { LocationsStatus = status, LocationsBody = body });
        var user = new TestUser();
        await Assert.ThrowsAsync<TrafficCatalogUnavailableException>(() => catalog.ListLocatedAsync(user, default));

        // Act
        var cameras = await catalog.SearchAsync(user, "I-90", default);

        // Assert
        Assert.Equal(2, cameras.Count);
    }

    [Theory]
    [MemberData(nameof(UnavailableKml))]
    public async Task AnUnavailableKmlDoesNotBreakBrowsing(HttpStatusCode status, string body)
    {
        // Arrange
        var catalog = Catalog(new FakeFeed(Fixture) { LocationsStatus = status, LocationsBody = body });
        var user = new TestUser();
        await Assert.ThrowsAsync<TrafficCatalogUnavailableException>(() => catalog.ListLocatedAsync(user, default));

        // Act
        var cameras = await catalog.ListGroupAsync(user, "i-90", default);

        // Assert
        Assert.Equal(2, cameras.Count);
    }

    [Fact]
    public async Task LocationsAreSharedAcrossOwnersForADay()
    {
        // Arrange
        var clock = new FakeTimeProvider();
        var feed = new FakeFeed(Fixture);
        var catalog = Catalog(feed, clock);
        var initial = await catalog.ListLocatedAsync(new TestUser(), default);
        clock.Advance(TimeSpan.FromDays(1) - TimeSpan.FromSeconds(1));

        // Act
        var cached = await catalog.ListLocatedAsync(new TestUser(), default);

        // Assert
        Assert.Equal(initial, cached);
        Assert.Single(feed.Requests, url => url == LocationsUrl);
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, "")]
    [InlineData(HttpStatusCode.OK, "<kml><Placemark id='ID 8205'><Point><coordinates>-121,92</coordinates></Point></Placemark></kml>")]
    public async Task AFailedLocationRefreshKeepsTheLastGoodCopy(HttpStatusCode status, string body)
    {
        // Arrange
        var clock = new FakeTimeProvider();
        var feed = new FakeFeed(Fixture);
        var catalog = Catalog(feed, clock);
        var initial = await catalog.ListLocatedAsync(new TestUser(), default);

        feed.LocationsStatus = status;
        feed.LocationsBody = body;
        clock.Advance(TimeSpan.FromDays(1));

        // Act
        var cached = await catalog.ListLocatedAsync(new TestUser(), default);

        // Assert
        Assert.Equal(initial, cached);
        Assert.Equal(2, feed.Requests.Count(url => url == LocationsUrl));
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, "", 14, 47.42234, 2)]
    [InlineData(HttpStatusCode.ServiceUnavailable, "", 15, 47.44, 3)]
    [InlineData(HttpStatusCode.OK, "<kml><Placemark id='ID 8205'><Point><coordinates>-121,92</coordinates></Point></Placemark></kml>", 14, 47.42234, 2)]
    [InlineData(HttpStatusCode.OK, "<kml><Placemark id='ID 8205'><Point><coordinates>-121,92</coordinates></Point></Placemark></kml>", 15, 47.44, 3)]
    public async Task LocationsRetryAFailedRefreshAfterFifteenMinutes(
        HttpStatusCode status, string body, int minutes, double latitude, int requests)
    {
        // Arrange
        var clock = new FakeTimeProvider();
        var feed = new FakeFeed(Fixture);
        var catalog = Catalog(feed, clock);
        await catalog.ListLocatedAsync(new TestUser(), default);
        feed.LocationsStatus = status;
        feed.LocationsBody = body;
        clock.Advance(TimeSpan.FromDays(1));
        await catalog.ListLocatedAsync(new TestUser(), default);

        feed.LocationsStatus = HttpStatusCode.OK;
        feed.LocationsBody = LocationsFixture.Replace("47.42234", "47.44", StringComparison.Ordinal);
        clock.Advance(TimeSpan.FromMinutes(minutes));

        // Act
        var refreshed = await catalog.ListLocatedAsync(new TestUser(), default);

        // Assert
        Assert.Equal(new TrafficCameraLocation(latitude, -121.41025), refreshed[0].Location);
        Assert.Equal(new TrafficCameraLocation(47.43, -121.40), refreshed[1].Location);
        Assert.Equal(requests, feed.Requests.Count(url => url == LocationsUrl));
    }

    [Fact]
    public async Task SearchTrimsTheQueryAndFindsCamerasWithAnHttpsWsdotSnapshot()
    {
        // Arrange
        var feed = new FakeFeed(Fixture);
        var catalog = Catalog(feed);
        var user = new TestUser();

        // Act
        var matches = await catalog.SearchAsync(user, "  i-90 ", default);

        // Assert
        Assert.Equal(
            [new("8205", "I-90 at MP 52: Snoqualmie Summit"), new("8206", "I-90 at MP 53.4: East Snoqualmie Summit")],
            matches);
        Assert.Equal(["https://apps.wsdot.wa.gov/traffic/api/HighwayCameras/rss.aspx"], feed.Requests);
        Assert.Equal("wsdot-cameras", feed.Client);
    }

    [Theory]
    [InlineData("9909")]
    [InlineData("9910")]
    [InlineData("9911")]
    [InlineData("9912")]
    [InlineData("9913")]
    [InlineData("9914")]
    [InlineData("9915")]
    [InlineData("9916")]
    [InlineData("bad id!")]
    public async Task LookupExcludesInvalidCameras(string id)
    {
        // Arrange
        var catalog = Catalog(new FakeFeed(Fixture));

        // Act
        var camera = await catalog.FindAsync(new TestUser(), id, default);

        // Assert
        Assert.Null(camera);
    }

    [Theory]
    [InlineData("SR 520", "9000")]
    [InlineData("snoqualmie", "8205", "8206")]
    [InlineData("Pangborn")]
    [InlineData("track.jpg")]
    public async Task SearchMatchesNamesOnly(string query, params string[] expected)
    {
        // Arrange
        var catalog = Catalog(new FakeFeed(Fixture));

        // Act
        var matches = await catalog.SearchAsync(new TestUser(), query, default);

        // Assert
        Assert.Equal(expected, matches.Select(camera => camera.CameraId));
    }

    [Fact]
    public async Task SearchReturnsAtMostTwentyFiveMatches()
    {
        // Arrange
        var catalog = Catalog(new FakeFeed(CameraFeed(Enumerable.Range(1, 30).Select(id => (id, $"I-5 camera {id}")))));
        var user = new TestUser();

        // Act
        var matches = await catalog.SearchAsync(user, "I-5", default);

        // Assert
        Assert.Equal(Enumerable.Range(1, 25).Select(index => index.ToString()), matches.Select(camera => camera.CameraId));
    }

    [Fact]
    public async Task BrowsingIsNotLimitedToTwentyFiveCameras()
    {
        // Arrange
        var feed = new FakeFeed(CameraFeed(Enumerable.Range(1, 30).Select(id => (id, $"I-5 camera {id}"))));
        var catalog = Catalog(feed);
        var user = new TestUser();
        var group = Assert.Single(await catalog.ListGroupsAsync(user, default));

        // Act
        var cameras = await catalog.ListGroupAsync(user, group.Id, default);

        // Assert
        Assert.Equal(30, group.Count);
        Assert.Equal(Enumerable.Range(1, 30).Select(index => index.ToString()), cameras.Select(camera => camera.CameraId));
        Assert.Single(feed.Requests);
    }

    [Fact]
    public async Task BrowsingListsGroupsInNumericRouteOrder()
    {
        // Arrange
        var feed = new FakeFeed(CameraFeed(BrowseNames.Select((name, id) => (id, name))));
        var catalog = Catalog(feed);

        // Act
        var groups = await catalog.ListGroupsAsync(new TestUser(), default);

        // Assert
        Assert.Equal(
            [("I-5", 2), ("I-82", 1), ("US 2", 1), ("US 97", 1), ("US 97A", 1), ("US 97B", 1),
                ("SR 9", 1), ("SR 520", 2), ("Washington State Ferries", 1), ("Airports", 2), ("Other", 2)],
            groups.Select(group => (group.Name, group.Count)));
        Assert.Single(feed.Requests);
    }

    [Theory]
    [InlineData("I-5", 3, 12)]
    [InlineData("I-82", 2)]
    [InlineData("US 2", 7)]
    [InlineData("US 97", 10)]
    [InlineData("US 97A", 1)]
    [InlineData("US 97B", 13)]
    [InlineData("SR 9", 4)]
    [InlineData("SR 520", 0, 9)]
    [InlineData("Washington State Ferries", 5)]
    [InlineData("Airports", 6, 11)]
    [InlineData("Other", 8, 14)]
    public async Task AGroupListsItsCamerasInCatalogOrder(string name, params int[] expected)
    {
        // Arrange
        var feed = new FakeFeed(CameraFeed(BrowseNames.Select((camera, id) => (id, camera))));
        var catalog = Catalog(feed);
        var user = new TestUser();
        var groups = await catalog.ListGroupsAsync(user, default);
        var group = Assert.Single(groups, group => group.Name == name);

        // Act
        var cameras = await catalog.ListGroupAsync(user, group.Id, default);

        // Assert
        Assert.Equal(expected.Select(id => (id.ToString(), BrowseNames[id])),
            cameras.Select(camera => (camera.CameraId, camera.Name)));
        Assert.Single(feed.Requests);
    }

    [Fact]
    public async Task BrowsingAnUnknownGroupReturnsNoCameras()
    {
        // Arrange
        var catalog = Catalog(new FakeFeed(Fixture));

        // Act
        var cameras = await catalog.ListGroupAsync(new TestUser(), "not-a-group", default);

        // Assert
        Assert.Empty(cameras);
    }

    [Fact]
    public async Task RefreshedCatalogReplacesThePreviousBrowseGroups()
    {
        // Arrange
        var feed = new FakeFeed(CameraFeed([(1, "I-5 Airport interchange")]));
        var clock = new FakeTimeProvider();
        var catalog = Catalog(feed, clock);
        var user = new TestUser();
        await catalog.ListGroupsAsync(user, default);
        feed.Body = Fixture;
        clock.Advance(TimeSpan.FromHours(24));

        // Act
        var refreshed = await catalog.ListGroupsAsync(user, default);

        // Assert
        Assert.DoesNotContain(refreshed, group => group.Name == "I-5");
        Assert.Equal(2, feed.Requests.Count);
    }

    [Fact]
    public async Task AnEmptyQueryMakesNoRequest()
    {
        // Arrange
        var feed = new FakeFeed(Fixture);
        var catalog = Catalog(feed);

        // Act
        var results = await catalog.SearchAsync(new TestUser(), "   ", default);

        // Assert
        Assert.Empty(results);
        Assert.Empty(feed.Requests);
        Assert.Equal("wsdot", catalog.Provider.Id);
    }

    [Theory]
    [InlineData("search")]
    [InlineData("find")]
    [InlineData("groups")]
    [InlineData("group")]
    [InlineData("located")]
    public async Task ADisabledProviderRejectsCatalogReadsWithoutARequest(string operation)
    {
        // Arrange
        var feed = new FakeFeed(Fixture);
        var catalog = Catalog(feed);
        var user = new TestUser(enabled: false);
        Func<Task> read = operation switch
        {
            "search" => () => catalog.SearchAsync(user, "I-90", default),
            "find" => () => catalog.FindAsync(user, "8205", default),
            "groups" => () => catalog.ListGroupsAsync(user, default),
            "group" => () => catalog.ListGroupAsync(user, "i-90", default),
            "located" => () => catalog.ListLocatedAsync(user, default),
            _ => throw new ArgumentOutOfRangeException(nameof(operation)),
        };

        // Act
        var error = await Record.ExceptionAsync(read);

        // Assert
        Assert.IsType<ProviderDisabledException>(error);
        Assert.Empty(feed.Requests);
    }

    [Theory]
    [InlineData(23.9, 1)]
    [InlineData(24, 2)]
    public async Task TheCatalogIsSharedAcrossOwnersAndExpiresAfterADay(double hours, int requests)
    {
        // Arrange
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-26T08:00:00Z"));
        var feed = new FakeFeed(Fixture);
        var catalog = Catalog(feed, clock);

        await catalog.SearchAsync(new TestUser(), "I-90", default);
        clock.Advance(TimeSpan.FromHours(hours));

        // Act
        await catalog.SearchAsync(new TestUser(), "I-90", default);

        // Assert
        Assert.Equal(requests, feed.Requests.Count);
    }

    [Fact]
    public async Task AFailedRefreshKeepsTheLastGoodCatalog()
    {
        // Arrange
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-26T08:00:00Z"));
        var feed = new FakeFeed(Fixture);
        var catalog = Catalog(feed, clock);
        await catalog.SearchAsync(new TestUser(), "I-90", default);

        feed.Status = HttpStatusCode.InternalServerError;
        clock.Advance(TimeSpan.FromHours(25));

        // Act
        var cameras = await catalog.SearchAsync(new TestUser(), "I-90", default);

        // Assert
        Assert.Equal(2, cameras.Count);
        Assert.Equal(2, feed.Requests.Count);
    }

    [Theory]
    [InlineData(14, 2)]
    [InlineData(15, 3)]
    public async Task TheCatalogRetriesAFailedRefreshAfterFifteenMinutes(int minutes, int requests)
    {
        // Arrange
        var clock = new FakeTimeProvider();
        var feed = new FakeFeed(Fixture);
        var catalog = Catalog(feed, clock);
        await catalog.SearchAsync(new TestUser(), "I-90", default);
        feed.Status = HttpStatusCode.InternalServerError;
        clock.Advance(TimeSpan.FromHours(25));
        await catalog.SearchAsync(new TestUser(), "I-90", default);
        feed.Body = "<rss version=\"2.0\"><channel><item><guid>1</guid><link>https://images.wsdot.wa.gov/a.jpg</link><title>New camera</title></item></channel></rss>";
        feed.Status = HttpStatusCode.OK;
        clock.Advance(TimeSpan.FromMinutes(minutes));

        // Act
        var camera = await catalog.FindAsync(new TestUser(), "8205", default);

        // Assert
        Assert.Equal(minutes < 15 ? "8205" : null, camera?.CameraId);
        Assert.Equal(requests, feed.Requests.Count);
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
        // Arrange
        var catalog = Catalog(new FakeFeed(body) { Status = status });

        // Act & Assert
        await Assert.ThrowsAsync<TrafficCatalogUnavailableException>(() => catalog.SearchAsync(new TestUser(), "I-90", default));
    }

    [Fact]
    public async Task AStalledBodyTimesOut()
    {
        // Arrange
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-26T08:00:00Z"));
        var feed = new FakeFeed(Fixture) { Stall = true };
        var catalog = Catalog(feed, clock);

        var search = catalog.SearchAsync(new TestUser(), "I-90", default);
        await feed.Stalled.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Act
        clock.Advance(TimeSpan.FromSeconds(30));

        // Assert
        await Assert.ThrowsAsync<TrafficCatalogUnavailableException>(() => search.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task AStalledBodyDoesNotPreventALaterRefresh()
    {
        // Arrange
        var clock = new FakeTimeProvider();
        var feed = new FakeFeed(Fixture) { Stall = true };
        var catalog = Catalog(feed, clock);
        var search = catalog.SearchAsync(new TestUser(), "I-90", default);
        await feed.Stalled.Task.WaitAsync(TimeSpan.FromSeconds(10));
        clock.Advance(TimeSpan.FromSeconds(30));
        await Assert.ThrowsAsync<TrafficCatalogUnavailableException>(() => search.WaitAsync(TimeSpan.FromSeconds(10)));
        feed.Stall = false;
        clock.Advance(TimeSpan.FromMinutes(15));

        // Act
        var cameras = await catalog.SearchAsync(new TestUser(), "I-90", default);

        // Assert
        Assert.Equal(2, cameras.Count);
    }

    [Fact]
    public async Task AnOversizedFeedIsUnavailable()
    {
        // Arrange
        var catalog = Catalog(new FakeFeed(Fixture) { Padding = 8 * 1024 * 1024 });

        // Act & Assert
        await Assert.ThrowsAsync<TrafficCatalogUnavailableException>(() => catalog.SearchAsync(new TestUser(), "I-90", default));
    }

    private static readonly string[] BrowseNames = ["SR520 east", "US 97A at turn", "I-82 west", "I-5 Airport interchange",
        "SR 9 north", "WSF Airport terminal", "County AIRFIELD", "US 2 at junction", "Hyak Looking East", "sr 520 west",
        "US 97 at turn", "Regional Airport", "I-5 south", "US 97b ramp", "SR 520Connector"];

    private static string CameraFeed(IEnumerable<(int Id, string Name)> cameras) =>
        "<rss version=\"2.0\"><channel>" + string.Concat(cameras.Select(camera =>
            $"<item><guid>{camera.Id}</guid><link>https://images.wsdot.wa.gov/cam/{camera.Id}.jpg</link><title>{camera.Name}</title></item>"))
        + "</channel></rss>";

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
        public string LocationsBody { get; set; } = LocationsFixture;
        public HttpStatusCode LocationsStatus { get; set; } = HttpStatusCode.OK;
        public int Padding { get; init; }
        public bool Stall { get; set; }
        public TaskCompletionSource Stalled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string? Client { get; private set; }
        public List<string> Requests { get; } = [];

        public HttpClient CreateClient(string name)
        {
            Client = name;
            return new(CreateHandler(this));
        }

        private static ScriptedHttpHandler CreateHandler(FakeFeed feed) => new((request, ct) =>
        {
            var url = request.RequestUri!.AbsoluteUri;
            feed.Requests.Add(url);
            if (url == LocationsUrl)
                return Task.FromResult(new HttpResponseMessage(feed.LocationsStatus) { Content = new StringContent(feed.LocationsBody) });
            var body = Encoding.ASCII.GetBytes(feed.Body + new string(' ', feed.Padding));
            HttpContent content = feed.Stall ? new StreamContent(new StalledStream(feed.Stalled)) : new ByteArrayContent(body);
            return Task.FromResult(new HttpResponseMessage(feed.Status) { Content = content });
        });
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
