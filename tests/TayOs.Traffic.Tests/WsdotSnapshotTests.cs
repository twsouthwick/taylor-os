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
using TayOs.Testing.Fakes;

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
    public async Task AListedSavedCameraServesValidatedBytesWithWsdotCredit()
    {
        // Arrange
        var images = new FakeImages();
        images.Respond(_ => Image(Jpeg, lastModified: Start.AddMinutes(-1), etag: "\"a\""));
        var (reader, cache, _) = Create(images);
        var user = new TestUser("8205");

        // Act
        var snapshot = await reader.ReadAsync(user, "8205", default);

        // Assert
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

        Assert.Null(cache.Read(Guid.NewGuid()));
    }

    [Fact]
    public async Task NearbyReadsServeListedCamerasTheOwnerHasNotSaved()
    {
        // Arrange
        var images = new FakeImages();
        images.Respond(_ => Image(Jpeg, lastModified: Start.AddMinutes(-1)));
        var (reader, _, _) = Create(images);
        var user = new TestUser();

        // Act
        var snapshot = await reader.ReadListedAsync(user, "8205", default);

        // Assert
        Assert.Equal(TrafficSnapshotState.Available, snapshot.State);
        Assert.StartsWith("/traffic/cameras/images/", snapshot.ImageUrl);
        Assert.Equal([SummitImage], images.Requests.Select(request => request.Uri));
    }

    [Theory]
    [InlineData("8205")]
    [InlineData("9000")]
    public async Task SavedReadsDoNotFetchCamerasTheOwnerHasNotSaved(string id)
    {
        // Arrange
        var images = new FakeImages();
        var (reader, _, _) = Create(images);
        var user = new TestUser();

        // Act
        var snapshot = await reader.ReadAsync(user, id, default);

        // Assert
        Assert.Equal(TrafficSnapshot.Unavailable, snapshot);
        Assert.Empty(images.Requests);
    }

    [Theory]
    [InlineData(false, "4242")]
    [InlineData(false, "9909")]
    [InlineData(false, "9910")]
    [InlineData(false, "9911")]
    [InlineData(false, "9912")]
    [InlineData(true, "4242")]
    [InlineData(true, "9911")]
    public async Task UnlistedCamerasAreNeverFetched(bool nearby, string id)
    {
        // Arrange
        var images = new FakeImages();
        var (reader, _, _) = Create(images);
        var user = nearby ? new TestUser() : new TestUser(id);
        Func<Task<TrafficSnapshot>> read = nearby
            ? () => reader.ReadListedAsync(user, id, default)
            : () => reader.ReadAsync(user, id, default);

        // Act
        var snapshot = await read();

        // Assert
        Assert.Equal(TrafficSnapshot.NotListed, snapshot);
        Assert.Empty(images.Requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADisabledProviderRejectsSnapshotReadsWithoutFetchingAnImage(bool nearby)
    {
        // Arrange
        var images = new FakeImages();
        var (reader, _, _) = Create(images);
        var user = new TestUser(enabled: false, "8205");
        Func<Task> read = nearby
            ? () => reader.ReadListedAsync(user, "8205", default)
            : () => reader.ReadAsync(user, "8205", default);

        // Act
        var error = await Record.ExceptionAsync(read);

        // Assert
        Assert.IsType<ProviderDisabledException>(error);
        Assert.Empty(images.Requests);
    }

    [Theory]
    [InlineData("https://127.0.0.1/sc/x.jpg")]
    [InlineData("https://10.1.2.3/sc/x.jpg")]
    public async Task TheSnapshotTransportRefusesPrivateAddresses(string url)
    {
        // Arrange
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.TayOs.AddTraffic().AddWsdot();
        await using var services = builder.Services.AddLogging().BuildServiceProvider();
        var client = services.GetRequiredService<IHttpClientFactory>().CreateClient("wsdot-snapshots");

        // Act
        var error = await Record.ExceptionAsync(() => client.GetAsync(url));

        // Assert
        Assert.IsType<DestinationBlockedException>(Assert.IsType<HttpRequestException>(error).InnerException);
    }

    [Theory]
    [InlineData("redirect")]
    [InlineData("not-found")]
    [InlineData("html")]
    [InlineData("svg")]
    [InlineData("invalid-jpeg")]
    [InlineData("oversized")]
    public async Task RejectedResponsesAreUnavailable(string reason)
    {
        // Arrange
        var images = RejectedImages(reason);
        var (reader, _, _) = Create(images);

        // Act
        var snapshot = await reader.ReadAsync(new TestUser("8205"), "8205", default);

        // Assert
        Assert.Equal(TrafficSnapshot.Unavailable, snapshot);
        Assert.Equal([SummitImage], images.Requests.Select(request => request.Uri));
    }

    public static TheoryData<string, int, bool> RejectedResponseReuse
    {
        get
        {
            var cases = new TheoryData<string, int, bool>();
            foreach (var reason in new[] { "redirect", "not-found", "html", "svg", "invalid-jpeg", "oversized" })
            {
                cases.Add(reason, 59, false);
                cases.Add(reason, 60, true);
            }
            return cases;
        }
    }

    [Theory]
    [MemberData(nameof(RejectedResponseReuse))]
    public async Task ARejectedResponseIsReusedUntilOneMinuteHasElapsed(string reason, int seconds, bool refreshes)
    {
        // Arrange
        var clock = new FakeTimeProvider(Start);
        var images = RejectedImages(reason);
        var (reader, _, _) = Create(images, clock);
        var user = new TestUser("8205");
        await reader.ReadAsync(user, "8205", default);
        images.Respond(_ => Image(Jpeg));
        clock.Advance(TimeSpan.FromSeconds(seconds));

        // Act
        var snapshot = await reader.ReadAsync(user, "8205", default);

        // Assert
        if (refreshes)
            Assert.Equal(TrafficSnapshotState.Available, snapshot.State);
        else
            Assert.Equal(TrafficSnapshot.Unavailable, snapshot);
        Assert.Equal(refreshes ? [SummitImage, SummitImage] : new[] { SummitImage },
            images.Requests.Select(request => request.Uri));
    }

    [Theory]
    [InlineData(9, false)]
    [InlineData(10, true)]
    public async Task AStalledDownloadIsUnavailableAtTheTenSecondDeadline(int seconds, bool timedOut)
    {
        // Arrange
        var clock = new FakeTimeProvider(Start);
        var images = new FakeImages { Stall = true };
        var (reader, _, _) = Create(images, clock);

        var read = reader.ReadAsync(new TestUser("8205"), "8205", default);
        await images.Stalled.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Act
        clock.Advance(TimeSpan.FromSeconds(seconds));

        // Assert
        try
        {
            if (timedOut)
                Assert.Equal(TrafficSnapshot.Unavailable, await read.WaitAsync(TimeSpan.FromSeconds(10)));
            else
                Assert.False(read.IsCompleted);
        }
        finally
        {
            if (!timedOut)
            {
                clock.Advance(TimeSpan.FromSeconds(1));
                await read.WaitAsync(TimeSpan.FromSeconds(10));
            }
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task ARecentSnapshotIsReusedBeforeAndAfterRevalidation(int revalidations)
    {
        // Arrange
        var clock = new FakeTimeProvider(Start);
        var images = CacheableImages();
        var (reader, _, _) = Create(images, clock);
        var user = new TestUser("8205");
        var first = await reader.ReadAsync(user, "8205", default);
        if (revalidations == 1)
        {
            images.Respond(_ => new HttpResponseMessage(HttpStatusCode.NotModified));
            clock.Advance(TimeSpan.FromMinutes(1));
            await reader.ReadAsync(user, "8205", default);
        }

        clock.Advance(TimeSpan.FromSeconds(59));

        // Act
        var reused = await reader.ReadAsync(user, "8205", default);

        // Assert
        Assert.Equal(first, reused);
        Assert.Equal(revalidations + 1, images.Requests.Count);
    }

    [Fact]
    public async Task AnUnchangedSnapshotIsRevalidatedWithBothValidators()
    {
        // Arrange
        var clock = new FakeTimeProvider(Start);
        var images = CacheableImages();
        var (reader, _, _) = Create(images, clock);
        var user = new TestUser("8205");
        var first = await reader.ReadAsync(user, "8205", default);
        images.Respond(_ => new HttpResponseMessage(HttpStatusCode.NotModified));
        clock.Advance(TimeSpan.FromMinutes(1));

        // Act
        var revalidated = await reader.ReadAsync(user, "8205", default);

        // Assert
        Assert.Equal(first, revalidated);
        Assert.Equal(2, images.Requests.Count);
        var revalidation = images.Requests[1];
        Assert.Equal("\"a\"", Assert.Single(revalidation.IfNoneMatch).Tag);
        Assert.Equal(Start.AddMinutes(-1), revalidation.IfModifiedSince);

    }

    [Fact]
    public async Task AChangedSnapshotIsMirroredWithoutRemovingThePreviouslyRenderedImage()
    {
        // Arrange
        var clock = new FakeTimeProvider(Start);
        var images = CacheableImages();
        var (reader, cache, _) = Create(images, clock);
        var user = new TestUser("8205");
        var first = await reader.ReadAsync(user, "8205", default);
        images.Respond(_ => new HttpResponseMessage(HttpStatusCode.NotModified));
        clock.Advance(TimeSpan.FromMinutes(1));
        await reader.ReadAsync(user, "8205", default);
        images.Respond(_ => Image(Png, lastModified: Start.AddMinutes(1), etag: "\"b\""));
        clock.Advance(TimeSpan.FromMinutes(1));

        // Act
        var changed = await reader.ReadAsync(user, "8205", default);

        // Assert
        Assert.Equal(TrafficSnapshotState.Available, changed.State);
        Assert.NotEqual(first.ImageUrl, changed.ImageUrl);
        Assert.Equal(Start.AddMinutes(1), changed.CapturedAt);
        Assert.Equal("\"a\"", Assert.Single(images.Requests[2].IfNoneMatch).Tag);
        Assert.Equal(Png, cache.Read(Key(changed))!.Bytes.ToArray());
        // The replaced snapshot stays readable for a page that rendered it before the refresh.
        Assert.Equal(Jpeg, cache.Read(Key(first))!.Bytes.ToArray());
    }

    [Theory]
    [InlineData("max-age=20", 19, 1)]
    [InlineData("max-age=20", 20, 2)]
    [InlineData("max-age=3600", 60, 2)]
    public async Task MaxAgeCanShortenTheOneMinuteDefaultButCannotRaiseIt(string cacheControl, int seconds, int requests)
    {
        // Arrange
        var clock = new FakeTimeProvider(Start);
        var images = new FakeImages();
        images.Respond(_ => Image(Jpeg, cacheControl: cacheControl));
        var (reader, _, _) = Create(images, clock);
        var user = new TestUser("8205");

        await reader.ReadAsync(user, "8205", default);
        clock.Advance(TimeSpan.FromSeconds(seconds));

        // Act
        await reader.ReadAsync(user, "8205", default);

        // Assert
        Assert.Equal(requests, images.Requests.Count);
    }

    [Theory]
    [InlineData(19, 2)]
    [InlineData(20, 3)]
    public async Task AHeaderless304KeepsTheShorterMaxAge(int seconds, int requests)
    {
        // Arrange
        var clock = new FakeTimeProvider(Start);
        var images = new FakeImages();
        images.Respond(_ => Image(Jpeg, etag: "\"a\"", cacheControl: "max-age=20"));
        var (reader, _, _) = Create(images, clock);
        var user = new TestUser("8205");
        await reader.ReadAsync(user, "8205", default);

        images.Respond(_ => new HttpResponseMessage(HttpStatusCode.NotModified));
        clock.Advance(TimeSpan.FromSeconds(20));
        await reader.ReadAsync(user, "8205", default);
        clock.Advance(TimeSpan.FromSeconds(seconds));

        // Act
        await reader.ReadAsync(user, "8205", default);

        // Assert
        Assert.Equal(requests, images.Requests.Count);
    }

    [Fact]
    public async Task TheResponsesAgeShortensItsReuse()
    {
        // Arrange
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

        // Act
        await reader.ReadAsync(user, "8205", default);

        // Assert
        Assert.Equal(2, images.Requests.Count);
    }

    [Fact]
    public async Task AnExpiresAlreadyPastIsRevalidatedEveryTime()
    {
        // Arrange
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

        // Act
        await reader.ReadAsync(user, "8205", default);

        // Assert
        Assert.Equal(2, images.Requests.Count);
    }

    [Fact]
    public async Task RevalidationKeepsTheOriginalBytesReadableBeyondTheirInitialLifetime()
    {
        // Arrange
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
            await reader.ReadAsync(user, "8205", default);
        }

        // Act
        var image = cache.Read(Key(first));

        // Assert
        Assert.NotNull(image);
        Assert.Equal(Jpeg, image.Bytes.ToArray());
    }

    [Theory]
    [InlineData(899, true)]
    [InlineData(900, false)]
    public async Task ReplacedBytesRemainReadableForFifteenMinutesAfterReplacement(int seconds, bool readable)
    {
        // Arrange
        var clock = new FakeTimeProvider(Start);
        var images = CacheableImages();
        var (reader, cache, _) = Create(images, clock);
        var user = new TestUser("8205");
        var first = await reader.ReadAsync(user, "8205", default);
        images.Respond(_ => new HttpResponseMessage(HttpStatusCode.NotModified));
        for (var minute = 1; minute <= 20; minute++)
        {
            clock.Advance(TimeSpan.FromMinutes(1));
            await reader.ReadAsync(user, "8205", default);
        }
        images.Respond(_ => Image(Png, etag: "\"b\""));
        clock.Advance(TimeSpan.FromMinutes(1));
        await reader.ReadAsync(user, "8205", default);
        clock.Advance(TimeSpan.FromSeconds(seconds));

        // Act
        var image = cache.Read(Key(first));

        // Assert
        Assert.Equal(readable, image is not null);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task NoCacheAlwaysRevalidatesEvenAfterAHeaderless304(int revalidations)
    {
        // Arrange
        var images = new FakeImages();
        images.Respond(_ => Image(Jpeg, etag: "\"a\"", cacheControl: "no-cache"));
        var (reader, _, _) = Create(images);
        var user = new TestUser("8205");

        var first = await reader.ReadAsync(user, "8205", default);
        images.Respond(_ => new HttpResponseMessage(HttpStatusCode.NotModified));
        if (revalidations == 1)
            await reader.ReadAsync(user, "8205", default);

        // Act
        var snapshot = await reader.ReadAsync(user, "8205", default);

        // Assert
        Assert.Equal(first, snapshot);
        Assert.Equal(revalidations + 2, images.Requests.Count);
        Assert.Equal("\"a\"", Assert.Single(images.Requests[^1].IfNoneMatch).Tag);
    }

    [Fact]
    public async Task AResponseMarkedNoStoreIsUnavailable()
    {
        // Arrange
        var images = new FakeImages();
        images.Respond(_ => Image(Jpeg, cacheControl: "no-store"));
        var (reader, _, _) = Create(images);

        // Act
        var snapshot = await reader.ReadAsync(new TestUser("8205"), "8205", default);

        // Assert
        Assert.Equal(TrafficSnapshot.Unavailable, snapshot);
    }

    private static FakeImages RejectedImages(string reason)
    {
        (HttpStatusCode status, string? type, byte[] body) = reason switch
        {
            "redirect" => (HttpStatusCode.Found, null, []),
            "not-found" => (HttpStatusCode.NotFound, "image/jpeg", Jpeg),
            "html" => (HttpStatusCode.OK, "text/html", Encoding.UTF8.GetBytes("<html></html>")),
            "svg" => (HttpStatusCode.OK, "image/svg+xml", Encoding.UTF8.GetBytes("<svg xmlns=\"http://www.w3.org/2000/svg\"/>")),
            "invalid-jpeg" => (HttpStatusCode.OK, "image/jpeg", Encoding.UTF8.GetBytes("not really a jpeg")),
            "oversized" => (HttpStatusCode.OK, "image/jpeg", [.. Jpeg, .. new byte[2 * 1024 * 1024]]),
            _ => throw new ArgumentOutOfRangeException(nameof(reason)),
        };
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
        return images;
    }

    private static FakeImages CacheableImages()
    {
        var images = new FakeImages();
        images.Respond(_ => Image(Jpeg, lastModified: Start.AddMinutes(-1), etag: "\"a\""));
        return images;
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
            return new(CreateHandler(this, name));
        }

        private static ScriptedHttpHandler CreateHandler(FakeImages images, string name) => new(async (request, ct) =>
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
        });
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
    }

    private sealed class Choices(bool enabled) : IUserProviders
    {
        public Task<bool> IsEnabledAsync(string providerId, CancellationToken ct) => Task.FromResult(enabled && providerId == "wsdot");
        public Task<IReadOnlyList<IntegrationProviderChoice>> ListAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task SetEnabledAsync(string providerId, bool enabled, CancellationToken ct) => throw new NotSupportedException();
    }
}
