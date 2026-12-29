using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Primitives;
using Microsoft.Extensions.Time.Testing;
using TayOs.Plugins;
using TayOs.Provider.Wsdot;
using TayOs.Services;
using Xunit;

namespace TayOs.Traffic.Tests;

[Trait("Category", "Unit")]
public sealed class WsdotSnapshotTests
{
    private static readonly string Fixture = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "cameras.xml"));
    private const string SummitImage = "https://images.wsdot.wa.gov/sc/090VC05200.jpg";
    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-12-26T08:00:00Z");
    private static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46];
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00];

    [Fact]
    public async Task ReadsOnlySavedCamerasTheCatalogListsAndServesTheValidatedBytes()
    {
        var images = new FakeImages();
        images.Respond(_ => Image(Jpeg, lastModified: Start.AddMinutes(-1), etag: "\"a\""));
        var (reader, cache, _) = Create(images);
        var user = new TestUser("8205", "4242");

        var snapshot = await reader.ReadAsync(user, "8205", default);

        Assert.Equal(TrafficSnapshotState.Available, snapshot.State);
        Assert.Equal(Start.AddMinutes(-1), snapshot.CapturedAt);
        Assert.StartsWith("/traffic/cameras/images/", snapshot.ImageUrl);
        Assert.Equal("/traffic/cameras/images", cache.RoutePrefix);
        var image = Assert.IsType<CachedImage>(cache.Read(Key(snapshot)));
        Assert.Equal(Jpeg, image.Bytes.ToArray());
        Assert.Equal("image/jpeg", image.ContentType);
        Assert.Equal([SummitImage], images.Requests.Select(request => request.Uri));
        Assert.Equal("wsdot-snapshots", images.Client);
        Assert.Equal("Camera image provided by WSDOT", reader.Credit.Text);
        Assert.Equal("https://wsdot.com/travel/real-time/traffic-cameras.aspx", reader.Credit.Link.AbsoluteUri);

        // Delisted or unknown IDs, and cameras the owner didn't save, are never fetched.
        Assert.Equal(TrafficSnapshot.NotListed, await reader.ReadAsync(user, "4242", default));
        Assert.Equal(TrafficSnapshot.Unavailable, await reader.ReadAsync(user, "9000", default));
        await Assert.ThrowsAsync<ProviderDisabledException>(() => reader.ReadAsync(new TestUser(enabled: false, "8205"), "8205", default));
        Assert.Single(images.Requests);
        Assert.Null(cache.Read(Guid.NewGuid()));
    }

    [Fact]
    public async Task NearbyReadsServeListedCamerasTheOwnerHasntSavedButStillOnlyFromTheCatalogsImageHost()
    {
        var images = new FakeImages();
        images.Respond(_ => Image(Jpeg, lastModified: Start.AddMinutes(-1)));
        var (reader, _, _) = Create(images);
        var user = new TestUser();

        Assert.Equal(TrafficSnapshot.Unavailable, await reader.ReadAsync(user, "8205", default));
        Assert.Empty(images.Requests);

        var snapshot = await reader.ReadListedAsync(user, "8205", default);

        Assert.Equal(TrafficSnapshotState.Available, snapshot.State);
        Assert.StartsWith("/traffic/cameras/images/", snapshot.ImageUrl);
        Assert.Equal(TrafficSnapshot.NotListed, await reader.ReadListedAsync(user, "4242", default));
        Assert.Equal(TrafficSnapshot.NotListed, await reader.ReadListedAsync(user, "9911", default));
        await Assert.ThrowsAsync<ProviderDisabledException>(() => reader.ReadListedAsync(new TestUser(enabled: false), "8205", default));
        Assert.Equal([SummitImage], images.Requests.Select(request => request.Uri));
    }

    [Fact]
    public async Task OtherHostsAndPlainHttpAreNeverFetched()
    {
        var images = new FakeImages();
        var (reader, _, _) = Create(images);
        var user = new TestUser("9909", "9910", "9911", "9912");

        foreach (var id in new[] { "9909", "9910", "9911", "9912" })
            Assert.Equal(TrafficSnapshot.NotListed, await reader.ReadAsync(user, id, default));

        Assert.Empty(images.Requests);
    }

    [Theory]
    [InlineData("https://127.0.0.1/sc/x.jpg")]
    [InlineData("https://10.1.2.3/sc/x.jpg")]
    public async Task TheSnapshotTransportRefusesPrivateAddresses(string url)
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.TayOs.AddTraffic().AddWsdot();
        await using var services = builder.Services.AddLogging().BuildServiceProvider();
        var client = services.GetRequiredService<IHttpClientFactory>().CreateClient("wsdot-snapshots");

        var error = await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync(url));

        Assert.IsType<DestinationBlockedException>(error.InnerException);
    }

    public static TheoryData<HttpStatusCode, string?, byte[]> RejectedResponses => new()
    {
        { HttpStatusCode.Found, null, [] },
        { HttpStatusCode.NotFound, "image/jpeg", Jpeg },
        { HttpStatusCode.OK, "text/html", Encoding.UTF8.GetBytes("<html></html>") },
        { HttpStatusCode.OK, "image/svg+xml", Encoding.UTF8.GetBytes("<svg xmlns=\"http://www.w3.org/2000/svg\"/>") },
        { HttpStatusCode.OK, "image/jpeg", Encoding.UTF8.GetBytes("not really a jpeg") },
        { HttpStatusCode.OK, "image/jpeg", [.. Jpeg, .. new byte[2 * 1024 * 1024]] },
    };

    [Theory]
    [MemberData(nameof(RejectedResponses))]
    public async Task RejectedResponsesAreUnavailableAndRememberedForAMinute(HttpStatusCode status, string? type, byte[] body)
    {
        var clock = new FakeTimeProvider(Start);
        var images = new FakeImages();
        images.Respond(_ =>
        {
            var response = new HttpResponseMessage(status) { Content = new ByteArrayContent(body) };
            if (type is not null)
                response.Content.Headers.ContentType = new(type);
            if (status == HttpStatusCode.Found)
                response.Headers.Location = new("https://images.wsdot.wa.gov/elsewhere.jpg");
            return response;
        });
        var (reader, _, _) = Create(images, clock);
        var user = new TestUser("8205");

        Assert.Equal(TrafficSnapshot.Unavailable, await reader.ReadAsync(user, "8205", default));
        clock.Advance(TimeSpan.FromSeconds(59));
        Assert.Equal(TrafficSnapshot.Unavailable, await reader.ReadAsync(user, "8205", default));
        Assert.Single(images.Requests);

        images.Respond(_ => Image(Jpeg));
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(TrafficSnapshotState.Available, (await reader.ReadAsync(user, "8205", default)).State);
        Assert.Equal([SummitImage, SummitImage], images.Requests.Select(request => request.Uri));
    }

    [Fact]
    public async Task AStalledDownloadIsUnavailableAfterTenSeconds()
    {
        var clock = new FakeTimeProvider(Start);
        var images = new FakeImages { Stall = true };
        var (reader, _, _) = Create(images, clock);

        var read = reader.ReadAsync(new TestUser("8205"), "8205", default);
        await images.Stalled.Task;
        clock.Advance(TimeSpan.FromSeconds(9));
        Assert.False(read.IsCompleted);
        clock.Advance(TimeSpan.FromSeconds(1));

        Assert.Equal(TrafficSnapshot.Unavailable, await read.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task SnapshotsAreReusedForAMinuteThenRevalidated()
    {
        var clock = new FakeTimeProvider(Start);
        var images = new FakeImages();
        images.Respond(_ => Image(Jpeg, lastModified: Start.AddMinutes(-1), etag: "\"a\""));
        var (reader, cache, _) = Create(images, clock);
        var user = new TestUser("8205");
        var first = await reader.ReadAsync(user, "8205", default);

        clock.Advance(TimeSpan.FromSeconds(59));
        Assert.Equal(first, await reader.ReadAsync(user, "8205", default));
        Assert.Single(images.Requests);

        images.Respond(_ => new HttpResponseMessage(HttpStatusCode.NotModified));
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(first, await reader.ReadAsync(user, "8205", default));
        var revalidation = images.Requests[1];
        Assert.Equal("\"a\"", Assert.Single(revalidation.IfNoneMatch).Tag);
        Assert.Equal(Start.AddMinutes(-1), revalidation.IfModifiedSince);

        clock.Advance(TimeSpan.FromSeconds(59));
        Assert.Equal(first, await reader.ReadAsync(user, "8205", default));
        Assert.Equal(2, images.Requests.Count);

        images.Respond(_ => Image(Png, lastModified: Start.AddMinutes(1), etag: "\"b\""));
        clock.Advance(TimeSpan.FromSeconds(1));
        var changed = await reader.ReadAsync(user, "8205", default);

        Assert.Equal(TrafficSnapshotState.Available, changed.State);
        Assert.NotEqual(first.ImageUrl, changed.ImageUrl);
        Assert.Equal(Start.AddMinutes(1), changed.CapturedAt);
        Assert.Equal("\"a\"", Assert.Single(images.Requests[2].IfNoneMatch).Tag);
        Assert.Equal(Png, cache.Read(Key(changed))!.Bytes.ToArray());
        // The replaced snapshot stays readable for a page that rendered it before the refresh.
        Assert.Equal(Jpeg, cache.Read(Key(first))!.Bytes.ToArray());
    }

    [Fact]
    public async Task AShorterMaxAgeWins()
    {
        var clock = new FakeTimeProvider(Start);
        var images = new FakeImages();
        images.Respond(_ => Image(Jpeg, cacheControl: "max-age=20"));
        var (reader, _, _) = Create(images, clock);
        var user = new TestUser("8205");

        await reader.ReadAsync(user, "8205", default);
        clock.Advance(TimeSpan.FromSeconds(19));
        await reader.ReadAsync(user, "8205", default);
        Assert.Single(images.Requests);
        clock.Advance(TimeSpan.FromSeconds(1));
        await reader.ReadAsync(user, "8205", default);
        Assert.Equal(2, images.Requests.Count);
    }

    [Fact]
    public async Task AHeaderless304KeepsTheShorterMaxAge()
    {
        var clock = new FakeTimeProvider(Start);
        var images = new FakeImages();
        images.Respond(_ => Image(Jpeg, etag: "\"a\"", cacheControl: "max-age=20"));
        var (reader, _, _) = Create(images, clock);
        var user = new TestUser("8205");
        await reader.ReadAsync(user, "8205", default);

        images.Respond(_ => new HttpResponseMessage(HttpStatusCode.NotModified));
        clock.Advance(TimeSpan.FromSeconds(20));
        await reader.ReadAsync(user, "8205", default);
        clock.Advance(TimeSpan.FromSeconds(19));
        await reader.ReadAsync(user, "8205", default);
        Assert.Equal(2, images.Requests.Count);
        clock.Advance(TimeSpan.FromSeconds(1));
        await reader.ReadAsync(user, "8205", default);
        Assert.Equal(3, images.Requests.Count);
    }

    [Fact]
    public async Task TheResponsesAgeShortensItsReuse()
    {
        var clock = new FakeTimeProvider(Start);
        var images = new FakeImages();
        images.Respond(_ =>
        {
            var response = Image(Jpeg, cacheControl: "max-age=20");
            response.Headers.Age = TimeSpan.FromSeconds(19);
            return response;
        });
        var (reader, _, _) = Create(images, clock);
        var user = new TestUser("8205");

        await reader.ReadAsync(user, "8205", default);
        clock.Advance(TimeSpan.FromSeconds(1));
        await reader.ReadAsync(user, "8205", default);

        Assert.Equal(2, images.Requests.Count);
    }

    [Fact]
    public async Task AnExpiresAlreadyPastIsRevalidatedEveryTime()
    {
        var clock = new FakeTimeProvider(Start);
        var images = new FakeImages();
        images.Respond(_ =>
        {
            var response = Image(Jpeg);
            response.Headers.Date = Start.AddMinutes(-5);
            response.Content.Headers.Expires = Start.AddMinutes(-1);
            return response;
        });
        var (reader, _, _) = Create(images, clock);
        var user = new TestUser("8205");

        await reader.ReadAsync(user, "8205", default);
        await reader.ReadAsync(user, "8205", default);

        Assert.Equal(2, images.Requests.Count);
    }

    [Fact]
    public async Task RevalidationAndReplacementRenewHowLongTheBytesStayReadable()
    {
        var clock = new FakeTimeProvider(Start);
        var images = new FakeImages();
        images.Respond(_ => Image(Jpeg, etag: "\"a\""));
        var (reader, cache, _) = Create(images, clock);
        var user = new TestUser("8205");
        var first = await reader.ReadAsync(user, "8205", default);

        images.Respond(_ => new HttpResponseMessage(HttpStatusCode.NotModified));
        for (var minute = 1; minute <= 20; minute++)
        {
            clock.Advance(TimeSpan.FromMinutes(1));
            Assert.Equal(first, await reader.ReadAsync(user, "8205", default));
        }
        Assert.NotNull(cache.Read(Key(first)));

        images.Respond(_ => Image(Png, etag: "\"b\""));
        clock.Advance(TimeSpan.FromMinutes(1));
        var changed = await reader.ReadAsync(user, "8205", default);
        clock.Advance(TimeSpan.FromMinutes(15) - TimeSpan.FromSeconds(1));
        Assert.NotNull(cache.Read(Key(first)));
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Null(cache.Read(Key(first)));
        Assert.NotEqual(first, changed);
    }

    [Fact]
    public async Task ALongerMaxAgeIsCappedAtAMinute()
    {
        var clock = new FakeTimeProvider(Start);
        var images = new FakeImages();
        images.Respond(_ => Image(Jpeg, cacheControl: "max-age=3600"));
        var (reader, _, _) = Create(images, clock);
        var user = new TestUser("8205");

        await reader.ReadAsync(user, "8205", default);
        clock.Advance(TimeSpan.FromSeconds(60));
        await reader.ReadAsync(user, "8205", default);

        Assert.Equal(2, images.Requests.Count);
    }

    [Fact]
    public async Task NoCacheAlwaysRevalidates()
    {
        var images = new FakeImages();
        images.Respond(_ => Image(Jpeg, etag: "\"a\"", cacheControl: "no-cache"));
        var (reader, _, _) = Create(images);
        var user = new TestUser("8205");

        var first = await reader.ReadAsync(user, "8205", default);
        // A 304 without cache headers keeps the no-cache policy of the response it validated.
        images.Respond(_ => new HttpResponseMessage(HttpStatusCode.NotModified));

        Assert.Equal(first, await reader.ReadAsync(user, "8205", default));
        Assert.Equal(first, await reader.ReadAsync(user, "8205", default));
        Assert.Equal(3, images.Requests.Count);
        Assert.All(images.Requests.Skip(1), request => Assert.Equal("\"a\"", Assert.Single(request.IfNoneMatch).Tag));
    }

    [Fact]
    public async Task NoStoreIsShownAsUnavailableAndNotStored()
    {
        var images = new FakeImages();
        images.Respond(_ => Image(Jpeg, cacheControl: "no-store"));
        var (reader, _, _) = Create(images);

        Assert.Equal(TrafficSnapshot.Unavailable, await reader.ReadAsync(new TestUser("8205"), "8205", default));
    }

    private static Guid Key(TrafficSnapshot snapshot) => Guid.Parse(snapshot.ImageUrl!.Split('/')[^1]);

    private static HttpResponseMessage Image(byte[] bytes, DateTimeOffset? lastModified = null, string? etag = null,
        string? cacheControl = null)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
        response.Content.Headers.ContentType = new("image/jpeg");
        response.Content.Headers.LastModified = lastModified;
        if (etag is not null)
            response.Headers.ETag = EntityTagHeaderValue.Parse(etag);
        if (cacheControl is not null)
            response.Headers.CacheControl = CacheControlHeaderValue.Parse(cacheControl);
        return response;
    }

    private static (ITrafficSnapshotReader Reader, ICachedImageReader Cache, IServiceProvider Services) Create(FakeImages images,
        TimeProvider? clock = null)
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.TayOs.AddTraffic().AddWsdot();
        builder.Services.AddLogging().AddSingleton<IHttpClientFactory>(images).AddSingleton(clock ?? TimeProvider.System);
        var services = builder.Services.BuildServiceProvider();
        return (services.GetRequiredService<ITrafficSnapshotReader>(), Assert.Single(services.GetServices<ICachedImageReader>()),
            services);
    }

    private sealed record ImageRequest(string Uri, IReadOnlyList<EntityTagHeaderValue> IfNoneMatch, DateTimeOffset? IfModifiedSince);

    /// <summary>Serves the fixture camera feed and answers snapshot requests with the current responder.</summary>
    private sealed class FakeImages : IHttpClientFactory
    {
        private Func<HttpRequestMessage, HttpResponseMessage> _respond = _ => throw new InvalidOperationException("Unexpected fetch.");

        public bool Stall { get; init; }
        public TaskCompletionSource Stalled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string? Client { get; private set; }
        public List<ImageRequest> Requests { get; } = [];

        public void Respond(Func<HttpRequestMessage, HttpResponseMessage> respond) => _respond = respond;

        public HttpClient CreateClient(string name)
        {
            if (name != "wsdot-cameras")
                Client = name;
            return new(new Handler(this, name));
        }

        private sealed class Handler(FakeImages images, string name) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                if (name == "wsdot-cameras")
                    return new(HttpStatusCode.OK) { Content = new StringContent(Fixture) };

                images.Requests.Add(new(request.RequestUri!.AbsoluteUri, [.. request.Headers.IfNoneMatch],
                    request.Headers.IfModifiedSince));
                if (images.Stall)
                {
                    images.Stalled.TrySetResult();
                    await Task.Delay(Timeout.Infinite, ct);
                }
                return images._respond(request);
            }
        }
    }

    private sealed class TestUser : ITayOsUser
    {
        public TestUser(params string[] saved) : this(true, saved)
        {
        }

        public TestUser(bool enabled, params string[] saved)
        {
            Features[typeof(IUserProviders)] = new Choices(enabled);
            Features[typeof(ITrafficCameras)] = new SavedCameras(saved);
        }

        public Guid Id { get; } = Guid.NewGuid();
        public IFeatureCollection Features { get; } = new FeatureCollection();
        public IChangeToken ChangeToken => NullChangeToken.Singleton;
    }

    private sealed class SavedCameras(string[] ids) : ITrafficCameras
    {
        public Task<IReadOnlyList<SavedTrafficCamera>> ListAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<SavedTrafficCamera>>([.. ids.Select((id, index) => new SavedTrafficCamera(index + 1, "wsdot", id, id))]);

        public Task<(AddTrafficCameraResult Outcome, long? Id)> AddAsync(string source, TrafficCameraListing camera, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<bool> RemoveAsync(long id, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> ResumeAsync(long id, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class Choices(bool enabled) : IUserProviders
    {
        public Task<bool> IsEnabledAsync(string providerId, CancellationToken ct) => Task.FromResult(enabled && providerId == "wsdot");
        public Task<IReadOnlyList<IntegrationProviderChoice>> ListAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task SetEnabledAsync(string providerId, bool enabled, CancellationToken ct) => throw new NotSupportedException();
    }
}
