using System.Net;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Primitives;
using Microsoft.Extensions.Time.Testing;
using TayOs.Plugins;
using TayOs.Provider.DriveBC;
using TayOs.Provider.Wsdot;
using TayOs.Services;
using Xunit;
using TayOs.Testing.Fakes;

namespace TayOs.Traffic.Tests;

[Trait("Category", "Unit")]
public sealed class DriveBCCameraTests
{
    private static readonly string Fixture = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "drivebc-cameras.json"));
    private static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46];
    private const string CatalogETag = "\"catalog-v1\"";
    private const string TransCanada = "Highway 1 \u2014 Trans Canada Highway";
    private const string ImageUrl = "https://www.drivebc.ca/images/1043.jpg";

    [Fact]
    public async Task ListsVisibleCameraCountsByHighwaySection()
    {
        // Arrange
        var http = new FixtureHttp();
        await using var host = Create(http);
        var catalog = Catalog(host.Services);
        var user = new TestUser();

        // Act
        var groups = await catalog.ListGroupsAsync(user, default);

        // Assert
        Assert.Equal(["Adams Lake", "Highway 1 \u2014 Fraser Valley", TransCanada], groups.Select(group => group.Name));
        Assert.Equal([1, 1, 2], groups.Select(group => group.Count));
        Assert.Equal("https://www.drivebc.ca/api/webcams/", Assert.Single(http.Requests).Uri);
    }

    [Fact]
    public async Task ListsCamerasInHighwaySectionOrder()
    {
        // Arrange
        await using var host = Create(new FixtureHttp());
        var catalog = Catalog(host.Services);
        var user = new TestUser();
        var groups = await catalog.ListGroupsAsync(user, default);
        var section = groups.Single(group => group.Name == TransCanada);

        // Act
        var cameras = await catalog.ListGroupAsync(user, section.Id, default);

        // Assert
        Assert.Equal(["1044", "1043"], cameras.Select(camera => camera.CameraId));
    }

    [Fact]
    public async Task SearchesCameraNamesWithATrimmedCaseInsensitiveQuery()
    {
        // Arrange
        await using var host = Create(new FixtureHttp());
        var catalog = Catalog(host.Services);
        var user = new TestUser();

        // Act
        var cameras = await catalog.SearchAsync(user, " summit ", default);

        // Assert
        Assert.Equal(["1043", "1044"], cameras.Select(camera => camera.CameraId));
    }

    [Fact]
    public async Task ListsOnlyCamerasWithValidLocations()
    {
        // Arrange
        await using var host = Create(new FixtureHttp());
        var catalog = Catalog(host.Services);
        var user = new TestUser();

        // Act
        var cameras = await catalog.ListLocatedAsync(user, default);

        // Assert
        var located = Assert.Single(cameras);
        Assert.Equal("1043", located.CameraId);
        Assert.Equal(new TrafficCameraLocation(49.9, -118.1), located.Location);
    }

    [Theory]
    [InlineData("1045")]
    [InlineData("../../other")]
    public async Task DoesNotFindUnlistedCameras(string cameraId)
    {
        // Arrange
        await using var host = Create(new FixtureHttp());
        var catalog = Catalog(host.Services);
        var user = new TestUser();

        // Act
        var camera = await catalog.FindAsync(user, cameraId, default);

        // Assert
        Assert.Null(camera);
    }

    [Fact]
    public async Task SharesTheCachedCatalogAcrossOwnersUntilTheDailyRefresh()
    {
        // Arrange
        var http = new FixtureHttp();
        var clock = new FakeTimeProvider();
        await using var host = Create(http, clock);
        var catalog = Catalog(host.Services);
        var first = await catalog.FindAsync(new TestUser(), "1043", default);
        var otherOwner = new TestUser();
        clock.Advance(TimeSpan.FromHours(24) - TimeSpan.FromSeconds(1));

        // Act
        var camera = await catalog.FindAsync(otherOwner, "1043", default);

        // Assert
        Assert.NotNull(first);
        Assert.Equal(first, camera);
        Assert.Single(http.Requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RevalidatesTheCatalogAtTheDailyBoundary(bool afterFailedRefresh)
    {
        // Arrange
        var http = new FixtureHttp();
        var clock = new FakeTimeProvider();
        await using var host = Create(http, clock);
        var catalog = Catalog(host.Services);
        var first = await catalog.FindAsync(new TestUser(), "1043", default);
        var otherOwner = new TestUser();
        if (afterFailedRefresh)
        {
            http.Catalog = BrokenCatalogResponse;
            clock.Advance(TimeSpan.FromHours(24));
            await catalog.FindAsync(new TestUser(), "1043", default);
        }
        var previousRequestCount = http.Requests.Count;
        http.Catalog = () => new(HttpStatusCode.NotModified);
        clock.Advance(TimeSpan.FromHours(24));

        // Act
        var camera = await catalog.FindAsync(otherOwner, "1043", default);

        // Assert
        Assert.NotNull(first);
        Assert.Equal(first, camera);
        Assert.Equal(CatalogETag, Assert.Single(http.Requests.Skip(previousRequestCount)).ETag);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task KeepsLastGoodCatalogOnFailedRefresh(bool oversized)
    {
        // Arrange
        var http = new FixtureHttp();
        var clock = new FakeTimeProvider();
        await using var host = Create(http, clock);
        var catalog = Catalog(host.Services);
        var first = await catalog.FindAsync(new TestUser(), "1043", default);
        var otherOwner = new TestUser();
        http.Catalog = oversized
            ? () => new(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[4 * 1024 * 1024 + 1]) }
            : BrokenCatalogResponse;
        clock.Advance(TimeSpan.FromHours(24));

        // Act
        var camera = await catalog.FindAsync(otherOwner, "1043", default);

        // Assert
        Assert.NotNull(first);
        Assert.Equal(first, camera);
        Assert.Equal(CatalogETag, Assert.Single(http.Requests.Skip(1)).ETag);
    }

    [Fact]
    public async Task DoesNotRetryAFailedCatalogRefreshUntilTheNextDay()
    {
        // Arrange
        var http = new FixtureHttp();
        var clock = new FakeTimeProvider();
        await using var host = Create(http, clock);
        var catalog = Catalog(host.Services);
        var first = await catalog.FindAsync(new TestUser(), "1043", default);
        http.Catalog = BrokenCatalogResponse;
        clock.Advance(TimeSpan.FromHours(24));
        await catalog.FindAsync(new TestUser(), "1043", default);
        var otherOwner = new TestUser();
        clock.Advance(TimeSpan.FromHours(24) - TimeSpan.FromSeconds(1));

        // Act
        var camera = await catalog.FindAsync(otherOwner, "1043", default);

        // Assert
        Assert.NotNull(first);
        Assert.Equal(first, camera);
        Assert.Equal(2, http.Requests.Count);
    }

    [Fact]
    public async Task RegistersACatalogProviderThatRequiresSetup()
    {
        // Arrange
        await using var host = Create(new FixtureHttp());
        var provider = Catalog(host.Services).Provider;

        // Act
        var providers = host.Services.GetServices<IntegrationProvider>();

        // Assert
        Assert.Equal("DriveBC", provider.DisplayName);
        Assert.Contains(typeof(ITrafficCameraCatalog), provider.SetupCapabilities);
        Assert.True(provider.RequiresSetup);
        Assert.Contains(provider, providers);
    }

    [Fact]
    public async Task CatalogOptInChecksPrecedeNetworkReads()
    {
        // Arrange
        var http = new FixtureHttp();
        await using var host = Create(http);
        var catalog = Catalog(host.Services);
        var disabled = new TestUser(false, "1043");

        // Act
        var error = await Record.ExceptionAsync(() => catalog.ListGroupsAsync(disabled, default));

        // Assert
        Assert.IsType<ProviderDisabledException>(error);
        Assert.Empty(http.Requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SnapshotOptInChecksPrecedeNetworkReads(bool nearby)
    {
        // Arrange
        var http = new FixtureHttp();
        await using var host = Create(http);
        var reader = Reader(host.Services);
        var disabled = new TestUser(false, "1043");

        // Act
        var error = await Record.ExceptionAsync(() => nearby
            ? reader.ReadListedAsync(disabled, "1043", default)
            : reader.ReadAsync(disabled, "1043", default));

        // Assert
        Assert.IsType<ProviderDisabledException>(error);
        Assert.Empty(http.Requests);
    }

    [Fact]
    public async Task SavedCameraChecksPrecedeNetworkReads()
    {
        // Arrange
        var http = new FixtureHttp();
        await using var host = Create(http);
        var reader = Reader(host.Services);
        var user = new TestUser();

        // Act
        var snapshot = await reader.ReadAsync(user, "1043", default);

        // Assert
        Assert.Equal(TrafficSnapshot.Unavailable, snapshot);
        Assert.Empty(http.Requests);
    }

    [Theory]
    [InlineData("1044")]
    [InlineData("1046")]
    [InlineData("1047")]
    public async Task ReturnsUnavailableWithoutFetchingAnImageForUnsupportedCameras(string cameraId)
    {
        // Arrange
        var http = new FixtureHttp();
        await using var host = Create(http);
        var reader = Reader(host.Services);
        var user = new TestUser(true, cameraId);

        // Act
        var snapshot = await reader.ReadAsync(user, cameraId, default);

        // Assert
        Assert.Equal(TrafficSnapshotState.Unavailable, snapshot.State);
        Assert.Null(snapshot.ImageUrl);
        Assert.Single(http.Requests);
    }

    [Theory]
    [InlineData("1045", false)]
    [InlineData("../../other", false)]
    [InlineData("../../other", true)]
    public async Task ReturnsNotListedWithoutFetchingAnImageForUnlistedCameras(string cameraId, bool nearby)
    {
        // Arrange
        var http = new FixtureHttp();
        await using var host = Create(http);
        var reader = Reader(host.Services);
        var user = nearby ? new TestUser() : new TestUser(true, cameraId);

        // Act
        var snapshot = nearby
            ? await reader.ReadListedAsync(user, cameraId, default)
            : await reader.ReadAsync(user, cameraId, default);

        // Assert
        Assert.Equal(TrafficSnapshot.NotListed, snapshot);
        Assert.Single(http.Requests);
    }

    [Fact]
    public async Task ReadsFixedImageUrlWithPlainTextAttribution()
    {
        // Arrange
        var http = new FixtureHttp { Image = () => ImageResponse() };
        await using var host = Create(http);
        var reader = Reader(host.Services);
        var cache = Assert.Single(host.Services.GetServices<ICachedImageReader>(), cache => cache.RoutePrefix.Contains("/drivebc/", StringComparison.Ordinal));
        var user = new TestUser(true, "1043");

        // Act
        var snapshot = await reader.ReadAsync(user, "1043", default);

        // Assert
        Assert.Equal(TrafficSnapshotState.Available, snapshot.State);
        Assert.StartsWith(cache.RoutePrefix + "/", snapshot.ImageUrl);
        Assert.Equal(Jpeg, cache.Read(Guid.Parse(snapshot.ImageUrl!.Split('/')[^1]))?.Bytes.ToArray());
        Assert.Equal("Looking east & uphill", snapshot.Caption);
        Assert.Equal("Image by Fixture Partner", snapshot.AdditionalCredit);
        Assert.Equal("Images courtesy of DriveBC, Government of British Columbia", reader.Credit.Text);
        Assert.Equal("https://www.drivebc.ca/", reader.Credit.Link.AbsoluteUri);
        Assert.EndsWith("/open-government-licence-bc", reader.Credit.LicenseLink?.AbsoluteUri);
        Assert.Equal(ImageUrl, Assert.Single(http.Requests.Skip(1)).Uri);
    }

    [Fact]
    public async Task RevalidatesNoCacheImages()
    {
        // Arrange
        var http = new FixtureHttp { Image = () => ImageResponse(noCache: true) };
        await using var host = Create(http);
        var reader = Reader(host.Services);
        var user = new TestUser(true, "1043");
        var first = await reader.ReadAsync(user, "1043", default);
        http.Image = () => new(HttpStatusCode.NotModified);

        // Act
        var snapshot = await reader.ReadAsync(user, "1043", default);

        // Assert
        Assert.Equal(first, snapshot);
        Assert.Collection(http.Requests.Skip(1),
            request => Assert.Equal(ImageUrl, request.Uri),
            request =>
            {
                Assert.Equal(ImageUrl, request.Uri);
                Assert.Equal("\"image-v1\"", request.ETag);
            });
    }

    [Fact]
    public async Task NearbyReadsServeListedCamerasTheOwnerHasntSaved()
    {
        // Arrange
        var http = new FixtureHttp { Image = () => ImageResponse() };
        await using var host = Create(http);
        var reader = Reader(host.Services);
        var user = new TestUser();

        // Act
        var snapshot = await reader.ReadListedAsync(user, "1043", default);

        // Assert
        Assert.Equal(TrafficSnapshotState.Available, snapshot.State);
        Assert.Equal("Image by Fixture Partner", snapshot.AdditionalCredit);
        Assert.Equal(ImageUrl, Assert.Single(http.Requests.Skip(1)).Uri);
    }

    private static ITrafficCameraCatalog Catalog(IServiceProvider services) =>
        Assert.Single(services.GetServices<ITrafficCameraCatalog>(), catalog => catalog.Provider.Id == "drivebc");

    private static ITrafficSnapshotReader Reader(IServiceProvider services) =>
        Assert.Single(services.GetServices<ITrafficSnapshotReader>(), reader => reader.Provider.Id == "drivebc");

    private static TayOsTestHost Create(FixtureHttp http, TimeProvider? clock = null) =>
        new TayOsTestHost()
            .With<IHttpClientFactory>(http)
            .With(clock ?? TimeProvider.System)
            .Configure(builder => builder.AddTraffic().AddWsdot().AddDriveBC().AddDriveBC());

    private static HttpResponseMessage BrokenCatalogResponse() =>
        new(HttpStatusCode.OK) { Content = new StringContent("{\"broken\":true}") };

    private static HttpResponseMessage ImageResponse(bool noCache = false)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Jpeg) };
        response.Content.Headers.ContentType = new("image/jpeg");
        if (noCache)
        {
            response.Headers.CacheControl = new() { NoCache = true };
            response.Headers.ETag = new("\"image-v1\"");
        }
        return response;
    }

    private sealed class FixtureHttp : IHttpClientFactory
    {
        public List<(string Uri, string? ETag)> Requests { get; } = [];
        public Func<HttpResponseMessage> Catalog { get; set; } = () =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Fixture) };
            response.Headers.ETag = new EntityTagHeaderValue(CatalogETag);
            return response;
        };
        public Func<HttpResponseMessage> Image { get; set; } = () => throw new InvalidOperationException("Unexpected image request.");

        public HttpClient CreateClient(string name) => new(CreateHandler(this, name));

        private static ScriptedHttpHandler CreateHandler(FixtureHttp http, string name) => new((request, cancellationToken) =>
        {
            http.Requests.Add((request.RequestUri!.AbsoluteUri, request.Headers.IfNoneMatch.SingleOrDefault()?.Tag));
            return Task.FromResult(name switch
            {
                "drivebc-cameras" => http.Catalog(),
                "drivebc-snapshots" => http.Image(),
                _ => throw new InvalidOperationException($"Unexpected client {name}."),
            });
        });
    }

    private sealed class TestUser : ITayOsUser
    {
        public TestUser(bool enabled = true, params string[] saved)
        {
            Features.Set<IUserProviders>(new Choices(enabled));
            Features.Set<ITrafficCameras>(new SavedCameras(saved));
        }

        public Guid Id { get; } = Guid.NewGuid();
        public IFeatureCollection Features { get; } = new FeatureCollection();
        public IChangeToken ChangeToken => NullChangeToken.Singleton;
    }

    private sealed class Choices(bool enabled) : IUserProviders
    {
        public Task<bool> IsEnabledAsync(string providerId, CancellationToken ct) => Task.FromResult(enabled && providerId == "drivebc");
        public Task<IReadOnlyList<IntegrationProviderChoice>> ListAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task SetEnabledAsync(string providerId, bool enabled, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class SavedCameras(string[] ids) : ITrafficCameras
    {
        public Task<IReadOnlyList<SavedTrafficCamera>> ListAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<SavedTrafficCamera>>([.. ids.Select((id, index) => new SavedTrafficCamera(index + 1, "drivebc", id, id))]);

        public Task<(AddTrafficCameraResult Outcome, long? Id)> AddAsync(string source, TrafficCameraListing camera, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<bool> RemoveAsync(long id, CancellationToken ct) => throw new NotSupportedException();
    }
}
