using System.Net;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Primitives;
using Microsoft.Extensions.Time.Testing;
using TayOs.Plugins;
using TayOs.Provider.TripCheck;
using TayOs.Services;
using Xunit;
using TayOs.Testing.Fakes;

namespace TayOs.Traffic.Tests;

[Trait("Category", "Unit")]
public sealed class TripCheckCameraTests
{
    private const string KeyHeader = "Ocp-Apim-Subscription-Key";
    private const string CoastalImage = "https://tripcheck.com/RoadCams/cams/coast.jpg";
    private const string CameraId = "100";
    private static readonly string Fixture = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "tripcheck-inventory.xml"));
    private static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46];

    [Fact]
    public async Task ListsCameraGroupsByTrimmedRoute()
    {
        // Arrange
        var upstream = new FixtureClients();
        await using var host = Build(upstream, " fixture-key ");
        var catalog = host.Services.GetRequiredService<ITrafficCameraCatalog>();
        var user = new TestUser();

        // Act
        var groups = await catalog.ListGroupsAsync(user, default);

        // Assert
        Assert.Equal([new("I-5", "I-5", 1), new("US101", "US101", 1)], groups);
        var request = Assert.Single(upstream.InventoryRequests);
        Assert.Equal("https://api.odot.state.or.us/tripcheck/Cctv/Inventory", request.Url);
        Assert.Equal("fixture-key", request.Key);
    }

    [Fact]
    public async Task ListsACamerasRouteGroupFromTheSameInventoryForAnotherOwner()
    {
        // Arrange
        var upstream = new FixtureClients();
        await using var host = Build(upstream);
        var catalog = host.Services.GetRequiredService<ITrafficCameraCatalog>();
        await catalog.ListGroupsAsync(new TestUser(), default);
        var otherOwner = new TestUser();

        // Act
        var cameras = await catalog.ListGroupAsync(otherOwner, "US101", default);

        // Assert
        Assert.Equal(CoastalCamera(), Assert.Single(cameras));
        Assert.Single(upstream.InventoryRequests);
    }

    [Fact]
    public async Task MapsInventoryCoordinatesToLocatedCameras()
    {
        // Arrange
        await using var host = Build(new FixtureClients());
        var catalog = host.Services.GetRequiredService<ITrafficCameraCatalog>();
        var user = new TestUser();

        // Act
        var cameras = await catalog.ListLocatedAsync(user, default);

        // Assert
        Assert.Contains(CoastalCamera(), cameras);
    }

    [Fact]
    public async Task SearchesRoutesWithATrimmedCaseInsensitiveQuery()
    {
        // Arrange
        await using var host = Build(new FixtureClients());
        var catalog = host.Services.GetRequiredService<ITrafficCameraCatalog>();
        var user = new TestUser();

        // Act
        var cameras = await catalog.SearchAsync(user, " us101 ", default);

        // Assert
        Assert.Equal(CoastalCamera(), Assert.Single(cameras));
    }

    [Fact]
    public async Task DoesNotFindUnlistedCameras()
    {
        // Arrange
        await using var host = Build(new FixtureClients());
        var catalog = host.Services.GetRequiredService<ITrafficCameraCatalog>();
        var user = new TestUser();

        // Act
        var camera = await catalog.FindAsync(user, "102", default);

        // Assert
        Assert.Null(camera);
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
        // Arrange
        var upstream = new FixtureClients { Body = Fixture.Replace(CoastalImage, url, StringComparison.Ordinal) };
        await using var host = Build(upstream);
        var reader = host.Services.GetRequiredService<ITrafficSnapshotReader>();
        var user = new TestUser(cameraId: CameraId);

        // Act
        var snapshot = await reader.ReadAsync(user, CameraId, default);

        // Assert
        Assert.Equal(TrafficSnapshot.NotListed, snapshot);
        Assert.Empty(upstream.ImageRequests);
    }

    [Theory]
    [InlineData("https://www.tripcheck.com/RoadCams/cams/coast.jpg", "https://www.tripcheck.com/RoadCams/cams/coast.jpg")]
    [InlineData("http://www.tripcheck.com/RoadCams/cams/coast.jpg", "https://www.tripcheck.com/RoadCams/cams/coast.jpg")]
    [InlineData("http://tripcheck.com/RoadCams/cams/coast.jpg", CoastalImage)]
    public async Task FetchesOdotSnapshotHostsOverHttps(string listed, string fetched)
    {
        // Arrange
        var upstream = new FixtureClients { Body = Fixture.Replace(CoastalImage, listed, StringComparison.Ordinal) };
        await using var host = Build(upstream);
        var reader = host.Services.GetRequiredService<ITrafficSnapshotReader>();
        var user = new TestUser(cameraId: CameraId);

        // Act
        var snapshot = await reader.ReadAsync(user, CameraId, default);

        // Assert
        Assert.Equal(TrafficSnapshotState.Available, snapshot.State);
        Assert.Equal(fetched, Assert.Single(upstream.ImageRequests).Url);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("   ", false)]
    [InlineData("fixture-key", true)]
    public async Task RegistersAProviderThatReportsWhetherAHostKeyIsConfigured(string? key, bool configured)
    {
        // Arrange
        await using var host = Build(new FixtureClients(), key);
        var catalog = host.Services.GetRequiredService<ITrafficCameraCatalog>();

        // Act
        var settings = host.Services.GetServices<IntegrationProviderHostSetting>();

        // Assert
        Assert.True(catalog.Provider.RequiresSetup);
        Assert.Equal(new("tripcheck", configured), Assert.Single(settings));
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("   ", true)]
    [InlineData("fixture-key", false)]
    public async Task AKeyAndOwnerOptInAreBothRequiredToListCameraGroups(string? key, bool optedIn)
    {
        // Arrange
        var upstream = new FixtureClients();
        await using var host = Build(upstream, key);
        var catalog = host.Services.GetRequiredService<ITrafficCameraCatalog>();
        var user = new TestUser(optedIn, CameraId);

        // Act
        var error = await Record.ExceptionAsync(() => catalog.ListGroupsAsync(user, default));

        // Assert
        Assert.IsType<ProviderDisabledException>(error);
        Assert.Empty(upstream.InventoryRequests);
        Assert.Empty(upstream.ImageRequests);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("   ", true)]
    [InlineData("fixture-key", false)]
    public async Task AKeyAndOwnerOptInAreBothRequiredToReadSnapshots(string? key, bool optedIn)
    {
        // Arrange
        var upstream = new FixtureClients();
        await using var host = Build(upstream, key);
        var reader = host.Services.GetRequiredService<ITrafficSnapshotReader>();
        var user = new TestUser(optedIn, CameraId);

        // Act
        var error = await Record.ExceptionAsync(() => reader.ReadAsync(user, CameraId, default));

        // Assert
        Assert.IsType<ProviderDisabledException>(error);
        Assert.Empty(upstream.InventoryRequests);
        Assert.Empty(upstream.ImageRequests);
    }

    [Fact]
    public async Task SharesLastGoodInventoryAcrossOwnersBeforeTheDailyRefresh()
    {
        // Arrange
        var clock = new FakeTimeProvider();
        var upstream = new FixtureClients();
        await using var host = Build(upstream, clock: clock);
        var catalog = host.Services.GetRequiredService<ITrafficCameraCatalog>();
        var baseline = await catalog.ListGroupsAsync(new TestUser(), default);
        var otherOwner = new TestUser();
        upstream.Body = UpdatedInventory();
        clock.Advance(TimeSpan.FromHours(24) - TimeSpan.FromSeconds(1));

        // Act
        var groups = await catalog.ListGroupsAsync(otherOwner, default);

        // Assert
        Assert.Equal(baseline, groups);
        Assert.Single(upstream.InventoryRequests);
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, "")]
    [InlineData(HttpStatusCode.OK, "<wrong-root/>")]
    public async Task AFailedRefreshKeepsLastGoodInventory(HttpStatusCode status, string body)
    {
        // Arrange
        var clock = new FakeTimeProvider();
        var upstream = new FixtureClients();
        await using var host = Build(upstream, clock: clock);
        var catalog = host.Services.GetRequiredService<ITrafficCameraCatalog>();
        var baseline = await catalog.ListGroupsAsync(new TestUser(), default);
        var otherOwner = new TestUser();
        upstream.Status = status;
        upstream.Body = body;
        clock.Advance(TimeSpan.FromHours(24));

        // Act
        var groups = await catalog.ListGroupsAsync(otherOwner, default);

        // Assert
        Assert.Equal(baseline, groups);
        Assert.Equal(2, upstream.InventoryRequests.Count);
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, "")]
    [InlineData(HttpStatusCode.OK, "<wrong-root/>")]
    public async Task AFailedRefreshStillCountsAgainstTheDailyLimit(HttpStatusCode status, string body)
    {
        // Arrange
        var clock = new FakeTimeProvider();
        var upstream = new FixtureClients();
        await using var host = Build(upstream, clock: clock);
        var catalog = host.Services.GetRequiredService<ITrafficCameraCatalog>();
        var baseline = await catalog.ListGroupsAsync(new TestUser(), default);
        var otherOwner = new TestUser();
        upstream.Status = status;
        upstream.Body = body;
        clock.Advance(TimeSpan.FromHours(24));
        await catalog.ListGroupsAsync(new TestUser(), default);
        upstream.Status = HttpStatusCode.OK;
        upstream.Body = UpdatedInventory();
        clock.Advance(TimeSpan.FromHours(24) - TimeSpan.FromSeconds(1));

        // Act
        var groups = await catalog.ListGroupsAsync(otherOwner, default);

        // Assert
        Assert.Equal(baseline, groups);
        Assert.Equal(2, upstream.InventoryRequests.Count);
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, "")]
    [InlineData(HttpStatusCode.OK, "<wrong-root/>")]
    public async Task RetriesAFailedRefreshAtTheNextDailyBoundary(HttpStatusCode status, string body)
    {
        // Arrange
        var clock = new FakeTimeProvider();
        var upstream = new FixtureClients();
        await using var host = Build(upstream, clock: clock);
        var catalog = host.Services.GetRequiredService<ITrafficCameraCatalog>();
        await catalog.ListGroupsAsync(new TestUser(), default);
        var otherOwner = new TestUser();
        upstream.Status = status;
        upstream.Body = body;
        clock.Advance(TimeSpan.FromHours(24));
        await catalog.ListGroupsAsync(new TestUser(), default);
        upstream.Status = HttpStatusCode.OK;
        upstream.Body = UpdatedInventory();
        clock.Advance(TimeSpan.FromHours(24));

        // Act
        var groups = await catalog.ListGroupsAsync(otherOwner, default);

        // Assert
        Assert.Contains(groups, group => group.Name == "OR99");
        Assert.Equal(3, upstream.InventoryRequests.Count);
    }

    [Fact]
    public async Task CancelingOneInventoryWaiterLeavesAnotherWaiting()
    {
        // Arrange
        var clock = new FakeTimeProvider();
        var upstream = new FixtureClients { Stall = true };
        await using var host = Build(upstream, clock: clock);
        var catalog = host.Services.GetRequiredService<ITrafficCameraCatalog>();
        using var canceled = new CancellationTokenSource();
        var first = catalog.ListGroupsAsync(new TestUser(), canceled.Token);
        var second = catalog.ListGroupsAsync(new TestUser(), default);

        // Act
        canceled.Cancel();

        // Assert
        try
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.False(second.IsCompleted);
            Assert.Single(upstream.InventoryRequests);
        }
        finally
        {
            clock.Advance(TimeSpan.FromSeconds(30));
        }
    }

    [Fact]
    public async Task AStalledInventoryHasOneSharedDeadlineEvenIfItsFirstWaiterCancels()
    {
        // Arrange
        var clock = new FakeTimeProvider();
        var upstream = new FixtureClients { Stall = true };
        await using var host = Build(upstream, clock: clock);
        var catalog = host.Services.GetRequiredService<ITrafficCameraCatalog>();
        using var canceled = new CancellationTokenSource();
        _ = catalog.ListGroupsAsync(new TestUser(), canceled.Token);
        var second = catalog.ListGroupsAsync(new TestUser(), default);
        canceled.Cancel();

        // Act
        clock.Advance(TimeSpan.FromSeconds(30));

        // Assert
        await Assert.ThrowsAsync<TrafficCatalogUnavailableException>(() => second.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Single(upstream.InventoryRequests);
    }

    [Fact]
    public async Task RejectsAnOversizedInventory()
    {
        // Arrange
        var upstream = new FixtureClients { Body = Fixture + new string(' ', 8 * 1024 * 1024) };
        await using var host = Build(upstream);
        var catalog = host.Services.GetRequiredService<ITrafficCameraCatalog>();
        var user = new TestUser();

        // Act & Assert
        await Assert.ThrowsAsync<TrafficCatalogUnavailableException>(() => catalog.ListGroupsAsync(user, default));
    }

    [Fact]
    public async Task UnsavedSnapshotsAreUnavailableWithoutFetchingInventory()
    {
        // Arrange
        var upstream = new FixtureClients();
        await using var host = Build(upstream);
        var reader = host.Services.GetRequiredService<ITrafficSnapshotReader>();
        var user = new TestUser();

        // Act
        var snapshot = await reader.ReadAsync(user, CameraId, default);

        // Assert
        Assert.Equal(TrafficSnapshot.Unavailable, snapshot);
        Assert.Empty(upstream.InventoryRequests);
        Assert.Empty(upstream.ImageRequests);
    }

    [Fact]
    public async Task SavedSnapshotIsMirroredWithoutSendingTheSubscriptionKey()
    {
        // Arrange
        var clock = new FakeTimeProvider();
        var upstream = new FixtureClients { LastModified = clock.GetUtcNow() };
        await using var host = Build(upstream, clock: clock);
        var reader = host.Services.GetRequiredService<ITrafficSnapshotReader>();
        var cache = host.Services.GetRequiredService<ICachedImageReader>();
        var user = new TestUser(cameraId: CameraId);

        // Act
        var snapshot = await reader.ReadAsync(user, CameraId, default);

        // Assert
        Assert.Equal(TrafficSnapshotState.Available, snapshot.State);
        Assert.Equal(upstream.LastModified, snapshot.CapturedAt);
        Assert.Contains("ODOT TripCheck", reader.Credit.Text);
        Assert.StartsWith(cache.RoutePrefix + "/", snapshot.ImageUrl);
        Assert.Equal(Jpeg, cache.Read(Guid.Parse(snapshot.ImageUrl!.Split('/')[^1]))?.Bytes.ToArray());
        Assert.Equal(new(CoastalImage, null, null, null), Assert.Single(upstream.ImageRequests));
    }

    [Fact]
    public async Task SavedSnapshotIsRevalidatedWithoutSendingTheSubscriptionKey()
    {
        // Arrange
        var clock = new FakeTimeProvider();
        var upstream = new FixtureClients { LastModified = clock.GetUtcNow() };
        await using var host = Build(upstream, clock: clock);
        var reader = host.Services.GetRequiredService<ITrafficSnapshotReader>();
        var user = new TestUser(cameraId: CameraId);
        var first = await reader.ReadAsync(user, CameraId, default);
        clock.Advance(TimeSpan.FromMinutes(1));

        // Act
        var snapshot = await reader.ReadAsync(user, CameraId, default);

        // Assert
        Assert.Equal(first, snapshot);
        Assert.Equal(new(CoastalImage, null, "\"coast\"", upstream.LastModified),
            Assert.Single(upstream.ImageRequests.Skip(1)));
    }

    private static TrafficCameraListing CoastalCamera() =>
        new(CameraId, "Coastal Junction") { Location = new(44.61, -124.05) };

    private static string UpdatedInventory() => Fixture.Replace(" US101 ", "OR99", StringComparison.Ordinal);

    private static TayOsTestHost Build(FixtureClients upstream, string? key = "fixture-key", TimeProvider? clock = null) =>
        new TayOsTestHost()
            .With<IHttpClientFactory>(upstream)
            .With(clock ?? TimeProvider.System)
            .Configure(builder =>
            {
                builder.Builder.Configuration["Providers:tripcheck:ApiKey"] = key;
                builder.AddTripCheck().AddTripCheck();
            });

    private sealed record Request(string Url, string? Key, string? Etag, DateTimeOffset? IfModifiedSince);

    private sealed class FixtureClients : IHttpClientFactory
    {
        public string Body { get; set; } = Fixture;
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        public bool Stall { get; init; }
        public DateTimeOffset LastModified { get; init; }
        public List<Request> InventoryRequests { get; } = [];
        public List<Request> ImageRequests { get; } = [];

        public HttpClient CreateClient(string name) => new(CreateHandler(this, name));

        private static ScriptedHttpHandler CreateHandler(FixtureClients fixture, string client) => new(async (request, ct) =>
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
        });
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
    }
}
