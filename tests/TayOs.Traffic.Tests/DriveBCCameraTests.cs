using System.Net;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Primitives;
using Microsoft.Extensions.Time.Testing;
using TayOs.Plugins;
using TayOs.Provider.DriveBC;
using TayOs.Provider.Wsdot;
using TayOs.Services;
using Xunit;

namespace TayOs.Traffic.Tests;

[Trait("Category", "Unit")]
public sealed class DriveBCCameraTests
{
    private static readonly string Fixture = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "drivebc-cameras.json"));
    private static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46];

    [Fact]
    public async Task ListsVisibleCamerasByHighwaySectionAndOrderWithValidLocations()
    {
        var http = new FixtureHttp();
        await using var services = Create(http);
        var catalog = Catalog(services);
        var user = new TestUser();

        var groups = await catalog.ListGroupsAsync(user, default);

        Assert.Equal(["Adams Lake", "Highway 1 \u2014 Fraser Valley", "Highway 1 \u2014 Trans Canada Highway"],
            groups.Select(group => group.Name));
        Assert.Equal([1, 1, 2], groups.Select(group => group.Count));
        Assert.Equal(["1044", "1043"], (await catalog.ListGroupAsync(user, groups[2].Id, default)).Select(camera => camera.CameraId));
        Assert.Equal(["1043", "1044"], (await catalog.SearchAsync(user, " summit ", default)).Select(camera => camera.CameraId));
        var located = Assert.Single(await catalog.ListLocatedAsync(user, default));
        Assert.Equal("1043", located.CameraId);
        Assert.Equal(new TrafficCameraLocation(49.9, -118.1), located.Location);
        Assert.Null(await catalog.FindAsync(user, "1045", default));
        Assert.Null(await catalog.FindAsync(user, "../../other", default));
        Assert.Equal("https://www.drivebc.ca/api/webcams/", Assert.Single(http.Requests).Uri);
    }

    [Fact]
    public async Task RevalidatesDailyAcrossOwnersAndKeepsLastGoodOnFailedRefresh()
    {
        var http = new FixtureHttp();
        var clock = new FakeTimeProvider();
        await using var services = Create(http, clock);
        var catalog = Catalog(services);
        var first = await catalog.FindAsync(new TestUser(), "1043", default);
        Assert.NotNull(first);

        clock.Advance(TimeSpan.FromHours(24) - TimeSpan.FromSeconds(1));
        Assert.Equal(first, await catalog.FindAsync(new TestUser(), "1043", default));
        Assert.Single(http.Requests);

        http.Catalog = () => new(HttpStatusCode.NotModified);
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(first, await catalog.FindAsync(new TestUser(), "1043", default));
        Assert.Equal("\"catalog-v1\"", http.Requests[1].ETag);

        http.Catalog = () => new(HttpStatusCode.OK) { Content = new StringContent("{\"broken\":true}") };
        clock.Advance(TimeSpan.FromHours(24));
        Assert.Equal(first, await catalog.FindAsync(new TestUser(), "1043", default));
        Assert.Equal(first, await catalog.FindAsync(new TestUser(), "1043", default));

        http.Catalog = () => new(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[4 * 1024 * 1024 + 1]) };
        clock.Advance(TimeSpan.FromHours(24));
        Assert.Equal(first, await catalog.FindAsync(new TestUser(), "1043", default));
        Assert.Equal(4, http.Requests.Count);
        Assert.All(http.Requests.Skip(1), request => Assert.Equal("\"catalog-v1\"", request.ETag));
    }

    [Fact]
    public async Task OptInAndSavedCameraChecksPrecedeNetworkReads()
    {
        var http = new FixtureHttp();
        await using var services = Create(http);
        var catalog = Catalog(services);
        Assert.Equal("DriveBC", catalog.Provider.DisplayName);
        Assert.Contains(typeof(ITrafficCameraCatalog), catalog.Provider.SetupCapabilities);
        Assert.True(catalog.Provider.RequiresSetup);
        Assert.Contains(catalog.Provider, services.GetServices<IntegrationProvider>());
        var reader = Reader(services);
        var disabled = new TestUser(false, "1043");

        await Assert.ThrowsAsync<ProviderDisabledException>(() => catalog.ListGroupsAsync(disabled, default));
        await Assert.ThrowsAsync<ProviderDisabledException>(() => reader.ReadAsync(disabled, "1043", default));
        await Assert.ThrowsAsync<ProviderDisabledException>(() => reader.ReadListedAsync(disabled, "1043", default));
        Assert.Equal(TrafficSnapshot.Unavailable, await reader.ReadAsync(new TestUser(), "1043", default));
        Assert.Empty(http.Requests);
    }

    [Fact]
    public async Task ReadsFixedImageUrlAndRevalidatesNoCacheImagesWithPlainTextAttribution()
    {
        var http = new FixtureHttp
        {
            Image = () =>
            {
                var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Jpeg) };
                response.Content.Headers.ContentType = new("image/jpeg");
                response.Headers.CacheControl = new() { NoCache = true };
                response.Headers.ETag = new("\"image-v1\"");
                return response;
            },
        };
        await using var services = Create(http);
        var reader = Reader(services);
        var user = new TestUser(true, "1043", "1044", "1045", "1046", "1047", "../../other");

        foreach (var id in new[] { "1044", "1046", "1047" })
        {
            var unavailable = await reader.ReadAsync(user, id, default);
            Assert.Equal(TrafficSnapshotState.Unavailable, unavailable.State);
            Assert.Null(unavailable.ImageUrl);
        }
        Assert.Equal(TrafficSnapshot.NotListed, await reader.ReadAsync(user, "1045", default));
        Assert.Equal(TrafficSnapshot.NotListed, await reader.ReadAsync(user, "../../other", default));
        Assert.Single(http.Requests);

        var snapshot = await reader.ReadAsync(user, "1043", default);
        Assert.Equal(TrafficSnapshotState.Available, snapshot.State);
        var cache = Assert.Single(services.GetServices<ICachedImageReader>(), cache => cache.RoutePrefix.Contains("/drivebc/", StringComparison.Ordinal));
        Assert.StartsWith(cache.RoutePrefix + "/", snapshot.ImageUrl);
        Assert.Equal(Jpeg, cache.Read(Guid.Parse(snapshot.ImageUrl!.Split('/')[^1]))?.Bytes.ToArray());
        Assert.Equal("Looking east & uphill", snapshot.Caption);
        Assert.Equal("Image by Fixture Partner", snapshot.AdditionalCredit);
        Assert.Equal("Images courtesy of DriveBC, Government of British Columbia", reader.Credit.Text);
        Assert.Equal("https://www.drivebc.ca/", reader.Credit.Link.AbsoluteUri);
        Assert.EndsWith("/open-government-licence-bc", reader.Credit.LicenseLink?.AbsoluteUri);

        http.Image = () => new(HttpStatusCode.NotModified);
        Assert.Equal(snapshot, await reader.ReadAsync(user, "1043", default));
        var imageRequests = http.Requests.Skip(1).ToArray();
        Assert.Equal(2, imageRequests.Length);
        Assert.All(imageRequests, request => Assert.Equal("https://www.drivebc.ca/images/1043.jpg", request.Uri));
        Assert.Equal("\"image-v1\"", imageRequests[1].ETag);
    }

    [Fact]
    public async Task NearbyReadsServeListedCamerasTheOwnerHasntSaved()
    {
        var http = new FixtureHttp
        {
            Image = () =>
            {
                var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Jpeg) };
                response.Content.Headers.ContentType = new("image/jpeg");
                return response;
            },
        };
        await using var services = Create(http);
        var reader = Reader(services);
        var user = new TestUser();

        Assert.Equal(TrafficSnapshot.NotListed, await reader.ReadListedAsync(user, "../../other", default));
        var snapshot = await reader.ReadListedAsync(user, "1043", default);

        Assert.Equal(TrafficSnapshotState.Available, snapshot.State);
        Assert.Equal("Image by Fixture Partner", snapshot.AdditionalCredit);
        Assert.Equal(["https://www.drivebc.ca/images/1043.jpg"], http.Requests.Skip(1).Select(request => request.Uri));
    }

    private static ITrafficCameraCatalog Catalog(IServiceProvider services) =>
        Assert.Single(services.GetServices<ITrafficCameraCatalog>(), catalog => catalog.Provider.Id == "drivebc");

    private static ITrafficSnapshotReader Reader(IServiceProvider services) =>
        Assert.Single(services.GetServices<ITrafficSnapshotReader>(), reader => reader.Provider.Id == "drivebc");

    private static ServiceProvider Create(FixtureHttp http, TimeProvider? clock = null)
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.TayOs.AddTraffic().AddWsdot().AddDriveBC().AddDriveBC();
        builder.Services.AddLogging().AddSingleton<IHttpClientFactory>(http).AddSingleton(clock ?? TimeProvider.System);
        return builder.Services.BuildServiceProvider();
    }

    private sealed class FixtureHttp : IHttpClientFactory
    {
        public List<(string Uri, string? ETag)> Requests { get; } = [];
        public Func<HttpResponseMessage> Catalog { get; set; } = () =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Fixture) };
            response.Headers.ETag = new EntityTagHeaderValue("\"catalog-v1\"");
            return response;
        };
        public Func<HttpResponseMessage> Image { get; set; } = () => throw new InvalidOperationException("Unexpected image request.");

        public HttpClient CreateClient(string name) => new(new Handler(this, name));

        private sealed class Handler(FixtureHttp http, string name) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                http.Requests.Add((request.RequestUri!.AbsoluteUri, request.Headers.IfNoneMatch.SingleOrDefault()?.Tag));
                return Task.FromResult(name switch
                {
                    "drivebc-cameras" => http.Catalog(),
                    "drivebc-snapshots" => http.Image(),
                    _ => throw new InvalidOperationException($"Unexpected client {name}."),
                });
            }
        }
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
        public Task<bool> ResumeAsync(long id, CancellationToken ct) => throw new NotSupportedException();
    }
}
