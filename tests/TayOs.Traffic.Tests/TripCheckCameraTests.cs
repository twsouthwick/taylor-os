using System.Net;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Primitives;
using Microsoft.Extensions.Time.Testing;
using TayOs.Plugins;
using TayOs.Provider.TripCheck;
using TayOs.Services;
using Xunit;

namespace TayOs.Traffic.Tests;

[Trait("Category", "Unit")]
public sealed class TripCheckCameraTests
{
    private const string KeyHeader = "Ocp-Apim-Subscription-Key";
    private const string CoastalImage = "https://tripcheck.com/RoadCams/cams/coast.jpg";
    private static readonly string Fixture = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "tripcheck-inventory.xml"));
    private static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46];

    [Fact]
    public async Task MapsCamerasAndTrimmedRoutesFromOneInventoryForEveryOwner()
    {
        var upstream = new FixtureClients();
        await using var services = Build(upstream, " fixture-key ");
        var catalog = services.GetRequiredService<ITrafficCameraCatalog>();
        var user = new TestUser();

        Assert.Equal([new("I-5", "I-5", 1), new("US101", "US101", 1)], await catalog.ListGroupsAsync(user, default));
        var coast = new TrafficCameraListing("100", "Coastal Junction") { Location = new(44.61, -124.05) };
        Assert.Equal(coast, Assert.Single(await catalog.ListGroupAsync(new TestUser(), "US101", default)));
        Assert.Contains(coast, await catalog.ListLocatedAsync(user, default));
        Assert.Equal(coast, Assert.Single(await catalog.SearchAsync(user, " us101 ", default)));
        Assert.Null(await catalog.FindAsync(user, "102", default));

        var request = Assert.Single(upstream.InventoryRequests);
        Assert.Equal("https://api.odot.state.or.us/tripcheck/Cctv/Inventory", request.Url);
        Assert.Equal("fixture-key", request.Key);
    }

    [Theory]
    [InlineData("ftp://tripcheck.com/RoadCams/cams/coast.jpg")]
    [InlineData("https://tripcheck.com.partner.example/coast.jpg")]
    [InlineData("https://images.tripcheck.com/coast.jpg")]
    [InlineData("https://tripcheck.com:8080/coast.jpg")]
    [InlineData("https://someone@tripcheck.com/coast.jpg")]
    [InlineData("https://tripcheck.com/")]
    public async Task ExcludesUnapprovedSnapshotUrls(string url)
    {
        var upstream = new FixtureClients { Body = Fixture.Replace(CoastalImage, url, StringComparison.Ordinal) };
        await using var services = Build(upstream);

        var reader = services.GetRequiredService<ITrafficSnapshotReader>();
        Assert.Equal(TrafficSnapshot.NotListed, await reader.ReadAsync(new TestUser(cameraId: "100"), "100", default));
        Assert.Empty(upstream.ImageRequests);
    }

    [Theory]
    [InlineData("https://www.tripcheck.com/RoadCams/cams/coast.jpg", "https://www.tripcheck.com/RoadCams/cams/coast.jpg")]
    [InlineData("http://www.tripcheck.com/RoadCams/cams/coast.jpg", "https://www.tripcheck.com/RoadCams/cams/coast.jpg")]
    [InlineData("http://tripcheck.com/RoadCams/cams/coast.jpg", CoastalImage)]
    public async Task FetchesOdotSnapshotHostsOverHttps(string listed, string fetched)
    {
        var upstream = new FixtureClients { Body = Fixture.Replace(CoastalImage, listed, StringComparison.Ordinal) };
        await using var services = Build(upstream);

        var reader = services.GetRequiredService<ITrafficSnapshotReader>();
        Assert.Equal(TrafficSnapshotState.Available, (await reader.ReadAsync(new TestUser(cameraId: "100"), "100", default)).State);
        Assert.Equal(fetched, Assert.Single(upstream.ImageRequests).Url);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("   ", true)]
    [InlineData("fixture-key", false)]
    public async Task AKeyAndOwnerOptInAreBothRequired(string? key, bool optedIn)
    {
        var upstream = new FixtureClients();
        await using var services = Build(upstream, key);
        var catalog = services.GetRequiredService<ITrafficCameraCatalog>();
        Assert.True(catalog.Provider.RequiresSetup);
        Assert.Equal(new("tripcheck", !string.IsNullOrWhiteSpace(key)),
            Assert.Single(services.GetServices<IntegrationProviderHostSetting>()));

        var user = new TestUser(optedIn, "100");
        await Assert.ThrowsAsync<ProviderDisabledException>(() => catalog.ListGroupsAsync(user, default));
        var reader = services.GetRequiredService<ITrafficSnapshotReader>();
        await Assert.ThrowsAsync<ProviderDisabledException>(() => reader.ReadAsync(user, "100", default));
        Assert.Empty(upstream.InventoryRequests);
        Assert.Empty(upstream.ImageRequests);
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, "")]
    [InlineData(HttpStatusCode.OK, "<wrong-root/>")]
    public async Task AFailedRefreshKeepsLastGoodAndStillCountsAgainstTheDailyLimit(HttpStatusCode status, string body)
    {
        var clock = new FakeTimeProvider();
        var upstream = new FixtureClients();
        await using var services = Build(upstream, clock: clock);
        var catalog = services.GetRequiredService<ITrafficCameraCatalog>();
        var baseline = await catalog.ListGroupsAsync(new TestUser(), default);

        upstream.Status = status;
        upstream.Body = body;
        clock.Advance(TimeSpan.FromHours(24) - TimeSpan.FromSeconds(1));
        Assert.Equal(baseline, await catalog.ListGroupsAsync(new TestUser(), default));
        Assert.Single(upstream.InventoryRequests);
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(baseline, await catalog.ListGroupsAsync(new TestUser(), default));

        upstream.Status = HttpStatusCode.OK;
        upstream.Body = Fixture.Replace(" US101 ", "OR99", StringComparison.Ordinal);
        clock.Advance(TimeSpan.FromHours(24) - TimeSpan.FromSeconds(1));
        Assert.Equal(baseline, await catalog.ListGroupsAsync(new TestUser(), default));
        Assert.Equal(2, upstream.InventoryRequests.Count);
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Contains(await catalog.ListGroupsAsync(new TestUser(), default), group => group.Name == "OR99");
        Assert.Equal(3, upstream.InventoryRequests.Count);
    }

    [Fact]
    public async Task AStalledInventoryHasOneSharedDeadlineEvenIfItsFirstWaiterCancels()
    {
        var clock = new FakeTimeProvider();
        var upstream = new FixtureClients { Stall = true };
        await using var services = Build(upstream, clock: clock);
        var catalog = services.GetRequiredService<ITrafficCameraCatalog>();
        using var canceled = new CancellationTokenSource();
        var first = catalog.ListGroupsAsync(new TestUser(), canceled.Token);
        var second = catalog.ListGroupsAsync(new TestUser(), default);
        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        Assert.False(second.IsCompleted);

        clock.Advance(TimeSpan.FromSeconds(30));
        await Assert.ThrowsAsync<TrafficCatalogUnavailableException>(() => second.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Single(upstream.InventoryRequests);
    }

    [Fact]
    public async Task RejectsAnOversizedInventory()
    {
        var upstream = new FixtureClients { Body = Fixture + new string(' ', 8 * 1024 * 1024) };
        await using var services = Build(upstream);
        var catalog = services.GetRequiredService<ITrafficCameraCatalog>();
        await Assert.ThrowsAsync<TrafficCatalogUnavailableException>(() => catalog.ListGroupsAsync(new TestUser(), default));
    }

    [Fact]
    public async Task SavedSnapshotIsMirroredAndRevalidatedWithoutSendingTheSubscriptionKey()
    {
        var clock = new FakeTimeProvider();
        var upstream = new FixtureClients { LastModified = clock.GetUtcNow() };
        await using var services = Build(upstream, clock: clock);
        var reader = services.GetRequiredService<ITrafficSnapshotReader>();

        Assert.Equal(TrafficSnapshot.Unavailable, await reader.ReadAsync(new TestUser(), "100", default));
        Assert.Empty(upstream.InventoryRequests);
        var user = new TestUser(cameraId: "100");
        var snapshot = await reader.ReadAsync(user, "100", default);
        Assert.Equal(TrafficSnapshotState.Available, snapshot.State);
        Assert.Equal(upstream.LastModified, snapshot.CapturedAt);
        Assert.Contains("ODOT TripCheck", reader.Credit.Text);

        var cache = services.GetRequiredService<ICachedImageReader>();
        Assert.StartsWith(cache.RoutePrefix + "/", snapshot.ImageUrl);
        Assert.Equal(Jpeg, cache.Read(Guid.Parse(snapshot.ImageUrl!.Split('/')[^1]))?.Bytes.ToArray());

        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(snapshot, await reader.ReadAsync(user, "100", default));
        Assert.Collection(upstream.ImageRequests,
            first => Assert.Equal(new(CoastalImage, null, null, null), first),
            second => Assert.Equal(new(CoastalImage, null, "\"coast\"", upstream.LastModified), second));
    }

    private static ServiceProvider Build(FixtureClients upstream, string? key = "fixture-key", TimeProvider? clock = null)
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Configuration["Providers:tripcheck:ApiKey"] = key;
        builder.TayOs.AddTripCheck().AddTripCheck();
        builder.Services.AddLogging().AddSingleton<IHttpClientFactory>(upstream).AddSingleton(clock ?? TimeProvider.System);
        return builder.Services.BuildServiceProvider();
    }

    private sealed record Request(string Url, string? Key, string? Etag, DateTimeOffset? IfModifiedSince);

    private sealed class FixtureClients : IHttpClientFactory
    {
        public string Body { get; set; } = Fixture;
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        public bool Stall { get; init; }
        public DateTimeOffset LastModified { get; init; }
        public List<Request> InventoryRequests { get; } = [];
        public List<Request> ImageRequests { get; } = [];

        public HttpClient CreateClient(string name) => new(new Handler(this, name));

        private sealed class Handler(FixtureClients fixture, string client) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                var read = new Request(request.RequestUri!.AbsoluteUri,
                    request.Headers.TryGetValues(KeyHeader, out var keys) ? keys.Single() : null,
                    request.Headers.IfNoneMatch.SingleOrDefault()?.Tag, request.Headers.IfModifiedSince);
                if (client == "tripcheck-inventory")
                {
                    fixture.InventoryRequests.Add(read);
                    if (fixture.Stall)
                        await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                    return new(fixture.Status) { Content = new StringContent(fixture.Body) };
                }

                Assert.Equal("tripcheck-snapshots", client);
                fixture.ImageRequests.Add(read);
                if (read.Etag is not null)
                    return new(HttpStatusCode.NotModified);
                var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Jpeg) };
                response.Content.Headers.ContentType = new("image/jpeg");
                response.Content.Headers.LastModified = fixture.LastModified;
                response.Headers.ETag = new("\"coast\"");
                return response;
            }
        }
    }

    private sealed class TestUser(bool enabled = true, string? cameraId = null) : ITayOsUser
    {
        public Guid Id { get; } = Guid.NewGuid();
        public IFeatureCollection Features { get; } = new FeatureCollection
        {
            [typeof(IUserProviders)] = new Choices(enabled),
            [typeof(ITrafficCameras)] = new Saved(cameraId),
        };
        public IChangeToken ChangeToken => NullChangeToken.Singleton;
    }

    private sealed class Choices(bool enabled) : IUserProviders
    {
        public Task<bool> IsEnabledAsync(string providerId, CancellationToken ct) => Task.FromResult(enabled && providerId == "tripcheck");
        public Task<IReadOnlyList<IntegrationProviderChoice>> ListAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task SetEnabledAsync(string providerId, bool enabled, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class Saved(string? cameraId) : ITrafficCameras
    {
        public Task<IReadOnlyList<SavedTrafficCamera>> ListAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<SavedTrafficCamera>>(cameraId is null ? [] : [new(1, "tripcheck", cameraId, "Saved")]);
        public Task<(AddTrafficCameraResult Outcome, long? Id)> AddAsync(string source, TrafficCameraListing camera, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<bool> RemoveAsync(long id, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> ResumeAsync(long id, CancellationToken ct) => throw new NotSupportedException();
    }
}
